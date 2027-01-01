using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class Http2ShardConnectionLoopTests
{
    [TestMethod]
    public void PinShardIsDescriptorDerivedAndStable()
    {
        Assert.IsTrue(Http2ShardConnectionLoop.TryPinShard(7, 2, out var first));
        Assert.AreEqual(1, first);
        Assert.IsTrue(Http2ShardConnectionLoop.TryPinShard(7, 2, out var second));
        Assert.AreEqual(first, second);
        Assert.IsTrue(Http2ShardConnectionLoop.TryPinShard(8, 2, out var next));
        Assert.AreEqual(0, next);
        Assert.IsFalse(Http2ShardConnectionLoop.TryPinShard(-1, 2, out _));
        Assert.IsFalse(Http2ShardConnectionLoop.TryPinShard(1, 0, out _));
    }

    [TestMethod]
    public void TryStartRejectsInvalidDescriptor()
    {
        using var transport = new FakeTransport();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(), -1, 2);
        Assert.IsNull(loop);
    }

    [TestMethod]
    public void ReadWritesAndPostedWorkRunOnPinnedShardThreadNotThreadPool()
    {
        using var transport = new FakeTransport();
        var frameThreads = new ConcurrentBag<int>();
        var writtenThreads = new ConcurrentBag<int>();
        var postedThreads = new ConcurrentBag<int>();
        var sawThreadPoolThread = 0;
        var frames = new List<Http2ShardFrame>();
        using var allFrames = new ManualResetEventSlim(false);
        using var written = new ManualResetEventSlim(false);
        using var postedDone = new ManualResetEventSlim(false);
        Http2ShardConnectionLoop? loopRef = null;

        var hooks = new Http2ShardLoopHooks
        {
            OnFrame = frame =>
            {
                var loop = Volatile.Read(ref loopRef)!;
                Assert.IsTrue(loop.IsShardThread);
                if (Thread.CurrentThread.IsThreadPoolThread)
                    Interlocked.Exchange(ref sawThreadPoolThread, 1);
                frameThreads.Add(Environment.CurrentManagedThreadId);
                frames.Add(frame);
                if (frames.Count == 2)
                    allFrames.Set();
            },
            OnWritten = _ =>
            {
                var loop = Volatile.Read(ref loopRef)!;
                Assert.IsTrue(loop.IsShardThread);
                if (Thread.CurrentThread.IsThreadPoolThread)
                    Interlocked.Exchange(ref sawThreadPoolThread, 1);
                writtenThreads.Add(Environment.CurrentManagedThreadId);
                written.Set();
            }
        };

        var loop = Http2ShardConnectionLoop.TryStart(transport, hooks, clientDescriptor: 7, shardCount: 2);
        Assert.IsNotNull(loop);
        Volatile.Write(ref loopRef, loop);
        try
        {
            Assert.AreEqual(1, loop.ShardIndex);
            Assert.AreEqual(2, loop.ShardCount);

            transport.Feed(Frame(Http2FrameType.Settings, 0, 0, 6));
            transport.Feed(Frame(Http2FrameType.Ping, 0, 0, 8));
            transport.Wake();
            Assert.IsTrue(allFrames.Wait(TimeSpan.FromSeconds(5)), "shard did not dispatch frames");
            Assert.AreEqual(2, frames.Count);
            Assert.AreEqual(Http2FrameType.Settings, frames[0].Type);
            Assert.AreEqual(6, frames[0].Payload.Length);
            Assert.AreEqual(Http2FrameType.Ping, frames[1].Type);
            Assert.AreEqual(8, frames[1].Payload.Length);

            loop.EnqueueWrite(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });
            Assert.IsTrue(written.Wait(TimeSpan.FromSeconds(5)), "shard did not flush write");
            Assert.IsTrue(transport.Written.TryDequeue(out var bytes));
            Assert.AreEqual(9, bytes.Length);

            loop.Post(() =>
            {
                Assert.IsTrue(loop.IsShardThread);
                postedThreads.Add(Environment.CurrentManagedThreadId);
                postedDone.Set();
            });
            Assert.IsTrue(postedDone.Wait(TimeSpan.FromSeconds(5)), "posted work did not run on shard");

            var shardThread = loop.ShardThreadId;
            Assert.AreNotEqual(Environment.CurrentManagedThreadId, shardThread);
            Assert.AreEqual(0, Volatile.Read(ref sawThreadPoolThread));
            foreach (var threadId in frameThreads)
                Assert.AreEqual(shardThread, threadId);
            foreach (var threadId in writtenThreads)
                Assert.AreEqual(shardThread, threadId);
            foreach (var threadId in postedThreads)
                Assert.AreEqual(shardThread, threadId);

            Assert.AreEqual(shardThread, transport.ReadThreadId);
            Assert.AreEqual(shardThread, transport.WriteThreadId);
            Assert.AreEqual(2, loop.FramesRead);
            Assert.AreEqual(9, loop.BytesWritten);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [TestMethod]
    public void PartialWriteStaysQueuedAndCompletesOnShard()
    {
        using var transport = new FakeTransport { MaxWritePerCall = 4 };
        using var written = new ManualResetEventSlim(false);
        var writtenSizes = new ConcurrentBag<int>();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks
        {
            OnWritten = size =>
            {
                writtenSizes.Add(size);
                written.Set();
            }
        }, clientDescriptor: 2, shardCount: 4);
        Assert.IsNotNull(loop);
        try
        {
            Assert.AreEqual(2, loop.ShardIndex);
            loop.EnqueueWrite(new byte[] { 10, 11, 12, 13, 14, 15, 16, 17, 18 });
            Assert.IsTrue(written.Wait(TimeSpan.FromSeconds(5)), "partial write did not complete");
            Assert.AreEqual(1, writtenSizes.Count);
            foreach (var size in writtenSizes)
                Assert.AreEqual(9, size);
            Assert.AreEqual(3, transport.WriteCalls);
            var total = 0;
            while (transport.Written.TryDequeue(out var chunk))
                total += chunk.Length;
            Assert.AreEqual(9, total);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [TestMethod]
    public async Task RunOnShardResumesAllAwaitsOnShardThread()
    {
        using var transport = new FakeTransport();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(),
            clientDescriptor: 0, shardCount: 1);
        Assert.IsNotNull(loop);
        var observed = new ConcurrentBag<int>();
        var sawThreadPool = 0;
        try
        {
            var work = loop.RunOnShard(async () =>
            {
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                observed.Add(Environment.CurrentManagedThreadId);
                ThreadPool.QueueUserWorkItem(_ => gate.TrySetResult(true));
                await gate.Task;
                if (Thread.CurrentThread.IsThreadPoolThread)
                    Interlocked.Exchange(ref sawThreadPool, 1);
                observed.Add(Environment.CurrentManagedThreadId);
                await Task.Yield();
                observed.Add(Environment.CurrentManagedThreadId);
            });

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await work.WaitAsync(timeout.Token);
            Assert.AreEqual(0, Volatile.Read(ref sawThreadPool));
            Assert.AreEqual(3, observed.Count);
            foreach (var threadId in observed)
                Assert.AreEqual(loop.ShardThreadId, threadId);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [TestMethod]
    public void DisposeAfterShortJoinTimeoutStillReleasesTransport()
    {
        using var transport = new BlockingTransport();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(),
            clientDescriptor: 0, shardCount: 1);
        Assert.IsNotNull(loop);
        try
        {
            Assert.IsTrue(transport.EnteredWait.Wait(TimeSpan.FromSeconds(5)), "shard did not park");
            Assert.IsFalse(loop.Stop(TimeSpan.FromMilliseconds(10)), "short join must report thread alive");
            Assert.AreEqual(0, transport.DisposeCount);
            transport.Release.Set();
            loop.Dispose();
            Assert.AreEqual(1, transport.DisposeCount);
        }
        finally
        {
            transport.Release.Set();
            loop.Dispose();
        }
    }

    [TestMethod]
    public void DisposeThatTimesOutReleasesWhenShardThreadExits()
    {
        using var transport = new BlockingTransport();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(),
            clientDescriptor: 0, shardCount: 1);
        Assert.IsNotNull(loop);
        try
        {
            Assert.IsTrue(transport.EnteredWait.Wait(TimeSpan.FromSeconds(5)), "shard did not park");
            loop.Dispose(TimeSpan.FromMilliseconds(10));
            Assert.AreEqual(0, transport.DisposeCount);
            transport.Release.Set();
            Assert.IsTrue(transport.Disposed.Wait(TimeSpan.FromSeconds(5)), "transport was never released");
            Assert.AreEqual(1, transport.DisposeCount);
        }
        finally
        {
            transport.Release.Set();
            loop.Dispose();
        }
    }

    [TestMethod]
    public void SendFromNonShardThreadAfterStopDoesNotHang()
    {
        using var transport = new FakeTransport();
        SynchronizationContext? shardContext = null;
        using var captured = new ManualResetEventSlim(false);
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(),
            clientDescriptor: 0, shardCount: 1);
        Assert.IsNotNull(loop);
        try
        {
            loop.Post(() =>
            {
                shardContext = SynchronizationContext.Current;
                captured.Set();
            });
            Assert.IsTrue(captured.Wait(TimeSpan.FromSeconds(5)), "shard did not expose its context");
            Assert.IsNotNull(shardContext);
            Assert.IsTrue(loop.Stop(TimeSpan.FromSeconds(5)));

            var executed = 0;
            var canceled = 0;
            var task = Task.Run(() =>
            {
                try
                {
                    shardContext.Send(_ => Interlocked.Increment(ref executed), null);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref canceled, 1);
                }
            });

            Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(5)), "Send after stop hung");
            Assert.AreEqual(1, Volatile.Read(ref canceled));
            Assert.AreEqual(0, Volatile.Read(ref executed));
        }
        finally
        {
            loop.Dispose();
        }
    }

    [TestMethod]
    public void RunOnShardAfterStopCancels()
    {
        using var transport = new FakeTransport();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(),
            clientDescriptor: 0, shardCount: 1);
        Assert.IsNotNull(loop);
        try
        {
            Assert.IsTrue(loop.Stop(TimeSpan.FromSeconds(5)));

            var ran = 0;
            var work = loop.RunOnShard(() =>
            {
                Interlocked.Increment(ref ran);
                return Task.CompletedTask;
            });

            var completed = Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
            Assert.AreSame(work, completed, "RunOnShard after stop hung");
            Assert.IsTrue(work.IsCanceled);
            Assert.AreEqual(0, Volatile.Read(ref ran));
        }
        finally
        {
            loop.Dispose();
        }
    }

    [TestMethod]
    public void StopCancelsQueuedRunOnShardWork()
    {
        using var transport = new BlockingTransport();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks(),
            clientDescriptor: 0, shardCount: 1);
        Assert.IsNotNull(loop);
        try
        {
            Assert.IsTrue(transport.EnteredWait.Wait(TimeSpan.FromSeconds(5)), "shard did not park");

            var ran = 0;
            var work = loop.RunOnShard(() =>
            {
                Interlocked.Increment(ref ran);
                return Task.CompletedTask;
            });

            loop.Stop(TimeSpan.FromMilliseconds(10));

            var completed = Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
            Assert.AreSame(work, completed, "queued RunOnShard was not canceled on stop");
            Assert.IsTrue(work.IsCanceled);
            Assert.AreEqual(0, Volatile.Read(ref ran));
        }
        finally
        {
            transport.Release.Set();
            loop.Dispose();
        }
    }

    private static byte[] Frame(Http2FrameType type, byte flags, int streamId, int payloadLength)
    {
        var frame = new byte[9 + payloadLength];
        frame[2] = (byte)payloadLength;
        frame[3] = (byte)type;
        frame[4] = flags;
        frame[5] = (byte)((streamId >> 24) & 0x7f);
        frame[6] = (byte)((streamId >> 16) & 0xff);
        frame[7] = (byte)((streamId >> 8) & 0xff);
        frame[8] = (byte)(streamId & 0xff);
        return frame;
    }

    private sealed class FakeTransport : IHttp2ShardTransport
    {
        private readonly object gate = new();
        private readonly Queue<byte> inbound = new();
        private readonly AutoResetEvent ready = new(false);
        private int readThreadId;
        private int writeThreadId;
        private int writeCalls;
        private int nextTurnPolls;

        internal ConcurrentQueue<byte[]> Written { get; } = new();

        internal int MaxWritePerCall { get; init; } = int.MaxValue;

        internal int ReadThreadId => Volatile.Read(ref readThreadId);

        internal int WriteThreadId => Volatile.Read(ref writeThreadId);

        internal int WriteCalls => Volatile.Read(ref writeCalls);

        internal int NextTurnPolls => Volatile.Read(ref nextTurnPolls);

        internal void Feed(byte[] bytes)
        {
            lock (gate)
            {
                foreach (var b in bytes)
                    inbound.Enqueue(b);
            }
        }

        public int TryRead(Span<byte> destination)
        {
            Volatile.Write(ref readThreadId, Environment.CurrentManagedThreadId);
            lock (gate)
            {
                if (inbound.Count == 0)
                {
                    Interlocked.Increment(ref nextTurnPolls);
                    return 0;
                }

                var count = 0;
                while (count < destination.Length && inbound.Count > 0)
                    destination[count++] = inbound.Dequeue();
                return count;
            }
        }

        public int TryWrite(ReadOnlySpan<byte> source)
        {
            Volatile.Write(ref writeThreadId, Environment.CurrentManagedThreadId);
            if (source.IsEmpty)
                return 0;

            // Return one chunk per shard turn: the loop must keep the unconsumed tail queued
            // and flush it after the next readiness turn rather than re-encoding or dropping it.
            var count = Math.Min(source.Length, MaxWritePerCall);
            var slice = source.Slice(0, count).ToArray();
            Written.Enqueue(slice);
            Interlocked.Increment(ref writeCalls);
            if (count < source.Length)
                ready.Set();
            return count;
        }

        public bool WaitForEvents(int timeoutMilliseconds)
        {
            return ready.WaitOne(timeoutMilliseconds);
        }

        public void Wake() => ready.Set();

        public void Dispose() => ready.Dispose();
    }

    private sealed class BlockingTransport : IHttp2ShardTransport
    {
        private int disposeCount;

        internal ManualResetEventSlim Release { get; } = new(false);

        internal ManualResetEventSlim EnteredWait { get; } = new(false);

        internal ManualResetEventSlim Disposed { get; } = new(false);

        internal int DisposeCount => Volatile.Read(ref disposeCount);

        public int TryRead(Span<byte> destination) => 0;

        public int TryWrite(ReadOnlySpan<byte> source) => 0;

        public bool WaitForEvents(int timeoutMilliseconds)
        {
            EnteredWait.Set();
            return Release.Wait(TimeSpan.FromSeconds(30));
        }

        public void Wake()
        {
        }

        public void Dispose()
        {
            Interlocked.Increment(ref disposeCount);
            Disposed.Set();
        }
    }
}
