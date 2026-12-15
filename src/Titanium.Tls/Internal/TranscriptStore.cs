using System;
using System.Buffers;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// Handshake transcript (RFC 8446 section 4.4.1). The running hash is incremental.
/// After HelloRetryRequest, <see cref="ReplaceWithMessageHash"/> substitutes the first ClientHello.
/// </summary>
internal sealed class TranscriptStore : IDisposable
{
    internal const int MaxTranscriptBytes = 256 * 1024;

    /// <summary>
    /// The largest joined transcript that is hashed on the stack instead of through the shared array pool. A PSK
    /// binder covers the ClientHello, which is a few hundred bytes, so the join a resume needs never leaves the stack.
    /// </summary>
    internal const int StackJoinBytes = 8 * 1024;

    private const int InitialBytes = 4096;

    private HashAlgorithmName _hash;
    private int _hashLength;
    private byte[] _buffer;
    private int _length;
    private IncrementalHash _running;
    private bool _disposed;

    internal TranscriptStore(HashAlgorithmName hash)
    {
        _hashLength = TlsHkdf.HashLength(hash);
        _hash = hash;
        _buffer = ArrayPool<byte>.Shared.Rent(InitialBytes);
        _running = IncrementalHash.CreateHash(hash);
    }

    internal int Length => _length;

    internal void Retarget(HashAlgorithmName hash)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hash == hash)
        {
            return;
        }

        _hash = hash;
        _hashLength = TlsHkdf.HashLength(hash);
        _running.Dispose();
        _running = IncrementalHash.CreateHash(hash);
        if (_length > 0)
        {
            _running.AppendData(_buffer.AsSpan(0, _length));
        }
    }

    internal void Append(ReadOnlySpan<byte> message)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (message.Length == 0)
        {
            return;
        }

        if ((long)_length + message.Length > MaxTranscriptBytes)
        {
            throw new InvalidOperationException("Handshake transcript exceeded 256 KiB.");
        }

        Ensure(_length + message.Length);
        message.CopyTo(_buffer.AsSpan(_length));
        _length += message.Length;
        _running.AppendData(message);
    }

    internal void CurrentHash(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length < _hashLength)
        {
            throw new ArgumentException("Destination is shorter than the hash.", nameof(destination));
        }

        _running.GetCurrentHash(destination[.._hashLength]);
    }

    internal void HashWith(ReadOnlySpan<byte> extra, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((long)_length + extra.Length > MaxTranscriptBytes)
        {
            throw new InvalidOperationException("Handshake transcript exceeded 256 KiB.");
        }

        int total = _length + extra.Length;

        // The joined bytes are public handshake messages, so the copy needs no clear on return. A binder check that
        // zeroed and returned a full-transcript rental cleared 256 KiB to hash it, which is the whole cost of the
        // hash it was preparing for. A ClientHello-sized transcript, which is what a binder covers, is joined on the
        // stack instead of leaving for the shared pool at all.
        if (total <= StackJoinBytes)
        {
            Span<byte> joined = stackalloc byte[total];
            _buffer.AsSpan(0, _length).CopyTo(joined);
            extra.CopyTo(joined[_length..]);
            Hash(joined, destination);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            _buffer.AsSpan(0, _length).CopyTo(rented);
            extra.CopyTo(rented.AsSpan(_length));
            Hash(rented.AsSpan(0, total), destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal void ReplaceWithMessageHash()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Span<byte> hash = stackalloc byte[48];
        CurrentHash(hash[.._hashLength]);
        Ensure(4 + _hashLength);
        _buffer[0] = 254;
        _buffer[1] = 0;
        _buffer[2] = 0;
        _buffer[3] = (byte)_hashLength;
        hash[.._hashLength].CopyTo(_buffer.AsSpan(4));
        CryptographicOperations.ZeroMemory(_buffer.AsSpan(4 + _hashLength, _buffer.Length - (4 + _hashLength)));
        _length = 4 + _hashLength;
        _running.Dispose();
        _running = IncrementalHash.CreateHash(_hash);
        _running.AppendData(_buffer.AsSpan(0, _length));
    }

    internal ReadOnlySpan<byte> Bytes => _buffer.AsSpan(0, _length);

    internal void DropRawBytes()
    {
        if (_buffer.Length == 0)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, _length));
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        _buffer = [];
        _length = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_buffer.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, _length));
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }

        _running.Dispose();
        _buffer = [];
        _length = 0;
    }

    private void Ensure(int size)
    {
        if (_buffer.Length >= size)
        {
            return;
        }

        int next = _buffer.Length == 0 ? InitialBytes : _buffer.Length;
        while (next < size)
        {
            next = Math.Min(next * 2, MaxTranscriptBytes);
        }

        byte[] grown = ArrayPool<byte>.Shared.Rent(next);
        if (_length > 0)
        {
            _buffer.AsSpan(0, _length).CopyTo(grown);
        }

        if (_buffer.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, _length));
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }

        _buffer = grown;
    }

    private void Hash(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (destination.Length < _hashLength)
        {
            throw new ArgumentException("Destination is shorter than the hash.", nameof(destination));
        }

        if (_hash == HashAlgorithmName.SHA256)
        {
            SHA256.HashData(data, destination[.._hashLength]);
            return;
        }

        SHA384.HashData(data, destination[.._hashLength]);
    }
}
