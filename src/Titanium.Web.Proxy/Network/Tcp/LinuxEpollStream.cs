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
    private readonly int _preferredShard;
    private readonly System.Threading.Lock _gate = new();
    private LinuxEpollEngine.Registration? _registration;
    private Stream? _fallback;
    private int _mode;

    internal LinuxEpollStream(Socket socket, bool ownsSocket, int preferredShard = -1)
    {
        ArgumentNullException.ThrowIfNull(socket);
        _socket = socket;
        _ownsSocket = ownsSocket;
        _preferredShard = preferredShard;
    }

    /// <summary>Reactor this socket is pinned to, or -1 before the fd is registered.</summary>
    internal int ShardIndex
    {
        get
        {
            LinuxEpollEngine.Registration? registration = _registration;
            if (registration != null)
                return registration.ShardIndex;

            return _preferredShard;
        }
    }

    /// <summary>
    /// Walks an HTTP or TLS wrapper down to the epoll stream and returns its reactor, or -1.
    /// </summary>
    internal static int ShardOf(Stream? stream)
    {
        for (var depth = 0; depth < 4 && stream != null; depth++)
        {
            if (stream is LinuxEpollStream epoll)
                return epoll.ShardIndex;

            if (stream is HttpStream http)
            {
                stream = http.Transport;
                continue;
            }

            if (stream is TlsStream tls)
            {
                stream = tls.Inner;
                continue;
            }

            break;
        }

        return -1;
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

            if (LinuxEpollEngine.TryRegister(_socket, _preferredShard, out LinuxEpollEngine.Registration? created) && created != null)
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
