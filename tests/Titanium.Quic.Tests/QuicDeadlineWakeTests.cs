using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicDeadlineWakeTests
{
    [TestMethod]
    public void ALaterDeadlineLeavesTheArmedTimeAlone()
    {
        long earliest = DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks;
        using var wake = new QuicDeadlineWake(() => earliest, _ => { });
        wake.Note(earliest);
        long armed = wake.ArmedForTicks;
        wake.Note(earliest + TimeSpan.FromSeconds(5).Ticks);
        Assert.AreEqual(armed, wake.ArmedForTicks);
        wake.Note(0);
        Assert.AreEqual(armed, wake.ArmedForTicks);
    }

    [TestMethod]
    public void AFarDeadlineIsClampedToTheTimerDueTimeLimit()
    {
        long far = DateTimeOffset.MaxValue.UtcTicks;
        using var wake = new QuicDeadlineWake(() => far, _ => { });
        wake.Note(far);
        long now = DateTimeOffset.UtcNow.UtcTicks;
        long limit = TimeSpan.FromMilliseconds(uint.MaxValue - 1).Ticks;
        Assert.IsTrue(wake.ArmedForTicks > now, "the far deadline armed the timer in the past");
        Assert.IsTrue(wake.ArmedForTicks <= now + limit + TimeSpan.FromSeconds(1).Ticks, "the timer was armed beyond its due-time limit");
    }

    [TestMethod]
    public async Task AnEarlierDeadlineMovesTheTimerAndADueFireRunsTheTimeoutPass()
    {
        long earliest = DateTimeOffset.UtcNow.AddSeconds(5).UtcTicks;
        int fires = 0;
        using var wake = new QuicDeadlineWake(() => earliest, _ =>
        {
            Interlocked.Increment(ref fires);
            earliest = long.MaxValue;
        });
        wake.Note(earliest);
        long later = wake.ArmedForTicks;
        earliest = DateTimeOffset.UtcNow.AddMilliseconds(30).UtcTicks;
        wake.Note(earliest);
        Assert.IsTrue(wake.ArmedForTicks < later);

        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref fires) == 0 && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(1, fires);
        Assert.AreEqual(long.MaxValue, wake.ArmedForTicks);
    }

    [TestMethod]
    public async Task AFireRearmsWhenTheEarliestDeadlineIsStillAhead()
    {
        long earliest = DateTimeOffset.UtcNow.AddMilliseconds(20).UtcTicks;
        int fires = 0;
        using var wake = new QuicDeadlineWake(() => earliest, _ => Interlocked.Increment(ref fires));
        wake.Note(earliest);
        // Move the deadline before the first arm can fire. A sleep here raced the 20 ms timer on a loaded runner.
        earliest = DateTimeOffset.UtcNow.AddSeconds(3).UtcTicks;
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(2);
        long later = DateTimeOffset.UtcNow.AddSeconds(1).UtcTicks;
        while (wake.ArmedForTicks < later && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(0, fires);
        Assert.IsTrue(wake.ArmedForTicks > DateTimeOffset.UtcNow.UtcTicks);
    }

    [TestMethod]
    public async Task AStuckDeadlineRetriesInsteadOfSpinning()
    {
        long earliest = DateTimeOffset.UtcNow.AddMilliseconds(15).UtcTicks;
        int fires = 0;
        using var wake = new QuicDeadlineWake(() => earliest, _ => Interlocked.Increment(ref fires));
        wake.Note(earliest);
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref fires) < 2 && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(fires >= 2, "a deadline that stays due must retry");
        Assert.IsTrue(fires < 200, "the retry floor must keep a stuck deadline from spinning");
    }

    [TestMethod]
    public void AnOverdueDeadlinePublishedAgainDoesNotPushTheTimerBack()
    {
        // An overdue deadline is armed for the retry floor. Every packet may publish it again before that time comes.
        // The timer may fire a little early, between the two publishes. One attempt cannot tell that from a push back, but a
        // push back shows in every attempt.
        int moved = 0;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int reads = 0;
            using var wake = new QuicDeadlineWake(
                () =>
                {
                    Interlocked.Increment(ref reads);
                    return long.MaxValue;
                },
                _ => { });
            long overdue = DateTimeOffset.UtcNow.UtcTicks - TimeSpan.FromMilliseconds(5).Ticks;
            wake.Note(overdue);
            long armed = wake.ArmedForTicks;
            long start = DateTimeOffset.UtcNow.UtcTicks;
            while (DateTimeOffset.UtcNow.UtcTicks - start < TimeSpan.TicksPerMillisecond / 10)
            {
                Thread.SpinWait(10);
            }

            wake.Note(overdue);
            long again = wake.ArmedForTicks;
            if (DateTimeOffset.UtcNow.UtcTicks < armed && Volatile.Read(ref reads) == 0)
            {
                if (again == armed)
                {
                    return;
                }

                moved++;
            }
        }

        Assert.AreEqual(0, moved, "every publish moved the timer");

        Assert.Inconclusive("the timer fired before the second publish in every attempt");
    }

    [TestMethod]
    public async Task AFailedFirstDeadlineStillServesTheSecond()
    {
        long earliest = DateTimeOffset.UtcNow.AddMilliseconds(20).UtcTicks;
        int fires = 0;
        using var wake = new QuicDeadlineWake(() => earliest, _ =>
        {
            int n = Interlocked.Increment(ref fires);
            if (n == 1)
            {
                earliest = DateTimeOffset.UtcNow.AddMilliseconds(25).UtcTicks;
                throw new InvalidOperationException("injected timeout fault");
            }

            earliest = long.MaxValue;
        });
        wake.Note(earliest);
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref fires) < 2 && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(2, fires);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task AnEarliestDeadlineFaultOnRearmRetriesAndServesTheDeadline()
    {
        long due = DateTimeOffset.UtcNow.AddMilliseconds(40).UtcTicks;
        int earliestCalls = 0;
        int fires = 0;
        using var wake = new QuicDeadlineWake(
            () =>
            {
                int call = Interlocked.Increment(ref earliestCalls);
                if (call == 2)
                {
                    throw new InvalidOperationException("injected earliest deadline fault");
                }

                return Volatile.Read(ref fires) >= 2 ? long.MaxValue : due;
            },
            _ => Interlocked.Increment(ref fires));
        wake.Note(due);

        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref fires) < 2 && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(2, fires, "the retry must serve the deadline after the earliest-deadline read threw once");
        Assert.AreEqual(long.MaxValue, wake.ArmedForTicks);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task DisposingWhileTheCallbackRunsStopsTheWake()
    {
        long due = DateTimeOffset.UtcNow.AddMilliseconds(20).UtcTicks;
        int fires = 0;
        QuicDeadlineWake? wake = null;
        wake = new QuicDeadlineWake(() => due, _ =>
        {
            Interlocked.Increment(ref fires);
            wake!.Dispose();
        });
        try
        {
            wake.Note(due);
            DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref fires) == 0 && DateTimeOffset.UtcNow < limit)
            {
                await Task.Delay(10);
            }

            Assert.AreEqual(1, fires);
            Assert.AreEqual(long.MaxValue, wake.ArmedForTicks, "dispose during the callback must not arm again");
            DateTimeOffset window = DateTimeOffset.UtcNow.AddMilliseconds(200);
            while (DateTimeOffset.UtcNow < window)
            {
                await Task.Yield();
            }

            Assert.AreEqual(1, fires, "no callback after dispose");
        }
        finally
        {
            wake.Dispose();
        }
    }

    [TestMethod]
    public async Task DisposeStopsAPendingFire()
    {
        long earliest = DateTimeOffset.UtcNow.AddMilliseconds(40).UtcTicks;
        int fires = 0;
        var wake = new QuicDeadlineWake(() => earliest, _ => Interlocked.Increment(ref fires));
        wake.Note(earliest);
        wake.Dispose();
        wake.Dispose();
        wake.Note(earliest);
        await Task.Delay(80);
        Assert.AreEqual(0, fires);
    }
}
