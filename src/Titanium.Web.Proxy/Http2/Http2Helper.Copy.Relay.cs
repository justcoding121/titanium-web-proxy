using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;

namespace Titanium.Web.Proxy.Http2
{
    internal partial class Http2Helper
    {
        // Gate-off same-protocol path: keep HPACK hpack.Decoder in sync with a no-op listener, then
        // forward the compressed block unchanged (valid when both legs negotiated table size 0).
        // Same-transport / patched scheme + no origin pool: sync enqueue (no async SM).
        // Async only for multi-origin AssignStreamAsync or rare scheme-decode RST/GOAWAY.
        private static void EnqueueRelayedHeaderBlock( // NOSONAR S107 -- Relay frame fields stay explicit; no options bag on the compressed-relay path.
        Http2ConnectionState connectionState,
        bool isClient,
        Http2Settings remoteSettings,
        int wireStreamId, ReadOnlyMemory<byte> blockToRelay,
        bool endStreamFlag, byte[]? appendSuffix, Http2FrameWriter? dedicatedWriter,
        SemaphoreSlim writeLock, Stream writeStream)
        {
            var appendMemory = appendSuffix == null ? ReadOnlyMemory<byte>.Empty : appendSuffix.AsMemory();
            // Header bytes are written straight into the rented frame; no shared 9-byte scratch.
            var framed = RentFramedHeaderBlock(null, Array.Empty<byte>(), wireStreamId,
                Http2FrameType.Headers, endStreamFlag, hasPriority: false, blockToRelay, appendMemory,
                remoteSettings.MaxFrameSize);
            if (dedicatedWriter != null)
                dedicatedWriter.EnqueueRented(framed.Array!, framed.Count);
            else
                connectionState.EnqueueWriteRented(isClient, writeLock, writeStream,
                    framed.Array!, framed.Count);
            if (!isClient && connectionState.Streams.TryGetValue(wireStreamId, out var responseState))
                responseState.NoteResponseHeadersQueued();
        }

        /// <summary>
        ///     Forwards one unchanged HEADERS frame already packed at offset 9 of <paramref name="framed"/>.
        ///     Returns false when a warm origin leg is not available so the caller can use the cold relay.
        /// </summary>
        internal static bool TryEnqueueUnchangedHeaderFrame(
            Http2ConnectionState connectionState,
            bool isClient,
            int streamId,
            byte[] framed,
            int payloadLength,
            Http2FrameFlag flags,
            SemaphoreSlim outputWriteLock,
            Stream output)
        {
            var wireId = streamId;
            Http2FrameWriter? writer = null;
            var gate = outputWriteLock;
            var target = output;
            if (isClient && connectionState.OriginRelayPool != null)
            {
                if (!connectionState.OriginRelayPool.TryAssignStreamWithoutOpen(streamId, out var assignment))
                    return false;

                wireId = assignment.OriginStreamId;
                writer = assignment.Leg.Writer;
                gate = assignment.Leg.WriteLock;
                target = assignment.Leg.Stream;
            }

            Http2UnchangedHeaderFrame.Stamp(framed, payloadLength, flags, wireId);
            var wireLength = Http2FrameIntake.FrameHeaderPrefix + payloadLength;
            if (writer != null)
                writer.EnqueueRented(framed, wireLength);
            else
                connectionState.EnqueueWriteRented(isClient, gate, target, framed, wireLength);
            return true;
        }

        private static Task RelayCompressedHeaderBlockAsync( // NOSONAR S107 -- Relay collaborators stay explicit to avoid allocating a context on the compressed-relay path.
        Http2ConnectionState connectionState,
        Stream input,
        Stream output,
        SemaphoreSlim outputWriteLock,
        SemaphoreSlim ownLegWriteLock,
        Http2OriginRelayPool.OriginLeg? originReceiveLeg,
        ByteString compressedRelaySchemeOverride,
        bool isClient,
        CancellationToken cancellationToken,
        CopyDirectionHpack hpack,
        Http2Settings remoteSettings,
        int maxDecodedHeaderListBytes,
        ILogger logger,
        Action<int> removeAndFinalizeStream,
        int hbStreamId, byte[] compressed, bool endStreamFlag,
        byte[]? appendSuffix = null, int compressedLength = -1,
        Request? decodedRequest = null)
        {
            // Mixed-transport: prefer a structural HPACK walk that only rewrites Indexed
            // :scheme (0x86↔0x87) — no Decoder, no HeaderCollection. .NET HttpClient and most
            // browsers emit static-indexed :scheme; re-encoding from the already-decoded Request is
            // the MITM fallback (never decode again on the connection-scoped HPACK decoder, which
            // would advance its dynamic table a second time and desync the peer's encoder).
            var count = (uint)compressedLength > (uint)compressed.Length ? compressed.Length : compressedLength;
            ReadOnlyMemory<byte> blockToRelay = compressed.AsMemory(0, count);
            if (compressedRelaySchemeOverride.Length > 0)
            {
                var alreadyMatches = decodedRequest != null
                    && (decodedRequest.IsHttps
                        ? ProxyServer.UriSchemeHttps8
                        : ProxyServer.UriSchemeHttp8).Equals(compressedRelaySchemeOverride);
                if (!alreadyMatches)
                {
                    switch (TryApplyStaticIndexedSchemeOverride(compressed, compressedRelaySchemeOverride,
                                out var patchedFast, count))
                    {
                        case StaticSchemeOverrideResult.Patched:
                            blockToRelay = patchedFast.AsMemory(0,
                                ReferenceEquals(patchedFast, compressed) ? count : patchedFast.Length);
                            break;
                        case StaticSchemeOverrideResult.AlreadyMatching:
                            break;
                        default:
                            if (decodedRequest != null)
                            {
                                blockToRelay = ReencodeDecodedRequestBlock(remoteSettings, decodedRequest,
                                    compressedRelaySchemeOverride);
                                appendSuffix = null;
                                break;
                            }

                            return RelayCompressedWithSchemeDecodeAsync(
        connectionState, input, output, outputWriteLock, ownLegWriteLock, originReceiveLeg,
        compressedRelaySchemeOverride, isClient, cancellationToken, hpack, remoteSettings,
        maxDecodedHeaderListBytes, logger, removeAndFinalizeStream,
                                hbStreamId, compressed, endStreamFlag, appendSuffix, count);
                    }
                }
            }

            if (isClient && connectionState.OriginRelayPool != null)
                return RelayCompressedWithOriginPoolAsync(
                connectionState, isClient, remoteSettings, cancellationToken,
                hbStreamId, blockToRelay, endStreamFlag, appendSuffix);

            Http2FrameWriter? dedicatedWriter = null;
            var writeLock = outputWriteLock;
            var writeStream = output;
            if (!isClient && originReceiveLeg != null)
            {
                // Origin → client: hbStreamId is already remapped to the client stream id by the caller.
                dedicatedWriter = connectionState.ClientFrameWriter;
            }

            EnqueueRelayedHeaderBlock(connectionState, isClient, remoteSettings,
                hbStreamId, blockToRelay, endStreamFlag, appendSuffix,
                dedicatedWriter, writeLock, writeStream);
            return Task.CompletedTask;
        }

        private static Task RelayCompressedWithOriginPoolAsync( // NOSONAR S107 -- Origin-pool assignment args stay explicit.
        Http2ConnectionState connectionState,
        bool isClient,
        Http2Settings remoteSettings,
        CancellationToken cancellationToken,
        int hbStreamId, ReadOnlyMemory<byte> blockToRelay,
        bool endStreamFlag, byte[]? appendSuffix)
        {
            // Warm path: existing assignment or capacity on an open leg — sync enqueue, no frame-loop await.
            if (connectionState.OriginRelayPool!.TryAssignStreamWithoutOpen(hbStreamId, out var assignment))
            {
                EnqueueRelayedHeaderBlock(connectionState, isClient, remoteSettings,
                    assignment.OriginStreamId, blockToRelay, endStreamFlag, appendSuffix,
                    assignment.Leg.Writer, assignment.Leg.WriteLock, assignment.Leg.Stream);
                return Task.CompletedTask;
            }

            // Cold path: may open a new TCP+H2 origin leg. Never run that await on the shared frame
            // reader — publish a pending task so DATA waits for assignment instead.
            return AssignOriginAndEnqueueAsync(connectionState, isClient, remoteSettings, cancellationToken,
                hbStreamId, blockToRelay, endStreamFlag, appendSuffix);
        }

        private static async Task AssignOriginAndEnqueueAsync( // NOSONAR S107 -- Cold origin assign keeps the relay signature explicit (no per-open context object).
            Http2ConnectionState connectionState,
            bool isClient,
            Http2Settings remoteSettings,
            CancellationToken cancellationToken,
            int hbStreamId, ReadOnlyMemory<byte> blockToRelay,
            bool endStreamFlag, byte[]? appendSuffix)
        {
            var assignTask = connectionState.OriginRelayPool!
                .AssignStreamAsync(hbStreamId, cancellationToken);
            // AsTask consumes the ValueTask. Await that Task; a second await of assignTask is undefined.
            var tracked = assignTask.AsTask();
            connectionState.PendingOriginAssignments[hbStreamId] = tracked;
            try
            {
                var assignment = await tracked.ConfigureAwait(false);
                EnqueueRelayedHeaderBlock(connectionState, isClient, remoteSettings,
                    assignment.OriginStreamId, blockToRelay, endStreamFlag, appendSuffix,
                    assignment.Leg.Writer, assignment.Leg.WriteLock, assignment.Leg.Stream);
            }
            finally
            {
                connectionState.PendingOriginAssignments.TryRemove(hbStreamId, out _);
            }
        }

        private static async Task RelayCompressedWithSchemeDecodeAsync( // NOSONAR S107 -- Scheme-decode fallback keeps the same explicit relay signature as the fast path.
        Http2ConnectionState connectionState,
        Stream input,
        Stream output,
        SemaphoreSlim outputWriteLock,
        SemaphoreSlim ownLegWriteLock,
        Http2OriginRelayPool.OriginLeg? originReceiveLeg,
        ByteString compressedRelaySchemeOverride,
        bool isClient,
        CancellationToken cancellationToken,
        CopyDirectionHpack hpack,
        Http2Settings remoteSettings,
        int maxDecodedHeaderListBytes,
        ILogger logger,
        Action<int> removeAndFinalizeStream,
        int hbStreamId, byte[] compressed, bool endStreamFlag,
        byte[]? appendSuffix, int compressedLength)
        {
            var count = (uint)compressedLength > (uint)compressed.Length ? compressed.Length : compressedLength;
            var overrideHeaders = new HeaderCollection();
            var overrideListener = new MyHeaderListener(
                (name, value) => overrideHeaders.AddHeader(new HttpHeader(name, value)),
                isRequest: true);
            try
            {
                if (hpack.Decoder == null)
                {
                    hpack.HeaderTableSize = remoteSettings.HeaderTableSize;
                    hpack.Decoder = new Decoder(maxDecodedHeaderListBytes, hpack.HeaderTableSize);
                }
                else if (hpack.HeaderTableSize != remoteSettings.HeaderTableSize)
                {
                    hpack.HeaderTableSize = remoteSettings.HeaderTableSize;
                    hpack.Decoder.SetMaxHeaderTableSize(hpack.HeaderTableSize);
                }

                hpack.Decoder.Decode(compressed.AsSpan(0, count), overrideListener);
                if (hpack.Decoder.EndHeaderBlock())
                {
                    ReportException(logger, new ProxyHttpException(
                        "HTTP/2 header list too large on compressed-relay stream.", null, null));
                    removeAndFinalizeStream(hbStreamId);
                    await LockedWriteAsync(ownLegWriteLock, cancellationToken, () => SendRstStreamAsync(new Http2FrameHeader(),
                        new byte[9], hbStreamId, (Http2ErrorCode)0xb /* ENHANCE_YOUR_CALM */,
                        input));
                    return;
                }
            }
            catch (Exception ex)
            {
                ReportException(logger, new ProxyHttpException(
                    "Failed to decode HTTP/2 headers on compressed-relay stream", ex, null));
                await LockedWriteAsync(ownLegWriteLock, cancellationToken, () => SendGoAwayAsync(new Http2FrameHeader(), new byte[9],
                    connectionState.LastClientStreamId, Http2ErrorCode.CompressionError, input));
                throw;
            }

            ReadOnlyMemory<byte> blockToRelay = compressed.AsMemory(0, count);
            // Trailers / CONNECT (no :scheme) and already-matching schemes stay verbatim.
            if (!overrideListener.HasMalformedHeader
                && overrideListener.RawScheme.Length > 0
                && !overrideListener.RawScheme.Equals(compressedRelaySchemeOverride))
            {
                if (TryPatchStaticIndexedScheme(compressed, overrideListener.RawScheme,
                        compressedRelaySchemeOverride, out var patched, count))
                    blockToRelay = patched;
                else
                    blockToRelay = ReencodeCompressedRequestBlock(remoteSettings,
                        overrideListener, overrideHeaders, compressedRelaySchemeOverride);
            }

            if (isClient && connectionState.OriginRelayPool != null)
            {
                await RelayCompressedWithOriginPoolAsync(
                    connectionState, isClient, remoteSettings, cancellationToken,
                    hbStreamId, blockToRelay, endStreamFlag, appendSuffix)
                    .ConfigureAwait(false);
                return;
            }

            Http2FrameWriter? dedicatedWriter = null;
            if (!isClient && originReceiveLeg != null)
                dedicatedWriter = connectionState.ClientFrameWriter;

            EnqueueRelayedHeaderBlock(connectionState, isClient, remoteSettings,
                hbStreamId, blockToRelay, endStreamFlag, appendSuffix,
                dedicatedWriter, outputWriteLock, output);
        }
    }
}
