using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxEpollReadPathTests
{
    [TestMethod]
    public void ReactorCount_ScalesWithCoresAndStaysInRange()
    {
        int expected = LinuxEpollEngine.ResolveShardCount(Environment.ProcessorCount);
        Assert.AreEqual(expected, LinuxEpollEngine.ReactorCount);
        Assert.IsTrue(LinuxEpollEngine.ReactorCount is >= 1 and <= 6);
    }

    [TestMethod]
    public void ResolveShardCount_HalvesTheCoresAndStaysInRange()
    {
        // Two reactors on a 4-vCPU benchmark runner: the load generator and origin share those cores,
        // so one reactor per core measurably cost more than the extra parallelism bought.
        Assert.AreEqual(2, LinuxEpollEngine.ResolveShardCount(0));
        Assert.AreEqual(2, LinuxEpollEngine.ResolveShardCount(1));
        Assert.AreEqual(2, LinuxEpollEngine.ResolveShardCount(2));
        Assert.AreEqual(2, LinuxEpollEngine.ResolveShardCount(4));
        Assert.AreEqual(3, LinuxEpollEngine.ResolveShardCount(6));
        Assert.AreEqual(4, LinuxEpollEngine.ResolveShardCount(8));
        Assert.AreEqual(6, LinuxEpollEngine.ResolveShardCount(12));
        Assert.AreEqual(6, LinuxEpollEngine.ResolveShardCount(32));
    }

    [TestMethod]
    public void SelectShard_PrefersTheClientReactorAndRotatesOtherwise()
    {
        Assert.AreEqual(0, LinuxEpollEngine.SelectShard(preferredShard: -1, rotation: 7, shardCount: 1));
        Assert.AreEqual(0, LinuxEpollEngine.SelectShard(preferredShard: 0, rotation: 5, shardCount: 4));
        Assert.AreEqual(3, LinuxEpollEngine.SelectShard(preferredShard: 3, rotation: 99, shardCount: 4));

        // An out-of-range preference falls through to the rotation, and a negative rotation still lands
        // in range rather than throwing on the array index.
        Assert.AreEqual(1, LinuxEpollEngine.SelectShard(preferredShard: 9, rotation: 5, shardCount: 4));
        Assert.AreEqual(3, LinuxEpollEngine.SelectShard(preferredShard: -1, rotation: -1, shardCount: 4));
        Assert.AreEqual(1, LinuxEpollEngine.SelectShard(preferredShard: -1, rotation: -3, shardCount: 4));
    }

    [TestMethod]
    public void SelectShard_SpreadsSequentialEvenDescriptorsEvenly()
    {
        // Linux numbers descriptors in ascending order, and a reverse proxy opens a client socket and
        // then an upstream socket per connection, so client descriptors step by two. Hashing the
        // descriptor put every one of them on reactor 0; the rotation must split them evenly.
        foreach (int shardCount in new[] { 2, 4 })
        {
            var counts = new int[shardCount];
            for (var rotation = 1; rotation <= 64; rotation++)
            {
                counts[LinuxEpollEngine.SelectShard(preferredShard: -1, rotation, shardCount)]++;
            }

            foreach (int count in counts)
            {
                Assert.AreEqual(64 / shardCount, count, $"{shardCount} reactors, counts: {string.Join(',', counts)}");
            }
        }
    }

    /// <summary>
    /// The shape that actually regressed: 64 clients accepted back to back, each with its upstream
    /// socket pinned to the client's reactor. Every client plus its upstream must be on one reactor,
    /// and the pairs must be split across both.
    /// </summary>
    [TestMethod]
    public void SelectShard_PinsEachUpstreamToItsClientAndBalancesThePairs()
    {
        const int clients = 64;
        const int shardCount = 2;
        var perShard = new int[shardCount];

        for (var i = 0; i < clients; i++)
        {
            int clientShard = LinuxEpollEngine.SelectShard(preferredShard: -1, rotation: i + 1, shardCount);
            int upstreamShard = LinuxEpollEngine.SelectShard(clientShard, rotation: i + 1, shardCount);
            Assert.AreEqual(clientShard, upstreamShard, "the upstream socket must share the client's reactor.");
            perShard[clientShard]++;
        }

        CollectionAssert.AreEqual(new[] { clients / shardCount, clients / shardCount }, perShard);
    }

    [TestMethod]
    [Timeout(15000)]
    public void PreferredShard_PinsBothSocketsAndRemovalStaysOnThatShard()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("epoll registration runs on Linux.");
            return;
        }

        using Paired pair = Pair();
        Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, preferredShard: 0, out LinuxEpollEngine.Registration? first));
        Assert.IsNotNull(first);
        using (first)
        {
            Assert.AreEqual(0, first!.ShardIndex);
            Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Client, first.ShardIndex, out LinuxEpollEngine.Registration? second));
            Assert.IsNotNull(second);
            using (second)
            {
                Assert.AreEqual(first.ShardIndex, second!.ShardIndex);
            }
        }

        Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, preferredShard: -1, out LinuxEpollEngine.Registration? rotated));
        using (rotated)
        {
            Assert.IsTrue(rotated!.ShardIndex >= 0 && rotated.ShardIndex < LinuxEpollEngine.ReactorCount);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ShortReadThenALaterByteCompletes()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("epoll reads run on Linux.");
            return;
        }

        using var pair = Pair();
        Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
        Assert.IsNotNull(registration);
        using (registration)
        {
            pair.Client.Send(new byte[] { 1, 2, 3 });
            byte[] buffer = new byte[32];
            int first = await registration.ReadAsync(buffer);
            Assert.AreEqual(3, first);
            pair.Client.Send(new byte[] { 9 });
            int second = await registration.ReadAsync(buffer);
            Assert.AreEqual(1, second);
            Assert.AreEqual(9, buffer[0]);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task AFullBufferDoesNotStrandTheTail()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("epoll reads run on Linux.");
            return;
        }

        using var pair = Pair();
        Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
        Assert.IsNotNull(registration);
        using (registration)
        {
            pair.Client.Send(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            await Task.Delay(30);
            byte[] head = new byte[4];
            Assert.AreEqual(4, await registration.ReadAsync(head));
            byte[] tail = new byte[4];
            Task<int> pending = registration.ReadAsync(tail).AsTask();
            Task finished = await Task.WhenAny(pending, Task.Delay(2000));
            Assert.AreSame(pending, finished);
            Assert.AreEqual(4, await pending);
            CollectionAssert.AreEqual(new byte[] { 5, 6, 7, 8 }, tail);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task CancellingAParkedReadCompletes()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("epoll reads run on Linux.");
            return;
        }

        using var pair = Pair();
        Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
        Assert.IsNotNull(registration);
        using (registration)
        {
            using var cancel = new CancellationTokenSource();
            Task<int> pending = registration.ReadAsync(new byte[8], cancel.Token).AsTask();
            await Task.Delay(40);
            await cancel.CancelAsync();
            Task finished = await Task.WhenAny(pending, Task.Delay(3000));
            Assert.AreSame(pending, finished);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await pending);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ProvidedBuffersDrainABurst()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("epoll reads run on Linux.");
            return;
        }

        using var pair = Pair();
        Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
        Assert.IsNotNull(registration);
        using (registration)
        {
            byte[] payload = new byte[64];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)i;
            }

            pair.Client.Send(payload);
            await Task.Delay(30);
            byte[] one = new byte[1];
            for (int i = 0; i < payload.Length; i++)
            {
                int read = await registration.ReadAsync(one);
                Assert.AreEqual(1, read, "byte " + i);
                Assert.AreEqual(payload[i], one[0], "value " + i);
            }
        }
    }

    [TestMethod]
    public void ShortReadLeavesTheSocketQuietAndAFullBufferStaysReadable()
    {
        bool readable = true;
        int epoch = 3;
        bool eof = false;
        Assert.IsTrue(LinuxEpollEngine.EpollDirectRead.BeginRecv(ref readable, ref epoch, out int observed));
        Assert.IsFalse(readable);
        Assert.AreEqual(3, observed);

        LinuxEpollEngine.IoStep shortRead = LinuxEpollEngine.EpollDirectRead.AfterRecv(
            1, 4, observed, ref readable, ref epoch, ref eof, out int count, out int errno);
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, shortRead);
        Assert.AreEqual(1, count);
        Assert.AreEqual(0, errno);
        Assert.IsFalse(readable);
        Assert.IsFalse(eof);

        readable = false;
        LinuxEpollEngine.IoStep shutdown = LinuxEpollEngine.EpollDirectRead.AfterRecv(
            1, 4, observed, ref readable, ref epoch, ref eof, out count, out errno, peerShutdown: true);
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, shutdown);
        Assert.AreEqual(1, count);
        Assert.IsTrue(readable, "a FIN already signaled on this edge must be recv'd, not parked");
        Assert.IsFalse(eof);

        LinuxEpollEngine.IoStep full = LinuxEpollEngine.EpollDirectRead.AfterRecv(
            4, 4, observed, ref readable, ref epoch, ref eof, out count, out errno);
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, full);
        Assert.IsTrue(readable);
        Assert.AreEqual(4, count);
    }

    [TestMethod]
    [Timeout(5000)]
    public async Task PeerShutdownShortReadObservesEofWithoutParking()
    {
        int reads = 0;
        var registration = new LinuxEpollEngine.Registration(buffer =>
            buffer.Length == 0 ? 0 : reads++ == 0 ? 5 : 0);

        registration.OnReady((uint)(LinuxEpollNative.EpollIn | LinuxEpollNative.EpollRdHup));
        byte[] buffer = new byte[32];
        Assert.AreEqual(5, await registration.ReadAsync(buffer));

        ValueTask<int> eof = registration.ReadAsync(buffer);
        Assert.IsTrue(eof.IsCompletedSuccessfully, "a FIN already queued on this edge must not park");
        Assert.AreEqual(0, await eof);
    }

    [TestMethod]
    [Timeout(5000)]
    public async Task ShortReadWithoutPeerShutdownStillParks()
    {
        int reads = 0;
        var registration = new LinuxEpollEngine.Registration(_ => reads++ == 0 ? 5 : 0);
        registration.OnReady((uint)LinuxEpollNative.EpollIn);
        byte[] buffer = new byte[32];
        Assert.AreEqual(5, await registration.ReadAsync(buffer));

        using var cts = new CancellationTokenSource();
        ValueTask<int> parked = registration.ReadAsync(buffer, cts.Token);
        Assert.IsFalse(parked.IsCompleted, "a short read with the peer still open must park");
        cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () => await parked);
    }

    [TestMethod]
    public void RecvOutcomesCoverEofIntrAgainAndHardErrors()
    {
        bool readable = false;
        int epoch = 1;
        bool eof = false;
        Assert.AreEqual(
            LinuxEpollEngine.IoStep.Done,
            LinuxEpollEngine.EpollDirectRead.AfterRecv(0, 8, epoch, ref readable, ref epoch, ref eof, out _, out _));
        Assert.IsTrue(eof);

        eof = false;
        readable = false;
        Assert.AreEqual(
            LinuxEpollEngine.IoStep.Retry,
            LinuxEpollEngine.EpollDirectRead.AfterRecv(-4, 8, epoch, ref readable, ref epoch, ref eof, out _, out int errno));
        Assert.IsTrue(readable);
        Assert.AreEqual(0, errno);

        readable = false;
        Assert.AreEqual(
            LinuxEpollEngine.IoStep.Park,
            LinuxEpollEngine.EpollDirectRead.AfterRecv(-11, 8, epoch, ref readable, ref epoch, ref eof, out _, out _));
        Assert.IsFalse(readable);

        readable = false;
        epoch = 9;
        Assert.AreEqual(
            LinuxEpollEngine.IoStep.Retry,
            LinuxEpollEngine.EpollDirectRead.AfterRecv(-11, 8, 4, ref readable, ref epoch, ref eof, out _, out _));
        Assert.IsTrue(readable);

        readable = false;
        Assert.AreEqual(
            LinuxEpollEngine.IoStep.Done,
            LinuxEpollEngine.EpollDirectRead.AfterRecv(-104, 8, epoch, ref readable, ref epoch, ref eof, out _, out errno));
        Assert.AreEqual(104, errno);
        Assert.IsFalse(readable);
    }

    [TestMethod]
    public void ReadAppliesDisposeEofAndRecvWithoutAReactor()
    {
        var slot = new ReadSlot();
        slot.Disposed = 1;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, slot.Read(_ => 1, out _, out Exception? disposed));
        Assert.IsInstanceOfType<ObjectDisposedException>(disposed);

        slot.Disposed = 0;
        slot.Eof = true;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, slot.Read(_ => 1, out _, out _));

        slot.Eof = false;
        slot.Readable = false;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Park, slot.Read(_ => 1, out _, out _));

        slot.Readable = true;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, slot.Read(_ => 1, out int count, out Exception? none));
        Assert.AreEqual(1, count);
        Assert.IsNull(none);
        Assert.IsFalse(slot.Readable);

        slot.Readable = true;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, slot.Read(buffer => buffer.Length, out count, out _));
        Assert.IsTrue(slot.Readable);

        slot.Readable = true;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, slot.Read(_ => throw new ObjectDisposedException("socket"), out _, out Exception? closed));
        Assert.IsInstanceOfType<ObjectDisposedException>(closed);

        slot.Readable = true;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, slot.Read(_ => -104, out _, out Exception? reset));
        Assert.IsInstanceOfType<IOException>(reset);

        slot.Readable = true;
        Assert.AreEqual(LinuxEpollEngine.IoStep.Park, slot.Read(_ => -11, out _, out _));
        Assert.IsFalse(slot.Readable);

        int epoch = slot.Epoch;
        Assert.IsFalse(slot.Reads.Note(ref slot.Epoch, ref slot.Readable));
        Assert.IsTrue(slot.Readable);
        Assert.IsTrue(slot.Epoch > epoch);
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        _ = slot.Park(new byte[4], CancellationToken.None);
        Assert.IsTrue(slot.Reads.IsDirect);
        Assert.IsTrue(slot.Reads.Note(ref slot.Epoch, ref slot.Readable));
        Assert.IsFalse(slot.Reads.IsDirect);
    }

    [TestMethod]
    public void BeginRecvRetriesWhenAnEdgeArrivesDuringTheClear()
    {
        var readable = true;
        var epoch = 0;
        var stop = 0;
        var hits = 0;
        var readHits = 0;
        bool eof = false;
        int disposed = 0;
        var worker = Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                Interlocked.Increment(ref epoch);
            }
        });
        for (var i = 0; i < 200000 && (hits == 0 || readHits == 0); i++)
        {
            readable = true;
            if (!LinuxEpollEngine.EpollDirectRead.BeginRecv(ref readable, ref epoch, out _))
            {
                hits++;
                Assert.IsTrue(readable);
            }

            readable = true;
            if (LinuxEpollEngine.EpollDirectRead.Read(
                    ref readable, ref epoch, ref eof, ref disposed, new byte[2], static _ => 1, static err => new IOException(err.ToString()), out _, out _, out _)
                == LinuxEpollEngine.IoStep.Retry)
            {
                readHits++;
            }
        }

        Volatile.Write(ref stop, 1);
        worker.Wait();
        Assert.IsTrue(hits > 0);
        Assert.IsTrue(readHits > 0);
    }

    [TestMethod]
    public async Task ParkedReadCompletesFromTheSlotWithoutAllocatingAStateMachine()
    {
        var slot = new ReadSlot();
        slot.FinishIf(false);
        slot.Reads.FailIfPending(slot.Gate, new ObjectDisposedException("LinuxEpollStream"));
        slot.Next = LinuxEpollEngine.IoStep.Done;
        slot.NextCount = 6;
        ValueTask<int> ready = slot.Park(new byte[8], CancellationToken.None);
        Assert.IsTrue(ready.IsCompletedSuccessfully);
        Assert.AreEqual(6, await ready);

        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> parked = slot.Park(new byte[8], CancellationToken.None);
        Assert.IsFalse(parked.IsCompleted);
        Assert.IsTrue(slot.Reads.IsDirect);
        slot.Next = LinuxEpollEngine.IoStep.Done;
        slot.NextCount = 2;
        slot.FinishIf(true);
        Assert.AreEqual(2, await parked);
    }

    [TestMethod]
    public async Task CancellingAndFailingAParkedReadCompleteOnce()
    {
        var slot = new ReadSlot();
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        using var cancel = new CancellationTokenSource();
        ValueTask<int> parked = slot.Park(new byte[4], cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);

        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> second = slot.Park(new byte[4], CancellationToken.None);
        slot.Reads.Fail(slot.Gate, new ObjectDisposedException("LinuxEpollStream"));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await second);

        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        using var early = new CancellationTokenSource();
        await early.CancelAsync();
        ValueTask<int> already = slot.Park(new byte[4], early.Token);
        Assert.IsTrue(already.IsCanceled);
    }

    [TestMethod]
    public async Task ParkHandlesRetryDisposedOverlapAndALostEdge()
    {
        var slot = new ReadSlot();
        slot.Script.Add(LinuxEpollEngine.IoStep.Retry);
        slot.Script.Add(LinuxEpollEngine.IoStep.Done);
        slot.NextCount = 3;
        Assert.AreEqual(3, await slot.Park(new byte[4], CancellationToken.None));

        slot.Script.Clear();
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Disposed = 1;
        ValueTask<int> dead = slot.Park(new byte[4], CancellationToken.None);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await dead);
        slot.Disposed = 0;

        slot.Waiter = LinuxEpollEngine.WaitOp.Rent();
        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => slot.Park(new byte[4], CancellationToken.None));
        }
        finally
        {
            slot.Waiter.Recycle();
            slot.Waiter = null;
        }

        slot.Readable = true;
        slot.Script.Add(LinuxEpollEngine.IoStep.Park);
        slot.Script.Add(LinuxEpollEngine.IoStep.Done);
        slot.NextCount = 1;
        Assert.AreEqual(1, await slot.Park(new byte[4], CancellationToken.None));
    }

    [TestMethod]
    public async Task FinishCoversCancelErrorRearmAndASingleWinner()
    {
        var slot = new ReadSlot();
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        using var cancel = new CancellationTokenSource();
        ValueTask<int> parked = slot.Park(new byte[4], cancel.Token);
        await cancel.CancelAsync();
        slot.TokenCancelled = true;
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Finish();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);

        slot.TokenCancelled = false;
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> failed = slot.Park(new byte[4], CancellationToken.None);
        slot.NextError = new IOException("reset");
        slot.Next = LinuxEpollEngine.IoStep.Done;
        slot.Finish();
        await Assert.ThrowsExactlyAsync<IOException>(async () => await failed);

        slot.NextError = null;
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> overlapped = slot.Park(new byte[4], CancellationToken.None);
        slot.HoldPark = true;
        slot.Finish();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await overlapped);

        slot.HoldPark = false;
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> rearm = slot.Park(new byte[4], CancellationToken.None);
        Assert.IsTrue(slot.Reads.Take());
        int rearms = slot.Rearms;
        slot.HoldPark = true;
        slot.Finish();
        Assert.IsTrue(slot.Rearms > rearms);
        Assert.IsTrue(slot.Reads.IsDirect);
        slot.HoldPark = false;
        slot.Next = LinuxEpollEngine.IoStep.Done;
        slot.NextCount = 5;
        slot.Finish();
        Assert.AreEqual(5, await rearm);

        Assert.IsTrue(slot.Reads.Take());
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> once = slot.Park(new byte[4], CancellationToken.None);
        slot.Next = LinuxEpollEngine.IoStep.Done;
        slot.NextCount = 7;
        slot.Finish();
        slot.Reads.Cancel(slot.Gate);
        Assert.AreEqual(7, await once);

        slot.Reads.Take();
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> other = slot.Park(new byte[4], CancellationToken.None);
        slot.Reads.Cancel(slot.Gate);
        slot.Next = LinuxEpollEngine.IoStep.Done;
        slot.NextCount = 1;
        slot.Finish();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await other);
    }

    [TestMethod]
    public void FinishTurnsAProbeThrowIntoAFailedRead()
    {
        var slot = new ReadSlot();
        slot.Next = LinuxEpollEngine.IoStep.Park;
        slot.Readable = false;
        ValueTask<int> parked = slot.Park(new byte[2], CancellationToken.None);
        slot.ThrowOnRead = true;
        slot.Finish();
        Assert.ThrowsExactly<InvalidOperationException>(() => parked.GetAwaiter().GetResult());
    }

    private sealed class ReadSlot
    {
        internal readonly LinuxEpollEngine.EpollDirectRead Reads = new();
        internal bool Readable = true;
        internal int Epoch = 1;
        internal int Disposed;
        internal LinuxEpollEngine.WaitOp? Waiter;
        internal readonly Lock Gate = new();
        internal int Rearms;
        internal int NextCount;
        internal Exception? NextError;
        internal LinuxEpollEngine.IoStep Next = LinuxEpollEngine.IoStep.Done;
        internal readonly System.Collections.Generic.List<LinuxEpollEngine.IoStep> Script = new();
        internal bool HoldPark;
        internal bool TokenCancelled;
        internal bool ThrowOnRead;

        internal ValueTask<int> Park(byte[] buffer, CancellationToken token)
            => Reads.Park(
                buffer,
                Epoch,
                ref Readable,
                ref Epoch,
                ref Disposed,
                ref Waiter,
                Gate,
                Rearm,
                Probe,
                static state => ((ReadSlot)state!).Reads.Cancel(((ReadSlot)state!).Gate),
                this,
                token);

        internal void Finish()
            => Reads.Finish(ref Readable, ref Epoch, ref Disposed, ref Waiter, Gate, Rearm, Probe);

        internal void FinishIf(bool pending)
            => Reads.FinishIf(pending, ref Readable, ref Epoch, ref Disposed, ref Waiter, Gate, Rearm, Probe);

        internal bool Eof;

        internal LinuxEpollEngine.IoStep Read(Func<Span<byte>, int> receive, out int count, out Exception? error)
            => LinuxEpollEngine.EpollDirectRead.Read(
                ref Readable, ref Epoch, ref Eof, ref Disposed, new byte[4], receive, err => new IOException(err.ToString()), out count, out error, out _);

        private void Rearm() => Rearms++;

        private LinuxEpollEngine.IoStep Probe(Span<byte> buffer, out int count, out Exception? error, out int epoch)
        {
            if (ThrowOnRead)
            {
                throw new InvalidOperationException("probe");
            }

            count = NextCount;
            error = NextError;
            epoch = Epoch;
            if (TokenCancelled)
            {
                return LinuxEpollEngine.IoStep.Park;
            }

            if (Script.Count > 0)
            {
                LinuxEpollEngine.IoStep step = Script[0];
                Script.RemoveAt(0);
                return step;
            }

            if (HoldPark)
            {
                return LinuxEpollEngine.IoStep.Park;
            }

            return Next;
        }
    }

    private static Paired Pair()
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        Socket server = listener.Accept();
        listener.Dispose();
        return new Paired(client, server);
    }

    private sealed class Paired : IDisposable
    {
        internal Paired(Socket client, Socket server)
        {
            Client = client;
            Server = server;
        }

        internal Socket Client { get; }

        internal Socket Server { get; }

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }
}
