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
    public void AnOverdueDeadlinePublishedAgainDoesNotPushTheTimerBack()
    {
        // An overdue deadline is armed for the retry floor. Every packet may publish it again before that time comes.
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
                Assert.AreEqual(armed, again);
                return;
            }
        }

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
    [Timeout(7000)]
    public async Task ConcurrentPublishesWhileTheTimerFiresServeEveryDeadlinePromptly()
    {
        const int publishers = 8;
        var gate = new object();
        long[] deadlines = new long[publishers];
        bool[] served = new bool[publishers];
        Array.Fill(deadlines, long.MaxValue);
        long latest = 0;
        int servedCount = 0;

        long Earliest()
        {
            lock (gate)
            {
                long earliest = long.MaxValue;
                for (int i = 0; i < deadlines.Length; i++)
                {
                    if (deadlines[i] < earliest)
                    {
                        earliest = deadlines[i];
                    }
                }

                return earliest;
            }
        }

        using var wake = new QuicDeadlineWake(Earliest, now =>
        {
            lock (gate)
            {
                for (int i = 0; i < deadlines.Length; i++)
                {
                    long due = deadlines[i];
                    if (due != long.MaxValue && due <= now.UtcTicks)
                    {
                        deadlines[i] = long.MaxValue;
                        served[i] = true;
                        servedCount++;
                        long late = now.UtcTicks - due;
                        if (late > latest)
                        {
                            latest = late;
                        }
                    }
                }
            }
        });

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tasks = new Task[publishers];
        for (int i = 0; i < publishers; i++)
        {
            int slot = i;
            tasks[i] = Task.Run(async () =>
            {
                var random = new Random(slot * 31 + 7);
                while (!stop.IsCancellationRequested)
                {
                    long due = TimeProvider.System.GetUtcNow().UtcTicks + TimeSpan.FromMilliseconds(random.Next(10, 40)).Ticks;
                    long earliestBefore;
                    lock (gate)
                    {
                        earliestBefore = long.MaxValue;
                        for (int j = 0; j < deadlines.Length; j++)
                        {
                            if (deadlines[j] < earliestBefore)
                            {
                                earliestBefore = deadlines[j];
                            }
                        }

                        deadlines[slot] = due;
                        served[slot] = false;
                    }

                    if (due < earliestBefore)
                    {
                        wake.Note(due);
                    }

                    while (!Volatile.Read(ref served[slot]))
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        await Task.Delay(1, timeout.Token);
                    }
                }
            });
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            Assert.Fail("a deadline was not served within the five second limit");
        }

        Assert.IsTrue(servedCount > 50, "the stress run served too few deadlines: " + servedCount);
        Assert.IsTrue(latest <= TimeSpan.TicksPerMillisecond * 100, "a deadline was served " + TimeSpan.FromTicks(latest).TotalMilliseconds + " ms late");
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
