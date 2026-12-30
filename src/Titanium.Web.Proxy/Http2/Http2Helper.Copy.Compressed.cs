using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;

namespace Titanium.Web.Proxy.Http2
{
    internal partial class Http2Helper
    {
        /// <summary>
        ///     Returns a pooled header fragment after the relay has copied it. A completed relay
        ///     returns the buffer before the caller continues; an incomplete relay returns it when
        ///     the task finishes, including fault and cancellation.
        /// </summary>
        internal static Task ReleaseRentedBufferWhenDone(byte[] rented, Task relay)
        {
            if (relay.IsCompleted)
            {
                Http2WireBufferPool.Shared.Return(rented);
                return relay;
            }

            return relay.ContinueWith(
                static (completed, state) =>
                {
                    Http2WireBufferPool.Shared.Return((byte[])state!);
                    return completed;
                },
                rented,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default).Unwrap();
        }

        private static void MarkCompressedClosedIfFullySent(
            bool dataEndStream,
            Http2ConnectionState connectionState,
            int dataStreamId,
            bool isClient,
            Func<SessionEventArgs, Task> onAfterResponse,
            ILogger logger)
        {
            if (!dataEndStream)
                return;
            if (!connectionState.Streams.TryGetValue(dataStreamId, out var closingCompressed))
                return;
            if (isClient)
                closingCompressed.RequestClosed = true;
            else
                closingCompressed.ResponseClosed = true;

            if (!closingCompressed.IsClosed)
                return;

            connectionState.OriginRelayPool?.ReleaseStream(dataStreamId);
            connectionState.RemoveStream(dataStreamId);
            ScheduleFinalize(closingCompressed, onAfterResponse, logger, connectionState);
        }

        // Lost-wakeup guard: the peer's WINDOW_UPDATE is handled by the other frame loop and
        // may drain this queue between TryReservePartial and TryEnqueue. Re-drain once queued.
        // Origin responses (originReceiveLeg != null) use the client stream id as the queue key
        // (wireStreamId == dataStreamId), so they must redrain too; only a remapped wire id skips.
        private static void RedrainIfParked(
            Http2OriginRelayPool.OriginLeg? originReceiveLeg,
            Http2FrameWriter? dedicatedWriter,
            int wireStreamId,
            int dataStreamId,
            Http2DeferredOutboundData sendDeferred,
            Http2FlowController sendFlow,
            Http2ConnectionState connectionState,
            bool isClient,
            Func<SessionEventArgs, Task> onAfterResponse,
            ILogger logger)
        {
            if (dedicatedWriter == null || wireStreamId != dataStreamId
                || sendDeferred.PendingCount(wireStreamId) == 0)
                return;

            DrainParkedCompressedData(dedicatedWriter, sendDeferred, sendFlow, connectionState, isClient,
                onAfterResponse, logger, originReceiveLeg);
        }

        private static void DrainParkedCompressedData(
            Http2FrameWriter dedicatedWriter,
            Http2DeferredOutboundData sendDeferred,
            Http2FlowController sendFlow,
            Http2ConnectionState connectionState,
            bool isClient,
            Func<SessionEventArgs, Task> onAfterResponse,
            ILogger logger,
            Http2OriginRelayPool.OriginLeg? originReceiveLeg)
        {
            sendDeferred.TryDrain(sendFlow, dedicatedWriter,
                sentId =>
                {
                    if (connectionState.Streams.TryGetValue(sentId, out var st) && st.IsClosed)
                    {
                        connectionState.OriginRelayPool?.ReleaseStream(sentId);
                        connectionState.RemoveStream(sentId);
                        ScheduleFinalize(st, onAfterResponse, logger, connectionState);
                    }
                },
                queuedId =>
                {
                    if (!connectionState.Streams.TryGetValue(queuedId, out var st))
                        return;
                    if (isClient)
                        st.RequestClosed = true;
                    else
                        st.ResponseClosed = true;
                },
                (sid, bytes) => EnqueueDeferredStreamCreditCore(connectionState, originReceiveLeg, sendDeferred, sid, bytes));
        }

        private static int CompressedStreamImmediateCredit(bool dataEndStream, int length, int forwardLength, int reservedNow)
        {
            if (dataEndStream)
                return 0;
            var immediate = (length - forwardLength) + reservedNow;
            return immediate > 0 ? immediate : 0;
        }

        private static int CompressedStreamFallbackCredit(
            bool dataEndStream,
            bool parked,
            int forwardLength,
            int reservedNow,
            int wireStreamId,
            Http2DeferredOutboundData sendDeferred,
            Http2FrameWriter? deferredCreditWriter,
            int deferredCreditStreamId,
            int deferredCreditGuardId)
        {
            if (dataEndStream || !parked)
                return 0;
            var withheld = forwardLength - reservedNow;
            if (withheld <= 0)
                return 0;
            if (!sendDeferred.TryWithholdStreamCredit(wireStreamId, withheld,
                    deferredCreditWriter, deferredCreditStreamId, deferredCreditGuardId))
                return withheld;
            return 0;
        }

        /// <summary>
        /// Origin <c>NO_ERROR</c> / <c>CANCEL</c> / <c>STREAM_CLOSED</c> is cleanup of an unread upload
        /// only after response <c>END_STREAM</c> is already queued or the response half is closed.
        /// A reset that arrives before that terminal frame is forwarded so the client does not hang.
        /// </summary>
        internal static bool AbsorbOriginResetAfterResponse(Http2StreamState state, bool endStreamInFlight) =>
            endStreamInFlight || state.ResponseClosed;

        /// <summary>True when this DATA belongs to a stream the client already reset.</summary>
        internal static bool TrailingDataAfterClientReset(Http2ConnectionState state, bool isClient, int streamId) =>
            isClient && state.WasClientReset(streamId);

        /// <summary>
        ///     True when request bytes on this stream must be consumed for flow-control hygiene but never
        ///     forwarded: the client already closed its half, or the origin reset the stream after it had
        ///     already answered (early response — see <see cref="Http2StreamState.UploadAbandoned" />).
        /// </summary>
        internal static bool RequestHalfIsDead(Http2StreamState state) =>
            state.RequestClosed || state.UploadAbandoned;

        /// <summary>
        ///     Records the client's own <c>END_STREAM</c> on a stream whose upload was abandoned. This is
        ///     the only close such a stream gets (the origin already reset its half), so the caller that
        ///     sees <see langword="true" /> must remove and finalize it exactly once.
        /// </summary>
        internal static bool CloseOnClientEndStream(Http2StreamState state)
        {
            state.RequestClosed = true;
            return state.IsClosed;
        }

        internal static void EnqueueCompressedDataWireFrame(
            ReadOnlySpan<byte> payload,
            bool endStream,
            int wireStreamId,
            Http2FrameWriter? dedicatedWriter,
            bool isClient,
            Http2ConnectionState connectionState,
            SemaphoreSlim outputWriteLock,
            Stream output)
        {
            var wireLen = 9 + payload.Length;
            var rented = Http2WireBufferPool.Shared.Rent(wireLen);
            Http2FrameHeader.Write(rented, payload.Length, Http2FrameType.Data,
                endStream ? Http2FrameFlag.EndStream : 0, wireStreamId);
            payload.CopyTo(rented.AsSpan(9));
            if (dedicatedWriter != null)
                dedicatedWriter.EnqueueRented(rented, wireLen);
            else
                connectionState.EnqueueWriteRented(towardServer: isClient, outputWriteLock, output, rented, wireLen);
        }

        private static void EnqueueDeferredStreamCreditCore(
            Http2ConnectionState connectionState,
            Http2OriginRelayPool.OriginLeg? originReceiveLeg,
            Http2DeferredOutboundData queue,
            int queueStreamId,
            int bytes)
        {
            if (bytes <= 0 || queueStreamId <= 0)
                return;

            // Sticky route wins: multi-origin response DATA parks on ClientOutboundDeferred but must
            // credit the reading origin leg (ServerFrameWriter is null when the pool is on).
            if (queue.TryEnqueueRoutedCredit(queueStreamId, bytes,
                    id => connectionState.Streams.ContainsKey(id),
                    static (w, sid, n) => EnqueueWindowUpdate(w, sid, n)))
                return;

            Http2FrameWriter? creditWriter;
            var creditStreamId = queueStreamId;
            if (ReferenceEquals(queue, connectionState.ClientOutboundDeferred))
            {
                creditWriter = connectionState.ServerFrameWriter;
            }
            else if (originReceiveLeg != null && ReferenceEquals(queue, originReceiveLeg.OutboundDeferred))
            {
                creditWriter = connectionState.ClientFrameWriter;
                if (!originReceiveLeg.OriginToClient.TryGetValue(queueStreamId, out creditStreamId))
                    return;
            }
            else
            {
                creditWriter = connectionState.ClientFrameWriter;
            }

            if (creditWriter == null || creditStreamId <= 0
                || !connectionState.Streams.ContainsKey(creditStreamId))
                return;

            EnqueueWindowUpdate(creditWriter, creditStreamId, bytes);
        }
    }
}
