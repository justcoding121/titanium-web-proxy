#pragma warning disable CA1416 // QuicException is the BCL error type. This library does not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Quic;

/// <summary>A UDP listener that accepts managed QUIC connections.</summary>
public sealed class ManagedQuicListener : IAsyncDisposable
{
    // Datagrams one wake of the receive loop takes before it goes back to the timers.
    private const int MaxBatch = 32;

    private readonly object _gate = new();

    private readonly IUdpPacketTransport _transport;

    private readonly ManagedQuicConnectionOptionsCallback _callback;

    private readonly TimeSpan _handshakeTimeout;

    private readonly CancellationTokenSource _stop = new();

    private readonly Dictionary<string, Tracked> _connections = new(StringComparer.Ordinal);

    private readonly Queue<ManagedQuicConnection> _ready = new();

    private readonly Queue<TaskCompletionSource<ManagedQuicConnection>> _waiters = new();

    private readonly Task _loop;

    private readonly bool _injected;

    private ManagedQuicListener(IUdpPacketTransport transport, ManagedQuicConnectionOptionsCallback callback, TimeSpan handshakeTimeout, bool injected)
    {
        _transport = transport;
        _callback = callback;
        _handshakeTimeout = handshakeTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : handshakeTimeout;
        _injected = injected;
        LocalEndPoint = transport.LocalEndpoint;
        _loop = injected
            ? Task.CompletedTask
            : transport is UdpSocketTransport { BlockingReceiveCapable: true } ? StartThread() : RunAsync(_stop.Token);
    }

    /// <summary>Gets the bound local endpoint.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Binds a UDP socket and starts accepting.</summary>
    /// <param name="options">The endpoint, the certificate callback, and the FIPS switch.</param>
    /// <param name="cancellationToken">A token that cancels binding.</param>
    /// <returns>The listening socket.</returns>
    public static ValueTask<ManagedQuicListener> ListenAsync(ManagedQuicListenerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ListenEndPoint);
        ArgumentNullException.ThrowIfNull(options.ConnectionOptionsCallback);
        cancellationToken.ThrowIfCancellationRequested();
        QuicConnectionSession.RejectFips(options.AllowManagedStackUnderFips);
        var transport = new UdpSocketTransport(options.ListenEndPoint);
        try
        {
            // The listener loop is the only reader of this socket.
            transport.EnableReceiveOffload();
            return ValueTask.FromResult(new ManagedQuicListener(transport, options.ConnectionOptionsCallback, options.HandshakeTimeout, injected: false));
        }
        catch
        {
            transport.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Accepts datagrams from the caller. Each reply is handed to <paramref name="send"/> before the creating call returns.
    /// The listener does not open a socket.
    /// </summary>
    /// <param name="options">The certificate callback and the FIPS switch. The listen endpoint is not bound.</param>
    /// <param name="local">The virtual local address. Path checks use this tuple.</param>
    /// <param name="send">Receives one outbound datagram and the virtual remote address.</param>
    /// <param name="maximumDatagramSize">The largest payload <paramref name="send"/> will be offered. A tunnel lowers this.</param>
    /// <returns>A listener that reads only through <see cref="HandleDatagramAsync"/>.</returns>
    public static ManagedQuicListener CreateInjected(
        ManagedQuicListenerOptions options,
        IPEndPoint local,
        Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send,
        int maximumDatagramSize = 65507)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(options.ConnectionOptionsCallback);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDatagramSize, 1200);

        QuicConnectionSession.RejectFips(options.AllowManagedStackUnderFips);
        return new ManagedQuicListener(new CallbackTransport(local, send, maximumDatagramSize), options.ConnectionOptionsCallback, options.HandshakeTimeout, injected: true);
    }

    /// <summary>Feeds one datagram from a relay. Replies leave through the callback passed to <see cref="CreateInjected"/>.</summary>
    /// <param name="datagram">The UDP payload. The caller may reuse the buffer after this task completes.</param>
    /// <param name="remote">The virtual remote address.</param>
    /// <param name="cancellationToken">A token that cancels the certificate callback.</param>
    /// <returns>A task that completes after the replies for this datagram have been offered.</returns>
    public ValueTask HandleDatagramAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken = default)
    {
        if (!_injected)
        {
            throw new InvalidOperationException("This listener reads its own socket.");
        }

        ArgumentNullException.ThrowIfNull(remote);
        cancellationToken.ThrowIfCancellationRequested();
        var copy = new byte[datagram.Length];
        datagram.Span.CopyTo(copy);
        return new ValueTask(OnDatagramAsync(copy, remote, cancellationToken));
    }

    /// <summary>Runs handshake and loss timers for an injected listener. The caller supplies the clock tick.</summary>
    /// <param name="cancellationToken">A token that cancels the flush.</param>
    /// <returns>A task that completes after the replies for this tick have been offered.</returns>
    public ValueTask DriveAsync(CancellationToken cancellationToken = default)
    {
        if (!_injected)
        {
            throw new InvalidOperationException("This listener reads its own socket.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask(OnTimeoutAsync(TimeProvider.System.GetUtcNow()));
    }

    /// <summary>Waits for the next connection to finish its handshake.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>The accepted connection.</returns>
    public async ValueTask<ManagedQuicConnection> AcceptConnectionAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<ManagedQuicConnection> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_ready.Count > 0)
            {
                return _ready.Dequeue();
            }

            _waiters.Enqueue(created);
        }

        try
        {
            return await created.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                var kept = new Queue<TaskCompletionSource<ManagedQuicConnection>>();
                while (_waiters.Count > 0)
                {
                    TaskCompletionSource<ManagedQuicConnection> waiter = _waiters.Dequeue();
                    if (!ReferenceEquals(waiter, created))
                    {
                        kept.Enqueue(waiter);
                    }
                }

                while (kept.Count > 0)
                {
                    _waiters.Enqueue(kept.Dequeue());
                }
            }

            throw;
        }
    }

    /// <summary>Stops the socket and the connections it accepted.</summary>
    /// <returns>A task that completes when the socket is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _transport.Dispose();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        Tracked[] tracked;
        TaskCompletionSource<ManagedQuicConnection>[] waiters;
        lock (_gate)
        {
            tracked = new Tracked[_connections.Count];
            _connections.Values.CopyTo(tracked, 0);
            _connections.Clear();
            waiters = _waiters.ToArray();
            _waiters.Clear();
        }

        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i].TrySetCanceled();
        }

        for (int i = 0; i < tracked.Length; i++)
        {
            tracked[i].Session.Dispose();
        }

        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var wait = new QuicReceiveWait(cancellationToken);
        int immediate = 0;
        ValueTask<UdpReceived> carried = default;
        bool hasCarried = false;
        var touched = new List<Tracked>(4);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                DateTimeOffset now = TimeProvider.System.GetUtcNow();
                TimeSpan waitFor = NextDelay(now);
                TimeSpan? armed = null;
                if (waitFor <= TimeSpan.Zero)
                {
                    if (immediate < QuicConnectionSession.MaxImmediateTimeouts)
                    {
                        // Each session moves its next deadline past now, so the next pass reads a future one.
                        immediate++;
                        await OnTimeoutAsync(now).ConfigureAwait(false);
                        continue;
                    }

                    // A deadline that never advances would spin here. A datagram still wakes this wait.
                    armed = QuicConnectionSession.StuckTimerRetry;
                }
                else if (waitFor < TimeSpan.MaxValue)
                {
                    immediate = 0;
                    armed = waitFor;
                }

                wait.Arm(armed);
                try
                {
                    ValueTask<UdpReceived> next;
                    if (hasCarried)
                    {
                        next = carried;
                        carried = default;
                        hasCarried = false;
                    }
                    else
                    {
                        next = _transport.ReceiveAsync(buffer.AsMemory(0, 65536), wait.Token);
                    }

                    // A receive that finished before it was awaited found a datagram already queued, so more are probably queued behind it.
                    // That is the only case worth a batch read. A loop that was idle takes its one datagram and waits again without the extra call.
                    bool backlog = next.IsCompleted;
                    UdpReceived received = await next.ConfigureAwait(false);
                    immediate = 0;
#if QUIC_TRACE
                    QuicTrace.Record(QuicTrace.TraceKind.RecvWake, LocalEndPoint.Port, 1);
#endif
                    if (QuicPathCounters.Enabled)
                    {
                        QuicPathCounters.ListenerPass(1);
                    }

                    // The datagrams of one wake form a batch: each goes to its connection's core as it arrives, and each connection that took
                    // one is sent, woken, and checked once when the batch ends. A batch ends when the queue looks empty or at MaxBatch datagrams.
                    // A receive that does not finish at once is kept and awaited at the top of the next pass, so no datagram waits behind a
                    // timer check, and what the cores staged is sent before that receive is posted.
                    touched.Clear();
                    Tracked? first = await AcceptReceivedAsync(buffer, received, cancellationToken).ConfigureAwait(false);
                    if (!backlog)
                    {
                        // Nothing was queued behind this datagram, so the batch is this one connection. Send before the next receive is posted.
                        if (first is not null)
                        {
                            await CompleteAsync(first).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        NoteTouched(touched, first);
                    }

                    int taken = 1;
                    while (taken < MaxBatch && !cancellationToken.IsCancellationRequested)
                    {
                        if (backlog)
                        {
#if QUIC_TRACE
                            QuicTrace.Record(QuicTrace.TraceKind.RecvBatchBegin, LocalEndPoint.Port, 0);
#endif
                            int queued = _transport.ReceiveQueued(MaxBatch - taken);
#if QUIC_TRACE
                            QuicTrace.Record(QuicTrace.TraceKind.RecvBatchEnd, LocalEndPoint.Port, queued);
#endif
                            if (queued > 0)
                            {
                                if (QuicPathCounters.Enabled)
                                {
                                    QuicPathCounters.ListenerDrained(queued);
                                }

                                try
                                {
                                    for (int i = 0; i < queued; i++)
                                    {
                                        NoteTouched(touched, await AcceptDatagramAsync(_transport.QueuedDatagram(i), _transport.QueuedRemote(i), cancellationToken).ConfigureAwait(false));
                                    }
                                }
                                finally
                                {
                                    _transport.ReleaseQueued();
                                }

                                taken += queued;
                                continue;
                            }

                            backlog = false;
                        }

                        await CompleteBatchAsync(touched).ConfigureAwait(false);
                        ValueTask<UdpReceived> more = _transport.ReceiveAsync(buffer.AsMemory(0, 65536), wait.Token);
                        if (!more.IsCompleted)
                        {
                            carried = more;
                            hasCarried = true;
                            break;
                        }

                        backlog = true;
                        UdpReceived again = await more.ConfigureAwait(false);
                        if (QuicPathCounters.Enabled)
                        {
                            QuicPathCounters.ListenerDrained(1);
                        }

                        NoteTouched(touched, await AcceptReceivedAsync(buffer, again, cancellationToken).ConfigureAwait(false));
                        taken++;
                    }

                    await CompleteBatchAsync(touched).ConfigureAwait(false);
#if QUIC_TRACE
                    QuicTrace.Record(QuicTrace.TraceKind.RecvPassEnd, LocalEndPoint.Port, taken);
#endif
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await OnTimeoutAsync(TimeProvider.System.GetUtcNow()).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // An unreachable peer is reported on the next receive. The listener stays up.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            // A kept receive still owns the buffer, so that buffer is left to the collector instead of going back to the pool.
            if (!hasCarried)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    // The longest one blocking wait lasts. A dispose also ends it, and this bounds the delay on a platform where closing the socket does not.
    private const int MaxBlockMilliseconds = 50;

    // Consecutive passes where the socket reported readable and the batch read returned nothing, before the async loop takes over.
    private const int MaxEmptyReads = 4;

    private readonly TaskCompletionSource _threadDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task StartThread()
    {
        SpawnThread();
        return _threadDone.Task;
    }

    private void SpawnThread()
    {
        new Thread(RunThread) { IsBackground = true, Name = "Titanium.Quic.Listener" }.Start();
    }

    // The receive loop of the offload path (Linux, IPv4, batch read accepted): one dedicated thread blocks in a wait on the socket, takes what is
    // queued with the batch read, and runs the pass (accept, wake, send) on that same thread. The batch is held while it arrives: the thread reads
    // again without blocking until the queue looks empty or MaxBatch datagrams are in, and only then wakes the readers and sends, so a thread that
    // wakes sooner than a pool thread does not split a flight into more and smaller passes. The async loop is untouched and stays the receive
    // path everywhere else (offload off, Windows, IPv6, injected). Nothing here waits on a task: a step that does not finish synchronously (a
    // certificate callback, a send that would block) hands the rest of the pass to a continuation, this thread ends, and the continuation
    // starts the next thread, so exactly one reader of the socket exists at any time.
    private void RunThread()
    {
        CancellationToken cancellationToken = _stop.Token;
        var transport = (UdpSocketTransport)_transport;
        var touched = new List<Tracked>(4);
        int immediate = 0;
        int empty = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                DateTimeOffset now = TimeProvider.System.GetUtcNow();
                TimeSpan waitFor = NextDelay(now);
                int blockFor = MaxBlockMilliseconds;
                bool timerArmed = false;
                if (waitFor <= TimeSpan.Zero)
                {
                    if (immediate < QuicConnectionSession.MaxImmediateTimeouts)
                    {
                        // Each session moves its next deadline past now, so the next pass reads a future one.
                        immediate++;
                        Task timeout = OnTimeoutAsync(now);
                        if (!timeout.IsCompleted)
                        {
                            _ = ResumeAsync(timeout, toAsyncLoop: false);
                            return;
                        }

                        timeout.GetAwaiter().GetResult();
                        continue;
                    }

                    // A deadline that never advances would spin here. A datagram still ends this wait.
                    blockFor = (int)QuicConnectionSession.StuckTimerRetry.TotalMilliseconds;
                    timerArmed = true;
                }
                else if (waitFor < TimeSpan.MaxValue)
                {
                    immediate = 0;
                    double milliseconds = Math.Ceiling(waitFor.TotalMilliseconds);
                    if (milliseconds <= MaxBlockMilliseconds)
                    {
                        blockFor = Math.Max(1, (int)milliseconds);
                        timerArmed = true;
                    }
                }

                bool readable;
                try
                {
                    readable = transport.HeldDatagrams || transport.WaitReadable(blockFor);
                }
                catch (SocketException)
                {
                    continue;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (!readable)
                {
                    if (timerArmed)
                    {
                        Task timeout = OnTimeoutAsync(TimeProvider.System.GetUtcNow());
                        if (!timeout.IsCompleted)
                        {
                            _ = ResumeAsync(timeout, toAsyncLoop: false);
                            return;
                        }

                        timeout.GetAwaiter().GetResult();
                    }

                    continue;
                }

                touched.Clear();
                ValueTask<int> pass = ReadBatchAsync(touched, cancellationToken);
                if (!pass.IsCompleted)
                {
                    _ = ResumeAsync(pass.AsTask(), toAsyncLoop: false);
                    return;
                }

                if (pass.GetAwaiter().GetResult() == 0)
                {
                    // The socket said readable and gave nothing, for example an error report. A few of those are skipped, and a socket that keeps
                    // saying it goes to the async loop, so this thread never spins on it.
                    if (++empty >= MaxEmptyReads)
                    {
                        _ = ResumeAsync(Task.CompletedTask, toAsyncLoop: true);
                        return;
                    }
                }
                else
                {
                    empty = 0;
                    immediate = 0;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
        catch (Exception exception)
        {
            _threadDone.TrySetException(exception);
            return;
        }

        _threadDone.TrySetResult();
    }

    // One wake: the datagrams that are queued, each to its connection as it arrives, then one read again without waiting, until the queue looks
    // empty or MaxBatch datagrams are in. Then every connection touched is woken, sent, and checked once. Returns the datagrams taken.
    private async ValueTask<int> ReadBatchAsync(List<Tracked> touched, CancellationToken cancellationToken)
    {
        int taken = 0;
        while (taken < MaxBatch && !cancellationToken.IsCancellationRequested)
        {
#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.RecvBatchBegin, LocalEndPoint.Port, 0);
#endif
            int queued;
            try
            {
                queued = _transport.ReceiveQueued(MaxBatch - taken);
            }
            catch (SocketException)
            {
                break;
            }

#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.RecvBatchEnd, LocalEndPoint.Port, queued);
#endif
            if (queued == 0)
            {
                break;
            }

            if (taken == 0)
            {
#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.RecvWake, LocalEndPoint.Port, 1);
#endif
                if (QuicPathCounters.Enabled)
                {
                    QuicPathCounters.ListenerPass(1);
                    QuicPathCounters.ListenerDrained(queued - 1);
                }
            }
            else if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ListenerDrained(queued);
            }

            try
            {
                for (int i = 0; i < queued; i++)
                {
                    NoteTouched(touched, await AcceptDatagramAsync(_transport.QueuedDatagram(i), _transport.QueuedRemote(i), cancellationToken).ConfigureAwait(false));
                }
            }
            finally
            {
                _transport.ReleaseQueued();
            }

            taken += queued;
        }

        await CompleteBatchAsync(touched).ConfigureAwait(false);
#if QUIC_TRACE
        if (taken > 0)
        {
            QuicTrace.Record(QuicTrace.TraceKind.RecvPassEnd, LocalEndPoint.Port, taken);
        }
#endif
        return taken;
    }

    // Finishes a step the thread could not finish synchronously, then goes on reading: on a new thread, or on the async loop.
    private async Task ResumeAsync(Task pending, bool toAsyncLoop)
    {
        CancellationToken cancellationToken = _stop.Token;
        try
        {
            await pending.ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                if (toAsyncLoop)
                {
                    await RunAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    SpawnThread();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
            if (!cancellationToken.IsCancellationRequested && !toAsyncLoop)
            {
                SpawnThread();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            if (!toAsyncLoop)
            {
                SpawnThread();
                return;
            }
        }
        catch (Exception exception)
        {
            _threadDone.TrySetException(exception);
            return;
        }

        _threadDone.TrySetResult();
    }

    // The datagram is read straight from the pooled receive buffer. The loop posts its next receive into that buffer only after this
    // call has returned its synchronous part, and nothing below keeps the span: the cores copy what they retain.
    private ValueTask<Tracked?> AcceptReceivedAsync(byte[] buffer, UdpReceived received, CancellationToken cancellationToken)
    {
        return AcceptDatagramAsync(buffer.AsSpan(0, received.Count), received.Remote, cancellationToken);
    }

    private static void NoteTouched(List<Tracked> touched, Tracked? tracked)
    {
        if (tracked is not null && !touched.Contains(tracked))
        {
            touched.Add(tracked);
        }
    }

    private Task CompleteBatchAsync(List<Tracked> touched)
    {
        if (touched.Count == 0)
        {
            return Task.CompletedTask;
        }

        return CompleteBatchSlowAsync(touched);
    }

    private async Task CompleteBatchSlowAsync(List<Tracked> touched)
    {
        for (int i = 0; i < touched.Count; i++)
        {
            await CompleteAsync(touched[i]).ConfigureAwait(false);
        }

        touched.Clear();
    }

    private async Task OnDatagramAsync(byte[] datagram, IPEndPoint remote, CancellationToken cancellationToken)
    {
        Tracked? tracked = await AcceptDatagramAsync(datagram, remote, cancellationToken).ConfigureAwait(false);
        if (tracked is not null)
        {
            await CompleteAsync(tracked).ConfigureAwait(false);
        }
    }

    // Routes one datagram to its connection by the connection ID and hands it to that connection's core, with the source address the
    // socket reported for this datagram. Nothing is sent and no reader is woken here, so a batch of datagrams can share one flush.
    // The datagram span is used only before this method returns. The one step that waits (the unknown-version reply, or the certificate
    // callback) runs in a helper that never sees the span, so the caller's buffer is free again as soon as the call returns.
    private ValueTask<Tracked?> AcceptDatagramAsync(ReadOnlySpan<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (!TryDestination(datagram, out ReadOnlySpan<byte> id, out Tracked? known, out bool initial))
        {
            byte[] reply = new byte[64];
            if (!QuicDatagramReader.TryVersionNegotiation(datagram, reply, out int written))
            {
                return new ValueTask<Tracked?>((Tracked?)null);
            }

            return ReplyToUnknownVersionAsync(reply, written, remote, cancellationToken);
        }

        // A short-header datagram was matched to its connection by the scan in TryDestination, so it needs no key. A long-header
        // datagram is looked up by its hex ID built in a stack buffer and used as a span key, so no string is allocated per datagram.
        Tracked? tracked = known;
        bool created = false;
        if (tracked is null)
        {
            Span<char> hex = id.Length <= 128 ? stackalloc char[id.Length * 2] : new char[id.Length * 2];
            Convert.TryToHexString(id, hex, out int hexLength);
            lock (_gate)
            {
                if (!_connections.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(hex[..hexLength], out tracked) && initial)
                {
                    tracked = StartServer(id.ToArray(), remote);
                    _connections.Add(Convert.ToHexString(id), tracked);
                    created = true;
                }
            }
        }

        if (tracked is null)
        {
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (tracked.Session.IsDisposed)
        {
            // The owner disposed this connection. A late datagram for it is dropped, and it must
            // not reach a core whose keys are gone, or the exception ends the receive loop.
            Forget(Convert.ToHexString(tracked.LocalId), tracked);
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (created)
        {
            tracked.Session.SetRemote(remote);
        }

        PathInfo path = tracked.Session.CurrentPath();
        tracked.Session.Handle(datagram, path, TimeProvider.System.GetUtcNow(), holdAcknowledgement: true);
        if (tracked.Session.TakePendingHello(out string serverName))
        {
            return AcceptHelloAsync(tracked, serverName, cancellationToken);
        }

        return new ValueTask<Tracked?>(tracked);
    }

    private async ValueTask<Tracked?> AcceptHelloAsync(Tracked tracked, string serverName, CancellationToken cancellationToken)
    {
        await FinishHelloAsync(tracked, serverName, cancellationToken).ConfigureAwait(false);
        return tracked;
    }

    // The part of a datagram's work that waits for the end of a batch: send what the core staged, wake the readers once, and check the
    // handshake deadline.
    private async Task CompleteAsync(Tracked tracked)
    {
        tracked.Session.ReleaseAcknowledgement();
        await tracked.Session.FlushAsync().ConfigureAwait(false);
        tracked.Session.NotifyStreams();
        if (Expire(tracked))
        {
            await tracked.Session.FlushAsync().ConfigureAwait(false);
            return;
        }

        Publish(tracked);
    }

    private Tracked StartServer(byte[] localId, IPEndPoint remote)
    {
        var core = new QuicConnectionCore();
        core.StartServer(localId, null, QuicConnectionSession.Parameters(client: false, localId));
        var session = new QuicConnectionSession(core, _transport, LocalEndPoint, remote, ownsTransport: false);
        return new Tracked(session, new ManagedQuicConnection(session), localId, TimeProvider.System.GetUtcNow() + _handshakeTimeout);
    }

    private async Task FinishHelloAsync(Tracked tracked, string serverName, CancellationToken cancellationToken)
    {
        ManagedQuicServerConnectionOptions chosen;
        try
        {
            chosen = await _callback(tracked.Connection, new SslClientHelloInfo(serverName, SslProtocols.Tls13), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            tracked.Session.Close(0);
            await tracked.Session.FlushAsync().ConfigureAwait(false);
            Fail(tracked, new QuicException(QuicError.CallbackError, null, exception.Message));
            return;
        }

        try
        {
            QuicConnectionSession.RejectFips(chosen.AllowManagedStackUnderFips);
            X509Certificate2 certificate = Certificate(chosen);
            if (!tracked.Session.CompleteHello(certificate, QuicConnectionSession.ProtocolNames(chosen.ServerAuthenticationOptions?.ApplicationProtocols)))
            {
                Fail(tracked, new QuicException(QuicError.ConnectionAborted, null, "The handshake did not continue."));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Fail(tracked, exception as QuicException ?? new QuicException(QuicError.CallbackError, null, exception.Message));
        }
    }

    private async Task OnTimeoutAsync(DateTimeOffset now)
    {
        Tracked[] tracked;
        lock (_gate)
        {
            tracked = new Tracked[_connections.Count];
            _connections.Values.CopyTo(tracked, 0);
        }

        for (int i = 0; i < tracked.Length; i++)
        {
            if (tracked[i].Session.IsDisposed)
            {
                Forget(Convert.ToHexString(tracked[i].LocalId), tracked[i]);
                continue;
            }

            tracked[i].Session.Timeout(now);
            await tracked[i].Session.FlushAsync().ConfigureAwait(false);
            tracked[i].Session.NotifyStreams();
            if (Expire(tracked[i]))
            {
                await tracked[i].Session.FlushAsync().ConfigureAwait(false);
            }
            else
            {
                Publish(tracked[i]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Forget(string key, Tracked tracked)
    {
        lock (_gate)
        {
            if (_connections.TryGetValue(key, out Tracked? current) && ReferenceEquals(current, tracked))
            {
                _connections.Remove(key);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private TimeSpan NextDelay(DateTimeOffset now)
    {
        TimeSpan waitFor = TimeSpan.MaxValue;
        lock (_gate)
        {
            foreach (Tracked tracked in _connections.Values)
            {
                if (tracked.Session.NextTimeout() is not DateTimeOffset due)
                {
                    continue;
                }

                TimeSpan delay = due - now;
                if (delay < waitFor)
                {
                    waitFor = delay;
                }
            }
        }

        return waitFor;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Expire(Tracked tracked)
    {
        if (tracked.Published || tracked.Connection.HandshakeCompleted || TimeProvider.System.GetUtcNow() <= tracked.Deadline)
        {
            return false;
        }

        tracked.Session.Close(0);
        Fail(tracked, new QuicException(QuicError.ConnectionTimeout, null, "The handshake timed out."));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Publish(Tracked tracked)
    {
        if (!tracked.Connection.HandshakeCompleted || tracked.Published)
        {
            if (tracked.Session.Handshake.IsFaulted && !tracked.Published)
            {
                tracked.Published = true;
                Exception error = tracked.Session.Handshake.Exception?.InnerException
                    ?? new QuicException(QuicError.ConnectionAborted, null, "The handshake failed.");
                Fail(tracked, error);
            }

            return;
        }

        tracked.Published = true;
        TaskCompletionSource<ManagedQuicConnection>? waiter = null;
        lock (_gate)
        {
            if (_waiters.Count > 0)
            {
                waiter = _waiters.Dequeue();
            }
            else
            {
                _ready.Enqueue(tracked.Connection);
            }
        }

        waiter?.TrySetResult(tracked.Connection);
    }

    private void Fail(Tracked tracked, Exception error)
    {
        tracked.Published = true;
        TaskCompletionSource<ManagedQuicConnection>? waiter;
        lock (_gate)
        {
            waiter = _waiters.Count > 0 ? _waiters.Dequeue() : null;
        }

        waiter?.TrySetException(error);
    }

    private static X509Certificate2 Certificate(ManagedQuicServerConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        X509Certificate? certificate = options.ServerAuthenticationOptions?.ServerCertificate
            ?? options.ServerAuthenticationOptions?.ServerCertificateContext?.TargetCertificate;
        if (certificate is not X509Certificate2 concrete)
        {
            throw new QuicException(QuicError.CallbackError, null, "The server certificate is missing.");
        }

        return concrete;
    }

    private async ValueTask<Tracked?> ReplyToUnknownVersionAsync(byte[] reply, int written, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await _transport.SendAsync(reply.AsMemory(0, written), remote, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryDestination(ReadOnlySpan<byte> datagram, out ReadOnlySpan<byte> id, out Tracked? known, out bool initial)
    {
        id = default;
        known = null;
        initial = false;
        if (datagram.IsEmpty)
        {
            return false;
        }

        if ((datagram[0] & 0x80) == 0)
        {
            Tracked? match = null;
            lock (_gate)
            {
                foreach (Tracked tracked in _connections.Values)
                {
                    if (datagram.Length > 1 + tracked.LocalId.Length
                        && datagram.Slice(1, tracked.LocalId.Length).SequenceEqual(tracked.LocalId)
                        && (match is null || tracked.LocalId.Length > match.LocalId.Length))
                    {
                        match = tracked;
                    }
                }
            }

            if (match is null)
            {
                return false;
            }

            id = match.LocalId;
            known = match;
            return true;
        }

        if (!QuicDatagramReader.TryParse(datagram, 0, out QuicPacket packet)
            || packet.DestinationConnectionId.IsEmpty)
        {
            return false;
        }

        id = packet.DestinationConnectionId;
        initial = packet.Kind == QuicPacketKind.Initial;
        return true;
    }

    private sealed class Tracked
    {
        internal Tracked(QuicConnectionSession session, ManagedQuicConnection connection, byte[] localId, DateTimeOffset deadline)
        {
            Session = session;
            Connection = connection;
            LocalId = localId;
            Deadline = deadline;
        }

        internal byte[] LocalId { get; }

        internal DateTimeOffset Deadline { get; }

        internal QuicConnectionSession Session { get; }

        internal ManagedQuicConnection Connection { get; }

        internal bool Published { get; set; }
    }

    private sealed class CallbackTransport : IUdpPacketTransport
    {
        private readonly Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> _send;

        internal CallbackTransport(IPEndPoint local, Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send, int maximumDatagramSize)
        {
            LocalEndpoint = local;
            _send = send;
            MaximumDatagramSize = maximumDatagramSize;
        }

        public IPEndPoint LocalEndpoint { get; }

        public int MaximumDatagramSize { get; }

        public bool DatagramPending => false;

        public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            if (datagram.Length > MaximumDatagramSize)
            {
                throw new ArgumentOutOfRangeException(nameof(datagram));
            }

            await _send(datagram, destination, cancellationToken).ConfigureAwait(false);
            return datagram.Length;
        }

        public async ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            int bytes = 0;
            for (int i = 0; i < datagrams.Length; i++)
            {
                bytes += await SendAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
            }

            return bytes;
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An injected listener does not read a socket.");

        public void Dispose()
        {
        }
    }
}
