using System;
using System.Buffers;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Net.Http;

/// <summary>
/// A stream over a connected non-blocking Windows socket that finishes a send or receive on the calling
/// thread when the kernel takes it at once. Winsock overlapped operations otherwise post an IOCP
/// completion even when the data was already copied, so every small request write cost a thread-pool hop.
/// A refused call falls back to the ordinary overlapped operation, which also observes cancellation.
/// </summary>
internal sealed class WindowsSocketStream : Stream, ISyscallTransport
{
    private const string ResetMessage = "The connection was closed by the peer.";

    private readonly Socket _socket;
    private bool _disposed;

    internal WindowsSocketStream(Socket socket)
    {
        _socket = socket;
        _socket.Blocking = false;
    }

    public override bool CanRead => !_disposed;

    public override bool CanWrite => !_disposed;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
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

        try
        {
            return _socket.Receive(buffer, SocketFlags.None);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
        {
            return ReadAfterWouldBlock(buffer);
        }
        catch (SocketException e)
        {
            throw MapSocketException(e);
        }
    }

    private int ReadAfterWouldBlock(Span<byte> buffer)
    {
        int size = Math.Min(buffer.Length, 65536);
        byte[] rented = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            int read = ReadAsync(rented.AsMemory(0, size), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            rented.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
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
            try
            {
                int sent = _socket.Send(buffer, SocketFlags.None);
                if (sent <= 0)
                {
                    throw new IOException(ResetMessage);
                }

                buffer = buffer.Slice(sent);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
            {
                _socket.Poll(Timeout.Infinite, SelectMode.SelectWrite);
            }
            catch (SocketException e)
            {
                throw MapSocketException(e);
            }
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

        try
        {
            int read = _socket.Receive(buffer.Span, SocketFlags.None);
            return new ValueTask<int>(read);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
        {
            return ReceiveSlowAsync(buffer, cancellationToken);
        }
        catch (SocketException e)
        {
            return ValueTask.FromException<int>(MapSocketException(e));
        }
    }

    private async ValueTask<int> ReceiveSlowAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await _socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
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

        if (buffer.Length == 0)
        {
            return default;
        }

        while (buffer.Length > 0)
        {
            try
            {
                int sent = _socket.Send(buffer.Span, SocketFlags.None);
                if (sent <= 0)
                {
                    return ValueTask.FromException(new IOException(ResetMessage));
                }

                buffer = buffer.Slice(sent);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
            {
                return SendSlowAsync(buffer, cancellationToken);
            }
            catch (SocketException e)
            {
                return ValueTask.FromException(MapSocketException(e));
            }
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
            _socket.Dispose();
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
