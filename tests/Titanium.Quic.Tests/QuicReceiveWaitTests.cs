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

    // The listener posts its next receive at the end of a batch and carries it into the next pass, which arms the wait again before that receive
    // finishes. The receive registered its cancellation on the token it was posted with, so a new deadline has to reach that registration.
    [TestMethod]
    [Timeout(30000)]
    public async Task Arm_WhileAReceiveIsPending_CancelsThatReceiveAtTheNewDeadline()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(null);
        Task pending = Task.Delay(Timeout.Infinite, wait.Token);
        wait.Arm(TimeSpan.FromMilliseconds(20));
        Task finished = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.AreSame(pending, finished, "The pending receive was not cancelled at the deadline the next pass armed.");
        Assert.IsTrue(pending.IsCanceled);
        Assert.IsFalse(outer.IsCancellationRequested);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Arm_WhileAReceiveIsPending_MovesTheDeadlineBothWays()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(TimeSpan.FromMilliseconds(30));
        Task pending = Task.Delay(Timeout.Infinite, wait.Token);

        // The deadline moves out: the receive must not be cancelled at the old one.
        wait.Arm(TimeSpan.FromMinutes(5));
        await Task.Delay(200);
        Assert.IsFalse(pending.IsCompleted, "The old deadline still cancelled the receive.");

        // No timer at all: nothing cancels it.
        wait.Arm(null);
        await Task.Delay(100);
        Assert.IsFalse(pending.IsCompleted);

        // The deadline moves in again.
        wait.Arm(TimeSpan.FromMilliseconds(20));
        Task finished = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.AreSame(pending, finished);
        Assert.IsTrue(pending.IsCanceled);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Arm_WhileAReceiveIsPending_StillEndsWithTheOuterToken()
    {
        using var outer = new CancellationTokenSource();
        using var wait = new QuicReceiveWait(outer.Token);
        wait.Arm(null);
        Task pending = Task.Delay(Timeout.Infinite, wait.Token);
        wait.Arm(TimeSpan.FromMinutes(5));
        outer.Cancel();
        Task finished = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.AreSame(pending, finished);
        Assert.IsTrue(pending.IsCanceled);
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
