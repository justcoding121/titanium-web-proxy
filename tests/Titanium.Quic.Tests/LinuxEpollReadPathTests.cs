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
        int expected = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        Assert.AreEqual(expected, LinuxEpollEngine.ReactorCount);
        Assert.IsTrue(LinuxEpollEngine.ReactorCount is >= 2 and <= 6);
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
    public async Task WaitReadableCompletesWithoutConsumingAndHonoursCancellation()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("epoll waits run on Linux.");
            return;
        }

        using (var pair = Pair())
        {
            Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
            Assert.IsNotNull(registration);
            using (registration)
            {
                Task pending = registration.WaitReadableAsync().AsTask();
                await Task.Delay(40);
                Assert.IsFalse(pending.IsCompleted, "the wait must park until the descriptor is readable");
                byte[] payload = { 1, 2, 3 };
                pair.Client.Send(payload);
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                byte[] buffer = new byte[8];
                Assert.AreEqual(3, await registration.ReadAsync(buffer),
                    "the readable wait must leave the bytes unread for the next read");
                Assert.AreEqual(1, buffer[0]);
                Assert.AreEqual(3, buffer[2]);
            }
        }

        using (var pair = Pair())
        {
            Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
            Assert.IsNotNull(registration);
            using (registration)
            {
                using var cancel = new CancellationTokenSource();
                Task pending = registration.WaitReadableAsync(cancel.Token).AsTask();
                await Task.Delay(40);
                await cancel.CancelAsync();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                    () => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }

        using (var pair = Pair())
        {
            Assert.IsTrue(LinuxEpollEngine.TryRegister(pair.Server, out LinuxEpollEngine.Registration? registration));
            Assert.IsNotNull(registration);
            pair.Client.Send(new byte[] { 7 });
            await Task.Delay(30);
            await registration.WaitReadableAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            byte[] buffer = new byte[1];
            Assert.AreEqual(1, await registration.ReadAsync(buffer));
            Assert.AreEqual(7, buffer[0]);
            registration.Dispose();
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
                () => registration.WaitReadableAsync().AsTask());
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
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);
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
        _ = slot.Park(new byte[4], CancellationToken.None).AsTask();
        Assert.IsTrue(slot.Reads.IsDirect);
        Assert.IsTrue(slot.Reads.Note(ref slot.Epoch, ref slot.Readable));
        Assert.IsFalse(slot.Reads.IsDirect);
    }

    [TestMethod]
    public void BeginRecvRetriesWhenAnEdgeArrivesDuringTheClear()
    {
        // The two halves of BeginRecv, composed deterministically. The epoch is read first and the flag is cleared
        // second, so an edge that lands in that window is exactly "the epoch moved before the clear". A thread spinning
        // on the epoch cannot force that window on every run, which is why the old version polled for it and failed when
        // the scheduler never produced the interleaving.
        int epoch = 0;
        bool readable = true;
        int observed = LinuxEpollEngine.EpollDirectRead.ObserveEdge(ref epoch);
        Assert.IsTrue(readable);

        // An edge lands between the read and the clear: the bump is what the second half must see.
        Interlocked.Increment(ref epoch);
        Assert.IsFalse(
            LinuxEpollEngine.EpollDirectRead.ClearUnlessAnEdgeArrived(ref readable, ref epoch, observed),
            "an edge in the window must retry the receive");
        Assert.IsTrue(readable, "the retry path restores readable so the byte that arrived is not lost");

        // No edge landed: the flag is cleared and the receive proceeds.
        observed = LinuxEpollEngine.EpollDirectRead.ObserveEdge(ref epoch);
        Assert.IsTrue(LinuxEpollEngine.EpollDirectRead.ClearUnlessAnEdgeArrived(ref readable, ref epoch, observed));
        Assert.IsFalse(readable);

        // The whole receive then runs from a readable flag and reports the bytes. A short read of 1 of the 2 bytes
        // offered drained the socket, so the flag is left cleared and the next receive parks instead of taking another
        // EAGAIN that edge-trigger would never re-raise.
        readable = true;
        bool eof = false;
        int disposed = 0;
        LinuxEpollEngine.IoStep step = LinuxEpollEngine.EpollDirectRead.Read(
            ref readable, ref epoch, ref eof, ref disposed, new byte[2], static _ => 1,
            static err => new IOException(err.ToString()), out int count, out _, out _);
        Assert.AreEqual(LinuxEpollEngine.IoStep.Done, step);
        Assert.IsFalse(eof);
        Assert.AreEqual(1, count);
        Assert.IsFalse(readable, "a short read of 1 of 2 bytes drained the socket");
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
            Assert.ThrowsExactly<InvalidOperationException>(() => slot.Park(new byte[4], CancellationToken.None).AsTask());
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
