#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The send reactor is a small fixed pool shared by every connection instead of one dedicated thread per connection.
/// These tests drive the pool and the per-session drain directly: a wake that arrives while a drain is claimed is not
/// lost, two pool threads never drain one session at once, and a disposed session no-ops and releases its claim.
/// </summary>
[TestClass]
public sealed class QuicSendReactorPoolTests
{
    [TestMethod]
    [Timeout(15000)]
    public async Task SendReactorPoolIsSharedAndBounded()
    {
        Assert.IsTrue(
            SendReactorPool.ThreadCountForTest is >= 2 and <= 8,
            "the shared send reactor pool has a small fixed thread count");

        const int sessions = 16;
        var created = new QuicConnectionSession[sessions];
        var cores = new QuicConnectionCore[sessions];
        try
        {
            for (int i = 0; i < sessions; i++)
            {
                cores[i] = new QuicConnectionCore();
                created[i] = NewClientSession(cores[i], new CountingTransport());
                created[i].RequestFlush();
            }

            await WaitUntilAsync(
                () => AllRan(created),
                "every session ran on the shared send reactor pool");

            var threads = new HashSet<int>();
            for (int i = 0; i < sessions; i++)
            {
                Assert.IsTrue(created[i].ReactorRunsForTest > 0, "session " + i + " ran on the shared send reactor pool");
                threads.Add(created[i].ReactorThreadIdForTest);
            }

            Assert.IsTrue(
                threads.Count <= SendReactorPool.ThreadCountForTest,
                "the send reactor threads are shared across connections, not one per connection");
        }
        finally
        {
            for (int i = 0; i < sessions; i++)
            {
                created[i]?.Dispose();
                cores[i]?.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task SendReactorPoolEnqueueLosesNoWakeup()
    {
        const int sessions = 64;
        var created = new QuicConnectionSession[sessions];
        var cores = new QuicConnectionCore[sessions];
        try
        {
            for (int i = 0; i < sessions; i++)
            {
                cores[i] = new QuicConnectionCore();
                created[i] = NewClientSession(cores[i], new CountingTransport());
            }

            // Enqueue from several threads at once so the lock-free handoff is exercised under contention.
            Parallel.For(0, sessions, i => created[i].RequestFlush());

            await WaitUntilAsync(
                () => AllRan(created),
                "every session ran on the shared send reactor pool");

            for (int i = 0; i < sessions; i++)
            {
                Assert.IsTrue(created[i].ReactorRunsForTest > 0, "session " + i + " lost its send reactor wakeup");
            }
        }
        finally
        {
            for (int i = 0; i < sessions; i++)
            {
                created[i]?.Dispose();
                cores[i]?.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(15000)]
    [DoNotParallelize]
    public async Task SendReactorPoolCoalescedBurstDrainsEverySessionAndParks()
    {
        const int sessions = 64;
        var created = new QuicConnectionSession[sessions];
        var cores = new QuicConnectionCore[sessions];
        try
        {
            for (int i = 0; i < sessions; i++)
            {
                cores[i] = new QuicConnectionCore();
                created[i] = NewClientSession(cores[i], new CountingTransport());
            }

            // Enqueue the whole burst from one thread so the pool sees many wakes while its reactors are still waking.
            for (int i = 0; i < sessions; i++)
            {
                created[i].RequestFlush();
            }

            await WaitUntilAsync(
                () => AllRan(created),
                "every session ran on the shared send reactor pool");

            for (int i = 0; i < sessions; i++)
            {
                Assert.IsTrue(created[i].ReactorRunsForTest > 0, "session " + i + " lost its coalesced send reactor wakeup");
            }

            await WaitUntilAsync(
                () => SendReactorPool.ParkedForTest > 0,
                "an idle send reactor parks instead of spinning");
        }
        finally
        {
            for (int i = 0; i < sessions; i++)
            {
                created[i]?.Dispose();
                cores[i]?.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task SendReactorWakeDuringADrainIsNotLost()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            session.RunWithGate(() =>
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            });
        })
        {
            IsBackground = true,
        };
        holder.Start();
        Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(5)), "the session gate was taken");
        try
        {
            session.RequestFlush();
            await WaitUntilAsync(
                () => session.SendClaimedForTest && session.ReactorRunsForTest == 1,
                "a pool thread claimed the session and blocked on the gate");

            // A second wake arrives while the pool thread is mid-drain. The pool thread that dequeues it cannot claim
            // the session, so the wake must stay pending until the draining thread re-checks it.
            session.WakeSendReactorForTest();
            await Task.Delay(50);
            Assert.IsTrue(session.SendClaimedForTest, "the draining thread still owns the session");
            Assert.IsTrue(session.SendWakeSignaledForTest, "the mid-drain wake stayed pending");
            Assert.AreEqual(1, session.ReactorRunsForTest, "no second pool thread ran the session");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }

        await WaitUntilAsync(
            () => !session.SendClaimedForTest,
            "the draining thread released the session");

        Assert.AreEqual(2, session.ReactorRunsForTest, "the mid-drain wake ran exactly one more drain");
        Assert.IsFalse(session.SendWakeSignaledForTest, "the pending wake was consumed");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task SendReactorDrainIsSerializedAcrossConcurrentWakes()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            session.RunWithGate(() =>
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            });
        })
        {
            IsBackground = true,
        };
        holder.Start();
        Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(5)), "the session gate was taken");
        try
        {
            session.RequestFlush();
            await WaitUntilAsync(
                () => session.SendClaimedForTest && session.ReactorRunsForTest == 1,
                "a pool thread claimed the session and blocked on the gate");

            // A second pool thread that dequeues the same session must not run it while the first owns the claim.
            session.RunSendReactorDrain();
            Assert.AreEqual(1, session.ReactorRunsForTest, "a second drain did not run while the claim was held");
            Assert.IsTrue(session.SendClaimedForTest, "the first drain still owns the session");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }

        await WaitUntilAsync(
            () => !session.SendClaimedForTest,
            "the draining thread released the session");
        Assert.AreEqual(1, session.ReactorRunsForTest, "the session ran exactly one drain");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task SendReactorDrainNoOpsOnADisposedSessionAndReleasesTheClaim()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        var session = NewClientSession(core, transport);
        await session.FlushAsync();

        // A wake is pending when the session is disposed before any pool thread drains it.
        typeof(QuicConnectionSession)
            .GetField("_sendWakeSignaled", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, 1);
        session.Dispose();

        session.RunSendReactorDrain();

        Assert.AreEqual(0, session.ReactorRunsForTest, "a disposed session runs no send reactor work");
        Assert.IsFalse(session.SendClaimedForTest, "the drain released its claim on the disposed session");
        Assert.IsFalse(session.SendWakeSignaledForTest, "the pending wake was consumed");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task SendReactorPoolEnqueueThenDisposeReleasesTheClaim()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        var session = NewClientSession(core, transport);
        await session.FlushAsync();

        session.WakeSendReactorForTest();
        session.Dispose();

        await WaitUntilAsync(
            () => !session.SendWakeSignaledForTest && !session.SendClaimedForTest,
            "the pool consumed the disposed session's wake and released its claim");
        Assert.IsFalse(session.SendClaimedForTest, "a disposed session never keeps the send reactor claim");
    }

    private static bool AllRan(QuicConnectionSession[] sessions)
    {
        for (int i = 0; i < sessions.Length; i++)
        {
            if (sessions[i].ReactorRunsForTest == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(condition(), message);
    }

    private static QuicConnectionSession NewClientSession(QuicConnectionCore core, IUdpPacketTransport transport)
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(
            QuicConnectionSession.PathOf(local, remote),
            localId,
            QuicConnectionSession.NewConnectionId(),
            QuicConnectionSession.Parameters(client: true, localId));
        return session;
    }

    private sealed class CountingTransport : IUdpPacketTransport
    {
        public int Sends;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sends);
            return ValueTask.FromResult(datagram.Length);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint remote, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sends);
            return ValueTask.FromResult(datagrams.Length);
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, LocalEndpoint));

        public void Dispose()
        {
        }
    }
}
