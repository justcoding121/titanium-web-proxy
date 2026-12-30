using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Tls;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Encoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.Http2
{
    internal partial class Http2Helper
    {
        /// <summary>
        ///     Direct socket write of a HEADERS block. Prefer <see cref="QueueSendHeader"/> so encode order
        ///     matches wire order on the dedicated frame writer. Kept for unit-test coverage of the legacy
        ///     path; production relay code must not call this.
        /// </summary>
        internal static ValueTask SendHeader(Http2Settings settings, Http2FrameHeader frameHeader, byte[] frameHeaderBuffer, RequestResponseBase rr, bool endStream, Stream output, bool pushPromise) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        {
            // Same HPACK lock as QueueSendHeader: Encoder + encode scratch are connection-direction scoped.
            ReadOnlyMemory<byte> block;
            lock (settings.Sync)
                block = EncodeHeaderBlock(settings, rr).ToArray();
            return WriteHeaderBlockAsync(frameHeader, frameHeaderBuffer, frameHeader.StreamId,
                pushPromise ? Http2FrameType.PushPromise : Http2FrameType.Headers, endStream,
                rr.Priority.HasValue, block, settings.MaxFrameSize, output);
        }

        /// <summary>
        ///     Encodes HEADERS on the frame-read loop, copies the framed bytes, and queues the socket write
        ///     so the loop can admit the next stream without awaiting peer I/O (encode on the read loop, queue the write, continue).
        ///     DATA frames for the same direction must also go through <see cref="Http2ConnectionState.EnqueueWriteRented"/>
        ///     so they cannot overtake this HEADERS on the wire.
        /// </summary>
        private static void QueueSendHeader(Http2ConnectionState connectionState, bool towardServer, // NOSONAR S107 -- Parameters kept explicit to avoid allocating options bags on hot bridge/pool paths.
            SemaphoreSlim writeLock, Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, RequestResponseBase rr, bool endStream, Stream output, bool pushPromise)
        {
            // BeforeRequest dispatches may finish on different thread-pool threads. Keep HPACK encoding and
            // write-chain admission atomic per direction so the connection-scoped dynamic table remains ordered.
            lock (settings.Sync)
            {
                var block = EncodeHeaderBlock(settings, rr);
                var framed = RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, frameHeader.StreamId,
                    pushPromise ? Http2FrameType.PushPromise : Http2FrameType.Headers, endStream,
                    rr.Priority.HasValue, block, settings.MaxFrameSize);
                connectionState.EnqueueWriteRented(towardServer, writeLock, output, framed.Array!, framed.Count);
                if (!towardServer && connectionState.Streams.TryGetValue(frameHeader.StreamId, out var responseState))
                    responseState.NoteResponseHeadersQueued();

                bool cancelBehindHeaders;
                lock (rr)
                {
                    rr.Http2HeadersQueued = true;
                    cancelBehindHeaders = towardServer && rr.Http2ClientResetBeforeHeaders;
                }

                // The client reset this stream while BeforeRequest was still running and the RST was held back
                // (see Http2ClientResetBeforeHeaders). Cancel right behind the HEADERS so the origin does not
                // keep serving a request nobody waits for; the RST can never overtake them on the FIFO.
                if (cancelBehindHeaders)
                    QueueRstStreamFrameTowardServer(connectionState, writeLock, output, frameHeader.StreamId,
                        Http2ErrorCode.Cancel);
            }
        }

        private static void QueueRstStreamFrameTowardServer(Http2ConnectionState connectionState,
            SemaphoreSlim writeLock, Stream output, int streamId, Http2ErrorCode errorCode)
        {
            const int frameSize = 9 + 4;
            var rented = Http2WireBufferPool.Shared.Rent(frameSize);
            var rstFrameHeader = new Http2FrameHeader
            {
                StreamId = streamId,
                Type = Http2FrameType.RstStream,
                Length = 4,
                Flags = 0
            };
            rstFrameHeader.CopyToBuffer(rented);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(9), (uint)errorCode);
            connectionState.EnqueueWriteRented(towardServer: true, writeLock, output, rented, frameSize);
        }

        /// <summary>
        ///     Called when the client resets a stream. Returns true when the origin has not been sent this
        ///     stream's HEADERS yet (BeforeRequest still running), in which case the RST must not be relayed:
        ///     it would be an RST on an idle stream. The reset is recorded on the request so the HEADERS, if
        ///     they are queued later, are immediately followed by a RST.
        /// </summary>
        internal static bool TryHoldClientResetUntilHeaders(Http2ConnectionState connectionState,
            Http2StreamState resetStream)
        {
            if (connectionState.OriginRelayPool != null
                || resetStream.IsCompressedRelay
                || resetStream.CapturedCompressedHeaders != null
                || resetStream.IsExternalBridge
                || resetStream.IsExtendedConnect
                || resetStream.SessionArgs?.HttpClient.Request is not { } request)
                return false;

            lock (request)
            {
                if (request.Http2HeadersQueued)
                    return false;

                request.Http2ClientResetBeforeHeaders = true;
                return true;
            }
        }

        private static void QueueSendHeaderTowardServer(Http2ConnectionState connectionState, // NOSONAR S107 -- Parameters kept explicit to avoid allocating options bags on hot bridge/pool paths.
            SemaphoreSlim serverWriteLock, Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, RequestResponseBase rr, bool endStream, Stream output, bool pushPromise) =>
            QueueSendHeader(connectionState, towardServer: true, serverWriteLock, settings, frameHeader,
                frameHeaderBuffer, rr, endStream, output, pushPromise);

        /// <summary>
        ///     Frames <paramref name="payload"/> as one DATA frame into a rented buffer and queues it on the
        ///     same dedicated writer FIFO as <see cref="QueueSendHeader"/> so DATA cannot overtake HEADERS
        ///     on that direction. The caller must already hold the flow-control reservation for
        ///     <paramref name="payload"/> when the payload is non-empty.
        /// </summary>
        private static void QueueDataFrame(Http2ConnectionState connectionState, bool towardServer,
            SemaphoreSlim writeLock, Stream output, int streamId, ReadOnlyMemory<byte> payload, bool endStream)
        {
            var total = 9 + payload.Length;
            var rented = Http2WireBufferPool.Shared.Rent(total);
            var dataFrameHeader = new Http2FrameHeader
            {
                StreamId = streamId,
                Type = Http2FrameType.Data,
                Length = payload.Length,
                Flags = endStream ? Http2FrameFlag.EndStream : 0
            };
            dataFrameHeader.CopyToBuffer(rented);
            payload.Span.CopyTo(rented.AsSpan(9));
            connectionState.EnqueueWriteRented(towardServer, writeLock, output, rented, total);
        }

        /// <summary>
        ///     Frames <paramref name="payload"/> as one client-bound DATA frame into a rented buffer and
        ///     queues it on the dedicated client frame writer. The caller must already hold the
        ///     flow-control reservation for <paramref name="payload"/>. Used by the synthetic/bridge
        ///     response paths so responses from many concurrent streams coalesce into few socket writes
        ///     instead of each taking <see cref="Http2ConnectionState.ClientWriteLock"/> per frame.
        /// </summary>
        private static void QueueDataFrame(Http2ConnectionState connectionState, Stream clientStream,
            int streamId, ReadOnlyMemory<byte> payload, bool endStream) =>
            QueueDataFrame(connectionState, towardServer: false, connectionState.ClientWriteLock,
                clientStream, streamId, payload, endStream);

        /// <summary>
        ///     Off-loop variant used by <see cref="SendBody"/>: may await flow-control credit because it
        ///     does not run on the shared frame reader.
        /// </summary>
        private static async ValueTask QueueSendDataAsync(Http2ConnectionState connectionState, bool towardServer, // NOSONAR S107 -- DATA send keeps frame fields explicit; a context object would allocate on this path.
            SemaphoreSlim writeLock, int streamId, ReadOnlyMemory<byte> data, bool endStream, int maxFrameSize,
            Http2FlowController flow, Stream output, CancellationToken cancellationToken)
        {
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            if (data.Length == 0)
            {
                QueueDataFrame(connectionState, towardServer, writeLock, output, streamId,
                    ReadOnlyMemory<byte>.Empty, endStream);
                return;
            }

            var pos = 0;
            while (pos < data.Length)
            {
                var frameLength = Math.Min(maxFrameSize, data.Length - pos);
                var isLastFrame = pos + frameLength >= data.Length;
                await flow.ReserveAsync(streamId, frameLength, cancellationToken).ConfigureAwait(false);
                QueueDataFrame(connectionState, towardServer, writeLock, output, streamId,
                    data.Slice(pos, frameLength), isLastFrame && endStream);
                pos += frameLength;
            }
        }

        /// <summary>
        ///     Same framing as <see cref="SendData"/>, but frames are queued on the dedicated writer FIFO
        ///     used by <see cref="QueueSendHeader"/>. Never awaits <see cref="Http2FlowController.ReserveAsync"/>:
        ///     parking the shared frame reader on credit would HOL-block WINDOW_UPDATE (and every other
        ///     stream). When credit is short, payload bytes go onto <paramref name="deferred"/> and drain
        ///     when the peer grants window — same shape as the compressed-relay DATA path.
        ///     <para>
        ///         <see cref="QueueSendDataResult.EndStreamDeferred"/>: END_STREAM is parked on
        ///         <paramref name="deferred"/>; the caller must not half-close / <c>RemoveStream</c> (that cancels
        ///         the deferred queue and drops the flow window) — the drain's end-stream callback closes.
        ///         <see cref="QueueSendDataResult.CapExceeded"/>: the per-stream cap rejected bytes; the caller
        ///         must reset the stream (silently dropping them would hang the peer).
        ///     </para>
        /// </summary>
        private static QueueSendDataResult QueueSendData(Http2ConnectionState connectionState, bool towardServer, // NOSONAR S107, S3776 -- Per-frame DATA queue shares flow-control state; splitting or boxing the args would change the send path.
            SemaphoreSlim writeLock, int streamId, ReadOnlyMemory<byte> data, bool endStream, int maxFrameSize,
            Http2FlowController flow, Http2DeferredOutboundData deferred, Stream output)
        {
            if (maxFrameSize <= 0) maxFrameSize = 16384;
            var result = QueueSendDataResult.Sent;

            if (data.Length == 0)
            {
                if (deferred.PendingCount(streamId) > 0)
                {
                    // End-stream must not overtake deferred bytes.
                    var empty = Http2WireBufferPool.Shared.Rent(1);
                    if (!deferred.TryEnqueue(streamId, empty, 0, 0, endStream))
                    {
                        Http2WireBufferPool.Shared.Return(empty);
                        return QueueSendDataResult.CapExceeded;
                    }

                    return endStream ? QueueSendDataResult.EndStreamDeferred : QueueSendDataResult.Sent;
                }

                QueueDataFrame(connectionState, towardServer, writeLock, output, streamId,
                    ReadOnlyMemory<byte>.Empty, endStream);
                return QueueSendDataResult.Sent;
            }

            var pos = 0;
            while (pos < data.Length)
            {
                var remaining = data.Length - pos;
                var want = Math.Min(maxFrameSize, remaining);
                var isLastSlice = pos + want >= data.Length;

                if (deferred.PendingCount(streamId) > 0)
                {
                    var rented = Http2WireBufferPool.Shared.Rent(want);
                    data.Span.Slice(pos, want).CopyTo(rented);
                    if (!deferred.TryEnqueue(streamId, rented, 0, want, isLastSlice && endStream))
                    {
                        Http2WireBufferPool.Shared.Return(rented);
                        return QueueSendDataResult.CapExceeded;
                    }

                    if (isLastSlice && endStream)
                        result = QueueSendDataResult.EndStreamDeferred;
                    pos += want;
                    continue;
                }

                var reserved = flow.TryReservePartial(streamId, want);
                if (reserved > 0)
                {
                    QueueDataFrame(connectionState, towardServer, writeLock, output, streamId,
                        data.Slice(pos, reserved), isLastSlice && reserved == want && endStream);
                    pos += reserved;
                }

                if (reserved < want)
                {
                    var rem = want - reserved;
                    var rented = Http2WireBufferPool.Shared.Rent(rem);
                    data.Span.Slice(pos, rem).CopyTo(rented);
                    if (!deferred.TryEnqueue(streamId, rented, 0, rem, isLastSlice && endStream))
                    {
                        Http2WireBufferPool.Shared.Return(rented);
                        return QueueSendDataResult.CapExceeded;
                    }

                    if (isLastSlice && endStream)
                        result = QueueSendDataResult.EndStreamDeferred;
                    pos += rem;
                }
            }

            return result;
        }

        private enum QueueSendDataResult
        {
            Sent,
            EndStreamDeferred,
            CapExceeded,
        }

        /// <summary>
        ///     Queues a client-bound RST_STREAM through the same FIFO as the stream's queued HEADERS/DATA so
        ///     it cannot overtake them on the wire (a direct locked write could).
        /// </summary>
        internal static void QueueRstStreamFrame(Http2ConnectionState connectionState, Stream clientStream,
            int streamId, Http2ErrorCode errorCode)
        {
            const int frameSize = 9 + 4;
            var rented = Http2WireBufferPool.Shared.Rent(frameSize);
            var rstFrameHeader = new Http2FrameHeader
            {
                StreamId = streamId,
                Type = Http2FrameType.RstStream,
                Length = 4,
                Flags = 0
            };
            rstFrameHeader.CopyToBuffer(rented);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(9), (uint)errorCode);
            connectionState.EnqueueWriteRented(towardServer: false, connectionState.ClientWriteLock,
                clientStream, rented, frameSize);
        }

        /// <summary>
        ///     Encodes and sends the given trailing headers (RFC 7230 ?4.1.2 / RFC 7540 ?8.1.2.1) as a
        ///     HEADERS frame carrying no pseudo-headers, using the same persistent per-direction HPACK
        ///     encoder as <see cref="SendHeader" /> so the destination's dynamic table stays in sync
        ///     regardless of whether trailers are actually present on a given message.
        ///     The block is encoded and enqueued on the direction's ordered FIFO under one
        ///     <c>settings.Sync</c> hold (same contract as <see cref="QueueSendHeader"/>): a direct write
        ///     would let this block overtake earlier-encoded HEADERS still queued on the dedicated writer,
        ///     and the peer's HPACK decoder would desynchronize (COMPRESSION_ERROR).
        /// </summary>
        internal static void QueueSendTrailer(Http2ConnectionState connectionState, bool towardServer, // NOSONAR S107 -- Trailer encode keeps the same explicit frame fields as QueueSendHeader.
            SemaphoreSlim writeLock, Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, int streamId, HeaderCollection trailingHeaders, bool endStream, Stream output)
        {
            lock (settings.Sync)
            {
                var encoder = settings.Encoder;
                if (encoder == null)
                {
                    encoder = new Encoder(RfcDefaultHeaderTableSize);
                    settings.Encoder = encoder;
                }

                var ms = settings.GetEncodeStream();
                var writer = settings.GetEncodeWriter();

                // Same RFC 7541 §6.3 dual-DTSU logic as SendHeader (see the detailed comment there).
                var minSizeT = settings.MinHeaderTableSizeSinceLastEncode;
                var curSizeT = settings.HeaderTableSize;
                if (encoder.MaxHeaderTableSize != minSizeT)
                    encoder.SetMaxHeaderTableSize(writer, minSizeT);
                if (encoder.MaxHeaderTableSize != curSizeT)
                    encoder.SetMaxHeaderTableSize(writer, curSizeT);
                settings.NotifyHeaderBlockEncoded();

                foreach (var header in trailingHeaders)
                {
                    // See the matching comment in SendHeader: field names must be lowercase on the wire.
                    var nameData = header.NameData;
                    if (HasUpperCaseAscii(nameData))
                        nameData = AsciiToLowerByteString(nameData);
                    encoder.EncodeHeader(writer, nameData, header.ValueData);
                }

                writer.Flush();
                // RentFramedHeaderBlock copies out of the shared encode scratch before the lock is released.
                var framed = RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, streamId, Http2FrameType.Headers,
                    endStream, false, GetMemoryStreamMemory(ms), settings.MaxFrameSize);
                connectionState.EnqueueWriteRented(towardServer, writeLock, output, framed.Array!, framed.Count);
            }
        }

        private static ReadOnlyMemory<byte> GetMemoryStreamMemory(MemoryStream ms)
        {
            if (ms.TryGetBuffer(out var segment))
                return segment.AsMemory(0, (int)ms.Length);
            return ms.ToArray();
        }

        /// <summary>
        ///     Builds HEADERS/CONTINUATION wire bytes into an ArrayPool buffer (caller owns the rent).
        /// </summary>
        private static ArraySegment<byte> RentFramedHeaderBlock(Http2FrameHeader frameHeader, // NOSONAR S107 -- Frame fields stay explicit.
            byte[] frameHeaderBuffer, int streamId, Http2FrameType type, bool endStream, bool hasPriority,
            ReadOnlyMemory<byte> data, int maxFrameSize) =>
            RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, streamId, type, endStream, hasPriority, data,
                ReadOnlyMemory<byte>.Empty, maxFrameSize);

        private static ArraySegment<byte> RentFramedHeaderBlock(Http2FrameHeader? frameHeader, // NOSONAR S107, S1172 -- Frame fields stay explicit; frameHeaderBuffer retained for call-site IL match.
            byte[] frameHeaderBuffer, // NOSONAR S1172 -- retained for call-site IL match.
            int streamId, Http2FrameType type, bool endStream, bool hasPriority,
            ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> append, int maxFrameSize)
        {
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            var dataLen = data.Length + append.Length;
            var frameCount = dataLen == 0 ? 1 : (dataLen + maxFrameSize - 1) / maxFrameSize;
            var total = frameCount * 9 + dataLen;
            var rented = Http2WireBufferPool.Shared.Rent(total);
            var dest = rented.AsSpan(0, total);
            var destPos = 0;
            var pos = 0;
            var first = true;

            if (frameHeader != null)
                frameHeader.StreamId = streamId;

            do
            {
                var chunkLength = Math.Min(maxFrameSize, dataLen - pos);
                var isLast = pos + chunkLength >= dataLen;
                var frameType = first ? type : Http2FrameType.Continuation;

                var flags = (Http2FrameFlag)0;
                if (isLast)
                    flags |= Http2FrameFlag.EndHeaders;
                if (first)
                {
                    if (endStream) flags |= Http2FrameFlag.EndStream;
                    if (hasPriority) flags |= Http2FrameFlag.Priority;
                }

                if (frameHeader != null)
                {
                    frameHeader.Type = frameType;
                    frameHeader.Length = chunkLength;
                    frameHeader.Flags = flags;
                }

                Http2FrameHeader.Write(dest.Slice(destPos), chunkLength, frameType, flags, streamId);
                destPos += 9;
                if (chunkLength > 0)
                {
                    CopyHeaderBlockSegment(data, append, pos, dest.Slice(destPos, chunkLength));
                    destPos += chunkLength;
                }

                pos += chunkLength;
                first = false;
            } while (pos < dataLen);

            return new ArraySegment<byte>(rented, 0, total);
        }

        private static void CopyHeaderBlockSegment(ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> append, int start,
            Span<byte> dest)
        {
            if (start >= data.Length)
            {
                append.Span.Slice(start - data.Length, dest.Length).CopyTo(dest);
                return;
            }

            if (start + dest.Length <= data.Length)
            {
                data.Span.Slice(start, dest.Length).CopyTo(dest);
                return;
            }

            var fromData = data.Length - start;
            data.Span.Slice(start, fromData).CopyTo(dest);
            append.Span.Slice(0, dest.Length - fromData).CopyTo(dest.Slice(fromData));
        }

        /// <summary>
        ///     Writes one already-HPACK-encoded header block as a HEADERS (or PUSH_PROMISE) frame followed
        ///     by as many CONTINUATION frames as needed so that no single frame's payload exceeds the
        ///     destination's advertised SETTINGS_MAX_FRAME_SIZE (RFC 7540 ?4.2/?6.10). END_HEADERS is set
        ///     only on the last frame of the sequence; END_STREAM/PRIORITY (when applicable) are set only
        ///     on the first, matching the semantics of the frame types they belong to. HEADERS/CONTINUATION
        ///     frames are not subject to flow control (RFC 7540 ?6.9), so no reservation is made here.
        /// </summary>
        private static ValueTask WriteHeaderBlockAsync(Http2FrameHeader frameHeader, byte[] frameHeaderBuffer, // NOSONAR S107 -- Frame fields are kept explicit in this low-level encoder helper.
            int streamId, Http2FrameType type, bool endStream, bool hasPriority, ReadOnlyMemory<byte> data,
            int maxFrameSize, Stream output)
        {
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            frameHeader.StreamId = streamId;

            // Common case: one frame fits — WriteTwoAsync already sync-completes when possible.
            if (data.Length <= maxFrameSize)
            {
                frameHeader.Type = type;
                frameHeader.Length = data.Length;
                var flags = Http2FrameFlag.EndHeaders;
                if (endStream) flags |= Http2FrameFlag.EndStream;
                if (hasPriority) flags |= Http2FrameFlag.Priority;
                frameHeader.Flags = flags;
                frameHeader.CopyToBuffer(frameHeaderBuffer);
                return WriteTwoAsync(output, frameHeaderBuffer.AsMemory(0, 9), data);
            }

            return WriteHeaderBlockMultiAsync(frameHeader, frameHeaderBuffer, streamId, type, endStream,
                hasPriority, data, maxFrameSize, output);
        }

        private static async ValueTask WriteHeaderBlockMultiAsync(Http2FrameHeader frameHeader, // NOSONAR S107 -- CONTINUATION writer keeps the same explicit frame fields as WriteHeaderBlockAsync.
            byte[] frameHeaderBuffer, int streamId, Http2FrameType type, bool endStream, bool hasPriority,
            ReadOnlyMemory<byte> data, int maxFrameSize, Stream output)
        {
            frameHeader.StreamId = streamId;

            var pos = 0;
            var first = true;
            do
            {
                var chunkLength = Math.Min(maxFrameSize, data.Length - pos);
                var isLast = pos + chunkLength >= data.Length;

                frameHeader.Type = first ? type : Http2FrameType.Continuation;
                frameHeader.Length = chunkLength;

                var flags = (Http2FrameFlag)0;
                if (isLast)
                    flags |= Http2FrameFlag.EndHeaders;

                if (first)
                {
                    if (endStream) flags |= Http2FrameFlag.EndStream;
                    if (hasPriority) flags |= Http2FrameFlag.Priority;
                }

                frameHeader.Flags = flags;

                frameHeader.CopyToBuffer(frameHeaderBuffer);
                await WriteTwoAsync(output, frameHeaderBuffer.AsMemory(0, 9), data.Slice(pos, chunkLength));

                pos += chunkLength;
                first = false;
            } while (pos < data.Length);
        }

        /// <summary>
        ///     Sends a message whose body the handler buffered (GetRequestBody / GetResponseBody): HEADERS
        ///     (unless dispatch already queued them) followed by the DATA frames.
        ///     Both go through the direction's ordered writer FIFO (<see cref="QueueSendHeader"/> /
        ///     <see cref="QueueSendData"/>), never a direct socket write. These HEADERS are encoded late,
        ///     after the frame loop has already encoded and queued HEADERS for other streams. A direct
        ///     write here landed on the wire ahead of those queued blocks although it was encoded after
        ///     them, so the peer's HPACK decoder desynchronized (COMPRESSION_ERROR / illegal index), and a
        ///     DATA frame could precede its own HEADERS. Awaiting the legacy write chain does not help: the
        ///     dedicated frame writers never feed it. The FIFO also means no write lock is held while
        ///     waiting for flow-control credit.
        /// </summary>
        internal static async ValueTask SendBody(Http2ConnectionState connectionState, bool towardServer, // NOSONAR S107 -- Frame-writing state is kept explicit for this low-level helper.
            Http2Settings settings, RequestResponseBase rr, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, int maxDataFrameSize, Http2FlowController flow, Stream output,
            CancellationToken cancellationToken, SemaphoreSlim writeLock)
        {
            var body = rr.CompressBodyAndUpdateContentLength();
            var hasBody = rr.HasBody && rr.IsBodyRead;
            if (hasBody && body == null)
                throw new InvalidOperationException("An HTTP/2 body was marked as read but is unavailable.");

            // Dispatch may already have queued HEADERS. Encoding them again makes the peer decode the
            // priority prefix as HPACK (COMPRESSION_ERROR) or reject the second block (PROTOCOL_ERROR).
            var streamId = frameHeader.StreamId;
            var hasTrailers = rr.HasTrailingHeaders;
            // END_STREAM belongs on the trailer HEADERS when trailers are present (RFC 9113 §8.1).
            if (!rr.Http2HeadersQueued)
                QueueSendHeader(connectionState, towardServer, writeLock, settings, frameHeader,
                    frameHeaderBuffer, rr, endStream: !hasBody && !hasTrailers, output, pushPromise: false);

            var maxFrameSize = settings.MaxFrameSize > 0
                ? Math.Min(maxDataFrameSize, settings.MaxFrameSize)
                : maxDataFrameSize;

            // A unary message whose body fits one frame is DATA immediately followed by the terminal trailer
            // HEADERS. One enqueue means one TCP segment (and one TLS record) instead of the client waiting
            // for a second flush to learn the call completed, which is the whole latency of a small gRPC call.
            if (hasBody && hasTrailers && body!.Length <= maxFrameSize
                && body.Length <= Http2FrameWriter.SmallUnaryFrameBytes)
            {
                // Encode the trailer once and reuse those exact bytes either way, so this decision can never
                // encode a block twice (which would desync the connection's HPACK encoder state).
                var trailer = RentFramedTrailers(settings, frameHeader, frameHeaderBuffer, streamId,
                    rr.TrailingHeaders, endStream: true);
                var pair = Http2FrameIntake.FrameHeaderPrefix + body.Length + trailer.Count;
                var transferred = false;
                try
                {
                    // The pair is only worth one rent when it still fits the shared pool's 64 KiB
                    // small-object bucket; past that, stream the DATA and enqueue the trailer separately.
                    if (PairFitsSmallObjectPool(pair))
                    {
                        // SendBody runs off the frame loop, so awaiting credit here is safe. The pair gets
                        // its own rent, so this trailer block still returns to the pool below.
                        await QueuePrewrappedBodyWithTrailerAsync(connectionState, towardServer, writeLock,
                            streamId, body, trailer, flow, output, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await QueueSendDataAsync(connectionState, towardServer, writeLock, streamId, body,
                            endStream: false, maxFrameSize, flow, output, cancellationToken).ConfigureAwait(false);
                        // Ownership of the framed trailer block passes to the writer here.
                        connectionState.EnqueueWriteRented(towardServer, writeLock, output, trailer.Array!,
                            trailer.Count);
                        transferred = true;
                    }
                }
                finally
                {
                    if (!transferred)
                        Http2WireBufferPool.Shared.Return(trailer.Array!);
                }

                return;
            }

            if (hasBody)
            {
                // SendBody runs off the frame loop (admission / body-complete); awaiting credit is safe.
                await QueueSendDataAsync(connectionState, towardServer, writeLock, streamId, body!,
                    endStream: !hasTrailers, maxFrameSize, flow, output, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (hasTrailers)
                QueueSendTrailer(connectionState, towardServer, writeLock, settings, frameHeader,
                    frameHeaderBuffer, streamId, rr.TrailingHeaders, endStream: true, output);
        }

        /// <summary>
        ///     Largest rent the shared pool still answers from the small-object heap. A framed DATA+trailer
        ///     pair past this size would rent a 128 KiB buffer on every unary call, so it streams instead.
        /// </summary>
        private const int SmallObjectPoolBytes = 65_536;

        /// <summary>
        ///     True when a framed DATA+trailer pair may share one rent. Past
        ///     <see cref="SmallObjectPoolBytes" /> the pair streams instead, because the extra transport write
        ///     is cheaper than a large-object-heap rent per unary call.
        /// </summary>
        internal static bool PairFitsSmallObjectPool(int pairWireBytes) => pairWireBytes <= SmallObjectPoolBytes;

        /// <summary>
        ///     Frames one DATA payload and an already-encoded terminal trailer HEADERS block into a single
        ///     rented buffer and enqueues it once, so a client sees the end of a unary call without a second
        ///     write. The caller owns <paramref name="trailer" /> and returns it.
        /// </summary>
        private static async ValueTask QueuePrewrappedBodyWithTrailerAsync(
            Http2ConnectionState connectionState, bool towardServer, SemaphoreSlim writeLock, int streamId,
            byte[] body, ArraySegment<byte> trailer, Http2FlowController flow, Stream output,
            CancellationToken cancellationToken)
        {
            await flow.ReserveAsync(streamId, body.Length, cancellationToken).ConfigureAwait(false);

            var offset = Http2FrameIntake.FrameHeaderPrefix;
            var total = offset + body.Length + trailer.Count;
            var rented = Http2WireBufferPool.Shared.Rent(total);
            Http2FrameHeader.Write(rented, body.Length, Http2FrameType.Data, 0, streamId);
            body.CopyTo(rented.AsSpan(offset));
            trailer.AsSpan().CopyTo(rented.AsSpan(offset + body.Length));
            connectionState.EnqueueWriteRented(towardServer, writeLock, output, rented, total);
        }

        /// <summary>
        ///     Sends a buffered request once every earlier request on the connection has been admitted, so the
        ///     origin sees HEADERS in increasing stream-id order (RFC 9113 §5.1.1: a lower id after a higher
        ///     one is a connection PROTOCOL_ERROR). Runs off the frame loop: the frame that completes the
        ///     earlier request's body may sit behind this stream's END_STREAM, so the loop must never wait here.
        ///     Always completes <paramref name="admitted"/> so later requests are never held back.
        /// </summary>
        internal static async Task SendBufferedRequestAfterAdmissionAsync(Http2ConnectionState connectionState, // NOSONAR S107 -- Frame-writing state is kept explicit for this low-level helper.
            Http2Settings settings, Request request, int streamId, int maxDataFrameSize, Http2FlowController flow,
            Stream serverOutput, Stream clientStream, SemaphoreSlim serverWriteLock, Task admitAfter,
            TaskCompletionSource<bool> admitted, ILogger logger, SessionEventArgs? args,
            CancellationToken cancellationToken)
        {
            try
            {
                try
                {
                    await admitAfter.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The earlier request failing is its own problem; this one is still ordered after it.
                }

                if (!connectionState.Streams.ContainsKey(streamId))
                    return; // reset or closed while waiting: nothing to send

                await SendBody(connectionState, towardServer: true, settings, request,
                    new Http2FrameHeader { StreamId = streamId }, new byte[9], maxDataFrameSize, flow, serverOutput,
                    cancellationToken, serverWriteLock).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // connection is going away
            }
            catch (Exception ex)
            {
                ReportException(logger, new ProxyHttpException("HTTP/2 buffered request send failed", ex, args));
                QueueRstStreamFrame(connectionState, clientStream, streamId, Http2ErrorCode.InternalError);
            }
            finally
            {
                admitted.TrySetResult(true);
            }
        }

        /// <summary>
        ///     Sends the given bytes as one or more HTTP/2 DATA frames on the specified stream, splitting on
        ///     the peer's max frame size. An END_STREAM flag is set on the final frame when endStream is true.
        ///     Each frame's payload is reserved against <paramref name="flow" /> before being written, so
        ///     this never exceeds the destination's flow-control window (RFC 7540 ?6.9).
        /// </summary>
        /// <param name="writeLock">
        ///     Optional socket write lock. When provided, <see cref="Http2FlowController.ReserveAsync" /> runs
        ///     <em>before</em> the lock is taken so inbound WINDOW_UPDATE on the peer read loop can still be
        ///     processed while this writer is waiting for credit. Holding the write lock across
        ///     <c>ReserveAsync</c> deadlocks HTTP/2 clients (notably .NET <c>HttpClient</c>) once the 64 KiB
        ///     default window is exhausted — the peer cannot deliver WINDOW_UPDATE if the read loop is
        ///     blocked trying to take the same lock for control-frame replies. Matches the order used by
        ///     the main <see cref="CopyHttp2FrameAsync" /> DATA relay.
        /// </param>
        /// <summary>
        ///     Direct socket write of DATA frames. Prefer <see cref="QueueSendData"/> so DATA cannot overtake
        ///     HEADERS still queued on the dedicated frame writer. Kept for unit-test coverage of the legacy
        ///     path; production relay code must not call this.
        /// </summary>
        internal static async ValueTask SendData(Http2FrameHeader frameHeader, byte[] frameHeaderBuffer, int streamId, // NOSONAR S107 -- Frame-writing state is kept explicit for this low-level helper.
            ReadOnlyMemory<byte> data, bool endStream, int maxFrameSize, Http2FlowController flow, Stream output,
            CancellationToken cancellationToken, SemaphoreSlim? writeLock = null)
        {
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            frameHeader.StreamId = streamId;
            frameHeader.Type = Http2FrameType.Data;

            if (data.Length == 0)
            {
                if (writeLock != null) await writeLock.WaitAsync(cancellationToken);
                try
                {
                    frameHeader.Length = 0;
                    frameHeader.Flags = endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0;
                    frameHeader.CopyToBuffer(frameHeaderBuffer);
                    await output.WriteAsync(frameHeaderBuffer.AsMemory(), cancellationToken);
                }
                finally
                {
                    writeLock?.Release();
                }

                return;
            }

            var pos = 0;
            while (pos < data.Length)
            {
                var frameLength = Math.Min(maxFrameSize, data.Length - pos);
                var isLastFrame = pos + frameLength >= data.Length;

                // Always reserve outside writeLock (see parameter remarks).
                await flow.ReserveAsync(streamId, frameLength, cancellationToken);

                if (writeLock != null) await writeLock.WaitAsync(cancellationToken);
                try
                {
                    frameHeader.Length = frameLength;
                    frameHeader.Flags = isLastFrame && endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0;
                    frameHeader.CopyToBuffer(frameHeaderBuffer);
                    await output.WriteAsync(frameHeaderBuffer.AsMemory(), cancellationToken);
                    await output.WriteAsync(data.Slice(pos, frameLength), cancellationToken);
                }
                finally
                {
                    writeLock?.Release();
                }

                pos += frameLength;
            }
        }

        /// <summary>Writes an RST_STREAM frame (RFC 7540 ?6.4) resetting the given stream with the given error code.</summary>
        internal static ValueTask SendRstStreamAsync(Http2FrameHeader frameHeader, byte[] frameHeaderBuffer,
            int streamId, Http2ErrorCode errorCode, Stream output)
        {
            if (errorCode != Http2ErrorCode.NoError) ProxyMetrics.ParserError("http2");

            frameHeader.StreamId = streamId;
            frameHeader.Type = Http2FrameType.RstStream;
            frameHeader.Flags = 0;
            frameHeader.Length = 4;
            frameHeader.CopyToBuffer(frameHeaderBuffer);

            var payload = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(payload, (int)errorCode);
            return WriteTwoAsync(output, frameHeaderBuffer.AsMemory(0, 9), payload.AsMemory(0, 4));
        }

        /// <summary>
        ///     Writes a GOAWAY frame (RFC 9113 §6.8) announcing connection-level shutdown with the given error code.
        /// </summary>
        /// <remarks>
        ///     <para>
        ///         RFC 9113 §6.8: <c>Last-Stream-ID</c> is the highest stream ID the sender has <em>processed</em>,
        ///         not merely received. Callers should pass <c>connectionState.LastClientStreamId</c> (or the
        ///         equivalent highest-processed value for that leg) rather than the ID of the offending frame.
        ///         Using the offending-frame ID is too low when other streams were processed first, causing the
        ///         peer to unnecessarily retry already-processed streams. Browsers are tolerant of this, but it
        ///         is technically incorrect.
        ///     </para>
        /// </remarks>
        internal static async ValueTask SendGoAwayAsync(Http2FrameHeader frameHeader, byte[] frameHeaderBuffer,
            int lastStreamId, Http2ErrorCode errorCode, Stream output)
        {
            if (errorCode != Http2ErrorCode.NoError)
            {
                ProxyMetrics.ParserError("http2");

                // The call site is the only record of why the proxy gave up on the connection; the browser only
                // reports a bare ERR_HTTP2_PROTOCOL_ERROR. The stack names the validation branch that fired.
                var diagnosticsLogger = ProxyDiagnostics.Logger;
                if (diagnosticsLogger.IsEnabled(LogLevel.Debug))
                    diagnosticsLogger.LogDebug("Sending HTTP/2 GOAWAY({ErrorCode}) lastStreamId={LastStreamId}{NewLine}{Stack}",
                        errorCode, lastStreamId, Environment.NewLine, Environment.StackTrace);
            }

            frameHeader.StreamId = 0;
            frameHeader.Type = Http2FrameType.GoAway;
            frameHeader.Flags = 0;
            frameHeader.Length = GoAwayPayloadLength;
            frameHeader.CopyToBuffer(frameHeaderBuffer);

            var payload = new byte[GoAwayPayloadLength];
            WriteGoAwayPayload(payload, lastStreamId, errorCode);
            await WriteTwoAsync(output, frameHeaderBuffer.AsMemory(0, 9), payload.AsMemory(0, GoAwayPayloadLength));

            // GOAWAY is often immediately followed by connection teardown (the sending relay returns
            // and cancels its peer). Flushing here ensures the frame reaches the wire before the socket
            // closes; otherwise clients can observe a TCP RST without ever seeing the error code.
            await output.FlushAsync();
        }

        /// <summary>Writes a WINDOW_UPDATE frame (RFC 7540 ?6.9) granting the given amount of flow-control credit.</summary>
        internal static ValueTask SendWindowUpdateAsync(Http2FrameHeader frameHeader, byte[] frameHeaderBuffer,
            int streamId, int increment, Stream output)
        {
            if (increment <= 0) return default;

            frameHeader.StreamId = streamId;
            frameHeader.Type = Http2FrameType.WindowUpdate;
            frameHeader.Flags = 0;
            frameHeader.Length = 4;
            frameHeader.CopyToBuffer(frameHeaderBuffer);

            var payload = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(payload, increment & 0x7fffffff);
            return WriteTwoAsync(output, frameHeaderBuffer.AsMemory(0, 9), payload.AsMemory(0, 4));
        }

        /// <summary>
        ///     HPACK-encodes <paramref name="rr"/> into a rented framed HEADERS/CONTINUATION block.
        ///     Takes <c>lock(settings.Sync)</c> around encode unless <paramref name="encoderAlreadyExclusive"/>
        ///     (origin <c>SendAsync</c> already holds <c>writeLock</c>, which serializes the Encoder).
        /// </summary>
        internal static ArraySegment<byte> RentFramedHeaders(Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, RequestResponseBase rr, bool endStream, bool pushPromise = false,
            bool encoderAlreadyExclusive = false)
        {
            if (encoderAlreadyExclusive)
            {
                var block = EncodeHeaderBlock(settings, rr);
                return RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, frameHeader.StreamId,
                    pushPromise ? Http2FrameType.PushPromise : Http2FrameType.Headers, endStream,
                    rr.Priority.HasValue, block, settings.MaxFrameSize);
            }

            lock (settings.Sync)
            {
                var block = EncodeHeaderBlock(settings, rr);
                return RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, frameHeader.StreamId,
                    pushPromise ? Http2FrameType.PushPromise : Http2FrameType.Headers, endStream,
                    rr.Priority.HasValue, block, settings.MaxFrameSize);
            }
        }

        /// <summary>
        ///     HPACK-encodes <paramref name="rr"/> and enqueues the framed HEADERS/CONTINUATION bytes.
        ///     When <paramref name="encoderAlreadyExclusive"/> is set (origin writeLock held), skips the
        ///     nested <c>settings.Sync</c>, which would otherwise nest a second lock and the encode inside
        ///     the writeLock and convoy multiplexed streams.
        /// </summary>
        internal static void EnqueueDirectRequest(Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, int streamId, bool endStream, Http2FrameWriter writer,
            ReadOnlyMemory<byte> message, in H1FlatRequestHead head, bool https, ReadOnlyMemory<byte> authority)
        {
            var encoder = settings.Encoder;
            if (encoder == null)
            {
                encoder = new Encoder(RfcDefaultHeaderTableSize);
                settings.Encoder = encoder;
            }

            var ms = settings.GetEncodeStream();
            var encodeWriter = settings.GetEncodeWriter();
            var minSize = settings.MinHeaderTableSizeSinceLastEncode;
            var curSize = settings.HeaderTableSize;
            if (encoder.MaxHeaderTableSize != minSize)
                encoder.SetMaxHeaderTableSize(encodeWriter, minSize);
            if (encoder.MaxHeaderTableSize != curSize)
                encoder.SetMaxHeaderTableSize(encodeWriter, curSize);
            settings.NotifyHeaderBlockEncoded();
            H1H2DirectWire.EncodeRequest(encoder, encodeWriter, message, head, https, authority);
            encodeWriter.Flush();
            var framed = RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, streamId, Http2FrameType.Headers,
                endStream, false, GetMemoryStreamMemory(ms), settings.MaxFrameSize);
            writer.EnqueueRented(framed.Array!, framed.Count);
        }

        internal static void EnqueueHeader(Http2Settings settings, Http2FrameHeader frameHeader, // NOSONAR S107 -- Frame-writing state is kept explicit for this low-level helper.
            byte[] frameHeaderBuffer, RequestResponseBase rr, bool endStream, Http2FrameWriter writer,
            bool pushPromise = false, bool encoderAlreadyExclusive = false)
        {
            var framed = RentFramedHeaders(settings, frameHeader, frameHeaderBuffer, rr, endStream, pushPromise,
                encoderAlreadyExclusive);
            writer.EnqueueRented(framed.Array!, framed.Count);
        }

        /// <summary>
        ///     HPACK-encodes trailing headers into a rented framed HEADERS block.
        ///     Takes <c>lock(settings.Sync)</c> for the same Encoder/scratch contract as
        ///     <see cref="RentFramedHeaders"/>.
        /// </summary>
        internal static ArraySegment<byte> RentFramedTrailers(Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, int streamId, HeaderCollection trailingHeaders, bool endStream)
        {
            lock (settings.Sync)
            {
                var encoder = settings.Encoder;
                if (encoder == null)
                {
                    encoder = new Encoder(RfcDefaultHeaderTableSize);
                    settings.Encoder = encoder;
                }

                var ms = settings.GetEncodeStream();
                var writerBuf = settings.GetEncodeWriter();

                var minSizeT = settings.MinHeaderTableSizeSinceLastEncode;
                var curSizeT = settings.HeaderTableSize;
                if (encoder.MaxHeaderTableSize != minSizeT)
                    encoder.SetMaxHeaderTableSize(writerBuf, minSizeT);
                if (encoder.MaxHeaderTableSize != curSizeT)
                    encoder.SetMaxHeaderTableSize(writerBuf, curSizeT);
                settings.NotifyHeaderBlockEncoded();

                foreach (var header in trailingHeaders)
                {
                    var nameData = header.NameData;
                    if (HasUpperCaseAscii(nameData))
                        nameData = AsciiToLowerByteString(nameData);
                    encoder.EncodeHeader(writerBuf, nameData, header.ValueData);
                }

                writerBuf.Flush();

                return RentFramedHeaderBlock(frameHeader, frameHeaderBuffer, streamId,
                    Http2FrameType.Headers, endStream, false, GetMemoryStreamMemory(ms), settings.MaxFrameSize);
            }
        }

        internal static void EnqueueTrailer(Http2Settings settings, Http2FrameHeader frameHeader,
            byte[] frameHeaderBuffer, int streamId, HeaderCollection trailingHeaders, bool endStream,
            Http2FrameWriter writer)
        {
            var framed = RentFramedTrailers(settings, frameHeader, frameHeaderBuffer, streamId,
                trailingHeaders, endStream);
            writer.EnqueueRented(framed.Array!, framed.Count);
        }

        /// <summary>
        ///     Largest wire image of one DATA batch. Four full 16,384-byte frames plus their 9-byte headers
        ///     are 65,572 bytes and would rent past the 64 KiB pool bucket, so a batch stops at the last full
        ///     frame that fits. Shortening that frame to fill the budget leaves a window scrap below
        ///     <see cref="Http2FlowController.PartialDataFrameFloor"/>, and a peer that replenishes only once
        ///     it has seen the whole 65,535-byte window never sends the update the sender is waiting on.
        /// </summary>
        internal const int DataBatchWireBytes = 65448;

        internal const int DataBatchMaxFrames = 4;

        /// <summary>
        /// DATA payload that seals as one TLS 1.3 record: one batched plaintext minus the 9-byte frame header.
        /// Four of those frames are <see cref="DataBatchWireBytes"/> and one transport write.
        /// </summary>
        internal static int TlsAlignedDataFrame(int connectionMaxFrame)
        {
            // Tls13BatchedPlaintext is 16,362 at compile time, so the aligned payload is always positive.
            var aligned = TlsStream.Tls13BatchedPlaintext - 9;
            if (connectionMaxFrame <= 0)
                connectionMaxFrame = 16384;
            return aligned < connectionMaxFrame ? aligned : connectionMaxFrame;
        }

        internal readonly record struct DataBatchPlan(int Payload, int Wire);

        /// <summary>
        ///     How many origin bytes to frame into one client write. Returns an empty plan when send credit
        ///     is below <see cref="Http2FlowController.PartialDataFrameFloor"/> so the caller waits for a
        ///     window update instead of emitting a tiny frame. Packs full frames only. A frame is shorter
        ///     than <paramref name="maxFrameSize"/> only when that is the rest of the body, or the rest of
        ///     the send window and it is still at least the floor. A full frame that does not fit the rent
        ///     waits for the next write.
        /// </summary>
        internal static DataBatchPlan PlanDataBatch(int maxFrameSize, long remaining, int availableCredit)
        {
            if (maxFrameSize <= 0)
                maxFrameSize = 16384;
            if (remaining <= 0 || availableCredit < Http2FlowController.PartialDataFrameFloor)
                return default;

            var budget = remaining < availableCredit ? remaining : availableCredit;
            var payload = 0;
            var wire = 0;
            for (var frame = 0; frame < DataBatchMaxFrames && payload < budget; frame++)
            {
                var room = DataBatchWireBytes - wire - 9;
                if (room <= 0)
                    break;

                var left = budget - payload;
                int take;
                if (left >= maxFrameSize)
                {
                    if (room < maxFrameSize)
                        break;
                    take = maxFrameSize;
                }
                else if (left < Http2FlowController.PartialDataFrameFloor && left < remaining - payload)
                {
                    break;
                }
                else
                {
                    if (left > room)
                        break;
                    take = (int)left;
                }

                payload += take;
                wire += 9 + take;
            }

            return new DataBatchPlan(payload, wire);
        }

        /// <summary>
        ///     Frames <paramref name="data"/> as one or more DATA frames and enqueues them. Caller must already
        ///     have reserved flow-control credit for the payload. Does not take a lock — the dedicated writer
        ///     serializes bytes.
        /// </summary>
        /// <remarks>
        ///     Each frame header shares one rented buffer with its payload, and consecutive frames are grouped
        ///     into runs that still fit the shared pool's 64 KiB small-object bucket. One 64 KiB rent per frame
        ///     was the shape this replaced; one rent per run removes the extra allocations and copies while
        ///     keeping every buffer inside the small-object heap, which a single buffer for a multi-frame body
        ///     would not (a 64 KiB payload plus its frame headers crosses 65,536 bytes and lands on the
        ///     large-object heap on every response).
        /// </remarks>
        internal static void EnqueueDataFrames(Http2FrameWriter writer, int streamId, ReadOnlyMemory<byte> data,
            bool endStream, int maxFrameSize, bool flushImmediately = false)
        {
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            if (data.Length == 0)
            {
                EnqueueControlFrame(writer, Http2FrameType.Data,
                    endStream ? Http2FrameFlag.EndStream : 0, streamId, ReadOnlySpan<byte>.Empty);
                return;
            }

            // One run is every full frame that still fits a single TLS batch (65,448 wire bytes).
            // Four full 16,384-byte frames are 65,572 and would rent a 128 KiB buffer. The run stops
            // rather than shortening a frame: a short frame leaves a window scrap the peer does not
            // replenish. The body's own tail is the only frame shorter than the max.
            var pos = 0;
            while (pos < data.Length)
            {
                var runLength = 0;
                var runWire = 0;
                while (pos + runLength < data.Length)
                {
                    var room = DataBatchWireBytes - runWire - 9;
                    if (room <= 0)
                        break;

                    var left = data.Length - pos - runLength;
                    int take;
                    if (left >= maxFrameSize)
                    {
                        if (room < maxFrameSize)
                            break;
                        take = maxFrameSize;
                    }
                    else
                    {
                        if (left > room)
                            break;
                        take = left;
                    }

                    runLength += take;
                    runWire += 9 + take;
                }

                if (runLength <= 0)
                    break;

                var rented = Http2WireBufferPool.Shared.Rent(runWire);

                var offset = 0;
                var cursor = 0;
                while (cursor < runLength)
                {
                    var frameLength = Math.Min(maxFrameSize, runLength - cursor);
                    var isLast = pos + cursor + frameLength >= data.Length;
                    var flags = isLast && endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0;
                    Http2FrameHeader.Write(rented.AsSpan(offset), frameLength, Http2FrameType.Data, flags, streamId);
                    offset += 9;
                    data.Span.Slice(pos + cursor, frameLength).CopyTo(rented.AsSpan(offset));
                    offset += frameLength;
                    cursor += frameLength;
                }

                writer.EnqueueRented(rented, offset, flushImmediately);
                pos += runLength;
            }
        }

        internal static void EnqueueRstStream(Http2FrameWriter writer, int streamId, Http2ErrorCode errorCode)
        {
            if (errorCode != Http2ErrorCode.NoError) ProxyMetrics.ParserError("http2");

            Span<byte> payload = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(payload, (int)errorCode);
            EnqueueControlFrame(writer, Http2FrameType.RstStream, 0, streamId, payload);
        }

        internal static void EnqueueWindowUpdate(Http2FrameWriter writer, int streamId, int increment)
        {
            if (increment <= 0) return;

            Span<byte> payload = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(payload, increment & 0x7fffffff);
            EnqueueControlFrame(writer, Http2FrameType.WindowUpdate, 0, streamId, payload);
        }

        internal static void EnqueueSettingsAck(Http2FrameWriter writer)
        {
            EnqueueControlFrame(writer, Http2FrameType.Settings, Http2FrameFlag.Ack, 0, ReadOnlySpan<byte>.Empty);
        }

        internal static void EnqueuePingAck(Http2FrameWriter writer, ReadOnlySpan<byte> payload)
        {
            EnqueueControlFrame(writer, Http2FrameType.Ping, Http2FrameFlag.Ack, 0, payload);
        }

        /// <summary>
        ///     Copies a fully-formed frame into a rented buffer and transfers ownership to
        ///     <paramref name="writer"/>. Safe to call without the origin write lock — DATA and
        ///     control frames do not mutate the HPACK table.
        /// </summary>
        internal static void EnqueueControlFrame(Http2FrameWriter writer, Http2FrameType type,
            Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
        {
            var total = 9 + payload.Length;
            var rented = Http2WireBufferPool.Shared.Rent(total);
            var header = new Http2FrameHeader
            {
                Type = type,
                Flags = flags,
                StreamId = streamId,
                Length = payload.Length
            };
            header.CopyToBuffer(rented);
            if (payload.Length > 0)
                payload.CopyTo(rented.AsSpan(9));
            writer.EnqueueRented(rented, total);
        }

        private static ValueTask AsValueTask(Task task) => new(task); // NOSONAR S1144 -- Reflection test seam for the completed-task ValueTask wrapper.

        /// <summary>
        ///     Writes two buffers back-to-back without an async state machine when both complete synchronously.
        /// </summary>
        private static ValueTask WriteTwoAsync(Stream output, ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second,
            CancellationToken cancellationToken = default)
        {
            var firstVt = output.WriteAsync(first, cancellationToken);
            if (!firstVt.IsCompletedSuccessfully)
                return WriteTwoSlowAsync(output, firstVt, second, cancellationToken);

            return output.WriteAsync(second, cancellationToken);
        }

        private static async ValueTask WriteTwoSlowAsync(Stream output, ValueTask firstVt, ReadOnlyMemory<byte> second,
            CancellationToken cancellationToken)
        {
            await firstVt;
            await output.WriteAsync(second, cancellationToken);
        }

        /// <summary>
        ///     Relays a 1xx interim response (e.g. 103 Early Hints) from an external bridge (H2→H3) to the
        ///     client as a HEADERS frame without END_STREAM. Mirrors the native H2 interim path in
        ///     <c>ProcessCompleteHeaderBlockAsync</c>. Flushing after the write is required so Navigation
        ///     Timing <c>responseStart</c> can move before the final response arrives.
        /// </summary>
        internal static async Task EmitInterimResponseAsync(int streamId,
            Http2ConnectionState connectionState, Stream clientStream, Response interim,
            CancellationToken cancellationToken)
        {
            await connectionState.ServerSettingsRelayed.Task.WaitAsync(cancellationToken);

            interim.Headers.RemoveHeader(KnownHeaders.Connection);
            interim.Headers.RemoveHeader("Keep-Alive");
            interim.Headers.RemoveHeader(KnownHeaders.ProxyConnection);
            interim.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
            interim.Headers.RemoveHeader(KnownHeaders.Upgrade);

            var frameHeader = new Http2FrameHeader { StreamId = streamId };
            var frameHeaderBuffer = new byte[9];

            // QueueSendHeader locks ClientSettings for HPACK and admits onto the client frame FIFO —
            // same ordering as final responses. SendHeader under ClientWriteLock alone raced concurrent
            // QueueSendHeader encodes on the shared dynamic table.
            QueueSendHeader(connectionState, towardServer: false, connectionState.ClientWriteLock,
                connectionState.ClientSettings, frameHeader, frameHeaderBuffer, interim,
                endStream: false, clientStream, pushPromise: false);

            // Flush so Navigation Timing responseStart can move before the final response arrives.
            // Do not take ClientWriteLock around Flush: the 1xx HEADERS are already on ClientFrameWriter's
            // FIFO and the drain shares that lock — holding it here can Flush before the queued frame
            // is written. Best-effort flush after a yield lets the drain run first.
            await Task.Yield();
            await clientStream.FlushAsync(cancellationToken);
        }

        /// <summary>
        ///     Emits a proxy-generated (synthetic) response to the client on the given stream without relaying
        ///     the corresponding server response - either because the request never reached the server (a
        ///     BeforeRequest-time <c>Ok</c>/<c>GenericResponse</c>/<c>Redirect</c>/<c>Respond</c>/
        ///     <c>RespondStreaming</c> call) or because a real response was received and then replaced (a
        ///     BeforeResponse-time <c>Respond</c> call). Three body shapes are supported, mirroring the
        ///     buffered/streamed distinction <c>SessionEventArgs</c> already exposes for HTTP/1.x:
        ///     <list type="bullet">
        ///         <item><c>StreamBodyWriter</c> set (<c>RespondStreaming</c>) - the body is produced on the fly
        ///         and written as DATA frames without ever being buffered.</item>
        ///         <item>otherwise, a buffered body (<c>Ok</c>/<c>GenericResponse</c>/<c>Redirect</c>/buffered
        ///         <c>Respond</c>) - the already-in-memory bytes are compressed (if requested) and sent as DATA
        ///         frames.</item>
        ///         <item>otherwise, no body at all - <c>END_STREAM</c> is set directly on the HEADERS frame.</item>
        ///     </list>
        ///     HTTP/2 frames the body with DATA/END_STREAM (Transfer-Encoding is never used over h2), so the
        ///     chunked header is always stripped regardless of which shape applies.
        /// </summary>
        internal static async Task EmitSyntheticResponseAsync(SessionEventArgs args, int streamId, // NOSONAR S107 -- Synthetic response keeps the caller’s frame buffers explicit.
            Http2ConnectionState connectionState, Stream clientStream, CancellationToken cancellationToken,
            Func<SessionEventArgs, Task>? onAfterResponse = null, ILogger? logger = null,
            ReadOnlyMemory<byte>? wireBody = null)
        {
            var response = args.HttpClient.Response;

            var frameHeader = new Http2FrameHeader { StreamId = streamId };
            var frameHeaderBuffer = new byte[9];

            // The client must receive the connection SETTINGS frame (relayed from the server) before any
            // HEADERS frame, otherwise it treats the connection as a protocol error. Wait for that relay,
            // but honor cancellation so we never hang if the server never sends SETTINGS / closes early.
            // Steady-state: SETTINGS already relayed — skip WaitAsync Task machinery per synthetic emit.
            var settingsTask = connectionState.ServerSettingsRelayed.Task;
            if (!settingsTask.IsCompletedSuccessfully)
                await settingsTask.WaitAsync(cancellationToken);

            var streamBodyWriter = response.StreamBodyWriter;
            if (streamBodyWriter != null)
            {
                await EmitStreamedSyntheticResponseAsync(response, streamBodyWriter, connectionState,
                    frameHeader, frameHeaderBuffer, clientStream, cancellationToken);
            }
            else if (wireBody.HasValue)
            {
                await EmitBufferedSyntheticResponseAsync(response, streamId, connectionState, frameHeader,
                    frameHeaderBuffer, clientStream, wireBody.Value, cancellationToken);
            }
            else
            {
                await EmitBufferedSyntheticResponseAsync(response, streamId, connectionState, frameHeader,
                    frameHeaderBuffer, clientStream, cancellationToken);
            }

            // Seamless decrypt-bypass: the meta-refresh must be followed by GOAWAY on the same
            // writer FIFO. A later socket close must not overtake these frames — Chrome treats a
            // truncated h2 stream as ERR_HTTP2_PROTOCOL_ERROR and never applies the refresh.
            if (args.CloseClientConnectionAfterResponse)
            {
                QueueGoAwayFrame(connectionState, clientStream, connectionState.LastClientStreamId,
                    Http2ErrorCode.NoError);
            }

            response.IsBodySent = true;
            MarkSyntheticResponseClosed(streamId, connectionState, onAfterResponse, logger);
        }

        /// <summary>
        ///     Queues a GOAWAY on the client frame-writer FIFO (same path as synthetic HEADERS/DATA)
        ///     so it cannot overtake the response it is shutting down.
        /// </summary>
        private static void QueueGoAwayFrame(Http2ConnectionState connectionState, Stream clientStream,
            int lastStreamId, Http2ErrorCode errorCode)
        {
            const int frameLength = 9 + GoAwayPayloadLength;
            var rented = Http2WireBufferPool.Shared.Rent(frameLength);
            var header = new Http2FrameHeader
            {
                StreamId = 0,
                Type = Http2FrameType.GoAway,
                Flags = 0,
                Length = GoAwayPayloadLength
            };
            header.CopyToBuffer(rented);
            WriteGoAwayPayload(rented.AsSpan(9, GoAwayPayloadLength), lastStreamId, errorCode);
            connectionState.EnqueueWriteRented(towardServer: false, connectionState.ClientWriteLock,
                clientStream, rented, frameLength);
        }

        /// <summary>Last-Stream-ID (reserved bit cleared) + error code, RFC 9113 §6.8.</summary>
        private const int GoAwayPayloadLength = 8;

        private static void WriteGoAwayPayload(Span<byte> payload, int lastStreamId, Http2ErrorCode errorCode)
        {
            BinaryPrimitives.WriteInt32BigEndian(payload[..4], lastStreamId & 0x7fffffff);
            BinaryPrimitives.WriteInt32BigEndian(payload.Slice(4, 4), (int)errorCode);
        }

        private static async Task EmitStreamedSyntheticResponseAsync(Response response,
            Func<Stream, CancellationToken, Task> streamBodyWriter,
            Http2ConnectionState connectionState, Http2FrameHeader frameHeader, byte[] frameHeaderBuffer,
            Stream clientStream, CancellationToken cancellationToken)
        {
            var streamId = frameHeader.StreamId;
            var clientSendFlow = connectionState.ClientSendFlow;

            // HTTP/2 does not use chunked transfer-encoding; body framing is done via DATA frames + END_STREAM.
            response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);

            // Keep origin Content-Length when known. Short delivery used to END_STREAM with a
            // truncated body and poison Chrome (YouTube blank tab); we now RST on length mismatch
            // instead, so advertising CL is safe (and avoids an extra empty END_STREAM DATA when the
            // last payload frame can carry the flag).
            var advertisedLength = response.ContentLength;

            // HEADERS and every DATA frame for this stream flow through the dedicated client frame
            // writer's FIFO (QueueSendHeader + Http2BodyStreamWriter), which guarantees both that this
            // stream's DATA can never overtake its HEADERS and that no other stream's frames interleave
            // bytes - the same guarantees the previous hold-ClientWriteLock-across-HEADERS+first-DATA
            // approach provided, but without serializing every multiplexed stream's response emission on
            // one semaphore with several small syscalls each (measured as the dominant cost on the
            // h2→h1 bridge arms: 2:1 sys:user CPU with all in-flight streams parked on this path).
            QueueSendHeader(connectionState, towardServer: false, connectionState.ClientWriteLock,
                connectionState.ClientSettings, frameHeader, frameHeaderBuffer, response, false,
                clientStream, false);

            var maxFrameSize = connectionState.ClientSettings.MaxFrameSize;
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            var bodyWriter = new Http2BodyStreamWriter(streamId, connectionState, clientStream, clientSendFlow,
                cancellationToken, advertisedLength, maxFrameSize);

            await streamBodyWriter(bodyWriter, cancellationToken);

            // Origin advertised a length but delivered a different amount. Prefer RST over a
            // successful-looking END_STREAM so the browser retries instead of caching/executing
            // a truncated body.
            if (advertisedLength >= 0 && bodyWriter.BytesWritten != advertisedLength)
            {
                QueueRstStreamFrame(connectionState, clientStream, streamId, Http2ErrorCode.InternalError);
            }
            else
            {
                await bodyWriter.CompleteAsync();
            }
        }

        private static async Task EmitBufferedSyntheticResponseAsync(Response response, int streamId,
            Http2ConnectionState connectionState, Http2FrameHeader frameHeader, byte[] frameHeaderBuffer,
            Stream clientStream, CancellationToken cancellationToken)
        {
            // buffered case (Ok/GenericResponse/Redirect/buffered Respond / H2→H3 bridge) - the whole
            // body, if any, is already in memory. Compress WHILE Transfer-Encoding: chunked may still
            // be present: Response.HasBody treats CL=-1 + chunked as "has body", and stripping TE
            // first made HasBody false so CompressBodyAndUpdateContentLength zeroed Content-Length
            // and dropped the buffered bytes (empty CDN JS/CSS through the H2→H3 bridge).
            // Fast path: bridge already buffered a fixed-CL body that is ready for the wire
            // (no content-encoding, or BodyIsWireEncoded from eager-buffer — do not re-compress).
            byte[]? body;
            if (response.IsBodyRead && response.BodyAvailable
                && (response.ContentEncoding == null || response.BodyIsWireEncoded)
                && !response.IsChunked && response.ContentLength >= 0)
            {
                body = response.Body;
                if (body.Length != response.ContentLength)
                    body = response.CompressBodyAndUpdateContentLength();
            }
            else
            {
                body = response.CompressBodyAndUpdateContentLength();
            }

            await EmitBufferedSyntheticResponseAsync(response, streamId, connectionState, frameHeader,
                frameHeaderBuffer, clientStream, body.AsMemory(), cancellationToken);
        }

        /// <summary>
        ///     Emits HEADERS + DATA from an already-buffered wire body without requiring
        ///     <see cref="RequestResponseBase.Body"/> (coalesce path for unread MITM lite / reverse).
        /// </summary>
        private static async Task EmitBufferedSyntheticResponseAsync(Response response, int streamId, // NOSONAR S107 -- Buffered synthetic emit keeps the caller’s frame buffers explicit.
            Http2ConnectionState connectionState, Http2FrameHeader frameHeader, byte[] frameHeaderBuffer,
            Stream clientStream, ReadOnlyMemory<byte> wireBody, CancellationToken cancellationToken)
        {
            var clientWriteLock = connectionState.ClientWriteLock;
            var clientSendFlow = connectionState.ClientSendFlow;

            // HTTP/2 does not use chunked transfer-encoding; body framing is done via DATA frames.
            response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
            if (wireBody.Length > 0 && response.ContentLength < 0)
                response.ContentLength = wireBody.Length;

            var hasBody = wireBody.Length > 0;
            var maxFrameSize = connectionState.ClientSettings.MaxFrameSize;
            if (maxFrameSize <= 0) maxFrameSize = 16384;

            // Queue HEADERS (+ DATA below) on the dedicated client frame writer instead of direct
            // lock+write+flush: the FIFO preserves per-stream frame order, and the drain task coalesces
            // frames from many concurrent bridge streams into few socket writes (see
            // EmitStreamedSyntheticResponseAsync for the measurements behind this). No body at all:
            // END_STREAM belongs on the HEADERS frame itself, there is no DATA frame to carry it.
            QueueSendHeader(connectionState, towardServer: false, clientWriteLock,
                connectionState.ClientSettings, frameHeader, frameHeaderBuffer, response, !hasBody,
                clientStream, false);

            if (!hasBody)
                return;

            // Reserve flow-control credit per frame before queueing so queued-but-unsent DATA can never
            // exceed the client's advertised windows.
            var bodyPos = 0;
            while (bodyPos < wireBody.Length)
            {
                var frameLength = Math.Min(maxFrameSize, wireBody.Length - bodyPos);
                await clientSendFlow.ReserveAsync(streamId, frameLength, cancellationToken);
                QueueDataFrame(connectionState, clientStream, streamId,
                    wireBody.Slice(bodyPos, frameLength), endStream: bodyPos + frameLength >= wireBody.Length);
                bodyPos += frameLength;
            }
        }

        private static void MarkSyntheticResponseClosed(int streamId, Http2ConnectionState connectionState,
            Func<SessionEventArgs, Task>? onAfterResponse, ILogger? logger)
        {
            // Synthetic writes never produce an inbound END_STREAM for the response half, so mark
            // ResponseClosed here. Finalize only when the request half is already done — do not force
            // RequestClosed while the client may still be uploading (would race Dispose with the frame loop).
            if (!connectionState.Streams.TryGetValue(streamId, out var streamState))
                return;

            streamState.ResponseClosed = true;
            if (!streamState.IsClosed || onAfterResponse == null || logger == null)
                return;

            connectionState.RemoveStream(streamId);
            ScheduleFinalize(streamState, onAfterResponse, logger, connectionState);
        }

        private static async Task<int> ForceRead(Stream input, byte[] buffer, int offset, int bytesToRead,
            CancellationToken cancellationToken)
        {
            int totalRead = 0;
            while (bytesToRead > 0)
            {
                int read = await input.ReadAsync(buffer.AsMemory(offset, bytesToRead), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                bytesToRead -= read;
                offset += read;
            }

            return totalRead;
        }

        /// <summary>
        ///     Best-effort drain of a rejected frame's still-incoming payload before this connection is torn down
        ///     in response to it (e.g. a declared length over <see cref="MaxAcceptableFrameSize" /> - see the
        ///     FRAME_SIZE_ERROR checks above). The peer typically has already written (or is still writing) that
        ///     payload; if this leg's socket is closed while those bytes are still sitting unread in the OS
        ///     receive buffer, some platforms/stacks perform an abortive RST close instead of a graceful one,
        ///     which can also swallow the GOAWAY/RST_STREAM frame just flushed to the peer - turning an
        ///     intentionally clean protocol-error response into what looks like an unrelated connection failure.
        ///     Bounded by <paramref name="length" /> and a short timeout so a peer that declares a huge length and
        ///     then stalls cannot use this to hang the relay.
        /// </summary>
        private static async Task DiscardRejectedFramePayloadAsync(Stream input, int length, // NOSONAR S1144 -- reflection test seam
            CancellationToken cancellationToken)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));

                var remaining = Math.Min(length, 1024 * 1024);
                var buffer = new byte[Math.Min(remaining, MaxAcceptableFrameSize)];
                while (remaining > 0)
                {
                    var read = await ForceRead(input, buffer, 0, Math.Min(remaining, buffer.Length), cts.Token);
                    if (read <= 0) break;
                    remaining -= read;
                }
            }
            catch
            {
                // best-effort only - if the peer is already gone or this times out, there is nothing further to
                // do; the caller proceeds to tear down the connection either way.
            }
        }

        /// <summary>
        ///     A write-only stream handed to consumers of RespondStreaming over HTTP/2. Each write is emitted as
        ///     one or more DATA frames on the given stream (split at the guaranteed-safe 16384 byte frame size).
        ///     The terminating empty END_STREAM DATA frame is sent by <see cref="CompleteAsync" />.
        ///     Frames are flow-reserved by the producing task and then queued on the connection's dedicated
        ///     client frame writer (same FIFO as the HEADERS queued by <see cref="QueueSendHeader" />), so
        ///     per-stream frame order is preserved, no other stream's bytes can interleave, and the drain task
        ///     coalesces frames across streams into single socket writes instead of serializing every response
        ///     on <see cref="Http2ConnectionState.ClientWriteLock" /> with one small syscall per frame.
        /// </summary>
        internal sealed class Http2BodyStreamWriter : Stream
        {
            private readonly int streamId;
            private readonly Http2ConnectionState connectionState;
            private readonly Stream clientStream;
            private readonly Http2FlowController flow;
            private readonly CancellationToken cancellationToken;
            private readonly long expectedLength;
            private readonly int maxFrameSize;
            private bool endStreamSent;
            private bool completed;

            /// <param name="expectedLength">
            ///     Known Content-Length (≥0) so the last DATA can carry END_STREAM; −1 for
            ///     chunked/close-delimited bodies that need an empty END_STREAM DATA after the pump.
            /// </param>
            internal Http2BodyStreamWriter(int streamId, Http2ConnectionState connectionState, Stream clientStream,
                Http2FlowController flow, CancellationToken cancellationToken, long expectedLength = -1,
                int maxFrameSize = 16384)
            {
                this.streamId = streamId;
                this.connectionState = connectionState;
                this.clientStream = clientStream;
                this.flow = flow;
                this.cancellationToken = cancellationToken;
                this.expectedLength = expectedLength;
                this.maxFrameSize = maxFrameSize > 0 ? maxFrameSize : 16384;
            }

            /// <summary>Total body octets written as DATA (excludes any empty END_STREAM frame).</summary>
            internal long BytesWritten { get; private set; }

            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException("Use WriteAsync.");
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                if (buffer.IsEmpty) return;

                // Reserve flow-control credit per frame BEFORE queueing so queued-but-unsent DATA can
                // never exceed the client's advertised windows (bounds writer-queue memory too).
                var pos = 0;
                while (pos < buffer.Length)
                {
                    var frameLength = Math.Min(maxFrameSize, buffer.Length - pos);
                    var endStream = false;
                    if (expectedLength >= 0)
                    {
                        var remaining = expectedLength - BytesWritten - pos;
                        if (remaining <= 0)
                            break;
                        if (frameLength > remaining)
                            frameLength = (int)remaining;
                        endStream = BytesWritten + pos + frameLength >= expectedLength;
                    }

                    await flow.ReserveAsync(streamId, frameLength, this.cancellationToken);
                    QueueDataFrame(connectionState, clientStream, streamId, buffer.Slice(pos, frameLength),
                        endStream);
                    if (endStream)
                        endStreamSent = true;
                    pos += frameLength;
                }

                BytesWritten += pos;
            }

            /// <summary>
            ///     Reads origin bytes into as many as four DATA frames and enqueues that image once,
            ///     so one TLS write carries the chunk. A single 16 KiB frame is its own record and send.
            /// </summary>
            internal async ValueTask CopyFromAsync(Func<Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
                CancellationToken cancellationToken)
            {
                while (true)
                {
                    var remaining = expectedLength >= 0 ? expectedLength - BytesWritten : long.MaxValue;
                    if (remaining <= 0)
                        break;

                    var plan = PlanDataBatch(maxFrameSize, remaining, flow.AvailableSendCredit(streamId));
                    if (plan.Payload > 0)
                    {
                        if (!await CopyDataBatchAsync(readAsync, plan, cancellationToken).ConfigureAwait(false))
                            break;
                        continue;
                    }

                    if (!await CopyOneDataFrameAsync(readAsync, remaining, cancellationToken).ConfigureAwait(false))
                        break;
                }
            }

            /// <summary>
            ///     One DATA frame, used when the send window is too small to fill a batch. The read happens
            ///     before <see cref="Http2FlowController.ReserveAsync"/> so a stalled window does not block
            ///     the origin read that already has bytes.
            /// </summary>
            private async ValueTask<bool> CopyOneDataFrameAsync(
                Func<Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
                long remaining,
                CancellationToken cancellationToken)
            {
                var payloadCap = Http2FlowController.SelectDataPayloadCap(
                    maxFrameSize, remaining, flow.AvailableSendCredit(streamId));
                if (payloadCap <= 0)
                    return false;

                var rented = Http2WireBufferPool.Shared.Rent(9 + payloadCap);
                var transferred = false;
                var read = 0;
                try
                {
                    while (read < payloadCap)
                    {
                        var n = await readAsync(rented.AsMemory(9 + read, payloadCap - read), cancellationToken)
                            .ConfigureAwait(false);
                        if (n == 0)
                            break;
                        read += n;
                    }

                    if (read == 0)
                        return false;

                    var endStream = expectedLength >= 0 && BytesWritten + read >= expectedLength;
                    Http2FrameHeader.Write(
                        rented, read, Http2FrameType.Data,
                        endStream ? Http2FrameFlag.EndStream : 0, streamId);
                    var more = await EnqueueCopiedDataAsync(rented, 9 + read, read, cancellationToken)
                        .ConfigureAwait(false);
                    transferred = true;
                    return more;
                }
                finally
                {
                    if (!transferred)
                        Http2WireBufferPool.Shared.Return(rented);
                }
            }

            private async ValueTask<bool> CopyDataBatchAsync(
                Func<Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
                DataBatchPlan plan,
                CancellationToken cancellationToken)
            {
                var rented = Http2WireBufferPool.Shared.Rent(plan.Wire);
                var transferred = false;
                var filled = 0;
                var offset = 0;
                try
                {
                    while (filled < plan.Payload && offset < plan.Wire)
                    {
                        var room = plan.Wire - offset - 9;
                        if (room <= 0)
                            break;
                        var framePayload = plan.Payload - filled;
                        if (framePayload > maxFrameSize)
                            framePayload = maxFrameSize;
                        if (framePayload > room)
                            framePayload = room;

                        var got = 0;
                        while (got < framePayload)
                        {
                            var n = await readAsync(
                                    rented.AsMemory(offset + 9 + got, framePayload - got), cancellationToken)
                                .ConfigureAwait(false);
                            if (n == 0)
                                break;
                            got += n;
                        }

                        if (got == 0)
                            break;

                        var endStream = expectedLength >= 0 && BytesWritten + filled + got >= expectedLength;
                        Http2FrameHeader.Write(
                            rented.AsSpan(offset), got, Http2FrameType.Data,
                            endStream ? Http2FrameFlag.EndStream : 0, streamId);
                        offset += 9 + got;
                        filled += got;
                        if (got < framePayload || endStream)
                            break;
                    }

                    if (filled == 0)
                        return false;

                    var more = await EnqueueCopiedDataAsync(rented, offset, filled, cancellationToken)
                        .ConfigureAwait(false);
                    transferred = true;
                    return more && filled == plan.Payload;
                }
                finally
                {
                    if (!transferred)
                        Http2WireBufferPool.Shared.Return(rented);
                }
            }

            /// <summary>
            ///     Reserves <paramref name="payload"/> bytes and transfers <paramref name="rented"/> to the
            ///     frame writer. Returns false when this write carried END_STREAM.
            /// </summary>
            private async ValueTask<bool> EnqueueCopiedDataAsync(
                byte[] rented, int wire, int payload, CancellationToken cancellationToken)
            {
                if (!flow.TryReserve(streamId, payload))
                    await flow.ReserveAsync(streamId, payload, cancellationToken).ConfigureAwait(false);

                connectionState.EnqueueWriteRented(towardServer: false, connectionState.ClientWriteLock,
                    clientStream, rented, wire);
                BytesWritten += payload;
                if (expectedLength >= 0 && BytesWritten >= expectedLength)
                {
                    endStreamSent = true;
                    return false;
                }

                return true;
            }

            internal Task CompleteAsync()
            {
                if (completed) return Task.CompletedTask;
                completed = true;

                // Known-CL path already put END_STREAM on the last payload DATA.
                if (endStreamSent)
                    return Task.CompletedTask;

                // Empty END_STREAM needs no flow-control credit (chunked / unknown length / empty body).
                QueueDataFrame(connectionState, clientStream, streamId, ReadOnlyMemory<byte>.Empty,
                    endStream: true);
                endStreamSent = true;
                return Task.CompletedTask;
            }
        }

        /// <summary>
        ///     HPACK listener that discards decoded headers. Used on the compressed-relay path so the
        ///     connection-scoped dynamic table stays in sync without allocating a <see cref="HeaderCollection"/>.
        /// </summary>
        private sealed class NoOpHeaderListener : IHeaderListener
        {
            public static readonly NoOpHeaderListener Instance = new(); // NOSONAR S1144 -- reserved singleton for compressed-relay decode

            public bool RetainsHeaderBuffers => false;

            public void AddHeader(ByteString name, ByteString value, bool sensitive)
            {
            }
        }

        // internal for unit tests that assert RFC 7540/8441 header-block validation contracts
        internal class MyHeaderListener : IHeaderListener
        {
            private Action<ByteString, ByteString>? addHeaderFunc;
            private HeaderCollection? decodeTarget;

            /// <summary>
            ///     <see langword="true"/> when this block is for a request (client→proxy direction).
            ///     Used to enforce the RFC 7540 §8.1.2.3 pseudo-header allow-lists: request fields
            ///     (:method, :authority, :scheme, :path, :protocol) are forbidden in response blocks and
            ///     :status is forbidden in request blocks.
            /// </summary>
            private readonly bool isRequest;

            // Per-pseudo-header "seen" flags for duplicate detection (RFC 7540 §8.1.2.1).
            private bool sawMethod, sawStatus, sawAuthority, sawScheme, sawPath, sawProtocol;

            // RFC 7540 §8.1.2.1: pseudo-header fields MUST NOT appear after a regular header field.
            private bool seenRegularHeader;

            public ByteString Method { get; private set; }

            public ByteString Status { get; private set; }

            public ByteString Authority { get; private set; }

            private ByteString scheme;

            public ByteString Path { get; private set; }

            /// <summary>RFC 8441 §5: the :protocol pseudo-header value for an extended CONNECT request.</summary>
            public ByteString Protocol { get; private set; }

            /// <summary>
            ///     Set when this header block contained an unknown pseudo-header field, a field name with
            ///     uppercase characters, a duplicate pseudo-header, a pseudo-header that belongs to the
            ///     wrong message direction, or a pseudo-header that appears after a regular header field.
            ///     All are malformed per RFC 7540 §8.1.2 and the block's stream must be reset.
            /// </summary>
            public bool HasMalformedHeader { get; private set; }

            public string? MalformedReason { get; private set; }

            /// <summary>Raw ':scheme' value bytes as sent by the peer (empty when the block has none).</summary>
            public ByteString RawScheme => scheme;

            public string Scheme
            {
                get
                {
                    if (scheme.Equals(ProxyServer.UriSchemeHttp8))
                    {
                        return ProxyServer.UriSchemeHttp;
                    }

                    if (scheme.Equals(ProxyServer.UriSchemeHttps8))
                    {
                        return ProxyServer.UriSchemeHttps;
                    }

                    return string.Empty;
                }
            }

            public MyHeaderListener(Action<ByteString, ByteString> addHeaderFunc, bool isRequest)
            {
                this.addHeaderFunc = addHeaderFunc;
                this.isRequest = isRequest;
            }

            /// <summary>Connection-scoped decode listener — target is rebound via <see cref="ResetForDecode"/>.</summary>
            public MyHeaderListener(HeaderCollection decodeTarget, bool isRequest)
            {
                this.decodeTarget = decodeTarget;
                this.isRequest = isRequest;
            }

            /// <summary>Clear per-block state so this listener can decode the next HEADERS on the same connection.</summary>
            public void ResetForDecode(HeaderCollection target)
            {
                decodeTarget = target;
                addHeaderFunc = null;
                Method = default;
                Status = default;
                Authority = default;
                scheme = default;
                Path = default;
                Protocol = default;
                sawMethod = sawStatus = sawAuthority = sawScheme = sawPath = sawProtocol = false;
                seenRegularHeader = false;
                HasMalformedHeader = false;
                MalformedReason = null;
            }

            public void AddHeader(HttpHeader header, bool sensitive) =>
                AddHeader(header.NameData, header.ValueData, sensitive, header);

            public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
                AddHeader(name, value, sensitive, prebuilt: null);

            private void AddHeader(ByteString name, ByteString value, bool sensitive, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
                HttpHeader? prebuilt)
            {
                if (name.Length > 0 && name.Span[0] == ':')
                {
                    // RFC 7540 §8.1.2.1: pseudo-header fields MUST NOT appear after a regular header field.
                    if (seenRegularHeader)
                    {
                        if (!HasMalformedHeader)
                        {
                            HasMalformedHeader = true;
                            MalformedReason = "pseudo-header field after a regular header field";
                        }
                        return;
                    }

                    // Byte-match known pseudos — avoid Encoding.ASCII.GetString per field on the MITM decode path.
                    var n = name.Span;
                    if (n.SequenceEqual(":method"u8))
                    {
                        if (!isRequest || sawMethod)
                        {
                            MarkMalformed(isRequest
                                ? "duplicate pseudo-header field ':method'"
                                : "request pseudo-header ':method' in a response block");
                            return;
                        }
                        sawMethod = true;
                        Method = value;
                        return;
                    }

                    if (n.SequenceEqual(":authority"u8))
                    {
                        if (!isRequest || sawAuthority)
                        {
                            MarkMalformed(isRequest
                                ? "duplicate pseudo-header field ':authority'"
                                : "request pseudo-header ':authority' in a response block");
                            return;
                        }
                        sawAuthority = true;
                        Authority = value;
                        return;
                    }

                    if (n.SequenceEqual(":scheme"u8))
                    {
                        if (!isRequest || sawScheme)
                        {
                            MarkMalformed(isRequest
                                ? "duplicate pseudo-header field ':scheme'"
                                : "request pseudo-header ':scheme' in a response block");
                            return;
                        }
                        sawScheme = true;
                        scheme = value;
                        return;
                    }

                    if (n.SequenceEqual(":path"u8))
                    {
                        if (!isRequest || sawPath)
                        {
                            MarkMalformed(isRequest
                                ? "duplicate pseudo-header field ':path'"
                                : "request pseudo-header ':path' in a response block");
                            return;
                        }
                        sawPath = true;
                        Path = value;
                        return;
                    }

                    if (n.SequenceEqual(":status"u8))
                    {
                        if (isRequest || sawStatus)
                        {
                            MarkMalformed(!isRequest
                                ? "duplicate pseudo-header field ':status'"
                                : "response pseudo-header ':status' in a request block");
                            return;
                        }
                        sawStatus = true;
                        Status = value;
                        return;
                    }

                    if (n.SequenceEqual(":protocol"u8))
                    {
                        // RFC 8441 §5: only valid on CONNECT requests.
                        if (!isRequest || sawProtocol)
                        {
                            MarkMalformed(isRequest
                                ? "duplicate pseudo-header field ':protocol'"
                                : "request pseudo-header ':protocol' in a response block");
                            return;
                        }
                        sawProtocol = true;
                        Protocol = value;
                        return;
                    }

                    MarkMalformed($"unknown pseudo-header field '{Encoding.ASCII.GetString(n)}'");
                    return;
                }

                seenRegularHeader = true;

                if (!HasMalformedHeader)
                {
                    foreach (var b in name.Span)
                    {
                        if (b is >= (byte)'A' and <= (byte)'Z')
                        {
                            HasMalformedHeader = true;
                            MalformedReason = "header field name contains uppercase characters";
                            break;
                        }
                    }
                }

                // RFC 9113 §8.2.1: field names and values must not contain CR, LF, or NUL.
                if (!HasMalformedHeader && ContainsCtlDelimiter(name.Span))
                {
                    HasMalformedHeader = true;
                    MalformedReason = "header field name contains CR, LF, or NUL";
                }

                if (!HasMalformedHeader && ContainsCtlDelimiter(value.Span))
                {
                    HasMalformedHeader = true;
                    MalformedReason = "header field value contains CR, LF, or NUL";
                }

                if (HasMalformedHeader)
                    return;

                addHeaderFunc?.Invoke(name, value);
                if (prebuilt != null)
                    decodeTarget?.AddHeader(prebuilt);
                else
                    decodeTarget?.AddHeader(new HttpHeader(name, value));
            }

            private static bool ContainsCtlDelimiter(ReadOnlySpan<byte> span)
            {
                foreach (var b in span)
                {
                    if (b is 0 or (byte)'\r' or (byte)'\n')
                        return true;
                }

                return false;
            }

            private void MarkMalformed(string reason)
            {
                if (!HasMalformedHeader)
                {
                    HasMalformedHeader = true;
                    MalformedReason = reason;
                }
            }

            public Uri GetUri()
            {
                if (Authority.Length == 0)
                    throw new InvalidOperationException(
                        "HTTP/2 request is missing the :authority pseudo-header.");

                var bytes = new byte[scheme.Length + 3 + Authority.Length + Path.Length];
                scheme.Span.CopyTo(bytes);
                int idx = scheme.Length;
                bytes[idx++] = (byte)':';
                bytes[idx++] = (byte)'/';
                bytes[idx++] = (byte)'/';
                Authority.Span.CopyTo(bytes.AsSpan(idx, Authority.Length));
                idx += Authority.Length;
                Path.Span.CopyTo(bytes.AsSpan(idx, Path.Length));

                return new Uri(HttpHeader.Encoding.GetString(bytes));
            }
        }
    }
}
