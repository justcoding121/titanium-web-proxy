using System;
using System.IO;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Loop-local TLS record codec for an admitted h2tls client leg. The read protector decrypts inbound
///     ciphertext records and the write protector encrypts outbound H2 plaintext frames on the shard thread.
///     Detached plaintext/ciphertext tails are replayed before any socket read.
/// </summary>
internal sealed class H2H1LoopClientTls : IH2H1LoopTlsCodec, IH2H1LoopTlsInbound, IH2H1LoopTlsControl, IDisposable
{
    internal const int CipherCapacity = 48 * 1024;
    private const byte AlertContentType = 21;
    private const byte HandshakeContentType = 22;
    private const byte ApplicationContentType = 23;
    private const byte ChangeCipherSpecContentType = 20;
    private const byte KeyUpdateHandshakeType = 24;

    private readonly TlsRecordProtector _read;
    private readonly TlsRecordProtector _write;
    private readonly byte[] _cipher = new byte[CipherCapacity];
    private readonly byte[] _plain = new byte[TlsRecordProtector.MaxPlaintext];
    private int _cipherStart;
    private int _cipherEnd;
    private int _plainOffset;
    private int _plainLength;
    private int _keyUpdateResponsePending;
    private int _disposed;

    private H2H1LoopClientTls(TlsTrafficKeys keys, ReadOnlySpan<byte> cipherTail,
        ReadOnlySpan<byte> plainTail)
    {
        _read = keys.Read;
        _write = keys.Write;
        if (!cipherTail.IsEmpty)
        {
            cipherTail.CopyTo(_cipher);
            _cipherEnd = cipherTail.Length;
        }

        if (!plainTail.IsEmpty)
        {
            plainTail.CopyTo(_plain);
            _plainLength = plainTail.Length;
        }
    }

    internal static H2H1LoopClientTls? TryCreate(TlsTrafficKeys keys, ReadOnlySpan<byte> cipherTail,
        ReadOnlySpan<byte> plainTail)
    {
        if (keys.Read is null || keys.Write is null)
            return null;
        if (cipherTail.Length > CipherCapacity || plainTail.Length > TlsRecordProtector.MaxPlaintext)
            return null;
        return new H2H1LoopClientTls(keys, cipherTail, plainTail);
    }

    public int Encrypt(ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_write.KeyUpdateDue)
            throw new InvalidOperationException("The TLS write key update is due.");

        int written = 0;
        int offset = 0;
        while (offset < plaintext.Length)
        {
            int chunk = Math.Min(plaintext.Length - offset, TlsRecordProtector.MaxPlaintext);
            written += _write.Protect(ApplicationContentType, plaintext.Slice(offset, chunk),
                destination.Slice(written));
            offset += chunk;
        }

        return written;
    }

    public Span<byte> GetCipherWriteSpan()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Span<byte>.Empty;
        if (_cipherStart > 0 && _cipherEnd == _cipher.Length)
        {
            int remaining = _cipherEnd - _cipherStart;
            Buffer.BlockCopy(_cipher, _cipherStart, _cipher, 0, remaining);
            _cipherStart = 0;
            _cipherEnd = remaining;
        }

        return _cipher.AsSpan(_cipherEnd);
    }

    public void CommitCipher(int count)
    {
        if (count <= 0)
            return;
        if (count > _cipher.Length - _cipherEnd)
            throw new ArgumentOutOfRangeException(nameof(count));
        _cipherEnd += count;
    }

    public int DecryptInto(Span<byte> destination, out Exception? error)
    {
        error = null;
        if (Volatile.Read(ref _disposed) != 0 || destination.IsEmpty)
            return 0;

        int written = 0;
        if (_plainOffset < _plainLength)
        {
            int pending = _plainLength - _plainOffset;
            int copy = Math.Min(pending, destination.Length);
            _plain.AsSpan(_plainOffset, copy).CopyTo(destination);
            _plainOffset += copy;
            written += copy;
            if (_plainOffset < _plainLength || written == destination.Length)
                return written;
            _plainOffset = 0;
            _plainLength = 0;
        }

        while (written < destination.Length &&
               _cipherEnd - _cipherStart >= TlsRecordProtector.HeaderLength)
        {
            int recordStart = _cipherStart;
            int payloadLength = (_cipher[recordStart + 3] << 8) | _cipher[recordStart + 4];
            if (payloadLength > TlsRecordProtector.MaxCiphertext)
            {
                error = new IOException("TLS record exceeds the maximum ciphertext length.");
                return written;
            }

            int total = TlsRecordProtector.HeaderLength + payloadLength;
            if (_cipherEnd - recordStart < total)
                break;

            RecordResult result = _read.TryUnprotect(_cipher.AsSpan(recordStart, total));
            if (!result.Success)
            {
                error = new IOException($"TLS record protection failed: {result.Alert}.");
                return written;
            }

            if (result.ContentType == ApplicationContentType && result.ContentLength > 0)
            {
                ReadOnlySpan<byte> content = _cipher.AsSpan(recordStart + result.ContentOffset,
                    result.ContentLength);
                int space = destination.Length - written;
                int copy = Math.Min(space, content.Length);
                content.Slice(0, copy).CopyTo(destination.Slice(written));
                written += copy;
                if (copy < content.Length)
                {
                    content.Slice(copy).CopyTo(_plain);
                    _plainOffset = 0;
                    _plainLength = content.Length - copy;
                }
            }
            else if (!HandleControlRecord(result, recordStart, out error))
            {
                return written;
            }

            _cipherStart = recordStart + total;
            if (_cipherStart == _cipherEnd)
            {
                _cipherStart = 0;
                _cipherEnd = 0;
            }

            if (_plainLength > 0)
                break;
        }

        return written;
    }

    private bool HandleControlRecord(in RecordResult result, int recordStart, out Exception? error)
    {
        error = null;
        switch (result.ContentType)
        {
            case ApplicationContentType:
            case ChangeCipherSpecContentType:
                return true;
            case AlertContentType:
                error = new IOException("The TLS peer closed the connection with an alert.");
                return false;
            case HandshakeContentType:
                return HandleHandshakeRecord(result, recordStart, out error);
            default:
                error = new IOException($"Unexpected TLS record content type {result.ContentType}.");
                return false;
        }
    }

    private bool HandleHandshakeRecord(in RecordResult result, int recordStart, out Exception? error)
    {
        error = null;
        ReadOnlySpan<byte> content = _cipher.AsSpan(recordStart + result.ContentOffset,
            result.ContentLength);
        int offset = 0;
        while (offset + 4 <= content.Length)
        {
            byte type = content[offset];
            int length = (content[offset + 1] << 16) | (content[offset + 2] << 8) | content[offset + 3];
            if (length < 0 || offset + 4 + length > content.Length)
                break;

            if (type == KeyUpdateHandshakeType && length >= 1)
            {
                if (!_read.TryRotateKey())
                {
                    error = new IOException("The TLS read key could not be rotated.");
                    return false;
                }

                if (content[offset + 4] == 1)
                    Interlocked.Exchange(ref _keyUpdateResponsePending, 1);
            }

            offset += 4 + length;
        }

        return true;
    }

    public bool HasPendingControl => Volatile.Read(ref _keyUpdateResponsePending) != 0;

    public int SealPendingControl(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _keyUpdateResponsePending, 0) == 0)
            return 0;

        Span<byte> message = stackalloc byte[5];
        message[0] = KeyUpdateHandshakeType;
        message[1] = 0;
        message[2] = 0;
        message[3] = 1;
        message[4] = 0;
        int written = _write.Protect(HandshakeContentType, message, destination);
        if (!_write.TryRotateKey())
            throw new InvalidOperationException("The TLS write key could not be rotated.");
        return written;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _read.Dispose();
        _write.Dispose();
        Array.Clear(_plain);
        Array.Clear(_cipher);
    }
}

/// <summary>
///     Transport facade adopted by the client stream after the managed TLS stream is detached. Direct reads
///     delegate to the shard loop's plaintext intake and direct writes enqueue plaintext frames onto the
///     loop writer so no path can write plaintext to the raw socket.
/// </summary>
internal sealed class H2H1LoopClientTransportStream : Stream
{
    private readonly Stream _raw;
    private readonly H2H1ShardLoop _loop;

    internal H2H1LoopClientTransportStream(Stream raw, H2H1ShardLoop loop)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(loop);
        _raw = raw;
        _loop = loop;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _loop.ReadClientAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
        => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;
        if (!_loop.TryEnqueueClientFrame(buffer))
            throw new IOException("The loop-affine client writer queue rejected a direct write.");
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        if (buffer.IsEmpty)
            return default;
        if (!_loop.TryEnqueueClientFrame(buffer.Span))
            return ValueTask.FromException(new IOException(
                "The loop-affine client writer queue rejected a direct write."));
        return default;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _raw.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
///     Detaches the managed client <see cref="TlsStream" /> for an admitted h2tls connection and hands its
///     traffic keys plus replayed tails to an <see cref="H2H1ShardLoop" />. Unlike the H1 inline handoff this
///     one admits ALPN "h2" and keeps the Linux epoll transport for the shard loop sink.
/// </summary>
internal static class H2H1ClientTlsHandoff
{
    /// <summary>
    ///     Pre-detach eligibility check. Boolean-only so the caller can decide admission before mutating the
    ///     stream; it binds the epoll registration to confirm the shard can be posted to.
    /// </summary>
    internal static bool CanAdmit(HttpClientStream? clientStream)
    {
        if (clientStream is null)
            return false;
        if (!TryResolveTransport(clientStream, out _, out _))
            return false;
        return true;
    }

    internal static async Task<H2H1ShardLoop?> TryAttachAsync(HttpClientStream clientStream)
    {
        if (!TryResolveTransport(clientStream, out TlsStream? managed, out _))
            return null;

        TlsStreamDetach? detach = managed!.TryDetach();
        if (detach is null)
            return null;

        Stream raw = detach.Transport;
        byte[] wrapperBuffered = Array.Empty<byte>();
        if (raw is HttpStream peek)
            raw = peek.DetachTransportForHandoff(out wrapperBuffered);

        if (raw is not LinuxEpollStream epoll)
        {
            await RestoreFallbackAsync(clientStream, managed, detach, raw, wrapperBuffered)
                .ConfigureAwait(false);
            return null;
        }

        int cipherLength = detach.CiphertextTail.Length + wrapperBuffered.Length;
        if (cipherLength > H2H1LoopClientTls.CipherCapacity ||
            detach.PlaintextTail.Length > TlsRecordProtector.MaxPlaintext)
        {
            await RestoreFallbackAsync(clientStream, managed, detach, raw, wrapperBuffered)
                .ConfigureAwait(false);
            return null;
        }

        var sink = new H2H1EpollClientSink(epoll);
        if (!sink.CanPost)
        {
            await RestoreFallbackAsync(clientStream, managed, detach, raw, wrapperBuffered)
                .ConfigureAwait(false);
            return null;
        }

        var cipher = new byte[cipherLength];
        detach.CiphertextTail.Span.CopyTo(cipher);
        wrapperBuffered.AsSpan().CopyTo(cipher.AsSpan(detach.CiphertextTail.Length));
        H2H1LoopClientTls? codec = H2H1LoopClientTls.TryCreate(detach.Keys, cipher,
            detach.PlaintextTail.Span);
        if (codec is null)
        {
            await RestoreFallbackAsync(clientStream, managed, detach, raw, wrapperBuffered)
                .ConfigureAwait(false);
            return null;
        }

        detach.TakeKeys();
        detach.ReleaseTransportOwnership();
        detach.Dispose();
        await managed.DisposeAsync().ConfigureAwait(false);

        var loop = new H2H1ShardLoop(sink, codec);
        clientStream.AdoptTransport(new H2H1LoopClientTransportStream(epoll, loop));
        return loop;
    }

    private static bool TryResolveTransport(HttpClientStream clientStream, out TlsStream? managed,
        out HttpStream? peekWrapper)
    {
        managed = null;
        peekWrapper = null;
        if (clientStream.TransportStream is not TlsStream tls)
            return false;
        if (tls.NegotiatedApplicationProtocol != SslApplicationProtocol.Http2)
            return false;

        Stream inner = tls.Inner;
        if (inner is HttpStream peek)
        {
            if (peek.TransportStream is not LinuxEpollStream epoll)
                return false;
            if (!epoll.CanPostToShard)
                return false;
            managed = tls;
            peekWrapper = peek;
            return true;
        }

        if (inner is LinuxEpollStream direct)
        {
            if (!direct.CanPostToShard)
                return false;
            managed = tls;
            return true;
        }

        return false;
    }

    private static async Task RestoreFallbackAsync(HttpClientStream clientStream, TlsStream managed,
        TlsStreamDetach detach, Stream raw, byte[] wrapperBuffered)
    {
        if (!ReferenceEquals(detach.Transport, raw))
            detach.ReplaceTransport(raw);
        if (wrapperBuffered.Length > 0)
            detach.PrependCiphertext(wrapperBuffered);
        var recordStream = new TlsRecordLayerStream(detach);
        clientStream.AdoptTransport(recordStream);
        await managed.DisposeAsync().ConfigureAwait(false);
    }
}
