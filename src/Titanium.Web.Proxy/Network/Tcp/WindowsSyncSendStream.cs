using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
/// A stream over a connected non-blocking Windows socket whose writes finish on the calling thread when
/// the kernel accepts the bytes at once. Winsock overlapped sends otherwise post an IOCP completion even
/// for a write the send buffer already took, so every small request write pays the async send machinery.
/// A refused send falls back to the overlapped operation, which also observes cancellation. Asynchronous
/// reads stay on the socket's ordinary overlapped receive path.
/// </summary>
internal sealed class WindowsSyncSendStream : Stream, ISyscallTransport, IPendingByteSource
{
    private const string ResetMessage = "The connection was closed by the peer.";

    private readonly Socket _socket;
    private readonly bool _ownsSocket;
    private bool _disposed;

    internal WindowsSyncSendStream(Socket socket, bool ownsSocket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        _socket = socket;
        _ownsSocket = ownsSocket;
        _socket.Blocking = false;
    }

    public bool HasPendingBytes()
    {
        if (_disposed)
        {
            return false;
        }

        return _socket.Available > 0;
    }

    public override bool CanRead => !_disposed;

    public override bool CanWrite => !_disposed;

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
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _socket.ReceiveTimeout;
        }

        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _socket.ReceiveTimeout = value;
        }
    }

    public override int WriteTimeout
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _socket.SendTimeout;
        }

        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _socket.SendTimeout = value;
        }
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0)
        {
            return 0;
        }

        while (true)
        {
            int read = _socket.Receive(buffer, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                return read;
            }

            if (error == SocketError.WouldBlock)
            {
                _socket.Poll(Timeout.Infinite, SelectMode.SelectRead);
                continue;
            }

            throw MapSocketException(new SocketException((int)error));
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        if (_disposed)
        {
            return ValueTask.FromException<int>(new ObjectDisposedException(GetType().FullName));
        }

        if (buffer.Length == 0)
        {
            return new ValueTask<int>(0);
        }

        ValueTask<int> pending;
        try
        {
            pending = _socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
        }
        catch (SocketException e)
        {
            return ValueTask.FromException<int>(MapSocketException(e));
        }

        if (pending.IsCompletedSuccessfully)
        {
            return pending;
        }

        return ReceiveSlowAsync(pending, cancellationToken);
    }

    private async ValueTask<int> ReceiveSlowAsync(ValueTask<int> pending, CancellationToken cancellationToken)
    {
        try
        {
            return await pending.ConfigureAwait(false);
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (SocketException e)
        {
            throw MapSocketException(e);
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (buffer.Length > 0)
        {
            int sent = _socket.Send(buffer, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                if (sent <= 0)
                {
                    throw new IOException(ResetMessage);
                }

                buffer = buffer.Slice(sent);
                continue;
            }

            if (error == SocketError.WouldBlock)
            {
                _socket.Poll(Timeout.Infinite, SelectMode.SelectWrite);
                continue;
            }

            throw MapSocketException(new SocketException((int)error));
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        if (_disposed)
        {
            return ValueTask.FromException(new ObjectDisposedException(GetType().FullName));
        }

        while (buffer.Length > 0)
        {
            int sent = _socket.Send(buffer.Span, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                if (sent <= 0)
                {
                    return ValueTask.FromException(new IOException(ResetMessage));
                }

                buffer = buffer.Slice(sent);
                continue;
            }

            if (error == SocketError.WouldBlock)
            {
                return SendSlowAsync(buffer, cancellationToken);
            }

            return ValueTask.FromException(MapSocketException(new SocketException((int)error)));
        }

        return default;
    }

    private async ValueTask SendSlowAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        while (buffer.Length > 0)
        {
            try
            {
                int sent = await _socket.SendAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                if (sent <= 0)
                {
                    throw new IOException(ResetMessage);
                }

                buffer = buffer.Slice(sent);
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (SocketException e)
            {
                throw MapSocketException(e);
            }
        }
    }

    internal void ShutdownSend()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _socket.Shutdown(SocketShutdown.Send);
    }

    private static IOException MapSocketException(SocketException e)
    {
        return e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.OperationAborted
            ? new IOException(ResetMessage, e)
            : new IOException(e.Message, e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_ownsSocket)
            {
                try
                {
                    _socket.Shutdown(SocketShutdown.Both);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // Peer already reset or the socket was closed under us; Dispose still releases the handle.
                }

                _socket.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        Dispose();
        GC.SuppressFinalize(this);
        return base.DisposeAsync();
    }
}
