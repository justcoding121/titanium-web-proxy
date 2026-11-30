#pragma warning disable CA1416 // QuicException is the BCL error type. This library does not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>One connection, its socket sends, and the single wait that drives loss and idle.</summary>
internal sealed class QuicConnectionSession : IDisposable
{
    internal const int ConnectionIdLength = 8;

    private readonly object _gate = new();

    private readonly QuicConnectionCore _core;

    private readonly IUdpPacketTransport _transport;

    private readonly bool _ownsTransport;

    private readonly CancellationTokenSource _stop = new();

    private readonly TaskCompletionSource<bool> _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly List<ManagedQuicStream> _streams = [];

    private Task? _loop;

    private bool _disposed;

    // Set under the gate by every call that can move a deadline. A receive loop reads the cached deadline without the
    // gate, and takes the gate to refresh it only for a session that changed.
    private volatile bool _timerDirty = true;

    private long _dueTicks = QuicReceiveWait.NoDeadline;

    internal QuicConnectionSession(QuicConnectionCore core, IUdpPacketTransport transport, IPEndPoint local, IPEndPoint remote, bool ownsTransport)
    {
        _core = core;
        _transport = transport;
        LocalEndPoint = local;
        RemoteEndPoint = remote;
        _ownsTransport = ownsTransport;
    }

    internal IPEndPoint LocalEndPoint { get; }

    internal IPEndPoint RemoteEndPoint { get; private set; }

    internal Task Handshake => _handshake.Task;

    internal bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _core.IsClosed;
            }
        }
    }

    /// <summary>Describes the connection close state for test diagnostics.</summary>
    internal string CloseDiagnostics()
    {
        lock (_gate)
        {
            return "closed=" + _core.IsClosed
                + " error=0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
                + " statelessReset=" + _core.ClosedByStatelessReset
                + " detail=" + _core.HandshakeCloseDetail();
        }
    }

    internal void StartClientLoop() => _loop = RunClientAsync(_stop.Token);

    internal void SetRemote(IPEndPoint remote) => RemoteEndPoint = remote;

    /// <summary>True once the owner disposed this session. A listener drops such a session instead of driving it.</summary>
    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Handle(ReadOnlySpan<byte> datagram, in PathInfo path, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _core.HandleDatagram(now, datagram, path);
            _timerDirty = true;
            ObserveHandshake();
        }
    }

    /// <summary>Raises the flow-control window after the application read. Returns true when credit was staged and needs a flush.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool ExtendReadWindow(ulong streamId, int consumed)
    {
        lock (_gate)
        {
            if (!_core.TryExtendReadWindow(streamId, consumed, out ulong streamLimit, out ulong connectionLimit))
            {
                return false;
            }

            _core.GrantStreamCredit(streamId, streamLimit, connectionLimit);
            _timerDirty = true;
            return true;
        }
    }

    internal bool TakePendingHello(out string serverName)
    {
        lock (_gate)
        {
            serverName = _core.PendingServerName;
            return _core.PendingHello;
        }
    }

    internal bool CompleteHello(X509Certificate2 certificate, string[]? applicationProtocols = null)
    {
        lock (_gate)
        {
            bool completed = _core.CompleteHello(certificate, applicationProtocols);
            _timerDirty = true;
            ObserveHandshake();
            return completed;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Timeout(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_core.NextTimeout() is DateTimeOffset due && due <= now)
            {
                _core.HandleTimeout(now);
                ObserveHandshake();
            }

            _timerDirty = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal DateTimeOffset? NextTimeout()
    {
        lock (_gate)
        {
            return _disposed ? null : _core.NextTimeout();
        }
    }

    /// <summary>
    /// The earliest deadline as UTC ticks, or <see cref="QuicReceiveWait.NoDeadline"/>. A session that no call has touched
    /// since the last read answers from a cache, without taking the gate.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal long NextDueTicks()
    {
        if (!_timerDirty)
        {
            return Volatile.Read(ref _dueTicks);
        }

        lock (_gate)
        {
            _timerDirty = false;
            DateTimeOffset? due = _disposed ? null : _core.NextTimeout();
            long ticks = due is DateTimeOffset value ? value.UtcTicks : QuicReceiveWait.NoDeadline;
            Volatile.Write(ref _dueTicks, ticks);
            return ticks;
        }
    }

    internal void Close(long errorCode)
    {
        lock (_gate)
        {
            _core.Close(errorCode < 0 ? 0 : (ulong)errorCode);
            _timerDirty = true;
        }
    }

    internal int CopyReceived(int offset, Span<byte> destination)
    {
        lock (_gate)
        {
            byte[] all = _core.ReceivedStream;
            if (offset >= all.Length || destination.IsEmpty)
            {
                return 0;
            }

            int count = Math.Min(destination.Length, all.Length - offset);
            all.AsSpan(offset, count).CopyTo(destination);
            return count;
        }
    }

    internal bool TryOpenLocal(QuicStreamType type, out long id)
    {
        lock (_gate)
        {
            if (_core.TryAllocateLocal(type == QuicStreamType.Unidirectional, out ulong allocated))
            {
                id = (long)allocated;
                return true;
            }
        }

        id = 0;
        return false;
    }

    internal bool TryAcceptRemote(QuicStreamType type, out long id)
    {
        lock (_gate)
        {
            if (_core.TryAllocateRemote(type == QuicStreamType.Unidirectional, out ulong allocated))
            {
                id = (long)allocated;
                return true;
            }
        }

        id = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyDelivered(ulong streamId, int offset, Span<byte> destination)
    {
        lock (_gate)
        {
            return _core.CopyDelivered(streamId, offset, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool IsStreamReadClosed(ulong streamId, int offset)
    {
        lock (_gate)
        {
            return _core.IsStreamReadClosed(streamId, offset);
        }
    }

    internal void Ping()
    {
        lock (_gate)
        {
            _core.SendKeepAlive();
            _timerDirty = true;
        }
    }

    internal void Finish(ulong streamId)
    {
        lock (_gate)
        {
            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            _core.FinishStream(streamId);
            _timerDirty = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Send(ulong streamId, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_core.IsClosed)
            {
                string why = _core.ClosedByStatelessReset
                    ? "a stateless reset"
                    : "error 0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
                throw new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed with " + why + ".");
            }

            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            _timerDirty = true;
            int queued = _core.SendStream(streamId, data);
            if (queued != data.Length && !_core.StreamSendBlocked)
            {
                throw new QuicException(QuicError.InternalError, null, "The stream did not accept the write.");
            }
        }
    }

    // A flush with nothing queued is the common case after a datagram. The first drain runs here, so that case never
    // builds an async state machine, and the state machine only starts once there is a datagram to send.
    internal ValueTask FlushAsync()
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DrainBufferBytes);
        ReadOnlyMemory<byte>[] slices = ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(DrainSlices);
        int count;
        bool more;
        try
        {
            count = Drain(buffer, slices, out more);
        }
        catch
        {
            ReturnDrainBuffers(buffer, slices);
            throw;
        }

        if (count == 0)
        {
            ReturnDrainBuffers(buffer, slices);
            return default;
        }

        return FlushQueuedAsync(buffer, slices, count, more);
    }

    private async ValueTask FlushQueuedAsync(byte[] buffer, ReadOnlyMemory<byte>[] slices, int count, bool more)
    {
        try
        {
            while (true)
            {
                if (count == 1)
                {
                    await _transport.SendAsync(slices[0], RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                }
                else
                {
                    await _transport.SendBatchAsync(slices.AsMemory(0, count), RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                }

                if (!more)
                {
                    return;
                }

                count = Drain(buffer, slices, out more);
                if (count == 0)
                {
                    return;
                }
            }
        }
        finally
        {
            ReturnDrainBuffers(buffer, slices);
        }
    }

    private static void ReturnDrainBuffers(byte[] buffer, ReadOnlyMemory<byte>[] slices)
    {
        // Datagrams are ciphertext. The slices hold references to the buffer, so they are cleared for the collector.
        ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(slices, clearArray: true);
        ArrayPool<byte>.Shared.Return(buffer);
    }

    internal void AddStream(ManagedQuicStream stream)
    {
        lock (_gate)
        {
            _streams.Add(stream);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void NotifyStreams()
    {
        ManagedQuicStream[] streams;
        lock (_gate)
        {
            streams = _streams.ToArray();
        }

        for (int i = 0; i < streams.Length; i++)
        {
            streams[i].Notify();
        }
    }

    internal void SignalClosedHandshake()
    {
        if (_core.IsClosed && !_core.HandshakeComplete)
        {
            _handshake.TrySetException(new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed before the handshake completed (" + _core.HandshakeCloseDetail() + ")."));
        }
    }

    public void Dispose()
    {
        // The flag and the core change together under the gate. A listener that still tracks this
        // session sees the flag instead of driving a core whose keys are gone.
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timerDirty = true;
        }

        _stop.Cancel();
        DisposeTransport();
        lock (_gate)
        {
            _core.Dispose();
        }

        _stop.Dispose();
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        DisposeTransport();
        if (_loop is not null)
        {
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
            catch (SocketException)
            {
            }
        }
    }

    private bool _transportDisposed;

    private void DisposeTransport()
    {
        if (_ownsTransport && !_transportDisposed)
        {
            _transportDisposed = true;
            _transport.Dispose();
        }
    }

    // Timers that are all due at once are handled in one pass. More back-to-back passes than this mean a stuck deadline.
    internal const int MaxImmediateTimeouts = 16;

    internal static readonly TimeSpan StuckTimerRetry = TimeSpan.FromMilliseconds(1);

    private const int DrainBufferBytes = 65536;

    private const int DrainSlices = 64;

    // A datagram never exceeds the transport maximum, which is below this. A batch stops here and the next round continues.
    private const int DrainRoom = 2048;

    /// <summary>Polls datagrams into one buffer and records one slice per datagram. <paramref name="more"/> is true when the batch stopped for space.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int Drain(byte[] buffer, ReadOnlyMemory<byte>[] slices, out bool more)
    {
        more = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }

            _timerDirty = true;

            int count = 0;
            int offset = 0;
            while (true)
            {
                if (count == slices.Length || buffer.Length - offset < DrainRoom)
                {
                    more = true;
                    break;
                }

                int written = _core.PollTransmit(TimeProvider.System.GetUtcNow(), buffer.AsSpan(offset), out _);
                if (written <= 0)
                {
                    break;
                }

                slices[count++] = buffer.AsMemory(offset, written);
                offset += written;
            }

            return count;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ObserveHandshake()
    {
        if (_core.HandshakeComplete)
        {
            _handshake.TrySetResult(true);
        }
        else if (_core.IsClosed)
        {
            _handshake.TrySetException(new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed before the handshake completed (" + _core.HandshakeCloseDetail() + ")."));
        }
    }

    private async Task RunClientAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var wait = new QuicReceiveWait(cancellationToken);
        int immediate = 0;
        try
        {
            await FlushAsync().ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                NotifyStreams();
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
                        else if (immediate < MaxImmediateTimeouts)
                        {
                            // The core moves its next deadline past now, so the next pass reads a future one.
                            immediate++;
                            Timeout(now);
                            await FlushAsync().ConfigureAwait(false);
                            continue;
                        }
                        else
                        {
                            // A deadline that never advances would spin here. A datagram still wakes this wait.
                            dueTicks = now.UtcTicks + StuckTimerRetry.Ticks;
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
                        QuicPathCounters.ClientPass(1);
                    }

                    PathInfo path = PathOf(LocalEndPoint, RemoteEndPoint);
                    Handle(buffer.AsSpan(0, received.Count), path, arrived);
                    NotifyStreams();
                    await FlushAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Timeout(TimeProvider.System.GetUtcNow());
                    await FlushAsync().ConfigureAwait(false);
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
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
            SignalClosedHandshake();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static PathInfo PathOf(IPEndPoint local, IPEndPoint remote)
    {
        Span<byte> localBytes = stackalloc byte[16];
        Span<byte> remoteBytes = stackalloc byte[16];
        local.Address.TryWriteBytes(localBytes, out int localLength);
        remote.Address.TryWriteBytes(remoteBytes, out int remoteLength);
        return new PathInfo(localBytes[..localLength], local.Port, remoteBytes[..remoteLength], remote.Port);
    }

    internal long DefaultStreamErrorCode { get; set; }

    internal void Reset(ulong streamId, long errorCode, ulong finalSize)
    {
        lock (_gate)
        {
            _core.ResetStream(streamId, errorCode, finalSize);
            _timerDirty = true;
        }
    }

    internal static byte[] Parameters(bool client, byte[] localId, ulong maxStreamsBidi = 16, ulong maxStreamsUni = 16, ulong idleTimeoutMs = 0)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = localId,
            MaxIdleTimeout = idleTimeoutMs,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = maxStreamsBidi,
            InitialMaxStreamsUni = maxStreamsUni,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = localId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    internal static byte[] NewConnectionId()
    {
        byte[] id = new byte[ConnectionIdLength];
        RandomNumberGenerator.Fill(id);
        return id;
    }

    internal static string[]? ProtocolNames(IList<SslApplicationProtocol>? protocols)
    {
        if (protocols is null || protocols.Count == 0)
        {
            return null;
        }

        var names = new string[protocols.Count];
        for (int i = 0; i < protocols.Count; i++)
        {
            names[i] = protocols[i].ToString();
        }

        return names;
    }

    internal static void RejectFips(bool allow)
    {
        if (FipsEnvironment.IsEnabled() && !allow && !FipsEnvironment.OverrideIsSet())
        {
            throw new QuicException(
                QuicError.ConnectionRefused,
                null,
                "The managed QUIC stack is disabled while FIPS mode is on. Set AllowManagedStackUnderFips or TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1.");
        }
    }
}
