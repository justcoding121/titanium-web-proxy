using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Non-blocking socket readiness surface driven exclusively by one shard loop thread. Read and write
///     never complete on a thread-pool callback: the shard calls them on its own turn and parks in
///     <see cref="WaitForEvents" /> only when both directions would block. <see cref="Wake" /> is the only
///     method safe to call from another thread and is used to wake a parked shard.
/// </summary>
internal interface IHttp2ShardTransport : IDisposable
{
    /// <summary>
    ///     Reads already-ready bytes without blocking. Returns a positive count, 0 when no bytes are
    ///     ready, or -1 on end of stream.
    /// </summary>
    int TryRead(Span<byte> destination);

    /// <summary>
    ///     Writes bytes without blocking. Returns a positive count, or 0 when the socket buffer is full.
    /// </summary>
    int TryWrite(ReadOnlySpan<byte> source);

    /// <summary>
    ///     Blocks the calling shard thread until the descriptor has read/write readiness, the shard is
    ///     woken, or the timeout expires.
    /// </summary>
    bool WaitForEvents(int timeoutMilliseconds);

    /// <summary>Wakes a shard parked in <see cref="WaitForEvents" />. Safe from any thread.</summary>
    void Wake();
}

/// <summary>One complete HTTP/2 frame parsed on the shard loop.</summary>
internal readonly struct Http2ShardFrame
{
    internal Http2ShardFrame(Http2FrameType type, Http2FrameFlag flags, int streamId,
        ReadOnlyMemory<byte> payload)
    {
        Type = type;
        Flags = flags;
        StreamId = streamId;
        Payload = payload;
    }

    internal Http2FrameType Type { get; }

    internal Http2FrameFlag Flags { get; }

    internal int StreamId { get; }

    internal ReadOnlyMemory<byte> Payload { get; }
}

/// <summary>Connection-level callbacks invoked on the pinned shard loop thread.</summary>
internal sealed class Http2ShardLoopHooks
{
    /// <summary>Called for every complete frame after frame-header validation, on the shard thread.</summary>
    internal Action<Http2ShardFrame>? OnFrame { get; init; }

    /// <summary>Called after a write batch has been accepted by the transport, on the shard thread.</summary>
    internal Action<int>? OnWritten { get; init; }

    /// <summary>Called when the transport reports EOF or a protocol/framing fault, on the shard thread.</summary>
    internal Action<Exception?>? OnClosed { get; init; }
}

/// <summary>
///     Connection-level shard-affine HTTP/2 loop.
///     <para>
///         A connection is pinned once to a shard index (derived from its client descriptor). From then on
///         the shard thread owns socket readiness, frame-header and payload reads, connection-frame dispatch,
///         and the write queue. Connection-level read/write events never enter the thread pool: producers
///         <see cref="Post" /> an action or <see cref="EnqueueWrite" /> bytes into the shard's own queue and
///         wake the shard. Non-shard-local work (for example an origin dial) completes elsewhere and posts its
///         completion back through <see cref="Post" /> so state stays single-threaded on the shard.
///     </para>
/// </summary>
internal sealed class Http2ShardConnectionLoop : IDisposable
{
    private const int FrameHeaderBytes = 9;
    private const int MaxFramePayloadBytes = 16 * 1024 * 1024;

    private readonly IHttp2ShardTransport transport;
    private readonly Http2ShardLoopHooks hooks;
    private readonly ConcurrentQueue<PostedWork> posted = new();
    private readonly object postedGate = new();
    private readonly ConcurrentDictionary<TaskCompletionSource<object?>, byte> pendingRuns = new();
    private readonly ConcurrentQueue<WriteBatch> writes = new();
    private readonly AutoResetEvent threadWake = new(false);
    private readonly object cleanupGate = new();
    private readonly Thread thread;
    private readonly ShardSynchronizationContext syncContext;
    private byte[] inbound = new byte[64 * 1024];
    private int inboundStart;
    private int inboundEnd;
    private byte[] framePayload = new byte[16 * 1024];
    private byte[]? pendingWrite;
    private int pendingWriteLength;
    private int pendingWriteOffset;
    private int stopping;
    private int cleanupRequested;
    private int threadExited;
    private int disposed;
    private int framesRead;
    private long bytesWritten;

    private Http2ShardConnectionLoop(IHttp2ShardTransport transport, Http2ShardLoopHooks hooks,
        int shardIndex, int shardCount)
    {
        this.transport = transport;
        this.hooks = hooks;
        ShardIndex = shardIndex;
        ShardCount = shardCount;
        syncContext = new ShardSynchronizationContext(this);
        thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "titanium-h2-shard-" + shardIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    internal int ShardIndex { get; }

    internal int ShardCount { get; }

    internal int ShardThreadId { get; private set; }

    internal bool IsShardThread => ShardThreadId == Environment.CurrentManagedThreadId;

    internal long FramesRead => Volatile.Read(ref framesRead);

    internal long BytesWritten => Volatile.Read(ref bytesWritten);

    /// <summary>
    ///     Pins a client descriptor to one shard. Both HTTP/2 client legs (native h2-to-h2 and the
    ///     h2-to-H1 bridge) use the same descriptor-derived pin so a connection never migrates shards.
    /// </summary>
    internal static bool TryPinShard(int clientDescriptor, int shardCount, out int shardIndex)
    {
        shardIndex = -1;
        if (clientDescriptor < 0 || shardCount <= 0)
            return false;

        shardIndex = ((clientDescriptor % shardCount) + shardCount) % shardCount;
        return true;
    }

    internal static Http2ShardConnectionLoop? TryStart(IHttp2ShardTransport transport,
        Http2ShardLoopHooks hooks, int clientDescriptor, int shardCount)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(hooks);
        if (!TryPinShard(clientDescriptor, shardCount, out var shardIndex))
            return null;

        var loop = new Http2ShardConnectionLoop(transport, hooks, shardIndex, shardCount);
        loop.thread.Start();
        return loop;
    }

    /// <summary>
    ///     Queues non-shard-local completion work back to the pinned shard. The action runs on the shard
    ///     loop thread; no thread-pool work item is created.
    /// </summary>
    internal void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        TryPost(new PostedWork(action, null));
    }

    private bool TryPost(PostedWork work)
    {
        lock (postedGate)
        {
            if (Volatile.Read(ref stopping) != 0)
                return false;

            posted.Enqueue(work);
        }

        WakeShard();
        return true;
    }

    /// <summary>
    ///     Starts an asynchronous operation whose awaits are captured on the shard's own
    ///     <see cref="SynchronizationContext" />. Continuations are posted back to the shard loop
    ///     thread instead of the thread pool. The returned task completes when the work completes or
    ///     faults, and is canceled if the shard stops or is disposed before the work finishes.
    /// </summary>
    internal Task RunOnShard(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingRuns[tcs] = 0;

        var accepted = TryPost(new PostedWork(
            () =>
            {
                try
                {
                    var task = work();
                    if (task.IsCompleted)
                    {
                        CompleteFrom(task, tcs);
                    }
                    else
                    {
                        task.ContinueWith(
                            static (completed, state) =>
                            {
                                var (loop, tcs) = ((Http2ShardConnectionLoop, TaskCompletionSource<object?>))state!;
                                loop.CompleteFrom(completed, tcs);
                            },
                            (this, tcs),
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }
                }
                catch (Exception ex)
                {
                    pendingRuns.TryRemove(tcs, out _);
                    tcs.TrySetException(ex);
                }
            },
            () =>
            {
                pendingRuns.TryRemove(tcs, out _);
                tcs.TrySetCanceled();
            }));

        if (!accepted)
        {
            pendingRuns.TryRemove(tcs, out _);
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }

    private void CompleteFrom(Task task, TaskCompletionSource<object?> tcs)
    {
        pendingRuns.TryRemove(tcs, out _);
        if (task.IsFaulted)
        {
            tcs.TrySetException(task.Exception!.InnerExceptions);
        }
        else if (task.IsCanceled)
        {
            tcs.TrySetCanceled();
        }
        else
        {
            tcs.TrySetResult(null);
        }
    }

    /// <summary>
    ///     Queues connection-level bytes for the shard-owned write path. The bytes are sent by the shard
    ///     thread on its next turn; the caller is never the writer.
    /// </summary>
    internal void EnqueueWrite(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty || Volatile.Read(ref stopping) != 0)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(bytes.Length);
        bytes.Span.CopyTo(buffer);
        writes.Enqueue(new WriteBatch(buffer, bytes.Length));
        WakeShard();
    }

    internal bool Stop() => Stop(TimeSpan.FromSeconds(5));

    internal bool Stop(TimeSpan joinTimeout)
    {
        Interlocked.Exchange(ref stopping, 1);
        AbandonPostedWork();
        CancelPendingRuns();
        WakeShard();
        if (thread.IsAlive && thread.ManagedThreadId != Environment.CurrentManagedThreadId)
            thread.Join(joinTimeout);

        return !thread.IsAlive;
    }

    private void AbandonPostedWork()
    {
        while (true)
        {
            PostedWork? work = null;
            lock (postedGate)
            {
                if (posted.TryDequeue(out var item))
                    work = item;
            }

            if (work == null)
                return;

            try
            {
                work.OnAbandoned?.Invoke();
            }
            catch
            {
            }
        }
    }

    private void CancelPendingRuns()
    {
        foreach (var tcs in pendingRuns.Keys)
        {
            pendingRuns.TryRemove(tcs, out _);
            tcs.TrySetCanceled();
        }
    }

    private void WakeShard()
    {
        try
        {
            threadWake.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            transport.Wake();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Run()
    {
        ShardThreadId = Environment.CurrentManagedThreadId;
        SynchronizationContext.SetSynchronizationContext(syncContext);
        Exception? fault = null;
        try
        {
            while (Volatile.Read(ref stopping) == 0)
            {
                DrainPosted();
                var madeProgress = ReadReady() | FlushWrites();
                if (fault != null || Volatile.Read(ref stopping) != 0)
                    break;

                if (madeProgress)
                    continue;

                transport.WaitForEvents(50);
                threadWake.WaitOne(0);
            }
        }
        catch (Exception ex)
        {
            fault = ex;
        }
        finally
        {
            try
            {
                hooks.OnClosed?.Invoke(fault);
            }
            catch
            {
                // Closing observer failures must not take down the shard thread silently.
            }

            AbandonPostedWork();
            CancelPendingRuns();
            Volatile.Write(ref threadExited, 1);
            TryCleanup();
        }
    }

    private void DrainPosted()
    {
        while (true)
        {
            PostedWork? work = null;
            lock (postedGate)
            {
                if (Volatile.Read(ref stopping) != 0 || !posted.TryDequeue(out var item))
                    return;
                work = item;
            }

            try
            {
                work.Run();
            }
            catch (Exception ex)
            {
                hooks.OnClosed?.Invoke(ex);
                Interlocked.Exchange(ref stopping, 1);
                AbandonPostedWork();
                CancelPendingRuns();
                return;
            }
        }
    }

    private bool ReadReady()
    {
        var progressed = DispatchCompleteFrames();
        while (true)
        {
            if (!TryAppendRead())
                return progressed;

            progressed = true;
            DispatchCompleteFrames();
            if (Volatile.Read(ref stopping) != 0)
                return progressed;
        }
    }

    private bool TryAppendRead()
    {
        if (inboundEnd == inbound.Length)
        {
            var available = inboundEnd - inboundStart;
            if (available == inbound.Length)
            {
                var grown = new byte[inbound.Length * 2];
                Buffer.BlockCopy(inbound, inboundStart, grown, 0, available);
                inbound = grown;
            }
            else if (available > 0)
            {
                Buffer.BlockCopy(inbound, inboundStart, inbound, 0, available);
            }

            inboundStart = 0;
            inboundEnd = available;
        }

        var read = transport.TryRead(inbound.AsSpan(inboundEnd));
        if (read < 0)
        {
            Interlocked.Exchange(ref stopping, 1);
            return false;
        }

        if (read == 0)
            return false;

        inboundEnd += read;
        return true;
    }

    private bool DispatchCompleteFrames()
    {
        var progressed = false;
        while (inboundEnd - inboundStart >= FrameHeaderBytes)
        {
            var header = inbound.AsSpan(inboundStart, FrameHeaderBytes);
            var length = (header[0] << 16) | (header[1] << 8) | header[2];
            if (length < 0 || length > MaxFramePayloadBytes)
            {
                hooks.OnClosed?.Invoke(new InvalidOperationException(
                    "HTTP/2 frame payload exceeds the 16 MiB protocol ceiling."));
                Interlocked.Exchange(ref stopping, 1);
                return false;
            }

            if (inboundEnd - inboundStart < FrameHeaderBytes + length)
                break;

            var type = (Http2FrameType)header[3];
            var flags = (Http2FrameFlag)header[4];
            var streamId = BinaryPrimitives.ReadInt32BigEndian(header.Slice(5, 4)) & 0x7fffffff;
            if (length > framePayload.Length)
                framePayload = new byte[length];
            if (length > 0)
            {
                Buffer.BlockCopy(inbound, inboundStart + FrameHeaderBytes, framePayload, 0, length);
            }

            inboundStart += FrameHeaderBytes + length;
            if (inboundStart == inboundEnd)
            {
                inboundStart = 0;
                inboundEnd = 0;
            }

            Interlocked.Increment(ref framesRead);
            hooks.OnFrame?.Invoke(new Http2ShardFrame(type, flags, streamId,
                new ReadOnlyMemory<byte>(framePayload, 0, length)));
            progressed = true;
            if (Volatile.Read(ref stopping) != 0)
                return false;
        }

        return progressed;
    }

    private bool FlushWrites()
    {
        var progressed = false;
        while (true)
        {
            if (pendingWrite == null)
            {
                if (!writes.TryDequeue(out var batch))
                    return progressed;
                pendingWrite = batch.Buffer;
                pendingWriteLength = batch.Length;
                pendingWriteOffset = 0;
            }

            var slice = pendingWrite.AsSpan(pendingWriteOffset, pendingWriteLength - pendingWriteOffset);
            var written = transport.TryWrite(slice);
            if (written <= 0)
                return progressed;

            pendingWriteOffset += written;
            Interlocked.Add(ref bytesWritten, written);
            progressed = true;
            if (pendingWriteOffset < pendingWriteLength)
                return progressed;

            var batchLength = pendingWriteLength;
            ArrayPool<byte>.Shared.Return(pendingWrite);
            pendingWrite = null;
            pendingWriteLength = 0;
            pendingWriteOffset = 0;
            hooks.OnWritten?.Invoke(batchLength);
            if (Volatile.Read(ref stopping) != 0)
                return progressed;
        }
    }

    private void ReleaseWrites()
    {
        if (pendingWrite != null)
        {
            ArrayPool<byte>.Shared.Return(pendingWrite);
            pendingWrite = null;
            pendingWriteLength = 0;
            pendingWriteOffset = 0;
        }

        while (writes.TryDequeue(out var batch))
            ArrayPool<byte>.Shared.Return(batch.Buffer);
    }

    public void Dispose() => Dispose(TimeSpan.FromSeconds(5));

    internal void Dispose(TimeSpan joinTimeout)
    {
        Volatile.Write(ref cleanupRequested, 1);
        Stop(joinTimeout);
        TryCleanup();
    }

    private void TryCleanup()
    {
        if (Volatile.Read(ref threadExited) == 0)
            return;

        lock (cleanupGate)
        {
            if (Volatile.Read(ref cleanupRequested) == 0)
                return;
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            ReleaseWrites();
            transport.Dispose();
            threadWake.Dispose();
        }
    }

    private sealed class PostedWork
    {
        internal PostedWork(Action run, Action? onAbandoned)
        {
            Run = run;
            OnAbandoned = onAbandoned;
        }

        internal Action Run { get; }

        internal Action? OnAbandoned { get; }
    }

    private readonly struct WriteBatch
    {
        internal WriteBatch(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        internal byte[] Buffer { get; }

        internal int Length { get; }
    }

    private sealed class ShardSynchronizationContext : SynchronizationContext
    {
        private readonly Http2ShardConnectionLoop loop;

        internal ShardSynchronizationContext(Http2ShardConnectionLoop loop)
        {
            this.loop = loop;
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (loop.TryPost(new PostedWork(() => d(state), null)))
                return;

            // The shard has stopped: let the continuation finish off-shard so a parked relay task
            // still reaches its finally block instead of being abandoned incomplete.
            ThreadPool.QueueUserWorkItem(static work =>
            {
                var (callback, workState) = ((SendOrPostCallback, object?))work!;
                callback(workState);
            }, (d, state));
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (loop.IsShardThread)
            {
                d(state);
                return;
            }

            using var done = new ManualResetEventSlim(false);
            Exception? error = null;
            var accepted = loop.TryPost(new PostedWork(
                () =>
                {
                    try
                    {
                        d(state);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                },
                () =>
                {
                    error = new OperationCanceledException("The HTTP/2 shard loop has stopped.");
                    done.Set();
                }));

            if (!accepted)
                throw new OperationCanceledException("The HTTP/2 shard loop has stopped.");

            done.Wait();
            if (error != null)
                throw error;
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
