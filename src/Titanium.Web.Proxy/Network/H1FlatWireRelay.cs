using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Network;

internal enum H1FlatLoopResult
{
    Closed = 0,
    Handoff = 1,
}

internal enum H1FlatHeadKind : byte
{
    NeedMore = 0,
    Fallback = 1,
    Ready = 2,
}

internal enum H1FlatModeKind : byte
{
    Transparent = 0,
    Explicit = 1,
    Tunnel = 2,
}

internal struct H1FlatRequestHead
{
    public H1FlatHeadKind Kind;
    public int HeadLength;
    public int MethodOffset;
    public int MethodLength;
    public int TargetOffset;
    public int TargetLength;
    public int VersionOffset;
    public int VersionLength;
    public long ContentLength;
    public bool CloseAfter;
    public bool IsIdempotent;
    public bool IsHead;
    public bool IsHttp10;
    public bool IsChunked;
    public bool HasConnection;
    public bool ConnectionKeepAlive;

    /// <summary>The <c>Connection</c> field named <c>upgrade</c>.</summary>
    public bool HasUpgrade;

    /// <summary>The <c>Upgrade</c> field named <c>websocket</c>, and <c>Connection: upgrade</c> asked for it.</summary>
    public bool UpgradeWebSocket;

    /// <summary>
    ///     A WebSocket upgrade the flat relay carries itself: the 101 and the tunnelled frames are
    ///     relayed raw, with no interception handler in the way (a registered handler blocks the relay
    ///     before it starts).
    /// </summary>
    public readonly bool IsWebSocketUpgrade => HasUpgrade && UpgradeWebSocket;

    public int HostValueOffset;
    public int HostValueLength;

    /// <summary>
    ///     The first <c>Connection</c> header line, including its CRLF, or <c>(-1, 0)</c> when the head carries none. A
    ///     cleartext relay that reproduces the session path's close handling removes exactly this line, so its extent is
    ///     recorded while the head is scanned rather than searched for again on the hot path.
    /// </summary>
    public int ConnectionLineOffset;
    public int ConnectionLineLength;

    /// <summary>How many <c>Connection</c> header lines the head carries, so a duplicate is not half-removed.</summary>
    public int ConnectionLineCount;

    public int HopCount;
    public int Hop0Offset;
    public int Hop0Length;
    public int Hop1Offset;
    public int Hop1Length;
    public int Hop2Offset;
    public int Hop2Length;
    public int Hop3Offset;
    public int Hop3Length;
    public int HeaderCount;

    public ReadOnlySpan<byte> HopName(int index, ReadOnlySpan<byte> source)
    {
        var (offset, length) = index switch
        {
            0 => (Hop0Offset, Hop0Length),
            1 => (Hop1Offset, Hop1Length),
            2 => (Hop2Offset, Hop2Length),
            _ => (Hop3Offset, Hop3Length),
        };
        if ((uint)index >= (uint)HopCount || length <= 0 || (uint)offset + (uint)length > (uint)source.Length)
            return default;

        return source.Slice(offset, length);
    }
}

internal struct H1FlatResponseHead
{
    public H1FlatHeadKind Kind;
    public int HeadLength;
    public int StatusCode;
    public long ContentLength;
    public bool CloseAfter;
    public bool IsChunked;
    public bool IsInterim;
    public int HeaderCount;

    /// <summary>
    ///     The first <c>Connection</c> header line, including its CRLF, or <c>(-1, 0)</c> when the head carries none.
    ///     Recorded while the head is scanned so a close response rewrites that line without searching the head again.
    /// </summary>
    public int ConnectionLineOffset;
    public int ConnectionLineLength;

    /// <summary>How many <c>Connection</c> header lines the head carries, so a duplicate is not half-removed.</summary>
    public int ConnectionLineCount;
}

internal struct H1FlatRewrite
{
    public bool ToOriginForm;
    public string? AbsolutePrefix;
    public string? HostOverride;
    public byte[]? HostOverrideBytes;
    public string? ProxyAuthorizationValue;
    public bool StripConnection;
    public bool StripProxyHeaders;
    public bool ForceHttp11;
    public bool AddKeepAlive;
    public bool StripHopByHop;
}

/// <summary>
///     HTTP/1 wire scanner and single-write assembler shared by the flat relay.
/// </summary>
internal static partial class H1FlatWireRelay
{
    private const string KeepAlive = "keep-alive";

    internal const int MaxFlatBodyBytes = 65536;

    /// <summary>
    /// Bytes copied in one streaming write. Four TLS 1.3 records of 16,362 bytes
    /// (plaintext plus the 22-byte record) are 65,448 bytes and seal into one 65,536-byte send.
    /// </summary>
    internal const int StreamChunkBytes = 65448;

    private static ReadOnlySpan<byte> HeaderTerminator => "\r\n\r\n"u8;

    internal static H1FlatRequestHead TryScanRequestHead(ReadOnlySpan<byte> data)
    {
        var head = new H1FlatRequestHead
        {
            ContentLength = -1,
            HostValueOffset = -1,
            ConnectionLineOffset = -1,
            Kind = H1FlatHeadKind.NeedMore,
        };

        if (!TryLocateHead(data, out var headLength))
        {
            head.Kind = ContainsBareLf(data) ? H1FlatHeadKind.Fallback : H1FlatHeadKind.NeedMore;
            return head;
        }

        head.HeadLength = headLength;
        if (!TryParseRequestLine(data, ref head) || !TryWalkRequestHeaders(data, ref head))
        {
            head.Kind = H1FlatHeadKind.Fallback;
            return head;
        }

        var method = data.Slice(head.MethodOffset, head.MethodLength);
        if (!MethodAllowed(method, out var idempotent, out var isHead))
        {
            head.Kind = H1FlatHeadKind.Fallback;
            return head;
        }

        head.IsIdempotent = idempotent;
        head.IsHead = isHead;
        if (!idempotent && head.IsHttp10 && head.ContentLength < 0)
        {
            head.Kind = H1FlatHeadKind.Fallback;
            return head;
        }

        if (head.IsHttp10 && !head.ConnectionKeepAlive)
            head.CloseAfter = true;

        head.Kind = H1FlatHeadKind.Ready;
        return head;
    }

    internal static H1FlatResponseHead TryScanResponseHead(ReadOnlySpan<byte> data)
    {
        var head = new H1FlatResponseHead
        {
            ContentLength = -1,
            ConnectionLineOffset = -1,
            Kind = H1FlatHeadKind.NeedMore,
        };

        if (!TryLocateHead(data, out var headLength))
        {
            head.Kind = ContainsBareLf(data) ? H1FlatHeadKind.Fallback : H1FlatHeadKind.NeedMore;
            return head;
        }

        head.HeadLength = headLength;
        if (!TryParseStatusLine(data, ref head) || !TryWalkResponseHeaders(data, ref head))
        {
            head.Kind = H1FlatHeadKind.Fallback;
            return head;
        }

        head.IsInterim = head.StatusCode is >= 100 and < 200;
        head.Kind = H1FlatHeadKind.Ready;
        return head;
    }

    internal static async ValueTask WriteWireRequestAsync(
        Stream destination,
        ReadOnlyMemory<byte> buffered,
        ReadOnlyMemory<byte> bodyTail,
        H1FlatRequestHead head,
        H1FlatRewrite rewrite,
        CancellationToken cancellationToken,
        Http.HeaderWirePatch patch = default)
    {
        var bodyLength = head.ContentLength < 0 ? 0 : (int)head.ContentLength;
        var inBuffer = buffered.Length - head.HeadLength;
        if (inBuffer < 0)
            inBuffer = 0;
        if (inBuffer > bodyLength)
            inBuffer = bodyLength;

        if (patch.IsEmpty && bodyTail.IsEmpty && !NeedsRequestRewrite(head, rewrite) && head.HeadLength + bodyLength <= MaxFlatBodyBytes
            && buffered.Length >= head.HeadLength + bodyLength)
        {
            await destination.WriteAsync(buffered.Slice(0, head.HeadLength + bodyLength), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!patch.IsEmpty)
        {
            var merged = MergeRewrite(patch, head, rewrite, buffered.Span);
            var splicedNeed = head.HeadLength + bodyLength + merged.EstimateExtra() + 64;
            var spliced = ArrayPool<byte>.Shared.Rent(splicedNeed);
            try
            {
                var count = merged.Write(spliced, buffered.Span, head.HeadLength, bodyTail.Span, bodyLength, inBuffer);
                if (count > 0)
                {
                    await destination.WriteAsync(spliced.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(spliced);
            }
        }

        var extra = EstimateRewriteExtra(rewrite);
        var rented = ArrayPool<byte>.Shared.Rent(head.HeadLength + bodyLength + extra + 64);
        try
        {
            var written = AssembleRequest(rented, buffered.Span, bodyTail.Span, head, rewrite, bodyLength, inBuffer);
            await destination.WriteAsync(rented.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static async ValueTask WriteWireResponseAsync(
        Stream destination,
        ReadOnlyMemory<byte> buffered,
        ReadOnlyMemory<byte> bodyTail,
        CancellationToken cancellationToken)
    {
        if (bodyTail.IsEmpty)
        {
            if (!buffered.IsEmpty)
                await destination.WriteAsync(buffered, cancellationToken).ConfigureAwait(false);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(buffered.Length + bodyTail.Length);
        try
        {
            buffered.CopyTo(rented);
            bodyTail.CopyTo(rented.AsMemory(buffered.Length));
            await destination.WriteAsync(rented.AsMemory(0, buffered.Length + bodyTail.Length), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryLocateHead(ReadOnlySpan<byte> data, out int headLength)
    {
        headLength = 0;
        var term = data.IndexOf(HeaderTerminator);
        if (term < 0)
            return false;

        if (ContainsBareLf(data.Slice(0, term)))
            return false;

        headLength = term + 4;
        return true;
    }

    private static bool ContainsBareLf(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != (byte)'\n')
                continue;
            if (i == 0 || data[i - 1] != (byte)'\r')
                return true;
        }

        return false;
    }

    private static bool TryParseRequestLine(ReadOnlySpan<byte> data, ref H1FlatRequestHead head)
    {
        var lineEnd = data.IndexOf("\r\n"u8);
        if (lineEnd <= 0)
            return false;

        var line = data.Slice(0, lineEnd);
        var sp1 = line.IndexOf((byte)' ');
        if (sp1 <= 0)
            return false;

        var sp2 = line.Slice(sp1 + 1).IndexOf((byte)' ');
        if (sp2 < 0)
            return false;

        sp2 += sp1 + 1;
        if (sp2 + 1 >= line.Length)
            return false;

        head.MethodOffset = 0;
        head.MethodLength = sp1;
        head.TargetOffset = sp1 + 1;
        head.TargetLength = sp2 - sp1 - 1;
        head.VersionOffset = sp2 + 1;
        head.VersionLength = line.Length - (sp2 + 1);
        if (head.TargetLength <= 0 || head.VersionLength <= 0)
            return false;

        var version = line.Slice(head.VersionOffset, head.VersionLength);
        if (version.SequenceEqual("HTTP/1.0"u8))
            head.IsHttp10 = true;
        else if (!version.SequenceEqual("HTTP/1.1"u8))
            return false;

        return line.Slice(sp1 + 1, sp2 - sp1 - 1).IndexOf((byte)' ') < 0;
    }

    private static bool TryParseStatusLine(ReadOnlySpan<byte> data, ref H1FlatResponseHead head)
    {
        var lineEnd = data.IndexOf("\r\n"u8);
        if (lineEnd < 12)
            return false;

        var line = data.Slice(0, lineEnd);
        if (line.StartsWith("HTTP/1.0"u8))
            head.CloseAfter = true;
        else if (!line.StartsWith("HTTP/1.1"u8))
            return false;

        if (line.Length < 12 || line[8] != (byte)' ')
            return false;

        var status = line.Slice(9, 3);
        if (!TryParseThreeDigits(status, out var code))
            return false;

        head.StatusCode = code;
        return true;
    }

    private static bool TryWalkRequestHeaders(ReadOnlySpan<byte> data, ref H1FlatRequestHead head)
    {
        var pos = data.IndexOf("\r\n"u8);
        if (pos < 0)
            return false;

        pos += 2;
        var end = head.HeadLength - 2;
        long? contentLength = null;
        var headerCount = 0;
        while (pos < end)
        {
            if (pos < data.Length && (data[pos] == (byte)' ' || data[pos] == (byte)'\t'))
                return false;

            var next = data.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                return false;

            var line = data.Slice(pos, next);
            if (!TrySplitHeader(line, out var name, out var value))
                return false;

            headerCount++;
            if (NameIs(name, "content-length"u8))
            {
                if (!TryParseContentLength(value, out var parsed))
                    return false;
                if (contentLength is { } existing && existing != parsed)
                    return false;
                contentLength = parsed;
            }
            else if (NameIs(name, "transfer-encoding"u8))
            {
                if (!TryFinalChunked(value, out var chunked) || !chunked)
                    return false;
                head.IsChunked = true;
            }
            else if (NameIs(name, "upgrade"u8))
            {
                // A WebSocket upgrade is relayed raw on this path, but only when websocket is the whole
                // of the Upgrade field. Any other protocol named alongside it (h2c is the notable one)
                // is a switch this relay does not carry, because the session path owns that handshake
                // object graph.
                if (!IsOnlyToken(value, "websocket"u8))
                    return false;
                head.UpgradeWebSocket = true;
            }
            else if (NameIs(name, "expect"u8))
            {
                if (ContainsToken(value, "100-continue"u8))
                    return false;
            }
            else if (NameIs(name, "connection"u8))
            {
                if (!ApplyConnection(value, data, pos, ref head))
                    return false;

                // Remember where this line lives so a cleartext relay can reproduce the session path's removal of it
                // without searching the head again per request.
                if (head.ConnectionLineCount == 0)
                {
                    head.ConnectionLineOffset = pos;
                    head.ConnectionLineLength = next + 2;
                }

                head.ConnectionLineCount++;
            }
            else if (NameIs(name, "host"u8) && head.HostValueOffset < 0)
            {
                head.HostValueOffset = pos + name.Length + 1;
                var valueStart = SkipOws(line.Slice(name.Length + 1));
                head.HostValueOffset = pos + name.Length + 1 + valueStart;
                head.HostValueLength = value.Length;
            }

            pos += next + 2;
        }

        if (head.IsChunked)
        {
            if (contentLength != null)
                return false;
            head.ContentLength = -1;
        }
        else if (contentLength is { } length)
        {
            head.ContentLength = length;
        }

        // A Connection: upgrade token with no Upgrade field (or a non-WebSocket one, already rejected
        // above) is not a shape this relay carries; leave it to the session path.
        if (head.HasUpgrade && !head.UpgradeWebSocket)
            return false;

        head.HeaderCount = headerCount;
        return true;
    }

    private static bool TryWalkResponseHeaders(ReadOnlySpan<byte> data, ref H1FlatResponseHead head)
    {
        var pos = data.IndexOf("\r\n"u8);
        if (pos < 0)
            return false;

        pos += 2;
        var end = head.HeadLength - 2;
        long? contentLength = null;
        var chunked = false;
        var headerCount = 0;
        while (pos < end)
        {
            if (pos < data.Length && (data[pos] == (byte)' ' || data[pos] == (byte)'\t'))
                return false;

            var next = data.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                return false;

            var line = data.Slice(pos, next);
            if (!TrySplitHeader(line, out var name, out var value))
                return false;

            headerCount++;
            if (NameIs(name, "content-length"u8))
            {
                if (!TryParseContentLength(value, out var parsed))
                    return false;
                if (contentLength is { } existing && existing != parsed)
                    return false;
                contentLength = parsed;
            }
            else if (NameIs(name, "transfer-encoding"u8))
            {
                if (!TryFinalChunked(value, out chunked))
                    return false;
            }
            else if (NameIs(name, "connection"u8))
            {
                if (head.ConnectionLineCount == 0)
                {
                    head.ConnectionLineOffset = pos;
                    head.ConnectionLineLength = next + 2;
                }

                head.ConnectionLineCount++;
                if (ContainsToken(value, "close"u8))
                    head.CloseAfter = true;
                if (ContainsToken(value, "keep-alive"u8))
                    head.CloseAfter = false;
            }

            pos += next + 2;
        }

        if (chunked)
        {
            head.IsChunked = true;
            head.ContentLength = -1;
        }
        else if (contentLength is { } length)
        {
            head.ContentLength = length;
        }

        head.HeaderCount = headerCount;
        return true;
    }

    private static bool ApplyConnection(ReadOnlySpan<byte> value, ReadOnlySpan<byte> data, int lineOffset, ref H1FlatRequestHead head)
    {
        head.HasConnection = true;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i != value.Length && value[i] != (byte)',')
                continue;

            var token = TrimOws(value.Slice(start, i - start));
            start = i + 1;
            if (token.IsEmpty)
                continue;

            if (NameIs(token, "close"u8))
            {
                head.CloseAfter = true;
                continue;
            }

            if (NameIs(token, "keep-alive"u8))
            {
                head.ConnectionKeepAlive = true;
                continue;
            }

            if (NameIs(token, "upgrade"u8))
            {
                // The token is only meaningful together with an Upgrade header, which decides whether
                // this is a protocol switch the relay can carry (see TryWalkRequestHeaders).
                head.HasUpgrade = true;
                continue;
            }

            if (!RememberHop(token, value, data, lineOffset, ref head))
                return false;
        }

        return true;
    }

    private static bool RememberHop(ReadOnlySpan<byte> token, ReadOnlySpan<byte> value, ReadOnlySpan<byte> data, int lineOffset, ref H1FlatRequestHead head)
    {
        if (head.HopCount >= 4)
            return false;

        var valueStart = data.Slice(lineOffset).IndexOf((byte)':');
        if (valueStart < 0)
            return false;

        var rawValue = data.Slice(lineOffset + valueStart + 1);
        var absolute = lineOffset + valueStart + 1 + SkipOws(rawValue) + OffsetOf(value, token);
        var index = head.HopCount++;
        switch (index)
        {
            case 0:
                head.Hop0Offset = absolute;
                head.Hop0Length = token.Length;
                break;
            case 1:
                head.Hop1Offset = absolute;
                head.Hop1Length = token.Length;
                break;
            case 2:
                head.Hop2Offset = absolute;
                head.Hop2Length = token.Length;
                break;
            default:
                head.Hop3Offset = absolute;
                head.Hop3Length = token.Length;
                break;
        }

        return true;
    }

    private static int OffsetOf(ReadOnlySpan<byte> outer, ReadOnlySpan<byte> inner)
    {
        if (inner.IsEmpty)
            return 0;

        var found = outer.IndexOf(inner);
        return found < 0 ? 0 : found;
    }

    internal static bool MethodAllowed(ReadOnlySpan<byte> method, out bool idempotent, out bool isHead)
    {
        idempotent = false;
        isHead = false;
        if (NameIs(method, "get"u8) || NameIs(method, "options"u8) || NameIs(method, "delete"u8))
        {
            idempotent = true;
            return true;
        }

        if (NameIs(method, "head"u8))
        {
            idempotent = true;
            isHead = true;
            return true;
        }

        return NameIs(method, "post"u8) || NameIs(method, "put"u8);
    }

    private static bool TrySplitHeader(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        name = default;
        value = default;
        var colon = line.IndexOf((byte)':');
        if (colon <= 0)
            return false;

        for (var i = 0; i < colon; i++)
        {
            if (!IsToken(line[i]))
                return false;
        }

        name = line.Slice(0, colon);
        var raw = line.Slice(colon + 1);
        var skip = SkipOws(raw);
        var end = raw.Length;
        while (end > skip && (raw[end - 1] == (byte)' ' || raw[end - 1] == (byte)'\t'))
            end--;
        value = raw.Slice(skip, end - skip);
        return true;
    }

    private static int SkipOws(ReadOnlySpan<byte> value)
    {
        var i = 0;
        while (i < value.Length && (value[i] == (byte)' ' || value[i] == (byte)'\t'))
            i++;
        return i;
    }

    private static ReadOnlySpan<byte> TrimOws(ReadOnlySpan<byte> value)
    {
        var skip = SkipOws(value);
        var end = value.Length;
        while (end > skip && (value[end - 1] == (byte)' ' || value[end - 1] == (byte)'\t'))
            end--;
        return value.Slice(skip, end - skip);
    }

    private static bool TryParseContentLength(ReadOnlySpan<byte> value, out long parsed)
    {
        parsed = 0;
        if (value.IsEmpty)
            return false;

        long? agreed = null;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i != value.Length && value[i] != (byte)',')
                continue;

            if (!TryParseDigits(TrimOws(value.Slice(start, i - start)), out var token))
                return false;
            if (agreed is { } existing && existing != token)
                return false;
            agreed = token;
            start = i + 1;
        }

        if (agreed is not { } finalValue)
            return false;

        parsed = finalValue;
        return true;
    }

    private static bool TryParseDigits(ReadOnlySpan<byte> token, out long value)
    {
        value = 0;
        if (token.IsEmpty)
            return false;

        long acc = 0;
        for (var i = 0; i < token.Length; i++)
        {
            var b = token[i];
            if ((uint)(b - (byte)'0') > 9)
                return false;
            acc = acc * 10 + (b - (byte)'0');
            if (acc < 0)
                return false;
        }

        value = acc;
        return true;
    }

    private static bool TryParseThreeDigits(ReadOnlySpan<byte> token, out int value)
    {
        value = 0;
        if (token.Length != 3)
            return false;
        if (!TryParseDigits(token, out var parsed))
            return false;
        value = (int)parsed;
        return true;
    }

    private static bool TryFinalChunked(ReadOnlySpan<byte> value, out bool chunked)
    {
        chunked = false;
        var start = 0;
        var any = false;
        var lastChunked = false;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i != value.Length && value[i] != (byte)',')
                continue;

            var token = TrimOws(value.Slice(start, i - start));
            start = i + 1;
            if (token.IsEmpty)
                continue;
            any = true;
            lastChunked = NameIs(token, "chunked"u8);
            if (!lastChunked)
            {
                chunked = false;
                return false;
            }
        }

        chunked = any && lastChunked;
        return chunked;
    }

    private static bool ContainsToken(ReadOnlySpan<byte> value, ReadOnlySpan<byte> token)
    {
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i != value.Length && value[i] != (byte)',')
                continue;
            if (NameIs(TrimOws(value.Slice(start, i - start)), token))
                return true;
            start = i + 1;
        }

        return false;
    }

    /// <summary>
    ///     True when <paramref name="value"/> names <paramref name="token"/> and nothing else. A protocol
    ///     switch is only this relay's to carry when it is the single item in the field: an Upgrade naming
    ///     h2c as well needs the session path, even if websocket is present too.
    /// </summary>
    private static bool IsOnlyToken(ReadOnlySpan<byte> value, ReadOnlySpan<byte> token)
    {
        var seen = false;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i != value.Length && value[i] != (byte)',')
                continue;
            var candidate = TrimOws(value.Slice(start, i - start));
            start = i + 1;
            if (candidate.IsEmpty)
                continue;
            if (!NameIs(candidate, token))
                return false;
            seen = true;
        }

        return seen;
    }

    private static bool IsToken(byte value)
    {
        if ((uint)(value - (byte)'0') <= 9 || (uint)(value - (byte)'A') <= 25 || (uint)(value - (byte)'a') <= 25)
            return true;

        return value is (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'&' or (byte)'\'' or (byte)'*'
            or (byte)'+' or (byte)'-' or (byte)'.' or (byte)'^' or (byte)'_' or (byte)'`' or (byte)'|' or (byte)'~';
    }

    internal static bool NameIs(ReadOnlySpan<byte> name, ReadOnlySpan<byte> lower)
    {
        if (name.Length != lower.Length)
            return false;

        for (var i = 0; i < name.Length; i++)
        {
            var b = name[i];
            if ((uint)(b - (byte)'A') <= 25)
                b = (byte)(b + 32);
            if (b != lower[i])
                return false;
        }

        return true;
    }

    private static Http.HeaderWirePatch MergeRewrite(
        Http.HeaderWirePatch patch,
        in H1FlatRequestHead head,
        in H1FlatRewrite rewrite,
        ReadOnlySpan<byte> message)
    {
        if (rewrite.HostOverride != null && !patch.Contains("Host"))
            patch.TrySet("Host", rewrite.HostOverride);
        if (rewrite.StripConnection)
        {
            patch.TryRemove("Connection");
            for (var i = 0; i < head.HopCount; i++)
            {
                var hop = head.HopName(i, message);
                if (!hop.IsEmpty)
                    patch.TryRemove(Latin1(hop));
            }
        }

        if (rewrite.StripProxyHeaders)
        {
            patch.TryRemove("Proxy-Connection");
            patch.TryRemove("Proxy-Authorization");
        }

        if (rewrite.AddKeepAlive && !patch.Contains("Connection"))
            patch.TrySet("Connection", KeepAlive);
        if (rewrite.ProxyAuthorizationValue != null)
        {
            patch.TrySet("Proxy-Connection", KeepAlive);
            patch.TrySet("Proxy-Authorization", rewrite.ProxyAuthorizationValue);
        }

        if (patch.TargetOverride == null && (rewrite.ToOriginForm || rewrite.AbsolutePrefix != null) &&
            head.TargetLength > 0 && head.TargetOffset >= 0 && head.TargetOffset + head.TargetLength <= message.Length)
        {
            var target = message.Slice(head.TargetOffset, head.TargetLength);
            if (rewrite.AbsolutePrefix != null && !IsAbsoluteHttp(target))
            {
                var path = Latin1(target);
                patch.TargetOverride = path.Length > 0 && path[0] == '/'
                    ? rewrite.AbsolutePrefix + path
                    : rewrite.AbsolutePrefix + "/" + path;
            }
            else if (rewrite.ToOriginForm)
            {
                patch.TargetOverride = Latin1(OriginFormPath(target));
            }
        }

        if (rewrite.ForceHttp11 && patch.VersionOverride == null)
            patch.VersionOverride = "HTTP/1.1";
        return patch;
    }

    private static string Latin1(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return string.Empty;
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
            chars[i] = (char)bytes[i];
        return new string(chars);
    }

    internal static bool TrySpliceResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> message,
        int headLength,
        int bodyLength,
        in Http.HeaderWirePatch patch,
        out int written)
    {
        written = 0;
        if (patch.IsEmpty)
            return false;
        var inBuffer = message.Length - headLength;
        if (inBuffer < 0)
            inBuffer = 0;
        if (bodyLength >= 0 && inBuffer > bodyLength)
            inBuffer = bodyLength;
        var count = patch.Write(destination, message, headLength, ReadOnlySpan<byte>.Empty, bodyLength < 0 ? 0 : bodyLength, inBuffer);
        if (count < 0)
            return false;
        written = count;
        return true;
    }

    internal static bool NeedsRequestRewrite(in H1FlatRequestHead head, in H1FlatRewrite rewrite) =>
        rewrite.ToOriginForm || rewrite.AbsolutePrefix != null || rewrite.HostOverride != null
        || rewrite.HostOverrideBytes != null
        || rewrite.ProxyAuthorizationValue != null || rewrite.StripConnection || rewrite.StripProxyHeaders
        || rewrite.ForceHttp11 || rewrite.AddKeepAlive || (rewrite.StripHopByHop && head.HopCount > 0);

    internal static bool IsHostOnlyRewrite(in H1FlatRequestHead head, in H1FlatRewrite rewrite) =>
        rewrite.HostOverrideBytes is { Length: > 0 }
        && !rewrite.ToOriginForm
        && rewrite.AbsolutePrefix == null
        && rewrite.ProxyAuthorizationValue == null
        && !rewrite.StripConnection
        && !rewrite.StripProxyHeaders
        && !rewrite.ForceHttp11
        && !rewrite.AddKeepAlive
        && !(rewrite.StripHopByHop && head.HopCount > 0);

    internal static bool HostBytesEqual(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        if (actual.Length != expected.Length)
            return false;

        for (var i = 0; i < actual.Length; i++)
        {
            var left = actual[i];
            var right = expected[i];
            if ((uint)(left - (byte)'A') <= 25)
                left = (byte)(left + 32);
            if ((uint)(right - (byte)'A') <= 25)
                right = (byte)(right + 32);
            if (left != right)
                return false;
        }

        return true;
    }

    internal static int SpliceHostValue(
        Span<byte> destination,
        ReadOnlySpan<byte> message,
        int hostOffset,
        int hostLength,
        ReadOnlySpan<byte> hostBytes)
    {
        message.Slice(0, hostOffset).CopyTo(destination);
        hostBytes.CopyTo(destination.Slice(hostOffset));
        var rest = message.Slice(hostOffset + hostLength);
        rest.CopyTo(destination.Slice(hostOffset + hostBytes.Length));
        return hostOffset + hostBytes.Length + rest.Length;
    }

    private static int EstimateRewriteExtra(in H1FlatRewrite rewrite)
    {
        var extra = 64;
        if (rewrite.AbsolutePrefix != null)
            extra += rewrite.AbsolutePrefix.Length;
        if (rewrite.HostOverride != null)
            extra += rewrite.HostOverride.Length + 8;
        if (rewrite.ProxyAuthorizationValue != null)
            extra += rewrite.ProxyAuthorizationValue.Length + 32;
        return extra;
    }

    private static int AssembleRequest(
        byte[] destination,
        ReadOnlySpan<byte> buffered,
        ReadOnlySpan<byte> bodyTail,
        H1FlatRequestHead head,
        H1FlatRewrite rewrite,
        int bodyLength,
        int bodyInBuffer)
    {
        var written = 0;
        written += WriteRequestLine(destination.AsSpan(written), buffered, head, rewrite);
        var pos = buffered.IndexOf("\r\n"u8);
        if (pos < 0)
            return written;
        pos += 2;
        var end = head.HeadLength - 2;
        while (pos < end && pos < buffered.Length)
        {
            var next = buffered.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                break;

            var line = buffered.Slice(pos, next);
            if (!SkipHeaderLine(line, buffered, head, rewrite))
            {
                if (rewrite.HostOverride != null && TryHeaderName(line, out var name) && NameIs(name, "host"u8))
                    written += WriteAsciiLine(destination.AsSpan(written), line.Slice(0, name.Length), ": ", rewrite.HostOverride);
                else
                    written += CopyLine(destination.AsSpan(written), buffered.Slice(pos, next + 2));
            }

            pos += next + 2;
        }

        if (rewrite.HostOverride != null && head.HostValueOffset < 0)
            written += WriteAsciiLine(destination.AsSpan(written), "Host"u8, ": ", rewrite.HostOverride);

        if (rewrite.AddKeepAlive)
            written += WriteAsciiLine(destination.AsSpan(written), "Connection"u8, ": ", KeepAlive);

        if (rewrite.ProxyAuthorizationValue != null)
        {
            written += WriteAsciiLine(destination.AsSpan(written), "Proxy-Connection"u8, ": ", KeepAlive);
            written += WriteAsciiLine(destination.AsSpan(written), "Proxy-Authorization"u8, ": ", rewrite.ProxyAuthorizationValue);
        }

        written += CopyLine(destination.AsSpan(written), "\r\n"u8);
        if (bodyInBuffer > 0)
        {
            buffered.Slice(head.HeadLength, bodyInBuffer).CopyTo(destination.AsSpan(written));
            written += bodyInBuffer;
        }

        if (!bodyTail.IsEmpty)
        {
            var tailCount = Math.Min(bodyTail.Length, Math.Max(0, bodyLength - bodyInBuffer));
            bodyTail.Slice(0, tailCount).CopyTo(destination.AsSpan(written));
            written += tailCount;
        }

        return written;
    }

    private static int WriteRequestLine(Span<byte> destination, ReadOnlySpan<byte> buffered, H1FlatRequestHead head, H1FlatRewrite rewrite)
    {
        var lineEnd = buffered.IndexOf("\r\n"u8);
        if (lineEnd < 0)
            lineEnd = buffered.Length;
        var rewriteLine = rewrite.ToOriginForm || rewrite.AbsolutePrefix != null || rewrite.ForceHttp11;
        if (!rewriteLine)
            return CopyLine(destination, buffered.Slice(0, Math.Min(buffered.Length, lineEnd + 2)));

        var method = buffered.Slice(head.MethodOffset, head.MethodLength);
        var target = buffered.Slice(head.TargetOffset, head.TargetLength);
        var written = CopyLine(destination, method);
        destination[written++] = (byte)' ';
        written += WriteTarget(destination.Slice(written), target, rewrite);
        destination[written++] = (byte)' ';
        if (rewrite.ForceHttp11)
            written += CopyLine(destination.Slice(written), "HTTP/1.1"u8);
        else
            written += CopyLine(destination.Slice(written), buffered.Slice(head.VersionOffset, head.VersionLength));
        destination[written++] = (byte)'\r';
        destination[written++] = (byte)'\n';
        return written;
    }

    private static int WriteTarget(Span<byte> destination, ReadOnlySpan<byte> target, H1FlatRewrite rewrite)
    {
        if (rewrite.AbsolutePrefix != null && !IsAbsoluteHttp(target))
        {
            var prefix = Encoding.ASCII.GetBytes(rewrite.AbsolutePrefix);
            prefix.CopyTo(destination);
            if (target.Length > 0 && target[0] != (byte)'/')
            {
                destination[prefix.Length] = (byte)'/';
                target.CopyTo(destination.Slice(prefix.Length + 1));
                return prefix.Length + 1 + target.Length;
            }

            target.CopyTo(destination.Slice(prefix.Length));
            return prefix.Length + target.Length;
        }

        if (rewrite.ToOriginForm)
        {
            var path = OriginFormPath(target);
            path.CopyTo(destination);
            return path.Length;
        }

        target.CopyTo(destination);
        return target.Length;
    }

    internal static bool IsAbsoluteHttp(ReadOnlySpan<byte> target) =>
        target.Length >= 7 && NameIs(target.Slice(0, 7), "http://"u8);

    internal static ReadOnlySpan<byte> OriginFormPath(ReadOnlySpan<byte> target)
    {
        if (!IsAbsoluteHttp(target))
            return target.Length == 0 ? "/"u8 : target;

        var rest = target.Slice(7);
        var slash = rest.IndexOf((byte)'/');
        if (slash < 0)
            return "/"u8;
        var path = rest.Slice(slash);
        return path.Length == 0 ? "/"u8 : path;
    }

    private static bool SkipHeaderLine(ReadOnlySpan<byte> line, ReadOnlySpan<byte> buffered, H1FlatRequestHead head, H1FlatRewrite rewrite)
    {
        if (!TryHeaderName(line, out var name))
            return false;

        if (rewrite.StripConnection && NameIs(name, "connection"u8))
            return true;
        if (rewrite.StripProxyHeaders && (NameIs(name, "proxy-connection"u8) || NameIs(name, "proxy-authorization"u8)))
            return true;
        if (!rewrite.StripHopByHop || head.HopCount == 0)
            return false;

        for (var i = 0; i < head.HopCount; i++)
        {
            var hop = head.HopName(i, buffered);
            if (NameEquals(name, hop))
                return true;
        }

        return false;
    }

    private static bool NameEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
            return false;

        for (var i = 0; i < left.Length; i++)
        {
            var a = left[i];
            var b = right[i];
            if ((uint)(a - (byte)'A') <= 25)
                a = (byte)(a + 32);
            if ((uint)(b - (byte)'A') <= 25)
                b = (byte)(b + 32);
            if (a != b)
                return false;
        }

        return true;
    }

    private static bool TryHeaderName(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name)
    {
        var colon = line.IndexOf((byte)':');
        if (colon <= 0)
        {
            name = default;
            return false;
        }

        name = line.Slice(0, colon);
        return true;
    }

    private static int WriteAsciiLine(Span<byte> destination, ReadOnlySpan<byte> name, string separator, string value)
    {
        var written = CopyLine(destination, name);
        written += CopyAscii(destination.Slice(written), separator);
        written += CopyAscii(destination.Slice(written), value);
        destination[written++] = (byte)'\r';
        destination[written++] = (byte)'\n';
        return written;
    }

    private static int CopyAscii(Span<byte> destination, string value)
    {
        var count = Encoding.ASCII.GetBytes(value, destination);
        return count;
    }

    private static int CopyLine(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        source.CopyTo(destination);
        return source.Length;
    }
}
