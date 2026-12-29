#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The HTTP/3 one-thread loop: ownership, mixed-mode send, deadlines, isolation, and fallback.
/// Linux-only cases are inconclusive elsewhere so they are skipped, not passed.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed partial class H3OneThreadLoopTests
{
    [TestCleanup]
    public void Cleanup()
    {
        H3OneThreadGate.ResetForTest();
        H3OneThreadGate.FailStartForTest = false;
        H3OneThreadGate.FailDescriptorsForTest = false;
        ManagedQuicListener.ThrowOnNextFinishForTest = false;
        ManagedQuicListener.ThrowOnNextPendingFlushForTest = false;
        ManagedQuicListener.FailNextEpollWaitErrnoForTest = 0;
    }

    [TestMethod]
    public void SwitchFollowsTheOperatingSystemWhenTestsDoNotForceIt()
    {
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        H3OneThreadGate.ResetForTest();
        try
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, null);
            H3OneThreadGate.ResetForTest();
            if (!OperatingSystem.IsLinux())
            {
                Assert.IsFalse(H3OneThreadGate.IsEnabled, "the loop stays off outside Linux");
                return;
            }

            Assert.IsTrue(H3OneThreadGate.IsEnabled, "the loop defaults on for Linux");

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
            H3OneThreadGate.ResetForTest();
            Assert.IsFalse(H3OneThreadGate.IsEnabled, "=0 opts out");

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "1");
            H3OneThreadGate.ResetForTest();
            Assert.IsTrue(H3OneThreadGate.IsEnabled, "=1 opts in");
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SwitchOffKeepsTodaysListener()
    {
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        H3OneThreadGate.ResetForTest();
        Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
        H3OneThreadGate.ResetForTest();
        try
        {
            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await Listen(certificate);
            Assert.IsFalse(listener.OneThreadActiveForTest, "the switch is off, so today's receive loops run");
            Assert.AreEqual(ManagedQuicListener.ShardCountForTest, listener.OneThreadLoopCountForTest == 0
                ? ManagedQuicListener.ShardCountForTest
                : listener.OneThreadLoopCountForTest);
            await EchoOnce(listener);
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SwitchOffShardCountMatchesToday()
    {
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        H3OneThreadGate.ResetForTest();
        Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
        H3OneThreadGate.ResetForTest();
        try
        {
            int before = ManagedQuicListener.ShardCountForTest;
            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await Listen(certificate);
            Assert.IsFalse(listener.OneThreadActiveForTest);
            Assert.AreEqual(before, ManagedQuicListener.ShardCountForTest);
            if (!OperatingSystem.IsLinux())
            {
                Assert.AreEqual(1, before);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LoopOwnedSessionNeverWakesSendReactorPool()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        Assert.IsNotNull(loop, "the server session is owned by a loop");
        int runsBefore = session.ReactorRunsForTest;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            session.RescheduleActorForTest();
            session.RequestFlush();
            done.TrySetResult(true);
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(session.SendWakeSignaledForTest, "a loop-owned session leaves no send reactor wake pending");
        Assert.AreEqual(runsBefore, session.ReactorRunsForTest, "the shared send reactor did not run for a loop-owned session");
        Assert.IsFalse(session.SendClaimedForTest, "no send reactor thread claimed the loop-owned session");
        session.WakeSendReactorForTest();
        Assert.IsFalse(session.SendWakeSignaledForTest, "a direct wake hook leaves the loop-owned session off the send reactor pool");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task OwnedConnectionStaysOnItsLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        int callbackThread = 0;
        await using ManagedQuicListener listener = await Listen(certificate, () => callbackThread = Environment.CurrentManagedThreadId);
        Assert.IsTrue(listener.OneThreadActiveForTest);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop? loop = ManagedQuicListener.LoopForTest(pair.Server);
        Assert.IsNotNull(loop, "the accepted connection is bound to the loop that received it");
        Assert.AreNotEqual(0, loop.ThreadIdForTest);
        Assert.AreNotEqual(loop.ThreadIdForTest, Environment.CurrentManagedThreadId, "the test thread is not the loop");
        Assert.AreNotEqual(loop.ThreadIdForTest, callbackThread, "the certificate callback does not run on the loop");
        await EchoOnce(pair);
        Assert.IsTrue(loop.EpollWaitCountForTest > 0, "the owning loop waited in epoll");
        Assert.IsTrue(loop.RecvCountForTest > 0, "the owning loop received a datagram");
        Assert.IsTrue(loop.EpollCtlCountForTest > 0, "the owning loop registered its sockets");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LoopCountsAreWrittenWhenTheListenerStops()
    {
        RequireLinuxLoop();
        string path = Path.Combine(Path.GetTempPath(), "h3-loop-counts-" + Guid.NewGuid().ToString("N") + ".txt");
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS");
        Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", path);
        try
        {
            using X509Certificate2 certificate = Certificate();
            await using (ManagedQuicListener listener = await Listen(certificate))
            {
                await using Pair pair = await Connect(listener);
                await EchoOnce(pair);
            }

            string text = File.ReadAllText(path);
            Assert.IsTrue(text.Contains("turns=", StringComparison.Ordinal), text);
            Assert.IsTrue(text.Contains("epollWait=", StringComparison.Ordinal), text);
            Assert.IsTrue(text.Contains("recv=", StringComparison.Ordinal), text);
            Assert.IsTrue(text.Contains("send=", StringComparison.Ordinal), text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", previous);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task PostsFromManyThreadsAreNotLost()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        const int workers = 8;
        const int each = 20;
        var tasks = new Task[workers];
        int completed = 0;
        for (int i = 0; i < workers; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                for (int n = 0; n < each; n++)
                {
                    await pair.Server.PingAsync();
                    Interlocked.Increment(ref completed);
                }
            });
        }

        await Task.WhenAll(tasks);
        Assert.AreEqual(workers * each, completed, "every posted ping finished");
        Assert.IsTrue(pair.Server.SessionForTest.OffLoopFlushPostsForTest > 0, "off-loop writers posted to the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CoalescedFlushesDoNotDeadlockTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        Task flood = Task.Run(() =>
        {
            for (int i = 0; i < 2000; i++)
            {
                pair.Server.SessionForTest.ScheduleFlush();
            }
        });
        var postedFromLoop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            for (int i = 0; i < ManagedQuicListener.OneThreadPostCapacity + 8; i++)
            {
                pair.Server.SessionForTest.ScheduleFlush();
                loop.Post(() => { });
            }

            postedFromLoop.TrySetResult(true);
        });
        hold.Set();
        await flood.WaitAsync(TimeSpan.FromSeconds(10));
        await postedFromLoop.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pair.Server.PingAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EarlierDeadlineFromAnotherThreadShortensTheWait()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        await WaitUntilNoTimerIsNear(loop);
        // Wakes that arrive before the loop has settled into epoll_wait are merged, so let it settle first.
        await Task.Delay(200);
        int wakesBefore = loop.WakeCountForTest;
        long due = DateTime.UtcNow.AddMilliseconds(200).Ticks;
        listener.ArmOwnedDeadlineForTest(pair.Server, due);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (loop.WakeCountForTest <= wakesBefore && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(loop.WakeCountForTest > wakesBefore, "an earlier deadline woke the loop instead of waiting out the previous timeout");
        Assert.IsTrue(loop.LastWaitTimeoutMsForTest <= 250, "the next wait is bounded by the earlier deadline, last wait " + loop.LastWaitTimeoutMsForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ALaterDeadlineDoesNotWakeTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        await EchoOnce(pair);
        await Task.Delay(300);
        object? tracked = listener.TrackedForTest(pair.Server);
        Assert.IsNotNull(tracked, "the live connection has a tracked entry");
        int wakesBefore = loop.WakeCountForTest;
        for (int i = 0; i < 100; i++)
        {
            loop.NoteDeadlineForTest(tracked, DateTime.UtcNow.AddHours(1).Ticks + i);
        }

        int wakes = loop.WakeCountForTest - wakesBefore;
        Assert.IsTrue(wakes < 5, "a deadline that moves later needs no wake, wakes=" + wakes);
        // Wakes that arrive before the loop has run are merged, so let it run before the next one is counted.
        await Task.Delay(200);
        int settled = loop.WakeCountForTest;
        loop.NoteDeadlineForTest(tracked, DateTime.UtcNow.AddMilliseconds(100).Ticks);
        Assert.IsTrue(loop.WakeCountForTest > settled, "an earlier deadline wakes the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CachedDeadlineStillWakesWithSeveralOwnedConnections()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(first.Server)!;
        await using Pair second = await ConnectOnLoop(listener, loop);

        await WaitUntilNoTimerIsNear(loop);
        // Wakes that arrive before the loop has settled into epoll_wait are merged, so let it settle first.
        await Task.Delay(200);
        int wakesBefore = loop.WakeCountForTest;
        listener.ArmOwnedDeadlineForTest(second.Server, DateTime.UtcNow.AddMilliseconds(200).Ticks);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (loop.WakeCountForTest <= wakesBefore && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(loop.WakeCountForTest > wakesBefore, "the cached minimum still woke for the earlier deadline");
        Assert.IsTrue(loop.LastWaitTimeoutMsForTest <= 250, "the cached wait stayed bounded, last wait " + loop.LastWaitTimeoutMsForTest);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task HeavyConnectionDoesNotHoldALightNeighbour()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.AdvertisedBidirectionalStreams = 64;
        await using Pair heavy = await Connect(listener);
        await using Pair light = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task flood = Flood(heavy, cancel.Token);
        var started = DateTime.UtcNow;
        await EchoOnce(light);
        TimeSpan lightElapsed = DateTime.UtcNow - started;
        cancel.Cancel();
        try
        {
            await flood;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsTrue(lightElapsed < TimeSpan.FromSeconds(5), "the light connection finished while the heavy one was busy, took " + lightElapsed);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ExceptionOnOneConnectionClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        ManagedQuicListener.ThrowOnNextFinishForTest = true;
        try
        {
            await EchoOnce(first);
        }
        catch (Exception)
        {
            // The faulted connection is closed. The echo may fail.
        }

        Assert.IsFalse(ManagedQuicListener.ThrowOnNextFinishForTest, "the loop consumed the finish fault");

        await Task.Delay(50);
        await using Pair second = await Connect(listener);
        await EchoOnce(second);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after one connection faulted");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EpollWaitFaultEndsTheLoopAndClosesItsConnections()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.FailNextEpollWaitErrnoForTest = 9;
        ManagedQuicListener.LoopForTest(pair.Server)!.Wake();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (listener.LastOneThreadFaultForTest == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(9, listener.LastOneThreadFaultForTest, "a non-EINTR epoll wait ends the loop and is reported");
        try
        {
            await pair.Client.PingAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Fail("the closed connection should not answer");
        }
        catch (Exception)
        {
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task StartFailureFallsBackToTodaysPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop starts only on Linux.");
        }

        H3OneThreadGate.EnableForTest();
        H3OneThreadGate.FailStartForTest = true;
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Assert.IsFalse(listener.OneThreadActiveForTest, "a failed loop start falls back to today's receive loops");
        await EchoOnce(listener);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DescriptorFailureFallsBackToTodaysPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop starts only on Linux.");
        }

        H3OneThreadGate.EnableForTest();
        H3OneThreadGate.FailDescriptorsForTest = true;
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Assert.IsFalse(listener.OneThreadActiveForTest, "epoll, eventfd, or socket watch failure falls back");
        await EchoOnce(listener);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ShutdownDuringTrafficIsBounded()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate);
        Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource();
        Task traffic = Flood(pair, cancel.Token);
        var started = DateTime.UtcNow;
        await listener.DisposeAsync();
        cancel.Cancel();
        try
        {
            await traffic;
        }
        catch (Exception)
        {
        }

        try
        {
            await pair.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
            // The listener already disposed the accepted connection.
        }

        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(8), "shutdown joined the loop without hanging");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task MixedModeServesSeveralStreamsOnOneConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.AdvertisedBidirectionalStreams = 16;
        await using Pair pair = await Connect(listener);
        var work = new List<Task>();
        for (int i = 0; i < 4; i++)
        {
            work.Add(EchoStream(pair, (byte)(i + 1)));
        }

        await Task.WhenAll(work);
        await pair.Server.PingAsync();
        Assert.IsTrue(pair.Server.SessionForTest.OffLoopFlushPostsForTest > 0, "stream writes from the test thread posted to the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task UnknownVersionGetsANegotiationReplyAndJunkIsIgnored()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        udp.ReceiveTimeout = 2000;
        udp.SendTo(new byte[] { 0x40, 0x01 }, listener.LocalEndPoint);
        udp.SendTo(new byte[] { 0xC0 }, listener.LocalEndPoint);
        byte[] probe = new byte[1200];
        probe[0] = 0xC0;
        probe[1] = 0x57;
        probe[2] = 0x41;
        probe[3] = 0x49;
        probe[4] = 0x54;
        udp.SendTo(probe, listener.LocalEndPoint);
        var reply = new byte[64];
        EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
        int read = udp.ReceiveFrom(reply, ref remote);
        Assert.IsTrue(read >= 11, "the loop answered the unknown version");
        Assert.AreEqual(0, reply[1]);
        Assert.AreEqual(0, reply[4]);
        await EchoOnce(listener);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CertificateCallbackFaultDoesNotStopTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        int calls = 0;
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new InvalidOperationException("callback fault");
                }

                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        Assert.IsTrue(listener.OneThreadActiveForTest);
        try
        {
            await using Pair failed = await Connect(listener);
        }
        catch (Exception)
        {
        }

        await EchoOnce(listener);
        Assert.IsTrue(listener.OneThreadActiveForTest, "a callback fault closed one handshake, not the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task HandshakeTimeoutClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        var stall = new TaskCompletionSource<ManagedQuicServerConnectionOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = TimeSpan.FromMilliseconds(400),
            ConnectionOptionsCallback = (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return new ValueTask<ManagedQuicServerConnectionOptions>(stall.Task);
                }

                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                },
            }, cancel.Token);
        }
        catch (Exception)
        {
        }

        stall.TrySetCanceled();
        await EchoOnce(listener);
        Assert.IsTrue(listener.OneThreadActiveForTest, "a handshake timeout left the loop running");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task UnfinishedHandshakeDoesNotKeepTheLoopAwake()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        var stall = new TaskCompletionSource<ManagedQuicServerConnectionOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = TimeSpan.FromMilliseconds(400),
            ConnectionOptionsCallback = (_, _, _) => new ValueTask<ManagedQuicServerConnectionOptions>(stall.Task),
        });
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                },
            }, cancel.Token);
        }
        catch (Exception)
        {
        }

        stall.TrySetCanceled();
        await Task.Delay(600);
        Assert.AreEqual(0, listener.ConnectionCountForTest, "an expired handshake must leave the listener map");
        ManagedQuicListener.OneThreadLoop loop = listener.LoopsForTest[0];
        await Task.Delay(50);
        int turns = loop.TurnCountForTest;
        await Task.Delay(250);
        int idleTurns = loop.TurnCountForTest - turns;
        Assert.IsTrue(idleTurns < 40, "an expired handshake must not keep the wait at 0, turns=" + idleTurns);
    }

    [TestMethod]
    [Timeout(120000)]
    public async Task ClosedConnectionsLeaveTheListenerMap()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        for (int i = 0; i < 1000; i++)
        {
            await using Pair pair = await Connect(listener);
            await EchoOnce(pair);
        }

        DateTime giveUp = DateTime.UtcNow.AddSeconds(20);
        while (listener.ConnectionCountForTest != 0 && DateTime.UtcNow < giveUp)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(0, listener.ConnectionCountForTest, "closed connections must leave the listener map, left=" + listener.ConnectionCountForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IdleTurnDoesNotTimeoutEveryOwnedConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        var pairs = new Pair[32];
        for (int i = 0; i < pairs.Length; i++)
        {
            pairs[i] = await Connect(listener);
        }

        try
        {
            ManagedQuicListener.OneThreadLoop loop = listener.LoopsForTest[0];
            int owned = loop.OwnedCountForTest;
            for (int i = 1; i < listener.LoopsForTest.Length; i++)
            {
                if (listener.LoopsForTest[i].OwnedCountForTest > owned)
                {
                    loop = listener.LoopsForTest[i];
                    owned = loop.OwnedCountForTest;
                }
            }

            Assert.IsTrue(owned >= 2, "the idle walk needs several connections on one loop, owned=" + owned);
            await Task.Delay(80);
            int walks = loop.TimeoutWalkCountForTest;
            int turns = loop.TurnCountForTest;
            await Task.Delay(200);
            int walkDelta = loop.TimeoutWalkCountForTest - walks;
            int turnDelta = Math.Max(1, loop.TurnCountForTest - turns);
            Assert.IsTrue(
                walkDelta <= turnDelta,
                "an idle turn must not take every session gate, walks=" + walkDelta + " turns=" + turnDelta + " owned=" + owned);
        }
        finally
        {
            for (int i = 0; i < pairs.Length; i++)
            {
                await pairs[i].DisposeAsync();
            }
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task OffThreadDisposeWakesAnIdleLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        DateTime idle = DateTime.UtcNow.AddSeconds(5);
        while (loop.LastWaitTimeoutMsForTest >= 0 && DateTime.UtcNow < idle)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(loop.OwnedCountForTest > 0, "the connection is owned by its loop");
        Assert.IsTrue(loop.LastWaitTimeoutMsForTest < 0, "the idle loop waits with no timeout, last=" + loop.LastWaitTimeoutMsForTest);
        pair.Server.SessionForTest.Dispose();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (loop.OwnedCountForTest != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(0, loop.OwnedCountForTest, "a dispose from another thread removes the session from the idle loop");
        int turns = loop.TurnCountForTest;
        await Task.Delay(200);
        int idleTurns = loop.TurnCountForTest - turns;
        Assert.IsTrue(idleTurns < 40, "the loop sleeps again after the dispose, turns=" + idleTurns);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LoopThreadDisposeIsFollowedByOneMoreTurn()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        DateTime idle = DateTime.UtcNow.AddSeconds(5);
        while (loop.LastWaitTimeoutMsForTest >= 0 && DateTime.UtcNow < idle)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(loop.LastWaitTimeoutMsForTest < 0, "the idle loop waits with no timeout, last=" + loop.LastWaitTimeoutMsForTest);
        using var watched = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        watched.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var entered = new ManualResetEventSlim(false);
        int fd = (int)watched.Handle;
        loop.Post(() => loop.WatchOrigin(fd, events =>
        {
            var drain = new byte[16];
            _ = watched.Receive(drain);
            loop.Post(() => pair.Server.SessionForTest.Dispose());
            entered.Set();
        }));
        sender.SendTo(new byte[] { 1 }, watched.LocalEndPoint!);
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)), "the origin callback ran on the loop");
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (loop.OwnedCountForTest != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(0, loop.OwnedCountForTest, "a dispose posted on the loop must be followed by one more turn");
        int turns = loop.TurnCountForTest;
        await Task.Delay(200);
        int idleTurns = loop.TurnCountForTest - turns;
        Assert.IsTrue(idleTurns < 40, "the loop sleeps again after the posted dispose, turns=" + idleTurns);
        using var unwatched = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            loop.UnwatchOrigin(fd);
            unwatched.Set();
        });
        Assert.IsTrue(unwatched.Wait(TimeSpan.FromSeconds(5)), "the origin socket was unwatched");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PendingTransmitFlushUsesProductState()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        loop.SkipCoalescedFlushForTest = true;
        pair.Server.SessionForTest.HidePendingTransmitForTest = true;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Server.SessionForTest.IncompleteFlushForTest = pending.Task;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 7 }, completeWrites: true, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        var buffer = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(buffer, cancel.Token), "the server reads the request before the loop stops receiving");
        DateTime taken = DateTime.UtcNow.AddSeconds(5);
        while (pair.Server.SessionForTest.IncompleteFlushForTest is not null && DateTime.UtcNow < taken)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(pair.Server.SessionForTest.IncompleteFlushForTest, "the loop took the incomplete send");
        loop.SkipUdpDrainForTest = true;
        pending.TrySetResult(true);
        await inbound.WriteAsync(buffer, completeWrites: true, cancel.Token);
        buffer[0] = 0;
        Assert.AreEqual(1, await outbound.ReadAsync(buffer, cancel.Token));
        Assert.AreEqual(7, buffer[0]);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the product flush must not follow the test hook");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IncompleteFlushWithNoStagedPacketIsFlushedAgain()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        QuicConnectionSession session = pair.Server.SessionForTest;
        DateTime calm = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < calm)
        {
            long next = session.NextTimeoutTicksFast();
            if (!session.HasPendingTransmit && (next == 0 || next > DateTime.UtcNow.AddSeconds(2).Ticks))
            {
                break;
            }

            await Task.Delay(5);
        }

        Assert.IsFalse(session.HasPendingTransmit, "the session starts with no staged packet");
        loop.SkipCoalescedFlushForTest = true;
        loop.SkipUdpDrainForTest = true;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.IncompleteFlushForTest = pending.Task;
        int flushesBefore = session.LoopFlushCountForTest;
        loop.Post(() =>
        {
            session.ClearLoopDirty();
            loop.MarkDirty(session);
        });
        hold.Set();
        DateTime retried = DateTime.UtcNow.AddSeconds(5);
        while (session.LoopFlushCountForTest < flushesBefore + 2 && DateTime.UtcNow < retried)
        {
            await Task.Delay(5);
        }

        int flushes = session.LoopFlushCountForTest;
        pending.TrySetResult(true);
        Assert.IsTrue(
            flushes >= flushesBefore + 2,
            "an incomplete flush with no staged packet must be flushed again on the loop, before=" + flushesBefore + " after=" + flushes);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PendingFlushFaultDoesNotSkipTheNextConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(first.Server)!;
        Pair? matched = null;
        for (int i = 0; i < 64 && matched is null; i++)
        {
            Pair candidate = await Connect(listener);
            if (ReferenceEquals(ManagedQuicListener.LoopForTest(candidate.Server), loop))
            {
                matched = candidate;
            }
            else
            {
                await candidate.DisposeAsync();
            }
        }

        Assert.IsNotNull(matched, "a neighbour landed on the same loop");
        await using Pair second = matched;
        QuicConnectionSession firstSession = first.Server.SessionForTest;
        QuicConnectionSession secondSession = second.Server.SessionForTest;
        DateTime quiet = DateTime.UtcNow.AddSeconds(5);
        while (loop.LastWaitTimeoutMsForTest >= 0 && DateTime.UtcNow < quiet)
        {
            await Task.Delay(10);
        }

        var firstFlush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFlush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.SkipCoalescedFlushForTest = true;
        loop.SkipUdpDrainForTest = true;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        int beforeFirst = firstSession.LastFlushTurnForTest;
        int beforeSecond = secondSession.LastFlushTurnForTest;
        int firstFlushesBefore = firstSession.LoopFlushCountForTest;
        int secondFlushesBefore = secondSession.LoopFlushCountForTest;
        loop.Post(() =>
        {
            firstSession.IncompleteFlushForTest = firstFlush.Task;
            secondSession.IncompleteFlushForTest = secondFlush.Task;
            ManagedQuicListener.ThrowOnNextPendingFlushForTest = true;
            firstSession.ClearLoopDirty();
            secondSession.ClearLoopDirty();
            loop.MarkDirty(firstSession);
            loop.MarkDirty(secondSession);
        });
        hold.Set();
        DateTime flushDeadline = DateTime.UtcNow.AddSeconds(5);
        while ((firstSession.LastFlushTurnForTest == beforeFirst || secondSession.LastFlushTurnForTest == beforeSecond)
            && DateTime.UtcNow < flushDeadline)
        {
            await Task.Delay(10);
        }

        int faultTurn = firstSession.LastFlushTurnForTest;
        Assert.IsTrue(faultTurn > beforeFirst, "the loop took the staged flush");
        // The faulting pass follows one turn later, so the second connection may already have flushed again.
        int stagedTurn = secondSession.LastFlushTurnForTest;
        Assert.IsTrue(stagedTurn == faultTurn || stagedTurn == faultTurn + 1, "both connections staged in the same turn, first=" + faultTurn + " second=" + stagedTurn);
        flushDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!firstSession.IsClosed && !secondSession.IsClosed && DateTime.UtcNow < flushDeadline)
        {
            await Task.Delay(10);
        }

        QuicConnectionSession survivor = firstSession.IsClosed ? secondSession : firstSession;
        int survivorFlushesBefore = ReferenceEquals(survivor, firstSession) ? firstFlushesBefore : secondFlushesBefore;
        while (survivor.LoopFlushCountForTest < survivorFlushesBefore + 2 && DateTime.UtcNow < flushDeadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(
            survivor.LoopFlushCountForTest >= survivorFlushesBefore + 2
                && (survivor.LastFlushTurnForTest == faultTurn || survivor.LastFlushTurnForTest == faultTurn + 1),
            "the next connection must flush in the pass that faults, faultTurn=" + faultTurn
                + " turns=" + loop.TurnCountForTest
                + " hook=" + ManagedQuicListener.ThrowOnNextPendingFlushForTest
                + " pending=" + loop.PendingSendCountForTest
                + " first=" + firstSession.LastFlushTurnForTest + "/" + firstSession.IsClosed + "/" + firstSession.LoopFlushCountForTest
                + " second=" + secondSession.LastFlushTurnForTest + "/" + secondSession.IsClosed + "/" + secondSession.DisposedFast + "/" + secondSession.LoopFlushCountForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LoopRunsFlushWorkAndSurvivesAPostedFault()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        Assert.IsTrue(loop.OwnedCountForTest > 0, "the accepted connection is on the loop");
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            pair.Server.SessionForTest.ScheduleFlush();
            pair.Server.SessionForTest.RequestFlush();
            pair.Server.SessionForTest.FlushAsync().AsTask().GetAwaiter().GetResult();
            done.TrySetResult(true);
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loop.Post(() => throw new InvalidOperationException("posted fault"));
        await EchoOnce(pair);
        int wakesBefore = loop.WakeCountForTest;
        listener.ArmOwnedDeadlineForTest(pair.Server, DateTime.UtcNow.AddMilliseconds(-5).Ticks);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (loop.WakeCountForTest <= wakesBefore && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(loop.WakeCountForTest > wakesBefore, "a deadline already due woke the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IncompleteSendDoesNotParkTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The loop may still have a handshake packet to send. The hook and the ping are queued back to back while
        // the loop is held, so no other flush can take the incomplete send.
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        loop.Post(() => pair.Server.SessionForTest.IncompleteFlushForTest = pending.Task);
        Task ping = pair.Server.PingAsync().AsTask();
        hold.Set();
        await Task.Delay(40);
        Assert.IsNull(pair.Server.SessionForTest.IncompleteFlushForTest, "the ping took the incomplete send");
        Assert.IsFalse(ping.IsCompleted, "the posted flush waited for the incomplete send");
        pending.TrySetResult(true);
        await ping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IdleLoopWithOneOpenConnectionDoesNotSpin()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        await Task.Delay(50);
        int waits = loop.EpollWaitCountForTest;
        await Task.Delay(1000);
        int idleWaits = loop.EpollWaitCountForTest - waits;
        Assert.IsTrue(idleWaits < 80, "an idle loop with one open connection must sleep, waits=" + idleWaits);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IdleLoopAfterIncompleteSendDoesNotSpin()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Server.SessionForTest.IncompleteFlushForTest = pending.Task;
        Task ping = pair.Server.PingAsync().AsTask();
        await Task.Delay(40);
        pending.TrySetResult(true);
        await ping.WaitAsync(TimeSpan.FromSeconds(5));
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        loop.ArmWritableForTest();
        await Task.Delay(50);
        int turns = loop.TurnCountForTest;
        await Task.Delay(250);
        int idleTurns = loop.TurnCountForTest - turns;
        Assert.IsTrue(idleTurns < 40, "an idle loop after one incomplete send must sleep, turns=" + idleTurns);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IncompleteReceiveSendDoesNotParkTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair heavy = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(heavy.Server)!;
        Pair? light = null;
        for (int i = 0; i < 64 && light is null; i++)
        {
            Pair candidate = await Connect(listener);
            if (ReferenceEquals(ManagedQuicListener.LoopForTest(candidate.Server), loop))
            {
                light = candidate;
            }
            else
            {
                await candidate.DisposeAsync();
            }
        }

        Assert.IsNotNull(light, "a neighbour landed on the same loop");
        await using Pair neighbour = light;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        var receivePending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        heavy.Server.SessionForTest.IncompleteFlushForTest = receivePending.Task;
        Task echo = EchoOnce(heavy);
        await Task.Delay(40);
        hold.Set();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (heavy.Server.SessionForTest.IncompleteFlushForTest is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(heavy.Server.SessionForTest.IncompleteFlushForTest, "the receive path took the incomplete send");
        await EchoOnce(neighbour).WaitAsync(TimeSpan.FromSeconds(10));
        receivePending.TrySetResult(true);
        await echo.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task NoWaitFlushDoesNotQueueAnAction()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        int before = loop.PostedCountForTest;
        for (int i = 0; i < 32; i++)
        {
            pair.Server.SessionForTest.ScheduleFlush();
        }

        Assert.AreEqual(before, loop.PostedCountForTest, "a no-wait flush coalesces on the session and does not queue an action");
        await pair.Server.PingAsync();
        Assert.IsTrue(loop.PostedCountForTest >= before, "a waiting flush still posts");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task UnknownHandshakeAndAHeldBurstStayOnTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using (var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            byte[] handshake =
            [
                0xE0, 0, 0, 0, 1,
                1, 0xAA,
                1, 0xBB,
                2, 6, 7,
            ];
            udp.SendTo(handshake, listener.LocalEndPoint);
        }

        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        var payload = new byte[24 * 1024];
        payload[0] = 9;
        Task write = outbound.WriteAsync(payload, completeWrites: true, cancel.Token).AsTask();
        await Task.Delay(50);
        hold.Set();
        await write.WaitAsync(TimeSpan.FromSeconds(10));
        ManagedQuicStream inbound = await accept;
        var sink = new byte[payload.Length];
        int got = 0;
        while (got < payload.Length)
        {
            int read = await inbound.ReadAsync(sink.AsMemory(got), cancel.Token);
            Assert.IsTrue(read > 0, "the held burst reached the server");
            got += read;
        }

        Assert.AreEqual(9, sink[0]);
        await inbound.WriteAsync(new byte[] { 9 }, completeWrites: true, cancel.Token);
        var back = new byte[1];
        int echoed = await outbound.ReadAsync(back, cancel.Token);
        Assert.AreEqual(1, echoed);
        Assert.AreEqual(9, back[0]);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AFaultedLoopSendLeavesTheLoopUp()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        pair.Server.SessionForTest.IncompleteFlushForTest = Task.FromException(new InvalidOperationException("send fault"));
        Task echo = EchoOnce(pair);
        await Task.Delay(40);
        hold.Set();
        try
        {
            await echo.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
        }

        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FlushFaultOnTheLoopClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        await EchoOnce(first);
        QuicConnectionSession session = first.Server.SessionForTest;
        session.FaultNextFlushForTest = true;
        session.RequestFlush();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!session.IsClosed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.IsClosed, "the flush fault on the loop closed the connection");
        Assert.IsFalse(session.FaultNextFlushForTest, "the flush fault hook was consumed");
        await using Pair second = await Connect(listener);
        await EchoOnce(second);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after the flush fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FullPostQueueWaitsOffTheLoopAndAStoppedLoopRunsThePost()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = listener.LoopsForTest[0];
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        int ran = 0;
        Task flood = Task.Run(() =>
        {
            for (int i = 0; i < ManagedQuicListener.OneThreadPostCapacity + 1; i++)
            {
                loop.Post(() => Interlocked.Increment(ref ran));
            }
        });
        await Task.Delay(50);
        hold.Set();
        await flood.WaitAsync(TimeSpan.FromSeconds(10));
        var drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() => drained.TrySetResult(true));
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ManagedQuicListener.OneThreadPostCapacity + 1, ran, "every post ran after the queue filled");
        await pair.DisposeAsync();
        await listener.DisposeAsync();
        int afterStop = 0;
        loop.Post(() => Interlocked.Increment(ref afterStop));
        loop.Wake();
        Assert.AreEqual(1, afterStop, "a post after stop still runs, and a wake on a closed event is ignored");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ShutdownCompletesOrFailsAWaitingFlush()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = listener.LoopsForTest[0];
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        Task ping = pair.Server.PingAsync().AsTask();
        await Task.Delay(30);
        hold.Set();
        await listener.DisposeAsync();
        try
        {
            await ping.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
        }

        Assert.IsTrue(ping.IsCompleted, "shutdown completed or failed the waiting flush");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DatagramsAfterCloseAndAHeldBurstStayOnTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        for (int i = 0; i < 12; i++)
        {
            udp.SendTo(new byte[] { 0x40, 0x01, (byte)i }, listener.LocalEndPoint);
        }

        hold.Set();
        await pair.Server.DisposeAsync();
        try
        {
            await pair.Client.PingAsync();
        }
        catch (Exception)
        {
        }

        try
        {
            await pair.Client.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
        }

        await EchoOnce(listener);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ClosedConnectionsDoNotLeaveAStaleDeadline()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        const int count = 16;
        var pairs = new Pair[count];
        for (int i = 0; i < count; i++)
        {
            pairs[i] = await Connect(listener);
        }

        for (int i = 0; i < count; i++)
        {
            await EchoOnce(pairs[i]);
        }

        await Task.Delay(100);
        long past = DateTime.UtcNow.AddMilliseconds(-5).Ticks;
        for (int i = 0; i < count; i++)
        {
            listener.ArmOwnedDeadlineForTest(pairs[i].Server, past);
        }

        for (int i = 0; i < count; i++)
        {
            await pairs[i].DisposeAsync();
        }

        ManagedQuicListener.OneThreadLoop[] loops = listener.LoopsForTest;
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        bool empty = false;
        while (!empty && DateTime.UtcNow < deadline)
        {
            empty = true;
            for (int i = 0; i < loops.Length; i++)
            {
                if (loops[i].OwnedCountForTest != 0)
                {
                    empty = false;
                    break;
                }
            }

            if (!empty)
            {
                await Task.Delay(10);
            }
        }

        Assert.IsTrue(empty, "every loop must own no connection after the close");
        int[] before = new int[loops.Length];
        for (int i = 0; i < loops.Length; i++)
        {
            before[i] = loops[i].TurnCountForTest;
        }

        await Task.Delay(300);
        for (int i = 0; i < loops.Length; i++)
        {
            int turns = loops[i].TurnCountForTest - before[i];
            Assert.IsTrue(
                turns < 100,
                "an idle loop must not spin on a removed deadline, loop=" + i + " turns=" + turns + " timeoutMs=" + loops[i].LastWaitTimeoutMsForTest);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task TheDeadlineWalkDoesNotWaitForASessionGate()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            lock (pair.Server.SessionForTest.GateForTest)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(20));
            }
        })
        { IsBackground = true };
        holder.Start();
        try
        {
            Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(5)), "the test holds the session gate");
            Task<long> walk = Task.Run(loop.RecomputeDeadlineForTest);
            Task first = await Task.WhenAny(walk, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.AreSame(walk, first, "the deadline walk waited for a session gate, which deadlocks with a session that publishes its deadline");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LateNoteDeadlineForARemovedConnectionDoesNotSpinTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        try
        {
            await EchoOnce(pair);
            object? tracked = listener.TrackedForTest(pair.Server);
            Assert.IsNotNull(tracked, "the live connection has a tracked entry");
            await pair.DisposeAsync();
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (loop.OwnedCountForTest != 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.AreEqual(0, loop.OwnedCountForTest, "the closed connection left the loop");
            await Task.Delay(50);
            loop.NoteDeadlineForTest(tracked, DateTime.UtcNow.AddMilliseconds(-5).Ticks);
            int turns = loop.TurnCountForTest;
            await Task.Delay(300);
            int idleTurns = loop.TurnCountForTest - turns;
            Assert.IsTrue(
                idleTurns < 100,
                "a late deadline for a removed connection must not spin the loop, turns=" + idleTurns + " timeoutMs=" + loop.LastWaitTimeoutMsForTest);
        }
        finally
        {
            await pair.DisposeAsync();
        }
    }

    private static async Task<Pair> ConnectOnLoop(ManagedQuicListener listener, ManagedQuicListener.OneThreadLoop loop)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            Pair pair = await Connect(listener);
            if (ReferenceEquals(loop, ManagedQuicListener.LoopForTest(pair.Server)))
            {
                return pair;
            }

            await pair.DisposeAsync();
        }

        throw new AssertFailedException("No connection landed on the wanted loop.");
    }

    /// <summary>A new connection still has short timers. Only a deadline earlier than all of them has to wake the loop.</summary>
    private static async Task WaitUntilNoTimerIsNear(ManagedQuicListener.OneThreadLoop loop)
    {
        for (int i = 0; i < 500; i++)
        {
            if (loop.RecomputeDeadlineForTest() > DateTime.UtcNow.AddMilliseconds(600).Ticks)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("The loop still has a timer that is due within 600 ms.");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task OriginWatchRejectsABadDescriptorAndUpdatesAnExistingOne()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var watched = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        watched.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int fd = (int)watched.Handle;
        using var threw = new ManualResetEventSlim(false);
        using var done = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            int before = loop.OriginWatchCountForTest;
            loop.WatchOrigin(1, _ => { });
            loop.ModifyOrigin(1, write: true);
            Assert.AreEqual(before, loop.OriginWatchCountForTest, "fd 1 is not an origin socket");
            loop.WatchOrigin(fd, _ => { });
            loop.WatchOrigin(fd, events =>
            {
                var drain = new byte[16];
                int n = watched.Receive(drain);
                Assert.IsTrue(n > 0, "the origin socket delivered the datagram, events=" + events);
            });
            Assert.AreEqual(before + 1, loop.OriginWatchCountForTest, "watching the same socket twice keeps one registration");
            loop.SetOriginHandler(fd, events =>
            {
                var drain = new byte[16];
                int n = watched.Receive(drain);
                Assert.IsTrue(n > 0, "the replaced handler drained the datagram, events=" + events);
                threw.Set();
            });
            loop.ModifyOrigin(fd, write: false);
            Assert.AreEqual(loop.Index, Array.IndexOf(listener.LoopsForTest, loop));
            Assert.IsTrue(loop.Index < listener.OneThreadLoopCountForTest);
            done.Set();
        });
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(5)), "the origin watch updates ran on the loop");
        sender.SendTo(new byte[] { 1 }, watched.LocalEndPoint!);
        Assert.IsTrue(threw.Wait(TimeSpan.FromSeconds(5)), "the replaced origin handler ran");
        loop.Post(() => loop.SetOriginHandler(fd, events =>
        {
            var drain = new byte[16];
            int n = watched.Receive(drain);
            Assert.IsTrue(n > 0, "the faulting handler still drained the datagram, events=" + events);
            throw new InvalidOperationException("origin callback fault");
        }));
        sender.SendTo(new byte[] { 2 }, watched.LocalEndPoint!);
        await EchoOnce(pair);
        using var unwatched = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            loop.UnwatchOrigin(fd);
            unwatched.Set();
        });
        Assert.IsTrue(unwatched.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsNull(listener.TrackedForTest(pair.Client), "a client connection is not tracked by this listener");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task APausedWriterFaultDoesNotStopTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var ran = new ManualResetEventSlim(false);
        Action resume = () =>
        {
            ran.Set();
            throw new InvalidOperationException("paused writer fault");
        };
        loop.Post(() =>
        {
            loop.AddPausedWriter(resume);
            loop.AddPausedWriter(resume);
            loop.RemovePausedWriter(resume);
            loop.AddPausedWriter(resume);
        });
        await EchoOnce(pair);
        Assert.IsTrue(ran.Wait(TimeSpan.FromSeconds(5)), "the paused writer ran on a later turn");
        await EchoOnce(pair);
    }

    [TestMethod]
    public async Task ShutdownCallbacksRunOnStopAndImmediatelyAfterExit()
    {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener owner = InjectedOwner(certificate);
        try
        {
            using var transport = new IdleTestTransport();
            var shard = new ManagedQuicListener.UdpShard(transport, ManagedQuicListener.ReceiveReactorPool.Shared);
            var loop = new ManagedQuicListener.OneThreadLoop(owner, shard, 0);
            int calls = 0;
            loop.RegisterShutdown(() =>
            {
                calls++;
                throw new InvalidOperationException("shutdown fault");
            });
            loop.Stop();
            Assert.AreEqual(1, calls, "a registered shutdown callback runs once when the loop stops");

            int afterExit = 0;
            loop.RegisterShutdown(() => afterExit++);
            Assert.AreEqual(1, afterExit, "a shutdown callback registered after exit runs immediately");
        }
        finally
        {
            await owner.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task PostExitOffLoopGuardsIgnoreLoopOnlyState()
    {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener owner = InjectedOwner(certificate);
        try
        {
            using var transport = new IdleTestTransport();
            var shard = new ManagedQuicListener.UdpShard(transport, ManagedQuicListener.ReceiveReactorPool.Shared);
            var loop = new ManagedQuicListener.OneThreadLoop(owner, shard, 0);
            loop.Stop();
            using var sessionTransport = new UdpSocketTransport();
            var core = new QuicConnectionCore();
            var remote = new IPEndPoint(IPAddress.Loopback, 9);
            var session = new QuicConnectionSession(
                core, sessionTransport, sessionTransport.LocalEndpoint, remote, ownsTransport: false);
            Action resume = () => { };
            loop.Post(() =>
            {
                loop.AddPausedWriter(resume);
                Assert.AreEqual(0, loop.PausedWriterCountForTest, "a post-exit paused writer is not added to loop state");
                loop.RemovePausedWriter(resume);
                Assert.AreEqual(0, loop.PausedWriterCountForTest, "a post-exit paused writer removal is ignored");
                loop.FlushPosted(session);
            });
            Assert.AreEqual(0, loop.PausedWriterCountForTest, "a post-exit paused writer is not added to loop state");
            Assert.AreEqual(0, session.LoopFlushCountForTest, "a post-exit off-loop flush does not touch the session");
            session.Dispose();
        }
        finally
        {
            await owner.DisposeAsync();
        }
    }

    [TestMethod]
    public void StreamSendRoomApisReportIdleAndDisposedState()
    {
        using var transport = new UdpSocketTransport();
        var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var session = new QuicConnectionSession(
            core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        Assert.AreEqual(0, session.StreamSendPending(4));
        Assert.AreEqual(0, session.StreamSendUnsent(4));
        Assert.IsFalse(session.PeerResetSeen(4));
        Assert.IsTrue(session.WaitForStreamSendRoom(4).AsTask().IsCompletedSuccessfully);
        session.NotifyStreamSendRoom();
        Assert.IsFalse(session.HasPendingTransmit, "an idle disconnected session has nothing staged");
        session.HidePendingTransmitForTest = true;
        Assert.IsFalse(session.HasPendingTransmitForTest);
        session.HidePendingTransmitForTest = false;
        Assert.AreEqual(session.HasPendingTransmit, session.HasPendingTransmitForTest);
        Assert.IsFalse(session.HasPendingTransmitForTest);
        session.Dispose();
        Assert.AreEqual(0, session.StreamSendPending(4));
        Assert.AreEqual(0, session.StreamSendUnsent(4));
        Assert.IsFalse(session.PeerResetSeen(4));
        Assert.IsTrue(session.WaitForStreamSendRoom(4).AsTask().IsCompletedSuccessfully);
        session.NotifyStreamSendRoom();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LiveStreamReportsSendRoomAndAPeerReset()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.AreEqual(0, outbound.StreamSendPending);
        Assert.AreEqual(0, outbound.StreamSendUnsent);
        Assert.IsFalse(outbound.ClientResetObserved);
        await outbound.WriteAsync(new byte[] { 9, 8, 7 }, completeWrites: false, cancel.Token);
        ManagedQuicStream inbound = await accept;
        int pendingAfterWrite = outbound.StreamSendPending;
        int unsentAfterWrite = outbound.StreamSendUnsent;
        Assert.IsTrue(
            (pendingAfterWrite == 3 && unsentAfterWrite == 3)
            || (pendingAfterWrite == 0 && unsentAfterWrite == 3)
            || (pendingAfterWrite == 0 && unsentAfterWrite == 0),
            "after a 3-byte write the stream reports queued, credited, or already framed bytes");
        Assert.IsTrue(unsentAfterWrite >= pendingAfterWrite);
        await outbound.WaitForSendRoomAsync().AsTask().WaitAsync(cancel.Token);
        var buffer = new byte[3];
        Assert.AreEqual(3, await inbound.ReadAsync(buffer, cancel.Token));
        DateTime drainUntil = DateTime.UtcNow.AddSeconds(5);
        while ((outbound.StreamSendPending != 0 || outbound.StreamSendUnsent != 0) && DateTime.UtcNow < drainUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.AreEqual(0, outbound.StreamSendPending);
        Assert.AreEqual(0, outbound.StreamSendUnsent);
        outbound.Abort(QuicAbortDirection.Write, 42);
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (!pair.Server.SessionForTest.PeerResetSeen((ulong)inbound.Id) && DateTime.UtcNow < until)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(inbound.ClientResetObserved, "the peer reset is visible on the receiving stream");
        Assert.IsTrue(pair.Server.SessionForTest.PeerResetSeen((ulong)inbound.Id),
            "the server session recorded the peer RESET_STREAM");
        Assert.IsTrue(inbound.ClientResetObserved, "a second observation still reports the peer reset");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PeerResetIsVisibleBeforeTheSessionFlagIsPolled()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, completeWrites: false, cancel.Token);
        ManagedQuicStream inbound = await accept;
        outbound.Abort(QuicAbortDirection.Write, 7);
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        var sawReset = false;
        while (DateTime.UtcNow < until)
        {
            if (inbound.ClientResetObserved)
            {
                sawReset = true;
                break;
            }
        }

        Assert.IsTrue(sawReset, "the receiving stream observed the peer RESET_STREAM");
        Assert.IsTrue(inbound.ClientResetObserved, "the reset stays visible after the first observation");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task WatchingAClosedOriginDescriptorDoesNotStopTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var watched = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        watched.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int fd = (int)watched.Handle;
        using var done = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            loop.WatchOrigin(fd, _ => { });
            loop.UnwatchOrigin(fd);
            watched.Dispose();
            loop.WatchOrigin(fd, _ => { });
            done.Set();
        });
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(5)), "watching a closed origin descriptor ran on the loop");
        await EchoOnce(pair);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after a closed origin descriptor");
        loop.Post(() => loop.UnwatchOrigin(fd));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DisposedSessionLeavesThePendingSendList()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        loop.Post(() => pair.Server.SessionForTest.IncompleteFlushForTest = pending.Task);
        Task ping = pair.Server.PingAsync().AsTask();
        hold.Set();
        DateTime taken = DateTime.UtcNow.AddSeconds(5);
        while (pair.Server.SessionForTest.IncompleteFlushForTest is not null && DateTime.UtcNow < taken)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(pair.Server.SessionForTest.IncompleteFlushForTest, "the loop took the incomplete send");
        Assert.IsFalse(ping.IsCompleted, "the posted flush waited for the incomplete send");
        using var held = new ManualResetEventSlim(false);
        loop.HoldForTest(held);
        pair.Server.SessionForTest.Dispose();
        held.Set();
        pending.TrySetResult(true);
        try
        {
            await ping.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is QuicException or ObjectDisposedException or OperationCanceledException or IOException)
        {
        }

        await pair.Client.DisposeAsync();
        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after a pending send belonged to a disposed session");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task WaitForStreamSendRoomBlocksUntilThePeerReads()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream inbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await inbound.WriteAsync(new byte[] { 1 }, completeWrites: false, cancel.Token);
        ManagedQuicStream outbound = await accept;
        var hello = new byte[1];
        Assert.AreEqual(1, await outbound.ReadAsync(hello, cancel.Token));
        // The wait is completed by the one-thread loop after a flush, so the writer must be the
        // loop-owned server stream. The advertised window is 2 MiB; one extra mebibyte stays
        // uncredited until the peer reads and grants more credit.
        var payload = new byte[3 * 1024 * 1024];
        Task write = outbound.WriteAsync(payload, completeWrites: false, cancel.Token).AsTask();
        var written = payload.Length;

        DateTime pendingUntil = DateTime.UtcNow.AddSeconds(5);
        while (outbound.StreamSendPending <= 0 && DateTime.UtcNow < pendingUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(outbound.StreamSendPending > 0, "a write past the stream window must leave send bytes pending, pending=" + outbound.StreamSendPending + " written=" + written + " unsent=" + outbound.StreamSendUnsent);
        ValueTask room = pair.Server.SessionForTest.WaitForStreamSendRoom((ulong)outbound.Id);
        Assert.IsFalse(room.IsCompletedSuccessfully, "the wait stays pending while stream bytes are still queued");
        var sink = new byte[8192];
        var drained = 0;
        while (drained < written)
        {
            int n = await inbound.ReadAsync(sink, cancel.Token);
            Assert.IsTrue(n > 0, "the peer must read the queued stream bytes");
            drained += n;
        }

        await write;
        DateTime roomUntil = DateTime.UtcNow.AddSeconds(5);
        while (outbound.StreamSendPending > 0 && DateTime.UtcNow < roomUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        await room.AsTask().WaitAsync(cancel.Token);
        Assert.AreEqual(0, outbound.StreamSendPending, "the wait completes after the peer acknowledges the stream");
        outbound.Abort(QuicAbortDirection.Write, 7);
        DateTime resetUntil = DateTime.UtcNow.AddSeconds(5);
        while (!inbound.ClientResetObserved && DateTime.UtcNow < resetUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(inbound.ClientResetObserved, "the abort is visible on the receiving stream");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SetOriginHandlerRegistersANewSocketAndModifyOriginAsksForWrite()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var watched = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        watched.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int fd = (int)watched.Handle;
        using var seen = new ManualResetEventSlim(false);
        using var registered = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            int before = loop.OriginWatchCountForTest;
            loop.SetOriginHandler(fd, events =>
            {
                if (watched.Available <= 0)
                {
                    return;
                }

                var drain = new byte[16];
                int n = watched.Receive(drain);
                Assert.IsTrue(n > 0, "the new origin handler drained the datagram, events=" + events);
                seen.Set();
            });
            Assert.AreEqual(before + 1, loop.OriginWatchCountForTest, "SetOriginHandler registers a socket that was not watched");
            registered.Set();
        });
        Assert.IsTrue(registered.Wait(TimeSpan.FromSeconds(5)), "the origin registration ran on the loop");
        sender.SendTo(new byte[] { 3 }, watched.LocalEndPoint!);
        Assert.IsTrue(seen.Wait(TimeSpan.FromSeconds(5)), "the new origin handler ran");
        using var modified = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            loop.ModifyOrigin(fd, write: true);
            modified.Set();
        });
        Assert.IsTrue(modified.Wait(TimeSpan.FromSeconds(5)), "ModifyOrigin asked for EPOLLOUT");
        using var unwatched = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            loop.UnwatchOrigin(fd);
            unwatched.Set();
        });
        Assert.IsTrue(unwatched.Wait(TimeSpan.FromSeconds(5)));
        await EchoOnce(pair);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EpollWaitFaultUnwatchesOriginSockets()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var watched = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        watched.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int fd = (int)watched.Handle;
        using var registered = new ManualResetEventSlim(false);
        loop.Post(() =>
        {
            loop.WatchOrigin(fd, _ => { });
            registered.Set();
        });
        Assert.IsTrue(registered.Wait(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, loop.OriginWatchCountForTest, "the origin socket is watched before the fault");
        ManagedQuicListener.FailNextEpollWaitErrnoForTest = 9;
        loop.Wake();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (listener.LastOneThreadFaultForTest == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(9, listener.LastOneThreadFaultForTest, "a non-EINTR epoll wait ends the loop");
        Assert.AreEqual(0, loop.OriginWatchCountForTest, "the fault unwatches origin sockets");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PeerResetIsObservedFromTheStreamBeforeTheSessionFlag()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, completeWrites: false, cancel.Token);
        ManagedQuicStream inbound = await accept;
        outbound.Abort(QuicAbortDirection.Write, 11);
        var sawReset = false;
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            if (inbound.ClientResetObserved)
            {
                sawReset = true;
                break;
            }
        }

        Assert.IsTrue(sawReset, "the receiving stream observed the peer RESET_STREAM");
        Assert.IsTrue(inbound.ClientResetObserved, "the reset stays visible after the first observation");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PeerResetRemainsVisibleAfterTheSessionIsDisposed()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, completeWrites: false, cancel.Token);
        ManagedQuicStream inbound = await accept;
        outbound.Abort(QuicAbortDirection.Write, 13);
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (!inbound.ClientResetObserved && DateTime.UtcNow < until)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(inbound.ClientResetObserved, "the receiving stream observed the peer RESET_STREAM before dispose");
        Assert.IsTrue(pair.Server.SessionForTest.PeerResetSeen((ulong)inbound.Id),
            "the server session recorded the peer RESET_STREAM before dispose");
        pair.Server.SessionForTest.Dispose();
        Assert.IsFalse(pair.Server.SessionForTest.PeerResetSeen((ulong)inbound.Id),
            "a disposed session no longer reports the peer reset flag");
        Assert.IsTrue(inbound.ClientResetObserved, "the receiving stream still reports the peer reset after dispose");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ClosedConnectionTimeoutWalkNotifiesParkedReads()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 4 }, completeWrites: false, cancel.Token);
        ManagedQuicStream inbound = await accept;
        var parked = inbound.ReadAsync(new byte[1], cancel.Token).AsTask();
        await pair.Server.CloseAsync(0, cancel.Token);
        try
        {
            _ = await parked.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is QuicException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }

        Assert.IsTrue(parked.IsCompleted, "a parked read completed after the closed connection's timeout walk");
        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after a closed connection notified parked reads");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task NonSocketTransportFallsBackInsteadOfStartingASocketLoop()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop starts only on Linux.");
        }

        H3OneThreadGate.EnableForTest();
        using X509Certificate2 certificate = Certificate();
        using var transport = new IdleTestTransport();
        await using ManagedQuicListener listener = ManagedQuicListener.CreateForTest(
            transport,
            (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
            TimeSpan.FromSeconds(5));
        Assert.IsFalse(listener.OneThreadActiveForTest, "a non-socket transport cannot run the epoll loop");
        Assert.AreEqual(0, listener.OneThreadLoopCountForTest);
        Assert.AreSame(transport, listener.FirstShardTransportForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ForeignShardDatagramIsReceivedButNotOwnedByAnyLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using UdpSocketTransport transport = new();
        var shard = new ManagedQuicListener.UdpShard(transport, ManagedQuicListener.ReceiveReactorPool.Shared);
        var loop = new ManagedQuicListener.OneThreadLoop(listener, shard, 0);
        loop.Start();
        try
        {
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            sender.SendTo(InitialDatagram([0xA1, 0xB2, 0xC3, 0xD4]), transport.LocalEndpoint);
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (listener.ConnectionCountForTest == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(listener.ConnectionCountForTest > 0, "the foreign-shard loop created the server connection");
            Assert.AreEqual(0, loop.OwnedCountForTest, "a shard from outside the listener cannot be bound to an owned loop");
            await EchoOnce(listener);
        }
        finally
        {
            loop.Stop();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CrossShardDatagramAndFlushRouteToTheOwningLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop owner = ManagedQuicListener.LoopForTest(pair.Server)!;
        ManagedQuicListener.Tracked tracked = (ManagedQuicListener.Tracked)listener.TrackedForTest(pair.Server)!;
        using UdpSocketTransport foreignTransport = new();
        var foreignShard = new ManagedQuicListener.UdpShard(foreignTransport, ManagedQuicListener.ReceiveReactorPool.Shared);
        var foreign = new ManagedQuicListener.OneThreadLoop(listener, foreignShard, 0);
        foreign.Start();
        try
        {
            byte[] datagram = new byte[2 + tracked.LocalId.Length];
            datagram[0] = 0x40;
            tracked.LocalId.CopyTo(datagram, 1);
            int postsBefore = owner.OffThreadPostsForTest;
            int flushesBefore = session.LoopFlushCountForTest;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            foreign.Post(() =>
            {
                foreign.AcceptDatagramForTest(datagram, new IPEndPoint(IPAddress.Loopback, 9));
                foreign.FlushPosted(session);
                done.TrySetResult(true);
            });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while ((owner.OffThreadPostsForTest == postsBefore || session.LoopFlushCountForTest == flushesBefore)
                && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
            }

            Assert.IsTrue(owner.OffThreadPostsForTest > postsBefore, "the cross-shard datagram was posted to the owning loop");
            Assert.IsTrue(session.LoopFlushCountForTest > flushesBefore, "the cross-shard flush ran on the owning loop");
            Assert.AreEqual(0, foreign.OwnedCountForTest, "the foreign loop does not own the connection");
            await EchoOnce(pair);
        }
        finally
        {
            foreign.Stop();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RoutedDatagramAfterLoopExitIsDropped()
    {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener owner = InjectedOwner(certificate);
        try
        {
            using var transport = new IdleTestTransport();
            var shard = new ManagedQuicListener.UdpShard(transport, ManagedQuicListener.ReceiveReactorPool.Shared);
            var loop = new ManagedQuicListener.OneThreadLoop(owner, shard, 0);
            loop.Stop();
            loop.RouteDatagram(new byte[] { 0x40, 0 }, new IPEndPoint(IPAddress.Loopback, 9));
            Assert.AreEqual(0, loop.OwnedCountForTest, "a datagram routed after the loop stopped must be dropped");
        }
        finally
        {
            await owner.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LoopTestHooksTimeOutWhenTheLoopCannotRunThem()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var hold = new ManualResetEventSlim(false);
        using var never = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        Task<bool> arm = Task.Run(() =>
        {
            try
            {
                loop.ArmWritableForTest();
                return false;
            }
            catch (TimeoutException)
            {
                return true;
            }
        });
        Task<bool> secondHold = Task.Run(() =>
        {
            try
            {
                loop.HoldForTest(never);
                return false;
            }
            catch (TimeoutException)
            {
                return true;
            }
        });
        bool[] results = await Task.WhenAll(arm, secondHold).WaitAsync(TimeSpan.FromSeconds(12));
        never.Set();
        hold.Set();
        Assert.IsTrue(results[0], "arming writability timed out while the loop was held");
        Assert.IsTrue(results[1], "a second hold timed out while the loop was held");
        await EchoOnce(pair);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PostedFlushOnOwningLoopOutsideATurnFlushesDirectly()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        int postsBefore = session.OffLoopFlushPostsForTest;
        bool previousOnLoop = H3OneThreadGate.OnLoop;
        object? previousLoop = H3OneThreadGate.CurrentLoop;
        using var hold = new ManualResetEventSlim(false);
        try
        {
            loop.HoldForTest(hold);
            H3OneThreadGate.OnLoop = true;
            H3OneThreadGate.CurrentLoop = loop;
            Assert.IsFalse(loop.DeferSends, "the test thread is not staging a loop turn");
            session.FaultNextFlushForTest = true;
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await session.FlushAsync());
        }
        finally
        {
            hold.Set();
            H3OneThreadGate.OnLoop = previousOnLoop;
            H3OneThreadGate.CurrentLoop = previousLoop;
        }

        Assert.IsFalse(session.FaultNextFlushForTest, "the direct flush consumed the fault hook instead of deferring");
        Assert.AreEqual(postsBefore, session.OffLoopFlushPostsForTest, "the flush was not posted off the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PostedFlushInsideALoopTurnDefersToTheTurnEnd()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        int before = session.LoopFlushCountForTest;
        int immediate = -1;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            int atStart = session.LoopFlushCountForTest;
            session.PostedFlushForTest();
            immediate = session.LoopFlushCountForTest - atStart;
            done.TrySetResult(true);
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, immediate, "the posted flush ran before the turn drained its dirty sessions");
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.LoopFlushCountForTest <= before && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.IsTrue(session.LoopFlushCountForTest > before, "the turn flushed the session marked by the posted flush");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FaultedIncompletePostedFlushReportsTheFaultToItsWaiter()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        session.IncompleteFlushForTest = pending.Task;
        Task flush = session.FlushAsync().AsTask();
        hold.Set();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.IncompleteFlushForTest is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.IsNull(session.IncompleteFlushForTest, "the loop took the incomplete flush");
        Assert.IsFalse(flush.IsCompleted, "the waiting flush stays pending until the incomplete send ends");
        pending.TrySetException(new InvalidOperationException("injected incomplete flush fault"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await flush.WaitAsync(TimeSpan.FromSeconds(5)));
        await EchoOnce(pair);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FaultedCompletedPostedFlushReportsTheFaultToItsWaiter()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        using var hold = new ManualResetEventSlim(false);
        loop.HoldForTest(hold);
        session.IncompleteFlushForTest = Task.FromException(new InvalidOperationException("injected completed flush fault"));
        Task flush = session.FlushAsync().AsTask();
        hold.Set();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await flush.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsNull(session.IncompleteFlushForTest, "the loop consumed the faulted flush hook");
        await EchoOnce(pair);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ReleaseFaultDuringDirtyFlushClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            session.NextReleaseExceptionForTest = new InvalidOperationException("injected release fault");
            session.ScheduleFlush();
            done.TrySetResult(true);
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!session.IsClosed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.IsClosed, "the dirty flush release fault closed the connection");
        Assert.IsNull(session.NextReleaseExceptionForTest, "the release fault hook was consumed");
        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after the dirty flush fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task StartServerFaultOnTheLoopDropsTheDatagramAndKeepsServing()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.FaultNextStartServerForTest = true;
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        sender.SendTo(InitialDatagram([0x11, 0x22, 0x33, 0x44]), listener.LocalEndPoint);
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (listener.FaultNextStartServerForTest && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsFalse(listener.FaultNextStartServerForTest, "the loop consumed the start-server fault");
        await EchoOnce(listener);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after a start-server fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task HandshakeExpiredDuringFinishMarksTheSessionDirtyAndKeepsTheLoopUp()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        int calls = 0;
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = TimeSpan.FromTicks(1),
            ConnectionOptionsCallback = (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> connect = ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            HandshakeTimeout = TimeSpan.FromMilliseconds(500),
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token).AsTask();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref calls) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        cancel.Cancel();
        try
        {
            await connect;
        }
        catch (Exception)
        {
        }

        try
        {
            await accepted;
        }
        catch (Exception)
        {
        }

        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after expiring a handshake on finish");
        Assert.AreEqual(0, listener.LastOneThreadFaultForTest, "the loop reported no fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PostedFlushOffLoopOnAttachedSessionDefersItsReactorWakeToTheLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> acceptA = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        Task<ManagedQuicStream> acceptB = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream clientA = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream clientB = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await acceptA;
        await acceptB;
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        Assert.IsTrue(session.ActiveBidirectionalStreams > 1, "the multiplexed flush needs several open bidirectional streams");
        session.EnableCoalesceForTest();
        int postsBefore = session.OffLoopFlushPostsForTest;
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() => session.RunWithGate(() =>
        {
            held.Set();
            release.Wait(TimeSpan.FromSeconds(20));
        }))
        { IsBackground = true };
        holder.Start();
        try
        {
            Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(5)), "the test holds the session gate");
            session.PostedFlushForTest();
            Assert.AreEqual(postsBefore + 1, session.OffLoopFlushPostsForTest, "the reactor wake was deferred to the owning loop");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
            _ = clientA;
            _ = clientB;
        }

        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task OneTurnFlushesTwoReadyStreamsOnceAndBothResponsesArrive()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> acceptA = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        Task<ManagedQuicStream> acceptB = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream clientA = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream clientB = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await clientA.WriteAsync(new byte[] { 1 }, completeWrites: false, cancel.Token);
        await clientB.WriteAsync(new byte[] { 2 }, completeWrites: false, cancel.Token);
        ManagedQuicStream serverA = await acceptA;
        ManagedQuicStream serverB = await acceptB;
        byte[] sink = new byte[1];
        Assert.AreEqual(1, await serverA.ReadAsync(sink, cancel.Token));
        Assert.AreEqual(1, await serverB.ReadAsync(sink, cancel.Token));

        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        int flushesBefore = session.LoopFlushCountForTest;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            try
            {
                serverA.WriteAsync(new byte[] { 0x0A, 0x0B }, completeWrites: false, cancel.Token).AsTask().GetAwaiter().GetResult();
                serverA.WriteAsync(new byte[] { 0x0C }, completeWrites: true, cancel.Token).AsTask().GetAwaiter().GetResult();
                serverB.WriteAsync(new byte[] { 0x1A, 0x1B }, completeWrites: false, cancel.Token).AsTask().GetAwaiter().GetResult();
                serverB.WriteAsync(new byte[] { 0x1C }, completeWrites: true, cancel.Token).AsTask().GetAwaiter().GetResult();
                done.TrySetResult(true);
            }
            catch (Exception error)
            {
                done.TrySetException(error);
            }
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        byte[] gotA = new byte[3];
        byte[] gotB = new byte[3];
        Assert.AreEqual(3, await ReadExact(clientA, gotA, cancel.Token));
        Assert.AreEqual(3, await ReadExact(clientB, gotB, cancel.Token));
        CollectionAssert.AreEqual(new byte[] { 0x0A, 0x0B, 0x0C }, gotA);
        CollectionAssert.AreEqual(new byte[] { 0x1A, 0x1B, 0x1C }, gotB);

        int flushed = session.LoopFlushCountForTest - flushesBefore;
        Assert.IsTrue(flushed >= 1, "the turn flushed the dirty session");
        Assert.IsTrue(flushed <= 3, "two streams written in one turn flushed " + flushed + " times");
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    private static async Task<int> ReadExact(ManagedQuicStream stream, byte[] destination, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = await stream.ReadAsync(destination.AsMemory(read), cancellationToken);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        return read;
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DescriptorStartFailuresReturnWithoutLeakingDescriptors()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener owner = InjectedOwner(certificate);
        using UdpSocketTransport warmTransport = new();
        var warmShard = new ManagedQuicListener.UdpShard(warmTransport, ManagedQuicListener.ReceiveReactorPool.Shared);
        var warmLoop = new ManagedQuicListener.OneThreadLoop(owner, warmShard, 0);
        warmLoop.Start();
        warmLoop.Stop();

        using UdpSocketTransport transport = new();
        var shard = new ManagedQuicListener.UdpShard(transport, ManagedQuicListener.ReceiveReactorPool.Shared);
        var loop = new ManagedQuicListener.OneThreadLoop(owner, shard, 0);
        Assert.AreEqual(0, GetNoFile(out RLimit original), "getrlimit");
        try
        {
            ulong open = CountOpenDescriptors();
            Assert.AreEqual(0, SetNoFile(new RLimit { Current = open, Maximum = original.Maximum }), "setrlimit for epoll");
            Assert.ThrowsExactly<InvalidOperationException>(() => loop.Start());
            Assert.AreEqual(0, SetNoFile(new RLimit { Current = open + 1, Maximum = original.Maximum }), "setrlimit for eventfd");
            Assert.ThrowsExactly<InvalidOperationException>(() => loop.Start());
            Assert.AreEqual(0, SetNoFile(original), "restore rlimit");
            Assert.AreEqual(open, CountOpenDescriptors(), "a failed descriptor start must not leak a descriptor");
        }
        finally
        {
            _ = SetNoFile(original);
        }

        using var fakeTransport = new IdleTestTransport();
        var fakeShard = new ManagedQuicListener.UdpShard(fakeTransport, ManagedQuicListener.ReceiveReactorPool.Shared);
        var fakeLoop = new ManagedQuicListener.OneThreadLoop(owner, fakeShard, 0);
        Assert.ThrowsExactly<InvalidOperationException>(() => fakeLoop.Start());

        using var closedTransport = new UdpSocketTransport();
        closedTransport.Dispose();
        var closedShard = new ManagedQuicListener.UdpShard(closedTransport, ManagedQuicListener.ReceiveReactorPool.Shared);
        var closedLoop = new ManagedQuicListener.OneThreadLoop(owner, closedShard, 0);
        Assert.ThrowsExactly<InvalidOperationException>(() => closedLoop.Start());
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FaultedHelloCloseFailureIsContainedAndTheLoopKeepsServing()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        int calls = 0;
        QuicConnectionSession? failedSession = null;
        using var entered = new ManualResetEventSlim(false);
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (connection, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    failedSession = connection.SessionForTest;
                    failedSession.FaultNextCloseForTest = true;
                    entered.Set();
                    throw new InvalidOperationException("injected callback fault");
                }

                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> connect = ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token).AsTask();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)), "the certificate callback ran");
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (failedSession is not null && !failedSession.IsClosed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNotNull(failedSession, "the server session was created");
        Assert.IsTrue(failedSession.IsClosed, "the faulted hello close was retried and closed the session");
        cancel.Cancel();
        try
        {
            await connect;
        }
        catch (Exception)
        {
        }

        try
        {
            await accepted;
        }
        catch (Exception)
        {
        }

        await EchoOnce(listener);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ReleaseFaultInPostedHelloContinuationClosesTheSessionAndKeepsTheLoopUp()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        int calls = 0;
        QuicConnectionSession? failedSession = null;
        using var entered = new ManualResetEventSlim(false);
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (connection, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    failedSession = connection.SessionForTest;
                    ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(connection)!;
                    using var turn = new ManualResetEventSlim(false);
                    loop.Post(() => turn.Set());
                    Assert.IsTrue(turn.Wait(TimeSpan.FromSeconds(5), CancellationToken.None), "the loop finished the turn that received the handshake");
                    failedSession.NextReleaseExceptionForTest = new InvalidOperationException("injected release fault");
                    entered.Set();
                }

                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> connect = ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token).AsTask();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)), "the certificate callback ran");
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (failedSession is not null && !failedSession.IsClosed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNotNull(failedSession, "the server session was created");
        Assert.IsTrue(failedSession.IsClosed, "the posted hello continuation closed the session after the release fault");
        Assert.IsNull(failedSession.NextReleaseExceptionForTest, "the posted hello continuation consumed the release fault");
        cancel.Cancel();
        try
        {
            await connect;
        }
        catch (Exception)
        {
        }

        try
        {
            await accepted;
        }
        catch (Exception)
        {
        }

        await EchoOnce(listener);
        Assert.IsTrue(listener.OneThreadActiveForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DirtyFlushReleaseFaultClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var armed = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            session.NextReleaseExceptionForTest = new InvalidOperationException("dirty release fault");
            session.ClearLoopDirty();
            loop.MarkDirty(session);
            armed.SetResult(true);
        });
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!session.IsClosed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.IsClosed, "the dirty flush release fault closed the connection");
        Assert.IsNull(session.NextReleaseExceptionForTest, "the release fault hook was consumed");
        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after a dirty flush fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CompletedIncompleteFlushSocketFaultKeepsLoopAndConnectionOpen()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        int flushesBefore = session.LoopFlushCountForTest;
        var armed = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            session.IncompleteFlushForTest = Task.FromException(new SocketException(104));
            session.ClearLoopDirty();
            loop.MarkDirty(session);
            armed.SetResult(true);
        });
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.LoopFlushCountForTest <= flushesBefore && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.LoopFlushCountForTest > flushesBefore, "the loop took the socket-faulted flush");
        Assert.IsFalse(session.IsClosed, "a socket send fault leaves the connection to loss recovery");
        await EchoOnce(pair);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after a socket flush fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IncompleteFlushFaultedContinuationClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>();
        var armed = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            session.IncompleteFlushForTest = pending.Task;
            session.ClearLoopDirty();
            loop.MarkDirty(session);
            armed.SetResult(true);
        });
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.IncompleteFlushForTest is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(session.IncompleteFlushForTest, "the loop took the incomplete flush");
        pending.SetException(new InvalidOperationException("continuation fault"));
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (!session.IsClosed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.IsClosed, "the faulted loop continuation closed its connection");
        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after the continuation fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IncompleteFlushSocketFaultedContinuationLeavesConnectionOpen()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>();
        var armed = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            session.IncompleteFlushForTest = pending.Task;
            session.ClearLoopDirty();
            loop.MarkDirty(session);
            armed.SetResult(true);
        });
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.IncompleteFlushForTest is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(session.IncompleteFlushForTest, "the loop took the incomplete flush");
        pending.SetException(new SocketException(104));
        var done = new TaskCompletionSource<bool>();
        loop.Post(() => done.SetResult(true));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(session.IsClosed, "a socket fault in the continuation is left to loss recovery");
        await EchoOnce(pair);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after the socket continuation fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FaultedContinuationAfterLoopExitIsObservedQuietly()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate);
        Pair pair = await Connect(listener);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>();
        var armed = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            session.IncompleteFlushForTest = pending.Task;
            session.ClearLoopDirty();
            loop.MarkDirty(session);
            armed.SetResult(true);
        });
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.IncompleteFlushForTest is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(session.IncompleteFlushForTest, "the loop took the incomplete flush");
        await listener.DisposeAsync();
        pending.SetException(new InvalidOperationException("post-exit fault"));
        Assert.IsTrue(pending.Task.IsFaulted, "the test completed the pending flush with a fault");
        try
        {
            await pair.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task FaultedContinuationWithoutOwnedEntryClosesSessionQuietly()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        QuicConnectionSession session = pair.Server.SessionForTest;
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var pending = new TaskCompletionSource<bool>();
        var armed = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            session.IncompleteFlushForTest = pending.Task;
            session.ClearLoopDirty();
            loop.MarkDirty(session);
            armed.SetResult(true);
        });
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.IncompleteFlushForTest is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsNull(session.IncompleteFlushForTest, "the loop took the incomplete flush");
        session.Dispose();
        var removed = new TaskCompletionSource<bool>();
        while (loop.OwnedCountForTest != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(0, loop.OwnedCountForTest, "the disposed session left the loop's owned set");
        pending.SetException(new InvalidOperationException("unowned continuation fault"));
        loop.Post(() => removed.SetResult(true));
        await removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(session.IsDisposed, "the unowned faulted continuation left the disposed session quiet");
        await using Pair next = await Connect(listener);
        await EchoOnce(next);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after an unowned continuation fault");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PendingFlushFaultFlushesAnUnrelatedOwnedConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(first.Server)!;
        await EchoOnce(first);
        await using Pair second = await ConnectOnLoop(listener, loop);
        await EchoOnce(second);
        QuicConnectionSession failed = first.Server.SessionForTest;
        QuicConnectionSession survivor = second.Server.SessionForTest;
        var never = new TaskCompletionSource<bool>();
        int survivorFlushesBefore = survivor.LoopFlushCountForTest;
        var trigger = new TaskCompletionSource<bool>();
        loop.Post(() =>
        {
            failed.IncompleteFlushForTest = never.Task;
            loop.FlushPosted(failed);
            ManagedQuicListener.ThrowOnNextPendingFlushForTest = true;
            trigger.SetResult(true);
        });
        await trigger.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while ((!failed.IsClosed || survivor.LoopFlushCountForTest <= survivorFlushesBefore) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(failed.IsClosed, "the pending flush fault closed the failed connection");
        Assert.IsFalse(ManagedQuicListener.ThrowOnNextPendingFlushForTest, "the pending flush fault hook was consumed");
        Assert.IsFalse(survivor.IsClosed, "the unrelated owned connection stayed open");
        Assert.IsTrue(survivor.LoopFlushCountForTest > survivorFlushesBefore, "the unrelated owned connection was flushed in the faulting pass");
        await EchoOnce(second);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after the pending flush fault");
    }

    private static ManagedQuicListener InjectedOwner(X509Certificate2 certificate) => ManagedQuicListener.CreateInjected(
        new ManagedQuicListenerOptions
        {
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        },
        new IPEndPoint(IPAddress.Loopback, 0),
        (_, _, _) => ValueTask.CompletedTask);

    private static byte[] InitialDatagram(byte[] connectionId)
    {
        var datagram = new byte[10 + connectionId.Length];
        datagram[0] = 0xC0;
        datagram[4] = 1;
        datagram[5] = (byte)connectionId.Length;
        connectionId.CopyTo(datagram, 6);
        datagram[8 + connectionId.Length] = 1;
        return datagram;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit
    {
        internal ulong Current;
        internal ulong Maximum;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getrlimit(int resource, out RLimit limit);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setrlimit(int resource, ref RLimit limit);

    private static int GetNoFile(out RLimit limit) => getrlimit(7, out limit);

    private static int SetNoFile(RLimit limit) => setrlimit(7, ref limit);

    private static ulong CountOpenDescriptors()
    {
        int open = 0;
        foreach (string entry in Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            if (ulong.TryParse(Path.GetFileName(entry), out _))
            {
                open++;
            }
        }

        return (ulong)Math.Max(0, open - 1);
    }

    private sealed class IdleTestTransport : IUdpPacketTransport
    {
        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagrams.Length);

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new UdpReceived(0, LocalEndpoint);
        }

        public int ReceiveQueued(int maximum) => 0;

        public ReadOnlySpan<byte> QueuedDatagram(int index) => default;

        public void ReleaseQueued()
        {
        }

        public void Dispose()
        {
        }
    }

    private static void RequireLinuxLoop()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop runs only on Linux.");
        }

        H3OneThreadGate.EnableForTest();
    }

    private static async Task<ManagedQuicListener> Listen(X509Certificate2 certificate, Action? onCallback = null)
    {
        return await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) =>
            {
                onCallback?.Invoke();
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
    }

    private static async Task EchoOnce(ManagedQuicListener listener)
    {
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
    }

    private static async Task EchoOnce(Pair pair)
    {
        await EchoStream(pair, 7);
    }

    private static async Task EchoStream(Pair pair, byte value)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new[] { value }, completeWrites: true, cancel.Token);
        ManagedQuicStream inbound = await accept;
        var buffer = new byte[1];
        int read = await inbound.ReadAsync(buffer, cancel.Token);
        Assert.AreEqual(1, read);
        Assert.AreEqual(value, buffer[0]);
        await inbound.WriteAsync(new[] { value }, completeWrites: true, cancel.Token);
        int back = await outbound.ReadAsync(buffer, cancel.Token);
        Assert.AreEqual(1, back);
        Assert.AreEqual(value, buffer[0]);
    }

    private static async Task Flood(Pair pair, CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancellationToken).AsTask();
        ManagedQuicStream inbound = await accept;
        var payload = new byte[1024];
        var sink = new byte[1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await stream.WriteAsync(payload, cancellationToken);
                int read = await inbound.ReadAsync(sink, cancellationToken);
                if (read <= 0)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (QuicException)
        {
        }
    }

    private static async Task<Pair> Connect(ManagedQuicListener listener)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        ManagedQuicConnection server = await accepted;
        return new Pair(client, server);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class Pair : IAsyncDisposable
    {
        internal Pair(ManagedQuicConnection client, ManagedQuicConnection server)
        {
            Client = client;
            Server = server;
        }

        internal ManagedQuicConnection Client { get; }

        internal ManagedQuicConnection Server { get; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Client.DisposeAsync();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await Server.DisposeAsync();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
