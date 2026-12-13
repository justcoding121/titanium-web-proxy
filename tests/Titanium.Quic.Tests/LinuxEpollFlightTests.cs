using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class LinuxEpollFlightTests
{
    [TestMethod]
    public void AlreadyArmedSkipsTheRearm()
    {
        Assert.IsTrue(LinuxEpollEngine.IoFlight.IsAlreadyArmed(1));
        Assert.IsFalse(LinuxEpollEngine.IoFlight.IsAlreadyArmed(0));
    }

    [TestMethod]
    public void EnterAndExitLeaveTheIdleEventAlone()
    {
        int disposed = 0;
        int inFlight = 0;
        using var idle = new ManualResetEventSlim(false);
        Assert.IsTrue(LinuxEpollEngine.IoFlight.Enter(ref disposed, ref inFlight, idle));
        Assert.AreEqual(1, inFlight);
        LinuxEpollEngine.IoFlight.Exit(ref disposed, ref inFlight, idle);
        Assert.AreEqual(0, inFlight);
        Assert.IsFalse(idle.IsSet);

        disposed = 1;
        Assert.IsFalse(LinuxEpollEngine.IoFlight.Enter(ref disposed, ref inFlight, idle));
        Assert.AreEqual(0, inFlight);
        Assert.IsFalse(idle.IsSet);
    }

    [TestMethod]
    public void KeepDropsAnEntryThatLostTheDisposeRace()
    {
        int disposed = 1;
        int inFlight = 1;
        using var idle = new ManualResetEventSlim(false);
        Assert.IsFalse(LinuxEpollEngine.IoFlight.Keep(ref disposed, ref inFlight, idle));
        Assert.AreEqual(0, inFlight);
        Assert.IsTrue(idle.IsSet);

        inFlight = 1;
        disposed = 0;
        idle.Reset();
        Assert.IsTrue(LinuxEpollEngine.IoFlight.Keep(ref disposed, ref inFlight, idle));
        Assert.AreEqual(1, inFlight);
        Assert.IsFalse(idle.IsSet);
        LinuxEpollEngine.IoFlight.Exit(ref disposed, ref inFlight, idle);
    }

    [TestMethod]
    public void DrainReturnsImmediatelyWhenNothingIsInFlight()
    {
        int inFlight = 0;
        using var idle = new ManualResetEventSlim(true);
        LinuxEpollEngine.IoFlight.Drain(ref inFlight, idle);
        Assert.AreEqual(0, inFlight);
    }

    [TestMethod]
    [Timeout(15000)]
    public void DisposeDrainWakesWhenTheLastCallExits()
    {
        int disposed = 0;
        int inFlight = 0;
        using var idle = new ManualResetEventSlim(false);
        Assert.IsTrue(LinuxEpollEngine.IoFlight.Enter(ref disposed, ref inFlight, idle));
        Volatile.Write(ref disposed, 1);
        Task waiter = Task.Run(() => LinuxEpollEngine.IoFlight.Drain(ref inFlight, idle));
        Assert.IsFalse(waiter.Wait(40));
        LinuxEpollEngine.IoFlight.Exit(ref disposed, ref inFlight, idle);
        Assert.IsTrue(waiter.Wait(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(0, inFlight);
    }

    [TestMethod]
    [Timeout(15000)]
    public void ConcurrentEnterExitAndDisposeLeaveNoInFlightCall()
    {
        int disposed = 0;
        int inFlight = 0;
        using var idle = new ManualResetEventSlim(false);
        using var start = new Barrier(5);
        var workers = new Task[4];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(() =>
            {
                start.SignalAndWait();
                for (int n = 0; n < 20000; n++)
                {
                    if (LinuxEpollEngine.IoFlight.Enter(ref disposed, ref inFlight, idle))
                    {
                        LinuxEpollEngine.IoFlight.Exit(ref disposed, ref inFlight, idle);
                    }
                }
            });
        }

        start.SignalAndWait();
        Thread.SpinWait(10_000);
        Volatile.Write(ref disposed, 1);
        LinuxEpollEngine.IoFlight.Drain(ref inFlight, idle);
        Task.WaitAll(workers);
        Assert.AreEqual(0, Volatile.Read(ref inFlight));
        LinuxEpollEngine.IoFlight.Drain(ref inFlight, idle);
    }
}
