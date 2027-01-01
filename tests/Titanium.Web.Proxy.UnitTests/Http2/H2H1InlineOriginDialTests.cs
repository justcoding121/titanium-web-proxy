using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers the non-blocking inline H2→H1c origin dial and its per-shard connect-deadline sweep: immediate connect,
///     <c>EINPROGRESS</c>/<c>EALREADY</c> then <c>EPOLLOUT</c> with <c>SO_ERROR</c>, socket-error and timeout isolation
///     to the affected dial only, the epoll timeout calculation and its tunnel-drain ceiling, and the absence of any
///     blocking wait on the dial path. Fake dial states only on Windows; one loopback Linux libc test.
/// </summary>
[TestClass]
public class H2H1InlineOriginDialTests
{
    private static readonly byte[] OriginAddress = new byte[H1InlineNative.SockAddrInBytes];

    private sealed class FakeDialOps : IH2H1InlineOriginDialOps
    {
        internal List<string> Calls { get; } = new();

        internal List<int> Closed { get; } = new();

        internal int NextSocket { get; set; } = 7;

        internal bool SetNonBlockingResult { get; set; } = true;

        internal int ConnectResult { get; set; }

        internal int ConnectError { get; set; }

        internal bool ArmWriteResult { get; set; } = true;

        internal bool GetSocketErrorResult { get; set; } = true;

        internal int SocketErrorValue { get; set; }

        internal int SocketErrorCalls { get; private set; }

        public int CreateSocket()
        {
            Calls.Add("createSocket");
            return NextSocket;
        }

        public bool SetNonBlocking(int descriptor)
        {
            Calls.Add("setNonBlocking:" + descriptor);
            return SetNonBlockingResult;
        }

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
        {
            Calls.Add("connect:" + descriptor);
            error = ConnectError;
            return ConnectResult;
        }

        public bool ArmWrite(int descriptor)
        {
            Calls.Add("armWrite:" + descriptor);
            return ArmWriteResult;
        }

        public bool TryGetSocketError(int descriptor, out int error)
        {
            Calls.Add("getSocketError:" + descriptor);
            SocketErrorCalls++;
            error = SocketErrorValue;
            return GetSocketErrorResult;
        }

        public void Close(int descriptor)
        {
            Calls.Add("close:" + descriptor);
            Closed.Add(descriptor);
        }
    }

    private static H2H1InlineOriginDial Dialing(FakeDialOps ops, int descriptor, int timeoutMilliseconds, long now)
    {
        ops.NextSocket = descriptor;
        ops.ConnectResult = -1;
        ops.ConnectError = H1InlineNative.EinProgress;
        var dial = new H2H1InlineOriginDial(ops, timeoutMilliseconds);
        Assert.AreEqual(H2H1InlineDialStatus.Dialing, dial.Start(OriginAddress, now));
        return dial;
    }

    [TestMethod]
    public void ImmediateConnect_SucceedsWithoutArmingWriteOrDeadline()
    {
        var ops = new FakeDialOps { NextSocket = 11, ConnectResult = 0 };
        using var dial = new H2H1InlineOriginDial(ops, 20_000);

        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.Start(OriginAddress, 1_000));
        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.Status);
        Assert.AreEqual(H2H1InlineDialFailure.None, dial.Failure);
        Assert.AreEqual(11, dial.Descriptor);
        Assert.AreEqual(-1, dial.DeadlineMilliseconds);
        Assert.IsFalse(dial.HasPendingDeadline);
        CollectionAssert.AreEqual(
            new[] { "createSocket", "setNonBlocking:11", "connect:11" },
            ops.Calls);

        Assert.AreEqual(11, dial.TakeDescriptor());
        Assert.AreEqual(-1, dial.Descriptor);
        Assert.IsFalse(dial.HasPendingDeadline);
        Assert.AreEqual(-1, dial.TakeDescriptor());
        Assert.AreEqual(0, ops.Closed.Count, "A taken descriptor must not be closed by the dial.");
    }

    [TestMethod]
    public void ConnectInProgress_ReturnsDialingAndCompletesWhenWritableWithSoErrorZero()
    {
        var ops = new FakeDialOps
        {
            NextSocket = 21,
            ConnectResult = -1,
            ConnectError = H1InlineNative.EinProgress
        };
        using var dial = new H2H1InlineOriginDial(ops, 20_000);

        Assert.AreEqual(H2H1InlineDialStatus.Dialing, dial.Start(OriginAddress, 5_000));
        Assert.AreEqual(25_000, dial.DeadlineMilliseconds);
        Assert.IsTrue(dial.HasPendingDeadline);
        Assert.AreEqual(21, dial.Descriptor);
        Assert.AreEqual(0, ops.SocketErrorCalls, "An in-flight dial must not read SO_ERROR before EPOLLOUT.");
        CollectionAssert.AreEqual(
            new[] { "createSocket", "setNonBlocking:21", "connect:21", "armWrite:21" },
            ops.Calls);

        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.OnWritable());
        Assert.AreEqual(1, ops.SocketErrorCalls);
        Assert.AreEqual(H2H1InlineDialFailure.None, dial.Failure);
        Assert.AreEqual(21, dial.Descriptor);
        Assert.AreEqual(0, ops.Closed.Count);
        Assert.AreEqual(21, dial.TakeDescriptor());
        Assert.AreEqual(0, ops.Closed.Count);
    }

    [TestMethod]
    public void ConnectAlreadyInProgress_AlsoAwaitsWritable()
    {
        var ops = new FakeDialOps
        {
            NextSocket = 22,
            ConnectResult = -1,
            ConnectError = H1InlineNative.EAlready
        };
        using var dial = new H2H1InlineOriginDial(ops, 1_000);

        Assert.AreEqual(H2H1InlineDialStatus.Dialing, dial.Start(OriginAddress, 100));
        Assert.AreEqual(1_100, dial.DeadlineMilliseconds);
        Assert.AreEqual(1, ops.Calls.Count(call => call == "armWrite:22"));
        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.OnWritable());
        Assert.AreEqual(22, dial.TakeDescriptor());
    }

    [TestMethod]
    public void SoErrorNonZero_FailsOnlyTheAffectedDial()
    {
        var refused = new FakeDialOps();
        var sibling = new FakeDialOps();
        using var failing = Dialing(refused, 31, 10_000, 0);
        using var healthy = Dialing(sibling, 32, 10_000, 0);
        var sweep = new H2H1InlineDialSweep();
        sweep.Track(failing);
        sweep.Track(healthy);
        Assert.AreEqual(2, sweep.Count);

        refused.SocketErrorValue = 111;

        Assert.AreEqual(H2H1InlineDialStatus.Failed, failing.OnWritable());
        Assert.AreEqual(H2H1InlineDialFailure.SocketError, failing.Failure);
        Assert.AreEqual(111, failing.SocketError);
        Assert.AreEqual(-1, failing.Descriptor);
        CollectionAssert.AreEqual(new[] { 31 }, refused.Closed);
        Assert.AreEqual(H2H1InlineDialStatus.Dialing, healthy.Status);
        Assert.AreEqual(32, healthy.Descriptor);
        Assert.AreEqual(0, sibling.Closed.Count);

        Assert.AreEqual(0, sweep.Sweep(0));
        Assert.AreEqual(1, sweep.Count, "The failed dial must be dropped from the sweep.");

        Assert.AreEqual(H2H1InlineDialStatus.Connected, healthy.OnWritable());
        Assert.AreEqual(32, healthy.TakeDescriptor());
        sweep.Untrack(healthy);
        Assert.AreEqual(0, sweep.Count);
    }

    [TestMethod]
    public void DeadlineExpiry_FailsOnlyTheExpiredDial()
    {
        var earlyOps = new FakeDialOps();
        var lateOps = new FakeDialOps();
        using var early = Dialing(earlyOps, 41, 200, 1_000);
        using var late = Dialing(lateOps, 42, 2_000, 1_500);
        var sweep = new H2H1InlineDialSweep();
        sweep.Track(early);
        sweep.Track(late);

        Assert.AreEqual(200, sweep.NextTimeoutMilliseconds(1_000, tunnelDrainsPending: false));

        Assert.AreEqual(0, sweep.Sweep(1_100));
        Assert.AreEqual(H2H1InlineDialStatus.Dialing, early.Status);
        Assert.AreEqual(0, earlyOps.Closed.Count);

        Assert.AreEqual(0, sweep.NextTimeoutMilliseconds(1_200, tunnelDrainsPending: false));
        Assert.AreEqual(1, sweep.Sweep(1_200));
        Assert.AreEqual(H2H1InlineDialStatus.Failed, early.Status);
        Assert.AreEqual(H2H1InlineDialFailure.TimedOut, early.Failure);
        Assert.AreEqual(-1, early.Descriptor);
        CollectionAssert.AreEqual(new[] { 41 }, earlyOps.Closed);

        Assert.AreEqual(H2H1InlineDialStatus.Dialing, late.Status);
        Assert.AreEqual(42, late.Descriptor);
        Assert.AreEqual(0, lateOps.Closed.Count);
        Assert.AreEqual(1, sweep.Count);
        Assert.AreEqual(1_000, sweep.NextTimeoutMilliseconds(1_200, tunnelDrainsPending: false));

        Assert.AreEqual(0, sweep.Sweep(3_499));
        Assert.AreEqual(1, sweep.Sweep(3_500));
        Assert.AreEqual(H2H1InlineDialStatus.Failed, late.Status);
        Assert.AreEqual(H2H1InlineDialFailure.TimedOut, late.Failure);
        CollectionAssert.AreEqual(new[] { 42 }, lateOps.Closed);
        Assert.AreEqual(0, sweep.Count);
        Assert.AreEqual(-1, sweep.NextTimeoutMilliseconds(3_500, tunnelDrainsPending: false));
    }

    [TestMethod]
    public void DialPath_NeverWaitsOnTheShardThread_AndInterleavedDialsProgressIndependently()
    {
        var firstOps = new FakeDialOps { NextSocket = 51 };
        var secondOps = new FakeDialOps { NextSocket = 52 };
        using var first = Dialing(firstOps, 51, 10_000, 10);
        using var second = Dialing(secondOps, 52, 10_000, 10);

        Assert.AreEqual(H2H1InlineDialStatus.Dialing, first.Status);
        CollectionAssert.AreEqual(
            new[] { "createSocket", "setNonBlocking:51", "connect:51", "armWrite:51" },
            firstOps.Calls);

        Assert.AreEqual(H2H1InlineDialStatus.Connected, second.OnWritable());
        Assert.AreEqual(52, second.TakeDescriptor());

        Assert.AreEqual(H2H1InlineDialStatus.Dialing, first.Status, "The first dial must still be in flight.");
        Assert.AreEqual(0, firstOps.SocketErrorCalls);
        Assert.IsFalse(
            typeof(IH2H1InlineOriginDialOps).GetMethods().Any(method =>
                method.Name.Contains("Poll", StringComparison.OrdinalIgnoreCase)
                || method.Name.Contains("Wait", StringComparison.OrdinalIgnoreCase)),
            "The dial ops seam must not expose a blocking wait operation.");
    }

    [TestMethod]
    public void CreateSocketFailure_FailsWithoutClosing()
    {
        var ops = new FakeDialOps { NextSocket = -1 };
        using var dial = new H2H1InlineOriginDial(ops, 5_000);

        Assert.AreEqual(H2H1InlineDialStatus.Failed, dial.Start(OriginAddress, 0));
        Assert.AreEqual(H2H1InlineDialFailure.SocketFailed, dial.Failure);
        Assert.AreEqual(-1, dial.Descriptor);
        Assert.AreEqual(0, ops.Closed.Count);
        CollectionAssert.AreEqual(new[] { "createSocket" }, ops.Calls);
    }

    [TestMethod]
    public void SetNonBlockingFailure_FailsAndClosesDescriptor()
    {
        var ops = new FakeDialOps { NextSocket = 61, SetNonBlockingResult = false };
        using var dial = new H2H1InlineOriginDial(ops, 5_000);

        Assert.AreEqual(H2H1InlineDialStatus.Failed, dial.Start(OriginAddress, 0));
        Assert.AreEqual(H2H1InlineDialFailure.NonBlockingFailed, dial.Failure);
        Assert.AreEqual(-1, dial.Descriptor);
        CollectionAssert.AreEqual(new[] { 61 }, ops.Closed);
        CollectionAssert.AreEqual(new[] { "createSocket", "setNonBlocking:61", "close:61" }, ops.Calls);
    }

    [TestMethod]
    public void ConnectError_FailsAndClosesDescriptor()
    {
        var ops = new FakeDialOps { NextSocket = 62, ConnectResult = -1, ConnectError = 111 };
        using var dial = new H2H1InlineOriginDial(ops, 5_000);

        Assert.AreEqual(H2H1InlineDialStatus.Failed, dial.Start(OriginAddress, 0));
        Assert.AreEqual(H2H1InlineDialFailure.ConnectFailed, dial.Failure);
        Assert.AreEqual(111, dial.SocketError);
        Assert.AreEqual(-1, dial.Descriptor);
        CollectionAssert.AreEqual(new[] { 62 }, ops.Closed);
        Assert.AreEqual(0, ops.SocketErrorCalls, "A synchronous connect failure must not wait for EPOLLOUT.");
    }

    [TestMethod]
    public void ArmWriteFailure_FailsAndClosesDescriptor()
    {
        var ops = new FakeDialOps
        {
            NextSocket = 63,
            ConnectResult = -1,
            ConnectError = H1InlineNative.EinProgress,
            ArmWriteResult = false
        };
        using var dial = new H2H1InlineOriginDial(ops, 5_000);

        Assert.AreEqual(H2H1InlineDialStatus.Failed, dial.Start(OriginAddress, 0));
        Assert.AreEqual(H2H1InlineDialFailure.RegisterFailed, dial.Failure);
        Assert.AreEqual(-1, dial.Descriptor);
        CollectionAssert.AreEqual(new[] { 63 }, ops.Closed);
        Assert.IsFalse(dial.HasPendingDeadline);
    }

    [TestMethod]
    public void GetSocketErrorFailure_FailsAndClosesDescriptor()
    {
        var ops = new FakeDialOps { NextSocket = 64, GetSocketErrorResult = false };
        using var dial = Dialing(ops, 64, 5_000, 0);

        Assert.AreEqual(H2H1InlineDialStatus.Failed, dial.OnWritable());
        Assert.AreEqual(H2H1InlineDialFailure.SocketError, dial.Failure);
        Assert.AreEqual(-1, dial.Descriptor);
        CollectionAssert.AreEqual(new[] { 64 }, ops.Closed);
    }

    [TestMethod]
    public void DisabledTimeout_NeverArmsDeadlineAndNeverExpires()
    {
        var ops = new FakeDialOps();
        using var dial = Dialing(ops, 71, -1, 0);

        Assert.AreEqual(-1, dial.DeadlineMilliseconds);
        Assert.IsFalse(dial.HasPendingDeadline);

        var sweep = new H2H1InlineDialSweep();
        sweep.Track(dial);
        Assert.AreEqual(0, sweep.Count, "A dial with no deadline needs no sweep entry.");
        Assert.AreEqual(-1, sweep.NextTimeoutMilliseconds(long.MaxValue - 1, tunnelDrainsPending: false));
        Assert.AreEqual(0, sweep.Sweep(long.MaxValue - 1));
        Assert.IsFalse(dial.CheckDeadline(long.MaxValue - 1));
        Assert.AreEqual(H2H1InlineDialStatus.Dialing, dial.Status);

        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.OnWritable());
        Assert.AreEqual(71, dial.TakeDescriptor());
    }

    [TestMethod]
    public void Cancel_ClosesOnlyAnInFlightDial()
    {
        var ops = new FakeDialOps();
        using var dial = Dialing(ops, 81, 5_000, 0);

        dial.Cancel();
        Assert.AreEqual(H2H1InlineDialStatus.Failed, dial.Status);
        Assert.AreEqual(H2H1InlineDialFailure.Cancelled, dial.Failure);
        Assert.AreEqual(-1, dial.Descriptor);
        CollectionAssert.AreEqual(new[] { 81 }, ops.Closed);
        dial.Cancel();
        Assert.AreEqual(1, ops.Closed.Count, "A second cancel must be a no-op.");

        var connectedOps = new FakeDialOps { NextSocket = 82, ConnectResult = 0 };
        using var connected = new H2H1InlineOriginDial(connectedOps, 5_000);
        Assert.AreEqual(H2H1InlineDialStatus.Connected, connected.Start(OriginAddress, 0));
        connected.Cancel();
        Assert.AreEqual(H2H1InlineDialStatus.Connected, connected.Status);
        Assert.AreEqual(0, connectedOps.Closed.Count);
        Assert.AreEqual(82, connected.TakeDescriptor());
    }

    [TestMethod]
    public void Dispose_ClosesOwnedDescriptorOnceAndBlocksStart()
    {
        var dialingOps = new FakeDialOps();
        var dialing = Dialing(dialingOps, 91, 5_000, 0);
        dialing.Dispose();
        Assert.AreEqual(H2H1InlineDialStatus.Failed, dialing.Status);
        Assert.AreEqual(H2H1InlineDialFailure.Cancelled, dialing.Failure);
        CollectionAssert.AreEqual(new[] { 91 }, dialingOps.Closed);
        dialing.Dispose();
        Assert.AreEqual(1, dialingOps.Closed.Count);

        var notStartedOps = new FakeDialOps { NextSocket = 92 };
        var notStarted = new H2H1InlineOriginDial(notStartedOps, 5_000);
        notStarted.Dispose();
        Assert.AreEqual(H2H1InlineDialStatus.NotStarted, notStarted.Start(OriginAddress, 0));
        Assert.AreEqual(0, notStartedOps.Calls.Count, "A disposed dial must not create a socket.");

        var connectedOps = new FakeDialOps { NextSocket = 93, ConnectResult = 0 };
        var connected = new H2H1InlineOriginDial(connectedOps, 5_000);
        Assert.AreEqual(H2H1InlineDialStatus.Connected, connected.Start(OriginAddress, 0));
        connected.Dispose();
        CollectionAssert.AreEqual(new[] { 93 }, connectedOps.Closed);
        Assert.AreEqual(-1, connected.TakeDescriptor());
    }

    [TestMethod]
    public void StartTwice_KeepsTheFirstDialResult()
    {
        var ops = new FakeDialOps { NextSocket = 94, ConnectResult = 0 };
        using var dial = new H2H1InlineOriginDial(ops, 5_000);

        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.Start(OriginAddress, 0));
        var callsAfterFirst = ops.Calls.Count;
        Assert.AreEqual(H2H1InlineDialStatus.Connected, dial.Start(OriginAddress, 1_000));
        Assert.AreEqual(callsAfterFirst, ops.Calls.Count);
        Assert.AreEqual(94, dial.Descriptor);
    }

    [TestMethod]
    public void NextTimeoutMilliseconds_CapsAtTheTunnelDrainCeilingAndFallsBack()
    {
        var sweep = new H2H1InlineDialSweep();
        Assert.AreEqual(-1, sweep.NextTimeoutMilliseconds(1_000, tunnelDrainsPending: false));
        Assert.AreEqual(
            H2H1InlineDialSweep.MaxPollMilliseconds,
            sweep.NextTimeoutMilliseconds(1_000, tunnelDrainsPending: true));
        Assert.AreEqual(1_000, H2H1InlineDialSweep.MaxPollMilliseconds);

        var ops = new FakeDialOps();
        using var dial = Dialing(ops, 101, 5_000, 1_000);
        sweep.Track(dial);
        Assert.AreEqual(
            H2H1InlineDialSweep.MaxPollMilliseconds,
            sweep.NextTimeoutMilliseconds(1_000, tunnelDrainsPending: false));
        Assert.AreEqual(
            H2H1InlineDialSweep.MaxPollMilliseconds,
            sweep.NextTimeoutMilliseconds(1_000, tunnelDrainsPending: true));
        Assert.AreEqual(1_000, sweep.NextTimeoutMilliseconds(5_000, tunnelDrainsPending: false));
        Assert.AreEqual(250, sweep.NextTimeoutMilliseconds(5_750, tunnelDrainsPending: false));
        Assert.AreEqual(0, sweep.NextTimeoutMilliseconds(6_001, tunnelDrainsPending: false));
    }

    [TestMethod]
    public void Sweep_GrowsTrackingCapacityAndExpiresOnlyDueDials()
    {
        var sweep = new H2H1InlineDialSweep();
        var dials = new List<H2H1InlineOriginDial>();
        for (var i = 0; i < 12; i++)
        {
            var ops = new FakeDialOps();
            var dial = Dialing(ops, 200 + i, 500, 1_000);
            dials.Add(dial);
            sweep.Track(dial);
            sweep.Track(dial);
        }

        Assert.AreEqual(12, sweep.Count, "Duplicate tracking must not add the same dial twice.");

        var pendingOps = new FakeDialOps();
        using var pending = Dialing(pendingOps, 300, 10_000, 0);
        sweep.Track(pending);
        Assert.AreEqual(13, sweep.Count);

        Assert.AreEqual(12, sweep.Sweep(2_000), "Every due dial expires once, and only the due dials expire.");
        Assert.AreEqual(1, sweep.Count);
        Assert.AreEqual(H2H1InlineDialStatus.Dialing, pending.Status);
        Assert.AreEqual(1_000, sweep.NextTimeoutMilliseconds(2_000, tunnelDrainsPending: false));
        Assert.AreEqual(0, sweep.Sweep(9_999));
        Assert.AreEqual(1, sweep.Sweep(10_000));
        Assert.AreEqual(0, sweep.Count);
        Assert.AreEqual(H2H1InlineDialStatus.Failed, pending.Status);

        var notDialing = new FakeDialOps { NextSocket = 301, ConnectResult = 0 };
        using var connected = new H2H1InlineOriginDial(notDialing, 500);
        Assert.AreEqual(H2H1InlineDialStatus.Connected, connected.Start(OriginAddress, 0));
        sweep.Track(connected);
        Assert.AreEqual(0, sweep.Count, "A dial without a pending deadline is not tracked.");
        sweep.Untrack(connected);
        Assert.AreEqual(0, sweep.Count, "Untracking an unknown dial is a no-op.");

        foreach (var dial in dials)
            dial.Dispose();
    }

    [TestMethod]
    public void NullArguments_AreRejected()
    {
        Assert.ThrowsException<ArgumentNullException>(() => new H2H1InlineOriginDial(null!, 1_000));
        Assert.ThrowsException<ArgumentNullException>(() => new H2H1InlineLinuxOriginDialOps(null!));
        var sweep = new H2H1InlineDialSweep();
        Assert.ThrowsException<ArgumentNullException>(() => sweep.Track(null!));
        Assert.ThrowsException<ArgumentNullException>(() => sweep.Untrack(null!));
    }

    [TestMethod]
    public void LinuxOps_DialsLoopbackListenerWithEpollInterest()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The libc non-blocking origin dial runs on Linux only.");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
        Assert.IsTrue(epoll >= 0, "epoll_create1 must succeed.");
        H2H1InlineOriginDial? dial = null;
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
            H1InlineNative.WriteLoopback(address, port);

            var ops = new H2H1InlineLinuxOriginDialOps(
                descriptor => LinuxEpollNative.Control(
                    epoll,
                    LinuxEpollNative.EpollCtlAdd,
                    descriptor,
                    (uint)LinuxEpollNative.EpollOut,
                    (ulong)descriptor) == 0);
            dial = new H2H1InlineOriginDial(ops, 5_000);
            var status = dial.Start(address, Environment.TickCount64);
            if (status == H2H1InlineDialStatus.Dialing)
            {
                var events = new byte[LinuxEpollNative.EventStride * 4];
                var ready = H1InlineNative.EpollWait(epoll, events, 4, 5_000);
                Assert.IsTrue(ready > 0, "The connecting loopback socket must report EPOLLOUT.");
                Assert.IsTrue((LinuxEpollNative.ReadEvents(events.AsSpan()) & LinuxEpollNative.EpollOut) != 0);
                status = dial.OnWritable();
            }

            Assert.AreEqual(H2H1InlineDialStatus.Connected, status, dial.Failure.ToString());
            var descriptor = dial.TakeDescriptor();
            Assert.IsTrue(descriptor >= 0, "A connected dial must hand out its descriptor.");
            ops.Close(descriptor);
            using var accepted = listener.AcceptTcpClient();
            Assert.IsNotNull(accepted.Client);
        }
        finally
        {
            dial?.Dispose();
            if (epoll >= 0)
                LinuxEpollNative.Close(epoll);
            listener.Stop();
        }
    }
}
