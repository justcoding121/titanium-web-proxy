using System;
using System.Buffers;

namespace Titanium.Tls;

/// <summary>
///     A reusable <see cref="IBufferWriter{T}"/> over a pooled array. The engine keeps one per handshake flight
///     instead of allocating a growing writer for every ClientHello. <see cref="Release"/> wipes and returns the array.
/// </summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>
{
    private const int MinimumSize = 1024;

    private byte[] _buffer = [];
    private int _written;

    /// <summary>
    /// The largest slab this writer will rent. A handshake flight is a few hundred bytes in the ordinary
    /// case, and a certificate chain is the only part that grows it. Keeping the ceiling at one pooled
    /// bucket means a flight never reaches the large object heap, whatever the peer sends.
    /// </summary>
    internal const int MaxLength = 65536;

    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    /// <summary>The written bytes as a mutable span, so a length prefix can be patched in place.</summary>
    internal Span<byte> MutableWrittenSpan => _buffer.AsSpan(0, _written);

    internal int WrittenCount => _written;

    internal void Clear()
    {
        if (_written > 0)
        {
            _buffer.AsSpan(0, _written).Clear();
            _written = 0;
        }
    }

    internal void Write(ReadOnlySpan<byte> value)
    {
        value.CopyTo(GetSpan(value.Length));
        Advance(value.Length);
    }

    internal void Release()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
            _buffer = [];
        }

        _written = 0;
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > _buffer.Length - _written)
        {
            throw new InvalidOperationException("Advanced past the end of the buffer.");
        }

        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Grow(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Grow(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void Grow(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        int need = sizeHint == 0 ? 1 : sizeHint;
        if (_buffer.Length - _written >= need)
        {
            return;
        }

        int size = _buffer.Length == 0 ? MinimumSize : _buffer.Length;
        while (size - _written < need)
        {
            size *= 2;
        }

        if (size > MaxLength)
        {
            // A flight this large could never be emitted: TlsOutput caps one advance well below this, and the
            // record protector caps a single record at 16 KiB. Refusing here keeps the pool out of the large
            // object heap rather than silently renting a slab the handshake cannot use.
            throw new InvalidOperationException("A handshake flight may not exceed " + MaxLength + " bytes.");
        }

        byte[] next = ArrayPool<byte>.Shared.Rent(size);
        if (_written > 0)
        {
            _buffer.AsSpan(0, _written).CopyTo(next);
        }

        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }

        _buffer = next;
    }
}
