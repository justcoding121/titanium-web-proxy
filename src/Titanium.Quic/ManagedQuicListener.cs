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
    private readonly object _gate = new();

    private readonly IUdpPacketTransport _transport;

    private readonly ManagedQuicConnectionOptionsCallback _callback;

    private readonly TimeSpan _handshakeTimeout;

    private readonly CancellationTokenSource _stop = new();

    private readonly Dictionary<byte[], Tracked> _connections = new(QuicConnectionIdComparer.Instance);

    private readonly Dictionary<byte[], Tracked>.AlternateLookup<ReadOnlySpan<byte>> _lookup;

    // Copy-on-write views of _connections, rebuilt under the gate when a connection is added or removed. The receive
    // loop reads them without the gate. The lengths are the distinct local-ID lengths, longest first.
    private Tracked[] _snapshot = [];

    private int[] _idLengths = [];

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
        _lookup = _connections.GetAlternateLookup<ReadOnlySpan<byte>>();
        LocalEndPoint = transport.LocalEndpoint;
        _loop = injected ? Task.CompletedTask : RunAsync(_stop.Token);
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
        // The datagram is read before OnDatagramAsync first yields, so the caller may reuse the buffer once this task completes.
        try
        {
            return OnDatagramAsync(datagram, remote, TimeProvider.System.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception)
        {
            return ValueTask.FromException(exception);
        }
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
            RebuildViewsLocked();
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
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                long dueTicks = NextDueTicks();
                if (!wait.Covers(dueTicks))
                {
                    // The clock is read only when the timer has to change. A timer that is already armed for this
                    // deadline or an earlier one needs neither the clock nor a re-arm.
                    DateTimeOffset now = TimeProvider.System.GetUtcNow();
                    if (dueTicks != QuicReceiveWait.NoDeadline)
                    {
                        if (dueTicks - now.UtcTicks > 0)
                        {
                            immediate = 0;
                        }
                        else if (immediate < QuicConnectionSession.MaxImmediateTimeouts)
                        {
                            // Each session moves its next deadline past now, so the next pass reads a future one.
                            immediate++;
                            await OnTimeoutAsync(now).ConfigureAwait(false);
                            continue;
                        }
                        else
                        {
                            // A deadline that never advances would spin here. A datagram still wakes this wait.
                            dueTicks = now.UtcTicks + QuicConnectionSession.StuckTimerRetry.Ticks;
                        }
                    }

                    wait.Arm(dueTicks, now.UtcTicks);
                }

                try
                {
                    UdpReceived received = await _transport.ReceiveAsync(buffer.AsMemory(0, 65536), wait.Token).ConfigureAwait(false);
                    immediate = 0;
                    DateTimeOffset arrived = TimeProvider.System.GetUtcNow();
                    if (QuicPathCounters.Enabled)
                    {
                        QuicPathCounters.ListenerPass(1);
                    }

                    await OnDatagramAsync(buffer.AsMemory(0, received.Count), received.Remote, arrived, cancellationToken).ConfigureAwait(false);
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
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Routes and handles the datagram before the first yield, so the buffer is free for the next receive once this
    // returns a task. Nothing after the handle reads the datagram.
    private ValueTask OnDatagramAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!TryRoute(datagram.Span, remote, now, out Tracked? tracked, out bool created))
        {
            return new ValueTask(ReplyToUnknownVersionAsync(datagram, remote, cancellationToken));
        }

        if (tracked is null)
        {
            return default;
        }

        if (tracked.Session.IsDisposed)
        {
            // The owner disposed this connection. A late datagram for it is dropped, and it must
            // not reach a core whose keys are gone, or the exception ends the receive loop.
            Forget(tracked);
            return default;
        }

        if (created)
        {
            tracked.Session.SetRemote(remote);
        }

        PathInfo path = QuicConnectionSession.PathOf(LocalEndPoint, tracked.Session.RemoteEndPoint);
        tracked.Session.Handle(datagram.Span, path, now);
        return FinishDatagramAsync(tracked, cancellationToken);
    }

    private async ValueTask FinishDatagramAsync(Tracked tracked, CancellationToken cancellationToken)
    {
        if (tracked.Session.TakePendingHello(out string serverName))
        {
            await FinishHelloAsync(tracked, serverName, cancellationToken).ConfigureAwait(false);
        }

        await tracked.Session.FlushAsync().ConfigureAwait(false);
        tracked.Session.NotifyStreams();
        if (Expire(tracked))
        {
            await tracked.Session.FlushAsync().ConfigureAwait(false);
            return;
        }

        Publish(tracked);
    }

    private Tracked StartServer(byte[] localId, IPEndPoint remote, DateTimeOffset now)
    {
        var core = new QuicConnectionCore();
        core.StartServer(localId, null, QuicConnectionSession.Parameters(client: false, localId));
        var session = new QuicConnectionSession(core, _transport, LocalEndPoint, remote, ownsTransport: false);
        return new Tracked(session, new ManagedQuicConnection(session), localId, now + _handshakeTimeout);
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
        Tracked[] tracked = Volatile.Read(ref _snapshot);
        for (int i = 0; i < tracked.Length; i++)
        {
            if (tracked[i].Session.IsDisposed)
            {
                Forget(tracked[i]);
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
    private void Forget(Tracked tracked)
    {
        lock (_gate)
        {
            if (_connections.TryGetValue(tracked.LocalId, out Tracked? current) && ReferenceEquals(current, tracked))
            {
                _connections.Remove(tracked.LocalId);
                RebuildViewsLocked();
            }
        }
    }

    // Rebuilds the lock-free views after a connection was added or removed. The caller holds the gate.
    private void RebuildViewsLocked()
    {
        var snapshot = new Tracked[_connections.Count];
        _connections.Values.CopyTo(snapshot, 0);
        var lengths = new List<int>();
        for (int i = 0; i < snapshot.Length; i++)
        {
            int length = snapshot[i].LocalId.Length;
            if (!lengths.Contains(length))
            {
                lengths.Add(length);
            }
        }

        lengths.Sort(static (left, right) => right.CompareTo(left));
        Volatile.Write(ref _idLengths, lengths.ToArray());
        Volatile.Write(ref _snapshot, snapshot);
    }

    /// <summary>
    /// The earliest deadline of any connection, as UTC ticks. A connection that no call has touched since the last
    /// pass answers from its cache, so this takes no lock for it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long NextDueTicks()
    {
        Tracked[] tracked = Volatile.Read(ref _snapshot);
        long soonest = QuicReceiveWait.NoDeadline;
        for (int i = 0; i < tracked.Length; i++)
        {
            long due = tracked[i].Session.NextDueTicks();
            if (due < soonest)
            {
                soonest = due;
            }
        }

        return soonest;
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

    private async Task ReplyToUnknownVersionAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken)
    {
        byte[] reply = new byte[64];
        if (!QuicDatagramReader.TryVersionNegotiation(datagram.Span, reply, out int written))
        {
            return;
        }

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
    }

    /// <summary>
    /// Finds the connection a datagram belongs to by its destination connection ID, probing the table with a slice of
    /// the datagram so no key is built. An Initial for an unknown ID starts a connection.
    /// </summary>
    /// <returns><see langword="false"/> when the datagram has no usable destination ID. <paramref name="tracked"/> is <see langword="null"/> when it has one but names no connection.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryRoute(ReadOnlySpan<byte> datagram, IPEndPoint remote, DateTimeOffset now, out Tracked? tracked, out bool created)
    {
        tracked = null;
        created = false;
        if (datagram.IsEmpty)
        {
            return false;
        }

        if ((datagram[0] & 0x80) == 0)
        {
            // A short header does not carry the ID length, so each local-ID length in use is tried, longest first.
            int[] lengths = Volatile.Read(ref _idLengths);
            lock (_gate)
            {
                for (int i = 0; i < lengths.Length; i++)
                {
                    int length = lengths[i];
                    if (datagram.Length > 1 + length && _lookup.TryGetValue(datagram.Slice(1, length), out tracked))
                    {
                        return true;
                    }
                }
            }

            tracked = null;
            return false;
        }

        if (!QuicDatagramReader.TryParse(datagram, 0, out QuicPacket packet)
            || packet.DestinationConnectionId.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<byte> id = packet.DestinationConnectionId;
        lock (_gate)
        {
            if (_lookup.TryGetValue(id, out tracked) || packet.Kind != QuicPacketKind.Initial)
            {
                return true;
            }

            byte[] key = id.ToArray();
            tracked = StartServer(key, remote, now);
            _connections.Add(key, tracked);
            RebuildViewsLocked();
            created = true;
        }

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
