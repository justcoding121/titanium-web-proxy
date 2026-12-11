using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;

namespace Titanium.Web.Proxy.Http2;

internal partial class Http2Helper
{
    /// <summary>
    ///     GOAWAY under <paramref name="gate"/> with no delegate. Callers inside the frame loop pass
    ///     every value as an argument so the loop body does not capture a display class.
    /// </summary>
    internal static async ValueTask LockedGoAwayAsync(
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        int lastStreamId,
        Http2ErrorCode errorCode,
        Stream output)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendGoAwayAsync(new Http2FrameHeader(), new byte[9], lastStreamId, errorCode, output)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async ValueTask LockedRstAsync(
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        int streamId,
        Http2ErrorCode errorCode,
        Stream output)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendRstStreamAsync(new Http2FrameHeader(), new byte[9], streamId, errorCode, output)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async ValueTask LockedWindowUpdateAsync(
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        Http2FrameHeader frameHeader,
        byte[] frameHeaderBuffer,
        int streamId,
        int increment,
        Stream output)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendWindowUpdateAsync(frameHeader, frameHeaderBuffer, streamId, increment, output)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async ValueTask LockedPingAckAsync(
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        Stream output,
        ReadOnlyMemory<byte> payload)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pingFrameHeader = new Http2FrameHeader
            {
                StreamId = 0,
                Type = Http2FrameType.Ping,
                Flags = Http2FrameFlag.Ack,
                Length = 8
            };
            var pingFrameHeaderBuffer = new byte[9];
            pingFrameHeader.CopyToBuffer(pingFrameHeaderBuffer);
            await output.WriteAsync(pingFrameHeaderBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async ValueTask LockedWriteExactAsync(
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        Stream output,
        ReadOnlyMemory<byte> header,
        ReadOnlyMemory<byte> payload)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await output.WriteAsync(header, CancellationToken.None).ConfigureAwait(false);
            if (!payload.IsEmpty)
                await output.WriteAsync(payload, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static void MarkNonRelayDataClosedIfFullySent(
        bool dataEndStream,
        Http2ConnectionState connectionState,
        int streamId,
        bool isClient,
        Func<SessionEventArgs, Task> onAfterResponse,
        ILogger logger)
    {
        if (!dataEndStream)
            return;
        if (!connectionState.Streams.TryGetValue(streamId, out var closing))
            return;
        if (isClient)
        {
            closing.RequestClosed = true;
            if (closing.IsExtendedConnect)
                closing.InboundTunnelChannel?.Writer.TryComplete();
        }
        else
            closing.ResponseClosed = true;

        if (closing.IsClosed)
        {
            connectionState.OriginRelayPool?.ReleaseStream(streamId);
            connectionState.RemoveStream(streamId);
            ScheduleFinalize(closing, onAfterResponse, logger, connectionState);
        }
    }

    internal static void EnqueueNonRelayDataWire(
        ReadOnlySpan<byte> payload,
        bool endStreamFlag,
        int wireStreamId,
        Http2FrameWriter? dedicatedWriter,
        bool isClient,
        Http2ConnectionState connectionState,
        SemaphoreSlim outputWriteLock,
        Stream output)
    {
        var wireLen = 9 + payload.Length;
        var rentedFrame = ArrayPool<byte>.Shared.Rent(wireLen);
        var hdr = new Http2FrameHeader
        {
            Length = payload.Length,
            Type = Http2FrameType.Data,
            Flags = endStreamFlag ? Http2FrameFlag.EndStream : 0,
            StreamId = wireStreamId
        };
        hdr.CopyToBuffer(rentedFrame);
        payload.CopyTo(rentedFrame.AsSpan(9));
        if (dedicatedWriter != null)
            dedicatedWriter.EnqueueRented(rentedFrame, wireLen);
        else
            connectionState.EnqueueWriteRented(towardServer: isClient, outputWriteLock, output, rentedFrame, wireLen);
    }

    internal static async ValueTask RejectDeferredDataCapAsync(
        ILogger logger,
        SessionEventArgs? args,
        SemaphoreSlim ownLegWriteLock,
        CancellationToken cancellationToken,
        int streamId,
        Stream input,
        Action<int> removeAndFinalize)
    {
        ReportException(logger, new ProxyHttpException(DeferredDataQueueCapExceededMessage, null, args));
        await LockedRstAsync(ownLegWriteLock, cancellationToken, streamId, Http2ErrorCode.EnhanceYourCalm, input)
            .ConfigureAwait(false);
        removeAndFinalize(streamId);
    }

    internal static async ValueTask NoteSessionStreamCreditAsync( // NOSONAR S107 -- Credit fields stay explicit on the frame loop.
        bool dataEndStream,
        int reservedNow,
        bool parked,
        int inboundCreditStreamId,
        int frameLength,
        Http2DeferredOutboundData sendDeferred,
        int wireStreamId,
        Http2FrameWriter? deferredCreditWriter,
        int deferredCreditStreamId,
        int deferredCreditGuardId,
        Func<int, int, ValueTask> grantStreamCredit)
    {
        if (dataEndStream)
            return;

        if (reservedNow > 0)
            await grantStreamCredit(inboundCreditStreamId, reservedNow).ConfigureAwait(false);
        if (!parked)
            return;

        var withheld = frameLength - reservedNow;
        if (withheld <= 0)
            return;
        if (!sendDeferred.TryWithholdStreamCredit(wireStreamId, withheld,
                deferredCreditWriter, deferredCreditStreamId, deferredCreditGuardId))
            await grantStreamCredit(inboundCreditStreamId, withheld).ConfigureAwait(false);
    }

    internal static void RedrainSessionIfParked(
        Http2OriginRelayPool.OriginLeg? originReceiveLeg,
        Http2FrameWriter? dedicatedWriter,
        int wireStreamId,
        int streamId,
        Http2DeferredOutboundData sendDeferred,
        Http2FlowController sendFlow,
        CopyDrainHooks hooks,
        bool towardServer)
    {
        if (originReceiveLeg != null || dedicatedWriter == null || wireStreamId != streamId
            || sendDeferred.PendingCount(wireStreamId) == 0)
            return;

        hooks.Queue = sendDeferred;
        hooks.TowardServer = towardServer;
        sendDeferred.TryDrain(sendFlow, dedicatedWriter, hooks.RelayEndSent, hooks.RelayEndQueued, hooks.OnBytes);
    }

    internal static void FinishSyntheticReplacement(Task task, object? state)
    {
        var replacement = (SyntheticReplacementState)state!;
        replacement.Cancellation?.Dispose();
        if (task.IsFaulted)
        {
            ReportException(replacement.Logger, new ProxyHttpException(
                SyntheticResponseFailedMessage, task.Exception!.GetBaseException(), replacement.Args));
        }

        if (task.IsFaulted || task.IsCanceled)
        {
            QueueRstStreamFrame(replacement.Connection, replacement.Output, replacement.StreamId,
                Http2ErrorCode.InternalError);
            MarkSyntheticResponseClosed(replacement.StreamId, replacement.Connection, replacement.OnAfter,
                replacement.Logger);
        }
    }

    internal sealed class SyntheticReplacementState
    {
        public SyntheticReplacementState(
            CancellationTokenSource? cancellation,
            ILogger logger,
            SessionEventArgs args,
            int streamId,
            Http2ConnectionState connection,
            Stream output,
            Func<SessionEventArgs, Task> onAfter)
        {
            Cancellation = cancellation;
            Logger = logger;
            Args = args;
            StreamId = streamId;
            Connection = connection;
            Output = output;
            OnAfter = onAfter;
        }

        public CancellationTokenSource? Cancellation { get; }
        public ILogger Logger { get; }
        public SessionEventArgs Args { get; }
        public int StreamId { get; }
        public Http2ConnectionState Connection { get; }
        public Stream Output { get; }
        public Func<SessionEventArgs, Task> OnAfter { get; }
    }

    /// <summary>
    ///     Drain callbacks allocated once per relay direction. The frame loop writes
    ///     <see cref="Queue"/> and <see cref="TowardServer"/> then reuses the same delegates.
    /// </summary>
    internal sealed class CopyDrainHooks
    {
        private readonly Http2ConnectionState _connection;
        private readonly Http2OriginRelayPool.OriginLeg? _originLeg;
        private readonly bool _isClient;
        private readonly Func<SessionEventArgs, Task> _onAfter;
        private readonly ILogger _logger;

        internal CopyDrainHooks(
            Http2ConnectionState connection,
            Http2OriginRelayPool.OriginLeg? originLeg,
            bool isClient,
            Func<SessionEventArgs, Task> onAfter,
            ILogger logger)
        {
            _connection = connection;
            _originLeg = originLeg;
            _isClient = isClient;
            _onAfter = onAfter;
            _logger = logger;
            RelayEndSent = OnRelayEndSent;
            RelayEndQueued = OnRelayEndQueued;
            WindowEndSent = OnWindowEndSent;
            WindowEndQueued = OnWindowEndQueued;
            OnBytes = OnBytesForwarded;
        }

        internal Http2DeferredOutboundData? Queue { get; set; }

        internal bool TowardServer { get; set; }

        internal Action<int> RelayEndSent { get; }

        internal Action<int> RelayEndQueued { get; }

        internal Action<int> WindowEndSent { get; }

        internal Action<int> WindowEndQueued { get; }

        internal Action<int, int> OnBytes { get; }

        private void OnRelayEndSent(int sentId)
        {
            if (!_connection.Streams.TryGetValue(sentId, out var state) || !state.IsClosed)
                return;

            _connection.OriginRelayPool?.ReleaseStream(sentId);
            _connection.RemoveStream(sentId);
            ScheduleFinalize(state, _onAfter, _logger, _connection);
        }

        private void OnRelayEndQueued(int queuedId)
        {
            if (!_connection.Streams.TryGetValue(queuedId, out var state))
                return;

            if (TowardServer)
                state.RequestClosed = true;
            else
                state.ResponseClosed = true;
        }

        private bool TryResolve(int deferredStreamId, out int clientStreamId, out Http2StreamState? resolved)
        {
            clientStreamId = deferredStreamId;
            if (_originLeg != null && _originLeg.OriginToClient.TryGetValue(deferredStreamId, out var mapped))
                clientStreamId = mapped;

            return _connection.Streams.TryGetValue(clientStreamId, out resolved);
        }

        private void OnWindowEndQueued(int deferredStreamId)
        {
            if (!TryResolve(deferredStreamId, out _, out var state) || state == null)
                return;

            if (_isClient && _originLeg == null)
                state.ResponseClosed = true;
            else
                state.RequestClosed = true;
        }

        private void OnWindowEndSent(int deferredStreamId)
        {
            if (!TryResolve(deferredStreamId, out var clientStreamId, out var state) || state == null)
                return;

            OnWindowEndQueued(deferredStreamId);
            if (state.RequestClosed && state.IsExtendedConnect)
                state.InboundTunnelChannel?.Writer.TryComplete();

            if (!state.IsClosed)
                return;

            _connection.OriginRelayPool?.ReleaseStream(clientStreamId);
            _connection.RemoveStream(clientStreamId);
            ScheduleFinalize(state, _onAfter, _logger, _connection);
        }

        private void OnBytesForwarded(int streamId, int bytes)
        {
            if (Queue == null)
                return;

            EnqueueDeferredStreamCreditCore(_connection, _originLeg, Queue, streamId, bytes);
        }
    }

    internal sealed class MultipartPartSink
    {
        private readonly SessionEventArgs _args;
        private readonly string _boundary;

        internal MultipartPartSink(SessionEventArgs args, string boundary)
        {
            _args = args;
            _boundary = boundary;
        }

        internal void OnPart(HeaderCollection headers) =>
            _args.OnMultipartRequestPartSent(_boundary.AsSpan(), headers);
    }
}
