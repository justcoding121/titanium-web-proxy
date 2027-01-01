using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
/// Linux TCP stream over a single-issuer <c>io_uring</c> reactor. A single-shot provided-buffer receive is
/// armed on demand while a read is parked, after the accept path's zero-byte receive has completed, so a
/// backpressured connection cannot hold the shard's whole provided buffer ring. A failed arm keeps the epoll stream.
/// </summary>
internal sealed class LinuxIoUringStream : Stream, ISyscallTransport, IPendingByteSource
{
    private readonly Socket _socket;

    private readonly bool _ownsSocket;

    private readonly Func<Socket, LinuxIoUringEngine.Registration?> _bind;

    private readonly System.Threading.Lock _gate = new();

    private LinuxIoUringEngine.Registration? _registration;

    private LinuxIoUringEngine.Registration? _armed;

    private Stream? _fallback;

    private int _mode;

    private int _handoff;

    private int _gaveSocket;

    internal LinuxIoUringStream(Socket socket, bool ownsSocket)
        : this(socket, ownsSocket, static socket => LinuxIoUringEngine.TryRegister(socket, out LinuxIoUringEngine.Registration? registration) ? registration : null)
    {
    }

    internal LinuxIoUringStream(Socket socket, bool ownsSocket, int shards, int buffers)
        : this(socket, ownsSocket, candidate => LinuxIoUringEngine.TryRegister(candidate, out LinuxIoUringEngine.Registration? registration, shards, buffers) ? registration : null)
    {
    }

    internal LinuxIoUringStream(Socket socket, bool ownsSocket, Func<Socket, LinuxIoUringEngine.Registration?> bind)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(bind);
        _socket = socket;
        _ownsSocket = ownsSocket;
        _bind = bind;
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

        ObjectDisposedException.ThrowIf(!TryBind(out LinuxIoUringEngine.Registration? registration, out Stream? fallback), typeof(LinuxIoUringStream));

        if (fallback != null)
        {
            return fallback.Read(buffer);
        }

        byte[] copy = new byte[buffer.Length];
        int read = ReadWithTimeout(registration!, copy, _socket.ReceiveTimeout);
        copy.AsSpan(0, read).CopyTo(buffer);
        return read;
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

        ObjectDisposedException.ThrowIf(!TryBind(out LinuxIoUringEngine.Registration? registration, out Stream? fallback), typeof(LinuxIoUringStream));

        if (fallback != null)
        {
            fallback.Write(buffer);
            return;
        }

        WriteWithTimeout(registration!, buffer, _socket.SendTimeout);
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

        if (!TryBind(out LinuxIoUringEngine.Registration? registration, out Stream? fallback))
        {
            return ValueTask.FromException<int>(new ObjectDisposedException(nameof(LinuxIoUringStream)));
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

        if (!TryBind(out LinuxIoUringEngine.Registration? registration, out Stream? fallback))
        {
            return ValueTask.FromException(new ObjectDisposedException(nameof(LinuxIoUringStream)));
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

    private bool TryBind(out LinuxIoUringEngine.Registration? registration, out Stream? fallback)
    {
        int mode = Volatile.Read(ref _mode);
        if (mode == 2)
        {
            registration = _registration;
            fallback = null;
            return registration != null;
        }

        if (mode == 1)
        {
            registration = null;
            fallback = _fallback;
            return fallback != null;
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

            LinuxIoUringEngine.Registration? created = _bind(_socket);
            if (created != null)
            {
                _registration = created;
                _armed = created;
                Volatile.Write(ref _mode, 2);
                registration = created;
                fallback = null;
                return true;
            }

            _fallback = LinuxEpollEngine.IsEnabled
                ? new LinuxEpollStream(_socket, ownsSocket: false)
                : new NetworkStream(_socket, ownsSocket: false);
            Volatile.Write(ref _mode, 1);
            registration = null;
            fallback = _fallback;
            return true;
        }
    }

    /// <summary>
    ///     Releases the session io_uring registration and any fallback stream without closing the socket.
    ///     Used when the descriptor is handed to the inline reactor, which now owns and closes it.
    ///     Any bytes the multishot receive already read into the held queue are returned in
    ///     <paramref name="buffered" /> so the reactor can replay them; the receive is cancelled and
    ///     finalized before this returns.
    /// </summary>
    internal void ReleaseRegistrationForHandoff(out byte[] buffered)
    {
        buffered = Array.Empty<byte>();
        LinuxIoUringEngine.Registration? registration;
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

        if (registration != null)
        {
            buffered = registration.DisposeForHandoff();
        }

        fallback?.Dispose();
    }

    private void DisposeCore()
    {
        LinuxIoUringEngine.Registration? registration;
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

        bool closeSocket = _ownsSocket || Volatile.Read(ref _handoff) != 0;
        if (registration != null)
        {
            registration.Dispose(closeSocket ? ClaimSocket() : null);
        }

        fallback?.Dispose();
        if (registration != null || !closeSocket)
        {
            return;
        }

        DisposeClaimedSocket(ClaimSocket());
    }

    /// <summary>
    /// Takes socket disposal away from the connection. Returns <see langword="true"/> when this stream
    /// (or its registration) will close the socket after <c>DangerousRelease</c>, so the caller must not
    /// call <see cref="Socket.Dispose"/>. A caller that gets <see langword="false"/> closes the socket itself.
    /// </summary>
    internal bool TryTakeSocketClose()
    {
        Volatile.Write(ref _handoff, 1);
        if (Volatile.Read(ref _mode) != 3)
        {
            DisposeCore();
            return true;
        }

        if (Volatile.Read(ref _gaveSocket) != 0)
        {
            return true;
        }

        Socket? socket = ClaimSocket();
        if (socket == null)
        {
            return true;
        }

        LinuxIoUringEngine.Registration? armed = _armed;
        if (armed != null)
        {
            armed.Dispose(socket);
            return true;
        }

        DisposeClaimedSocket(socket);
        return true;
    }

    /// <summary>
    /// Walks a transport, including a TLS stream wrapped around it. Returns <see langword="false"/> when
    /// no io_uring stream holds the socket, so the caller closes it immediately.
    /// </summary>
    internal static bool TryTakeSocketClose(Stream? stream)
    {
        for (int depth = 0; depth < 4 && stream != null; depth++)
        {
            if (stream is LinuxIoUringStream uring)
            {
                return uring.TryTakeSocketClose();
            }

            Stream? inner = UnwrapTransport(stream);
            if (inner == null)
            {
                return false;
            }

            stream = inner;
        }

        return false;
    }

    internal static Stream? UnwrapTransport(Stream stream)
    {
        if (stream is AuthenticatedStream)
        {
            return AuthenticatedInner?.GetValue(stream) as Stream;
        }

        if (stream is TlsStream)
        {
            return TlsInner?.GetValue(stream) as Stream;
        }

        return null;
    }

    private static readonly PropertyInfo? AuthenticatedInner = typeof(AuthenticatedStream).GetProperty(
        "InnerStream",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? TlsInner = typeof(TlsStream).GetField(
        "_inner",
        BindingFlags.Instance | BindingFlags.NonPublic);

    private Socket? ClaimSocket()
    {
        return Interlocked.Exchange(ref _gaveSocket, 1) == 0 ? _socket : null;
    }

    private static void DisposeClaimedSocket(Socket? socket)
    {
        if (socket == null)
        {
            return;
        }

        try
        {
            socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Dispose is idempotent when the socket is already closed.
        }
    }

    private static void WriteWithTimeout(LinuxIoUringEngine.Registration registration, ReadOnlySpan<byte> buffer, int timeout)
    {
        CancellationToken token = CancellationToken.None;
        CancellationTokenSource? source = null;
        if (timeout > 0)
        {
            source = new CancellationTokenSource(timeout);
            token = source.Token;
        }

        try
        {
            registration.Write(buffer, token);
        }
        catch (OperationCanceledException) when (timeout > 0)
        {
            var socketEx = new SocketException((int)SocketError.TimedOut);
            throw new IOException("Unable to write the transport connection: " + socketEx.Message + ".", socketEx);
        }
        finally
        {
            source?.Dispose();
        }
    }

    private static int ReadWithTimeout(LinuxIoUringEngine.Registration registration, byte[] buffer, int timeout)
    {
        CancellationToken token = CancellationToken.None;
        CancellationTokenSource? source = null;
        if (timeout > 0)
        {
            source = new CancellationTokenSource(timeout);
            token = source.Token;
        }

        try
        {
            return registration.Read(buffer, token);
        }
        catch (OperationCanceledException) when (timeout > 0)
        {
            var socketEx = new SocketException((int)SocketError.TimedOut);
            throw new IOException("Unable to read the transport connection: " + socketEx.Message + ".", socketEx);
        }
        finally
        {
            source?.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _mode) == 3, typeof(LinuxIoUringStream));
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
