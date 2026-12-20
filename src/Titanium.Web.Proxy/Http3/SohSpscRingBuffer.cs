using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Bounded single-producer/single-consumer ring buffer of pooled SOH byte[] slots (16 KiB,
///     matching <see cref="Http3Frame.RelayUnitBytes"/>). The producer copies each DATA slice into
///     a pre-rented slot and publishes it; the consumer takes, writes, and releases the slot back
///     for reuse. Backpressure is provided by two semaphores; head/tail advance with
///     <see cref="Volatile"/> writes so the single producer and single consumer never contend on
///     the same slot. All slots are returned to <see cref="ArrayPool{T}.Shared"/> (zeroed) on
///     <see cref="Dispose"/>.
/// </summary>
internal sealed class SohSpscRingBuffer : IDisposable
{
    private readonly byte[][] _buffers;
    private readonly int[] _lengths;
    private readonly int _mask;
    private readonly SemaphoreSlim _items;
    private readonly SemaphoreSlim _spaces;
    private readonly CancellationTokenSource _done = new();
    private int _head;
    private int _tail;
    private int _completed;
    private Exception? _error;

    public SohSpscRingBuffer(int capacity)
    {
        var cap = 1;
        while (cap < capacity)
            cap <<= 1;

        _mask = cap - 1;
        _buffers = new byte[cap][];
        _lengths = new int[cap];
        for (var i = 0; i < cap; i++)
            _buffers[i] = ArrayPool<byte>.Shared.Rent(Http3Frame.RelayUnitBytes);

        _items = new SemaphoreSlim(0, cap);
        _spaces = new SemaphoreSlim(cap, cap);
    }

    /// <summary>Producer: copies <paramref name="data"/> into the next free slot and publishes it.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.IsEmpty)
            return;

        if (Volatile.Read(ref _completed) != 0)
            throw _error ?? new InvalidOperationException("The upload ring buffer is completed.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _done.Token);
        await _spaces.WaitAsync(linked.Token).ConfigureAwait(false);

        if (Volatile.Read(ref _completed) != 0)
            throw _error ?? new InvalidOperationException("The upload ring buffer is completed.");

        var idx = _head & _mask;
        data.Span.CopyTo(_buffers[idx]);
        _lengths[idx] = data.Length;
        Volatile.Write(ref _head, _head + 1);
        _items.Release();
    }

    /// <summary>
    ///     Consumer: takes the next filled slot. Returns <see langword="null"/> once the producer has
    ///     completed and every slot has been drained. The caller must call <see cref="Release"/> after
    ///     consuming the returned buffer.
    /// </summary>
    public async ValueTask<(byte[] Buffer, int Length)?> ReadAsync(CancellationToken ct)
    {
        await _items.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _completed) != 0 && _items.CurrentCount == 0)
            return null;

        var idx = _tail & _mask;
        return (_buffers[idx], _lengths[idx]);
    }

    /// <summary>Consumer: returns the slot taken by <see cref="ReadAsync"/> for reuse.</summary>
    public void Release()
    {
        Volatile.Write(ref _tail, _tail + 1);
        _spaces.Release();
    }

    /// <summary>Signals the end of the stream. Wakes a blocked producer and the consumer.</summary>
    public void Complete(Exception? error)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;

        _error = error;
        _done.Cancel();
        _items.Release();
    }

    public void Dispose()
    {
        Complete(null);
        for (var i = 0; i < _buffers.Length; i++)
        {
            var buffer = _buffers[i];
            if (buffer != null)
            {
                Array.Clear(buffer, 0, buffer.Length);
                ArrayPool<byte>.Shared.Return(buffer);
                _buffers[i] = null!;
            }
        }

        _done.Dispose();
        _items.Dispose();
        _spaces.Dispose();
    }
}