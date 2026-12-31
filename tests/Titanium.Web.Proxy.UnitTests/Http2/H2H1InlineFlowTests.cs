using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers <see cref="H2H1InlineFlow" />, the non-blocking send-credit ledger used by the loop-affine
///     H2→H1c inline connection: partial reserves, zero-window <c>FlowBlocked</c> parking, and inline
///     resume after <c>Grant</c> without waiters, timers or tasks.
/// </summary>
[TestClass]
public class H2H1InlineFlowTests
{
    [TestMethod]
    public void TryReservePartial_WithinWindow_ReservesRequestedBytesAndKeepsStreamUnblocked()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);

        var reserved = flow.TryReservePartial(1, 16384);

        Assert.AreEqual(16384, reserved);
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize - 16384, flow.ConnectionWindow);
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize - 16384, flow.StreamWindow(1));
        Assert.IsFalse(flow.FlowBlocked(1));
    }

    [TestMethod]
    public void TryReservePartial_ShortWindow_ReservesPartialCountAndMarksStreamBlocked()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);
        flow.Grant(0, 1000);

        var reserved = flow.TryReservePartial(1, H2H1InlineFlow.InitialWindowSize + 5000);

        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, reserved);
        Assert.AreEqual(1000, flow.ConnectionWindow);
        Assert.AreEqual(0, flow.StreamWindow(1));
        Assert.IsTrue(flow.FlowBlocked(1));
    }

    [TestMethod]
    public void ZeroWindow_MarksFlowBlocked_ThenGrantResumesInline()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);

        Assert.AreEqual(40000, flow.TryReservePartial(1, 40000));
        Assert.AreEqual(25535, flow.TryReservePartial(1, 30000));
        Assert.AreEqual(0, flow.ConnectionWindow);
        Assert.AreEqual(0, flow.StreamWindow(1));
        Assert.IsTrue(flow.FlowBlocked(1), "Draining both windows must mark the stream flow-blocked.");

        Assert.AreEqual(0, flow.TryReservePartial(1, 100));
        Assert.IsTrue(flow.FlowBlocked(1));

        Assert.IsFalse(flow.Grant(1, 16384), "A stream-only grant must not report overflow.");
        Assert.IsTrue(flow.FlowBlocked(1), "The connection window is still closed, so the stream stays blocked.");

        Assert.IsFalse(flow.Grant(0, 16384), "A connection grant must not report overflow.");
        Assert.IsFalse(flow.FlowBlocked(1), "Granting the closed connection window must resume the stream.");
        Assert.AreEqual(16384, flow.TryReservePartial(1, 16384));
    }

    [TestMethod]
    public void TryReservePartial_NonPositiveBytesOrUnknownStream_ReturnsZero()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);

        Assert.AreEqual(0, flow.TryReservePartial(1, 0));
        Assert.AreEqual(0, flow.TryReservePartial(1, -5));
        Assert.AreEqual(0, flow.TryReservePartial(99, 100));
        Assert.IsFalse(flow.FlowBlocked(99));
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, flow.ConnectionWindow);
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, flow.StreamWindow(1));
    }

    [TestMethod]
    public void Grant_OverflowingEitherWindow_ReportsFlowControlError()
    {
        var connection = new H2H1InlineFlow();
        Assert.IsTrue(connection.Grant(0, int.MaxValue), "A connection window above 2^31-1 must report overflow.");

        var stream = new H2H1InlineFlow();
        stream.RegisterStream(1);
        Assert.IsTrue(stream.Grant(1, int.MaxValue), "A stream window above 2^31-1 must report overflow.");
    }

    [TestMethod]
    public void Grant_NonPositiveIncrementOrUnknownStream_IsIgnoredWithoutThrowing()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);

        Assert.IsFalse(flow.Grant(0, 0));
        Assert.IsFalse(flow.Grant(1, -1));
        Assert.IsFalse(flow.Grant(99, 100));
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, flow.ConnectionWindow);
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, flow.StreamWindow(1));
    }

    [TestMethod]
    public void RemoveStream_StopsTrackingAndReleasesBlockedState()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);
        flow.RegisterStream(3);
        Assert.AreEqual(2, flow.TrackedStreamCount);

        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, flow.TryReservePartial(1, H2H1InlineFlow.InitialWindowSize + 1));
        Assert.IsTrue(flow.FlowBlocked(1));

        flow.RemoveStream(1);
        flow.RemoveStream(1);

        Assert.AreEqual(1, flow.TrackedStreamCount);
        Assert.IsFalse(flow.FlowBlocked(1));
        Assert.AreEqual(0, flow.TryReservePartial(1, 10));
        Assert.AreEqual(0, flow.StreamWindow(1));
        Assert.IsFalse(flow.FlowBlocked(3));
    }

    [TestMethod]
    public void ConnectionGrant_UnblocksOtherStreamsWhenTheirOwnWindowHasCredit()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);
        flow.RegisterStream(3);

        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize, flow.TryReservePartial(1, H2H1InlineFlow.InitialWindowSize));
        Assert.AreEqual(0, flow.TryReservePartial(3, 10));
        Assert.IsTrue(flow.FlowBlocked(3));

        flow.Grant(0, 4096);

        Assert.IsFalse(flow.FlowBlocked(3));
        Assert.AreEqual(4096, flow.TryReservePartial(3, 8192));
    }

    [TestMethod]
    public void OnInitialWindowSizeChanged_AdjustsOpenStreamsAndReportsOverflow()
    {
        var flow = new H2H1InlineFlow();
        flow.RegisterStream(1);

        Assert.IsFalse(flow.OnInitialWindowSizeChanged(H2H1InlineFlow.InitialWindowSize),
            "An unchanged initial window must not report overflow.");

        Assert.IsFalse(flow.OnInitialWindowSizeChanged(0));
        Assert.AreEqual(0L, flow.StreamWindow(1));
        Assert.AreEqual(0, flow.TryReservePartial(1, 10));
        Assert.IsTrue(flow.FlowBlocked(1), "A zero stream window must mark the stream flow-blocked.");

        Assert.IsFalse(flow.Grant(1, 4096));
        Assert.IsFalse(flow.FlowBlocked(1), "Granting the stream window resumes it inline.");

        Assert.IsTrue(flow.OnInitialWindowSizeChanged(int.MaxValue),
            "Growing the initial window must report overflow when an open stream exceeds 2^31-1.");

        flow.RegisterStream(3);
        Assert.AreEqual(int.MaxValue, flow.StreamWindow(3), "New streams adopt the updated initial window.");
        Assert.AreEqual(int.MaxValue, flow.InitialStreamWindow);
    }
}
