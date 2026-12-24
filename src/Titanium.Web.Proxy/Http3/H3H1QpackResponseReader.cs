using System;
using System.Buffers.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     H3→H1 fast path: parse origin H1 response headers straight into a QPACK block without a
///     <see cref="Response"/> / <see cref="HeaderCollection"/> graph (CI multiplex gen0 cut).
/// </summary>
internal static class H3H1QpackResponseReader
{
    private const string ConnectionHeaderName = "connection";
    private const string KeepAliveHeaderName = "keep-alive";
    private const string ProxyConnectionHeaderName = "proxy-connection";
    private const string UpgradeHeaderName = "upgrade";

    internal readonly struct Result
    {
        public required byte[] QpackHeaders { get; init; }

        /// <summary>Valid prefix of <see cref="QpackHeaders"/>. A rented buffer may be longer.</summary>
        public int QpackLength { get; init; }

        /// <summary>When true, <see cref="QpackHeaders"/> must be returned to <c>ArrayPool&lt;byte&gt;.Shared</c>.</summary>
        public bool QpackRented { get; init; }

        /// <summary>Content-Length when present; -1 when absent.</summary>
        public long ContentLength { get; init; }
        public bool IsChunked { get; init; }
        public bool ConnectionClose { get; init; }
    }

    /// <summary>
    ///     Parses a complete H1 response head already in <paramref name="head"/> (status line through the
    ///     blank line) into a pooled QPACK block. Used by the one-thread loop so it does not allocate an
    ///     <see cref="HttpStream"/> or round-trip header bytes through strings.
    /// </summary>
    internal static bool TryReadBufferedHead(ReadOnlySpan<byte> head, QpackContext? qpackContext, out Result? result, out int statusCode)
    {
        result = null;
        statusCode = 0;
        var lineEnd = IndexOfCrlf(head);
        if (lineEnd < 0)
            return false;

        var statusLine = head[..lineEnd];
        var sp1 = statusLine.IndexOf((byte)' ');
        if (sp1 < 0 || sp1 + 4 > statusLine.Length)
            return false;
        if (!Utf8Parser.TryParse(statusLine.Slice(sp1 + 1, 3), out statusCode, out _) || statusCode <= 0)
            return false;

        using var builder = QpackEncoder.RentResponseBlockBuilder(statusCode, qpackContext);
        long contentLength = -1;
        var isChunked = false;
        var connectionClose = false;
        var at = lineEnd + 2;
        while (at < head.Length)
        {
            var rest = head[at..];
            var next = IndexOfCrlf(rest);
            if (next < 0)
                return false;
            if (next == 0)
            {
                result = Finish(builder, contentLength, isChunked, connectionClose, default, used: null);
                return result is not null;
            }

            ConsumeLine(rest[..next], builder, ref contentLength, ref isChunked, ref connectionClose,
                alsoPopulate: null, responsePatch: default, used: null);
            at += next + 2;
        }

        return false;
    }

    private static int IndexOfCrlf(ReadOnlySpan<byte> data)
    {
        for (var i = 1; i < data.Length; i++)
        {
            if (data[i] == (byte)'\n' && data[i - 1] == (byte)'\r')
                return i - 1;
        }

        return -1;
    }

    /// <summary>
    ///     Parses a header block that is already in the unread window. False when another read is required,
    ///     so the caller does not enter the async fill path.
    /// </summary>
    internal static bool TryReadBuffered(HttpStream reader, int statusCode, QpackContext? qpackContext, out Result? result)
    {
        using var builder = QpackEncoder.RentResponseBlockBuilder(statusCode, qpackContext);
        long contentLength = -1;
        var isChunked = false;
        var connectionClose = false;
        if (!TryFinishFromBuffer(reader, builder, ref contentLength, ref isChunked, ref connectionClose,
                alsoPopulate: null, responsePatch: default, used: null, out result))
        {
            result = null;
            return false;
        }

        return result is not null;
    }

    internal static async ValueTask<Result?> TryReadAsync(
        HttpStream reader,
        int statusCode,
        QpackContext? qpackContext,
        CancellationToken cancellationToken,
        HeaderCollection? alsoPopulate = null,
        HeaderWirePatch responsePatch = default)
    {
        using var builder = QpackEncoder.RentResponseBlockBuilder(statusCode, qpackContext);
        long contentLength = -1;
        var isChunked = false;
        var connectionClose = false;
        var used = responsePatch.Count == 0 ? null : new bool[responsePatch.Count];

        if (TryFinishFromBuffer(reader, builder, ref contentLength, ref isChunked, ref connectionClose,
                alsoPopulate, responsePatch, used, out var buffered))
            return buffered;

        while (true)
        {
            if (TryFinishFromBuffer(reader, builder, ref contentLength, ref isChunked, ref connectionClose,
                    alsoPopulate, responsePatch, used, out buffered))
                return buffered;

            // Prefer byte-buffer fill + TryConsume on the hot path. When the buffer is full without
            // an LF (or EOF leaves a partial line), fall back to ReadLine spanning (cold path).
            var fill = await reader.FillBufferWithResultAsync(cancellationToken);
            if (fill == BufferFillResult.Cancelled)
                return null;
            if (fill == BufferFillResult.GotData)
                continue;

            if (reader.Available == 0)
                return Finish(builder, contentLength, isChunked, connectionClose, responsePatch, used);

            var (tmpLine, cancelled) = await reader.ReadLineWithResultAsync(cancellationToken);
            if (cancelled)
                return null;
            if (string.IsNullOrEmpty(tmpLine))
                return Finish(builder, contentLength, isChunked, connectionClose, responsePatch, used);
            ConsumeLine(tmpLine, builder, ref contentLength, ref isChunked, ref connectionClose,
                alsoPopulate, responsePatch, used);
        }
    }

    private static bool TryFinishFromBuffer(
        HttpStream reader,
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        ref long contentLength,
        ref bool isChunked,
        ref bool connectionClose,
        HeaderCollection? alsoPopulate,
        HeaderWirePatch responsePatch,
        bool[]? used,
        out Result? result)
    {
        while (reader.TryConsumeHeaderLineFromBuffer(out var emptyLine, out var lineBytes))
        {
            if (emptyLine)
            {
                result = Finish(builder, contentLength, isChunked, connectionClose, responsePatch, used);
                return true;
            }

            ConsumeLine(lineBytes, builder, ref contentLength, ref isChunked, ref connectionClose,
                alsoPopulate, responsePatch, used);
        }

        result = null;
        return false;
    }

    private static Result Finish(
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        long contentLength,
        bool isChunked,
        bool connectionClose,
        in HeaderWirePatch responsePatch,
        bool[]? used)
    {
        if (used != null)
            AppendUnseenResponseOps(builder, responsePatch, used);
        var pooled = builder.FinishPooled();
        return new Result
        {
            QpackHeaders = pooled.Buffer,
            QpackLength = pooled.Length,
            QpackRented = true,
            ContentLength = contentLength,
            IsChunked = isChunked,
            ConnectionClose = connectionClose
        };
    }

    private static void ConsumeLine(
        ReadOnlySpan<byte> tmpLine,
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        ref long contentLength,
        ref bool isChunked,
        ref bool connectionClose,
        HeaderCollection? alsoPopulate,
        in HeaderWirePatch responsePatch,
        bool[]? used)
    {
        var colonIndex = tmpLine.IndexOf((byte)':');
        if (colonIndex == -1)
            throw new FormatException("Header line should contain a colon character.");

        var nameSpan = TrimAscii(tmpLine.Slice(0, colonIndex));
        var valueSpan = TrimAscii(tmpLine.Slice(colonIndex + 1));
        var lowerName = LowerAsciiName(nameSpan);

        if (lowerName is ConnectionHeaderName or KeepAliveHeaderName or ProxyConnectionHeaderName or UpgradeHeaderName)
        {
            if (lowerName == ConnectionHeaderName && AsciiEqualsIgnoreCase(valueSpan, "close"))
                connectionClose = true;
            return;
        }

        if (lowerName == "transfer-encoding")
        {
            if (AsciiContainsIgnoreCase(valueSpan, "chunked"))
                isChunked = true;
            return; // hop-by-hop — omit from QPACK
        }

        if (lowerName == "content-length"
            && Utf8Parser.TryParse(valueSpan, out long cl, out _) && cl >= 0)
            contentLength = cl;

        if (used != null && TryApplyResponsePatch(responsePatch, used, lowerName, valueSpan, builder, ref contentLength))
            return;

        builder.AddHeader(lowerName, valueSpan);
        if (alsoPopulate != null)
        {
            var value = System.Text.Encoding.ASCII.GetString(valueSpan);
            alsoPopulate.AddHeader(new HttpHeader(lowerName, value));
        }
    }

    private static void ConsumeLine(
        string tmpLine,
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        ref long contentLength,
        ref bool isChunked,
        ref bool connectionClose,
        HeaderCollection? alsoPopulate,
        in HeaderWirePatch responsePatch,
        bool[]? used)
    {
        var colonIndex = tmpLine.IndexOf(':');
        if (colonIndex == -1)
            throw new FormatException("Header line should contain a colon character.");

        var nameSpan = tmpLine.AsSpan(0, colonIndex).Trim();
        var valueSpan = tmpLine.AsSpan(colonIndex + 1).Trim();
        var lowerName = LowerAsciiName(nameSpan);

        if (lowerName is ConnectionHeaderName or KeepAliveHeaderName or ProxyConnectionHeaderName or UpgradeHeaderName)
        {
            if (lowerName == ConnectionHeaderName
                && valueSpan.Equals("close", StringComparison.OrdinalIgnoreCase))
                connectionClose = true;
            return;
        }

        if (lowerName == "transfer-encoding")
        {
            if (valueSpan.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                isChunked = true;
            return;
        }

        if (lowerName == "content-length"
            && long.TryParse(valueSpan, out var cl) && cl >= 0)
            contentLength = cl;

        var value = valueSpan.ToString();
        if (used != null
            && TryApplyResponsePatch(responsePatch, used, lowerName, value, builder, ref contentLength))
            return;

        builder.AddHeader(lowerName, value);
        alsoPopulate?.AddHeader(new HttpHeader(lowerName, value));
    }

    private static bool TryApplyResponsePatch(
        in HeaderWirePatch patch,
        bool[] used,
        string lowerName,
        ReadOnlySpan<byte> value,
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        ref long contentLength)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            var op = patch.OpAt(i);
            if (used[i] || !string.Equals(op.Name, lowerName, StringComparison.OrdinalIgnoreCase))
                continue;

            used[i] = true;
            if (op.Kind == HeaderWireOpKind.Remove)
                return true;

            if (op.Kind == HeaderWireOpKind.Set)
            {
                if (!string.IsNullOrEmpty(op.Value))
                {
                    builder.AddHeader(lowerName, op.Value);
                    NotePatchedLength(lowerName, op.Value, ref contentLength);
                }

                return true;
            }

            builder.AddHeader(lowerName, value);
            if (op.Kind == HeaderWireOpKind.Append && !string.IsNullOrEmpty(op.Value))
                builder.AddHeader(lowerName, op.Value);
            return true;
        }

        return false;
    }

    private static bool TryApplyResponsePatch(
        in HeaderWirePatch patch,
        bool[] used,
        string lowerName,
        string value,
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        ref long contentLength)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            var op = patch.OpAt(i);
            if (used[i] || !string.Equals(op.Name, lowerName, StringComparison.OrdinalIgnoreCase))
                continue;

            used[i] = true;
            if (op.Kind == HeaderWireOpKind.Remove)
                return true;

            if (op.Kind == HeaderWireOpKind.Set)
            {
                if (!string.IsNullOrEmpty(op.Value))
                {
                    builder.AddHeader(lowerName, op.Value);
                    NotePatchedLength(lowerName, op.Value, ref contentLength);
                }

                return true;
            }

            builder.AddHeader(lowerName, value);
            if (op.Kind == HeaderWireOpKind.Append && !string.IsNullOrEmpty(op.Value))
                builder.AddHeader(lowerName, op.Value);
            return true;
        }

        return false;
    }

    private static void AppendUnseenResponseOps(
        Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder,
        in HeaderWirePatch patch,
        bool[] used)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            if (used[i])
                continue;
            var op = patch.OpAt(i);
            if (op.Kind is not (HeaderWireOpKind.Set or HeaderWireOpKind.Append)
                || string.IsNullOrEmpty(op.Value))
                continue;
            builder.AddHeader(op.Name, op.Value);
        }
    }

    private static void NotePatchedLength(string name, string value, ref long contentLength)
    {
        if (!string.Equals(name, "content-length", StringComparison.OrdinalIgnoreCase))
            return;
        if (long.TryParse(value, out var parsed) && parsed >= 0)
            contentLength = parsed;
    }

    private static string LowerAsciiName(ReadOnlySpan<byte> name)
    {
        if (KnownHeaders.TryMatchName(name, out var known))
            return KnownToQpackName(known);

        return AsciiToLowerAlloc(name);
    }

    private static string LowerAsciiName(ReadOnlySpan<char> name)
    {
        if (KnownHeaders.TryMatchName(name, out var known))
            return KnownToQpackName(known);

        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] is >= 'A' and <= 'Z')
                return string.Create(name.Length, name, static (dest, src) =>
                {
                    for (var j = 0; j < src.Length; j++)
                    {
                        var c = src[j];
                        dest[j] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
                    }
                });
        }

        return name.ToString();
    }

    private static string KnownToQpackName(KnownHeader known)
    {
        // Title-Case KnownHeaders → lowercase QPACK (interned).
        if (ReferenceEquals(known, KnownHeaders.ContentLength)
            || ReferenceEquals(known, KnownHeaders.ContentLengthHttp2))
            return "content-length";
        if (ReferenceEquals(known, KnownHeaders.ContentType))
            return "content-type";
        if (ReferenceEquals(known, KnownHeaders.Date))
            return "date";
        if (ReferenceEquals(known, KnownHeaders.Server))
            return "server";
        if (ReferenceEquals(known, KnownHeaders.Connection))
            return ConnectionHeaderName;
        if (ReferenceEquals(known, KnownHeaders.TransferEncoding))
            return "transfer-encoding";
        if (ReferenceEquals(known, KnownHeaders.Host))
            return "host";

        var s = known.String;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is >= 'A' and <= 'Z')
                return s.ToLowerInvariant();
        }

        return s;
    }

    private static string AsciiToLowerAlloc(ReadOnlySpan<byte> name) =>
        string.Create(name.Length, name, static (dest, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var b = src[i];
                dest[i] = (char)(b is >= (byte)'A' and <= (byte)'Z' ? b + 32 : b);
            }
        });

    private static ReadOnlySpan<byte> TrimAscii(ReadOnlySpan<byte> value)
    {
        var start = 0;
        while (start < value.Length && value[start] is (byte)' ' or (byte)'\t')
            start++;
        var end = value.Length;
        while (end > start && value[end - 1] is (byte)' ' or (byte)'\t')
            end--;
        return value.Slice(start, end - start);
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> value, string ascii)
    {
        if (value.Length != ascii.Length)
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            var a = value[i];
            var b = (byte)ascii[i];
            if (a is >= (byte)'A' and <= (byte)'Z')
                a = (byte)(a + 32);
            if (b is >= (byte)'A' and <= (byte)'Z')
                b = (byte)(b + 32);
            if (a != b)
                return false;
        }

        return true;
    }

    private static bool AsciiContainsIgnoreCase(ReadOnlySpan<byte> value, string ascii)
    {
        if (ascii.Length == 0 || value.Length < ascii.Length)
            return false;
        for (var i = 0; i <= value.Length - ascii.Length; i++)
        {
            if (AsciiEqualsIgnoreCase(value.Slice(i, ascii.Length), ascii))
                return true;
        }

        return false;
    }
}
