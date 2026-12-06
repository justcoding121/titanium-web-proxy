using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace Titanium.Web.Proxy.Http;

/// <summary>
///     Strict, size-bounded reading and writing of the optional trailer header block that follows the
///     terminating zero-length chunk of a chunked message body (RFC 9112 §7.1.2 / RFC 9110 §6.5).
///     Centralized here so every read/write code path (pass-through relay, per-chunk body-write hook,
///     buffered/decompressing reads, and buffered/streamed writes) parses and emits trailers identically,
///     and - critically - always fully consumes through the terminating blank line even when the caller
///     does not care about the parsed result, so a pooled keep-alive connection never retains stray
///     trailer bytes that would corrupt the next message.
/// </summary>
internal static class ChunkedTrailerHelper
{
    /// <summary>
    ///     Maximum number of trailer header lines accepted from the wire. Bounds worst-case parsing time
    ///     for a hostile/broken peer that never sends the terminating blank line.
    /// </summary>
    internal const int MaxTrailerHeaderCount = 100;

    /// <summary>
    ///     Maximum total size (in characters) of the trailer header block accepted from the wire. Bounds
    ///     worst-case memory use for the same scenario.
    /// </summary>
    internal const int MaxTrailerHeaderBlockSize = 16 * 1024;

    /// <summary>
    ///     Header field names that RFC 9110 §6.5.1 says a sender should not (and Titanium will not) generate
    ///     in a trailer, because they are either framing-critical or only meaningful before the body starts.
    ///     Reading/relaying an origin's own (possibly non-compliant) trailer is not gated by this list -
    ///     this only guards the write side, i.e. trailers Titanium itself emits.
    /// </summary>
    private static readonly HashSet<string> ForbiddenTrailerFields = new(StringComparer.OrdinalIgnoreCase)
    {
        KnownHeaders.TransferEncoding.String,
        KnownHeaders.ContentLength.String,
        KnownHeaders.Trailer.String,
        KnownHeaders.Host.String
    };

    /// <summary>
    ///     Reads the trailer block following a zero-length chunk, strictly through the terminating blank
    ///     line. Parsed header lines are added to <paramref name="into" />; when <paramref name="rawLines" />
    ///     is supplied, the exact (unparsed) line text is also collected so a pure pass-through relay can
    ///     forward the trailer byte-for-byte instead of re-serializing a normalized <see cref="HeaderCollection" />.
    /// </summary>
    /// <param name="reader">The line-oriented stream positioned right after the zero-length chunk's size line.</param>
    /// <param name="into">Collection to populate with the parsed trailer headers (usually a request/response's <see cref="RequestResponseBase.TrailingHeaders" />).</param>
    /// <param name="rawLines">Optional list to receive the raw (unparsed) trailer lines, in order.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ProxyHttpException">The trailer block is malformed, or exceeds the count/size bounds above.</exception>
    internal static async ValueTask ReadTrailingHeaders(ILineStream reader, HeaderCollection into,
        List<string>? rawLines, CancellationToken cancellationToken = default,
        int maxTrailerHeaderCount = MaxTrailerHeaderCount,
        int maxTrailerHeaderBlockBytes = MaxTrailerHeaderBlockSize)
    {
        var count = 0;
        var totalSize = 0;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrEmpty(line)) break;
            count++;
            if (count > maxTrailerHeaderCount)
            {
                ProxyLog.LimitExceeded(ProxyDiagnostics.Logger, LimitId.TrailerHeaderCount, PolicyMode.Enforce,
                    count, maxTrailerHeaderCount, "connection closed");
                throw new ProxyHttpException(
                    $"Chunked trailer has too many header lines (> {maxTrailerHeaderCount}).", null, null);
            }

            totalSize += line.Length;
            if (totalSize > maxTrailerHeaderBlockBytes)
            {
                ProxyLog.LimitExceeded(ProxyDiagnostics.Logger, LimitId.TrailerHeaderBlock, PolicyMode.Enforce,
                    totalSize, maxTrailerHeaderBlockBytes, "connection closed");
                throw new ProxyHttpException(
                    $"Chunked trailer exceeds the maximum allowed size of {maxTrailerHeaderBlockBytes} bytes.",
                    null, null);
            }

            var colonIndex = line.IndexOf(':');
            // Raw trailer lines are relayed verbatim, so a bare CR or NUL (a line break to peers that accept a
            // lone CR) and an empty field name are refused here the same way HeaderParser refuses them.
            if (colonIndex <= 0 || line.AsSpan().IndexOfAny('\r', '\0') >= 0)
                throw new ProxyHttpException($"Invalid trailer header line: '{line}'.", null, null);

            rawLines?.Add(line);

            var name = line.AsSpan(0, colonIndex).ToString();
            var value = line.AsSpan(colonIndex + 1).TrimStart().ToString();
            into.AddHeader(name, value);
        }
    }

    /// <summary>
    ///     Writes the trailer block for <paramref name="trailingHeaders" /> (if any) followed by the
    ///     terminating blank line. Always writes the blank line, even when there are no trailers, so the
    ///     chunked framing is valid either way. Used for buffered/modified/synthetic writes, where the
    ///     header collection is necessarily re-serialized rather than forwarded byte-for-byte.
    /// </summary>
    /// <exception cref="ProxyHttpException">
    ///     <paramref name="trailingHeaders" /> contains a header field that is forbidden in a trailer.
    /// </exception>
    internal static async ValueTask WriteTrailingHeadersAsync(IHttpStreamWriter writer,
        HeaderCollection? trailingHeaders, CancellationToken cancellationToken = default)
    {
        if (trailingHeaders != null)
            foreach (var header in trailingHeaders)
            {
                EnsureTrailerFieldPermitted(header.Name);
                await writer.WriteLineAsync($"{header.Name}: {header.Value}", cancellationToken);
            }

        await writer.WriteLineAsync(cancellationToken);
    }

    /// <summary>
    ///     Appends the same bytes <see cref="WriteTrailingHeadersAsync" /> writes (the trailer block, then the
    ///     terminating blank line) to a header builder so a buffered chunked message leaves in one write.
    /// </summary>
    /// <exception cref="ProxyHttpException">
    ///     <paramref name="trailingHeaders" /> contains a header field that is forbidden in a trailer.
    /// </exception>
    internal static void AppendTrailingHeaders(HeaderBuilder builder, HeaderCollection? trailingHeaders)
    {
        if (trailingHeaders != null)
            foreach (var header in trailingHeaders)
            {
                EnsureTrailerFieldPermitted(header.Name);
                builder.Write($"{header.Name}: {header.Value}");
                builder.WriteLine();
            }

        builder.WriteLine();
    }

    /// <summary>
    ///     Writes previously-collected raw trailer lines (see <paramref name="rawLines" /> in
    ///     <see cref="ReadTrailingHeaders" />) verbatim, followed by the terminating blank line. Used by a
    ///     pure pass-through relay to preserve the origin's exact trailer bytes/order instead of
    ///     re-serializing them through a parsed <see cref="HeaderCollection" />. Not subject to the
    ///     forbidden-field check in <see cref="WriteTrailingHeadersAsync" />: the proxy is transparently
    ///     forwarding the origin's own wire data here, not generating it.
    /// </summary>
    internal static async ValueTask WriteRawTrailingLinesAsync(IHttpStreamWriter writer, List<string>? rawLines,
        CancellationToken cancellationToken = default)
    {
        if (rawLines != null)
            foreach (var line in rawLines)
                await writer.WriteLineAsync(line, cancellationToken);

        await writer.WriteLineAsync(cancellationToken);
    }

    /// <summary>True when <paramref name="trailingHeaders" /> has at least one header to emit after the zero-length chunk; when it does not, the whole terminator is the fixed 5-byte <c>"0\r\n\r\n"</c> and one write suffices.</summary>
    internal static bool HasAny(HeaderCollection? trailingHeaders)
    {
        if (trailingHeaders is null) return false;

        // Enumerator-based, not Count: HeaderCollection keeps unique and non-unique maps separately,
        // and its struct enumerator allocates nothing.
        var enumerator = trailingHeaders.GetEnumerator();
        var any = enumerator.MoveNext();
        enumerator.Dispose();
        return any;
    }

    private static void EnsureTrailerFieldPermitted(string headerName)
    {
        if (ForbiddenTrailerFields.Contains(headerName))
            throw new ProxyHttpException(
                $"'{headerName}' is not permitted as a trailer field (RFC 9110 §6.5.1).", null, null);
    }
}
