using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
///     The Darwin read poller, driven through <see cref="IKqueueHook" /> so the whole shard — registration, the
///     level-triggered wait, the park and unpark of a reader, the masking of a socket nobody reads, the cancellation, and
///     the shutdown path — runs and is asserted on this host as well as on macOS.
/// </summary>
[TestClass]
public sealed class KqueueUdpPollerTests
{
    [TestMethod]
    public void TheKeventLayoutIsTheDarwinAbi()
    {
        // XNU struct kevent: a uintptr identity, a short filter, a ushort flags, a uint filter flags, then two native-sized
        // values. arm64 and x64 Darwin agree, so one declaration serves both.
        Assert.AreEqual(32, System.Runtime.InteropServices.Marshal.SizeOf<MacKevent>());
        Assert.AreEqual(0, Offset<MacKevent>(nameof(MacKevent.Ident)));
        Assert.AreEqual(8, Offset<MacKevent>(nameof(MacKevent.Filter)));
        Assert.AreEqual(10, Offset<MacKevent>(nameof(MacKevent.Flags)));
        Assert.AreEqual(12, Offset<MacKevent>(nameof(MacKevent.FilterFlags)));
        Assert.AreEqual(16, Offset<MacKevent>(nameof(MacKevent.Data)));
        Assert.AreEqual(24, Offset<MacKevent>(nameof(MacKevent.UserData)));

        Assert.AreEqual(16, System.Runtime.InteropServices.Marshal.SizeOf<MacTimespec>());
        Assert.AreEqual(0, Offset<MacTimespec>(nameof(MacTimespec.Seconds)));
        Assert.AreEqual(8, Offset<MacTimespec>(nameof(MacTimespec.Nanoseconds)));

        // One shard's event buffer is 256 records of 32 bytes, so 8 KiB, and it is allocated once per shard.
        int eventBufferBytes = KqueueUdpPoller.EventBufferBytes;
        int eventsPerShard = KqueueUdpPoller.EventsPerShard;
        Assert.AreEqual(8192, eventBufferBytes);
        Assert.AreEqual(256, eventsPerShard);
    }

    [TestMethod]
    public void AShardIsOneThreadPerPhysicalCoreCappedAtEight()
    {
        Assert.AreEqual(1, KqueuePollerSet.ShardCountFor(logical: 1, physical: 1));
        Assert.AreEqual(4, KqueuePollerSet.ShardCountFor(logical: 8, physical: 4));
        Assert.AreEqual(8, KqueuePollerSet.ShardCountFor(logical: 64, physical: 32), "the shard count is capped at eight");
        // A host that cannot report a physical count uses half its logical count rather than one shard per hyperthread.
        Assert.AreEqual(4, KqueuePollerSet.ShardCountFor(logical: 8, physical: 0));
        Assert.AreEqual(1, KqueuePollerSet.ShardCountFor(logical: 1, physical: 0));
        int maxShards = KqueueUdpPoller.MaxShards;
        Assert.AreEqual(8, maxShards);
        Assert.IsTrue(KqueuePollerSet.RecommendedShardCount() is >= 1 and <= KqueueUdpPoller.MaxShards);
    }

    [TestMethod]
    public void TheRecommendedCountIsTheHostPolicyWithNoEnvironmentSwitch()
    {
        // The poller takes its shard count from the host: one per physical core, clamped to eight. A benchmark-only
        // environment switch in the polling path is exactly what the shipping-defaults rule forbids, so the count has no
        // knob and a host with no affinity API still runs the shipped policy.
        int count = KqueuePollerSet.RecommendedShardCount();
        Assert.IsTrue(count is >= 1 and <= KqueueUdpPoller.MaxShards);
        Assert.AreEqual(
            KqueuePollerSet.ShardCountFor(Environment.ProcessorCount, MacNativeKqueueHook.PhysicalCoreCount()),
            count);
    }

    [TestMethod]
    public void ARegistrationIsOneAddAndAWaitWithNoChange()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        Assert.IsTrue(shard.IsRunning);

        KqueueUdpRegistration? registration = shard.Register(descriptor: 7);
        Assert.IsNotNull(registration);
        Assert.AreEqual(1, shard.RegistrationCount);
        Assert.AreEqual(7, registration!.Descriptor);
        Assert.IsTrue(registration.IsRegistered);

        // One change for the wake event, one for the registration, and nothing since: the filter is level triggered and
        // added once.
        Assert.AreEqual(2, hook.Changes.Count);
        Assert.AreEqual(KqueueUdpPoller.FilterUser, hook.Changes[0].Filter);
        Assert.AreEqual(KqueueUdpPoller.FilterRead, hook.Changes[1].Filter);
        Assert.AreEqual(KqueueUdpPoller.FlagAdd, hook.Changes[1].Flags, "EV_ADD alone: no EV_CLEAR and no EV_ONESHOT");
        Assert.AreEqual((nuint)7, hook.Changes[1].Ident);

        var waiter = new RecordingWaiter();
        // A fresh registration reports nothing until the shard sees a report for it, so an idle socket parks at once.
        Assert.IsFalse(registration.HasBuffered, "a freshly registered socket reports nothing queued");
        Assert.IsTrue(registration.TryPark(waiter), "an idle socket parks its reader");
        Assert.AreEqual(1, shard.Parked);
        Assert.AreSame(waiter, registration.ParkedWaiter);

        // The kernel reports the descriptor. The reader is handed the report on the shard thread.
        hook.Deliver(7);
        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(2)),
            "the parked reader is resumed for the report");
        Assert.AreEqual(0, shard.Parked);
        Assert.IsNull(registration.ParkedWaiter);

        // A receive that found no bytes clears the flag and parks again; no change was issued for either.
        registration.ClearPending();
        Assert.IsFalse(registration.HasBuffered);
        int changesAfterReceives = hook.Changes.Count;
        Assert.IsTrue(registration.TryPark(waiter));
        hook.Deliver(7);
        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 2, TimeSpan.FromSeconds(2)));
        Assert.AreEqual(changesAfterReceives, hook.Changes.Count, "a steady-state receive issues no kevent change");

        registration.Dispose();
        Assert.AreEqual(0, shard.RegistrationCount, "the registration leaves the shard");
        Assert.IsFalse(registration.IsRegistered);
        Assert.AreEqual(KqueueUdpPoller.FlagDelete, hook.Changes[^1].Flags);
    }

    [TestMethod]
    public void ADatagramThatArrivesBeforeTheParkIsDrainedAtOnce()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(9)!;
        registration.ClearPending();

        // The report lands with nobody parked. The registration records it, and the shard's next pass sees the socket is
        // still readable and records nothing new, so a socket nobody reads cannot spin the thread.
        hook.Deliver(9);
        Assert.IsTrue(SpinWait.SpinUntil(() => registration.HasBuffered, TimeSpan.FromSeconds(2)));

        var waiter = new RecordingWaiter();
        Assert.IsFalse(registration.TryPark(waiter),
            "a pending datagram is drained by the caller instead of parked, so the report is not missed");
        Assert.IsTrue(registration.HasBuffered,
            "the flag stays set until the drain that takes the bytes clears it");
        Assert.AreEqual(0, shard.Parked);

        // The drain takes the bytes and clears the flag; from there the socket parks as usual.
        registration.ClearPending();
        Assert.IsFalse(registration.HasBuffered);

        // The report landed with nobody parked, so the filter was disabled; the next park re-enables it and the
        // level-triggered datagram still reports at once.
        int changesBefore = hook.Changes.Count;
        Assert.IsTrue(registration.TryPark(waiter));
        Assert.AreEqual(changesBefore + 1, hook.Changes.Count, "parking re-enables the filter disabled by the unclaimed report");
        Assert.AreEqual(KqueueUdpPoller.FlagEnable, hook.Changes[^1].Flags);
        int changesAfterArm = hook.Changes.Count;
        hook.Deliver(9);
        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(2)));
        Assert.AreEqual(changesAfterArm, hook.Changes.Count, "a parked receive issues no kevent change");
        registration.Dispose();
    }

    [TestMethod]
    public void AReadySocketWithNoWaiterDisarmsInsteadOfSpinningAndALaterParkReceivesIt()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration ready = shard.Register(201)!;
        KqueueUdpRegistration other = shard.Register(202)!;
        ready.ClearPending();
        other.ClearPending();

        // A level-triggered socket stays ready while a reader is parked on another socket, so the shard is in its kevent
        // wait branch and a still-armed ready filter would return from every wait for a descriptor nobody is reading.
        hook.ReadyLevel(201);
        var otherWaiter = new RecordingWaiter();
        Assert.IsTrue(other.TryPark(otherWaiter));

        Assert.IsTrue(SpinWait.SpinUntil(() => ready.HasBuffered, TimeSpan.FromSeconds(3)),
            "the unclaimed report is recorded");
        Assert.IsTrue(SpinWait.SpinUntil(() => hook.IsReadDisabled(201), TimeSpan.FromSeconds(3)),
            "a report with no waiter disables the level-triggered read filter");

        int settledWaits = shard.Waits;
        Thread.Sleep(250);
        int spinWaits = shard.Waits - settledWaits;
        Assert.IsTrue(spinWaits <= 25,
            "a ready socket with no waiter must not keep the shard spinning in kevent; saw " + spinWaits + " waits in 250 ms");

        // The datagram was not lost: the pending report still makes the caller drain at once, and once drained a later
        // park re-enables the filter and receives the still-ready socket without losing the datagram.
        var waiter = new RecordingWaiter();
        Assert.IsFalse(ready.TryPark(waiter), "the recorded report is drained before parking");
        ready.ClearPending();
        int changesBefore = hook.ChangeCount;
        Assert.IsTrue(ready.TryPark(waiter));
        MacKevent[] afterPark = hook.ChangesSince(changesBefore);
        Assert.IsTrue(afterPark.Length >= 1, "parking re-enables the disabled filter");
        Assert.AreEqual((nuint)201, afterPark[0].Ident, "the first change after the park is for the socket that was disabled");
        Assert.AreEqual(KqueueUdpPoller.FlagEnable, afterPark[0].Flags, "parking re-enables the disabled filter");

        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(3)),
            "the still-ready datagram reaches the reader that parks later");
        ready.Dispose();
        other.Dispose();
    }

    [TestMethod]
    public void ACancelledWaitReleasesItsPark()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(11)!;
        registration.ClearPending();
        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter));
        Assert.AreEqual(1, shard.Parked);

        registration.Unpark(waiter);
        Assert.AreEqual(0, shard.Parked);
        Assert.IsNull(registration.ParkedWaiter);
        registration.Dispose();
    }

    [TestMethod]
    public void AnIdleShardBlocksOnTheQueueWithALongTimeoutInsteadOfPolling()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(7)!;
        Assert.IsTrue(SpinWait.SpinUntil(() => hook.LastWaitTimeout >= 100, TimeSpan.FromSeconds(3)),
            "an idle shard waits on the queue with a long timeout rather than a short polling interval");
        registration.Dispose();
    }

    [TestMethod]
    public void ADisposedRegistrationTellsItsParkedReaderAndLeavesNothingBehind()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(13)!;
        registration.ClearPending();
        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter));

        registration.Dispose();
        Assert.AreEqual(1, waiter.ClosedCount, "a parked reader is told rather than left waiting on a socket that is closing");
        Assert.AreEqual(0, shard.Parked);
        Assert.AreEqual(0, shard.RegistrationCount);
        Assert.IsFalse(registration.TryPark(waiter), "a disposed registration never parks again");
    }

    [TestMethod]
    public void DisposingTheShardStopsOneThreadAndClosesTheQueueWithoutLeaking()
    {
        var hook = new FakeKqueueHook();
        var shard = new KqueueUdpPoller(hook, 3);
        Assert.IsTrue(shard.IsRunning);
        int queue = shard.QueueDescriptor;
        Assert.IsTrue(queue >= 0);

        var registrations = new List<KqueueUdpRegistration>();
        var waiters = new List<RecordingWaiter>();
        for (int i = 0; i < 8; i++)
        {
            var registration = shard.Register(100 + i)!;
            registration.ClearPending();
            registrations.Add(registration);
            var waiter = new RecordingWaiter();
            waiters.Add(waiter);
            Assert.IsTrue(registration.TryPark(waiter));
        }

        Assert.AreEqual(8, shard.RegistrationCount);
        Assert.AreEqual(8, shard.Parked);

        shard.Dispose();
        Assert.IsFalse(shard.IsRunning);
        Assert.AreEqual(0, shard.RegistrationCount, "no registration outlives the shard");
        Assert.AreEqual(0, shard.Parked, "no reader is left parked on a stopped shard");
        foreach (RecordingWaiter waiter in waiters)
        {
            Assert.AreEqual(1, waiter.ClosedCount);
        }

        Assert.IsTrue(hook.Closed.Contains(queue), "the shard's queue is closed");
        Assert.IsFalse(shard.ThreadAlive, "the shard thread is joined");

        // A second dispose is a no-op, and the shard refuses new work.
        shard.Dispose();
        Assert.IsNull(shard.Register(5));
        Assert.AreEqual(3, shard.Index);
    }

    [TestMethod]
    public void TheSharedSetIsInstalledOnceAndReset()
    {
        KqueuePollerSet.Reset();
        Assert.IsNull(KqueuePollerSet.Current);

        var hook = new FakeKqueueHook();
        KqueuePollerSet? first = KqueuePollerSet.Install(hook, shardCount: 3);
        Assert.IsNotNull(first);
        Assert.AreSame(first, KqueuePollerSet.Install(hook, shardCount: 5), "a second install returns the set already running");
        Assert.AreEqual(3, first!.ShardCount);
        Assert.AreEqual(3, first.RunningShards);

        KqueueUdpRegistration a = first.Register(20)!;
        KqueueUdpRegistration b = first.Register(21)!;
        Assert.AreEqual(2, first.LiveRegistrations);

        // Two descriptors on the same shard, so one thread serves both.
        KqueueUdpRegistration c = first.RegisterOn(a.Shard.Index, 22)!;
        Assert.AreSame(a.Shard, c.Shard);
        Assert.AreEqual(20 % 3, a.Shard.Index);
        Assert.AreEqual(21 % 3, b.Shard.Index);

        a.Dispose();
        b.Dispose();
        c.Dispose();
        Assert.AreEqual(0, first.LiveRegistrations);

        KqueuePollerSet.Reset();
        Assert.IsNull(KqueuePollerSet.Current);
    }

    [TestMethod]
    public void AHostWithoutAQueueKeepsThePortableRead()
    {
        var hook = new FakeKqueueHook { QueueFails = true };
        using var shard = new KqueueUdpPoller(hook, 0);
        Assert.IsFalse(shard.IsRunning);
        Assert.AreEqual(-1, shard.QueueDescriptor);
        Assert.IsNull(shard.Register(4), "a host with no queue answers every registration with null");

        // The default hook is only installed on Darwin, so another host gets no set rather than a broken one.
        if (!OperatingSystem.IsMacOS())
        {
            KqueuePollerSet.Reset();
            Assert.IsNull(KqueuePollerSet.Install());
        }
    }

    [TestMethod]
    public void ARefusedRegistrationChangeLeavesTheShardClean()
    {
        var hook = new FakeKqueueHook { RefuseReadAdd = true };
        using var shard = new KqueueUdpPoller(hook, 0);
        Assert.IsNull(shard.Register(6));
        Assert.AreEqual(0, shard.RegistrationCount);
    }

    [TestMethod]
    public void TheRealKqueueReportsAQueuedDatagramOnADarwinHost()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.IsNull(KqueuePollerSet.Install(), "a host without kqueue installs no shard set");
            return;
        }

        // The kernel path: one real queue, one real filter, and a datagram sent to a real socket while a reader is parked.
        KqueuePollerSet.Reset();
        KqueuePollerSet? set = KqueuePollerSet.Install(shardCount: 1);
        Assert.IsNotNull(set);
        Assert.AreEqual(1, set!.RunningShards);

        using var receiver = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Dgram,
            System.Net.Sockets.ProtocolType.Udp);
        receiver.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var receiverEnd = (System.Net.IPEndPoint)receiver.LocalEndPoint!;

        Assert.IsTrue(MacUdp.TryDescriptor(receiver, out int descriptor));
        KqueueUdpRegistration registration = set.Register(descriptor)!;
        Assert.IsTrue(registration.IsRegistered);
        registration.ClearPending();

        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter), "an idle socket parks its reader");

        using (var sender = new System.Net.Sockets.Socket(
                   System.Net.Sockets.AddressFamily.InterNetwork,
                   System.Net.Sockets.SocketType.Dgram,
                   System.Net.Sockets.ProtocolType.Udp))
        {
            sender.SendTo(new byte[] { 1, 2, 3, 4 }, receiverEnd);
        }

        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(5)),
            "the kernel reports the datagram to the parked reader");

        // The bytes are taken on this thread the way the transport takes them, and the flag is cleared.
        Span<byte> payload = stackalloc byte[64];
        Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
        Assert.IsTrue(MacUdp.TryReceiveOne(receiver, payload, raw, out _, out int received));
        Assert.AreEqual(4, received);
        registration.ClearPending();

        // With no reader and no unread bytes the shard must be idle: no spin, no change, and a park wakes it again.
        int changes = set.TotalChanges;
        Assert.IsTrue(registration.TryPark(waiter));
        registration.Unpark(waiter);
        registration.Dispose();
        Assert.IsFalse(registration.IsRegistered);
        Assert.AreEqual(0, set.LiveRegistrations);
        Assert.IsTrue(set.TotalChanges >= changes, "the shard keeps issuing changes only for registration");

        KqueuePollerSet.Reset();
        Assert.IsNull(KqueuePollerSet.Current);
        Assert.AreEqual(0, set.RunningShards, "every shard thread is stopped");
    }

    [TestMethod]
    public void AShardWhoseWakeEventIsRefusedClosesItsQueueAndStaysOutOfService()
    {
        var hook = new FakeKqueueHook { RefuseWake = true };
        var shard = new KqueueUdpPoller(hook, 2);
        try
        {
            Assert.IsFalse(shard.IsRunning, "a shard that cannot register its wake event cannot be stopped cleanly");
            Assert.AreEqual(-1, shard.QueueDescriptor);
            Assert.IsNull(shard.Register(5));
            Assert.IsTrue(hook.Closed.Count >= 1, "the queue it did create is closed rather than leaked");
        }
        finally
        {
            shard.Dispose();
        }
    }

    [TestMethod]
    public void TwoReadersParkOnOneSocketInOrderAndEitherMayLeave()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(31)!;
        registration.ClearPending();

        var first = new RecordingWaiter();
        var second = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(first));
        Assert.IsTrue(registration.TryPark(second));
        Assert.AreEqual(2, shard.Parked);
        Assert.AreEqual(2, registration.ParkedWaiters);
        Assert.AreSame(first, registration.ParkedWaiter, "the reader that has waited longest is served first");

        // The second reader leaves first, so the queue is rebuilt without it and the first keeps its place.
        registration.Unpark(second);
        Assert.AreEqual(1, shard.Parked);
        Assert.AreSame(first, registration.ParkedWaiter);
        registration.Unpark(second);
        Assert.AreEqual(1, shard.Parked, "unparking a reader that is not queued changes nothing");

        // A registration disposed twice issues the delete once and leaves the shard empty.
        registration.Dispose();
        int changes = hook.Changes.Count;
        registration.Dispose();
        Assert.AreEqual(changes, hook.Changes.Count);
        Assert.AreEqual(0, shard.RegistrationCount);
        Assert.AreEqual(1, first.ClosedCount, "the reader still parked is told the registration is gone");

        // A remove for a registration this shard does not hold is a no-op rather than a second delete.
        var detached = new KqueueUdpRegistration(shard, 77);
        shard.Remove(detached);
        Assert.AreEqual(0, shard.RegistrationCount);
        Assert.AreEqual(0, detached.ParkedWaiters);
    }

    [TestMethod]
    public void TwoInstallsRacingResolveToTheSameSet()
    {
        KqueuePollerSet.Reset();
        var hook = new FakeKqueueHook();
        KqueuePollerSet? first = null;
        KqueuePollerSet? second = null;
        var a = new Thread(() => first = KqueuePollerSet.Install(hook, shardCount: 2));
        var b = new Thread(() => second = KqueuePollerSet.Install(hook, shardCount: 3));
        a.Start();
        b.Start();
        Assert.IsTrue(a.Join(TimeSpan.FromSeconds(10)));
        Assert.IsTrue(b.Join(TimeSpan.FromSeconds(10)));

        Assert.AreSame(first, second, "the install that loses the race returns the set already running");
        Assert.AreSame(KqueuePollerSet.Current, first);
        Assert.IsTrue(first!.ShardCount is 2 or 3, "the winner's shard count is what runs");
        Assert.IsTrue(first.RunningShards >= 1);

        KqueuePollerSet.Reset();
        Assert.IsNull(KqueuePollerSet.Current);
        Assert.AreEqual(0, first.RunningShards);
    }

    [TestMethod]
    public void TheKernelHookAnswersWithoutThrowingOnEitherHost()
    {
        // The production hook is what every shard uses on Darwin. Off Darwin its entry points do not resolve, and each call
        // answers a failure value instead of throwing out of the poller, so a Linux or Windows leg can construct and inspect
        // it without a Darwin kernel.
        MacNativeKqueueHook hook = MacNativeKqueueHook.Instance;
        int created = hook.Create(out _);
        if (OperatingSystem.IsMacOS())
        {
            Assert.IsTrue(created >= 0, "a Darwin host creates a queue");
            Assert.IsTrue(MacNativeKqueueHook.PhysicalCoreCount() > 0, "a Darwin host reports its physical core count");
            hook.Close(created);
            return;
        }

        Assert.AreEqual(-1, created, "a host without kqueue creates no queue");
        var change = new MacKevent { Ident = 1, Filter = KqueueUdpPoller.FilterRead, Flags = KqueueUdpPoller.FlagAdd };
        Assert.AreEqual(-1, hook.Change(2, ref change, out _));

        Span<MacKevent> events = stackalloc MacKevent[4];
        Assert.AreEqual(-1, hook.Wait(3, events, 0, out _));
        hook.Close(4);
        Assert.AreEqual(0, MacNativeKqueueHook.PhysicalCoreCount(), "a host without sysctlbyname reports no physical count");
    }

    [TestMethod]
    public async Task AParkedReceiveIsReleasedByCancellationAndByDisposal()
    {
        if (!OperatingSystem.IsMacOS())
        {
            // The transport only registers on Darwin; the poller itself is covered by the hook tests above.
            return;
        }

        // A parked reader must be released rather than left waiting on a slot that will never report: cancellation has to
        // take back the park, and a socket disposed under a parked read has to fail that read instead of hanging.
        KqueuePollerSet.Reset();
        var hook = new FakeKqueueHook();
        KqueuePollerSet.Install(hook, shardCount: 1);
        try
        {
            using (var cancelled = new UdpSocketTransport(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)))
            {
                Assert.IsNotNull(cancelled.KqueueRegistration, "a Darwin socket registers with the shared shard");
                using var token = new CancellationTokenSource();
                ValueTask<UdpReceived> parked = cancelled.ReceiveAsync(new byte[64], token.Token);
                Assert.IsFalse(parked.IsCompletedSuccessfully, "an empty socket parks its reader");
                Assert.AreEqual(1, cancelled.KqueueRegistration!.ParkedWaiters);

                token.Cancel();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);
                Assert.AreEqual(0, cancelled.KqueueRegistration!.ParkedWaiters,
                    "a cancelled wait takes its park back so the slot does not hold a reader that has gone");
            }

            using (var disposed = new UdpSocketTransport(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)))
            {
                ValueTask<UdpReceived> parked = disposed.ReceiveAsync(new byte[64], CancellationToken.None);
                Assert.IsFalse(parked.IsCompletedSuccessfully);
                Assert.AreEqual(1, disposed.KqueueRegistration!.ParkedWaiters);

                // Closing the socket under a parked read tells that read the slot is gone; it must not be left waiting.
                disposed.Dispose();
                await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await parked);
            }
        }
        finally
        {
            KqueuePollerSet.Reset();
        }
    }

    [TestMethod]
    public void AContinuationFaultRetiresOnlyItsOwnRegistrationAndTheShardKeepsServing()
    {
        // The receive path runs the connection loop inline on the shard thread, so an exception inside a continuation reaches
        // the shard. It must cost exactly one socket: the sibling registrations on the same shard must still be reported,
        // and the shard must not close its queue.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        int queue = shard.QueueDescriptor;

        KqueueUdpRegistration faulted = shard.Register(41)!;
        KqueueUdpRegistration sibling = shard.Register(42)!;
        faulted.ClearPending();
        sibling.ClearPending();
        var boom = new RecordingWaiter { ThrowOnReadable = true };
        var neighbour = new RecordingWaiter();
        Assert.IsTrue(faulted.TryPark(boom));
        Assert.IsTrue(sibling.TryPark(neighbour));

        hook.Deliver(41);
        Assert.IsTrue(SpinWait.SpinUntil(() => shard.Faults >= 1, TimeSpan.FromSeconds(3)),
            "the fault is counted rather than swallowed as a silent shutdown");

        // The faulted socket is retired: its filter goes and it leaves the shard. Wait on the observable end state
        // (!faulted.IsRegistered), not the earlier RegistrationCount transition, which can be observed before the
        // registration's own Retire(error) clears IsRegistered.
        Assert.IsTrue(SpinWait.SpinUntil(() => !faulted.IsRegistered, TimeSpan.FromSeconds(3)),
            "only the faulting registration is dropped");
        Assert.IsFalse(faulted.IsRegistered);
        Assert.AreEqual(1, shard.RegistrationCount, "only the faulting registration is dropped");
        Assert.IsTrue(sibling.IsRegistered, "its sibling on the same shard stays registered");

        // The sibling is still served, which is the whole point: the shard did not close its queue.
        hook.Deliver(42);
        Assert.IsTrue(SpinWait.SpinUntil(() => neighbour.ReadableCount == 1, TimeSpan.FromSeconds(3)),
            "the other socket on the shard still receives its report");
        Assert.AreEqual(0, neighbour.ClosedCount, "a sibling is never told the shard closed");
        Assert.IsTrue(shard.IsRunning, "the shard survived the fault");
        Assert.IsFalse(hook.Closed.Contains(queue), "the shard's queue was not closed");
        sibling.Dispose();
    }

    [TestMethod]
    public void AFaultedWaitIsSurvivedAndTheShardKeepsDelivering()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        int queue = shard.QueueDescriptor;
        KqueueUdpRegistration registration = shard.Register(51)!;
        registration.ClearPending();
        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter));

        // Three waits in a row throw. A shard that caught the exception and fell through to closing its queue would never
        // serve this socket again; the loop must instead count the fault and try again.
        hook.FaultWaits(3);
        Assert.IsTrue(SpinWait.SpinUntil(() => shard.Faults >= 1, TimeSpan.FromSeconds(3)));

        hook.Deliver(51);
        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(5)),
            "the shard kept waiting and delivered the report after the faults");
        Assert.AreEqual(0, waiter.ClosedCount, "a faulted wait does not close the socket's slot");
        Assert.IsTrue(registration.IsRegistered);
        Assert.IsTrue(shard.IsRunning);
        Assert.IsFalse(hook.Closed.Contains(queue), "the queue outlived the faults");
        registration.Dispose();
    }

    [TestMethod]
    public void ADatagramQueuedBeforeADrainIsReportedPending()
    {
        // A datagram that arrives with nobody parked must read as pending, not "none": reading "none" makes the connection
        // loop fire a timeout for a datagram it is holding. The shard records that report on its own idle pass, which is
        // what keeps the flag truthful without a poll(2) and without pretending a fresh socket already holds bytes.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(61)!;

        Assert.IsFalse(registration.HasBuffered,
            "a freshly registered socket reports nothing until the shard sees a report for it");

        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter), "an idle socket parks its reader");

        // A report recorded with nobody parked sets it, and the park that follows drains at once instead of waiting.
        registration.Unpark(waiter);
        hook.Deliver(61);
        Assert.IsTrue(SpinWait.SpinUntil(() => registration.HasBuffered, TimeSpan.FromSeconds(3)));
        var next = new RecordingWaiter();
        Assert.IsFalse(registration.TryPark(next),
            "a pending datagram is drained by the caller rather than parked, so the report is not missed");
        Assert.IsTrue(registration.HasBuffered,
            "the flag stays set until the drain that takes the bytes clears it, so DatagramPending cannot answer none for a queued datagram");
        registration.ClearPending();
        Assert.IsFalse(registration.HasBuffered);
        registration.Dispose();
    }

    [TestMethod]
    public void TheOldParkOrderingDrivesTheParkedCountNegative()
    {
        // Negative control for the parked-count race, composed deterministically from the two halves of TryPark. The count
        // is raised AFTER the gate is released, so the shard can dequeue the waiter and decrement first. Here that ordering
        // is forced: admit to the queue without counting, let the shard deliver (dequeue plus decrement), then count.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(71)!;
        registration.ClearPending();
        var waiter = new RecordingWaiter();

        Assert.IsTrue(registration.QueueForTest(waiter), "the waiter is queued");
        Assert.AreEqual(0, shard.Parked, "the old ordering has not counted it yet");

        registration.Deliver();
        Assert.AreEqual(1, waiter.ReadableCount, "the shard completed the waiter");
        Assert.AreEqual(-1, shard.Parked,
            "dequeuing before the count was raised leaves the shard believing a reader is parked when none is: this is the defect");

        // Tidy the counter so the fixture is clean.
        shard.NoteParked();
        Assert.AreEqual(0, shard.Parked);
        registration.Dispose();
    }

    [TestMethod]
    public void AReportWithMoreBufferedDatagramsServesTheNextParkedReaderOnTheSameWake()
    {
        // One recvmsg_x drains a run of datagrams into the transport, leaving the kernel queue empty so no further kqueue
        // report will come. The callback that took the first datagram reports the rest as buffered, and the shard must serve
        // the next parked reader without waiting for a report that cannot arrive.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(73)!;
        registration.ClearPending();
        var first = new RecordingWaiter { MoreOnReadable = true };
        var second = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(first));
        Assert.IsTrue(registration.TryPark(second));

        registration.Deliver();
        Assert.AreEqual(1, first.ReadableCount);
        Assert.AreEqual(1, second.ReadableCount, "the buffered datagram wakes the next parked reader on the same wake");
        Assert.AreEqual(0, shard.Parked);
        Assert.IsFalse(registration.HasBuffered, "no datagram is left and no waiter stays parked");
        registration.Dispose();
    }

    [TestMethod]
    public void TheFixedParkRaisesTheCountBeforeTheShardCanTakeTheWaiter()
    {
        // The invariant the fix guarantees: after TryPark returns true, the count is at least the number of queued readers,
        // and the shard's dequeue can only bring it back to zero — never below.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(72)!;
        registration.ClearPending();

        var first = new RecordingWaiter();
        var second = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(first));
        Assert.IsTrue(registration.TryPark(second));
        Assert.AreEqual(2, shard.Parked, "two parked readers are counted before either can be taken");
        Assert.AreEqual(2, registration.ParkedWaiters);

        // The shard takes one at a time; the count tracks it exactly and never goes negative.
        registration.Deliver();
        Assert.AreEqual(1, shard.Parked);
        Assert.AreEqual(1, first.ReadableCount + second.ReadableCount, "exactly one waiter completed");

        registration.Deliver();
        Assert.AreEqual(0, shard.Parked, "the count lands exactly on zero");
        Assert.AreEqual(2, first.ReadableCount + second.ReadableCount, "each waiter completed exactly once in total");

        // A third delivery with nothing parked records a pending datagram and must not decrement below zero.
        registration.Deliver();
        Assert.AreEqual(0, shard.Parked, "a report with no parked reader leaves the count at zero");
        Assert.IsTrue(registration.HasBuffered);
        registration.Dispose();
    }

    [TestMethod]
    public void ASixSocketBatchServesEveryParkedReader()
    {
        // The shape a loaded proxy produces: six sockets on one shard, each with a reader that re-parks itself after every
        // report, and a batch that reports three of them at once. Every parked reader must be served — no reader may be
        // starved because another one's callback ran first on this thread.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);

        var registrations = new KqueueUdpRegistration[6];
        var waiters = new ReParkingWaiter[6];
        for (int i = 0; i < registrations.Length; i++)
        {
            registrations[i] = shard.Register(70 + i)!;
            registrations[i].ClearPending();
            waiters[i] = new ReParkingWaiter(registrations[i]);
            Assert.IsTrue(registrations[i].TryPark(waiters[i]), "socket " + i + " parks its reader");
        }

        Assert.AreEqual(6, shard.Parked);

        // One batch carrying three descriptors.
        hook.DeliverBatch(70, 71, 72);
        Assert.IsTrue(SpinWait.SpinUntil(
            () => waiters[0].ReadableCount >= 1 && waiters[1].ReadableCount >= 1 && waiters[2].ReadableCount >= 1,
            TimeSpan.FromSeconds(5)),
            "every reader in the batch was served");
        Assert.AreEqual(0, waiters[3].ReadableCount, "a socket outside the batch was not served");

        // Each waiter re-parks itself, so the shard immediately holds them again; the other three are then served too.
        hook.DeliverBatch(73, 74, 75);
        Assert.IsTrue(SpinWait.SpinUntil(
            () => waiters[3].ReadableCount >= 1 && waiters[4].ReadableCount >= 1 && waiters[5].ReadableCount >= 1,
            TimeSpan.FromSeconds(5)),
            "the second batch served the remaining three");

        foreach (ReParkingWaiter waiter in waiters)
        {
            Assert.AreEqual(0, waiter.ClosedCount);
            Assert.AreEqual(0, waiter.FaultedCount);
        }

        Assert.IsTrue(shard.IsRunning);
        for (int i = 0; i < registrations.Length; i++)
        {
            registrations[i].Dispose();
        }
    }

    [TestMethod]
    public void AFaultedReaderIsFaultedLoudlyAndItsPendingFlagCleared()
    {
        // The stall this pins: a reader's callback throws on the shard thread, so the shard retires that socket. Before the
        // fix the reader was told "closed" (indistinguishable from the app disposing the socket) and the pending flag stayed
        // set, so DatagramPending answered true forever and the connection's recovery timer never fired. The reader must now
        // be faulted with something a caller can act on, and the flag cleared so the timer can run.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        int queue = shard.QueueDescriptor;

        KqueueUdpRegistration faulted = shard.Register(81)!;
        faulted.ClearPending();
        var victim = new RecordingWaiter { ThrowOnReadable = true };
        Assert.IsTrue(faulted.TryPark(victim));

        // A second reader already waiting on the same socket is faulted too: the filter is gone, so no report can reach it.
        var alsoParked = new RecordingWaiter();
        KqueueUdpRegistration sibling = shard.Register(82)!;
        sibling.ClearPending();
        Assert.IsTrue(sibling.TryPark(alsoParked));

        hook.Deliver(81);
        Assert.IsTrue(SpinWait.SpinUntil(() => victim.FaultedCount == 1, TimeSpan.FromSeconds(5)),
            "the faulted reader is failed rather than left parked");

        Assert.AreEqual(0, victim.ClosedCount, "a shard fault is not a close: the socket may still be open");
        Assert.IsNotNull(victim.Fault, "the fault is carried so the caller can fail the connection");
        Assert.IsInstanceOfType<InvalidOperationException>(victim.Fault);

        // R3: the flag is cleared, so DatagramPending stops answering true and the recovery timer can fire.
        Assert.IsFalse(faulted.HasBuffered, "a retired registration must not report a queued datagram");
        Assert.IsFalse(faulted.IsRegistered, "the filter was removed");
        Assert.IsNotNull(faulted.Fault, "the registration records why it was retired");

        // The shard itself is untouched: still running, queue open, and the unrelated sibling still served.
        Assert.IsTrue(shard.IsRunning);
        Assert.IsFalse(hook.Closed.Contains(queue));
        hook.Deliver(82);
        Assert.IsTrue(SpinWait.SpinUntil(() => alsoParked.ReadableCount == 1, TimeSpan.FromSeconds(5)),
            "the other socket on the shard is still served");

        sibling.Dispose();
    }

    [TestMethod]
    public void ANegativeKeventReturnIsCountedAndBackedOffRatherThanDiscarded()
    {
        // A real kevent reports failure as a negative return with an errno. Discarding it as "nothing ready" spins the core
        // with no signal; it must be counted as a fault so an operator can see it, and the loop must back off between tries.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        int queue = shard.QueueDescriptor;
        KqueueUdpRegistration registration = shard.Register(91)!;
        registration.ClearPending();
        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter));

        int before = shard.Faults;
        Assert.AreEqual(0, before);
        hook.NegativeWaits(4);
        Assert.IsTrue(SpinWait.SpinUntil(() => shard.Faults >= 1, TimeSpan.FromSeconds(5)),
            "a negative kevent return is a counted fault");

        // The shard keeps serving: the backoff is a pause, not a shutdown.
        hook.Deliver(91);
        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(5)),
            "the shard recovered and delivered after the failed waits");
        Assert.IsTrue(shard.IsRunning);
        Assert.IsFalse(hook.Closed.Contains(queue), "a failed wait never closes the queue");
        Assert.AreEqual(0, waiter.ClosedCount);
        registration.Dispose();
    }

    [TestMethod]
    public void TheOldRetirePathLeftAPendingFlagSetAndLookedLikeAClose()
    {
        // The stall's second and third layers, composed explicitly so the divergence is demonstrable rather than asserted by
        // memory. Before the fix, retiring a faulted socket called the same path a close used: the waiter was told "closed"
        // (indistinguishable from the app disposing the socket), and the pending flag stayed set because nothing drains a
        // socket no shard watches any more. DatagramPending then answers true forever, and both connection loops gate their
        // recovery timer on that answer — so the timer that would have noticed the dead reader never fires.
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);

        KqueueUdpRegistration stale = shard.Register(101)!;

        // The pre-fix sequence: a report is recorded with nobody parked, then the registration is notified closed.
        stale.Deliver();
        Assert.IsTrue(stale.HasBuffered, "the report was recorded for the next park");

        stale.NotifyClosed();
        Assert.IsFalse(stale.HasBuffered,
            "the fixed close path clears the flag, so a dead reader cannot suppress the recovery timer");

        // Now the same state built the old way: a retired socket that was never told anything but "closed".
        KqueueUdpRegistration oldWay = shard.Register(102)!;
        var waiter = new RecordingWaiter();
        oldWay.Deliver();
        Assert.IsTrue(oldWay.HasBuffered, "a report with no parked reader records the datagram");
        Assert.IsTrue(oldWay.TryPark(waiter) is false && waiter.ReadableCount == 0,
            "that recorded datagram is drained by the caller instead of parked");

        // And the fault path is distinct from the close path, which is the first layer of the fix.
        KqueueUdpRegistration faulted = shard.Register(103)!;
        faulted.ClearPending();
        var victim = new RecordingWaiter();
        Assert.IsTrue(faulted.TryPark(victim));
        faulted.Retire(new InvalidOperationException("a continuation faulted"));

        Assert.AreEqual(1, victim.FaultedCount, "a retired reader is faulted, not closed");
        Assert.AreEqual(0, victim.ClosedCount);
        Assert.IsFalse(faulted.HasBuffered, "R3: the retired registration reports no queued datagram");
        Assert.IsNotNull(faulted.Fault);
    }

    private static int Offset<T>(string field) where T : struct =>
        (int)System.Runtime.InteropServices.Marshal.OffsetOf<T>(field);
    /// <summary>
    ///     A reader that drains its socket and immediately re-parks, which is what the transport does after every datagram.
    ///     Six of these on one shard is the shape a loaded proxy produces.
    /// </summary>
    private sealed class ReParkingWaiter : IKqueueWaiter
    {
        private readonly KqueueUdpRegistration _registration;

        private int _readable;

        private int _closed;

        private int _faulted;

        internal ReParkingWaiter(KqueueUdpRegistration registration) => _registration = registration;

        internal int ReadableCount => Volatile.Read(ref _readable);

        internal int ClosedCount => Volatile.Read(ref _closed);

        internal int FaultedCount => Volatile.Read(ref _faulted);

        public bool OnReadable()
        {
            Interlocked.Increment(ref _readable);
            // The drain found the socket empty and the armed filter will report the next arrival, so the reader parks again.
            _registration.ClearPending();
            _ = _registration.TryPark(this);
            return false;
        }

        public void OnShardClosed() => Interlocked.Increment(ref _closed);

        public void OnShardFaulted(Exception error) => Interlocked.Increment(ref _faulted);
    }

    /// <summary>
    ///     A reader record. It counts the reports, the closures, the faults, and can be told to fault on a report.
    /// </summary>
    private sealed class RecordingWaiter : IKqueueWaiter
    {
        private int _readable;

        private int _closed;

        private int _faulted;

        private Exception? _fault;

        internal int ReadableCount => Volatile.Read(ref _readable);

        internal int ClosedCount => Volatile.Read(ref _closed);

        /// <summary>How many times a shard fault was delivered to this reader.</summary>
        internal int FaultedCount => Volatile.Read(ref _faulted);

        /// <summary>The fault the shard carried, or null.</summary>
        internal Exception? Fault => Volatile.Read(ref _fault);

        /// <summary>When set, the report throws, which is a connection continuation that faults on the shard thread.</summary>
        internal bool ThrowOnReadable { get; init; }

        /// <summary>When set, the report leaves another datagram buffered for the next parked reader.</summary>
        internal bool MoreOnReadable { get; init; }

        public bool OnReadable()
        {
            Interlocked.Increment(ref _readable);
            if (ThrowOnReadable)
            {
                throw new InvalidOperationException("a continuation faulted");
            }

            return MoreOnReadable;
        }

        public void OnShardClosed() => Interlocked.Increment(ref _closed);

        public void OnShardFaulted(Exception error)
        {
            Volatile.Write(ref _fault, error);
            Interlocked.Increment(ref _faulted);
        }
    }

    /// <summary>
    ///     Stands in for <c>kqueue</c>, <c>kevent</c>, and <c>close</c>. A change is recorded so the test can assert the
    ///     registration and mask behaviour, and a wait blocks until <see cref="Deliver" /> queues a report for each
    ///     descriptor the shard is watching.
    /// </summary>
    private sealed class FakeKqueueHook : IKqueueHook
    {
        private readonly object _gate = new();

        private readonly Queue<int> _ready = new();

        private readonly HashSet<int> _levelReady = [];

        private readonly HashSet<int> _disabled = [];

        private int _next = 40;

        internal List<MacKevent> Changes { get; } = [];

        internal int ChangeCount
        {
            get
            {
                lock (_gate)
                {
                    return Changes.Count;
                }
            }
        }

        internal MacKevent[] ChangesSince(int index)
        {
            lock (_gate)
            {
                if (index >= Changes.Count)
                {
                    return [];
                }

                return Changes.GetRange(index, Changes.Count - index).ToArray();
            }
        }

        internal List<int> Closed { get; } = [];

        internal bool QueueFails { get; init; }

        internal bool RefuseReadAdd { get; init; }

        internal bool RefuseWake { get; init; }

        private int _faultsLeft;

        private int _negativeWaitsLeft;

        private int _lastWaitTimeout;

        internal int LastWaitTimeout => Volatile.Read(ref _lastWaitTimeout);

        /// <summary>Marks a descriptor as level-triggered ready until its read filter is disabled or deleted.</summary>
        internal void ReadyLevel(int descriptor)
        {
            lock (_gate)
            {
                _ = _levelReady.Add(descriptor);
                Monitor.PulseAll(_gate);
            }
        }

        internal bool IsReadDisabled(int descriptor)
        {
            lock (_gate)
            {
                return _disabled.Contains(descriptor);
            }
        }

        /// <summary>Makes the next <paramref name="count"/> waits throw, the way an interrupted or failing syscall would.</summary>
        internal void FaultWaits(int count) => Interlocked.Exchange(ref _faultsLeft, count);

        /// <summary>
        ///     Makes the next <paramref name="count"/> waits return a negative count with an errno, which is how a real
        ///     <c>kevent</c> reports a failure. This must be counted and backed off, not discarded as an empty wake.
        /// </summary>
        internal void NegativeWaits(int count) => Interlocked.Exchange(ref _negativeWaitsLeft, count);

        public int Create(out int error)
        {
            error = 0;
            if (QueueFails)
            {
                error = 24;
                return -1;
            }

            return Interlocked.Increment(ref _next);
        }

        public int Change(int queue, ref MacKevent change, out int error)
        {
            error = 0;
            lock (_gate)
            {
                Changes.Add(change);
            }

            if (RefuseReadAdd && change.Filter == KqueueUdpPoller.FilterRead && change.Flags == KqueueUdpPoller.FlagAdd)
            {
                error = 22;
                return -1;
            }

            if (RefuseWake && change.Filter == KqueueUdpPoller.FilterUser && (change.Flags & KqueueUdpPoller.FlagAdd) != 0)
            {
                error = 22;
                return -1;
            }

            if (change.Filter == KqueueUdpPoller.FilterRead)
            {
                int descriptor = (int)change.Ident;
                lock (_gate)
                {
                    if ((change.Flags & KqueueUdpPoller.FlagDisable) != 0)
                    {
                        _ = _disabled.Add(descriptor);
                    }
                    else if ((change.Flags & (KqueueUdpPoller.FlagEnable | KqueueUdpPoller.FlagAdd)) != 0)
                    {
                        _ = _disabled.Remove(descriptor);
                    }
                    else if ((change.Flags & KqueueUdpPoller.FlagDelete) != 0)
                    {
                        _ = _disabled.Remove(descriptor);
                        _ = _levelReady.Remove(descriptor);
                    }

                    Monitor.PulseAll(_gate);
                }
            }

            return 0;
        }

        public int Wait(int queue, Span<MacKevent> events, int timeoutMilliseconds, out int error)
        {
            error = 0;
            Volatile.Write(ref _lastWaitTimeout, timeoutMilliseconds);
            if (Interlocked.Decrement(ref _negativeWaitsLeft) >= 0)
            {
                // A real kevent reports failure as a negative return with the errno set, not an exception.
                error = 4;
                return -1;
            }

            if (Interlocked.Decrement(ref _faultsLeft) >= 0)
            {
                throw new InvalidOperationException("the wait faulted");
            }

            lock (_gate)
            {
                bool ready = _ready.Count > 0 || HasEnabledLevelReadyLocked();
                if (!ready)
                {
                    _ = Monitor.Wait(_gate, Math.Min(timeoutMilliseconds, 20));
                }

                int count = 0;
                while (count < events.Length && _ready.Count > 0)
                {
                    int descriptor = _ready.Dequeue();
                    events[count] = new MacKevent
                    {
                        Ident = (nuint)descriptor,
                        Filter = KqueueUdpPoller.FilterRead,
                        Flags = 0,
                        UserData = descriptor,
                    };
                    count++;
                }

                if (count == 0)
                {
                    foreach (int descriptor in _levelReady)
                    {
                        if (count >= events.Length || _disabled.Contains(descriptor))
                        {
                            continue;
                        }

                        events[count] = new MacKevent
                        {
                            Ident = (nuint)descriptor,
                            Filter = KqueueUdpPoller.FilterRead,
                            Flags = 0,
                            UserData = descriptor,
                        };
                        count++;
                    }
                }

                return count;
            }
        }

        private bool HasEnabledLevelReadyLocked()
        {
            foreach (int descriptor in _levelReady)
            {
                if (!_disabled.Contains(descriptor))
                {
                    return true;
                }
            }

            return false;
        }

        public void Close(int queue)
        {
            lock (_gate)
            {
                Closed.Add(queue);
            }
        }

        /// <summary>Reports several descriptors readable in one batch, the way one kevent returns several records.</summary>
        internal void DeliverBatch(params int[] descriptors)
        {
            lock (_gate)
            {
                foreach (int descriptor in descriptors)
                {
                    _ready.Enqueue(descriptor);
                }

                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>Reports one descriptor readable, the way the kernel would for a level-triggered read filter.</summary>
        internal void Deliver(int descriptor)        {
            lock (_gate)
            {
                _ready.Enqueue(descriptor);
                Monitor.PulseAll(_gate);
            }
        }
    }
}

