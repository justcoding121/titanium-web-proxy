using System;
using System.Buffers;
using System.Buffers.Text;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Reads one origin HTTP/1 response head in a single fill when the bytes are already buffered,
///     checks framing, and writes <c>:status</c> plus the kept headers straight into a static/literal
///     HPACK block. No <see cref="Titanium.Web.Proxy.Http.Response"/> and no header collection.
/// </summary>
internal static class H2H1HpackResponseReader
{
    internal const int MaxCoalescedBody = 65536;

    internal readonly struct HeaderRead
    {
        public bool Ok { get; init; }
        public bool FramingError { get; init; }
        public bool Cancelled { get; init; }
        public string? Error { get; init; }
        public int StatusCode { get; init; }
        public bool IsInterim { get; init; }
        public long ContentLength { get; init; }
        public bool IsChunked { get; init; }
        public bool ConnectionClose { get; init; }
        public byte[]? Hpack { get; init; }
        public int HpackLength { get; init; }
    }

    internal readonly struct BodyCapture
    {
        public bool Complete { get; init; }
        public byte[]? Buffer { get; init; }
        public int Length { get; init; }
        public bool Pooled { get; init; }
    }

    internal static async System.Threading.Tasks.ValueTask<HeaderRead> ReadHeadersAsync(
        HttpStream origin,
        HeaderWirePatch responsePatch,
        System.Threading.CancellationToken cancellationToken)
    {
        while (true)
        {
            var window = origin.UnreadSpan;
            var parsed = TryParse(window, responsePatch, out var consumed, out var read);
            if (parsed == ParseKind.Ok)
            {
                origin.ConsumeUnread(consumed);
                return read;
            }

            if (parsed == ParseKind.Error)
                return read;

            if (!origin.HasFillRoom && origin.UnreadCount > 0)
            {
                return Error("HTTP/1 origin response headers did not fit in the read window.");
            }

            var fill = await origin.FillBufferWithResultAsync(cancellationToken).ConfigureAwait(false);
            if (fill == BufferFillResult.Cancelled)
                return new HeaderRead { Cancelled = true };
            if (fill == BufferFillResult.GotData)
                continue;

            return Error(origin.UnreadCount == 0
                ? "HTTP/1 origin closed before the response status line."
                : "HTTP/1 origin closed before the response header block ended.");
        }
    }

    /// <summary>
    ///     Copies a known-length body that is already fully buffered, or fills the remainder into one
    ///     pooled buffer. <paramref name="length"/> must be between 0 and <see cref="MaxCoalescedBody"/>.
    /// </summary>
    internal static async System.Threading.Tasks.ValueTask<BodyCapture> CaptureKnownBodyAsync(
        HttpStream origin,
        int length,
        System.Threading.CancellationToken cancellationToken)
    {
        if (length < 0 || length > MaxCoalescedBody)
            return default;

        if (length == 0)
            return new BodyCapture { Complete = true, Buffer = Array.Empty<byte>(), Length = 0 };

        if (origin.UnreadCount >= length)
        {
            var rented = ArrayPool<byte>.Shared.Rent(length);
            origin.UnreadSpan.Slice(0, length).CopyTo(rented);
            origin.ConsumeUnread(length);
            return new BodyCapture { Complete = true, Buffer = rented, Length = length, Pooled = true };
        }

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        var filled = 0;
        var already = Math.Min(origin.UnreadCount, length);
        if (already > 0)
        {
            origin.UnreadSpan.Slice(0, already).CopyTo(buffer);
            origin.ConsumeUnread(already);
            filled = already;
        }

        while (filled < length)
        {
            var n = await origin.ReadAsync(buffer.AsMemory(filled, length - filled), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                return default;
            }

            filled += n;
        }

        return new BodyCapture { Complete = true, Buffer = buffer, Length = length, Pooled = true };
    }

    internal static void ReturnBody(in BodyCapture capture)
    {
        if (capture.Pooled && capture.Buffer != null)
            ArrayPool<byte>.Shared.Return(capture.Buffer);
    }

    internal static void ReturnHpack(in HeaderRead read)
    {
        if (read.Hpack != null)
            ArrayPool<byte>.Shared.Return(read.Hpack);
    }

    private enum ParseKind : byte
    {
        NeedMore = 0,
        Ok = 1,
        Error = 2,
    }

    private static ParseKind TryParse(
        ReadOnlySpan<byte> window,
        HeaderWirePatch responsePatch,
        out int consumed,
        out HeaderRead read)
    {
        consumed = 0;
        read = default;
        if (window.IsEmpty)
            return ParseKind.NeedMore;

        var writer = new BlockWriter();
        try
        {
            long contentLength = -1;
            var sawContentLength = false;
            var isChunked = false;
            var connectionClose = false;
            var statusCode = 0;
            var sawStatus = false;
            var pos = 0;
            var patchUsed = responsePatch.Count == 0
                ? Array.Empty<bool>()
                : new bool[responsePatch.Count];
            Span<byte> lowerScratch = stackalloc byte[128];

            while (true)
            {
                if (!TryNextLine(window, pos, out var next, out var line, out var bareLf, out var needMore))
                {
                    if (bareLf)
                    {
                        read = Error("HTTP/1 origin response used a bare LF.");
                        return ParseKind.Error;
                    }

                    if (needMore)
                        return ParseKind.NeedMore;

                    read = Error("HTTP/1 origin response header block was truncated.");
                    return ParseKind.Error;
                }

                pos = next;
                if (!sawStatus)
                {
                    if (line.Length == 0 || line[0] is (byte)' ' or (byte)'\t')
                    {
                        read = Error("HTTP/1 origin response status line was empty or folded.");
                        return ParseKind.Error;
                    }

                    if (!TryStatus(line, out statusCode, out var statusError))
                    {
                        read = Error(statusError);
                        return ParseKind.Error;
                    }

                    sawStatus = true;
                    WriteStatus(writer, statusCode);
                    continue;
                }

                if (line.Length == 0)
                {
                    WriteUnseenPatch(writer, responsePatch, patchUsed);
                    var hpack = writer.Detach(out var hpackLength);
                    consumed = pos;
                    read = new HeaderRead
                    {
                        Ok = true,
                        StatusCode = statusCode,
                        IsInterim = statusCode is >= 100 and <= 199,
                        ContentLength = contentLength,
                        IsChunked = isChunked,
                        ConnectionClose = connectionClose,
                        Hpack = hpack,
                        HpackLength = hpackLength,
                    };
                    return ParseKind.Ok;
                }

                if (line[0] is (byte)' ' or (byte)'\t')
                {
                    read = Error("HTTP/1 origin response used obsolete line folding.");
                    return ParseKind.Error;
                }

                var colon = line.IndexOf((byte)':');
                if (colon <= 0)
                {
                    read = Error("HTTP/1 origin response header line had no name.");
                    return ParseKind.Error;
                }

                var name = Trim(line.Slice(0, colon));
                var value = Trim(line.Slice(colon + 1));
                if (name.IsEmpty || !IsToken(name))
                {
                    read = Error("HTTP/1 origin response header name is not a token.");
                    return ParseKind.Error;
                }

                Span<byte> lowerBuf = name.Length <= lowerScratch.Length ? lowerScratch.Slice(0, name.Length) : new byte[name.Length];
                Lower(name, lowerBuf);
                var lower = lowerBuf.Slice(0, name.Length);

                if (IsStripped(lower))
                {
                    if (lower.SequenceEqual("connection"u8) && ContainsToken(value, "close"u8))
                        connectionClose = true;
                    if (lower.SequenceEqual("transfer-encoding"u8))
                    {
                        if (!IsExactlyChunked(value))
                        {
                            read = Error("HTTP/1 origin response Transfer-Encoding is not chunked.");
                            return ParseKind.Error;
                        }

                        if (isChunked || sawContentLength)
                        {
                            read = Error("HTTP/1 origin response mixed chunked encoding with another length.");
                            return ParseKind.Error;
                        }

                        isChunked = true;
                    }

                    continue;
                }

                if (lower.SequenceEqual("te"u8))
                {
                    if (!IsTrailers(value))
                    {
                        read = Error("HTTP/1 origin response TE is not trailers.");
                        return ParseKind.Error;
                    }

                    WriteHeader(writer, "te"u8, "trailers"u8, responsePatch, patchUsed);
                    continue;
                }

                if (lower.SequenceEqual("content-length"u8))
                {
                    if (sawContentLength || isChunked || !Utf8Parser.TryParse(value, out long parsedLength, out var used) ||
                        used != value.Length || parsedLength < 0)
                    {
                        read = Error("HTTP/1 origin response Content-Length is duplicated or invalid.");
                        return ParseKind.Error;
                    }

                    sawContentLength = true;
                    contentLength = parsedLength;
                }

                WriteHeader(writer, lower, value, responsePatch, patchUsed);
            }
        }
        finally
        {
            writer?.Dispose();
        }
    }

    private static void WriteUnseenPatch(BlockWriter writer, HeaderWirePatch patch, bool[] used)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            if (used[i])
                continue;
            var op = patch.OpAt(i);
            if (op.Kind == HeaderWireOpKind.Remove || string.IsNullOrEmpty(op.Value))
                continue;
            if (op.Kind is not (HeaderWireOpKind.Set or HeaderWireOpKind.Append))
                continue;
            WriteAsciiHeader(writer, op.Name, op.Value);
        }
    }

    private static void WriteHeader(
        BlockWriter writer,
        ReadOnlySpan<byte> lowerName,
        ReadOnlySpan<byte> value,
        HeaderWirePatch patch,
        bool[] used)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            var op = patch.OpAt(i);
            if (used[i] || !NameEquals(lowerName, op.Name))
                continue;

            used[i] = true;
            if (op.Kind == HeaderWireOpKind.Remove)
                return;
            if (op.Kind == HeaderWireOpKind.Set)
            {
                if (!string.IsNullOrEmpty(op.Value))
                    WriteAsciiHeader(writer, op.Name, op.Value);
                return;
            }

            WriteRawHeader(writer, lowerName, value);
            if (op.Kind == HeaderWireOpKind.Append && !string.IsNullOrEmpty(op.Value))
                WriteAsciiHeader(writer, op.Name, op.Value);
            return;
        }

        WriteRawHeader(writer, lowerName, value);
    }

    private static void WriteAsciiHeader(BlockWriter writer, string name, string value)
    {
        Span<byte> nameBuf = name.Length <= 128 ? stackalloc byte[name.Length] : new byte[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            nameBuf[i] = (byte)(c is >= 'A' and <= 'Z' ? c + 32 : c);
        }

        Span<byte> valueBuf = value.Length <= 256 ? stackalloc byte[value.Length] : new byte[value.Length];
        for (var i = 0; i < value.Length; i++)
            valueBuf[i] = (byte)value[i];

        WriteRawHeader(writer, nameBuf.Slice(0, name.Length), valueBuf.Slice(0, value.Length));
    }

    private static void WriteRawHeader(BlockWriter writer, ReadOnlySpan<byte> lowerName, ReadOnlySpan<byte> value)
    {
        var nameIndex = StaticNameIndex(lowerName);
        if (nameIndex > 0)
            writer.WriteLiteral(nameIndex, value);
        else
            writer.WriteLiteral(lowerName, value);
    }

    private static void WriteStatus(BlockWriter writer, int statusCode)
    {
        var indexed = statusCode switch
        {
            200 => 8,
            204 => 9,
            206 => 10,
            304 => 11,
            400 => 12,
            404 => 13,
            500 => 14,
            _ => 0,
        };
        if (indexed != 0)
        {
            writer.WriteIndexed(indexed);
            return;
        }

        Span<byte> digits = stackalloc byte[3];
        digits[0] = (byte)('0' + (statusCode / 100));
        digits[1] = (byte)('0' + (statusCode / 10 % 10));
        digits[2] = (byte)('0' + (statusCode % 10));
        writer.WriteLiteral(8, digits);
    }

    private static int StaticNameIndex(ReadOnlySpan<byte> lower)
    {
        if (lower.SequenceEqual("content-length"u8)) return 28;
        if (lower.SequenceEqual("content-type"u8)) return 31;
        if (lower.SequenceEqual("date"u8)) return 33;
        if (lower.SequenceEqual("etag"u8)) return 34;
        if (lower.SequenceEqual("location"u8)) return 46;
        if (lower.SequenceEqual("server"u8)) return 54;
        if (lower.SequenceEqual("cache-control"u8)) return 24;
        if (lower.SequenceEqual("last-modified"u8)) return 44;
        if (lower.SequenceEqual("set-cookie"u8)) return 55;
        if (lower.SequenceEqual("content-encoding"u8)) return 26;
        if (lower.SequenceEqual("vary"u8)) return 59;
        if (lower.SequenceEqual("age"u8)) return 21;
        if (lower.SequenceEqual("expires"u8)) return 36;
        if (lower.SequenceEqual("link"u8)) return 45;
        return -1;
    }

    private static bool TryStatus(ReadOnlySpan<byte> line, out int statusCode, out string error)
    {
        statusCode = 0;
        error = string.Empty;
        if (line.Length < 12 || !line.StartsWith("HTTP/1."u8) || line[7] is not ((byte)'0' or (byte)'1') || line[8] != (byte)' ')
        {
            error = "HTTP/1 origin response status line is not HTTP/1.0 or HTTP/1.1.";
            return false;
        }

        if (!IsDigit(line[9]) || !IsDigit(line[10]) || !IsDigit(line[11]))
        {
            error = "HTTP/1 origin response status code is not three digits.";
            return false;
        }

        if (line.Length > 12 && line[12] != (byte)' ')
        {
            error = "HTTP/1 origin response status line is missing the reason separator.";
            return false;
        }

        statusCode = (line[9] - '0') * 100 + (line[10] - '0') * 10 + (line[11] - '0');
        if (statusCode < 100)
        {
            error = "HTTP/1 origin response status code is below 100.";
            return false;
        }

        return true;
    }

    private static bool TryNextLine(
        ReadOnlySpan<byte> window,
        int pos,
        out int next,
        out ReadOnlySpan<byte> line,
        out bool bareLf,
        out bool needMore)
    {
        next = pos;
        line = default;
        bareLf = false;
        needMore = false;
        if (pos > window.Length)
            return false;

        var slice = window.Slice(pos);
        var lf = slice.IndexOf((byte)'\n');
        if (lf < 0)
        {
            needMore = true;
            return false;
        }

        if (lf == 0 || slice[lf - 1] != (byte)'\r')
        {
            bareLf = true;
            return false;
        }

        line = slice.Slice(0, lf - 1);
        next = pos + lf + 1;
        return true;
    }

    private static bool IsStripped(ReadOnlySpan<byte> lower) =>
        lower.SequenceEqual("connection"u8)
        || lower.SequenceEqual("keep-alive"u8)
        || lower.SequenceEqual("proxy-connection"u8)
        || lower.SequenceEqual("transfer-encoding"u8)
        || lower.SequenceEqual("upgrade"u8);

    private static bool IsExactlyChunked(ReadOnlySpan<byte> value)
    {
        var trimmed = Trim(value);
        return trimmed.Length == 7 && AsciiEquals(trimmed, "chunked"u8);
    }

    private static bool IsTrailers(ReadOnlySpan<byte> value)
    {
        var start = 0;
        var saw = false;
        var span = Trim(value);
        while (start <= span.Length)
        {
            var comma = span.Slice(start).IndexOf((byte)',');
            var token = comma < 0 ? span.Slice(start) : span.Slice(start, comma);
            token = Trim(token);
            if (!token.IsEmpty)
            {
                if (!AsciiEquals(token, "trailers"u8))
                    return false;
                saw = true;
            }

            if (comma < 0)
                break;
            start += comma + 1;
        }

        return saw;
    }

    private static bool ContainsToken(ReadOnlySpan<byte> value, ReadOnlySpan<byte> token)
    {
        var start = 0;
        while (start <= value.Length)
        {
            var comma = value.Slice(start).IndexOf((byte)',');
            var piece = comma < 0 ? value.Slice(start) : value.Slice(start, comma);
            if (AsciiEquals(Trim(piece), token))
                return true;
            if (comma < 0)
                return false;
            start += comma + 1;
        }

        return false;
    }

    private static bool IsToken(ReadOnlySpan<byte> name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            if (!IsTchar(name[i]))
                return false;
        }

        return true;
    }

    private static bool IsTchar(byte b) => b is
        (>= (byte)'0' and <= (byte)'9') or
        (>= (byte)'A' and <= (byte)'Z') or
        (>= (byte)'a' and <= (byte)'z') or
        (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'&' or (byte)'\'' or
        (byte)'*' or (byte)'+' or (byte)'-' or (byte)'.' or (byte)'^' or (byte)'_' or
        (byte)'`' or (byte)'|' or (byte)'~';

    private static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

    private static void Lower(ReadOnlySpan<byte> name, Span<byte> dest)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var b = name[i];
            dest[i] = b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;
        }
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

    private static bool AsciiEquals(ReadOnlySpan<byte> value, ReadOnlySpan<byte> lower)
    {
        if (value.Length != lower.Length)
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            var b = value[i];
            if (b is >= (byte)'A' and <= (byte)'Z')
                b = (byte)(b + 32);
            if (b != lower[i])
                return false;
        }

        return true;
    }

    private static bool NameEquals(ReadOnlySpan<byte> lowerName, string name)
    {
        if (lowerName.Length != name.Length)
            return false;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is >= 'A' and <= 'Z')
                c = (char)(c + 32);
            if (lowerName[i] != (byte)c)
                return false;
        }

        return true;
    }

    private static HeaderRead Error(string message) => new() { FramingError = true, Error = message };

    private sealed class BlockWriter : IDisposable
    {
        private byte[]? _buffer;
        private int _length;

        public void WriteIndexed(int index) => WriteInteger(0x80, 7, index);

        public void WriteLiteral(int nameIndex, ReadOnlySpan<byte> value)
        {
            WriteInteger(0x00, 4, nameIndex);
            WriteString(value);
        }

        public void WriteLiteral(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
        {
            WriteInteger(0x00, 4, 0);
            WriteString(name);
            WriteString(value);
        }

        public byte[] Detach(out int length)
        {
            length = _length;
            var buffer = _buffer ?? ArrayPool<byte>.Shared.Rent(0);
            _buffer = null;
            _length = 0;
            return buffer;
        }

        public void Dispose()
        {
            if (_buffer != null)
                ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
        }

        private void WriteString(ReadOnlySpan<byte> value)
        {
            WriteInteger(0x00, 7, value.Length);
            Write(value);
        }

        private void WriteInteger(int mask, int prefixBits, int value)
        {
            var max = (1 << prefixBits) - 1;
            if (value < max)
            {
                WriteByte((byte)(mask | value));
                return;
            }

            WriteByte((byte)(mask | max));
            value -= max;
            while (value >= 128)
            {
                WriteByte((byte)((value & 0x7f) | 0x80));
                value >>= 7;
            }

            WriteByte((byte)value);
        }

        private void Write(ReadOnlySpan<byte> value)
        {
            Ensure(value.Length);
            value.CopyTo(_buffer.AsSpan(_length));
            _length += value.Length;
        }

        private void WriteByte(byte value)
        {
            Ensure(1);
            _buffer![_length++] = value;
        }

        private void Ensure(int count)
        {
            if (_buffer != null && _buffer.Length - _length >= count)
                return;
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(256, _length + count));
            if (_buffer != null)
            {
                _buffer.AsSpan(0, _length).CopyTo(next);
                ArrayPool<byte>.Shared.Return(_buffer);
            }

            _buffer = next;
        }
    }
}
