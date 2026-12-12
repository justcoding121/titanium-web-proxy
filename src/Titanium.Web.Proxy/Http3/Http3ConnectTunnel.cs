#pragma warning disable CA1416 // QUIC stream members are reached only after an HTTP/3 listener has started.
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Byte stream over one HTTP/3 CONNECT request stream. RFC 9114 §4.4 carries the tunnel
///     payload inside DATA frames, not as raw QUIC stream bytes. Reads keep a remainder when
///     the caller asks for fewer bytes than the frame (TLS record reads). Writes emit one DATA
///     frame and flush it, and do not FIN the request stream.
/// </summary>
internal sealed class Http3ConnectDataStream : Stream
{
    private readonly Http3QuicStream _stream;
    private readonly long _maxFramePayloadBytes;
    private byte[]? _pending;
    private int _pendingOffset;
    private int _pendingCount;
    private bool _disposed;

    internal Http3ConnectDataStream(Http3QuicStream stream, long maxFramePayloadBytes)
    {
        _stream = stream;
        _maxFramePayloadBytes = maxFramePayloadBytes;
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => !_disposed;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _stream.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use ReadAsync.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use WriteAsync.");

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
            return 0;

        if (_pendingCount > 0)
            return TakePending(buffer);

        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await Http3Frame.ReadAsync(_stream, _maxFramePayloadBytes, cancellationToken);
            if (frame is null)
                return 0;

            try
            {
                if (frame.Type == Http3FrameType.Headers)
                    return 0;

                if (frame.Type != Http3FrameType.Data || frame.Payload.IsEmpty)
                    continue;

                var payload = frame.Payload.Span;
                var count = Math.Min(buffer.Length, payload.Length);
                payload[..count].CopyTo(buffer.Span);
                if (count < payload.Length)
                    StorePending(payload[count..]);

                return count;
            }
            finally
            {
                frame.ReturnPayload();
            }
        }

        return 0;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
            return;

        await Http3Frame.WriteAsync(_stream, Http3FrameType.Data, buffer, cancellationToken);
        await _stream.FlushAsync(cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        if (disposing && _pending != null)
        {
            ArrayPool<byte>.Shared.Return(_pending);
            _pending = null;
            _pendingCount = 0;
        }

        base.Dispose(disposing);
    }

    private int TakePending(Memory<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _pendingCount);
        _pending.AsSpan(_pendingOffset, count).CopyTo(buffer.Span);
        _pendingOffset += count;
        _pendingCount -= count;
        if (_pendingCount == 0 && _pending != null)
        {
            ArrayPool<byte>.Shared.Return(_pending);
            _pending = null;
            _pendingOffset = 0;
        }

        return count;
    }

    private void StorePending(ReadOnlySpan<byte> remainder)
    {
        var rented = ArrayPool<byte>.Shared.Rent(remainder.Length);
        remainder.CopyTo(rented);
        _pending = rented;
        _pendingOffset = 0;
        _pendingCount = remainder.Length;
    }
}
#pragma warning restore CA1416

