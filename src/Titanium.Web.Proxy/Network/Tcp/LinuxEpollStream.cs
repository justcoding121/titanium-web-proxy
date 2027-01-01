using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;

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
    private int _handoff;
    private int _gaveSocket;

    internal LinuxEpollStream(Socket socket, bool ownsSocket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        _socket = socket;
        _ownsSocket = ownsSocket;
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

            if (LinuxEpollEngine.TryRegister(_socket, out LinuxEpollEngine.Registration? created) && created != null)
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
        if (!TakeRegistration(out LinuxEpollEngine.Registration? registration, out Stream? fallback,
                out Socket? claimedSocket))
        {
            return;
        }

        DisposeRegistration(registration, fallback);
        DisposeClaimedSocket(claimedSocket);
    }

    private bool TakeRegistration(out LinuxEpollEngine.Registration? registration, out Stream? fallback,
        out Socket? claimedSocket)
    {
        lock (_gate)
        {
            if (_mode == 3)
            {
                registration = null;
                fallback = null;
                claimedSocket = null;
                return false;
            }

            registration = _registration;
            fallback = _fallback;
            _registration = null;
            _fallback = null;
            Volatile.Write(ref _mode, 3);
            claimedSocket = null;
            if ((_ownsSocket || Volatile.Read(ref _handoff) != 0) && _gaveSocket == 0)
            {
                _gaveSocket = 1;
                claimedSocket = _socket;
            }

            return true;
        }
    }

    /// <summary>
    ///     Applies the close linger only while the stream still owns the socket. Once the stream has
    ///     claimed the socket for a deferred close it also decides the linger, so a graceful close stays
    ///     graceful.
    /// </summary>
    internal bool TrySetLinger(LingerOption option)
    {
        lock (_gate)
        {
            if (_gaveSocket != 0)
            {
                return false;
            }

            _socket.LingerState = option;
            return true;
        }
    }

    private static void DisposeRegistration(LinuxEpollEngine.Registration? registration, Stream? fallback)
    {
        registration?.Dispose();
        fallback?.Dispose();
    }

    /// <summary>
    ///     Takes socket disposal away from the connection. Returns <see langword="true" /> when this stream
    ///     closes the socket after <c>DangerousRelease</c>, so the caller must not call <see cref="Socket.Dispose" />.
    ///     A caller that gets <see langword="false" /> closes the socket itself.
    /// </summary>
    internal bool TryTakeSocketClose()
    {
        Volatile.Write(ref _handoff, 1);
        if (TakeRegistration(out LinuxEpollEngine.Registration? registration, out Stream? fallback,
                out Socket? claimedSocket))
        {
            DisposeRegistration(registration, fallback);
            DisposeClaimedSocket(claimedSocket);
            return true;
        }

        DisposeClaimedSocket(ClaimSocket());
        return true;
    }

    /// <summary>
    ///     Walks a transport, including a TLS stream wrapped around it. Returns <see langword="false" /> when
    ///     no epoll stream holds the socket, so the caller closes it immediately.
    /// </summary>
    internal static bool TryTakeSocketClose(Stream? stream)
    {
        return FindOwner(stream)?.TryTakeSocketClose() ?? false;
    }

    /// <summary>
    ///     Walks a transport, including a TLS stream wrapped around it, to the epoll stream that owns the
    ///     socket. Returns <see langword="null" /> when no epoll stream holds the socket.
    /// </summary>
    internal static LinuxEpollStream? FindOwner(Stream? stream)
    {
        for (int depth = 0; depth < 4 && stream != null; depth++)
        {
            if (stream is LinuxEpollStream epoll)
            {
                return epoll;
            }

            Stream? inner = stream is HttpStream httpStream
                ? httpStream.Transport
                : LinuxIoUringStream.UnwrapTransport(stream);
            if (inner == null)
            {
                return null;
            }

            stream = inner;
        }

        return null;
    }

    private Socket? ClaimSocket()
    {
        lock (_gate)
        {
            if (_gaveSocket != 0)
            {
                return null;
            }

            _gaveSocket = 1;
            return _socket;
        }
    }

    private static void DisposeClaimedSocket(Socket? socket)
    {
        if (socket == null)
        {
            return;
        }

        // Socket.Dispose spins in CloseAsIs while any SafeHandle reference remains, and a close from
        // an inline epoll continuation would otherwise run on the shard thread. The registration is
        // torn down before this call; the socket close itself is deferred off the reactor.
        if (LinuxEpollEngine.ReactorResume.OnReactor)
        {
            ThreadPool.UnsafeQueueUserWorkItem(
                static state => CloseSocket((Socket)state!),
                socket,
                preferLocal: false);
            return;
        }

        CloseSocket(socket);
    }

    private static void CloseSocket(Socket socket)
    {
        try
        {
            socket.Dispose();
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
