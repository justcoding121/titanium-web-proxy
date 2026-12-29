using System;
using System.Diagnostics;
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
public sealed class LinuxIoUringSlotReuseTests
{
    [TestMethod]
    [Timeout(15000)]
    public async Task SlotReuse_BumpsGenerationAndDropsStaleReset()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration first = drive.Adopt();
        int slot = first.Slot;
        Assert.AreEqual(1, first.Generation);
        int free = drive.Shard.FreeCountForTests;
        first.Dispose();
        Assert.IsFalse(drive.Shard.SlotOccupiedForTests(slot));
        Assert.AreEqual(free + 1, drive.Shard.FreeCountForTests);
        Assert.AreEqual(2, drive.Shard.GenerationForTests(slot));

        LinuxIoUringEngine.Registration second = drive.Adopt();
        Assert.AreEqual(slot, second.Slot);
        Assert.AreEqual(2, second.Generation);
        var buffer = new byte[4];
        ValueTask<int> read = second.ReadAsync(buffer, CancellationToken.None);
        drive.Shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, 1, slot), -104, 0);
        Assert.AreEqual(0, drive.Shard.RecycledForTests);
        Assert.IsFalse(read.IsCompleted);

        uint flagged = LinuxIoUringNative.CqeBuffer | (7u << LinuxIoUringNative.CqeBufferShift);
        drive.Shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, 1, slot), -104, flagged);
        Assert.AreEqual(1, drive.Shard.RecycledForTests);
        Assert.AreEqual(7, drive.Shard.LastRecycledForTests);
        Assert.IsFalse(read.IsCompleted);

        drive.Shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancel, 0, 0), 0, 0);
        drive.Shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, 1, 0), 4, flagged);
        Assert.AreEqual(2, drive.Shard.RecycledForTests);
        drive.Shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, second.Generation, slot), 0, 0);
        Assert.AreEqual(0, await read);
    }

    [TestMethod]
    [Timeout(15000)]
    public void Generation_SkipsNonPositiveAndWrapsWhenItOverflows()
    {
        using var drive = new Drive();
        int zero = drive.Shard.NextFreeSlotForTests;
        drive.Shard.SetGenerationForTests(zero, 0);
        LinuxIoUringEngine.Registration normalized = drive.Adopt();
        Assert.AreEqual(zero, normalized.Slot);
        Assert.AreEqual(1, normalized.Generation);

        int negative = drive.Shard.NextFreeSlotForTests;
        drive.Shard.SetGenerationForTests(negative, -4);
        LinuxIoUringEngine.Registration skipped = drive.Adopt();
        Assert.AreEqual(1, skipped.Generation);

        int packed = drive.Shard.NextFreeSlotForTests;
        drive.Shard.SetGenerationForTests(packed, 0xFFFFFF);
        LinuxIoUringEngine.Registration high = drive.Adopt();
        Assert.AreEqual(0xFFFFFF, high.Generation);
        int highSlot = high.Slot;
        high.Dispose();
        Assert.AreEqual(1, drive.Shard.GenerationForTests(highSlot));
        LinuxIoUringEngine.Registration wrapped = drive.Adopt();
        Assert.AreEqual(highSlot, wrapped.Slot);
        Assert.AreEqual(1, wrapped.Generation);

        LinuxIoUringEngine.Registration overflow = drive.Adopt();
        int overflowSlot = overflow.Slot;
        drive.Shard.SetGenerationForTests(overflowSlot, int.MaxValue);
        overflow.Dispose();
        Assert.AreEqual(1, drive.Shard.GenerationForTests(overflowSlot));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task Dispose_DefersCloseUntilTheLastInFlightCompletion()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int slot = registration.Slot;
        drive.Shard.RequestArm(registration);
        registration.SendProbeForTests = static _ => 0;
        ValueTask write = registration.WriteAsync(new byte[] { 4, 5, 6, 7 }, CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(2, registration.InFlightForTests);
        ulong recv = registration.ArmedRecvUserDataForTests;
        ulong send = registration.PostedSendUserDataForTests;
        (Socket owned, Socket peer) = ConnectedPair();
        using (peer)
        {
            var started = Stopwatch.StartNew();
            registration.Dispose(owned);
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
            Assert.IsFalse(owned.SafeHandle.IsClosed);
            Assert.AreEqual(0, registration.FinalizedForTests);
            Assert.AreEqual(1, drive.Shard.GenerationForTests(slot));
            Assert.IsTrue(drive.Shard.SlotOccupiedForTests(slot));
            registration.FinishIfDisposing();
            Assert.IsTrue(drive.Shard.SlotOccupiedForTests(slot));
            Assert.IsFalse(owned.SafeHandle.IsClosed);

            drive.Shard.DeliverForTests(recv, -LinuxIoUringNative.Ecanceled, 0);
            Assert.AreEqual(1, registration.InFlightForTests);
            Assert.AreEqual(1, drive.Shard.GenerationForTests(slot));
            Assert.IsFalse(owned.SafeHandle.IsClosed);
            drive.Shard.DeliverForTests(send, 4, 0);
            Assert.AreEqual(0, registration.InFlightForTests);
            Assert.AreEqual(2, drive.Shard.GenerationForTests(slot));
            Assert.IsFalse(drive.Shard.SlotOccupiedForTests(slot));
            Assert.IsTrue(SpinWait.SpinUntil(() => owned.SafeHandle.IsClosed, TimeSpan.FromSeconds(2)));
            Assert.AreEqual(1, registration.FinalizedForTests);
            registration.FinishIfDisposing();
            Assert.AreEqual(1, registration.FinalizedForTests);
        }

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await write);
    }

    [TestMethod]
    [Timeout(15000)]
    public void Dispose_ClosesImmediatelyWhenNothingIsInFlight()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int slot = registration.Slot;
        (Socket owned, Socket peer) = ConnectedPair();
        using (peer)
        {
            registration.FinishIfDisposing();
            var started = Stopwatch.StartNew();
            registration.Dispose(owned);
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
            Assert.IsTrue(owned.SafeHandle.IsClosed);
            Assert.AreEqual(2, drive.Shard.GenerationForTests(slot));
            Assert.IsFalse(drive.Shard.SlotOccupiedForTests(slot));
            Assert.AreEqual(1, registration.FinalizedForTests);
            registration.NotifyShardStopped();
            registration.EnterFlight();
            registration.ExitFlight();
            Assert.AreEqual(1, registration.FinalizedForTests);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void Dispose_IgnoresShutdownOnAnAlreadyClosedSocket()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int slot = registration.Slot;
        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        closed.Dispose();
        registration.Dispose(closed);
        Assert.AreEqual(2, drive.Shard.GenerationForTests(slot));
        Assert.AreEqual(1, registration.FinalizedForTests);

        LinuxIoUringEngine.Registration second = drive.Adopt();
        int secondSlot = second.Slot;
        int generation = drive.Shard.GenerationForTests(secondSlot);
        using var bound = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        bound.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        second.Dispose(bound);
        Assert.IsTrue(bound.SafeHandle.IsClosed);
        Assert.AreEqual(generation + 1, drive.Shard.GenerationForTests(secondSlot));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task Dispose_DropsQueuedRecvAndSendBeforeKernelSubmit()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int slot = registration.Slot;
        drive.Shard.RequestArm(registration);
        registration.SendProbeForTests = static _ => 0;
        ValueTask write = registration.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
        LinuxIoUringEngine.Ticket? queued = registration.QueuedSendForTests();
        Assert.IsNotNull(queued);

        var started = Stopwatch.StartNew();
        registration.Dispose();
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
        Assert.AreEqual(2, drive.Shard.GenerationForTests(slot));
        Assert.IsFalse(queued!.TryCommitSend(1));
        drive.Shard.DrainForTests();
        Assert.AreEqual(0, drive.Ring.PendingSubmissions);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await write);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task RingFull_RollsBackRecvAndSendWithoutPosting()
    {
        using var drive = new Drive();
        Assert.AreEqual(8, drive.Shard.FillRingForTests());
        LinuxIoUringEngine.Registration armed = drive.Adopt();
        drive.Shard.RequestArm(armed);
        for (int i = 0; i < 8; i++)
        {
            LinuxIoUringEngine.Registration extra = drive.Adopt();
            drive.Shard.RequestArm(extra);
        }

        drive.Shard.DrainForTests();
        Assert.AreEqual(1, armed.InFlightForTests);
        Assert.AreEqual(8, drive.Ring.PendingSubmissions);
        Assert.IsTrue(drive.Shard.PendingArmsForTests >= 1);
        var started = Stopwatch.StartNew();
        armed.Dispose();
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, armed.InFlightForTests);

        using var sends = new Drive();
        Assert.AreEqual(8, sends.Shard.FillRingForTests());
        LinuxIoUringEngine.Registration writer = sends.Adopt();
        writer.SendProbeForTests = static _ => 0;
        ValueTask write = writer.WriteAsync(new byte[] { 9, 8, 7 }, CancellationToken.None);
        sends.Shard.DrainForTests();
        Assert.AreEqual(1, writer.InFlightForTests);
        Assert.AreEqual(8, sends.Ring.PendingSubmissions);
        started.Restart();
        writer.Dispose();
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, writer.InFlightForTests);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await write);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task PartialSend_StaysInFlightUntilTheFinalCompletion()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        registration.SendProbeForTests = static _ => 0;
        ValueTask write = registration.WriteAsync(new byte[] { 1, 2, 3, 4 }, CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        ulong userData = registration.PostedSendUserDataForTests;
        LinuxIoUringNative.Unpack(userData, out _, out _, out int id);
        uint flagged = LinuxIoUringNative.CqeBuffer | (4u << LinuxIoUringNative.CqeBufferShift);
        drive.Shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, 2, id), 4, flagged);
        Assert.AreEqual(1, drive.Shard.RecycledForTests);
        Assert.AreEqual(4, drive.Shard.LastRecycledForTests);
        Assert.AreEqual(1, registration.InFlightForTests);
        Assert.IsFalse(write.IsCompleted);

        drive.Shard.DeliverForTests(userData, 1, 0);
        Assert.AreEqual(1, registration.InFlightForTests);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Shard.DeliverForTests(userData, 3, 0);
        Assert.AreEqual(0, registration.InFlightForTests);
        await write;
    }

    [TestMethod]
    [Timeout(15000)]
    public void RecvFlight_HoldsAcrossMoreAndEnobufsUntilEof()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        drive.Shard.RequestArm(registration);
        Assert.IsTrue(drive.Shard.DrainForTests());
        ulong recv = registration.ArmedRecvUserDataForTests;
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Shard.DeliverForTests(recv, 1, LinuxIoUringNative.CqeMore);
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Shard.DeliverForTests(recv, -LinuxIoUringNative.Enobufs, 0);
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Shard.DeliverForTests(recv, 0, 0);
        Assert.AreEqual(0, registration.InFlightForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public void UnboundSendTracking_IsRejected()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Ticket ticket = drive.Shard.CreateTicket();
        Assert.IsFalse(ticket.TryCommitSend(1));
        Assert.IsFalse(ticket.RollbackSend());
        ticket.FailUntracked();

        LinuxIoUringEngine.Registration registration = drive.Adopt();
        registration.SendProbeForTests = static _ => 0;
        _ = registration.WriteAsync(new byte[] { 1, 2 }, CancellationToken.None).AsTask();
        LinuxIoUringEngine.Ticket? queued = registration.QueuedSendForTests();
        Assert.IsNotNull(queued);
        registration.Dispose();
        Assert.IsFalse(queued!.TryCommitSend(9));
        queued.FailUntracked();
    }

    [TestMethod]
    [Timeout(15000)]
    public void ReactorThread_HopsDisposeUntilTheSlotIsReleased()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int slot = registration.Slot;
        drive.Shard.MarkReactorForTests();
        registration.Dispose();
        Assert.IsTrue(SpinWait.SpinUntil(() => drive.Shard.GenerationForTests(slot) == 2, TimeSpan.FromSeconds(2)));
        drive.Shard.ClearReactorForTests();
    }

    [TestMethod]
    [Timeout(15000)]
    public void ShardStop_FinalizesADisposingRegistration()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int slot = registration.Slot;
        drive.Shard.RequestArm(registration);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);
        (Socket owned, Socket peer) = ConnectedPair();
        using (peer)
        {
            var started = Stopwatch.StartNew();
            registration.Dispose(owned);
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
            Assert.IsFalse(owned.SafeHandle.IsClosed);
            Assert.IsTrue(drive.Shard.SlotOccupiedForTests(slot));
            drive.Shard.Dispose();
            Assert.IsFalse(drive.Shard.SlotOccupiedForTests(slot));
            Assert.IsTrue(owned.SafeHandle.IsClosed);
            Assert.AreEqual(1, registration.FinalizedForTests);
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task StaleResetOnSlotReuse_StillReadsThePeerByte()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeTcp())
        {
            Assert.Inconclusive("io_uring TCP is not available.");
            return;
        }

        using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(8, 2048);
        Assert.IsNotNull(shard);
        using var listener = Listen();
        using Socket clientA = Connect(listener);
        using Socket serverA = listener.Accept();
        LinuxIoUringEngine.Registration? first = shard!.Register(serverA);
        Assert.IsNotNull(first);
        int slot = first!.Slot;
        Assert.AreEqual(1, first.Generation);
        var ignored = new byte[4];
        ValueTask<int> parked = first.ReadAsync(ignored, CancellationToken.None);
        Assert.IsTrue(SpinWait.SpinUntil(() => first.InFlightForTests > 0, TimeSpan.FromSeconds(2)));
        first.Dispose();
        Assert.ThrowsExactly<IOException>(() => parked.AsTask().GetAwaiter().GetResult());
        Assert.IsTrue(SpinWait.SpinUntil(() => shard.GenerationForTests(slot) == 2, TimeSpan.FromSeconds(2)));

        using Socket clientB = Connect(listener);
        using Socket serverB = listener.Accept();
        LinuxIoUringEngine.Registration? second = shard.Register(serverB);
        Assert.IsNotNull(second);
        Assert.AreEqual(slot, second!.Slot);
        Assert.AreEqual(2, second.Generation);
        var buffer = new byte[1];
        ValueTask<int> read = second.ReadAsync(buffer, CancellationToken.None);
        Assert.IsTrue(SpinWait.SpinUntil(() => second.InFlightForTests > 0, TimeSpan.FromSeconds(2)));
        shard.DeliverForTests(LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, 1, slot), -104, 0);
        await Task.Delay(50, CancellationToken.None);
        Assert.IsFalse(read.IsCompleted);
        clientB.Send(new byte[] { 0x5A });
        Task<int> pending = read.AsTask();
        Assert.IsTrue(pending.Wait(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(1, pending.Result);
        Assert.AreEqual(0x5A, buffer[0]);
        second.Dispose();
    }

    [TestMethod]
    [Timeout(60000)]
    public void RapidAcceptReadDispose_HasZeroConnectionResets()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeTcp())
        {
            Assert.Inconclusive("io_uring TCP is not available.");
            return;
        }

        using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(8, 2048);
        Assert.IsNotNull(shard);
        using var listener = Listen();
        int resets = 0;
        for (int i = 0; i < 200; i++)
        {
            using var client = Connect(listener);
            using Socket server = listener.Accept();
            LinuxIoUringEngine.Registration? registration = shard!.Register(server);
            Assert.IsNotNull(registration);
            var buffer = new byte[1];
            try
            {
                client.Send(new byte[] { (byte)i });
                int read = registration!.ReadAsync(buffer, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                Assert.AreEqual(1, read, "iteration " + i);
                Assert.AreEqual((byte)i, buffer[0], "iteration " + i);
            }
            catch (Exception ex) when (IsResetOrCancel(ex))
            {
                resets++;
            }
            finally
            {
                registration!.Dispose();
            }
        }

        Assert.AreEqual(0, resets);
    }

    [TestMethod]
    [Timeout(15000)]
    public void Wake_PokesWhileAwakeAndCancelSqeCarriesAllAndTheTarget()
    {
        using var drive = new Drive();
        Assert.AreEqual(0, drive.Shard.AsleepForTests);
        int before = drive.Ring.PokesForTests;
        ulong recvTarget = LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, 3, 5);
        drive.Shard.RequestCancel(recvTarget);
        Assert.AreEqual(before + 1, drive.Ring.PokesForTests);
        Assert.AreEqual(0, drive.Shard.AsleepForTests);

        drive.Shard.SetAsleepForTests(1);
        ulong sendTarget = LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, 1, 9);
        drive.Shard.RequestCancel(sendTarget);
        Assert.AreEqual(before + 2, drive.Ring.PokesForTests);
        Assert.AreEqual(0, drive.Shard.AsleepForTests);
        uint asyncCancelAll = LinuxIoUringNative.AsyncCancelAll;
        Assert.AreEqual(1u, asyncCancelAll);

        Assert.IsTrue(drive.Shard.DrainForTests());
        drive.Ring.ReadPendingSqeForTests(0, out byte opcode, out ulong address, out uint flags, out ulong userData);
        Assert.AreEqual(LinuxIoUringNative.OpAsyncCancel, opcode);
        Assert.AreEqual(LinuxIoUringNative.AsyncCancelAll, flags);
        Assert.AreEqual(recvTarget, address);
        LinuxIoUringNative.Unpack(userData, out int kind, out int generation, out int id);
        Assert.AreEqual(LinuxIoUringNative.KindCancelRecv, kind);
        Assert.AreEqual(3, generation);
        Assert.AreEqual(5, id);

        drive.Ring.ReadPendingSqeForTests(1, out _, out ulong sendAddress, out uint sendFlags, out ulong sendData);
        Assert.AreEqual(LinuxIoUringNative.AsyncCancelAll, sendFlags);
        Assert.AreEqual(sendTarget, sendAddress);
        LinuxIoUringNative.Unpack(sendData, out int cancelKind, out int sendGeneration, out int sendId);
        Assert.AreEqual(LinuxIoUringNative.KindCancelSend, cancelKind);
        Assert.AreEqual(1, sendGeneration);
        Assert.AreEqual(9, sendId);
    }

    [TestMethod]
    [Timeout(15000)]
    public void CancelEnoent_ReleasesTheRecvHoldIdempotently()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        drive.Shard.RequestArm(registration);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);
        ulong cancel = LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancelRecv, registration.Generation, registration.Slot);
        ulong stale = LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancelRecv, registration.Generation + 1, registration.Slot);
        drive.Ring.PostCompletionForTests(stale, -LinuxIoUringNative.Enoent, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Ring.PostCompletionForTests(cancel, -LinuxIoUringNative.Enoent, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(0, registration.InFlightForTests);
        drive.Ring.PostCompletionForTests(cancel, -LinuxIoUringNative.Enoent, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(0, registration.InFlightForTests);

        drive.Shard.RequestArm(registration);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Ring.PostCompletionForTests(cancel, 0, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(0, registration.InFlightForTests);
        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Ecanceled, 0);
        Assert.AreEqual(0, registration.InFlightForTests);
        drive.Ring.PostCompletionForTests(cancel, -LinuxIoUringNative.Ecanceled, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(0, registration.InFlightForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public void CancelCount_LeavesTheRecvHoldForTheCanceledCompletion()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        drive.Shard.RequestArm(registration);
        Assert.IsTrue(drive.Shard.DrainForTests());
        ulong recv = registration.ArmedRecvUserDataForTests;
        ulong cancel = LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancelRecv, registration.Generation, registration.Slot);
        drive.Ring.PostCompletionForTests(cancel, 1, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(1, registration.InFlightForTests);

        var started = Stopwatch.StartNew();
        registration.Dispose();
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Shard.DeliverForTests(recv, -LinuxIoUringNative.Ecanceled, 0);
        Assert.AreEqual(0, registration.InFlightForTests);
        Assert.AreEqual(1, registration.FinalizedForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task CancelEnoent_ReleasesTheSendHoldIdempotently()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        registration.SendProbeForTests = static _ => 0;
        ValueTask write = registration.WriteAsync(new byte[] { 1, 2, 3, 4 }, CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);
        ulong send = registration.PostedSendUserDataForTests;
        LinuxIoUringNative.Unpack(send, out _, out int generation, out int id);
        ulong cancel = LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancelSend, generation, id);

        var started = Stopwatch.StartNew();
        registration.Dispose();
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, registration.InFlightForTests);
        drive.Ring.PostCompletionForTests(cancel, -LinuxIoUringNative.Enoent, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        drive.Ring.PostCompletionForTests(cancel, -LinuxIoUringNative.Enoent, 0);
        Assert.IsTrue(drive.Shard.ReapForTests());
        Assert.AreEqual(0, registration.InFlightForTests);
        Assert.AreEqual(1, registration.FinalizedForTests);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await write);
    }

    private static (Socket Client, Socket Server) ConnectedPair()
    {
        using var listener = Listen();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.NoDelay = true;
        return (client, server);
    }

    private static Socket Listen()
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(256);
        return listener;
    }

    private static Socket Connect(Socket listener)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        return client;
    }

    private static bool IsResetOrCancel(Exception exception)
    {
        SocketException? socket = exception as SocketException;
        if (exception is IOException io)
        {
            socket = io.InnerException as SocketException;
        }

        if (socket == null)
        {
            return false;
        }

        return socket.ErrorCode is 104 or 125
            || socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.OperationAborted;
    }

    private sealed class Drive : IDisposable
    {
        private readonly System.Collections.Generic.List<Socket> _sockets = new();

        private readonly System.Collections.Generic.List<LinuxIoUringEngine.Registration> _registrations = new();

        internal Drive()
        {
            Shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
            Ring = IoUringRing.CreateLocalForTests();
            Shard.AttachRingForTests(Ring);
        }

        internal LinuxIoUringEngine.Shard Shard { get; }

        internal IoUringRing Ring { get; }

        internal LinuxIoUringEngine.Registration Adopt()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _sockets.Add(socket);
            bool added = false;
            SafeSocketHandle handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            Assert.IsTrue(added);
            int descriptor = (int)socket.Handle.ToInt64();
            Assert.IsTrue(descriptor > 0);
            Assert.IsTrue(Shard.Adopt(descriptor, handle, out LinuxIoUringEngine.Registration? registration));
            _registrations.Add(registration!);
            return registration!;
        }

        public void Dispose()
        {
            Shard.ClearReactorForTests();
            foreach (LinuxIoUringEngine.Registration registration in _registrations)
            {
                registration.Dispose();
            }

            foreach (Socket socket in _sockets)
            {
                socket.Dispose();
            }

            Ring.Dispose();
            Shard.Dispose();
        }
    }
}
