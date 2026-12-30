using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
/// Edge-triggered Linux TCP stream. Registration happens on the first read or write, after the
/// accept path's zero-byte receive has completed. A failed arm keeps a <see cref="NetworkStream"/> for the socket's life.
/// </summary>
internal sealed class LinuxEpollStream : Stream, ISyscallTransport, IPendingByteSource
{
    private readonly Socket _socket;
    private readonly bool _ownsSocket;
    private readonly System.Threading.Lock _gate = new();
    private LinuxEpollEngine.Registration? _registration;
    private Stream? _fallback;
    private int _mode;
    private readonly int _pinnedShardIndex;

    internal LinuxEpollStream(Socket socket, bool ownsSocket)
        : this(socket, ownsSocket, pinnedShardIndex: -1)
    {
    }

    /// <summary>
    ///     Creates a stream whose epoll registration is pinned to <paramref name="pinnedShardIndex" /> rather than
    ///     <c>descriptor % ReactorCount</c>, so a loop-affine connection can place every origin socket on its
    ///     client connection's shard. A negative index keeps the default descriptor mapping.
    /// </summary>
    internal LinuxEpollStream(Socket socket, bool ownsSocket, int pinnedShardIndex)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentOutOfRangeException.ThrowIfLessThan(pinnedShardIndex, -1);
        _socket = socket;
        _ownsSocket = ownsSocket;
        _pinnedShardIndex = pinnedShardIndex;
    }

    /// <summary>
    ///     The reactor shard index that owns this stream's registration once bound, or -1 before a bind or on
    ///     the fallback path.
    /// </summary>
    internal int ShardIndex
    {
        get
        {
            var registration = Volatile.Read(ref _registration);
            return registration?.ShardIndex ?? -1;
        }
    }

    /// <summary>True when this stream was created with an explicit shard pin (loop-affine origin socket).</summary>
    internal bool IsShardPinned => _pinnedShardIndex >= 0;

    /// <summary>The reactor shard index this stream was pinned to, or -1 when unpinned.</summary>
    internal int PinnedShardIndex => _pinnedShardIndex;

    /// <summary>True once the stream is bound to a reactor shard so work can be posted onto it.</summary>
    internal bool CanPostToShard => TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback)
                                    && fallback == null && registration != null;

    /// <summary>Posts <paramref name="work" /> onto the reactor shard that owns this socket.</summary>
    internal bool TryPostToShard(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
            return false;
        if (fallback != null || registration == null)
            return false;
        return registration.TryPost(work);
    }

    /// <summary>
    ///     Attempts one non-blocking read on the reactor-owned socket. Returns <see langword="false" /> when the
    ///     stream fell back to <see cref="NetworkStream" />, where the caller must use the async path.
    /// </summary>
    internal bool TryReadNonBlocking(Span<byte> buffer, out int count, out bool wouldBlock, out bool eof,
        out Exception? error)
    {
        count = 0;
        wouldBlock = false;
        eof = false;
        error = null;
        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
        {
            error = new ObjectDisposedException(nameof(LinuxEpollStream));
            return true;
        }

        if (fallback != null || registration == null)
            return false;

        count = registration.ReadNonBlocking(buffer, out wouldBlock, out eof, out error);
        return true;
    }

    /// <summary>
    ///     Attempts one non-blocking send on the reactor-owned socket. Returns <see langword="false" /> when the
    ///     stream fell back to <see cref="NetworkStream" />, where the caller must use the async path.
    /// </summary>
    internal bool TryWriteNonBlocking(ReadOnlySpan<byte> buffer, out int count, out bool wouldBlock, out Exception? error)
    {
        count = 0;
        wouldBlock = false;
        error = null;
        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
        {
            error = new ObjectDisposedException(nameof(LinuxEpollStream));
            return true;
        }

        if (fallback != null || registration == null)
            return false;

        count = registration.WriteNonBlocking(buffer, out wouldBlock, out error);
        return true;
    }

    /// <summary>Installs or clears the reactor shard's read-edge callback for the shard-loop intake.</summary>
    internal bool SetReadReadyCallback(Action? callback)
    {
        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
            return false;
        if (fallback != null || registration == null)
            return false;
        registration.SetReadReadyCallback(callback);
        return true;
    }

    /// <summary>Installs or clears the reactor shard's write-edge callback for the origin-loop writer.</summary>
    internal bool SetWriteReadyCallback(Action? callback)
    {
        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
            return false;
        if (fallback != null || registration == null)
            return false;
        registration.SetWriteReadyCallback(callback);
        return true;
    }

    public bool HasPendingBytes()
    {
        if (Volatile.Read(ref _mode) == 3)
        {
            return false;
        }

        return _socket.Available > 0;
    }

    public override bool CanRead => Volatile.Read(ref _mode) != 3;

    public override bool CanWrite => Volatile.Read(ref _mode) != 3;

    public override bool CanSeek => false;

    public override bool CanTimeout => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int ReadTimeout
    {
        get
        {
            ThrowIfDisposed();
            return _socket.ReceiveTimeout;
        }

        set
        {
            ThrowIfDisposed();
            _socket.ReceiveTimeout = value;
        }
    }

    public override int WriteTimeout
    {
        get
        {
            ThrowIfDisposed();
            return _socket.SendTimeout;
        }

        set
        {
            ThrowIfDisposed();
            _socket.SendTimeout = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        Validate(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        ObjectDisposedException.ThrowIf(!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback), typeof(LinuxEpollStream));

        if (fallback != null)
        {
            return fallback.Read(buffer);
        }

        return registration!.Read(buffer, _socket.ReceiveTimeout);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Validate(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback), typeof(LinuxEpollStream));

        if (fallback != null)
        {
            fallback.Write(buffer);
            return;
        }

        registration!.Write(buffer, _socket.SendTimeout);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Validate(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return new ValueTask<int>(0);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
        {
            return ValueTask.FromException<int>(new ObjectDisposedException(nameof(LinuxEpollStream)));
        }

        if (fallback != null)
        {
            return fallback.ReadAsync(buffer, cancellationToken);
        }

        return registration!.ReadAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Validate(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return default;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        if (!TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback))
        {
            return ValueTask.FromException(new ObjectDisposedException(nameof(LinuxEpollStream)));
        }

        if (fallback != null)
        {
            return fallback.WriteAsync(buffer, cancellationToken);
        }

        return registration!.WriteAsync(buffer, cancellationToken);
    }

    internal void ShutdownSend()
    {
        ThrowIfDisposed();
        _socket.Shutdown(SocketShutdown.Send);
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return Task.CompletedTask;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override ValueTask DisposeAsync()
    {
        DisposeCore();
        return default;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCore();
        }

        base.Dispose(disposing);
    }

    private bool TryBind(out LinuxEpollEngine.Registration? registration, out Stream? fallback)
    {
        int mode = Volatile.Read(ref _mode);
        if (mode == 2)
        {
            registration = _registration;
            fallback = null;
            if (registration != null)
            {
                return true;
            }
        }
        else if (mode == 1)
        {
            registration = null;
            fallback = _fallback;
            if (fallback != null)
            {
                return true;
            }
        }
        else
        {
            registration = null;
            fallback = null;
        }

        if (mode == 3)
        {
            registration = null;
            fallback = null;
            return false;
        }

        lock (_gate)
        {
            if (_mode == 3)
            {
                registration = null;
                fallback = null;
                return false;
            }

            if (_mode == 2)
            {
                registration = _registration;
                fallback = null;
                return true;
            }

            if (_mode == 1)
            {
                registration = null;
                fallback = _fallback;
                return true;
            }

            LinuxEpollEngine.Registration? created = null;
            bool registered = _pinnedShardIndex >= 0
                ? LinuxEpollEngine.TryRegisterAtShard(_socket, _pinnedShardIndex, out created)
                : LinuxEpollEngine.TryRegister(_socket, out created);
            if (registered && created != null)
            {
                _registration = created;
                Volatile.Write(ref _mode, 2);
                registration = created;
                fallback = null;
                return true;
            }

            _fallback = new NetworkStream(_socket, ownsSocket: false);
            Volatile.Write(ref _mode, 1);
            registration = null;
            fallback = _fallback;
            return true;
        }
    }

    /// <summary>
    ///     Releases the session epoll registration and any fallback stream without closing the socket.
    ///     Used when the descriptor is handed to the inline reactor, which now owns and closes it.
    /// </summary>
    internal void ReleaseRegistrationForHandoff()
    {
        LinuxEpollEngine.Registration? registration;
        Stream? fallback;
        lock (_gate)
        {
            if (_mode == 3)
            {
                return;
            }

            registration = _registration;
            fallback = _fallback;
            _registration = null;
            _fallback = null;
            Volatile.Write(ref _mode, 3);
        }

        registration?.Dispose();
        fallback?.Dispose();
    }

    private void DisposeCore()
    {
        LinuxEpollEngine.Registration? registration;
        Stream? fallback;
        lock (_gate)
        {
            if (_mode == 3)
            {
                return;
            }

            registration = _registration;
            fallback = _fallback;
            _registration = null;
            _fallback = null;
            Volatile.Write(ref _mode, 3);
        }

        registration?.Dispose();
        fallback?.Dispose();
        if (!_ownsSocket)
        {
            return;
        }

        try
        {
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Dispose is idempotent when the socket is already closed.
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _mode) == 3, typeof(LinuxEpollStream));
    }

    private static void Validate(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (buffer.Length - offset < count)
        {
            throw new ArgumentException("The offset and count leave the buffer.");
        }
    }
}
