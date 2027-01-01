using System;
using System.Text;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Receives request-head and request-body bytes produced inline by the H2→H1c loop. Implementations run
///     on the owning loop thread only; the span is valid only for the duration of the call. A slice-3 test
///     double records the bytes; the later loop slice writes them to the origin socket.
/// </summary>
internal interface IH2H1InlineOriginSink
{
    void Write(ReadOnlySpan<byte> data);
}

/// <summary>How an inline inbound request body is framed toward the HTTP/1 origin.</summary>
internal enum H2H1InlineBodyMode
{
    /// <summary>The request HEADERS carried END_STREAM; no body bytes follow.</summary>
    Bodyless = 0,

    /// <summary>The request declared Content-Length and the body is forwarded as raw bytes.</summary>
    ContentLength = 1,

    /// <summary>No Content-Length was declared and the body is forwarded as HTTP/1.1 chunks.</summary>
    Chunked = 2
}

/// <summary>
///     Loop-affine inbound request-body state machine for one stream on an admitted H2→H1c connection. It
///     tracks whether the body is Content-Length framed or chunked, forwards each DATA payload to the origin
///     sink as it is consumed, and writes the terminating chunk on END_STREAM. It never awaits, never locks,
///     and never uses <c>System.IO.Pipelines</c>; scratch buffers are small-object-heap allocations no larger
///     than 65,536 bytes.
/// </summary>
internal sealed class H2H1InlineRequestBody
{
    private static ReadOnlySpan<byte> CrLf => "\r\n"u8;
    private static ReadOnlySpan<byte> FinalChunk => "0\r\n\r\n"u8;
    private static ReadOnlySpan<byte> TrailerTerminatorPrefix => "0\r\n"u8;

    private readonly IH2H1InlineOriginSink sink;

    private H2H1InlineRequestBody(int streamId, H2H1InlineBodyMode mode, long remaining, IH2H1InlineOriginSink sink)
    {
        StreamId = streamId;
        Mode = mode;
        Remaining = remaining;
        IsComplete = mode == H2H1InlineBodyMode.Bodyless;
        this.sink = sink;
    }

    /// <summary>Stream this inbound body belongs to.</summary>
    internal int StreamId { get; }

    /// <summary>Framing mode chosen from the request HEADERS.</summary>
    internal H2H1InlineBodyMode Mode { get; }

    /// <summary>Content-Length bytes still expected; -1 in chunked mode and 0 for a bodyless request.</summary>
    internal long Remaining { get; private set; }

    /// <summary>Whether the request body has been completely framed to the origin.</summary>
    internal bool IsComplete { get; private set; }

    internal bool IsChunked => Mode == H2H1InlineBodyMode.Chunked;

    internal static H2H1InlineRequestBody OpenBodyless(int streamId, IH2H1InlineOriginSink sink) =>
        new(streamId, H2H1InlineBodyMode.Bodyless, 0, sink);

    internal static H2H1InlineRequestBody OpenContentLength(int streamId, long contentLength,
        IH2H1InlineOriginSink sink)
    {
        if (contentLength < 0)
            throw new ArgumentOutOfRangeException(nameof(contentLength));

        return new H2H1InlineRequestBody(streamId, H2H1InlineBodyMode.ContentLength, contentLength, sink);
    }

    internal static H2H1InlineRequestBody OpenChunked(int streamId, IH2H1InlineOriginSink sink) =>
        new(streamId, H2H1InlineBodyMode.Chunked, -1, sink);

    /// <summary>
    ///     Forwards one DATA payload. Returns <see langword="false" /> on a framing violation (more bytes than
    ///     the declared Content-Length, an early END_STREAM, or data after the body completed); the caller
    ///     resets that stream with PROTOCOL_ERROR.
    /// </summary>
    internal bool TryWriteData(ReadOnlySpan<byte> payload, bool endStream)
    {
        if (IsComplete)
            return false;

        if (Mode == H2H1InlineBodyMode.ContentLength)
        {
            if (payload.Length > Remaining)
                return false;
            if (endStream && payload.Length != Remaining)
                return false;

            if (!payload.IsEmpty)
                sink.Write(payload);
            Remaining -= payload.Length;
            if (endStream)
                IsComplete = true;
            return true;
        }

        if (Mode != H2H1InlineBodyMode.Chunked)
            return false;

        if (!payload.IsEmpty)
            WriteChunk(payload);
        if (endStream)
        {
            sink.Write(FinalChunk);
            IsComplete = true;
        }

        return true;
    }

    /// <summary>
    ///     Completes a chunked body with a trailing header block. Returns <see langword="false" /> when the
    ///     body is not chunked, already completed, or the trailer block is not terminal.
    /// </summary>
    internal bool TryWriteTrailers(ReadOnlySpan<byte> trailerLines, bool endStream)
    {
        if (IsComplete || Mode != H2H1InlineBodyMode.Chunked || !endStream)
            return false;

        sink.Write(TrailerTerminatorPrefix);
        if (!trailerLines.IsEmpty)
            sink.Write(trailerLines);
        sink.Write(CrLf);
        IsComplete = true;
        return true;
    }

    private void WriteChunk(ReadOnlySpan<byte> payload)
    {
        Span<byte> prefix = stackalloc byte[10];
        var length = FormatChunkSize(prefix, payload.Length);
        sink.Write(prefix.Slice(0, length));
        sink.Write(payload);
        sink.Write(CrLf);
    }

    private static int FormatChunkSize(Span<byte> destination, int length)
    {
        Span<byte> digits = stackalloc byte[8];
        var count = 0;
        var value = (uint)length;
        do
        {
            var digit = value & 0xF;
            digits[count++] = (byte)(digit < 10 ? '0' + digit : 'a' + (digit - 10));
            value >>= 4;
        }
        while (value != 0);

        var written = 0;
        for (var i = count - 1; i >= 0; i--)
            destination[written++] = digits[i];
        destination[written++] = (byte)'\r';
        destination[written++] = (byte)'\n';
        return written;
    }
}

/// <summary>
///     Compact request-header sink and RFC 9112 / RFC 9113 validator for inline H2 requests. It mirrors the
///     validation the session path applies: lowercase token field names, pseudo-headers before regular
///     headers, unique recognised pseudo-headers, no connection-specific headers (so Content-Length plus
///     Transfer-Encoding smuggling is rejected), a single valid Content-Length, and <c>te: trailers</c> only.
///     Buffers are rented from <see cref="Http2WireBufferPool" /> and never exceed 65,536 bytes.
/// </summary>
internal sealed class H2H1InlineRequestHeaders : IHeaderListener, IDisposable
{
    private readonly bool allowPseudo;
    private byte[]? lines = Http2WireBufferPool.Shared.Rent(256);
    private byte[]? pseudo = Http2WireBufferPool.Shared.Rent(128);
    private int pseudoLength;
    private bool regularSeen;
    private bool methodSeen;
    private bool pathSeen;
    private bool schemeSeen;
    private bool authoritySeen;
    private bool protocolSeen;
    private bool disposed;

    internal H2H1InlineRequestHeaders(bool allowPseudo)
    {
        this.allowPseudo = allowPseudo;
    }

    public bool RetainsHeaderBuffers => false;

    internal string Method { get; private set; } = string.Empty;

    internal string Scheme { get; private set; } = string.Empty;

    internal string? Protocol { get; private set; }

    internal int PathOffset { get; private set; }

    internal int PathLength { get; private set; }

    internal int AuthorityOffset { get; private set; }

    internal int AuthorityLength { get; private set; }

    internal long ContentLength { get; private set; } = -1;

    internal bool SawHost { get; private set; }

    internal bool ExpectContinue { get; private set; }

    internal bool HasProtocol => Protocol != null;

    internal string? Error { get; private set; }

    internal int LineLength { get; private set; }

    internal ReadOnlySpan<byte> Lines => lines is null ? default : lines.AsSpan(0, LineLength);

    internal ReadOnlySpan<byte> PathSpan =>
        pseudo is null ? default : pseudo.AsSpan(PathOffset, PathLength);

    internal ReadOnlySpan<byte> AuthoritySpan =>
        pseudo is null ? default : pseudo.AsSpan(AuthorityOffset, AuthorityLength);

    public void AddHeader(ByteString name, ByteString value, bool sensitive) => Add(name.Span, value.Span);

    public void AddHeader(HttpHeader header, bool sensitive) =>
        Add(header.NameData.Span, header.ValueData.Span);

    private void Add(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (Error != null)
            return;

        if (name.IsEmpty || HasUpper(name))
        {
            SetError("HTTP/2 request header name is empty or not lowercase.");
            return;
        }

        if (ContainsInvalidValue(value))
        {
            SetError("HTTP/2 request header value contains a forbidden control byte.");
            return;
        }

        if (name[0] == (byte)':')
        {
            if (!allowPseudo)
            {
                SetError("HTTP/2 trailer HEADERS contains a pseudo-header.");
                return;
            }

            if (regularSeen)
            {
                SetError("HTTP/2 pseudo-header followed a regular header.");
                return;
            }

            if (!IsToken(name.Slice(1)))
            {
                SetError("HTTP/2 pseudo-header name is not a valid token.");
                return;
            }

            AssignPseudo(name, value);
            return;
        }

        if (!IsToken(name))
        {
            SetError("HTTP/2 request header name is not a valid token.");
            return;
        }

        regularSeen = true;

        if (IsConnectionSpecific(name))
        {
            SetError("HTTP/2 connection-specific header is forbidden.");
            return;
        }

        if (name.SequenceEqual("te"u8))
        {
            if (!AsciiEqualsIgnoreCase(value, "trailers"u8))
            {
                SetError("HTTP/2 te header must be trailers.");
                return;
            }
        }
        else if (name.SequenceEqual("content-length"u8))
        {
            if (!allowPseudo)
            {
                SetError("HTTP/2 trailer HEADERS contains a content-length field.");
                return;
            }

            if (ContentLength >= 0 || !TryParseContentLength(value, out var parsed))
            {
                SetError("HTTP/2 content-length is duplicated or invalid.");
                return;
            }

            ContentLength = parsed;
        }
        else if (name.SequenceEqual("host"u8))
        {
            if (!allowPseudo)
            {
                SetError("HTTP/2 trailer HEADERS contains a host field.");
                return;
            }

            SawHost = true;
        }
        else if (name.SequenceEqual("expect"u8) && ContainsToken(value, "100-continue"u8))
        {
            ExpectContinue = true;
            return;
        }

        Append(name, value);
    }

    private void AssignPseudo(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (name.SequenceEqual(":method"u8))
        {
            if (methodSeen || !IsToken(value))
            {
                SetError("HTTP/2 :method pseudo-header is duplicated or invalid.");
                return;
            }

            methodSeen = true;
            Method = Encoding.ASCII.GetString(value);
        }
        else if (name.SequenceEqual(":path"u8))
        {
            if (pathSeen || !IsValidPath(value))
            {
                SetError("HTTP/2 :path pseudo-header is duplicated, missing, or invalid.");
                return;
            }

            pathSeen = true;
            var (offset, length) = CopyPseudo(value);
            PathOffset = offset;
            PathLength = length;
        }
        else if (name.SequenceEqual(":scheme"u8))
        {
            if (schemeSeen)
            {
                SetError("HTTP/2 :scheme pseudo-header is duplicated.");
                return;
            }

            schemeSeen = true;
            if (value.SequenceEqual("https"u8))
                Scheme = "https";
            else if (value.SequenceEqual("http"u8))
                Scheme = "http";
            else
                SetError("HTTP/2 :scheme pseudo-header is invalid.");
        }
        else if (name.SequenceEqual(":authority"u8))
        {
            if (authoritySeen || ContainsWhitespace(value))
            {
                SetError("HTTP/2 :authority pseudo-header is duplicated or invalid.");
                return;
            }

            authoritySeen = true;
            var (offset, length) = CopyPseudo(value);
            AuthorityOffset = offset;
            AuthorityLength = length;
        }
        else if (name.SequenceEqual(":protocol"u8))
        {
            if (protocolSeen || !IsToken(value))
            {
                SetError("HTTP/2 :protocol pseudo-header is duplicated or invalid.");
                return;
            }

            protocolSeen = true;
            Protocol = Encoding.ASCII.GetString(value);
        }
        else
        {
            SetError("HTTP/2 pseudo-header is not recognized.");
        }
    }

    private void Append(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        var buffer = lines;
        if (buffer is null)
        {
            SetError("HTTP/2 header buffer is not available.");
            return;
        }

        var need = name.Length + value.Length + 4;
        if (buffer.Length - LineLength < need)
        {
            var nextLength = Math.Max(11, Math.Min(buffer.Length * 2, H2H1InlineConnectionState.BufferBytes));
            var required = LineLength + need;
            if (required > H2H1InlineConnectionState.BufferBytes)
            {
                SetError("HTTP/2 request headers exceed the inline buffer ceiling.");
                return;
            }

            if (nextLength < required)
                nextLength = required;

            var next = Http2WireBufferPool.Shared.Rent(nextLength);
            buffer.AsSpan(0, LineLength).CopyTo(next);
            Http2WireBufferPool.Shared.Return(buffer);
            lines = next;
            buffer = next;
        }

        name.CopyTo(buffer.AsSpan(LineLength));
        LineLength += name.Length;
        buffer[LineLength++] = (byte)':';
        buffer[LineLength++] = (byte)' ';
        value.CopyTo(buffer.AsSpan(LineLength));
        LineLength += value.Length;
        buffer[LineLength++] = (byte)'\r';
        buffer[LineLength++] = (byte)'\n';
    }

    private (int Offset, int Length) CopyPseudo(ReadOnlySpan<byte> value)
    {
        var buffer = pseudo;
        if (buffer is null)
        {
            SetError("HTTP/2 pseudo-header buffer is not available.");
            return (0, 0);
        }

        if (buffer.Length - pseudoLength < value.Length)
        {
            var required = pseudoLength + value.Length;
            if (required > H2H1InlineConnectionState.BufferBytes)
            {
                SetError("HTTP/2 pseudo-headers exceed the inline buffer ceiling.");
                return (0, 0);
            }

            var nextLength = Math.Max(buffer.Length * 2, required);
            if (nextLength > H2H1InlineConnectionState.BufferBytes)
                nextLength = H2H1InlineConnectionState.BufferBytes;
            var next = Http2WireBufferPool.Shared.Rent(nextLength);
            buffer.AsSpan(0, pseudoLength).CopyTo(next);
            Http2WireBufferPool.Shared.Return(buffer);
            pseudo = next;
            buffer = next;
        }

        var offset = pseudoLength;
        value.CopyTo(buffer.AsSpan(pseudoLength));
        pseudoLength += value.Length;
        return (offset, value.Length);
    }

    private void SetError(string message)
    {
        if (Error == null)
            Error = message;
    }

    private static bool IsConnectionSpecific(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("connection"u8) || name.SequenceEqual("keep-alive"u8) ||
        name.SequenceEqual("proxy-connection"u8) || name.SequenceEqual("transfer-encoding"u8) ||
        name.SequenceEqual("upgrade"u8);

    private static bool HasUpper(ReadOnlySpan<byte> name)
    {
        foreach (var b in name)
        {
            if (b is >= (byte)'A' and <= (byte)'Z')
                return true;
        }

        return false;
    }

    private static bool ContainsInvalidValue(ReadOnlySpan<byte> value)
    {
        foreach (var b in value)
        {
            if (b is 0 or (byte)'\r' or (byte)'\n')
                return true;
        }

        return false;
    }

    private static bool ContainsWhitespace(ReadOnlySpan<byte> value)
    {
        foreach (var b in value)
        {
            if (b <= 0x20 || b == 0x7f)
                return true;
        }

        return false;
    }

    private static bool IsToken(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
            return false;

        foreach (var b in value)
        {
            if (!IsTokenByte(b))
                return false;
        }

        return true;
    }

    private static bool IsTokenByte(byte b) =>
        b is >= (byte)'0' and <= (byte)'9'
            or >= (byte)'a' and <= (byte)'z'
            or >= (byte)'A' and <= (byte)'Z'
            or (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'&' or (byte)'\'' or (byte)'*'
            or (byte)'+' or (byte)'-' or (byte)'.' or (byte)'^' or (byte)'_' or (byte)'`' or (byte)'|' or (byte)'~';

    private static bool IsValidPath(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
            return false;

        foreach (var b in value)
        {
            if (b <= 0x20 || b == 0x7f)
                return false;
        }

        if (value[0] == (byte)'/' || (value.Length == 1 && value[0] == (byte)'*'))
            return true;
        return value.StartsWith("http://"u8) || value.StartsWith("https://"u8);
    }

    private static bool TryParseContentLength(ReadOnlySpan<byte> value, out long parsed)
    {
        parsed = 0;
        if (value.IsEmpty)
            return false;

        foreach (var b in value)
        {
            if (b < (byte)'0' || b > (byte)'9')
                return false;

            var digit = b - (byte)'0';
            if (parsed > (long.MaxValue - digit) / 10)
                return false;
            parsed = (parsed * 10) + digit;
        }

        return true;
    }

    private static bool ContainsToken(ReadOnlySpan<byte> value, ReadOnlySpan<byte> token)
    {
        var remaining = value;
        while (!remaining.IsEmpty)
        {
            var comma = remaining.IndexOf((byte)',');
            var part = comma < 0 ? remaining : remaining.Slice(0, comma);
            part = Trim(part);
            if (AsciiEqualsIgnoreCase(part, token))
                return true;
            if (comma < 0)
                break;
            remaining = remaining.Slice(comma + 1);
        }

        return false;
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && value[start] is (byte)' ' or (byte)'\t')
            start++;
        while (end > start && value[end - 1] is (byte)' ' or (byte)'\t')
            end--;
        return value.Slice(start, end - start);
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
            return false;

        for (var i = 0; i < left.Length; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a is >= (byte)'A' and <= (byte)'Z')
                a = (byte)(a + 32);
            if (b is >= (byte)'A' and <= (byte)'Z')
                b = (byte)(b + 32);
            if (a != b)
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        var lineBuffer = lines;
        lines = null;
        if (lineBuffer is not null)
            Http2WireBufferPool.Shared.Return(lineBuffer);
        var pseudoBuffer = pseudo;
        pseudo = null;
        if (pseudoBuffer is not null)
            Http2WireBufferPool.Shared.Return(pseudoBuffer);
    }
}

/// <summary>
///     Builds the HTTP/1.1 request head for an inline H2 request and hands it to the origin sink. The head
///     is written once into a pooled small-object-heap buffer no larger than 65,536 bytes.
/// </summary>
internal static class H2H1InlineRequestHead
{
    internal static bool TryWrite(H2H1InlineRequestHeaders headers, bool chunked, IH2H1InlineOriginSink sink)
    {
        var method = headers.Method;
        var path = headers.PathSpan;
        var authority = headers.AuthoritySpan;
        var linesLength = headers.LineLength;
        var hostLine = !headers.SawHost && authority.Length > 0;
        var need = method.Length + 1 + path.Length + 11 + (hostLine ? 8 + authority.Length : 0)
            + linesLength + (chunked ? 28 : 0) + 2;
        if (need > H2H1InlineConnectionState.BufferBytes)
            return false;

        var buffer = Http2WireBufferPool.Shared.Rent(Math.Max(need, 128));
        try
        {
            var written = 0;
            written += Encoding.ASCII.GetBytes(method, buffer.AsSpan(written));
            buffer[written++] = (byte)' ';
            path.CopyTo(buffer.AsSpan(written));
            written += path.Length;
            written += Encoding.ASCII.GetBytes(" HTTP/1.1\r\n", buffer.AsSpan(written));
            if (hostLine)
            {
                written += Encoding.ASCII.GetBytes("Host: ", buffer.AsSpan(written));
                authority.CopyTo(buffer.AsSpan(written));
                written += authority.Length;
                buffer[written++] = (byte)'\r';
                buffer[written++] = (byte)'\n';
            }

            headers.Lines.CopyTo(buffer.AsSpan(written));
            written += linesLength;
            if (chunked)
                written += Encoding.ASCII.GetBytes("Transfer-Encoding: chunked\r\n", buffer.AsSpan(written));
            buffer[written++] = (byte)'\r';
            buffer[written++] = (byte)'\n';
            sink.Write(buffer.AsSpan(0, written));
            return true;
        }
        finally
        {
            Http2WireBufferPool.Shared.Return(buffer);
        }
    }
}
