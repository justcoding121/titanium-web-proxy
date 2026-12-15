using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The condition a drain parks on between two batches of a burst. These cover the handoff that made the previous
/// <c>Thread.SpinWait</c> loop unnecessary: a post that lands before the waiter checks, a post that lands while it is parked,
/// a budget that expires with no post, and a close that releases the wait.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicDatagramSignalTests
{
    private static long Milliseconds(int milliseconds) => Math.Max(1, Stopwatch.Frequency * milliseconds / 1000);

    [TestMethod]
    public void APostRecordedBeforeTheWaitEndsItImmediately()
    {
        var signal = new QuicDatagramSignal();
        signal.Set();
        Assert.IsTrue(signal.Pending, "a post is recorded until a drain takes it");

        var stopwatch = Stopwatch.StartNew();
        Assert.IsTrue(signal.WaitOne(Milliseconds(500)));
        stopwatch.Stop();

        Assert.IsTrue(stopwatch.ElapsedMilliseconds < 250, "a recorded post costs no window");
        signal.Take();
        Assert.IsFalse(signal.Pending, "taking a post clears it, so the next wait cannot return on it");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APostThatArrivesWhileTheDrainIsParkedWakesItAtOnce()
    {
        var signal = new QuicDatagramSignal();
        var parked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool woke = false;
        var worker = new Thread(() =>
        {
            parked.SetResult(true);
            woke = signal.WaitOne(Milliseconds(5000));
        })
        {
            IsBackground = true,
            Name = "quic-datagram-signal-test",
        };

        worker.Start();
        await parked.Task;

        // The drain only returns when its budget ends, so a signal that never arrived would take the whole five seconds. The
        // bound here is a quarter of it, which a parked-thread wakeup beats by orders of magnitude.
        var stopwatch = Stopwatch.StartNew();
        signal.Set();
        Assert.IsTrue(worker.Join(TimeSpan.FromSeconds(2)), "the parked drain did not wake on a post");
        stopwatch.Stop();

        Assert.IsTrue(woke, "the wait reports the post it woke for");
        Assert.IsTrue(stopwatch.ElapsedMilliseconds < 1250, "a post wakes a parked drain without waiting out the budget");
        Assert.IsFalse(signal.Parked, "the drain is no longer parked once it has woken");
    }

    [TestMethod]
    public void ABudgetWithNoPostReturnsAndLeavesNoParkedDrain()
    {
        var signal = new QuicDatagramSignal();
        var stopwatch = Stopwatch.StartNew();
        Assert.IsFalse(signal.WaitOne(Milliseconds(20)), "an idle socket ends the wait on its budget");
        stopwatch.Stop();

        Assert.IsTrue(stopwatch.ElapsedMilliseconds >= 10, "the wait covered its budget rather than returning at once");
        Assert.IsTrue(stopwatch.ElapsedMilliseconds < 2000, "the wait did not run far past its budget");
        Assert.IsFalse(signal.Parked);
        Assert.IsFalse(signal.Pending);
    }

    [TestMethod]
    public void ACloseReleasesAParkedDrain()
    {
        var signal = new QuicDatagramSignal();
        bool woke = true;
        var worker = new Thread(() => woke = signal.WaitOne(Milliseconds(5000)))
        {
            IsBackground = true,
            Name = "quic-datagram-signal-close-test",
        };

        worker.Start();
        SpinWait.SpinUntil(() => signal.Parked, TimeSpan.FromSeconds(5));
        Assert.IsTrue(signal.Parked, "the drain parked for its window");

        signal.Close();
        Assert.IsTrue(worker.Join(TimeSpan.FromSeconds(2)), "a closed signal releases its parked drain");
        Assert.IsFalse(woke, "a closed signal reports no post");
    }

    [TestMethod]
    public void ACloseBeforeTheWaitRefusesItOutright()
    {
        var signal = new QuicDatagramSignal();
        signal.Close();

        var stopwatch = Stopwatch.StartNew();
        Assert.IsFalse(signal.WaitOne(Milliseconds(2000)));
        stopwatch.Stop();

        Assert.IsTrue(stopwatch.ElapsedMilliseconds < 1000, "a closed signal does not park at all");
        Assert.IsFalse(signal.Parked);
    }

    [TestMethod]
    public void ConsumingAPostTwiceIsNotPossible()
    {
        var signal = new QuicDatagramSignal();
        signal.Set();
        signal.Take();
        signal.Take();
        Assert.IsFalse(signal.Pending);

        // A second post after a take is a new post, which is what keeps a burst's second datagram from being swallowed by the
        // record its first one left behind.
        signal.Set();
        Assert.IsTrue(signal.Pending);
    }

    [TestMethod]
    public void ABudgetOfNoTicksDoesNotPark()
    {
        var signal = new QuicDatagramSignal();
        Assert.IsFalse(signal.WaitOne(0), "a zero budget returns without parking");
        Assert.IsFalse(signal.Parked);
    }

    [TestMethod]
    public void ManyPostsAndTakesKeepTheRecordInStep()
    {
        var signal = new QuicDatagramSignal();
        for (int i = 0; i < 64; i++)
        {
            signal.Set();
            Assert.IsTrue(signal.WaitOne(Milliseconds(500)), "post " + i + " was lost");
            signal.Take();
            Assert.IsFalse(signal.Pending);
            Assert.IsFalse(signal.WaitOne(0), "post " + i + " was not cleared");
        }
    }
}
