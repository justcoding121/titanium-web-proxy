using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicReceiveWaitTests
{
    [TestMethod]
    public void Arm_WithoutTimer_KeepsTheSameSourceAcrossIterations()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(null);
        CancellationToken first = wait.Token;
        wait.Arm(TimeSpan.FromMinutes(5));
        wait.Arm(null);
        Assert.AreEqual(first, wait.Token);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public async Task Arm_AfterTheTimerFired_ReplacesTheSource()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(TimeSpan.FromMilliseconds(10));
        await Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.IsTrue(wait.Token.IsCancellationRequested);
        Assert.IsFalse(outer.IsCancellationRequested);
        wait.Arm(null);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public async Task ArmAt_WithTheSameDeadline_LeavesTheTimerAlone()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        DateTimeOffset due = start + TimeSpan.FromMilliseconds(150);
        wait.ArmAt(due, start);
        CancellationToken first = wait.Token;
        wait.ArmAt(due, start + TimeSpan.FromMilliseconds(20));
        wait.ArmAt(due, start + TimeSpan.FromMilliseconds(40));
        Assert.AreEqual(first, wait.Token);
        Assert.IsFalse(wait.Token.IsCancellationRequested);

        // The timer armed by the first call still fires at that deadline, and only then.
        await Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.IsTrue(wait.Token.IsCancellationRequested);
        Assert.IsTrue((DateTimeOffset.UtcNow - start).TotalMilliseconds >= 100);
    }

    [TestMethod]
    public void ArmAt_WithAMovedDeadline_ArmsTheTimerAgain()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        wait.ArmAt(start + TimeSpan.FromMilliseconds(20), start);
        wait.ArmAt(start + TimeSpan.FromMinutes(5), start);

        // The first deadline was replaced, so nothing fires at it.
        Assert.IsFalse(SpinWait.SpinUntil(() => wait.Token.IsCancellationRequested, TimeSpan.FromMilliseconds(300)));
    }

    [TestMethod]
    public void ArmAt_WithNoDeadline_StopsTheTimer()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        wait.ArmAt(start + TimeSpan.FromMilliseconds(20), start);
        wait.ArmAt(null, start);
        Assert.IsFalse(SpinWait.SpinUntil(() => wait.Token.IsCancellationRequested, TimeSpan.FromMilliseconds(300)));
    }

    [TestMethod]
    public async Task ArmAt_AfterTheTimerFired_ReplacesTheSourceAndArmsAgain()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        DateTimeOffset due = start + TimeSpan.FromMilliseconds(10);
        wait.ArmAt(due, start);
        await Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.IsTrue(wait.Token.IsCancellationRequested);

        // The same deadline, but the source fired: it is replaced, and the new one is armed for the new delay.
        DateTimeOffset later = DateTimeOffset.UtcNow;
        wait.ArmAt(later + TimeSpan.FromMilliseconds(10), later);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
        await Task.Delay(Timeout.Infinite, wait.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.IsTrue(wait.Token.IsCancellationRequested);
        Assert.IsFalse(outer.IsCancellationRequested);
    }

    [TestMethod]
    public void Token_FollowsTheOuterToken()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(null);
        outer.Cancel();
        Assert.IsTrue(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Token_FollowsTheOuterTokenAfterTheSourceWasReplaced()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(TimeSpan.FromMilliseconds(1));
        SpinWait.SpinUntil(() => wait.Token.IsCancellationRequested, TimeSpan.FromSeconds(5));
        wait.Arm(null);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
        outer.Cancel();
        Assert.IsTrue(wait.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Constructor_WithAnUncancellableToken_Works()
    {
        using var wait = new QuicReceiveWait(CancellationToken.None);
        wait.Arm(null);
        Assert.IsFalse(wait.Token.IsCancellationRequested);
    }
}
