using System;
using System.Buffers;
using System.Buffers.Text;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Compression;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http;

/// <summary>
///     Abstract base class for similar objects shared by both request and response objects.
/// </summary>
public abstract class RequestResponseBase
{
    /// <summary>
    ///     Cached body as string.
    /// </summary>
    private string? bodyString;

    /// <summary>
    ///     Backing field for <see cref="TrailingHeaders" />, lazily allocated so the common case (a message
    ///     with no trailers) does not pay for an empty <see cref="HeaderCollection" /> on every request/response.
    /// </summary>
    private HeaderCollection? trailingHeaders;
    private byte[]? rawHeaderWire;
    private int rawHeaderWireLength;
    private bool rawHeaderWireFailed;

    internal Task? Http2BeforeHandlerTask;

    /// <summary>
    ///     Off-loop (static-HPACK MITM) response dispatch only: completes as soon as HEADERS are queued or the
    ///     handler asked for the body, never when the user handler itself finishes. The frame loop gates DATA
    ///     on this; gating on <see cref="Http2BeforeHandlerTask" /> would deadlock a handler awaiting
    ///     GetResponseBody on the inline (dynamic-HPACK / bridge) path, where that task is the raw handler.
    /// </summary>
    internal Task? Http2ResponseDispatchGate;

    internal MemoryStream? Http2BodyData;

    internal bool Http2IgnoreBodyFrames;

    /// <summary>True once this message's HEADERS have been queued toward the peer. SendBody must not send them again.</summary>
    internal bool Http2HeadersQueued;

    /// <summary>
    ///     Requests that carry a body: completes once this request's origin decision is final and its HEADERS
    ///     are queued (or it will never be sent). The next request's dispatch chains on it so the origin
    ///     observes newly opened streams in increasing stream-id order (RFC 9113 §5.1.1) even when this
    ///     request's HEADERS are only sent after its buffered body arrived. Never awaited by the frame loop.
    /// </summary>
    internal TaskCompletionSource<bool>? Http2OriginAdmitted;

    /// <summary>
    ///     Admission of the previous request on the connection; a buffered-body request queues its HEADERS
    ///     only after this completes. Set when the HEADERS are deferred until the body arrived.
    /// </summary>
    internal Task? Http2AdmitAfter;

    /// <summary>True when the HEADERS were deferred until the buffered body was complete.</summary>
    internal bool Http2HeadersDeferred;

    /// <summary>
    ///     The client reset this request's stream (RST_STREAM) while its BeforeRequest dispatch was still
    ///     running, i.e. before any HEADERS reached the origin. Relaying that RST would be an RST on an idle
    ///     stream (a connection PROTOCOL_ERROR the origin answers with GOAWAY, tearing down every other stream
    ///     the browser multiplexed on the connection). The RST is held back; whichever side wins the
    ///     <c>lock (request)</c> race - the reset or the HEADERS being queued - emits it right behind the HEADERS.
    ///     Guarded by <c>lock (request)</c> together with <see cref="Http2HeadersQueued" />.
    /// </summary>
    internal bool Http2ClientResetBeforeHeaders;

    /// <summary>
    ///     Native HTTP/2 response whose handler asked for the body (GetResponseBody) so the response is
    ///     <see cref="Locked" /> while the origin body is still being buffered, although no HEADERS have been sent
    ///     to the client yet. While set, the still-running BeforeResponse handler may replace the response
    ///     (Respond / RespondStreaming) once the body has arrived; the frame loop then emits the replacement
    ///     instead of the buffered original. Cleared when the handler has finished.
    /// </summary>
    internal bool Http2ReplaceableUntilBodyEnd;

    /// <summary>
    ///     Priority used only in HTTP/2
    /// </summary>
    internal long? Priority;

    internal TaskCompletionSource<bool>? ReadHttp2BeforeHandlerTaskCompletionSource;

    internal TaskCompletionSource<bool>? ReadHttp2BodyTaskCompletionSource;

    /// <summary>
    ///     Cached body content as byte array.
    /// </summary>
    protected byte[]? BodyInternal { get; private set; }

    /// <summary>
    ///     Store whether the original request/response has body or not, since the user may change the parameters.
    ///     We need this detail to syphon out attached tcp connection for reuse.
    /// </summary>
    internal bool OriginalHasBody { get; set; }

    /// <summary>
    ///     Store original content-length, since the user setting the body may change the parameters.
    ///     We need this detail to tcp syphon out attached connection for reuse.
    /// </summary>
    internal long OriginalContentLength { get; set; }

    /// <summary>
    ///     Store whether the original request/response was a chunked body, since the user may change the parameters.
    ///     We need this detail to syphon out attached tcp connection for reuse.
    /// </summary>
    internal bool OriginalIsChunked { get; set; }

    /// <summary>
    ///     Store whether the original request/response content-encoding, since the user may change the parameters.
    ///     We need this detail to syphon out attached tcp connection for reuse.
    /// </summary>
    internal string? OriginalContentEncoding { get; set; }

    /// <summary>
    ///     Keeps the body data after the session is finished.
    /// </summary>
    public bool KeepBody { get; set; }

    /// <summary>
    ///     Http Version.
    /// </summary>
    public Version HttpVersion { get; set; } = HttpHeader.VersionUnknown;

    /// <summary>
    ///     Collection of all headers.
    /// </summary>
    public HeaderCollection Headers { get; } = new();

    /// <summary>
    ///     Trailing headers ("trailers") carried after the body, per RFC 9110 §6.5 / RFC 7230 §4.1.2
    ///     (HTTP/1.1 chunked) and as a second HEADERS block after DATA on HTTP/2/HTTP/3.
    ///     Empty by default (lazily allocated on first access). Trailers are not defined for, and are
    ///     always ignored on, fixed <c>Content-Length</c> bodies.
    ///     <para>
    ///         On the read side, this is populated once the body has actually been consumed (streamed,
    ///         buffered, or drained) - it is <b>not</b> guaranteed to be populated yet during
    ///         <c>BeforeRequest</c>/<c>BeforeResponse</c>. It is reliably observable in <c>AfterResponse</c>
    ///         for streaming pass-through, or earlier only when the body was explicitly buffered
    ///         (e.g. via <c>GetResponseBody</c>/<c>GetRequestBody</c>).
    ///     </para>
    ///     <para>
    ///         On the write side, entries added here before the body finishes writing are emitted as the
    ///         HTTP/1.1 trailer block after the terminating zero-length chunk, or as trailer HEADERS on
    ///         HTTP/2/HTTP/3. A small set of framing/routing header fields (e.g. <c>Transfer-Encoding</c>,
    ///         <c>Content-Length</c>, <c>Trailer</c>, <c>Host</c>) are forbidden in a trailer and will fail
    ///         with a clear exception rather than being silently dropped.
    ///     </para>
    /// </summary>
    public HeaderCollection TrailingHeaders => trailingHeaders ??= new HeaderCollection();

    /// <summary>
    ///     True if any trailing headers have been recorded, without forcing the lazy allocation that the
    ///     public <see cref="TrailingHeaders" /> getter performs.
    /// </summary>
    internal bool HasTrailingHeaders => trailingHeaders != null && trailingHeaders.Any();

    /// <summary>
    ///     Length of the body.
    /// </summary>
    public long ContentLength
    {
        get
        {
            // Prefer ValueData parse — GetHeaderValueOrNull → header.Value allocates a string per call,
            // and HasBody/framing hit this multiple times on the transparent keep-alive path.
            if ((Headers.TryGetUniqueHeader(KnownHeaders.ContentLength, out var header)
                || Headers.TryGetUniqueHeader(KnownHeaders.ContentLengthHttp2, out header))
                && System.Buffers.Text.Utf8Parser.TryParse(header.ValueData.Span, out long contentLen, out _)
                && contentLen >= 0)
                return contentLen;

            return -1;
        }

        set
        {
            if (value >= 0)
            {
                Headers.SetOrAddHeaderValue(
                    HttpVersion >= HttpHeader.Version20
                        ? KnownHeaders.ContentLengthHttp2
                        : KnownHeaders.ContentLength, value.ToString());
                IsChunked = false;
            }
            else
            {
                Headers.RemoveHeader(KnownHeaders.ContentLength);
            }
        }
    }

    /// <summary>
    ///     Content encoding for this request/response.
    /// </summary>
    public string? ContentEncoding => Headers.GetHeaderValueOrNull(KnownHeaders.ContentEncoding)?.Trim();

    /// <summary>
    ///     Encoding for this request/response.
    /// </summary>
    public Encoding Encoding => HttpHelper.GetEncodingFromContentType(ContentType);

    /// <summary>
    ///     Content-type of the request/response.
    /// </summary>
    public string? ContentType
    {
        get => Headers.GetHeaderValueOrNull(KnownHeaders.ContentType);
        set => Headers.SetOrAddHeaderValue(KnownHeaders.ContentType, value);
    }

    /// <summary>
    ///     Is body send as chunked bytes.
    /// </summary>
    public bool IsChunked
    {
        get
        {
            if (!Headers.TryGetUniqueHeader(KnownHeaders.TransferEncoding, out var header))
                return false;
            return header.ValueData.SpanContainsIgnoreCaseAscii(KnownHeaders.TransferEncodingChunked.String8.Span);
        }

        set
        {
            if (value)
            {
                Headers.SetOrAddHeaderValue(KnownHeaders.TransferEncoding, KnownHeaders.TransferEncodingChunked);
                ContentLength = -1;
            }
            else
            {
                Headers.RemoveHeader(KnownHeaders.TransferEncoding);
            }
        }
    }

    /// <summary>
    ///     The header text.
    /// </summary>
    public abstract string HeaderText { get; }

    /// <summary>
    ///     Body as byte array
    /// </summary>
    [Browsable(false)]
    public byte[] Body
    {
        get
        {
            EnsureBodyAvailable();
            return BodyInternal!;
        }

        internal set
        {
            BodyInternal = value;
            bodyString = null;
            // Assignments are plain unless a wire-materialize site re-sets BodyIsWireEncoded.
            BodyIsWireEncoded = false;

            // If there is a content length header update it
            UpdateContentLength();
        }
    }

    /// <summary>
    ///     Drop the body reference without touching headers (e.g. after writing a rented buffer).
    /// </summary>
    internal void ClearBodyReference()
    {
        BodyInternal = null;
        bodyString = null;
        BodyIsWireEncoded = false;
        IsBodyRead = false;
        IsBodyReceived = false;
        IsBodySent = false;
    }

    /// <summary>
    ///     Has the request/response body?
    /// </summary>
    public abstract bool HasBody { get; }

    /// <summary>
    ///     Body as string.
    ///     Use the encoding specified to decode the byte[] data to string
    /// </summary>
    [Browsable(false)]
    public string BodyString => bodyString ??= Encoding.GetString(Body ?? Array.Empty<byte>());

    /// <summary>
    ///     Was the body read by user?
    /// </summary>
    public bool IsBodyRead { get; internal set; }

    /// <summary>
    ///     Is the request/response no more modifiable by user (user callbacks complete?)
    ///     Also if user set this as a custom response then this should be true.
    /// </summary>
    internal bool Locked { get; set; }

    /// <summary>
    ///     True when this message was produced by <c>SessionEventArgs.Respond</c> / Ok / GenericResponse
    ///     (or equivalent), not received from the origin.
    /// </summary>
    internal bool IsSynthetic { get; set; }

    /// <summary>
    ///     True when field names were already lowercased for HTTP/2 (bridge prepare).
    ///     EncodeHeaderBlock can skip the per-header ASCII scan under writeLock.
    /// </summary>
    internal bool HeaderNamesAreHttp2Normalized { get; set; }

    internal bool BodyAvailable => BodyInternal != null;

    internal bool IsBodyReceived { get; set; }

    internal bool IsBodySent { get; set; }

    /// <summary>
    ///     True when <see cref="BodyInternal"/> already matches <see cref="ContentEncoding"/> on the wire
    ///     (eager-buffer / coalesce / H2 origin materialize). <see cref="CompressBodyAndUpdateContentLength"/>
    ///     must not re-compress — that double-encodes and browsers show garbled HTML after one decompress.
    /// </summary>
    internal bool BodyIsWireEncoded { get; set; }

    /// <summary>Valid prefix of <see cref="BodyInternal"/> when that array was rented from <see cref="ArrayPool{T}"/>.</summary>
    internal int PooledBodyCount { get; set; }

    /// <summary>True when <see cref="BodyInternal"/> must be returned to <see cref="ArrayPool{T}"/> after it is written.</summary>
    internal bool ReleaseBodyToArrayPool { get; set; }

    /// <summary>
    ///     Takes a rented buffer as the wire body. Callers that write <see cref="Body"/> use the array
    ///     length, so a longer pool bucket is copied into an exact array and returned. A bucket that
    ///     already matches <paramref name="count"/> (the 64 KiB response) stays rented until
    ///     <see cref="ReturnPooledBody"/>.
    /// </summary>
    internal void AdoptPooledBody(byte[] rented, int count)
    {
        if ((uint)count > (uint)rented.Length)
        {
            count = rented.Length;
        }

        if (rented.Length != count)
        {
            var exact = count == 0 ? Array.Empty<byte>() : new byte[count];
            if (count > 0)
            {
                rented.AsSpan(0, count).CopyTo(exact);
            }

            ArrayPool<byte>.Shared.Return(rented);
            Body = exact;
            BodyIsWireEncoded = true;
            IsBodyRead = true;
            ContentLength = count;
            return;
        }

        Body = rented;
        ReleaseBodyToArrayPool = true;
        PooledBodyCount = count;
        ContentLength = count;
        BodyIsWireEncoded = true;
        IsBodyRead = true;
    }

    /// <summary>Returns a body rented by <see cref="AdoptPooledBody"/> and drops the reference.</summary>
    internal void ReturnPooledBody()
    {
        if (!ReleaseBodyToArrayPool)
        {
            return;
        }

        byte[]? buffer = BodyInternal;
        ReleaseBodyToArrayPool = false;
        PooledBodyCount = 0;
        BodyInternal = null;
        bodyString = null;
        if (buffer is { Length: > 0 })
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal abstract void EnsureBodyAvailable(bool throwWhenNotReadYet = true);

    /// <summary>
    ///     get the compressed body from given bytes
    /// </summary>
    /// <param name="encodingType"></param>
    /// <param name="body"></param>
    /// <returns></returns>
    internal static byte[] GetCompressedBody(HttpCompression encodingType, byte[] body)
    {
        using (var ms = new MemoryStream())
        {
            using (var zip = CompressionFactory.Create(encodingType, ms))
            {
                zip.Write(body, 0, body.Length);
            }

            return ms.ToArray();
        }
    }

    internal byte[]? CompressBodyAndUpdateContentLength() // NOSONAR S3776 -- Body compress/framing path shares mutable header state; splitting adds regression risk.
    {
        if (!IsBodyRead && BodyInternal == null) return null;

        var isChunked = IsChunked;
        var contentEncoding = ContentEncoding;

        // Prefer a buffered body over HasBody framing heuristics. HasBody can flip false when
        // Transfer-Encoding is stripped (HTTP/2 emit) while Content-Length is still -1, which used
        // to discard already-read response bytes and advertise content-length: 0.
        if (BodyInternal != null || HasBody)
        {
            var body = BodyInternal ?? Body;
            if (contentEncoding != null && body is { Length: > 0 })
            {
                // Eager-buffer paths store bytes that already match Content-Encoding. Re-applying
                // gzip/br here double-compresses; Chrome then shows replacement-character garbage.
                if (!BodyIsWireEncoded)
                {
                    var kind = CompressionUtil.CompressionNameToEnum(contentEncoding);
                    // dcb/dcz/zstd etc.: leave wire bytes alone (cannot re-encode without the dict).
                    if (kind != HttpCompression.Unsupported)
                        body = GetCompressedBody(kind, body);
                }

                if (!isChunked)
                    ContentLength = body.Length;
                else
                    ContentLength = -1;
            }
            else if (BodyInternal != null && !isChunked && ContentLength < 0)
            {
                // Buffered body with no Content-Length (e.g. H2/H3 origin) — publish the length.
                ContentLength = body.Length;
            }

            return body;
        }

        ContentLength = 0;
        return null;
    }

    internal void UpdateContentLength()
    {
        ContentLength = IsChunked ? -1 : BodyInternal?.Length ?? 0;
    }

    /// <summary>
    ///     Set values for original headers using current headers.
    /// </summary>
    internal void SetOriginalHeaders()
    {
        OriginalHasBody = HasBody;
        OriginalContentLength = ContentLength;
        OriginalIsChunked = IsChunked;
        OriginalContentEncoding = ContentEncoding;
    }

    /// <summary>
    ///     Copy original header values.
    /// </summary>
    /// <param name="requestResponseBase"></param>
    internal void SetOriginalHeaders(RequestResponseBase requestResponseBase)
    {
        OriginalHasBody = requestResponseBase.OriginalHasBody;
        OriginalContentLength = requestResponseBase.OriginalContentLength;
        OriginalIsChunked = requestResponseBase.OriginalIsChunked;
        OriginalContentEncoding = requestResponseBase.OriginalContentEncoding;
    }

    /// <summary>
    ///     Finish the session
    /// </summary>
    internal void FinishSession()
    {
        if (!KeepBody)
        {
            BodyInternal = null;
            bodyString = null;
        }
    }

    /// <summary>
    ///     Clears wire/body state so this instance can carry the next keep-alive message.
    ///     Does not replace <see cref="Headers"/> — the collection is reused.
    /// </summary>
    internal bool HasRawHeaderCapture => !rawHeaderWireFailed && rawHeaderWire != null && rawHeaderWireLength >= 4;

    internal void ClearRawHeaderForCapture()
    {
        rawHeaderWireLength = 0;
        rawHeaderWireFailed = false;
    }

    internal void FailRawHeaderCapture() => rawHeaderWireFailed = true;

    internal void AppendRawHeader(ReadOnlySpan<byte> data)
    {
        if (rawHeaderWireFailed || data.Length == 0)
            return;

        var next = rawHeaderWireLength + data.Length;
        if (next > 64 * 1024)
        {
            rawHeaderWireFailed = true;
            return;
        }

        if (rawHeaderWire == null || rawHeaderWire.Length < next)
        {
            var rented = ArrayPool<byte>.Shared.Rent(Math.Max(next, 256));
            if (rawHeaderWire != null)
            {
                rawHeaderWire.AsSpan(0, rawHeaderWireLength).CopyTo(rented);
                ArrayPool<byte>.Shared.Return(rawHeaderWire);
            }

            rawHeaderWire = rented;
        }

        data.CopyTo(rawHeaderWire.AsSpan(rawHeaderWireLength));
        rawHeaderWireLength = next;
    }

    /// <summary>
    ///     When the callback only edited headers, write the original header bytes with those edits
    ///     applied. Returns false when the body was replaced or the captured bytes are incomplete.
    /// </summary>
    internal bool TryAppendSplicedHeaders(HeaderBuilder builder, out bool includedBody)
    {
        includedBody = false;
        if (!HasRawHeaderCapture || !Headers.TryCopyWirePatch(out var patch) || StartLineDiverged())
            return false;

        byte[]? body = null;
        if (BodyInternal != null)
        {
            if (!BodyIsWireEncoded || IsChunked || HasTrailingHeaders || BodyInternal.Length > 64 * 1024)
                return false;
            body = BodyInternal;
        }

        var bodyLength = body?.Length ?? 0;
        var buffer = ArrayPool<byte>.Shared.Rent(rawHeaderWireLength + patch.EstimateExtra() + bodyLength + 64);
        try
        {
            var written = patch.Write(
                buffer.AsSpan(),
                rawHeaderWire.AsSpan(0, rawHeaderWireLength),
                rawHeaderWireLength,
                ReadOnlySpan<byte>.Empty,
                bodyLength,
                0);
            if (written < 0)
                return false;

            if (bodyLength > 0)
            {
                if (written + bodyLength > buffer.Length)
                    return false;
                body!.AsSpan().CopyTo(buffer.AsSpan(written));
                written += bodyLength;
                includedBody = true;
            }

            // WriteResponseAsync / WriteRequestAsync already staged the start line. The splice
            // rewrites that same line from the captured bytes, so leaving both produces
            // "HTTP/1.1 200 OK" as the next header.
            builder.Clear();
            builder.WriteRaw(buffer.AsSpan(0, written));
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool StartLineDiverged()
    {
        var raw = rawHeaderWire.AsSpan(0, rawHeaderWireLength);
        var lineEnd = raw.IndexOf((byte)'\n');
        if (lineEnd <= 0)
            return true;
        if (raw[lineEnd - 1] == (byte)'\r')
            lineEnd--;
        var line = raw[..lineEnd];
        if (this is Request request)
            return !RequestLineMatches(line, request);
        if (this is Response response)
            return !ResponseLineMatches(line, response);
        return true;
    }

    private static bool RequestLineMatches(ReadOnlySpan<byte> line, Request request)
    {
        var space = line.IndexOf((byte)' ');
        if (space <= 0 || !AsciiEquals(line[..space], request.Method))
            return false;
        var rest = line[(space + 1)..];
        var space2 = rest.IndexOf((byte)' ');
        if (space2 <= 0 || !AsciiEquals(rest[..space2], request.RequestUriString))
            return false;
        return VersionMatches(rest[(space2 + 1)..], request.HttpVersion);
    }

    private static bool ResponseLineMatches(ReadOnlySpan<byte> line, Response response)
    {
        var space = line.IndexOf((byte)' ');
        if (space <= 0 || !VersionMatches(line[..space], response.HttpVersion))
            return false;
        var rest = line[(space + 1)..];
        var space2 = rest.IndexOf((byte)' ');
        var code = space2 < 0 ? rest : rest[..space2];
        if (!Utf8Parser.TryParse(code, out int status, out var consumed) || consumed != code.Length ||
            status != response.StatusCode)
            return false;
        if (space2 < 0)
            return response.StatusDescription.Length == 0;
        return AsciiEquals(rest[(space2 + 1)..], response.StatusDescription);
    }

    private static bool VersionMatches(ReadOnlySpan<byte> token, Version version)
    {
        if (version.Major == 1 && version.Minor == 1)
            return token.SequenceEqual("HTTP/1.1"u8);
        if (version.Major == 1 && version.Minor == 0)
            return token.SequenceEqual("HTTP/1.0"u8);
        return false;
    }

    private static bool AsciiEquals(ReadOnlySpan<byte> bytes, string text)
    {
        if (bytes.Length != text.Length)
            return false;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != (byte)text[i])
                return false;
        }

        return true;
    }

    private void ReleaseRawHeader()
    {
        if (rawHeaderWire != null)
        {
            ArrayPool<byte>.Shared.Return(rawHeaderWire);
            rawHeaderWire = null;
        }

        rawHeaderWireLength = 0;
        rawHeaderWireFailed = false;
    }

    internal void ResetWireState()
    {
        Headers.DisarmMitmRelayBaseline();
        Headers.Clear();
        ReleaseRawHeader();
        trailingHeaders?.Clear();
        trailingHeaders = null;
        BodyInternal = null;
        bodyString = null;
        IsBodyRead = false;
        IsBodyReceived = false;
        IsBodySent = false;
        BodyIsWireEncoded = false;
        Locked = false;
        IsSynthetic = false;
        KeepBody = false;
        HeaderNamesAreHttp2Normalized = false;
        OriginalHasBody = false;
        OriginalContentLength = 0;
        OriginalIsChunked = false;
        OriginalContentEncoding = null;
        HttpVersion = HttpHeader.VersionUnknown;
        Http2BeforeHandlerTask = null;
        Http2ResponseDispatchGate = null;
        Http2BodyData?.Dispose();
        Http2BodyData = null;
        Http2IgnoreBodyFrames = false;
        Http2HeadersQueued = false;
        Http2OriginAdmitted = null;
        Http2AdmitAfter = null;
        Http2HeadersDeferred = false;
        Http2ReplaceableUntilBodyEnd = false;
        Priority = null;
        ReadHttp2BeforeHandlerTaskCompletionSource = null;
        ReadHttp2BodyTaskCompletionSource = null;
    }

    public override string ToString()
    {
        return HeaderText;
    }
}