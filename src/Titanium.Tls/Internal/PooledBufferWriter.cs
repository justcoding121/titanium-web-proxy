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

    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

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
