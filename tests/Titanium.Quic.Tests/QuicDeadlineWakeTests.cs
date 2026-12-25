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
