using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Single dedicated writer for one HTTP/2 socket direction. Producers enqueue already-framed
///     rented buffers; one background task drains the channel, optionally coalescing contiguous
///     writes into one <see cref="System.IO.Stream.WriteAsync(System.ReadOnlyMemory{byte}, CancellationToken)" />
///     to cut syscalls.
///     <para>
///         When constructed without a lock the drain is the exclusive socket writer (exclusive drain model):
///         it never takes a lock around <c>WriteAsync</c>. Pass a <see cref="SemaphoreSlim" /> only
///         when mixed direct-locked writes still exist on the same stream (client MITM path).
///     </para>
/// </summary>
internal sealed class Http2FrameWriter : IAsyncDisposable
{
    // One TLS batch: four records seal into a single 64 KiB send. A larger flatten rents from
    // the large-object heap on every body. Frames that do not fit stay for the next write.
    private const int CoalesceByteBudget = 64 * 1024;
    private const int CoalesceMaxFrames = 64;

    internal const int MaxQueuedFrames = 512;

    // A queued batch that already fills half the coalesce budget is one TLS record group on its own:
    // copying it into a third rented buffer to append a small sibling writes more bytes than it saves
    // and delays the head behind a 64 KiB memcpy. Such a head goes straight to the socket.
    private const int DirectWriteBytes = CoalesceByteBudget / 2;

    // Watermark thresholds for Metrics (sparse samples on crossing only — not every enqueue).
    private const int WatermarkSoft = 64;
    private const int WatermarkWarn = 256;
    private const int WatermarkCritical = 1024;

    private readonly Channel<FrameItem>? channel;
    private readonly System.IO.Stream output;
    private readonly SemaphoreSlim? writeLock;
    private readonly CancellationTokenSource cts = new();
    private readonly Task drainTask = Task.CompletedTask;
    // Inline drain: used when the socket is owned by a Linux epoll stream. The producing thread drains
    // the ring itself, so a frame write never hops onto a ThreadPool worker.
    private readonly bool inlineDrain;
    private readonly System.Threading.Lock inlineGate = new();
    private readonly TaskCompletionSource? inlineDone;
    private FrameItem[]? inlineRing;
    private int inlineHead;
    private int inlineCount;
    private bool inlineDraining;
    private TaskCompletionSource? inlineIdle;
    // SingleReader drain: reuse coalesce scratch (avoids new FrameItem[64] under multiplex).
    private readonly FrameItem[] coalesceItems = new FrameItem[CoalesceMaxFrames];
    private int disposed;
    private int faulted;
    private Exception? writerFault;
    private int pendingFrames;
    private int _socketOwner;
    private int highWaterMark;
    private int watermarkTierCrossed; // bit0=soft, bit1=warn, bit2=critical (per writer lifetime)
    private int rentReturns;
    private TaskCompletionSource? spaceWaiter;
    private Action<Exception>? faultHandler;

    public Http2FrameWriter(System.IO.Stream output, SemaphoreSlim? writeLock = null)
        : this(output, writeLock, DetectInlineDrain(output))
    {
    }

    private static bool DetectInlineDrain(System.IO.Stream output)
    {
        if (!OperatingSystem.IsLinux())
            return false;
        var transport = output is HttpStream httpStream ? httpStream.Transport : output;
        return LinuxEpollStream.FindOwner(transport) != null;
    }

    internal Http2FrameWriter(System.IO.Stream output, SemaphoreSlim? writeLock, bool inlineDrain)
    {
        this.output = output;
        this.writeLock = writeLock;
        this.inlineDrain = inlineDrain;
        if (inlineDrain)
        {
            inlineDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return;
        }

        channel = Channel.CreateUnbounded<FrameItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            // Keep synchronous continuations off: EnqueueRented runs under the origin writeLock, and
            // draining synchronously under that lock measured slower.
            AllowSynchronousContinuations = false
        });
        // A cancelable token makes SingleConsumerUnboundedChannel allocate a WaitingReadAsyncOperation
        // on every empty wake. Complete the writer once; the drain waits with CancellationToken.None
        // and reuses the cached waiter. Dispose still cancels in-flight writes via cts.Token.
        cts.Token.UnsafeRegister(static state => ((ChannelWriter<FrameItem>)state!).TryComplete(), channel.Writer);
        drainTask = Task.Run(() => DrainAsync(cts.Token), cts.Token);
    }

    /// <summary>Frames currently sitting in the channel (approximate; for tests/metrics).</summary>
    public int PendingFrameCount => Volatile.Read(ref pendingFrames);

    /// <summary>Peak pending depth observed on this writer.</summary>
    public int HighWaterMark => Volatile.Read(ref highWaterMark);

    /// <summary>Rented buffers this writer returned to <see cref="ArrayPool{T}.Shared" /> (tests assert no leak).</summary>
    internal int RentReturns => Volatile.Read(ref rentReturns);

    /// <summary>The fault that aborted this writer, if any (queue limit breach).</summary>
    internal Exception? WriterFault => Volatile.Read(ref writerFault);

    /// <summary>
    ///     Registers the callback invoked synchronously when this writer faults (queue limit breach).
    ///     If the writer already faulted, the callback runs immediately.
    /// </summary>
    internal void AttachFaultHandler(Action<Exception> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (Interlocked.CompareExchange(ref faultHandler, handler, null) != null)
            throw new InvalidOperationException("A fault handler is already attached to this frame writer.");
        if (Volatile.Read(ref writerFault) is { } fault)
            handler(fault);
    }

    /// <summary>
    ///     Enqueues a rented buffer for write. Ownership transfers; the buffer is returned to
    ///     <see cref="ArrayPool{T}.Shared" /> after the write (or on writer fault/dispose).
    /// </summary>
    public void EnqueueRented(byte[] rented, int length) =>
        EnqueueRented(rented, length, flushImmediately: false);

    /// <summary>
    ///     Enqueues a rented buffer for write. Ownership transfers; the buffer is returned to
    ///     <see cref="ArrayPool{T}.Shared" /> after the write (or on writer fault/dispose).
    ///     <paramref name="flushImmediately" /> skips the coalesce spin for a buffer that already
    ///     holds a complete response.
    /// </summary>
    public void EnqueueRented(byte[] rented, int length, bool flushImmediately) =>
        EnqueueRentedSlice(rented, 0, length, flushImmediately);

    /// <summary>
    ///     Notified once the batch carrying it has been written (or abandoned). Producers that hand a
    ///     ping-pong buffer over with <see cref="EnqueueRentedSlice" /> use this to learn when the slot is
    ///     reusable, with no per-batch task.
    /// </summary>
    internal interface IBatchWriteCompletion
    {
        void OnBatchWritten();
    }

    /// <summary>
    ///     Enqueues an already-framed region starting at <paramref name="offset"/>. Producers that stamp a
    ///     frame header in front of a payload they already own use this to hand the same buffer over with
    ///     no payload copy; the whole array still returns to <see cref="ArrayPool{T}.Shared" /> once written.
    ///     <para>
    ///         <paramref name="completeBatch" /> marks a buffer that is already one complete TLS record group
    ///         (the bulk body pump frames two TLS-aligned DATA frames per slot). The drain writes such a
    ///         batch on its own instead of copying it into a third buffer to append a small sibling.
    ///     </para>
    ///     <para>
    ///         <paramref name="completion" /> is signalled after the write and after the buffer returns to
    ///         the pool. A batch with a completion is never coalesced, because appending it into another
    ///         rent would leave its owner waiting for a write it does not own.
    ///     </para>
    /// </summary>
    public void EnqueueRentedSlice(byte[] rented, int offset, int length, bool flushImmediately = false,
        bool completeBatch = false, IBatchWriteCompletion? completion = null)
    {
        if (inlineDrain)
        {
            EnqueueInline(new FrameItem(rented, offset, length, flushImmediately, completeBatch, completion), flush: true);
            return;
        }

        EnqueueChannel(rented, offset, length, flushImmediately, completeBatch, completion);
    }

    /// <summary>
    ///     Enqueues a frame without starting the inline drain. The caller runs <see cref="FlushInline" />
    ///     after releasing any lock it holds, so no lock is held across socket/TLS I/O.
    /// </summary>
    internal void EnqueueRentedDeferred(byte[] rented, int offset, int length, bool flushImmediately = false,
        bool completeBatch = false, IBatchWriteCompletion? completion = null)
    {
        if (inlineDrain)
        {
            EnqueueInline(new FrameItem(rented, offset, length, flushImmediately, completeBatch, completion), flush: false);
            return;
        }

        EnqueueChannel(rented, offset, length, flushImmediately, completeBatch, completion);
    }

    /// <summary>
    ///     Drains frames queued on an inline-drain writer on the calling thread. No-op on the channel path.
    ///     The inline gate is a leaf lock held only for ring push/pop and is never held across I/O.
    /// </summary>
    internal void FlushInline()
    {
        if (!inlineDrain)
            return;

        lock (inlineGate)
        {
            if (inlineDraining || inlineCount == 0 || Volatile.Read(ref faulted) != 0)
                return;
            inlineDraining = true;
        }

        DrainInline();
    }

    private void EnqueueChannel(byte[] rented, int offset, int length, bool flushImmediately, bool completeBatch,
        IBatchWriteCompletion? completion)
    {
        if (disposed != 0 || Volatile.Read(ref faulted) != 0)
        {
            AbandonBatch(rented, completion);
            return;
        }

        // A complete batch on an idle writer skips the channel and the drain thread: the caller writes it
        // straight to the socket under socket ownership, preserving enqueue order against any later frame
        // (the drain cannot write until ownership is released, and TryOwnSocket refuses while frames queue).
        if (completeBatch && TryOwnSocket())
        {
            var item = new FrameItem(rented, offset, length, flushImmediately, completeBatch, completion);
            _ = WriteInlineAsync(item);
            return;
        }

        var depth = Interlocked.Increment(ref pendingFrames);
        if (depth > MaxQueuedFrames)
        {
            Interlocked.Decrement(ref pendingFrames);
            Fault(new IOException("HTTP/2 outbound frame queue limit exceeded (stalled peer)."));
            AbandonBatch(rented, completion);
            return;
        }

        ObserveDepth(depth);

        if (!channel!.Writer.TryWrite(new FrameItem(rented, offset, length, flushImmediately, completeBatch,
                completion)))
        {
            // The writer completed while this batch was being built (dispose raced the enqueue).
            Interlocked.Decrement(ref pendingFrames);
            AbandonBatch(rented, completion);
        }
    }

    private void EnqueueInline(FrameItem item, bool flush)
    {
        if (disposed != 0 || Volatile.Read(ref faulted) != 0)
        {
            AbandonBatch(item.Buffer!, item.Completion);
            return;
        }

        Exception? fault = null;
        var abandoned = false;
        lock (inlineGate)
        {
            if (disposed != 0 || Volatile.Read(ref faulted) != 0)
            {
                abandoned = true;
            }
            else if (inlineCount >= MaxQueuedFrames)
            {
                fault = new IOException("HTTP/2 outbound frame queue limit exceeded (stalled peer).");
                abandoned = true;
            }
            else
            {
                PushInline(item);
                ObserveDepth(Interlocked.Increment(ref pendingFrames));
            }
        }

        if (fault != null)
            Fault(fault);

        if (abandoned)
        {
            AbandonBatch(item.Buffer!, item.Completion);
            return;
        }

        if (flush)
            FlushInline();
    }

    private void PushInline(FrameItem item)
    {
        var ring = inlineRing;
        if (ring == null)
        {
            ring = new FrameItem[16];
            inlineRing = ring;
        }
        else if (inlineCount == ring.Length)
        {
            var grown = new FrameItem[Math.Min(ring.Length * 2, MaxQueuedFrames)];
            for (var i = 0; i < inlineCount; i++)
                grown[i] = ring[(inlineHead + i) % ring.Length];
            inlineRing = grown;
            ring = grown;
            inlineHead = 0;
        }

        ring[(inlineHead + inlineCount) % ring.Length] = item;
        inlineCount++;
    }

    private FrameItem DequeueInlineLocked()
    {
        var ring = inlineRing!;
        var item = ring[inlineHead];
        ring[inlineHead] = default;
        inlineHead = (inlineHead + 1) % ring.Length;
        inlineCount--;
        if (inlineCount == 0)
            inlineHead = 0;
        ReleasePendingFrame();
        return item;
    }

    private bool TryTakeBatchInline(out int count, out int total)
    {
        var items = coalesceItems;
        lock (inlineGate)
        {
            if (inlineCount == 0)
            {
                count = 0;
                total = 0;
                return false;
            }

            var head = DequeueInlineLocked();
            items[0] = head;
            count = 1;
            total = head.Length;

            if (!head.CompleteBatch && head.Completion == null && head.Length < DirectWriteBytes)
            {
                var ring = inlineRing!;
                while (count < CoalesceMaxFrames && inlineCount > 0)
                {
                    var next = ring[inlineHead];
                    if (next.Completion != null || next.CompleteBatch)
                        break;
                    if (total + next.Length > CoalesceByteBudget)
                        break;
                    items[count++] = DequeueInlineLocked();
                    total += next.Length;
                }
            }
        }

        return true;
    }

    private void DrainInline()
    {
        var cancellationToken = cts.Token;
        while (true)
        {
            if (!TryTakeBatchInline(out var count, out var total))
            {
                if (TryFinishInline())
                    return;
                continue;
            }

            var writeVt = WriteInlineBatchAsync(coalesceItems, count, total, cancellationToken);
            if (writeVt.IsCompletedSuccessfully)
            {
                writeVt.GetAwaiter().GetResult();
                if (count == 1)
                    coalesceItems[0] = default;
                continue;
            }

            _ = ContinueDrainInlineAsync(writeVt);
            return;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ContinueDrainInlineAsync(ValueTask pending)
    {
        var cancellationToken = cts.Token;
        try
        {
            await pending.ConfigureAwait(false);
            while (true)
            {
                if (Volatile.Read(ref faulted) != 0)
                {
                    AbortInline();
                    return;
                }

                if (TryTakeBatchInline(out var count, out var total))
                {
                    await WriteInlineBatchAsync(coalesceItems, count, total, cancellationToken).ConfigureAwait(false);
                    if (count == 1)
                        coalesceItems[0] = default;
                    continue;
                }

                if (TryFinishInline())
                    return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AbortInline();
        }
        catch (Exception ex)
        {
            Fault(ex);
            AbortInline();
        }
    }

    private bool TryFinishInline()
    {
        TaskCompletionSource? idle;
        TaskCompletionSource? done = null;
        lock (inlineGate)
        {
            if (inlineCount > 0 && Volatile.Read(ref faulted) == 0 && disposed == 0)
                return false;
            inlineDraining = false;
            idle = inlineIdle;
            inlineIdle = null;
            if (disposed != 0)
                done = inlineDone;
        }

        idle?.TrySetResult();
        done?.TrySetResult();
        return true;
    }

    private void AbortInline()
    {
        var leftovers = TakeInlineLeftovers();
        if (leftovers != null)
        {
            foreach (var item in leftovers)
            {
                ReleaseBatchBuffer(item);
                item.Completion?.OnBatchWritten();
            }
        }

        TaskCompletionSource? idle;
        TaskCompletionSource? done = null;
        lock (inlineGate)
        {
            inlineDraining = false;
            idle = inlineIdle;
            inlineIdle = null;
            if (Volatile.Read(ref writerFault) != null || disposed != 0)
                done = inlineDone;
        }

        idle?.TrySetResult();
        done?.TrySetResult();
    }

    private List<FrameItem>? TakeInlineLeftovers()
    {
        lock (inlineGate)
        {
            if (inlineCount == 0)
                return null;
            var list = new List<FrameItem>(inlineCount);
            while (inlineCount > 0)
                list.Add(DequeueInlineLocked());
            return list;
        }
    }

    private ValueTask WriteInlineBatchAsync(FrameItem[] items, int count, int total,
        CancellationToken cancellationToken)
    {
        if (count == 1)
            return WriteItemAsync(items[0], cancellationToken);

        if (items[0].Buffer!.Length >= items[0].Offset + total)
            return WriteAppendBatchInlineAsync(items, count, total, cancellationToken);

        return WriteFlattenedBatchInlineAsync(items, count, total, cancellationToken);
    }

    private async ValueTask WriteAppendBatchInlineAsync(FrameItem[] items, int count, int total,
        CancellationToken cancellationToken)
    {
        var head = items[0];
        try
        {
            AppendIntoFirst(items, count, head);
            await WriteLockedAsync(head.Buffer!.AsMemory(head.Offset, total), cancellationToken)
                .ConfigureAwait(false);
            if (head.FlushImmediately)
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            for (var i = 0; i < count; i++)
                ReleaseCollected(items, i);
            head.Completion?.OnBatchWritten();
        }
    }

    private async ValueTask WriteFlattenedBatchInlineAsync(FrameItem[] items, int count, int total,
        CancellationToken cancellationToken)
    {
        var head = items[0];
        try
        {
            await WriteFlattenedAsync(items, count, total, cancellationToken).ConfigureAwait(false);
            if (head.FlushImmediately)
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            for (var i = 0; i < count; i++)
                ReleaseCollected(items, i);
            head.Completion?.OnBatchWritten();
        }
    }

    private void ObserveDepth(int depth)
    {
        var hw = highWaterMark;
        if (depth > hw)
            Interlocked.CompareExchange(ref highWaterMark, depth, hw);

        ObserveWatermarkCrossing(depth);
    }

    private void ReleasePendingFrame()
    {
        var depth = Interlocked.Decrement(ref pendingFrames);
        if (depth < MaxQueuedFrames)
            SignalSpaceAvailable();
    }

    private void SignalSpaceAvailable()
    {
        var waiter = Interlocked.Exchange(ref spaceWaiter, null);
        waiter?.TrySetResult();
    }

    private async ValueTask<bool> WaitForQueueSpaceAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (disposed != 0)
                return false;
            ThrowIfFaulted();

            if (Volatile.Read(ref pendingFrames) < MaxQueuedFrames)
                return true;

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var existing = Interlocked.CompareExchange(ref spaceWaiter, waiter, null);
            if (existing != null)
                waiter = existing;

            // Double-check after publishing the waiter: the drain may free a slot, or dispose/fault
            // may wake waiters, between the depth check and the exchange above. Re-reading terminal
            // state and depth here (and looping) closes that missed-wakeup window.
            if (disposed != 0)
                return false;
            ThrowIfFaulted();

            if (Volatile.Read(ref pendingFrames) < MaxQueuedFrames)
                continue;

            await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Fault(Exception fault)
    {
        if (Interlocked.CompareExchange(ref writerFault, fault, null) != null)
            return;

        Volatile.Write(ref faulted, 1);
        // Complete with the fault so the drain surfaces the IOException, then cancel to abort a
        // write stuck on a stalled peer so the drain can release and return every queued rent.
        channel?.Writer.TryComplete(fault);
        SignalSpaceAvailable();
        inlineDone?.TrySetResult();
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync already cancelled and disposed the token source.
        }

        var handler = Volatile.Read(ref faultHandler);
        if (handler != null)
        {
            try
            {
                handler(fault);
            }
            catch
            {
                // A teardown observer must not disrupt fault propagation to the drain task.
            }
        }
    }

    private void ThrowIfFaulted()
    {
        if (Volatile.Read(ref writerFault) is { } fault)
            ExceptionDispatchInfo.Capture(fault).Throw();
    }

    /// <summary>
    ///     Drops a batch that will never be written. A batch with a completion keeps its buffer — its owner
    ///     refills that exact slot on the callback — and a plain rent goes back to the shared pool.
    /// </summary>
    private void AbandonBatch(byte[] rented, IBatchWriteCompletion? completion)
    {
        if (completion == null)
            ReturnRent(rented);
        completion?.OnBatchWritten();
    }

    private void ReturnRent(byte[] rented)
    {
        Http2WireBufferPool.Shared.Return(rented);
        Interlocked.Increment(ref rentReturns);
    }

    /// <summary>
    ///     Copies two already-framed spans into one rented buffer and enqueues that buffer once,
    ///     so HEADERS and DATA cannot race each other onto the socket.
    /// </summary>
    public void EnqueueCopiedPair(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, bool flushImmediately = false)
    {
        var length = first.Length + second.Length;
        var rented = Http2WireBufferPool.Shared.Rent(Math.Max(length, 1));
        first.CopyTo(rented);
        second.CopyTo(rented.AsSpan(first.Length));
        EnqueueRented(rented, length, flushImmediately);
    }

    /// <summary>
    /// Writes an already-framed batch straight to the socket when the drain is idle.
    /// A busy writer copies the batch onto the channel so frame order stays the enqueue order.
    /// Callers must not hold this writer's socket lock.
    /// <para>
    ///     Hot paths hand an owned rent over with <see cref="EnqueueRentedSlice" /> (and, for the bulk
    ///     body pump, a <see cref="IBatchWriteCompletion" />) instead, so a busy drain never pays this
    ///     extra rent and memcpy. This overload remains for callers whose batch is a scratch span.
    /// </para>
    /// </summary>
    internal async ValueTask SubmitAsync(ReadOnlyMemory<byte> framed, bool flush, CancellationToken cancellationToken)
    {
        if (framed.Length == 0)
            return;

        if (TryOwnSocket())
        {
            try
            {
                await WriteLockedAsync(framed, cancellationToken).ConfigureAwait(false);
                if (flush)
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            finally
            {
                ReleaseSocket();
            }
        }

        if (inlineDrain)
        {
            var inlineCopy = Http2WireBufferPool.Shared.Rent(framed.Length);
            framed.Span.CopyTo(inlineCopy);
            EnqueueInline(new FrameItem(inlineCopy, 0, framed.Length, flush), flush: true);
            return;
        }

        await EnqueueCopyAsync(framed, flush, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EnqueueCopyAsync(ReadOnlyMemory<byte> framed, bool flush,
        CancellationToken cancellationToken)
    {
        var copy = Http2WireBufferPool.Shared.Rent(framed.Length);
        framed.Span.CopyTo(copy);

        bool queued;
        try
        {
            queued = await TryEnqueueCopyAsync(copy, framed.Length, flush, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReturnRent(copy);
            throw;
        }

        if (!queued)
            ReturnRent(copy);
    }

    private async ValueTask<bool> TryEnqueueCopyAsync(byte[] copy, int length, bool flush,
        CancellationToken cancellationToken)
    {
        if (disposed != 0)
            return false;
        ThrowIfFaulted();

        while (true)
        {
            var depth = Interlocked.Increment(ref pendingFrames);
            if (depth <= MaxQueuedFrames)
            {
                ObserveDepth(depth);
                if (channel!.Writer.TryWrite(new FrameItem(copy, 0, length, flush)))
                    return true;
            }

            Interlocked.Decrement(ref pendingFrames);

            if (disposed != 0)
                return false;

            if (!await WaitForQueueSpaceAsync(cancellationToken).ConfigureAwait(false))
                return false;
        }
    }

    private bool TryOwnSocket()
    {
        if (Volatile.Read(ref pendingFrames) != 0 || disposed != 0 || Volatile.Read(ref faulted) != 0)
            return false;

        if (Interlocked.CompareExchange(ref _socketOwner, 1, 0) != 0)
            return false;

        if (Volatile.Read(ref pendingFrames) != 0 || disposed != 0 || Volatile.Read(ref faulted) != 0)
        {
            Volatile.Write(ref _socketOwner, 0);
            return false;
        }

        return true;
    }

    private async ValueTask OwnSocketAsync()
    {
        var spin = new SpinWait();
        while (Interlocked.CompareExchange(ref _socketOwner, 1, 0) != 0)
        {
            if (spin.NextSpinWillYield)
                await Task.Yield();
            else
                spin.SpinOnce();
        }
    }

    private void ReleaseSocket() => Volatile.Write(ref _socketOwner, 0);

    /// <summary>
    ///     Writes a complete batch straight to the socket on the caller thread while this writer holds socket
    ///     ownership, then releases ownership before signalling the completion (so a resumed producer can
    ///     enqueue again without re-entering the socket write).
    /// </summary>
    private async Task WriteInlineAsync(FrameItem item)
    {
        var cancellationToken = cts.Token;
        try
        {
            try
            {
                await WriteLockedAsync(item.Segment.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (item.FlushImmediately || EndsMessage(item.Segment))
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Fault(ex);
            }
        }
        finally
        {
            ReleaseBatchBuffer(item);
            ReleaseSocket();
            item.Completion?.OnBatchWritten();
        }
    }

    private void ObserveWatermarkCrossing(int depth)
    {
        // Sparse: only the first crossing of each tier per writer lifetime.
        if (depth >= WatermarkCritical)
            RecordTier(0b100, "critical", depth);
        else if (depth >= WatermarkWarn)
            RecordTier(0b010, "warn", depth);
        else if (depth >= WatermarkSoft)
            RecordTier(0b001, "soft", depth);
    }

    private void RecordTier(int bit, string name, int depth)
    {
        var prev = watermarkTierCrossed;
        if ((prev & bit) != 0)
            return;
        if (Interlocked.CompareExchange(ref watermarkTierCrossed, prev | bit, prev) != prev)
            return;
        ProxyMetrics.Http2FrameWriterHighWaterCrossed(name);
        ProxyMetrics.Http2FrameWriterDepthSample(depth, name);
    }

    public Task Completion => inlineDrain ? inlineDone!.Task : drainTask;

    private async Task DrainAsync(CancellationToken cancellationToken) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var reader = channel!.Reader;
        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await OwnSocketAsync().ConfigureAwait(false);
                try
                {
                // With one shared origin connection the writeLock serializes EnqueueRented then Release,
                // so the drain often wakes after a single HEADERS. A brief spin lets the next producer
                // enqueue so coalescing can batch the TLS write. A pre-coalesced response skips that spin.
                if (!reader.TryPeek(out var peeked) || !peeked.FlushImmediately)
                    SpinForQueuedFrame(reader, extraYields: 0);

                while (reader.TryRead(out var headItem))
                {
                    ReleasePendingFrame();
                    await WriteBatchAsync(reader, headItem, cancellationToken).ConfigureAwait(false);
                }
                }
                finally
                {
                    ReleaseSocket();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // normal shutdown, or a writer fault cancelled the stalled write
        }
        finally
        {
            while (reader.TryRead(out var leftover))
            {
                ReleasePendingFrame();
                ReleaseBatchBuffer(leftover);
                leftover.Completion?.OnBatchWritten();
            }
        }

        // A queue-limit fault cancelled the in-flight write; surface the stored IOException after
        // every queued rent has been returned and the writer has stopped.
        if (Volatile.Read(ref writerFault) is { } fault)
            ExceptionDispatchInfo.Capture(fault).Throw();
    }

    /// <summary>
    ///     Writes one dequeued batch, coalescing the frames queued directly behind it into a single
    ///     transport write when that is cheaper than writing it alone.
    /// </summary>
    private async ValueTask WriteBatchAsync(ChannelReader<FrameItem> reader, FrameItem firstItem,
        CancellationToken cancellationToken)
    {
        // Unary gRPC is HEADERS + a small DATA + trailer HEADERS, often already in the intake buffer. A
        // pre-yield spin ends before the frame loop enqueues the next one, so Managed TLS sealed a record
        // and a socket write per frame. One extra yield is enough for that cohort and is not used for
        // WINDOW_UPDATE / PING. A complete response and the bulk body slots do not spin at all.
        if (!firstItem.FlushImmediately)
            SpinForQueuedFrame(reader, ExtraCoalesceYields(firstItem.Segment));

        if (!CanCoalesce(reader, firstItem, out var peekedNext))
        {
            await WriteItemAsync(firstItem, cancellationToken).ConfigureAwait(false);
            return;
        }

        var items = coalesceItems;
        items[0] = firstItem;
        var count = CollectFrames(reader, peekedNext, out var total);
        if (count == 1)
        {
            // The peeked sibling was rejected (budget or ownership): this is still a single-batch write, so
            // it keeps the single-batch flush rules.
            items[0] = default;
            await WriteItemAsync(firstItem, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (firstItem.Buffer!.Length >= firstItem.Offset + total)
            {
                // Append the siblings into the head's own rent: no third 64 KiB rent, and the head bytes are
                // never copied. The head keeps ownership, so the finally below returns it.
                AppendIntoFirst(items, count, firstItem);
                await WriteLockedAsync(firstItem.Buffer!.AsMemory(firstItem.Offset, total), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await WriteFlattenedAsync(items, count, total, cancellationToken).ConfigureAwait(false);
            }

            if (firstItem.FlushImmediately)
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A fault part-way through the append leaves later frames still owned here.
            for (var i = 0; i < count; i++)
                ReleaseCollected(items, i);
        }
    }

    /// <summary>
    ///     True when this head may take the frames queued directly behind it. A batch that already fills
    ///     half the coalesce budget is one TLS record group on its own — copying it into a third 64 KiB rent
    ///     to append a short sibling writes more bytes than the syscall it saves — and a batch that carries
    ///     a completion owns its rent outright.
    /// </summary>
    private static bool CanCoalesce(ChannelReader<FrameItem> reader, FrameItem head, out FrameItem next)
    {
        next = default;
        if (head.CompleteBatch || head.Completion != null || head.Length >= DirectWriteBytes)
            return false;
        return reader.TryPeek(out next);
    }

    /// <summary>Gathers the coalescable frames behind the head; returns the total frame count.</summary>
    private int CollectFrames(ChannelReader<FrameItem> reader, FrameItem next, out int total)
    {
        var items = coalesceItems;
        total = items[0].Length;
        var count = 1;
        while (count < CoalesceMaxFrames && total + next.Length <= CoalesceByteBudget)
        {
            if (next.Completion != null || next.CompleteBatch)
                break;
            if (!reader.TryRead(out var taken))
                break;
            ReleasePendingFrame();
            items[count++] = taken;
            total += taken.Length;
            if (!reader.TryPeek(out next))
                break;
        }

        return count;
    }

    /// <summary>Copies the collected siblings into the head's own rent and releases their buffers.</summary>
    private void AppendIntoFirst(FrameItem[] items, int count, FrameItem head)
    {
        var buffer = head.Buffer!;
        var pos = head.Offset + head.Length;
        for (var i = 1; i < count; i++)
        {
            items[i].Segment.AsSpan().CopyTo(buffer.AsSpan(pos));
            pos += items[i].Length;
            ReleaseCollected(items, i);
        }
    }

    /// <summary>
    ///     Flattens the collected frames into one rent when the head has no slack for them. This is the
    ///     only path that touches every byte, so it is kept out of the common case.
    /// </summary>
    private async ValueTask WriteFlattenedAsync(FrameItem[] items, int count, int total,
        CancellationToken cancellationToken)
    {
        var coalesced = Http2WireBufferPool.Shared.Rent(total);
        try
        {
            var pos = 0;
            for (var i = 0; i < count; i++)
            {
                items[i].Segment.AsSpan().CopyTo(coalesced.AsSpan(pos));
                pos += items[i].Length;
                ReleaseCollected(items, i);
            }

            await WriteLockedAsync(coalesced.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReturnRent(coalesced);
        }
    }

    /// <summary>
    ///     Returns and clears one collected frame. Idempotent, so both the flatten loop and the failure
    ///     sweep can call it.
    /// </summary>
    private void ReleaseCollected(FrameItem[] items, int index)
    {
        if (items[index].Buffer is { } owned)
        {
            ReturnRent(owned);
            items[index] = default;
        }
    }

    /// <summary>Writes one enqueued batch, releases its buffer, then signals its completion.</summary>
    private async ValueTask WriteItemAsync(FrameItem item, CancellationToken cancellationToken)
    {
        var segment = item.Segment;
        try
        {
            await WriteLockedAsync(segment.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (item.FlushImmediately || EndsMessage(segment))
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseBatchBuffer(item);
            item.Completion?.OnBatchWritten();
        }
    }

    /// <summary>
    ///     Releases a written or abandoned batch. A batch with a completion keeps its buffer: the producer
    ///     still owns the slot and refills it on the completion callback.
    /// </summary>
    private void ReleaseBatchBuffer(FrameItem item)
    {
        if (item.Completion == null && item.Buffer != null)
            ReturnRent(item.Buffer);
    }

    /// <summary>True when the frame ends a message: a HEADERS frame, or any frame with END_STREAM set.</summary>
    internal static bool EndsMessage(ArraySegment<byte> frame) =>
        frame.Count > 4 && (frame[3] == 1 || (frame[4] & 0x1) != 0);

    /// <summary>
    ///     DATA (0) and HEADERS (1) at or under this size take one short spin so a sibling frame already
    ///     in the intake buffer joins this write. A gRPC unary response is HEADERS + a short DATA + trailer
    ///     HEADERS, and a message that fits one 8 KiB buffer is the common unary case; larger bodies are
    ///     bulk and do not benefit from waiting for a sibling.
    /// </summary>
    internal const int SmallUnaryFrameBytes = 8192;
    /// <summary>
    ///     DATA (0) and HEADERS (1) under <see cref="SmallUnaryFrameBytes"/> take one short spin so a
    ///     sibling frame already in the intake buffer joins this write. Control frames do not.
    /// </summary>
    internal static int ExtraCoalesceYields(ArraySegment<byte> frame)
    {
        if (frame.Count is < 9 or > SmallUnaryFrameBytes || frame.Array == null)
            return 0;
        var type = frame.Array[frame.Offset + 3];
        return type <= 1 ? 1 : 0;
    }

    private static void SpinForQueuedFrame(ChannelReader<FrameItem> reader, int extraYields)
    {
        if (reader.TryPeek(out _))
            return;

        // An empty queue must not yield or spin for a full pass. One short spin is enough for a
        // sibling frame that is already being enqueued.
        if (extraYields > 0)
            Thread.SpinWait(8);
    }

    private ValueTask WriteLockedAsync(ReadOnlyMemory<byte> memory, CancellationToken cancellationToken)
    {
        if (writeLock == null)
            return output.WriteAsync(memory, cancellationToken);

        var waitTask = writeLock.WaitAsync(cancellationToken);
        if (!waitTask.IsCompletedSuccessfully)
            return WriteLockedSlowAsync(waitTask, memory, cancellationToken);

        try
        {
            var writeVt = output.WriteAsync(memory, cancellationToken);
            if (writeVt.IsCompletedSuccessfully)
            {
                writeLock.Release();
                return default;
            }

            return WriteLockedAwaitWriteAsync(writeVt);
        }
        catch
        {
            writeLock.Release();
            throw;
        }
    }

    private async ValueTask WriteLockedSlowAsync(Task waitTask, ReadOnlyMemory<byte> memory,
        CancellationToken cancellationToken)
    {
        await waitTask.ConfigureAwait(false);
        try
        {
            await output.WriteAsync(memory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock!.Release();
        }
    }

    private async ValueTask WriteLockedAwaitWriteAsync(ValueTask writeVt)
    {
        try
        {
            await writeVt.ConfigureAwait(false);
        }
        finally
        {
            writeLock!.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        SignalSpaceAvailable();

        if (inlineDrain)
        {
            await DisposeInlineAsync().ConfigureAwait(false);
            return;
        }

        // Complete first so the drain writes already-queued frames. Cancelling immediately
        // races WaitToReadAsync and drops leftovers (bytes never hit the socket).
        channel!.Writer.TryComplete();
        try
        {
            await drainTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); // NOSONAR S8949 -- drain queued frames; cts.Token would abort if already cancelled
        }
        catch (TimeoutException)
        {
            try { await cts.CancelAsync(); }
            catch { /* ignore */ }

            try { await drainTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false); } // NOSONAR S8949 -- drain after Cancel; cts is already cancelled
            catch { /* drain may fault if socket already closed */ }
        }
        catch
        {
            /* drain may fault if socket already closed */
        }

        try { await cts.CancelAsync(); }
        catch { /* ignore */ }

        cts.Dispose();
    }

    private async ValueTask DisposeInlineAsync()
    {
        Task? idleTask = null;
        lock (inlineGate)
        {
            if (inlineDraining)
            {
                inlineIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                idleTask = inlineIdle.Task;
            }
        }

        if (idleTask != null)
        {
            try
            {
                await idleTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch { /* ignore */ }
                try
                {
                    Task? again;
                    lock (inlineGate)
                        again = inlineIdle?.Task;
                    if (again != null)
                        await again.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
                }
                catch { /* drain may fault if socket already closed */ }
            }
            catch { /* drain may fault if socket already closed */ }
        }

        var leftovers = TakeInlineLeftovers();
        if (leftovers != null)
        {
            foreach (var item in leftovers)
            {
                ReleaseBatchBuffer(item);
                item.Completion?.OnBatchWritten();
            }
        }

        try { await cts.CancelAsync().ConfigureAwait(false); }
        catch { /* ignore */ }

        inlineDone?.TrySetResult();
        cts.Dispose();
    }

    private readonly struct FrameItem
    {
        public FrameItem(byte[] buffer, int offset, int length, bool flushImmediately, bool completeBatch = false,
            IBatchWriteCompletion? completion = null)
        {
            Buffer = buffer;
            Offset = offset;
            Length = length;
            FlushImmediately = flushImmediately;
            CompleteBatch = completeBatch;
            Completion = completion;
        }

        public byte[]? Buffer { get; }

        public int Offset { get; }

        public int Length { get; }

        public bool FlushImmediately { get; }

        /// <summary>True when the buffer already holds a whole TLS record group of DATA frames.</summary>
        public bool CompleteBatch { get; }

        /// <summary>Signalled once this batch has been written and its buffer returned; never coalesced.</summary>
        public IBatchWriteCompletion? Completion { get; }

        public ArraySegment<byte> Segment => new(Buffer!, Offset, Length);
    }
}
