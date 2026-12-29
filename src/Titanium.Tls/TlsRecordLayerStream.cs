using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Tls;

/// <summary>
/// A minimal record-layer stream over the protectors detached from a <see cref="TlsStream"/>.
/// It drops the handshake state machine and gates and is used only on the session-path fallback
/// when the inline reactor refuses the handoff.
/// </summary>
internal sealed class TlsRecordLayerStream : Stream
{
    // Largest ciphertext buffer this fallback will allocate on the small object heap. A combined
    // tail above this is streamed from the detach's memory instead of being copied into one array.
    private const int MaxCiphertextBuffer = 65_536;

    private readonly TlsStreamDetach _detach;
    private readonly TlsRecordProtector _read;
    private readonly TlsRecordProtector _write;
    private readonly Stream _transport;
    private readonly ReadOnlyMemory<byte> _plaintextTail;
    private int _plaintextTailOffset;
    private byte[]? _ciphertext;
    private int _ciphertextCount;
    private int _ciphertextUsed;
    private ReadOnlyMemory<byte> _pendingCiphertext;
    private int _pendingCiphertextOffset;
    private byte[]? _encrypt;
    private byte[]? _plaintext;
    private int _plaintextOffset;
    private int _plaintextLength;
    private bool _disposed;
    private bool _closeNotifySent;

    internal TlsRecordLayerStream(TlsStreamDetach detach)
    {
        ArgumentNullException.ThrowIfNull(detach);
        _detach = detach;
        _read = detach.Keys.Read;
        _write = detach.Keys.Write;
        _transport = detach.Transport;
        _plaintextTail = detach.PlaintextTail;
        ReadOnlyMemory<byte> tail = detach.CiphertextTail;
        if (!tail.IsEmpty)
        {
            if (tail.Length <= InboundBufferPool.BufferLength)
            {
                byte[] buffer = InboundBufferPool.Rent();
                tail.Span.CopyTo(buffer);
                _ciphertext = buffer;
                _ciphertextCount = tail.Length;
            }
            else if (tail.Length <= MaxCiphertextBuffer)
            {
                // io_uring read-ahead can push the combined tail past one record buffer. Size the
                // buffer to the full tail so the fallback decrypts it instead of throwing.
                byte[] buffer = new byte[tail.Length];
                tail.Span.CopyTo(buffer);
                _ciphertext = buffer;
                _ciphertextCount = tail.Length;
            }
            else
            {
                // Above the SOH ceiling, stream the tail through the pooled working buffer.
                _pendingCiphertext = tail;
            }
        }
    }

    private byte[] Ciphertext => _ciphertext ??= InboundBufferPool.Rent();

    private byte[] Encrypt => _encrypt ??= InboundBufferPool.Rent();

    /// <summary>The raw transport underneath the record layer, for the caller that half-closes it.</summary>
    internal Stream Transport => _transport;

    /// <summary>
    ///     Sends this side's TLS <c>close_notify</c> alert exactly once. The caller drives the
    ///     transport half-close (FIN) afterwards so a peer waiting for an orderly TLS end sees the
    ///     alert followed by EOF instead of a bare TCP FIN.
    /// </summary>
    internal async ValueTask ShutdownAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_closeNotifySent)
        {
            return;
        }

        _closeNotifySent = true;
        Span<byte> alert = stackalloc byte[2];
        alert[0] = 1;
        alert[1] = 0;
        int written = _write.Protect(21, alert, Encrypt);
        await _transport.WriteAsync(Encrypt.AsMemory(0, written)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override bool CanRead => !_disposed && _transport.CanRead;

    /// <inheritdoc />
    public override bool CanWrite => !_disposed && _transport.CanWrite;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0)
        {
            return 0;
        }

        int tail = DrainPlaintextTail(buffer);
        if (tail > 0)
        {
            return tail;
        }

        int buffered = DrainPlaintext(buffer);
        if (buffered > 0)
        {
            return buffered;
        }

        while (true)
        {
            if (TryReadRecord(buffer, out int produced))
            {
                if (produced > 0)
                {
                    return produced;
                }

                continue;
            }

            int read = FillCiphertext();
            if (read == 0)
            {
                return 0;
            }
        }
    }

    /// <inheritdoc />
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0)
        {
            return new ValueTask<int>(0);
        }

        int tail = DrainPlaintextTail(buffer.Span);
        if (tail > 0)
        {
            return new ValueTask<int>(tail);
        }

        int buffered = DrainPlaintext(buffer.Span);
        if (buffered > 0)
        {
            return new ValueTask<int>(buffered);
        }

        return ReadAsyncSlow(buffer, cancellationToken);
    }

    private async ValueTask<int> ReadAsyncSlow(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (TryReadRecord(buffer.Span, out int produced))
            {
                if (produced > 0)
                {
                    return produced;
                }

                continue;
            }

            int read = await FillCiphertextAsync(cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return 0;
            }
        }
    }

    private int FillCiphertext()
    {
        int pending = DrainPendingCiphertext();
        if (pending > 0)
        {
            return pending;
        }

        int read = _transport.Read(Ciphertext.AsSpan(_ciphertextCount));
        _ciphertextCount += read;
        return read;
    }

    private async ValueTask<int> FillCiphertextAsync(CancellationToken cancellationToken)
    {
        int pending = DrainPendingCiphertext();
        if (pending > 0)
        {
            return pending;
        }

        int read = await _transport.ReadAsync(Ciphertext.AsMemory(_ciphertextCount), cancellationToken).ConfigureAwait(false);
        _ciphertextCount += read;
        return read;
    }

    private int DrainPendingCiphertext()
    {
        int remaining = _pendingCiphertext.Length - _pendingCiphertextOffset;
        if (remaining <= 0)
        {
            return 0;
        }

        byte[] buffer = Ciphertext;
        int space = buffer.Length - _ciphertextCount;
        if (space == 0)
        {
            CompactCiphertext();
            space = buffer.Length - _ciphertextCount;
        }

        int count = remaining < space ? remaining : space;
        _pendingCiphertext.Span.Slice(_pendingCiphertextOffset, count).CopyTo(buffer.AsSpan(_ciphertextCount));
        _pendingCiphertextOffset += count;
        _ciphertextCount += count;
        return count;
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (!buffer.IsEmpty)
        {
            int count = buffer.Length < TlsRecordProtector.MaxPlaintext ? buffer.Length : TlsRecordProtector.MaxPlaintext;
            int written = _write.Protect(23, buffer[..count], Encrypt);
            _transport.Write(Encrypt.AsSpan(0, written));
            buffer = buffer[count..];
        }
    }

    /// <inheritdoc />
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        return WriteAsyncSlow(buffer, cancellationToken);
    }

    private async ValueTask WriteAsyncSlow(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        while (!buffer.IsEmpty)
        {
            int count = buffer.Length < TlsRecordProtector.MaxPlaintext ? buffer.Length : TlsRecordProtector.MaxPlaintext;
            int written = _write.Protect(23, buffer.Span[..count], Encrypt);
            await _transport.WriteAsync(Encrypt.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
            buffer = buffer[count..];
        }
    }

    /// <inheritdoc />
    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _transport.Flush();
    }

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _transport.FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_ciphertext is not null)
            {
                InboundBufferPool.Return(_ciphertext);
                _ciphertext = null;
            }

            if (_encrypt is not null)
            {
                InboundBufferPool.Return(_encrypt);
                _encrypt = null;
            }

            if (_plaintext is not null)
            {
                ArrayPool<byte>.Shared.Return(_plaintext, clearArray: true);
                _plaintext = null;
            }

            _detach.Dispose();
        }

        base.Dispose(disposing);
    }

    private int DrainPlaintextTail(Span<byte> destination)
    {
        int remaining = _plaintextTail.Length - _plaintextTailOffset;
        if (remaining <= 0)
        {
            return 0;
        }

        int count = remaining < destination.Length ? remaining : destination.Length;
        _plaintextTail.Span.Slice(_plaintextTailOffset, count).CopyTo(destination);
        _plaintextTailOffset += count;
        return count;
    }

    private int DrainPlaintext(Span<byte> destination)
    {
        int available = _plaintextLength - _plaintextOffset;
        if (available <= 0 || _plaintext is null)
        {
            return 0;
        }

        int count = available < destination.Length ? available : destination.Length;
        _plaintext.AsSpan(_plaintextOffset, count).CopyTo(destination);
        _plaintextOffset += count;
        if (_plaintextOffset == _plaintextLength)
        {
            _plaintextOffset = 0;
            _plaintextLength = 0;
        }

        return count;
    }

    private bool TryReadRecord(Span<byte> destination, out int produced)
    {
        produced = 0;
        int available = _ciphertextCount - _ciphertextUsed;
        if (available < TlsRecordProtector.HeaderLength)
        {
            CompactCiphertext();
            return false;
        }

        byte[] ciphertext = Ciphertext;
        int recordLength = (ciphertext[_ciphertextUsed + 3] << 8) | ciphertext[_ciphertextUsed + 4];
        if (recordLength > TlsRecordProtector.MaxCiphertext)
        {
            throw new InvalidOperationException(nameof(TlsRecordAlert.RecordOverflow));
        }

        int total = TlsRecordProtector.HeaderLength + recordLength;
        if (available < total)
        {
            CompactCiphertext();
            return false;
        }

        Span<byte> record = ciphertext.AsSpan(_ciphertextUsed, total);
        RecordResult result = _read.TryUnprotect(record);
        _ciphertextUsed += total;
        if (!result.Success)
        {
            throw new InvalidOperationException(result.Alert.ToString());
        }

        if (result.ContentType != 23 || result.ContentLength == 0)
        {
            return true;
        }

        int length = result.ContentLength;
        Span<byte> plain = record.Slice(result.ContentOffset, length);
        int count = length < destination.Length ? length : destination.Length;
        plain[..count].CopyTo(destination);
        produced = count;
        if (count < length)
        {
            StashPlaintext(plain[count..]);
        }

        return true;
    }

    private void StashPlaintext(ReadOnlySpan<byte> plaintext)
    {
        byte[] buffer = _plaintext ??= ArrayPool<byte>.Shared.Rent(TlsRecordProtector.MaxPlaintext);
        plaintext.CopyTo(buffer);
        _plaintextOffset = 0;
        _plaintextLength = plaintext.Length;
    }

    private void CompactCiphertext()
    {
        if (_ciphertextUsed == 0)
        {
            return;
        }

        int remaining = _ciphertextCount - _ciphertextUsed;
        if (remaining > 0)
        {
            Buffer.BlockCopy(Ciphertext, _ciphertextUsed, Ciphertext, 0, remaining);
        }

        _ciphertextCount = remaining;
        _ciphertextUsed = 0;
    }
}
