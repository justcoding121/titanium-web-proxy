#pragma warning disable CA1416 // Platform QUIC members are delegated only when that stream is present.
using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Web.Proxy.Network.Quic;

/// <summary>
///     One QUIC connection as HTTP/3 needs it: open a stream, accept the next peer stream, close.
///     The framing layer uses this and <see cref="Http3QuicStream" />. It does not see which stack
///     produced them.
/// </summary>
internal interface IHttp3QuicConnection
{
    IPEndPoint LocalEndPoint { get; }

    IPEndPoint RemoteEndPoint { get; }

    /// <summary>True when this connection advertised <c>max_datagram_frame_size</c> and can carry RFC 9221 datagrams.</summary>
    bool SupportsDatagrams { get; }

    /// <summary>The peer's <c>max_datagram_frame_size</c>. Zero means the peer did not enable QUIC datagrams.</summary>
    long PeerMaxDatagramFrameSize { get; }

    ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken);

    ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken);

    ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken);

    ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken);

    /// <summary>The one-thread loop that owns this connection, or null when the switch is off.</summary>
    object? OneThreadLoop { get; }
}

/// <summary>RFC 9221 frame size advertised by inbound managed QUIC listeners.</summary>
internal static class ManagedQuicDatagram
{
    internal const int MaxFrameSize = 65535;
}

/// <summary>
///     A bidirectional or unidirectional QUIC stream for HTTP/3 framing. Platform
///     <see cref="QuicStream" /> and <see cref="ManagedQuicStream" /> both sit behind this type.
/// </summary>
internal sealed class Http3QuicStream : Stream
{
    private const int PoolCapacity = 128;

    // Sharded so a rent and a return do not take one global lock that every stream on a connection waits on.
    private static readonly H3ShardedPool<Http3QuicStream> Pool =
        new(PoolCapacity, static () => new Http3QuicStream(fromPool: true));

    private readonly QuicStream? _platform;
    private readonly Stream? _sink;
    private readonly bool _sinkFlush;
    private readonly bool _sinkAtEnd;
    private readonly bool _disposeSink;
    private readonly bool _fromPool;
    private ManagedQuicStream? _managed;
    private byte[]? _unread;
    private int _unreadOffset;
    private int _unreadCount;
    private int _disposed;

    internal static int PooledForTest => Pool.Pooled;

    internal bool ResponseStarted;

    internal Http3QuicStream(QuicStream platform) => _platform = platform;

    internal Http3QuicStream(ManagedQuicStream managed) => _managed = managed;

    private Http3QuicStream(bool fromPool) => _fromPool = fromPool;

    /// <summary>Records framed writes without a QUIC connection. Used by the coalesced-response tests.</summary>
    internal Http3QuicStream(Stream sink, bool requiresExplicitFlush, bool atReadEnd = true, bool disposeSink = false)
    {
        _sink = sink;
        _sinkFlush = requiresExplicitFlush;
        _sinkAtEnd = atReadEnd;
        _disposeSink = disposeSink;
    }

    /// <summary>Rents a managed wrapper. <see cref="Dispose"/> and <see cref="DisposeAsync"/> return it at most once.</summary>
    internal static Http3QuicStream Rent(ManagedQuicStream stream)
    {
        // A wrapper beyond the pool's capacity is still created. The pool bounds reuse, not correctness, and refusing a
        // stream because a hundred and twenty-eight wrappers are already in flight would fail the request.
        Http3QuicStream wrapper = Pool.TryTake(out Http3QuicStream pooled)
            ? pooled
            : new Http3QuicStream(fromPool: true);
        wrapper.Arm(stream);
        return wrapper;
    }

    /// <summary>Rents two generations of one wrapper and disposes it twice. The test checks the pool.</summary>
    internal static void RecycleProbe()
    {
        using var transport = new UdpSocketTransport();
        var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var first = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        var wrapped = Rent(first);
        for (var pass = 0; pass < 3; pass++)
        {
            if (pass < 2)
            {
                wrapped.Dispose();
                continue;
            }

            wrapped.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        var second = new ManagedQuicStream(session, 4, QuicStreamType.Bidirectional);
        var again = Rent(second);
        if (!ReferenceEquals(wrapped, again))
            throw new InvalidOperationException("The managed stream wrapper was not reused.");
        again.Dispose();
        var third = new ManagedQuicStream(session, 8, QuicStreamType.Bidirectional);
        var direct = new Http3QuicStream(third);
        direct.Unread(ReadOnlySpan<byte>.Empty);
        _ = direct.IsAtReadEnd;
        direct.Dispose();
    }

    /// <summary>Test hook: the H3 relay sets InlineReadContinuation on the wrapper; the state machine reads the managed flag.</summary>
    internal static bool InlineContinuationForwardingProbe()
    {
        using var transport = new UdpSocketTransport();
        var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var managed = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        var wrapped = new Http3QuicStream(managed);
        wrapped.InlineReadContinuation = true;
        bool set = managed.InlineBulkReadContinuation;
        wrapped.InlineReadContinuation = false;
        bool cleared = !managed.InlineBulkReadContinuation;
        wrapped.Dispose();
        return set && cleared;
    }

    private void Arm(ManagedQuicStream stream)
    {
        ReleaseUnread();
        ResponseStarted = false;
        _managed = stream;
        Volatile.Write(ref _disposed, 0);
    }

    /// <summary>
    ///     Puts bytes a framing read pulled past one frame back in front of the next read.
    ///     The flat-path reader fills a buffer; a following DATA frame has to stay on the stream.
    /// </summary>
    internal void Unread(ReadOnlySpan<byte> tail)
    {
        if (tail.Length == 0)
            return;
        ReleaseUnread();
        var buffer = ArrayPool<byte>.Shared.Rent(tail.Length);
        tail.CopyTo(buffer);
        _unread = buffer;
        _unreadOffset = 0;
        _unreadCount = tail.Length;
    }

    private void ReleaseUnread()
    {
        var buffer = _unread;
        _unread = null;
        _unreadOffset = 0;
        _unreadCount = 0;
        if (buffer != null)
            ArrayPool<byte>.Shared.Return(buffer);
    }

    private void ReturnToPool()
    {
        ReleaseUnread();
        _managed = null;
        if (!_fromPool)
            return;
        Pool.Return(this);
    }

    internal long Id
    {
        get
        {
            if (_platform is not null) return _platform.Id;
            if (_managed is not null) return _managed.Id;
            return 0;
        }
    }

    /// <summary>True when the managed stream already observed end-of-stream and has no unread bytes.</summary>
    internal bool IsAtReadEnd =>
        _unreadCount == 0 && (_sink is not null ? _sinkAtEnd : _managed is not null && _managed.IsAtReadEnd());

    /// <summary>
    ///     When set, a bulk read on the managed stream publishes its continuation inline on the delivering thread.
    ///     The no-hook DATA relay opts in for its copy loop; other reads keep the asynchronous publish.
    /// </summary>
    internal bool InlineReadContinuation
    {
        get => _managed?.InlineBulkReadContinuation ?? false;
        set
        {
            if (_managed is not null)
            {
                _managed.InlineBulkReadContinuation = value;
            }
        }
    }

    /// <summary>
    ///     Test hook: true once <see cref="Dispose()" /> ran. Disposing a pooled wrapper also returns it
    ///     for reuse, so the order of this flag against the origin exchange pins stream ownership.
    /// </summary>
    internal bool IsDisposedForTest => Volatile.Read(ref _disposed) != 0;

    /// <summary>Platform QUIC still needs an explicit flush after a FIN write. The managed stack sends from the write.</summary>
    internal bool RequiresExplicitFlush => _sink is not null ? _sinkFlush : _platform is not null;

    internal QuicStreamType Type
    {
        get
        {
            if (_platform is not null) return _platform.Type;
            if (_managed is not null) return _managed.Type;
            return QuicStreamType.Bidirectional;
        }
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => _sink is not null || (_platform is not null ? _platform.CanWrite : _managed!.CanWrite);

    internal bool ClientResetObserved =>
        _managed is not null ? _managed.ClientResetObserved : !CanWrite;

    internal bool WriteStoppedByPeer =>
        _managed is not null ? _managed.PeerStoppedSending : _platform is not null && !_platform.CanWrite;

    internal int StreamSendPending => _managed?.StreamSendPending ?? 0;

    internal int StreamSendUnsent => _managed?.StreamSendUnsent ?? 0;

    /// <summary>The managed connection that owns this stream, or null on the platform stack.</summary>
    internal QuicConnectionSession? ManagedSession => _managed?.Session;

    internal void GetStreamSendBacklog(out int unsent, out int pending)
    {
        if (_managed is not null)
        {
            _managed.GetStreamSendBacklog(out unsent, out pending);
            return;
        }

        unsent = 0;
        pending = 0;
    }

    internal ValueTask WaitForSendRoomAsync() =>
        _managed is not null ? _managed.WaitForSendRoomAsync() : default;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal void Abort(QuicAbortDirection direction, long errorCode)
    {
        if (_sink is not null)
            return;
        if (_platform is not null)
            _platform.Abort(direction, errorCode);
        else
            _managed!.Abort(direction, errorCode);
    }

    internal void CompleteWrites()
    {
        if (_sink is not null)
            return;
        if (_platform is not null)
            _platform.CompleteWrites();
        else
            _managed!.CompleteWrites();
    }

    /// <summary>
    ///     Writes bytes from a buffer the caller filled outside the connection gate and hands that buffer to the managed
    ///     stream instead of copying it. The stream returns the buffer to <paramref name="returnBuffer"/> once the bytes
    ///     are acknowledged. Platform and sink streams copy and return the buffer immediately.
    /// </summary>
    internal ValueTask WriteOwnedAsync(byte[] buffer, int offset, int length, bool completeWrites, Action<byte[]> returnBuffer, CancellationToken cancellationToken)
    {
        if (length > 0)
            ResponseStarted = true;
        if (_managed is not null)
            return _managed.WriteOwnedAsync(buffer, offset, length, completeWrites, returnBuffer, cancellationToken);
        return WriteOwnedCopyAsync(buffer, offset, length, completeWrites, returnBuffer, cancellationToken);
    }

    private async ValueTask WriteOwnedCopyAsync(byte[] buffer, int offset, int length, bool completeWrites, Action<byte[]> returnBuffer, CancellationToken cancellationToken)
    {
        try
        {
            await WriteAsync(buffer.AsMemory(offset, length), completeWrites, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            returnBuffer(buffer);
        }
    }

    internal ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken)
    {
        if (!buffer.IsEmpty)
            ResponseStarted = true;
        if (!completeWrites)
            return WriteCore(buffer, cancellationToken);
        if (_sink is not null)
            return _sink.WriteAsync(buffer, cancellationToken);
        if (_platform is not null)
            return _platform.WriteAsync(buffer, completeWrites: true, cancellationToken);

        // Payload and FIN in one STREAM frame in one packet. The two-call form this replaces (write, then complete) sealed a
        // data packet and then a zero-length FIN-only packet for every request and every response.
        return _managed!.WriteCore(buffer, completeWrites: true, cancellationToken);
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_sink is not null)
            return _sinkFlush ? _sink.FlushAsync(cancellationToken) : Task.CompletedTask;
        if (_platform is not null)
            return _platform.FlushAsync(cancellationToken);
        // A managed write can sit in the connection buffer until something sends it. The platform
        // stream's Flush does that send; skipping it here left an open tunnel's DATA unsent.
        return _managed!.FlushBufferedAsync(cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use ReadAsync.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use WriteAsync.");

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ReadCore(buffer, cancellationToken);

    /// <summary>Direct read that stays off the <see cref="Stream"/> dispatch stub.</summary>
    internal ValueTask<int> ReadCore(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_unreadCount > 0)
        {
            var take = Math.Min(buffer.Length, _unreadCount);
            _unread.AsSpan(_unreadOffset, take).CopyTo(buffer.Span);
            _unreadOffset += take;
            _unreadCount -= take;
            if (_unreadCount == 0)
                ReleaseUnread();
            return new ValueTask<int>(take);
        }

        if (_sink is not null)
            return _sink.ReadAsync(buffer, cancellationToken);
        if (_platform is not null)
            return _platform.ReadAsync(buffer, cancellationToken);
        return _managed!.ReadCore(buffer, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        WriteCore(buffer, cancellationToken);

    /// <summary>Direct write that stays off the <see cref="Stream"/> dispatch stub.</summary>
    internal ValueTask WriteCore(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!buffer.IsEmpty)
            ResponseStarted = true;
        if (_sink is not null)
            return _sink.WriteAsync(buffer, cancellationToken);
        if (_platform is not null)
            return _platform.WriteAsync(buffer, cancellationToken);
        return _managed!.WriteCore(buffer, completeWrites: false, cancellationToken);
    }

    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return default;
        ReleaseUnread();
        if (_sink is not null)
            return _disposeSink ? _sink.DisposeAsync() : default;
        if (_platform is not null)
            return _platform.DisposeAsync();
        var managed = _managed;
        _managed = null;
        managed?.Dispose();
        ReturnToPool();
        return default;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ReleaseUnread();
            if (_sink is not null)
            {
                if (_disposeSink)
                    _sink.Dispose();
                base.Dispose(disposing);
                return;
            }

            if (_platform is not null)
                _platform.Dispose();
            else
            {
                var managed = _managed;
                _managed = null;
                managed?.Dispose();
                ReturnToPool();
            }
        }

        base.Dispose(disposing);
    }
}

/// <summary><see cref="System.Net.Quic.QuicConnection" /> behind <see cref="IHttp3QuicConnection" />.</summary>
internal sealed class PlatformHttp3Connection : IHttp3QuicConnection
{
    private readonly QuicConnection _connection;

    internal PlatformHttp3Connection(QuicConnection connection) => _connection = connection;

    public IPEndPoint LocalEndPoint => _connection.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => _connection.RemoteEndPoint;

    public bool SupportsDatagrams => false;

    public long PeerMaxDatagramFrameSize => 0;

    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        _ = payload;
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("The platform QUIC connection does not expose RFC 9221 datagrams.");
    }

    public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("The platform QUIC connection does not expose RFC 9221 datagrams.");
    }

    public async ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        QuicStream stream = await _connection.OpenOutboundStreamAsync(type, cancellationToken).ConfigureAwait(false);
        return new Http3QuicStream(stream);
    }

    public async ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken)
    {
        QuicStream stream = await _connection.AcceptInboundStreamAsync(cancellationToken).ConfigureAwait(false);
        return new Http3QuicStream(stream);
    }

    public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) =>
        _connection.CloseAsync(errorCode, cancellationToken);

    public object? OneThreadLoop => null;
}

/// <summary><see cref="ManagedQuicConnection" /> behind <see cref="IHttp3QuicConnection" />.</summary>
internal sealed class ManagedHttp3Connection : IHttp3QuicConnection
{
    private readonly ManagedQuicConnection _connection;

    internal ManagedHttp3Connection(ManagedQuicConnection connection) => _connection = connection;

    public IPEndPoint LocalEndPoint => _connection.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => _connection.RemoteEndPoint;

    public bool SupportsDatagrams => _connection.LocalMaxDatagramFrameSize > 0;

    public long PeerMaxDatagramFrameSize => _connection.PeerMaxDatagramFrameSize;

    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
        _connection.SendDatagramAsync(payload, cancellationToken);

    public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
        _connection.ReceiveDatagramAsync(cancellationToken);

    public async ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await _connection.OpenOutboundStreamAsync(type, cancellationToken).ConfigureAwait(false);
        return Http3QuicStream.Rent(stream);
    }

    public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken)
    {
        ValueTask<ManagedQuicStream> pending = _connection.AcceptPeerInitiatedStreamInlineAsync(cancellationToken);
        if (pending.IsCompletedSuccessfully)
        {
            return new ValueTask<Http3QuicStream>(Http3QuicStream.Rent(pending.Result));
        }

        return AcceptInboundSlowAsync(pending);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<Http3QuicStream> AcceptInboundSlowAsync(ValueTask<ManagedQuicStream> pending)
    {
        ManagedQuicStream stream = await pending.ConfigureAwait(!Titanium.Quic.H3OneThreadGate.IsEnabled);
        return Http3QuicStream.Rent(stream);
    }

    public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) =>
        _connection.CloseAsync(errorCode, cancellationToken);

    public object? OneThreadLoop => _connection.OneThreadLoop;
}
#pragma warning restore CA1416
