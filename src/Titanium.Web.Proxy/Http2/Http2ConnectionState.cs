using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     All state shared by *both* relay directions (client->server and server->client) of one HTTP/2
///     connection pair, i.e. everything that cannot correctly live as a local variable of a single
///     <c>Http2Helper.CopyHttp2FrameAsync</c> call because the two directions read frames that affect each
///     other's bookkeeping (a WINDOW_UPDATE read from the client affects how much the *other* direction may
///     send to the client; a stream is only really closed once *both* directions have seen its end). Owns
///     one instance per connection, created once in <c>Http2Helper.SendHttp2</c> and passed to both
///     <c>CopyHttp2FrameAsync</c> tasks.
/// </summary>
internal sealed class Http2ConnectionState
{
    public Http2ConnectionState(long connectionId, CancellationTokenSource cancellationTokenSource,
        int maxPooledStreamStates = 64, int maxDeferredBytesPerStream = 0, int windowUpdateTimeoutSeconds = 0)
    {
        ConnectionId = connectionId;
        CancellationTokenSource = cancellationTokenSource;
        StreamStatePool = new Http2StreamStatePool(maxPooledStreamStates);
        var window = windowUpdateTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(windowUpdateTimeoutSeconds)
            : (TimeSpan?)null;
        ClientSendFlow = new Http2FlowController(window);
        ServerSendFlow = new Http2FlowController(window);
        var deferred = maxDeferredBytesPerStream > 0
            ? maxDeferredBytesPerStream
            : Http2DeferredOutboundData.HardMaxDeferredBytesPerStream;
        ClientOutboundDeferred = new Http2DeferredOutboundData(deferred);
        ServerOutboundDeferred = new Http2DeferredOutboundData(deferred);
    }

    public long ConnectionId { get; }

    public Http2StreamStatePool StreamStatePool { get; }

    /// <summary>What the client has told the proxy about itself (client is the "remote" for the server->client leg).</summary>
    public Http2Settings ClientSettings { get; } = new();

    /// <summary>What the server has told the proxy about itself (server is the "remote" for the client->server leg).</summary>
    public Http2Settings ServerSettings { get; } = new();

    /// <summary>
    ///     Governs writes toward the client (used by the server->client relay task; fed by WINDOW_UPDATE/
    ///     SETTINGS_INITIAL_WINDOW_SIZE frames read from the client on the client->server relay task).
    /// </summary>
    public Http2FlowController ClientSendFlow { get; }

    /// <summary>
    ///     Governs writes toward the server (used by the client->server relay task; fed by WINDOW_UPDATE/
    ///     SETTINGS_INITIAL_WINDOW_SIZE frames read from the server on the server->client relay task).
    /// </summary>
    public Http2FlowController ServerSendFlow { get; }

    /// <summary>
    ///     Outbound DATA toward the client that is waiting for <see cref="ClientSendFlow" /> credit.
    ///     Drained when the client→server relay reads WINDOW_UPDATE.
    /// </summary>
    public Http2DeferredOutboundData ClientOutboundDeferred { get; }

    /// <summary>
    ///     Outbound DATA toward the server that is waiting for <see cref="ServerSendFlow" /> credit.
    ///     Drained when the server→client relay reads WINDOW_UPDATE.
    /// </summary>
    public Http2DeferredOutboundData ServerOutboundDeferred { get; }

    /// <summary>All currently open (or draining) streams, keyed by the stream id used identically on both legs.</summary>
    public FastStreamTable<Http2StreamState> Streams { get; } = new();

    /// <summary>
    ///     Writes toward the client can originate from the server->client relay as well as a synthetic
    ///     response emitted from the client->server relay; serialize them so frames never interleave.
    /// </summary>
    public SemaphoreSlim ClientWriteLock { get; } = new(1, 1);

    /// <summary>
    ///     Writes toward the server can originate from the client->server relay's main dispatch/relay path
    ///     as well as the server->client relay's own-leg control-frame replies (WINDOW_UPDATE receive-credit
    ///     grants, RST_STREAM, PING ACK, GOAWAY); serialize them so frames never interleave, mirroring
    ///     <see cref="ClientWriteLock" />.
    /// </summary>
    public SemaphoreSlim ServerWriteLock { get; } = new(1, 1);

    /// <summary>
    ///     Optional dedicated writers (P0.3). When set, <see cref="EnqueueWriteRented"/> prefers these
    ///     over the ContinueWith + SemaphoreSlim chain.
    /// </summary>
    public Http2FrameWriter? ClientFrameWriter { get; set; }

    public Http2FrameWriter? ServerFrameWriter { get; set; }

    /// <summary>Set for an H2→H1 reverse bridge that may serve eligible streams without a session.</summary>
    internal H2H1BridgeContext? SessionlessH2H1 { get; set; }

    /// <summary>Loop-owned client writer/flush state when the connection is admitted and the sink is attached.</summary>
    internal H2H1ShardLoop? ShardLoop { get; set; }

    /// <summary>
    ///     True once this connection was admitted to the connection-affine shard loop, so the shard thread is the
    ///     sole client-leg writer and the async lock paths stay unused.
    /// </summary>
    internal bool LoopAffine { get; set; }

    /// <summary>The reactor shard index pinned for this connection, or -1 when it is not loop-affine.</summary>
    internal int LoopShardIndex { get; set; } = -1;

    private long clientWriteLockAcquisitions;

    /// <summary>
    ///     Test seam: number of client-bound writes that took <see cref="ClientWriteLock" />. A loop-affine
    ///     connection must leave this at zero because it owns the writer queue on its shard thread.
    /// </summary>
    internal long ClientWriteLockAcquisitions => Interlocked.Read(ref clientWriteLockAcquisitions);

    /// <summary>
    ///     Optional multi-origin pool for gate-off same-protocol H2↔H2. When set, compressed-relay
    ///     streams are distributed across origin legs with stream-id remapping.
    /// </summary>
    public Http2OriginRelayPool? OriginRelayPool { get; set; }

    /// <summary>
    ///     Client stream id → in-flight <see cref="Http2OriginRelayPool.AssignStreamAsync"/> (cold
    ///     leg open). The gate-off frame loop must not await these; DATA awaits the task before
    ///     looking up the assignment so HEADERS cannot race DATA onto the wrong writer.
    /// </summary>
    public ConcurrentDictionary<int, Task> PendingOriginAssignments { get; } = new();

    /// <summary>Completed once the server's connection SETTINGS frame has been relayed to the client.</summary>
    public TaskCompletionSource<bool> ServerSettingsRelayed { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    ///     Last <c>SETTINGS_MAX_CONCURRENT_STREAMS</c> value written into an origin→client SETTINGS
    ///     frame. Diagnostic only: admission uses <see cref="EnforcedMaxConcurrentStreamsTowardClient"/>,
    ///     which advances one acknowledged frame at a time. Copying this field on every client ACK
    ///     applied a newer, lower cap to an ACK of an older frame and reset streams the browser was
    ///     still allowed to open (x.com timeline and comments).
    /// </summary>
    public int PendingMaxConcurrentStreamsTowardClient = int.MaxValue;

    /// <summary>
    ///     Concurrent-stream cap enforced against client-initiated stream admission. Stays at the RFC
    ///     default (unlimited) until the client ACKs the SETTINGS frame that advertised a finite cap.
    /// </summary>
    public int EnforcedMaxConcurrentStreamsTowardClient = int.MaxValue;

    /// <summary>
    ///     Caps of non-ACK SETTINGS frames already written toward the client, in send order.
    ///     <c>-1</c> means that frame did not change <c>SETTINGS_MAX_CONCURRENT_STREAMS</c>.
    ///     A client ACK consumes the oldest entry (RFC 9113: ACKs are not numbered and apply in order).
    /// </summary>
    private readonly Queue<int> outboundSettingsCapsTowardClient = new();

    /// <summary>
    ///     ACKs that arrived before <see cref="CommitSettingsFrameTowardClient"/> ran for the frame
    ///     they acknowledge. Localhost can ACK in the window after the write returns and before the
    ///     relay task records the frame.
    /// </summary>
    private int unmatchedClientSettingsAcks;

    private readonly System.Threading.Lock settingsAckGate = new();

    /// <summary>
    ///     Records one non-ACK SETTINGS frame that has been written toward the client.
    ///     <paramref name="maxConcurrentStreams"/> is the cap that frame advertised, or
    ///     <see langword="null"/> when the frame did not change the cap.
    /// </summary>
    internal void CommitSettingsFrameTowardClient(int? maxConcurrentStreams)
    {
        var encoded = maxConcurrentStreams ?? -1;
        lock (settingsAckGate)
        {
            if (unmatchedClientSettingsAcks > 0)
            {
                unmatchedClientSettingsAcks--;
                if (encoded >= 0)
                    Volatile.Write(ref EnforcedMaxConcurrentStreamsTowardClient, encoded);
                return;
            }

            outboundSettingsCapsTowardClient.Enqueue(encoded);
        }
    }

    /// <summary>
    ///     Applies one client SETTINGS ACK to the oldest SETTINGS frame written toward the client.
    ///     An ACK never adopts a cap that was staged for a frame the client has not been sent.
    /// </summary>
    internal void ApplyClientSettingsAck()
    {
        lock (settingsAckGate)
        {
            if (outboundSettingsCapsTowardClient.Count == 0)
            {
                unmatchedClientSettingsAcks++;
                return;
            }

            var encoded = outboundSettingsCapsTowardClient.Dequeue();
            if (encoded >= 0)
                Volatile.Write(ref EnforcedMaxConcurrentStreamsTowardClient, encoded);
        }
    }

    /// <summary>
    ///     Background tasks for synthetic (proxy-generated) responses, tracked so they can be observed for
    ///     failure and awaited before the owning relay direction completes. Completed tasks are unrooted
    ///     immediately (see <see cref="Http2PendingWork"/>).
    /// </summary>
    public Http2PendingWork PendingSynthetics { get; } = new();

    /// <summary>
    ///     Background tasks running each stream's <c>AfterResponse</c> + <c>Dispose</c> finalization (see
    ///     <see cref="Http2StreamState.FinalizedFlag" />), tracked so a slow user <c>AfterResponse</c>
    ///     handler for one stream never stalls frame processing for every other multiplexed stream, while
    ///     still being awaited (in <c>Http2Helper.SendHttp2</c>) before the whole relay call returns.
    ///     Completed tasks are unrooted immediately.
    /// </summary>
    public Http2PendingWork PendingFinalizations { get; } = new();

    /// <summary>
    ///     The highest client-initiated stream id admitted so far on this connection, used to enforce RFC
    ///     7540 §5.1.1: client-initiated stream ids must be odd and strictly increasing. 0 (no stream
    ///     admitted yet) is even, so the first real stream id (1) always passes the "strictly increasing"
    ///     check.
    /// </summary>
    public int LastClientStreamId;

    /// <summary>
    ///     Snapshot of <see cref="PolicyFamily.Http2RelayValidation" /> for this connection.
    ///     <see cref="PolicyMode.Disabled"/> keeps H2↔H2 compressed relay (verbatim HPACK).
    ///     <see cref="PolicyMode.Observe"/> keeps compressed relay and validates stream 1 plus every
    ///     <see cref="Http2RelayValidationSampleStride"/>-th stream.
    ///     <see cref="PolicyMode.Enforce"/> decodes every header block on the no-interception path.
    /// </summary>
    public PolicyMode Http2RelayValidation;

    /// <summary>
    ///     Observe-mode sample period. Stream 1 is always validated. The default checks every 64th stream.
    /// </summary>
    internal int Http2RelayValidationSampleStride = Http2RelayValidationSampling.DefaultStride;

    /// <summary>
    ///     Per-stream multipart observers for h2 multipart/form-data boundary-aware streaming.
    ///     Only populated for streams that have a <see cref="SessionEventArgs.MultipartRequestPartSent"/>
    ///     subscriber and a multipart/form-data Content-Type.
    /// </summary>
    internal ConcurrentDictionary<int, MultipartStreamObserver> MultipartObservers { get; } = new();

    /// <summary>Cancels both relay directions; shared with the caller so either can trigger connection-wide teardown.</summary>
    public CancellationTokenSource CancellationTokenSource { get; }

    private Exception? writerFault;

    /// <summary>The frame-writer fault that aborted this connection, if any.</summary>
    internal Exception? WriterFault => Volatile.Read(ref writerFault);

    /// <summary>Wires both dedicated writers so a queue-overflow fault aborts the connection.</summary>
    internal void AttachFrameWriterFaultTeardown()
    {
        ClientFrameWriter?.AttachFaultHandler(AbortForWriterFault);
        ServerFrameWriter?.AttachFaultHandler(AbortForWriterFault);
    }

    /// <summary>Cancels the connection once, recording the writer fault that caused the teardown.</summary>
    internal void AbortForWriterFault(Exception fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        Interlocked.CompareExchange(ref writerFault, fault, null);
        try
        {
            CancellationTokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The token source was already disposed; cancellation has already completed.
        }
    }

    /// <summary>
    ///     Set to <see langword="true"/> once the proxy has actually written SETTINGS_ENABLE_CONNECT_PROTOCOL=1
    ///     to the client (either relayed from the server or injected).  Extended CONNECT requests received
    ///     before this flag is set are rejected with RST_STREAM(PROTOCOL_ERROR) per RFC 8441 §3.
    /// </summary>
    public volatile bool DownstreamAdvertisedEnableConnect;

    /// <summary>This connection should advertise SETTINGS_WT_MAX_SESSIONS=1 to the client.</summary>
    public bool AdvertiseWebTransport;

    /// <summary>
    ///     0 until the Chrome-sized connection WINDOW_UPDATE has been written to the origin on the H2↔H2
    ///     MITM path (after the browser's first non-ACK SETTINGS is relayed). CompareExchange-guarded so
    ///     only one client→server SETTINGS frame triggers it.
    /// </summary>
    public int InitialOriginWindowUpdateSent;

    /// <summary>
    ///     0 until the 1 MiB connection WINDOW_UPDATE has been written toward the client
    ///     (enlarging the client's connection send window above RFC 65535).
    /// </summary>
    public int InitialClientWindowUpdateSent;

    /// <summary>
    ///     Serializes origin-bound HEADERS writes so HPACK encode stays ordered, while the client
    ///     frame-read loop can continue admitting the next stream without awaiting socket I/O
    ///     (encode on the read loop, queue the write, continue without awaiting peer I/O invariant).
    /// </summary>
    private readonly object serverWriteChainLock = new();
    private Task serverWriteChain = Task.CompletedTask;

    /// <summary>
    ///     Same as the server write chain, but for frames written toward the client (response HEADERS/DATA).
    /// </summary>
    private readonly object clientWriteChainLock = new();
    private Task clientWriteChain = Task.CompletedTask;

    private static Task EnqueueWrite(object gate, ref Task chain, Func<Task> write)
    {
        lock (gate)
        {
            chain = chain.ContinueWith(
                    async antecedent =>
                    {
                        if (antecedent.IsFaulted)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                                .Capture(antecedent.Exception.InnerException ?? antecedent.Exception).Throw();
                        if (antecedent.IsCanceled)
                            throw new TaskCanceledException(antecedent);

                        await write().ConfigureAwait(false);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
            return chain;
        }
    }

    /// <summary>
    ///     Enqueues an origin-bound write after prior enqueued writes. Returns the chain task (do not
    ///     await it on the frame-read loop — await <see cref="ServerWriteChain"/> at connection teardown).
    /// </summary>
    public Task EnqueueServerWrite(Func<Task> write) =>
        EnqueueWrite(serverWriteChainLock, ref serverWriteChain, write);

    /// <summary>Enqueues a client-bound write (response path).</summary>
    public Task EnqueueClientWrite(Func<Task> write) =>
        EnqueueWrite(clientWriteChainLock, ref clientWriteChain, write);

    /// <summary>
    ///     Enqueues a write of an already-rented buffer (ownership transfers; returned to the pool after write).
    /// </summary>
    public void EnqueueWriteRented(bool towardServer, SemaphoreSlim writeLock, Stream output, byte[] rented,
        int length)
    {
        if (!towardServer && ShardLoop is { } loop)
        {
            if (loop.TryEnqueueClientFrame(rented.AsSpan(0, length)))
            {
                Http2WireBufferPool.Shared.Return(rented);
                return;
            }

            // The shard loop is the sole client-leg writer for an admitted connection. If it rejects the
            // frame (disposed or queue cap reached), never fall through to a second writer on the socket.
            Http2WireBufferPool.Shared.Return(rented);
            if (!loop.IsDisposed)
                AbortForWriterFault(new IOException("HTTP/2 loop writer queue limit exceeded (stalled peer)."));
            return;
        }

        var dedicated = towardServer ? ServerFrameWriter : ClientFrameWriter;
        if (dedicated != null)
        {
            dedicated.EnqueueRented(rented, length);
            return;
        }

        Func<Task> body = async () =>
        {
            if (ReferenceEquals(writeLock, ClientWriteLock))
                Interlocked.Increment(ref clientWriteLockAcquisitions);
            await writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await output.WriteAsync(rented.AsMemory(0, length), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
                Http2WireBufferPool.Shared.Return(rented);
            }
        };

        if (towardServer)
            EnqueueServerWrite(body);
        else
            EnqueueClientWrite(body);
    }

    /// <summary>
    ///     Enqueues a write of an already-rented buffer toward the origin.
    /// </summary>
    public void EnqueueServerWriteRented(SemaphoreSlim writeLock, Stream output, byte[] rented, int length) =>
        EnqueueWriteRented(towardServer: true, writeLock, output, rented, length);

    /// <summary>
    ///     Copies <paramref name="frameBytes"/> and enqueues a write under <paramref name="writeLock"/>.
    /// </summary>
    public void EnqueueServerWriteCopy(SemaphoreSlim writeLock, Stream output, ReadOnlySpan<byte> frameBytes)
    {
        var length = frameBytes.Length;
        var rented = Http2WireBufferPool.Shared.Rent(length);
        frameBytes.CopyTo(rented);
        EnqueueServerWriteRented(writeLock, output, rented, length);
    }

    /// <summary>Current tail of the origin write queue; await at connection teardown.</summary>
    public Task ServerWriteChain
    {
        get
        {
            lock (serverWriteChainLock) return serverWriteChain;
        }
    }

    /// <summary>Current tail of the client write queue; await at connection teardown.</summary>
    public Task ClientWriteChain
    {
        get
        {
            lock (clientWriteChainLock) return clientWriteChain;
        }
    }

    /// <summary>Set once a GOAWAY has been received from the client; no new client-initiated streams above the recorded id should be admitted.</summary>
    public volatile bool ClientGoingAway;

    /// <summary>Highest client-initiated stream id the client itself said it would still process, once <see cref="ClientGoingAway" />.</summary>
    public int ClientLastStreamId = int.MaxValue;

    /// <summary>Set once a GOAWAY has been received from the server; no new streams should be opened toward it.</summary>
    public volatile bool ServerGoingAway;

    /// <summary>Highest stream id the server itself said it would still process, once <see cref="ServerGoingAway" />.</summary>
    public int ServerLastStreamId = int.MaxValue;

    /// <summary>
    ///     Count of RST_STREAM frames received directly from the client for a stream that had not yet
    ///     completed normally (still tracked in <see cref="Streams" /> at the moment the reset
    ///     arrived) - the abuse signal for a Rapid Reset (CVE-2023-44487) style attack, where a client
    ///     opens and immediately cancels streams to make the proxy perform unbounded per-stream setup
    ///     work for zero completed responses. Proxy-initiated resets are never counted: only the
    ///     client->server relay task's own handling of an RST_STREAM frame it read directly from the
    ///     client increments this.
    /// </summary>
    public int ClientIncompleteStreamResetCount;

    /// <summary>
    ///     Set once <see cref="ClientIncompleteStreamResetCount" /> exceeds the configured budget.
    ///     Streams already admitted (id &lt;= <see cref="ClientResetBudgetLastStreamId" />) are still
    ///     allowed to drain normally; any new client-initiated stream above that id is refused - RFC
    ///     9113 §6.8's graceful-shutdown semantics, rather than tearing the whole connection down and
    ///     discarding in-flight work immediately.
    /// </summary>
    public volatile bool ClientResetBudgetExceeded;

    /// <summary>The last-stream-id sent in the GOAWAY triggered by <see cref="ClientResetBudgetExceeded" />.</summary>
    public int ClientResetBudgetLastStreamId = int.MaxValue;

    /// <summary>
    ///     Registers a newly observed stream (first HEADERS frame) in both the stream registry and both
    ///     flow-control send windows.
    /// </summary>
    public Http2StreamState RegisterStream(int streamId, SessionEventArgs sessionArgs)
    {
        var state = StreamStatePool.RentSession(streamId, sessionArgs);
        if (!Streams.TryAdd(streamId, state))
        {
            StreamStatePool.Return(state);
            return Streams[streamId];
        }

        ClientSendFlow.RegisterStream(streamId);
        ServerSendFlow.RegisterStream(streamId);
        return state;
    }

    /// <summary>
    ///     Registers a passthrough stream that relays compressed HEADERS/DATA without a
    ///     <see cref="SessionEventArgs" /> (gate-off same-protocol H2↔H2).
    /// </summary>
    public Http2StreamState RegisterCompressedRelayStream(int streamId)
    {
        var state = StreamStatePool.RentCompressed(streamId);
        if (!Streams.TryAdd(streamId, state))
        {
            StreamStatePool.Return(state);
            return Streams[streamId];
        }

        ClientSendFlow.RegisterStream(streamId);
        ServerSendFlow.RegisterStream(streamId);
        return state;
    }

    /// <summary>Registers a session-less H2→H1 stream and both send windows.</summary>
    public Http2StreamState RegisterSessionless(int streamId)
    {
        var state = StreamStatePool.RentSessionless(streamId);
        if (!Streams.TryAdd(streamId, state))
        {
            StreamStatePool.Return(state);
            return Streams[streamId];
        }

        ClientSendFlow.RegisterStream(streamId);
        ServerSendFlow.RegisterStream(streamId);
        return state;
    }

    /// <summary>
    ///     Client→origin relay: stream ids answered synthetically / by an external bridge.
    ///     Cleared when the stream leaves <see cref="Streams" /> so keep-alive multiplex cannot grow
    ///     this unboundedly (saturation dump: ~225k nodes / ~14 MiB on one H2→H1 connection).
    /// </summary>
    internal ConcurrentDictionary<int, byte>? ClientSyntheticStreams { get; set; }

    /// <summary>
    /// Stream-only WINDOW_UPDATE grant for a session-less upload. Set by the client frame loop
    /// so the origin pump can return credit when a chunk is written, without capturing the frame loop.
    /// </summary>
    internal Func<int, int, bool, ValueTask>? DeferredStreamCredit;

    /// <summary>
    ///     Removes stream registry entries (Streams, MultipartObservers, ClientSyntheticStreams).
    ///     Callers that also own flow-control windows should follow with
    ///     <see cref="Http2SendFlowController.RemoveStream" /> on both directions.
    /// </summary>
    public bool TryTakeStream(int streamId, out Http2StreamState state)
    {
        ClientSyntheticStreams?.TryRemove(streamId, out _);
        MultipartObservers.TryRemove(streamId, out _);
        return Streams.TryRemove(streamId, out state!);
    }

    /// <summary>Removes a stream from the registry and both flow-control send windows once fully closed/reset.</summary>
    private readonly int[] _clientResetIds = new int[256];
    private int _clientResetSlot;

    /// <summary>Records a client <c>RST_STREAM</c> so trailing DATA on that id is not reset again.</summary>
    internal void NoteClientReset(int streamId)
    {
        if (streamId <= 0)
            return;
        var slot = Interlocked.Increment(ref _clientResetSlot);
        Volatile.Write(ref _clientResetIds[(slot - 1) & 255], streamId);
    }

    /// <summary>True when <paramref name="streamId"/> was reset by the client and has not wrapped out of the ring.</summary>
    internal bool WasClientReset(int streamId)
    {
        if (streamId <= 0)
            return false;
        var ids = _clientResetIds;
        for (var i = 0; i < ids.Length; i++)
        {
            if (Volatile.Read(ref ids[i]) == streamId)
                return true;
        }

        return false;
    }

    public void RemoveStream(int streamId)
    {
        TryTakeStream(streamId, out _);
        ClientSendFlow.RemoveStream(streamId);
        ServerSendFlow.RemoveStream(streamId);
        ClientOutboundDeferred.CancelStream(streamId);
        ServerOutboundDeferred.CancelStream(streamId);
    }

    /// <summary>Returns a stream state shell to the connection pool after finalization.</summary>
    public void ReturnStreamState(Http2StreamState state) => StreamStatePool.Return(state);

    private readonly Lock bodilessGate = new();
    private (int Id, Http2StreamState? State)[] bodilessSlots = new (int, Http2StreamState?)[32];
    private int bodilessActive;

    /// <summary>Bodiless H2→H1 streams that skipped the stream dictionary and both flow maps.</summary>
    internal int BodilessActive => Volatile.Read(ref bodilessActive);

    /// <summary>
    ///     Tracks a bodiless stream for RST and completion without inserting it into <see cref="Streams"/>
    ///     or either send-flow map. Returns false when the id is already tracked.
    ///     The slot array grows only when every slot is live, and a removal clears the reference.
    /// </summary>
    internal bool TrackBodiless(Http2StreamState state)
    {
        lock (bodilessGate)
        {
            var slots = bodilessSlots;
            var id = state.StreamId;
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].State != null && slots[i].Id == id)
                    return false;
            }

            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].State == null)
                {
                    slots[i] = (id, state);
                    bodilessActive++;
                    return true;
                }
            }

            var grown = new (int Id, Http2StreamState? State)[slots.Length * 2];
            Array.Copy(slots, grown, slots.Length);
            grown[slots.Length] = (id, state);
            bodilessSlots = grown;
            bodilessActive++;
            return true;
        }
    }

    internal bool TryRemoveBodiless(int streamId, out Http2StreamState? state)
    {
        lock (bodilessGate)
        {
            var slots = bodilessSlots;
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].State == null || slots[i].Id != streamId)
                    continue;
                state = slots[i].State;
                slots[i] = default;
                bodilessActive--;
                return true;
            }
        }

        state = null;
        return false;
    }

    internal void ReleaseBodiless(int streamId) => TryRemoveBodiless(streamId, out _);

    /// <summary>
    ///     Cancels every bodiless stream and drops the slot references. Connection teardown calls this
    ///     so a reset shell is not retained after the socket is gone. Each stream's round-trip still
    ///     returns its shell to the pool.
    /// </summary>
    internal int CancelAllBodiless()
    {
        Http2StreamState[] taken;
        lock (bodilessGate)
        {
            if (bodilessActive == 0)
                return 0;
            taken = new Http2StreamState[bodilessActive];
            var write = 0;
            var slots = bodilessSlots;
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].State == null)
                    continue;
                taken[write++] = slots[i].State!;
                slots[i] = default;
            }

            bodilessActive = 0;
        }

        for (var i = 0; i < taken.Length; i++)
        {
            var state = taken[i];
            state.IsReset = true;
            state.CompleteAndDrainRequestBodyChannel();
            try
            {
                state.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The shell was already returned to the pool.
            }
        }

        return taken.Length;
    }
}
