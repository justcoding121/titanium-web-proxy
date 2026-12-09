using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Network.Streams;

/// <summary>
///     Observes the consumer side of a <see cref="BoundedBodyPipe"/>. Used to return HTTP/2
///     stream flow-control credit as the client actually reads.
/// </summary>
internal interface IBodyConsumptionSink
{
    /// <summary>Body bytes just copied out of the pipe, on the consumer thread.</summary>
    void OnBytesConsumed(int bytes);

    /// <summary>
    ///     Once, after the reader is completed (success or failure), so the sink can flush any
    ///     credit still owed after a short final read.
    /// </summary>
    void OnReadCompleted();
}

/// <summary>
///     A bounded, cancellation-aware body pipe that recycles its underlying
///     <see cref="System.IO.Pipelines.Pipe"/> instead of building one per request. Enforces a
///     configurable maximum total byte count; once exceeded the writer is faulted with
///     <see cref="BodySizeLimitExceededException"/>.
/// </summary>
/// <remarks>
///     <para>
///         <b>Why this exists.</b> A fresh <see cref="Pipe"/> per body costs a <c>Pipe</c> plus a
///         <c>BufferSegment</c> chain. On 256 KiB <c>H3 → H2 TLS</c> — the one published row behind the
///         managed reverse peer on every OS — that was 47% (Windows) of all allocated bytes on the proxy
///         child, and the arm peaked at the lowest concurrency then declined, which is a serialization
///         shape rather than a per-request cost shape. A recycled pipe keeps its <c>BufferSegmentStack</c>:
///         measured in isolation, 200 bodies cost 888 B/cycle with a fresh pipe and ~72 B/cycle reused.
///     </para>
///     <para>
///         <b>Lifetime is the whole problem, so it is explicit.</b> <see cref="Pipe.Reset"/> hands the
///         same <c>BufferSegment</c> chain to the next body. If a pipe is released while a consumer is
///         still reading — or is re-rented by a later call on this instance — the next body's bytes
///         overwrite the bytes still being written out, and the response arrives empty. An earlier attempt
///         at this change did exactly that and returned empty bodies on the H3 UDP-blackhole integration
///         test. Two invariants prevent it:
///         <list type="bullet">
///             <item>
///                 the pipe field is <b>never</b> replaced or re-rented for the lifetime of this instance;
///                 once obtained it is the only pipe this body will ever use.
///             </item>
///             <item>
///                 every operation holds a lease (<see cref="_activeOperations"/>). <see cref="Dispose"/>
///                 only offers the pipe back to the pool when the last lease is released, so a segment can
///                 never be recycled under a live reader.
///             </item>
///         </list>
///     </para>
///     <para>
///         A pipe is only pooled after both ends completed and <see cref="Pipe.Reset"/> succeeded. A body
///         that faulted (size limit, origin reset, client abort) or was abandoned is dropped, so a poisoned
///         pipe cannot reach the next request. Pipes are keyed by their pause/resume pair, because those
///         thresholds follow <c>maxBytes</c> and are not interchangeable between bodies.
///     </para>
///     <para>
///         <c>PipeScheduler.ThreadPool</c> is unchanged and deliberate: this is not the HTTP/2 socket read
///         loop. Origin response pipes pass <c>applyBackpressure: false</c> with a pause threshold the
///         stream window cannot reach, so <see cref="WriteAsync"/> completes inline on the caller's thread
///         and adds no scheduler hop.
///     </para>
/// </remarks>
internal sealed class BoundedBodyPipe : IDisposable
{
    /// <summary>
    ///     Segment size for a recycled pipe. Larger than the framework default (4096) so one 256 KiB body
    ///     spans far fewer segments — and therefore far fewer per-segment writes on the relay path — while
    ///     the segments themselves come from the retained pool rather than from the allocator.
    /// </summary>
    private const int SegmentSize = 16 * 1024;

    /// <summary>
    ///     Idle pipes retained per threshold shape. Deliberately small: only clean completions are
    ///     recyclable, and a recycled pipe keeps its segment pool, so this also bounds retained memory.
    /// </summary>
    private const int MaxPooledPerShape = 8;

    private static readonly Lock PoolGate = new();

    private static readonly Dictionary<(long Pause, long Resume), Stack<Pipe>> PipePool = new();

    private readonly long maxBytes;
    private readonly long pauseThreshold;
    private readonly long resumeThreshold;
    private readonly Pipe pipe;
    private long totalWritten;

    /// <summary>Operations currently holding the pipe. The pipe is pooled only at zero.</summary>
    private int activeOperations;

    private int disposed;

    /// <summary>
    ///     Optional observer of the consumer side. An interface (not delegates) so attaching it costs no
    ///     per-request closure allocation on the HTTP/2 origin path.
    /// </summary>
    internal IBodyConsumptionSink? ConsumptionSink { get; set; }

    /// <summary>
    ///     Initializes a new <see cref="BoundedBodyPipe"/> with the given byte limit.
    ///     <paramref name="maxBytes"/> of 0 means unlimited.
    /// </summary>
    /// <param name="applyBackpressure">
    ///     When <see langword="false"/>, <c>WriteAsync</c> never waits for a reader. Origin response
    ///     pipes use this so the shared HTTP/2 read loop cannot stall sibling streams. Memory is then
    ///     bounded by receive flow control, not by a pause threshold.
    /// </param>
    internal BoundedBodyPipe(long maxBytes = 0, bool applyBackpressure = true)
    {
        this.maxBytes = maxBytes;
        // pauseWriterThreshold 0 still pauses once the pipe holds data (unconsumed >= 0). Origin
        // response pipes pass applyBackpressure: false and use a threshold the stream window cannot
        // reach, so ReadLoop's WriteAsync completes synchronously.
        long pause;
        long resume;
        if (!applyBackpressure)
        {
            pause = long.MaxValue;
            resume = long.MaxValue - 1;
        }
        else if (maxBytes > 0)
        {
            pause = Math.Min(maxBytes, 512 * 1024);
            resume = Math.Min(maxBytes / 2, 256 * 1024);
            if (resume >= pause) resume = Math.Max(0, pause - 1);
        }
        else
        {
            pause = 0;
            resume = 0;
        }

        pauseThreshold = pause;
        resumeThreshold = resume;
        pipe = RentPipe();
    }

    private Pipe RentPipe()
    {
        var shape = (pauseThreshold, resumeThreshold);
        lock (PoolGate)
        {
            if (PipePool.TryGetValue(shape, out var stack) && stack.Count > 0)
                return stack.Pop();
        }

        return new Pipe(new PipeOptions(
            minimumSegmentSize: SegmentSize,
            pauseWriterThreshold: pauseThreshold,
            resumeWriterThreshold: resumeThreshold,
            useSynchronizationContext: false));
    }

    /// <summary>Gets the reader end of the pipe (consumer).</summary>
    internal PipeReader Reader => pipe.Reader;

    /// <summary>Gets the writer end of the pipe (producer).</summary>
    internal PipeWriter Writer => pipe.Writer;

    /// <summary>Total bytes written so far.</summary>
    internal long TotalWritten => totalWritten;

    /// <summary>
    ///     Writes a chunk of body bytes to the pipe, enforcing the byte limit.
    ///     Throws <see cref="BodySizeLimitExceededException"/> if the limit is exceeded.
    ///     Completes synchronously when the underlying pipe does not apply backpressure
    ///     (unlimited pipes use <c>pauseWriterThreshold: 0</c>).
    /// </summary>
    internal ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Hold the lease across the flush, including the incomplete path. Dispose pools the pipe
        // only when the last lease exits, so Reset cannot run under this write.
        EnterOperation();
        var releaseOnReturn = true;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

            if (maxBytes > 0)
            {
                var newTotal = totalWritten + buffer.Length;
                if (newTotal > maxBytes)
                {
                    var ex = new BodySizeLimitExceededException(
                        $"Body byte count {newTotal:N0} exceeds the limit of {maxBytes:N0}.");
                    pipe.Writer.Complete(ex);
                    return ValueTask.FromException(ex);
                }
            }

            var flushVt = pipe.Writer.WriteAsync(buffer, cancellationToken);
            if (flushVt.IsCompletedSuccessfully)
            {
                var result = flushVt.Result;
                totalWritten += buffer.Length;
                if (result.IsCanceled)
                    return ValueTask.FromException(new OperationCanceledException(cancellationToken));
                return default;
            }

            releaseOnReturn = false;
            return WriteAsyncSlow(flushVt, buffer.Length, cancellationToken);
        }
        finally
        {
            if (releaseOnReturn)
                ExitOperation();
        }
    }

    private async ValueTask WriteAsyncSlow(ValueTask<FlushResult> flushVt, int byteCount,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await flushVt.ConfigureAwait(false);
            totalWritten += byteCount;
            if (result.IsCanceled)
                throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    ///     Signals that no more bytes will be written. Consumers will see
    ///     <see cref="PipeReader.ReadAsync"/> return with <c>IsCompleted=true</c>
    ///     after draining all remaining data.
    /// </summary>
    internal void CompleteWriter(Exception? exception = null)
    {
        EnterOperation();
        try
        {
            if (Volatile.Read(ref disposed) != 0)
                return;

            pipe.Writer.Complete(exception);
        }
        catch (InvalidOperationException)
        {
            // Dispose or a size-limit fault already completed the writer.
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    ///     Signals that the consumer has finished reading. The producer will observe
    ///     <c>FlushResult.IsCompleted=true</c> on the next write.
    /// </summary>
    internal void CompleteReader(Exception? exception = null) => pipe.Reader.Complete(exception);

    /// <summary>
    ///     Copies all remaining bytes from this pipe's reader to <paramref name="destination"/>,
    ///     respecting <paramref name="cancellationToken"/>. Completes the reader when done.
    /// </summary>
    internal async Task CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        EnterOperation();
        try
        {
            while (true)
            {
                var result = await pipe.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var buffer = result.Buffer;
                if (buffer.Length > 0)
                {
                    foreach (var segment in buffer)
                    {
                        await destination.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
                        if (segment.Length > 0)
                            ConsumptionSink?.OnBytesConsumed(segment.Length);
                    }

                    pipe.Reader.AdvanceTo(buffer.End);
                }
                else
                {
                    pipe.Reader.AdvanceTo(buffer.Start);
                }

                if (result.IsCompleted || result.IsCanceled)
                    break;
            }
        }
        finally
        {
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            ConsumptionSink?.OnReadCompleted();
            ExitOperation();
        }
    }

    /// <summary>
    ///     Reads exactly <paramref name="destination"/>.Length bytes (or fewer if the writer
    ///     completes early). Avoids <see cref="MemoryStream"/> + <c>ToArray</c> on the tiny
    ///     fixed-length origin body path. Completes the reader when done.
    /// </summary>
    /// <returns>Number of bytes written into <paramref name="destination"/>.</returns>
    internal async Task<int> ReadExactAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        EnterOperation();
        var offset = 0;
        try
        {
            while (offset < destination.Length)
            {
                var result = await pipe.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var buffer = result.Buffer;
                if (buffer.Length == 0)
                {
                    pipe.Reader.AdvanceTo(buffer.Start, buffer.End);
                    if (result.IsCompleted)
                        break;
                    continue;
                }

                var toCopy = (int)Math.Min(buffer.Length, destination.Length - offset);
                buffer.Slice(0, toCopy).CopyTo(destination.Span.Slice(offset, toCopy));
                offset += toCopy;
                if (toCopy > 0)
                    ConsumptionSink?.OnBytesConsumed(toCopy);
                pipe.Reader.AdvanceTo(buffer.GetPosition(toCopy));
                if (result.IsCompleted && offset < destination.Length)
                    break;
            }

            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            ConsumptionSink?.OnReadCompleted();
            return offset;
        }
        finally
        {
            ExitOperation();
        }
    }

    private void EnterOperation() =>
        Interlocked.Increment(ref activeOperations);

    /// <summary>
    ///     Releases a lease. The last lease out of a disposed instance offers the pipe to the pool, so a
    ///     segment is never recycled while a reader still holds it.
    /// </summary>
    private void ExitOperation()
    {
        if (Interlocked.Decrement(ref activeOperations) == 0 && Volatile.Read(ref disposed) != 0)
            ReleasePipeToPool();
    }

    private int poolReleased;

    private void ReleasePipeToPool()
    {
        if (Interlocked.Exchange(ref poolReleased, 1) != 0)
            return;

        var shape = (pauseThreshold, resumeThreshold);
        lock (PoolGate)
        {
            if (!PipePool.TryGetValue(shape, out var stack))
            {
                stack = new Stack<Pipe>();
                PipePool[shape] = stack;
            }

            if (stack.Count >= MaxPooledPerShape)
                return;

            // Reset requires both ends completed; a faulted or abandoned body throws here and is dropped.
            try
            {
                pipe.Reset();
            }
            catch (InvalidOperationException)
            {
                return;
            }

            stack.Push(pipe);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        // Same teardown the per-request implementation performed: unblock any reader, then let the last
        // lease decide whether the pipe is recyclable.
        try
        {
            pipe.Writer.Complete();
        }
        catch (InvalidOperationException) { /* already completed or faulted */ }

        try
        {
            pipe.Reader.Complete();
        }
        catch (InvalidOperationException) { /* already completed */ }

        if (Volatile.Read(ref activeOperations) == 0)
            ReleasePipeToPool();
    }
}

/// <summary>
///     Thrown when a body exceeds the configured <see cref="BoundedBodyPipe"/> size limit.
/// </summary>
internal sealed class BodySizeLimitExceededException : IOException
{
    internal BodySizeLimitExceededException(string message) : base(message) { }
}
