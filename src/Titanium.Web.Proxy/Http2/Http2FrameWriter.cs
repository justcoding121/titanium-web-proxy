using System;
using System.Buffers;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;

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

    // Watermark thresholds for Metrics (sparse samples on crossing only — not every enqueue).
    private const int WatermarkSoft = 64;
    private const int WatermarkWarn = 256;
    private const int WatermarkCritical = 1024;

    private readonly Channel<FrameItem> channel;
    private readonly System.IO.Stream output;
    private readonly SemaphoreSlim? writeLock;
    private readonly CancellationTokenSource cts = new();
    private readonly Task drainTask;
    // SingleReader drain: reuse coalesce scratch (avoids new ArraySegment[64] under multiplex).
    private readonly ArraySegment<byte>[] coalesceFrames = new ArraySegment<byte>[CoalesceMaxFrames];
    private int disposed;
    private int pendingFrames;
    private int _socketOwner;
    private int highWaterMark;
    private int watermarkTierCrossed; // bit0=soft, bit1=warn, bit2=critical (per writer lifetime)

    public Http2FrameWriter(System.IO.Stream output, SemaphoreSlim? writeLock = null)
    {
        this.output = output;
        this.writeLock = writeLock;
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
    ///     Enqueues an already-framed region starting at <paramref name="offset"/>. Producers that stamp a
    ///     frame header in front of a payload they already own use this to hand the same buffer over with
    ///     no payload copy; the whole array still returns to <see cref="ArrayPool{T}.Shared" /> once written.
    /// </summary>
    public void EnqueueRentedSlice(byte[] rented, int offset, int length, bool flushImmediately = false)
    {
        if (disposed != 0)
        {
            ArrayPool<byte>.Shared.Return(rented);
            return;
        }

        var depth = Interlocked.Increment(ref pendingFrames);
        // Relaxed high-water: races under count by at most one sample — fine for metrics.
        var hw = highWaterMark;
        if (depth > hw)
            Interlocked.CompareExchange(ref highWaterMark, depth, hw);

        ObserveWatermarkCrossing(depth);

        if (!channel.Writer.TryWrite(new FrameItem(rented, offset, length, flushImmediately)))
        {
            Interlocked.Decrement(ref pendingFrames);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    ///     Copies two already-framed spans into one rented buffer and enqueues that buffer once,
    ///     so HEADERS and DATA cannot race each other onto the socket.
    /// </summary>
    public void EnqueueCopiedPair(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, bool flushImmediately = false)
    {
        var length = first.Length + second.Length;
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
        first.CopyTo(rented);
        second.CopyTo(rented.AsSpan(first.Length));
        EnqueueRented(rented, length, flushImmediately);
    }

    /// <summary>
    /// Writes an already-framed batch straight to the socket when the drain is idle.
    /// A busy writer copies the batch onto the channel so frame order stays the enqueue order.
    /// Callers must not hold this writer's socket lock.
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

        EnqueueCopy(framed, flush);
    }

    private void EnqueueCopy(ReadOnlyMemory<byte> framed, bool flush)
    {
        var copy = ArrayPool<byte>.Shared.Rent(framed.Length);
        framed.Span.CopyTo(copy);
        EnqueueRented(copy, framed.Length, flushImmediately: flush);
    }

    private bool TryOwnSocket()
    {
        if (Volatile.Read(ref pendingFrames) != 0 || disposed != 0)
            return false;

        if (Interlocked.CompareExchange(ref _socketOwner, 1, 0) != 0)
            return false;

        if (Volatile.Read(ref pendingFrames) != 0 || disposed != 0)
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

    public Task Completion => drainTask;

    private async Task DrainAsync(CancellationToken cancellationToken) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var reader = channel.Reader;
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

                while (reader.TryRead(out var firstItem))
                {
                    Interlocked.Decrement(ref pendingFrames);
                    var first = firstItem.Segment;
                    try
                    {
                        // Unary gRPC is HEADERS + a small DATA + trailer HEADERS, often already in the
                        // intake buffer. A pre-yield spin ends before the frame loop enqueues the next
                        // one, so Managed TLS sealed a record and a socket write per frame. One extra
                        // yield is enough for that cohort and is not used for WINDOW_UPDATE / PING.
                        // A buffer that already holds the whole response does not spin at all.
                        if (!firstItem.FlushImmediately)
                            SpinForQueuedFrame(reader, ExtraCoalesceYields(first));

                        if (!reader.TryPeek(out _))
                        {
                            await WriteLockedAsync(first.AsMemory(), cancellationToken).ConfigureAwait(false);
                            if (firstItem.FlushImmediately
                                || (first.Count > 4 && (first[3] == 1 || (first[4] & 0x1) != 0)))
                                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                            ArrayPool<byte>.Shared.Return(first.Array!);
                            continue;
                        }

                        var total = first.Count;
                        var frames = coalesceFrames;
                        frames[0] = first;
                        var count = 1;
                        while (count < CoalesceMaxFrames
                               && total < CoalesceByteBudget
                               && reader.TryPeek(out var peekedNext)
                               && total + peekedNext.Segment.Count <= CoalesceByteBudget
                               && reader.TryRead(out var nextItem))
                        {
                            Interlocked.Decrement(ref pendingFrames);
                            var next = nextItem.Segment;
                            frames[count++] = next;
                            total += next.Count;
                        }

                        if (count == 1)
                        {
                            await WriteLockedAsync(first.AsMemory(), cancellationToken).ConfigureAwait(false);
                            ArrayPool<byte>.Shared.Return(first.Array!);
                        }
                        else
                        {
                            var coalesced = ArrayPool<byte>.Shared.Rent(total);
                            try
                            {
                                var pos = 0;
                                for (var i = 0; i < count; i++)
                                {
                                    frames[i].AsSpan().CopyTo(coalesced.AsSpan(pos));
                                    pos += frames[i].Count;
                                    ArrayPool<byte>.Shared.Return(frames[i].Array!);
                                    frames[i] = default;
                                }

                                await WriteLockedAsync(coalesced.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(coalesced);
                                for (var i = 0; i < count; i++)
                                {
                                    if (frames[i].Array != null)
                                        ArrayPool<byte>.Shared.Return(frames[i].Array!);
                                }
                            }
                        }
                    }
                    catch
                    {
                        if (first.Array != null)
                            ArrayPool<byte>.Shared.Return(first.Array);
                        throw;
                    }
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
            // normal shutdown
        }
        finally
        {
            while (reader.TryRead(out var leftover))
            {
                Interlocked.Decrement(ref pendingFrames);
                if (leftover.Buffer != null)
                    ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
        }
    }

    private const int SmallUnaryFrameBytes = 2048;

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

        // Complete first so the drain writes already-queued frames. Cancelling immediately
        // races WaitToReadAsync and drops leftovers (bytes never hit the socket).
        channel.Writer.TryComplete();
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

    private readonly struct FrameItem
    {
        public FrameItem(byte[] buffer, int offset, int length, bool flushImmediately)
        {
            Buffer = buffer;
            Offset = offset;
            Length = length;
            FlushImmediately = flushImmediately;
        }

        public byte[] Buffer { get; }

        public int Offset { get; }

        public int Length { get; }

        public bool FlushImmediately { get; }

        public ArraySegment<byte> Segment => new(Buffer, Offset, Length);
    }
}
