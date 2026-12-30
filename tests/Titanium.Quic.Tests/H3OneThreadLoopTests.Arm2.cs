#pragma warning disable CA1416
using System;
using System.Net.Quic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

public sealed partial class H3OneThreadLoopTests
{
    [TestMethod]
    public void OneThreadGateCachesEnvironmentUntilReset()
    {
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        try
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
            H3OneThreadGate.ResetForTest();
            bool off = H3OneThreadGate.IsEnabled;
            if (!OperatingSystem.IsLinux())
            {
                Assert.IsFalse(off, "the loop stays off outside Linux");
                return;
            }

            Assert.IsFalse(off, "=0 opts out");

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "1");
            Assert.IsFalse(H3OneThreadGate.IsEnabled, "the cached environment read is not repeated");

            H3OneThreadGate.ResetForTest();
            Assert.IsTrue(H3OneThreadGate.IsEnabled, "ResetForTest invalidates the cached environment read");
            Assert.IsTrue(H3OneThreadGate.IsEnabled, "the refreshed value is cached");

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, null);
            Assert.IsTrue(H3OneThreadGate.IsEnabled, "the cached value survives later environment edits");
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task LoopOwnedDeadlineDoesNotArmListenerWake()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        object? tracked = listener.TrackedForTest(pair.Server);
        Assert.IsNotNull(tracked, "the live connection has a tracked entry");
        long before = listener.WakeArmedForTest;
        long due = DateTimeOffset.UtcNow.AddSeconds(5).UtcTicks;
        listener.NoteNextTimeoutForTest(tracked, due);
        Assert.AreEqual(before, listener.WakeArmedForTest, "a loop-owned deadline never arms the listener timer");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task NonLoopDeadlineStillArmsListenerWake()
    {
        RequireLinuxLoop();
        int previous = H3OneThreadGate.DisableForTest();
        try
        {
            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await Listen(certificate);
            await using Pair pair = await Connect(listener);
            await EchoOnce(pair);
            object? tracked = listener.TrackedForTest(pair.Server);
            Assert.IsNotNull(tracked, "the live connection has a tracked entry");
            long due = DateTimeOffset.UtcNow.AddSeconds(5).UtcTicks;
            while (due <= DateTimeOffset.UtcNow.UtcTicks)
            {
                due = DateTimeOffset.UtcNow.AddSeconds(5).UtcTicks;
            }

            listener.NoteNextTimeoutForTest(tracked, due);
            long armed = listener.WakeArmedForTest;
            Assert.AreNotEqual(long.MaxValue, armed, "a non-loop session still arms the listener timer");
            Assert.IsTrue(armed <= due, "the armed wake is at or before the noted deadline");
        }
        finally
        {
            H3OneThreadGate.RestoreForTest(previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task GetStreamSendBacklogMatchesIndividualQueries()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1, 2, 3 }, completeWrites: false, cancel.Token);
        ManagedQuicStream inbound = await accept;
        int expectedUnsent = outbound.StreamSendUnsent;
        int expectedPending = outbound.StreamSendPending;
        outbound.GetStreamSendBacklog(out int unsent, out int pending);
        Assert.AreEqual(expectedUnsent, unsent);
        Assert.AreEqual(expectedPending, pending);
        await EchoOnce(pair);
        ManagedQuicStream idle = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        idle.GetStreamSendBacklog(out unsent, out pending);
        Assert.AreEqual(0, unsent);
        Assert.AreEqual(0, pending);
        _ = inbound;
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PausedWriterResumesOnlyAfterSendProgress()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        await WaitUntilNoTimeoutsArmed(pair, loop);

        using var added = new ManualResetEventSlim(false);
        using var ran = new ManualResetEventSlim(false);
        Action resume = () => ran.Set();
        loop.Post(() =>
        {
            loop.AddPausedWriter(resume);
            added.Set();
        });
        Assert.IsTrue(added.Wait(TimeSpan.FromSeconds(5)), "the paused writer was registered on the loop");
        Assert.IsFalse(
            ran.Wait(TimeSpan.FromMilliseconds(150)),
            "a turn without send progress does not resume paused writers, paused=" + loop.PausedWriterCountForTest
                + " pending=" + loop.PendingSendCountForTest
                + " waitMs=" + loop.LastWaitTimeoutMsForTest
                + " turns=" + loop.TurnCountForTest);
        await EchoOnce(pair);
        Assert.IsTrue(ran.Wait(TimeSpan.FromSeconds(5)), "an ACK/send progress turn resumes paused writers");
    }

    private static async Task WaitUntilNoTimeoutsArmed(Pair pair, ManagedQuicListener.OneThreadLoop loop)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            QuicConnectionSession server = pair.Server.SessionForTest;
            QuicConnectionSession client = pair.Client.SessionForTest;
            if (server.NextTimeout() is null
                && server.NextTimeoutTicksFast() == 0
                && client.NextTimeout() is null
                && client.NextTimeoutTicksFast() == 0
                && loop.PendingSendCountForTest == 0
                && loop.LastWaitTimeoutMsForTest == -1)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail(
            "the paused writer window needs both sessions quiesced with no armed timeout, serverNext="
            + (pair.Server.SessionForTest.NextTimeout()?.ToString("o") ?? "none")
            + " serverTicks=" + pair.Server.SessionForTest.NextTimeoutTicksFast()
            + " clientNext=" + (pair.Client.SessionForTest.NextTimeout()?.ToString("o") ?? "none")
            + " clientTicks=" + pair.Client.SessionForTest.NextTimeoutTicksFast()
            + " pending=" + loop.PendingSendCountForTest
            + " waitMs=" + loop.LastWaitTimeoutMsForTest);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SessionPausedWriterIgnoresNeighbourSendProgress()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(first.Server)!;
        await using Pair second = await ConnectOnLoop(listener, loop);
        await EchoOnce(first);
        await EchoOnce(second);
        DateTime settle = DateTime.UtcNow.AddSeconds(5);
        while ((loop.PendingSendCountForTest > 0 || (loop.LastWaitTimeoutMsForTest >= 0 && loop.LastWaitTimeoutMsForTest < 200)) && DateTime.UtcNow < settle)
        {
            await Task.Delay(10);
        }

        using var added = new ManualResetEventSlim(false);
        using var ran = new ManualResetEventSlim(false);
        Action resume = () => ran.Set();
        QuicConnectionSession sessionB = second.Server.SessionForTest;
        loop.Post(() =>
        {
            loop.AddPausedWriter(sessionB, resume);
            added.Set();
        });
        Assert.IsTrue(added.Wait(TimeSpan.FromSeconds(5)), "the session-B paused writer was registered on the loop");
        await EchoOnce(first);
        Assert.IsFalse(
            ran.Wait(TimeSpan.FromMilliseconds(150)),
            "session A send progress does not resume a writer paused on session B, paused=" + loop.PausedWriterCountForTest);
        await EchoOnce(second);
        Assert.IsTrue(ran.Wait(TimeSpan.FromSeconds(5)), "session B send progress resumes the writer paused on session B");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SessionPausedWriterResumeClearsTheSessionFlag()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        QuicConnectionSession session = pair.Server.SessionForTest;
        await EchoOnce(pair);
        DateTime settle = DateTime.UtcNow.AddSeconds(5);
        while ((loop.PendingSendCountForTest > 0 || (loop.LastWaitTimeoutMsForTest >= 0 && loop.LastWaitTimeoutMsForTest < 200)) && DateTime.UtcNow < settle)
        {
            await Task.Delay(10);
        }

        for (int cycle = 0; cycle < 2; cycle++)
        {
            using var added = new ManualResetEventSlim(false);
            using var ran = new ManualResetEventSlim(false);
            Action resume = () => ran.Set();
            loop.Post(() =>
            {
                loop.AddPausedWriter(session, resume);
                added.Set();
            });
            Assert.IsTrue(added.Wait(TimeSpan.FromSeconds(5)), "the paused writer was registered on the loop");
            Assert.IsTrue(session.HasLoopPausedWriters, "a paused writer is visible on the session");
            await EchoOnce(pair);
            Assert.IsTrue(ran.Wait(TimeSpan.FromSeconds(5)), "send progress resumes the paused writer");
            settle = DateTime.UtcNow.AddSeconds(5);
            while (session.HasLoopPausedWriters && DateTime.UtcNow < settle)
            {
                await Task.Delay(10);
            }

            Assert.IsFalse(session.HasLoopPausedWriters, "resuming the writer clears the session pause flag");
            Assert.AreEqual(0, loop.PausedWriterCountForTest, "no paused writer stays registered on the loop");
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SessionCloseResumesItsPausedWriter()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        DateTime settle = DateTime.UtcNow.AddSeconds(5);
        while ((loop.PendingSendCountForTest > 0 || (loop.LastWaitTimeoutMsForTest >= 0 && loop.LastWaitTimeoutMsForTest < 200)) && DateTime.UtcNow < settle)
        {
            await Task.Delay(10);
        }

        using var added = new ManualResetEventSlim(false);
        using var ran = new ManualResetEventSlim(false);
        using var hold = new ManualResetEventSlim(false);
        Action resume = () => ran.Set();
        QuicConnectionSession session = pair.Server.SessionForTest;
        loop.Post(() =>
        {
            loop.AddPausedWriter(session, resume);
            added.Set();
            // Park before UDP, timeout, or flush can count as send progress and resume the writer.
            hold.Wait(TimeSpan.FromSeconds(10));
        });
        try
        {
            Assert.IsTrue(added.Wait(TimeSpan.FromSeconds(5)), "the paused writer was registered on the loop");
            Assert.IsFalse(ran.IsSet, "the writer stays paused until the session closes or makes send progress");
            Assert.AreEqual(1, loop.PausedWriterCountForTest, "the paused writer is still registered on the loop");
            session.Dispose();
            Assert.IsFalse(ran.IsSet, "closing the session resumes the writer on the loop, not on the disposing thread");
        }
        finally
        {
            hold.Set();
        }

        Assert.IsTrue(ran.Wait(TimeSpan.FromSeconds(5)), "closing the owning session resumes its paused writer");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task TimeoutMsUsesTheCachedDeadlineWithoutTheGate()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            try
            {
                _ = loop.RecomputeDeadlineForTest();
                int before = loop.DeadlineGateAcquireCountForTest;
                int first = loop.TimeoutMsForTest();
                int second = loop.TimeoutMsForTest();
                Assert.AreEqual(before, loop.DeadlineGateAcquireCountForTest, "a clean deadline cache lets TimeoutMs skip the gate");
                Assert.AreEqual(first, second, "two cached TimeoutMs reads agree");
                done.TrySetResult(true);
            }
            catch (Exception error)
            {
                done.TrySetException(error);
            }
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
