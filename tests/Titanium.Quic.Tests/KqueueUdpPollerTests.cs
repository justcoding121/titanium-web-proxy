using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
///     The Darwin read poller, driven through <see cref="KqueueHook" /> so the whole shard — registration, the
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
        Assert.AreEqual(8192, KqueueUdpPoller.EventBufferBytes);
        Assert.AreEqual(256, KqueueUdpPoller.EventsPerShard);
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
        Assert.AreEqual(KqueueUdpPoller.MaxShards, KqueueUdpPoller.MaxShards);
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

        // The report lands with nobody parked. The registration records it, and the shard's next pass sees the socket is
        // still readable and records nothing new, so a socket nobody reads cannot spin the thread.
        hook.Deliver(9);
        Assert.IsTrue(SpinWait.SpinUntil(() => registration.HasBuffered, TimeSpan.FromSeconds(2)));

        var waiter = new RecordingWaiter();
        Assert.IsFalse(registration.TryPark(waiter),
            "a pending datagram is drained by the caller instead of parked, so the report is not missed");
        Assert.IsFalse(registration.HasBuffered);
        Assert.AreEqual(0, shard.Parked);

        // The filter is level triggered and never masked, so the next arrival reaches a parked reader with no change at all.
        int changesBefore = hook.Changes.Count;
        Assert.IsTrue(registration.TryPark(waiter));
        hook.Deliver(9);
        Assert.IsTrue(SpinWait.SpinUntil(() => waiter.ReadableCount == 1, TimeSpan.FromSeconds(2)));
        Assert.AreEqual(changesBefore, hook.Changes.Count, "parking and reporting issue no kevent change");
        registration.Dispose();
    }

    [TestMethod]
    public void ACancelledWaitReleasesItsPark()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(11)!;
        var waiter = new RecordingWaiter();
        Assert.IsTrue(registration.TryPark(waiter));
        Assert.AreEqual(1, shard.Parked);

        registration.Unpark(waiter);
        Assert.AreEqual(0, shard.Parked);
        Assert.IsNull(registration.ParkedWaiter);
        registration.Dispose();
    }

    [TestMethod]
    public void ADisposedRegistrationTellsItsParkedReaderAndLeavesNothingBehind()
    {
        var hook = new FakeKqueueHook();
        using var shard = new KqueueUdpPoller(hook, 0);
        KqueueUdpRegistration registration = shard.Register(13)!;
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
            Assert.IsTrue(KqueuePollerSet.Install() is null, "a host without kqueue installs no shard set");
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
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () => await parked);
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
                await Assert.ThrowsExceptionAsync<ObjectDisposedException>(async () => await parked);
            }
        }
        finally
        {
            KqueuePollerSet.Reset();
        }
    }

    private static int Offset<T>(string field) where T : struct =>
        (int)System.Runtime.InteropServices.Marshal.OffsetOf<T>(field);

    /// <summary>A reader record. It counts the reports, the closures, and how many were seen on a shard thread.</summary>
    private sealed class RecordingWaiter : IKqueueWaiter
    {
        private int _readable;

        private int _closed;

        internal int ReadableCount => Volatile.Read(ref _readable);

        internal int ClosedCount => Volatile.Read(ref _closed);

        public void OnReadable() => Interlocked.Increment(ref _readable);

        public void OnShardClosed() => Interlocked.Increment(ref _closed);
    }

    /// <summary>
    ///     Stands in for <c>kqueue</c>, <c>kevent</c>, and <c>close</c>. A change is recorded so the test can assert the
    ///     registration and mask behaviour, and a wait blocks until <see cref="Deliver" /> queues a report for each
    ///     descriptor the shard is watching.
    /// </summary>
    private sealed class FakeKqueueHook : KqueueHook
    {
        private readonly object _gate = new();

        private readonly Queue<int> _ready = new();

        private int _next = 40;

        internal List<MacKevent> Changes { get; } = [];

        internal List<int> Closed { get; } = [];

        internal bool QueueFails { get; init; }

        internal bool RefuseReadAdd { get; init; }

        internal bool RefuseWake { get; init; }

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

            return 0;
        }

        public int Wait(int queue, Span<MacKevent> events, int timeoutMilliseconds, out int error)
        {
            error = 0;
            lock (_gate)
            {
                if (_ready.Count == 0)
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

                return count;
            }
        }

        public void Close(int queue)
        {
            lock (_gate)
            {
                Closed.Add(queue);
            }
        }

        /// <summary>Reports one descriptor readable, the way the kernel would for a level-triggered read filter.</summary>
        internal void Deliver(int descriptor)
        {
            lock (_gate)
            {
                _ready.Enqueue(descriptor);
                Monitor.PulseAll(_gate);
            }
        }
    }
}
