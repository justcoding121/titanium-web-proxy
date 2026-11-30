using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicReceiveWaitTests
{
    private static long Now => DateTimeOffset.UtcNow.UtcTicks;

    private static long After(TimeSpan span) => Now + span.Ticks;

    [TestMethod]
    public void Arm_WithoutTimer_KeepsTheSameSourceAcrossIterations()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(QuicReceiveWait.NoDeadline, Now);
        CancellationToken first = wait.Token;
        wait.Arm(After(TimeSpan.FromMinutes(5)), Now);
        wait.Arm(QuicReceiveWait.NoDeadline, Now);
        Assert.AreEqual(first, wait.Token);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public async Task Arm_AfterTheTimerFired_ReplacesTheSource()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(After(TimeSpan.FromMilliseconds(10)), Now);
        await Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.IsTrue(wait.Token.IsCancellationRequested);
        Assert.IsFalse(outer.IsCancellationRequested);
        Assert.IsFalse(wait.Covers(QuicReceiveWait.NoDeadline));
        wait.Arm(QuicReceiveWait.NoDeadline, Now);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Token_FollowsTheOuterToken()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(QuicReceiveWait.NoDeadline, Now);
        outer.Cancel();
        Assert.IsTrue(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Token_FollowsTheOuterTokenAfterTheSourceWasReplaced()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(After(TimeSpan.FromMilliseconds(1)), Now);
        SpinWait.SpinUntil(() => wait.Token.IsCancellationRequested, TimeSpan.FromSeconds(5));
        wait.Arm(QuicReceiveWait.NoDeadline, Now);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
        outer.Cancel();
        Assert.IsTrue(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Constructor_WithAnUncancellableToken_Works()
    {
        using var wait = new QuicReceiveWait(CancellationToken.None);
        wait.Arm(QuicReceiveWait.NoDeadline, Now);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Covers_IsTrueOnlyForADeadlineTheArmedTimerAlreadyReaches()
    {
        using var wait = new QuicReceiveWait(CancellationToken.None);
        long now = Now;
        Assert.IsTrue(wait.Covers(QuicReceiveWait.NoDeadline));
        Assert.IsFalse(wait.Covers(now + TimeSpan.FromSeconds(1).Ticks));

        long armed = now + TimeSpan.FromSeconds(30).Ticks;
        wait.Arm(armed, now);
        Assert.IsTrue(wait.Covers(armed));
        Assert.IsTrue(wait.Covers(armed + 1));
        Assert.IsTrue(wait.Covers(QuicReceiveWait.NoDeadline));
        Assert.IsFalse(wait.Covers(armed - 1));
    }

    [TestMethod]
    public async Task Arm_WithALaterDeadline_LeavesTheTimerAlone()
    {
        using var wait = new QuicReceiveWait(CancellationToken.None);
        long now = Now;
        wait.Arm(now + TimeSpan.FromMilliseconds(60).Ticks, now);
        wait.Arm(now + TimeSpan.FromMinutes(5).Ticks, now);
        await Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.IsTrue(wait.Token.IsCancellationRequested, "the first, earlier deadline still fires");
    }

    [TestMethod]
    public async Task Arm_WithAnEarlierDeadline_MovesTheTimerForward()
    {
        using var wait = new QuicReceiveWait(CancellationToken.None);
        long now = Now;
        wait.Arm(now + TimeSpan.FromMinutes(5).Ticks, now);
        wait.Arm(now + TimeSpan.FromMilliseconds(20).Ticks, now);
        Task fired = Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.AreSame(fired, await Task.WhenAny(fired, Task.Delay(TimeSpan.FromSeconds(10))), "the earlier deadline fires long before the first one");
    }
}
