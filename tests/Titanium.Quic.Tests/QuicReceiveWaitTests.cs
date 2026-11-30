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
