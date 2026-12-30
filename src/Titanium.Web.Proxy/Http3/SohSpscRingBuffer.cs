using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Bounded single-producer/single-consumer ring of small (SOH) rented buffers for the
///     H3 upload path. Slots are rented lazily on first write and returned by the consumer
///     (or by <see cref="Dispose"/> for slots still in the ring). A single unbounded item
///     semaphore signals the consumer; a bounded space semaphore provides producer backpressure;
///     a separate <c>_completed</c> flag (not a completion permit) signals the end of the stream.
/// </summary>
internal sealed class SohSpscRingBuffer : IDisposable
{
    private readonly int _capacity;
    private readonly (byte[]? Buffer, int Length)[] _slots;
    private readonly SemaphoreSlim _space;
    private readonly SemaphoreSlim _items;
    private readonly CancellationTokenSource _completeCts = new();
    private int _head;
    private int _tail;
    private int _completed;
    private Exception? _error;
    private int _disposed;

    public SohSpscRingBuffer(int capacity)
    {
        _capacity = capacity;
        _slots = new (byte[]? Buffer, int Length)[capacity];
        _space = new SemaphoreSlim(capacity, capacity);
        _items = new SemaphoreSlim(0);
    }

    /// <summary>
    ///     Writes <paramref name="data"/> as one or more <see cref="Http3Frame.RelayUnitBytes"/> slots,
    ///     renting each slot lazily on first use. A frame larger than one slot is sliced so it never
    ///     overflows a slot.
    /// </summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.IsEmpty)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _completeCts.Token);
        var token = linked.Token;
        var remaining = data;
        while (!remaining.IsEmpty)
        {
            if (Volatile.Read(ref _completed) != 0)
                return;

            try
            {
                await _space.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                // Completion (not caller cancellation) unblocked us: stop silently.
                if (Volatile.Read(ref _completed) != 0)
                    return;
                throw;
            }

            if (Volatile.Read(ref _completed) != 0)
            {
                _space.Release();
                return;
            }

            var sliceLength = Math.Min(Http3Frame.RelayUnitBytes, remaining.Length);
            var index = Volatile.Read(ref _tail) % _capacity;
            var buffer = _slots[index].Buffer;
            if (buffer is null)
                buffer = ArrayPool<byte>.Shared.Rent(Http3Frame.RelayUnitBytes);
            remaining.Span.Slice(0, sliceLength).CopyTo(buffer);
            _slots[index] = (buffer, sliceLength);
            Volatile.Write(ref _tail, _tail + 1);
            _items.Release();
            remaining = remaining.Slice(sliceLength);
        }
    }

    /// <summary>
    ///     Reads the next slot, or returns <see langword="null"/> once the ring is drained and completed.
    ///     The empty/completion test uses index equality (<c>_tail == _head</c>), never a semaphore count.
    /// </summary>
    public async ValueTask<(byte[] Buffer, int Length)?> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            await _items.WaitAsync(ct);

            if (Volatile.Read(ref _tail) == Volatile.Read(ref _head))
            {
                if (Volatile.Read(ref _completed) != 0)
                {
                    var error = _error;
                    if (error != null)
                        throw error;
                    return null;
                }

                // Spurious wake on an empty, still-open ring: loop again.
                continue;
            }

            var index = Volatile.Read(ref _head) % _capacity;
            var slot = _slots[index];
            var buffer = slot.Buffer!;
            _slots[index] = default;
            Volatile.Write(ref _head, _head + 1);
            _space.Release();
            return (buffer, slot.Length);
        }
    }

    /// <summary>
    ///     Non-blocking drain of the next ready slot. Returns <see langword="false"/> when no slot is
    ///     currently published (empty ring, or the producer has not yet released the item permit).
    ///     Mirrors <see cref="ReadAsync"/>'s slot ownership: the caller owns the returned buffer and
    ///     must clear and return it to <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    internal bool TryRead(out (byte[] Buffer, int Length) slot)
    {
        if (Volatile.Read(ref _tail) == Volatile.Read(ref _head) || !_items.Wait(0, CancellationToken.None))
        {
            slot = default;
            return false;
        }

        var index = Volatile.Read(ref _head) % _capacity;
        var entry = _slots[index];
        var buffer = entry.Buffer!;
        _slots[index] = default;
        Volatile.Write(ref _head, _head + 1);
        _space.Release();
        slot = (buffer, entry.Length);
        return true;
    }

    /// <summary>
    ///     Marks the stream complete and unblocks a producer waiting on the space semaphore.
    ///     Idempotent; the first caller's error (if any) is the one surfaced to the consumer.
    /// </summary>
    public void Complete(Exception? error)
    {
        if (error != null)
            Interlocked.CompareExchange(ref _error, error, null);
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;

        _completeCts.Cancel();
        _items.Release();
    }

    /// <summary>
    ///     Returns any slots still in the ring (zeroing their plaintext) and releases the semaphores.
    ///     The caller must have already completed the ring and awaited both producer and consumer.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Complete(null);

        var head = Volatile.Read(ref _head);
        var tail = Volatile.Read(ref _tail);
        for (var i = head; i < tail; i++)
        {
            var slot = _slots[i % _capacity];
            if (slot.Buffer != null)
            {
                Array.Clear(slot.Buffer, 0, slot.Length);
                ArrayPool<byte>.Shared.Return(slot.Buffer);
            }
            _slots[i % _capacity] = default;
        }

        _space.Dispose();
        _items.Dispose();
        _completeCts.Dispose();
    }
}
