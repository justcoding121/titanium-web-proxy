using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
/// The <c>-ENOBUFS</c> path: a read the kernel refused because every provided buffer was held. The reactor
/// used to re-arm through a one-shot latch, so a recycle that landed before the latch was consumed left the
/// read parked with no wake source and no timer — a bulk download that never returned.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class LinuxIoUringStarvationTests
{
    [TestMethod]
    [Timeout(15000)]
    public async Task EnobufsParksThenOneReturnedBufferRearmsAndCompletes()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();

        // Park first, then post the receive, so the arm this test drains is the one the read requested.
        ValueTask<int> parked = registration.ReadAsync(new byte[8], CancellationToken.None);
        Assert.IsFalse(parked.IsCompleted);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);

        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Enobufs, 0);
        Assert.IsFalse(parked.IsCompleted, "ENOBUFS must park the read, not complete it");
        Assert.AreEqual(1, drive.Shard.StarvedCountForTests);
        Assert.AreEqual(1, registration.InFlightForTests);

        // Nothing came back yet, so the reactor must not treat the park as runnable work.
        Assert.IsFalse(drive.Shard.DrainForTests(), "a park with no returned buffer must not spin");
        Assert.AreEqual(0, drive.Shard.PendingArmsForTests);

        // One returned buffer is the wake source: the receive is posted again and the read can finish.
        drive.Shard.Recycle(3);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(0, drive.Shard.PendingArmsForTests);
        Assert.AreEqual(1, registration.InFlightForTests, "the re-posted receive holds the registration");

        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, 0, 0);
        Assert.AreEqual(0, await parked);
        Assert.AreEqual(0, registration.InFlightForTests);
        Assert.AreEqual(0, drive.Shard.StarvedCountForTests, "a completed receive ends the park");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task AMissedWakeRecoversThroughTheSafetyNet()
    {
        using var drive = new Drive();
        var clock = new FakeClock();
        drive.Shard.StarvedClockForTests = clock.Read;
        LinuxIoUringEngine.Registration registration = drive.Adopt();

        ValueTask<int> parked = registration.ReadAsync(new byte[8], CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Enobufs, 0);
        Assert.AreEqual(1, drive.Shard.StarvedCountForTests);

        // Simulated lost wake: no buffer is ever returned, only time passes. The parked read must still be
        // retried, or the safety net is worthless.
        Assert.IsFalse(drive.Shard.DrainForTests(), "a lost wake is not runnable before the retry interval");
        clock.Advance(LinuxIoUringEngine.Shard.StarvedRetryMilliseconds);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(0, drive.Shard.PendingArmsForTests);
        Assert.AreEqual(1, registration.InFlightForTests);

        // The retry is refused again and no buffer ever comes back, so the read is bounded, not hung.
        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Enobufs, 0);
        Assert.AreEqual(1, drive.Shard.StarvedCountForTests);
        Assert.AreEqual(0, drive.Shard.StarvedExpiredForTests);

        clock.Advance(LinuxIoUringEngine.Shard.StarvedParkLimitMilliseconds);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, drive.Shard.StarvedExpiredForTests);
        Assert.AreEqual(0, drive.Shard.StarvedCountForTests);
        await Assert.ThrowsExactlyAsync<IOException>(async () => await parked);
        Assert.AreEqual(0, registration.InFlightForTests, "the failed read must drop the receive hold");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task AParkSurvivesTheDeadlineWhileBuffersKeepComingBack()
    {
        using var drive = new Drive();
        var clock = new FakeClock();
        drive.Shard.StarvedClockForTests = clock.Read;
        LinuxIoUringEngine.Registration registration = drive.Adopt();

        ValueTask<int> parked = registration.ReadAsync(new byte[8], CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());

        // A slow consumer: a buffer comes back each round, so the stall clock keeps resetting and the
        // deadline never fires even though the total parked time goes well past it.
        int step = LinuxIoUringEngine.Shard.StarvedParkLimitMilliseconds / 4;
        for (int i = 0; i < 6; i++)
        {
            drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Enobufs, 0);
            Assert.AreEqual(1, drive.Shard.StarvedCountForTests);
            clock.Advance(step);
            drive.Shard.Recycle((ushort)(10 + i));
            Assert.IsTrue(drive.Shard.DrainForTests());
            Assert.AreEqual(0, drive.Shard.StarvedExpiredForTests, "a returned buffer is progress, not a stall");
            Assert.AreEqual(1, registration.InFlightForTests);
        }

        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, 0, 0);
        Assert.AreEqual(0, await parked);
        Assert.AreEqual(0, drive.Shard.StarvedCountForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ARecycleThatLandsBeforeThePassStillReachesTheParkedRead()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();

        ValueTask<int> parked = registration.ReadAsync(new byte[8], CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Enobufs, 0);

        // The removed latch was cleared here, before the starved entry was visible, so the recycle that
        // followed could not poke the reactor and the read never woke. The durable set plus the return
        // counter keep the wake registered.
        drive.Shard.Recycle(5);
        drive.Shard.Recycle(6);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);

        // A receive that recovers on its own must not be failed later by the safety net.
        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Ecanceled, 0);
        await Assert.ThrowsExactlyAsync<IOException>(async () => await parked);
        Assert.AreEqual(0, drive.Shard.StarvedCountForTests);
        Assert.AreEqual(0, drive.Shard.StarvedExpiredForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task FailStarved_KeepsTheFirstErrorAndCompletesTheParkedRead()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();

        ValueTask<int> parked = registration.ReadAsync(new byte[4], CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        drive.Shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Enobufs, 0);
        Assert.AreEqual(1, drive.Shard.StarvedCountForTests);

        // The safety net fires. A second call is a no-op that must keep the original error.
        registration.FailStarved();
        registration.FailStarved();

        IOException error = await Assert.ThrowsExactlyAsync<IOException>(async () => await parked);
        StringAssert.Contains(error.Message, "no provided buffer came back");
        Assert.AreEqual(0, registration.InFlightForTests);
        Assert.AreEqual(0, drive.Shard.StarvedCountForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task FailStarved_IsANoOpOnceTheRegistrationIsAlreadyDown()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        registration.Dispose();

        // A disposed registration must not be failed twice, and the safety net must never throw.
        registration.FailStarved();
        Assert.AreEqual(1, registration.FinalizedForTests);

        using var ended = new Drive();
        LinuxIoUringEngine.Registration eof = ended.Adopt();
        eof.OnRecv(0, 0, 0, false);
        eof.FailStarved();
        Assert.AreEqual(0, eof.InFlightForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ACompletedReadReleasesItsReceiveInsteadOfHoldingTheShardBufferRing()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        ValueTask<int> first = registration.ReadAsync(new byte[2], CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, registration.InFlightForTests);

        drive.Ring.WriteBufferForTests(0, new byte[] { 1, 2, 3, 4 });
        drive.Shard.DeliverForTests(
            registration.ArmedRecvUserDataForTests,
            4,
            LinuxIoUringNative.CqeBuffer | (0u << LinuxIoUringNative.CqeBufferShift));

        Assert.AreEqual(2, await first);
        Assert.AreEqual(0, registration.InFlightForTests, "a finished single-shot receive must release the kernel flight");
        Assert.IsFalse(drive.Shard.DrainForTests(), "no reader is parked, so the receive must not be re-armed");
        Assert.AreEqual(0, drive.Shard.PendingArmsForTests);

        // The unbuffered tail stays with this connection while the shared ring keeps its buffers for peers.
        ValueTask<int> second = registration.ReadAsync(new byte[8], CancellationToken.None);
        Assert.IsTrue(second.IsCompletedSuccessfully);
        Assert.AreEqual(2, second.Result);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task AParkedReadOnAnotherConnectionStillCompletesWhenAPeerStopsReading()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration slow = drive.Adopt();
        LinuxIoUringEngine.Registration peer = drive.Adopt();

        ValueTask<int> slowRead = slow.ReadAsync(new byte[2], CancellationToken.None);
        Assert.IsTrue(drive.Shard.DrainForTests());
        drive.Ring.WriteBufferForTests(0, new byte[] { 1, 2, 3, 4 });
        drive.Shard.DeliverForTests(
            slow.ArmedRecvUserDataForTests,
            4,
            LinuxIoUringNative.CqeBuffer | (0u << LinuxIoUringNative.CqeBufferShift));
        Assert.AreEqual(2, await slowRead);

        // The slow connection now holds one buffer tail and no kernel receive. The peer can still
        // park, get a receive posted, and complete with its own provided buffer.
        ValueTask<int> peerRead = peer.ReadAsync(new byte[8], CancellationToken.None);
        Assert.IsFalse(peerRead.IsCompleted);
        Assert.IsTrue(drive.Shard.DrainForTests());
        Assert.AreEqual(1, peer.InFlightForTests);
        drive.Ring.WriteBufferForTests(1, new byte[] { 9, 8, 7 });
        drive.Shard.DeliverForTests(
            peer.ArmedRecvUserDataForTests,
            3,
            LinuxIoUringNative.CqeBuffer | (1u << LinuxIoUringNative.CqeBufferShift));
        Assert.AreEqual(3, await peerRead);
        Assert.AreEqual(0, peer.InFlightForTests);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ABulkSeparateBatchKeepsItsSlotOnAbort()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int freeSlots = drive.Shard.SlabFreeCountForTests;
        Assert.AreEqual(0, drive.Shard.SeparateLiveForTests);

        // A 4 MiB bulk batch is far larger than one 16 KiB slab slot, so it takes the separate path.
        byte[] payload = new byte[32_724];
        registration.SendProbeForTests = static _ => 0;
        ValueTask write = registration.WriteAsync(payload, CancellationToken.None);
        Assert.IsFalse(write.IsCompleted);
        Assert.AreEqual(1, drive.Shard.SeparateLiveForTests);
        Assert.AreEqual(freeSlots, drive.Shard.SlabFreeCountForTests, "a separate batch must not consume a slab slot");

        registration.Dispose();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await write);
        Assert.AreEqual(0, drive.Shard.SeparateLiveForTests, "the aborted batch must free its allocation");
        Assert.AreEqual(freeSlots, drive.Shard.SlabFreeCountForTests, "the abort must not lose a slab slot");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task AQueuedBulkBatchReleasesItsAllocationAfterTheCompletion()
    {
        using var drive = new Drive();
        LinuxIoUringEngine.Registration registration = drive.Adopt();
        int freeSlots = drive.Shard.SlabFreeCountForTests;
        byte[] payload = new byte[32_724];
        registration.SendProbeForTests = static _ => 0;
        ValueTask write = registration.WriteAsync(payload, CancellationToken.None);
        Assert.AreEqual(1, drive.Shard.SeparateLiveForTests);

        Assert.IsTrue(drive.Shard.DrainForTests());
        ulong userData = registration.PostedSendUserDataForTests;
        drive.Shard.DeliverForTests(userData, payload.Length, 0);
        await write;

        Assert.AreEqual(0, drive.Shard.SeparateLiveForTests);
        Assert.AreEqual(freeSlots, drive.Shard.SlabFreeCountForTests);
    }

    private sealed class FakeClock
    {
        private long _tick = 1_000;

        internal long Read() => Volatile.Read(ref _tick);

        internal void Advance(int milliseconds) => Interlocked.Add(ref _tick, milliseconds);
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
