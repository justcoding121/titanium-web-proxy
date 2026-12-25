#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// A timeout tick reports only the work it actually left behind. An idle connection with no due deadline must not queue a
/// flush or scan its streams, and a posted flush runs its actor turn on the same pool item instead of queueing a second.
/// </summary>
[TestClass]
public sealed class QuicTimeoutWorkTests
{
    [TestMethod]
    public async Task AnIdleConnectionReportsNoTimeoutWork()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        session.Timeout(DateTimeOffset.MinValue, out bool flush, out bool notify);
        Assert.IsFalse(flush, "an idle connection with no due deadline has nothing to flush");
        Assert.IsFalse(notify, "an idle open connection has no reader to wake");
    }

    [TestMethod]
    public async Task ADueLossDeadlineReportsAFlush()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        DateTimeOffset due = session.NextTimeout() ?? throw new AssertFailedException("The loss timer was not armed.");
        session.Timeout(due, out bool flush, out bool notify);
        Assert.IsTrue(flush, "a due loss timer staged a retransmit that needs a flush");
        Assert.IsFalse(notify, "the connection is still open");
    }

    [TestMethod]
    public async Task AnIdleTimeoutCloseReportsANotify()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = HandshakeClient(certificate, idleTimeoutMs: 1);
        var transport = new CountingTransport();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        await session.FlushAsync();

        session.Timeout(DateTimeOffset.UtcNow.AddHours(1), out bool flush, out bool notify);
        Assert.IsTrue(notify, "a closed connection must wake its parked readers");
        Assert.IsFalse(flush, "an idle timeout stages no packet");
        Assert.IsTrue(session.IsClosed);
    }

    [TestMethod]
    public async Task AnIdleTimeoutCloseFailsAParkedPeerAcceptOffTheGate()
    {
        // The idle timeout applies only after the handshake (RFC 9000 section 10.1).
        using X509Certificate2 certificate = Certificate();
        using var core = HandshakeClient(certificate, idleTimeoutMs: 1);
        var transport = new CountingTransport();
        using var session = new QuicConnectionSession(core, transport, new IPEndPoint(IPAddress.Loopback, 9), new IPEndPoint(IPAddress.Loopback, 10), ownsTransport: false);
        await session.FlushAsync();
        ValueTask<ulong> wait = session.WaitPeerStreamAsync(CancellationToken.None);
        Assert.IsFalse(wait.IsCompleted);

        int resumeThread = 0;
        bool gateHeld = true;
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        wait.GetAwaiter().OnCompleted(() =>
        {
            resumeThread = Environment.CurrentManagedThreadId;
            gateHeld = session.IsGateHeldByCurrentThread;
            try
            {
                _ = wait.GetAwaiter().GetResult();
                done.TrySetResult(null);
            }
            catch (Exception error)
            {
                done.TrySetResult(error);
            }
        });

        int callerThread = Environment.CurrentManagedThreadId;
        session.Timeout(DateTimeOffset.UtcNow.AddHours(1));
        Exception? error = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsInstanceOfType<QuicException>(error);
        Assert.IsFalse(gateHeld, "the failed accept must not resume under the connection gate");
        Assert.AreNotEqual(callerThread, resumeThread, "the failed accept must resume asynchronously");
    }

    [TestMethod]
    public async Task RequestFlushSignalsTheReactor()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        int beforePosts = session.FlushPostsForTest;
        int beforeRuns = session.ReactorRunsForTest;
        session.RequestFlush();
        Assert.AreEqual(beforePosts + 1, session.FlushPostsForTest, "the request posts one flush");

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.ReactorRunsForTest == beforeRuns && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.ReactorRunsForTest > beforeRuns, "the send reactor processed the posted flush");
    }

    [TestMethod]
    public async Task TheSendReactorRecordsItsManagedThreadId()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        int beforeRuns = session.ReactorRunsForTest;
        session.RequestFlush();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.ReactorRunsForTest == beforeRuns && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.ReactorRunsForTest > beforeRuns, "the send reactor ran");
        Assert.IsTrue(session.ReactorThreadIdForTest > 0, "the reactor recorded its managed thread id");
        Assert.AreNotEqual(
            Environment.CurrentManagedThreadId,
            session.ReactorThreadIdForTest,
            "the reactor runs on its own dedicated thread");
    }

    [TestMethod]
    public void APostedFlushClaimsTheActorWithoutASecondPoolItem()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);

        var left = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        var right = new ManagedQuicStream(session, 4, QuicStreamType.Bidirectional);
        session.AddStream(left);
        session.AddStream(right);
        session.EnableCoalesceForTest();
        session.EnqueueDirty(left);
        session.EnqueueDirty(right);

        int before = session.ActorInlineRunsForTest;
        session.PostedFlushForTest();
        Assert.AreEqual(
            before + 1,
            session.ActorInlineRunsForTest,
            "the posted flush claimed the actor without queueing a second pool item");
    }

    [TestMethod]
    public async Task NextTimeoutFastMatchesTheArmedDeadlineWithoutTheGate()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        await session.FlushAsync();

        DateTimeOffset? slow = session.NextTimeout();
        Assert.IsNotNull(slow, "the loss timer was armed");
        Assert.AreEqual(
            slow.Value.UtcTicks,
            session.NextTimeoutFast()?.UtcTicks,
            "the lock-free read publishes the same deadline");

        // Hold the session gate on another thread: the lock-free read must still return promptly.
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
            Assert.AreEqual(
                slow.Value.UtcTicks,
                session.NextTimeoutFast()?.UtcTicks,
                "the lock-free read does not wait on the session gate");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public async Task PublishingANextTimeoutNotifiesTheObserver()
    {
        using var core = new QuicConnectionCore();
        var transport = new CountingTransport();
        using var session = NewClientSession(core, transport);
        long observed = 0;
        session.SetNextTimeoutObserver(ticks => Volatile.Write(ref observed, ticks));
        await session.FlushAsync();

        DateTimeOffset? armed = session.NextTimeout();
        Assert.IsNotNull(armed, "the loss timer was armed");
        Assert.AreEqual(
            armed.Value.UtcTicks,
            Volatile.Read(ref observed),
            "the observer saw the deadline the session published");
    }

    [TestMethod]
    public async Task CachedEarliestDeadlineLowersAndRecomputesWhenTheHolderMovesLater()
    {
        await using ManagedQuicListener listener = CreateInjectedListener();
        using var coreA = new QuicConnectionCore();
        using var coreB = new QuicConnectionCore();
        using var sessionA = NewClientSession(coreA, new CountingTransport());
        using var sessionB = NewClientSession(coreB, new CountingTransport());
        object trackedA = listener.AddConnectionForTest([1, 2, 3, 4], sessionA);
        object trackedB = listener.AddConnectionForTest([5, 6, 7, 8], sessionB);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long a = now.AddMilliseconds(100).UtcTicks;
        long b = now.AddMilliseconds(200).UtcTicks;

        sessionA.SetNextTimeoutTicksForTest(a);
        sessionB.SetNextTimeoutTicksForTest(b);
        listener.NoteNextTimeoutForTest(trackedA, a);
        listener.NoteNextTimeoutForTest(trackedB, b);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), listener.NextDelayForTest(now), "the earliest deadline is cached");
        Assert.IsFalse(listener.DeadlineDirtyForTest, "a non-minimum connection moving later does not dirty the cache");

        long aLater = now.AddMilliseconds(300).UtcTicks;
        sessionA.SetNextTimeoutTicksForTest(aLater);
        listener.NoteNextTimeoutForTest(trackedA, aLater);
        Assert.IsTrue(listener.DeadlineDirtyForTest, "the minimum holder moving later dirties the cache");
        Assert.AreEqual(TimeSpan.FromMilliseconds(200), listener.NextDelayForTest(now), "the recompute finds the new minimum");
        Assert.IsFalse(listener.DeadlineDirtyForTest, "the recompute clears the dirty flag");
    }

    [TestMethod]
    public async Task CachedEarliestDeadlineSkipsARemovedConnection()
    {
        await using ManagedQuicListener listener = CreateInjectedListener();
        using var core = new QuicConnectionCore();
        using var session = NewClientSession(core, new CountingTransport());
        byte[] id = [9, 9, 9, 9];
        object tracked = listener.AddConnectionForTest(id, session);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long due = now.AddMilliseconds(50).UtcTicks;

        session.SetNextTimeoutTicksForTest(due);
        listener.NoteNextTimeoutForTest(tracked, due);
        Assert.AreEqual(TimeSpan.FromMilliseconds(50), listener.NextDelayForTest(now), "the deadline is cached");

        Assert.IsTrue(listener.RemoveConnectionForTest(id, tracked));
        Assert.IsTrue(listener.DeadlineDirtyForTest, "removing the minimum holder dirties the cache");
        Assert.AreEqual(TimeSpan.MaxValue, listener.NextDelayForTest(now), "no live connection has a deadline");
    }

    [TestMethod]
    public async Task NextDelayDoesNotTakeTheListenerGate()
    {
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowManagedStackUnderFips = true,
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions(),
                }),
            },
            new IPEndPoint(IPAddress.Loopback, 443),
            (_, _, _) => ValueTask.CompletedTask);

        object gate = typeof(ManagedQuicListener)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(listener)!;
        MethodInfo nextDelay = typeof(ManagedQuicListener)
            .GetMethod("NextDelay", BindingFlags.Instance | BindingFlags.NonPublic)!;

        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            lock (gate)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        })
        {
            IsBackground = true,
        };
        holder.Start();
        Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(5)), "the listener gate was taken");
        try
        {
            Task<TimeSpan> scan = Task.Run(() => (TimeSpan)nextDelay.Invoke(listener, [DateTimeOffset.UtcNow])!);
            Assert.IsTrue(scan.Wait(TimeSpan.FromSeconds(5)), "NextDelay must not wait on the listener gate");
            Assert.AreEqual(TimeSpan.MaxValue, scan.Result, "an empty listener has no deadline");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }

    private static ManagedQuicListener CreateInjectedListener() =>
        ManagedQuicListener.CreateInjected(
            new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowManagedStackUnderFips = true,
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions(),
                }),
            },
            new IPEndPoint(IPAddress.Loopback, 443),
            (_, _, _) => ValueTask.CompletedTask);

    private static QuicConnectionSession NewClientSession(QuicConnectionCore core, IUdpPacketTransport transport, ulong idleTimeoutMs = 30_000)
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(
            QuicConnectionSession.PathOf(local, remote),
            localId,
            QuicConnectionSession.NewConnectionId(),
            QuicConnectionSession.Parameters(client: true, localId, idleTimeoutMs: idleTimeoutMs));
        return session;
    }

    private static QuicConnectionCore HandshakeClient(X509Certificate2 certificate, ulong idleTimeoutMs)
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] serverId = QuicConnectionSession.NewConnectionId();
        var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        client.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId, idleTimeoutMs: idleTimeoutMs), serverName: "localhost");
        server.StartServer(serverId, certificate, QuicConnectionSession.Parameters(client: false, serverId, idleTimeoutMs: idleTimeoutMs));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 80; i++)
        {
            int count = client.PollTransmit(now, buffer, out PathInfo txPath);
            if (count > 0)
            {
                server.HandleDatagram(now, buffer.AsSpan(0, count), txPath);
            }

            count = server.PollTransmit(now, buffer, out txPath);
            if (count > 0)
            {
                client.HandleDatagram(now, buffer.AsSpan(0, count), txPath);
            }
        }

        Assert.IsTrue(client.HandshakeComplete);
        return client;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class CountingTransport : IUdpPacketTransport
    {
        public int Sends;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public int PathProbeLimit => 0;

        public int ReceiveBufferBytes => 0;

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

        public int ReceiveQueued(int maximum) => 0;

        public ReadOnlySpan<byte> QueuedDatagram(int index) => default;

        public void ReleaseQueued()
        {
        }

        public void Dispose()
        {
        }
    }
}
