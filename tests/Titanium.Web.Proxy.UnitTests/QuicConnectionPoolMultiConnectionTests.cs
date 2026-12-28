using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Adaptive multi-connection behavior of <see cref="QuicConnectionPool" />.
/// </summary>
[TestClass]
public class QuicConnectionPoolMultiConnectionTests
{
    private const string Key = "pool-key";

    [TestMethod]
    public async Task CapOne_ConcurrentAcquires_ShareASingleHandshake()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ResourceLimits = proxy.ResourceLimits.WithMaxOriginQuicConnectionsPerAuthority(1);
        var factory = new CountingQuicFactory(proxy);
        await using var pool = new QuicConnectionPool(proxy, factory);

        var tasks = new Task<QuicServerConnection>[32];
        for (var i = 0; i < tasks.Length; i++)
            tasks[i] = pool.GetOrCreateAsync("origin.example", 443, null, null, null, CancellationToken.None,
                precomputedCacheKey: Key).AsTask();

        var connections = await Task.WhenAll(tasks);
        foreach (var connection in connections)
            Assert.AreSame(connections[0], connection);

        Assert.AreEqual(1, factory.CreateCount);
        Assert.AreEqual(1, pool.LiveConnectionCountForTests(Key));
        foreach (var connection in connections)
            await QuicConnectionPool.ReleaseAsync(connection);
    }

    [TestMethod]
    public async Task AdaptiveCap_StaysAtOneUnderSoftCap_ThenScalesAndStopsAtCap()
    {
        using var proxy = new ProxyServer(false, false, false);
        // soft cap = 64 / (4 * 4) = 4. Four in-flight streams stay on one connection.
        proxy.ResourceLimits = proxy.ResourceLimits
            .WithMaxConcurrentStreamsPerConnection(64)
            .WithMaxOriginQuicConnectionsPerAuthority(4);
        var factory = new CountingQuicFactory(proxy);
        await using var pool = new QuicConnectionPool(proxy, factory);

        var held = new List<QuicServerConnection>();
        for (var i = 0; i < 4; i++)
            held.Add(await Acquire(pool));

        Assert.AreEqual(1, factory.CreateCount, "Low concurrency must stay on the first connection.");
        Assert.AreEqual(1, pool.LiveConnectionCountForTests(Key));

        var guard = 0;
        while (factory.CreateCount < 4 && guard++ < 40)
            held.Add(await Acquire(pool));

        Assert.AreEqual(4, factory.CreateCount);
        Assert.AreEqual(4, pool.LiveConnectionCountForTests(Key));

        // The connection that just opened is under the soft cap. Fill it, then the next streams
        // must stay on the four members and spread onto the least loaded.
        for (var i = 0; i < 3; i++)
            held.Add(await Acquire(pool));
        Assert.AreEqual(4, factory.CreateCount);

        var fifth = await Acquire(pool);
        var sixth = await Acquire(pool);
        Assert.AreEqual(4, factory.CreateCount, "The pool must stop dialing at the cap.");
        Assert.AreNotSame(fifth, sixth, "Further streams go to the least-loaded member.");
        Assert.AreEqual(4, pool.LiveConnectionCountForTests(Key));

        foreach (var connection in held)
            await QuicConnectionPool.ReleaseAsync(connection);
        await QuicConnectionPool.ReleaseAsync(fifth);
        await QuicConnectionPool.ReleaseAsync(sixth);
    }

    [TestMethod]
    public async Task ConcurrentDial_NeverExceedsCap_AndDisposesSpare()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ResourceLimits = proxy.ResourceLimits
            .WithMaxConcurrentStreamsPerConnection(8)
            .WithMaxOriginQuicConnectionsPerAuthority(2);
        var factory = new CountingQuicFactory(proxy) { HandshakeDelay = TimeSpan.FromMilliseconds(40) };
        await using var pool = new QuicConnectionPool(proxy, factory);

        QuicServerConnection? injected = null;
        pool.BeforePublishForTests = (key, _) =>
        {
            // Only the dial that would publish the third connection races a filler in.
            if (factory.CreateCount != 2 || injected != null)
                return Task.CompletedTask;
            injected = QuicServerConnection.CreateDetachedForTests(proxy, "origin.example", 443, key);
            pool.AddLiveMemberForTests(key, injected);
            return Task.CompletedTask;
        };

        var tasks = new Task<QuicServerConnection>[12];
        for (var i = 0; i < tasks.Length; i++)
            tasks[i] = Acquire(pool).AsTask();

        var connections = await Task.WhenAll(tasks);
        var distinct = connections.Distinct().Count();
        Assert.IsTrue(distinct <= 2, $"live members handed out: {distinct}");
        Assert.IsTrue(pool.LiveConnectionCountForTests(Key) <= 2);
        foreach (var created in factory.Created)
        {
            var handedOut = false;
            foreach (var connection in connections)
            {
                if (ReferenceEquals(connection, created))
                    handedOut = true;
            }

            if (!handedOut)
                Assert.IsTrue(created.IsClosed, "A spare handshake must be disposed.");
        }

        foreach (var connection in connections)
            await QuicConnectionPool.ReleaseAsync(connection);
    }

    [TestMethod]
    public async Task Invalidate_RemovesOnlyThatMember()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ResourceLimits = proxy.ResourceLimits
            .WithMaxConcurrentStreamsPerConnection(16)
            .WithMaxOriginQuicConnectionsPerAuthority(4);
        var factory = new CountingQuicFactory(proxy);
        await using var pool = new QuicConnectionPool(proxy, factory);

        var first = await Acquire(pool);
        var second = await Acquire(pool);
        Assert.AreNotSame(first, second);

        await pool.InvalidateAsync(first);
        await QuicConnectionPool.ReleaseAsync(second);
        var third = await Acquire(pool);

        Assert.IsTrue(first.IsClosed);
        Assert.IsFalse(second.IsClosed);
        Assert.AreSame(second, third);
        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(1, pool.LiveConnectionCountForTests(Key));
        await QuicConnectionPool.ReleaseAsync(third);
    }

    [TestMethod]
    public async Task IdleEviction_DropsExtrasToOneWarmSurvivor_ThenToZero()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ResourceLimits = proxy.ResourceLimits
            .WithMaxConcurrentStreamsPerConnection(16)
            .WithMaxOriginQuicConnectionsPerAuthority(4);
        var factory = new CountingQuicFactory(proxy);
        await using var pool = new QuicConnectionPool(proxy, factory, startBackgroundSweep: false);

        var oldest = await Acquire(pool);
        var middle = await Acquire(pool);
        var newest = await Acquire(pool);
        await QuicConnectionPool.ReleaseAsync(oldest);
        await QuicConnectionPool.ReleaseAsync(middle);
        await QuicConnectionPool.ReleaseAsync(newest);

        var now = DateTime.UtcNow;
        oldest.LastAccess = now.AddSeconds(-90);
        middle.LastAccess = now.AddSeconds(-60);
        newest.LastAccess = now.AddSeconds(-45);

        await pool.SweepIdleForTests();
        Assert.AreEqual(1, pool.LiveConnectionCountForTests(Key));
        Assert.IsTrue(oldest.IsClosed);
        Assert.IsTrue(middle.IsClosed);
        Assert.IsFalse(newest.IsClosed, "The newest idle connection stays warm.");

        newest.LastAccess = DateTime.UtcNow.AddSeconds(-45);
        await pool.SweepIdleForTests();
        Assert.AreEqual(0, pool.LiveConnectionCountForTests(Key));
        Assert.IsTrue(newest.IsClosed);
    }

    [TestMethod]
    public async Task IdleEviction_InterestBlocksEmptyEntryRemoval()
    {
        using var proxy = new ProxyServer(false, false, false);
        var factory = new CountingQuicFactory(proxy);
        await using var pool = new QuicConnectionPool(proxy, factory, startBackgroundSweep: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.DuringHandshake = async cancellationToken =>
        {
            await pool.SweepIdleForTests();
            await release.Task.WaitAsync(cancellationToken);
        };

        var pending = Acquire(pool);
        var first = await WaitUntilCreateStarted(factory, pending);
        release.TrySetResult();
        var created = await first;
        var second = await Acquire(pool);

        Assert.AreSame(created, second);
        Assert.AreEqual(1, factory.CreateCount,
            "A sweep during dial must not drop the entry the dialer already pinned.");
        await QuicConnectionPool.ReleaseAsync(created);
        await QuicConnectionPool.ReleaseAsync(second);
    }

    [TestMethod]
    public async Task PeerStreamCredit_DialsAnotherConnectionBeforeTheSoftCap()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ResourceLimits = proxy.ResourceLimits.WithMaxOriginQuicConnectionsPerAuthority(4);
        var factory = new CountingQuicFactory(proxy);
        factory.OnCreated = connection =>
        {
            if (factory.CreateCount == 1)
                connection.TestPeerBidiCreditRemaining = 0;
        };
        await using var pool = new QuicConnectionPool(proxy, factory);

        var first = await Acquire(pool);
        var second = await Acquire(pool);
        var third = await Acquire(pool);

        Assert.AreNotSame(first, second);
        Assert.AreSame(second, third);
        Assert.AreEqual(2, factory.CreateCount);
        await QuicConnectionPool.ReleaseAsync(first);
        await QuicConnectionPool.ReleaseAsync(second);
        await QuicConnectionPool.ReleaseAsync(third);
    }

    private static ValueTask<QuicServerConnection> Acquire(QuicConnectionPool pool) =>
        pool.GetOrCreateAsync("origin.example", 443, null, null, null, CancellationToken.None,
            precomputedCacheKey: Key);

    private static async Task<Task<QuicServerConnection>> WaitUntilCreateStarted(
        CountingQuicFactory factory, ValueTask<QuicServerConnection> pending)
    {
        var task = pending.AsTask();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (factory.CreateCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.IsTrue(factory.CreateCount >= 1, "The handshake did not start.");
        return task;
    }

    private sealed class CountingQuicFactory : IQuicConnectionFactory
    {
        private readonly ProxyServer _proxy;
        private int _createCount;
        private readonly List<QuicServerConnection> _created = new();

        public CountingQuicFactory(ProxyServer proxy) => _proxy = proxy;

        public int CreateCount => Volatile.Read(ref _createCount);

        public IReadOnlyList<QuicServerConnection> Created => _created;

        public TimeSpan HandshakeDelay { get; set; }

        public Action<QuicServerConnection>? OnCreated { get; set; }

        public Func<CancellationToken, Task>? DuringHandshake { get; set; }

        public async Task<QuicServerConnection> CreateAsync(
            string connectHost,
            string sniHost,
            int port,
            IPEndPoint? upStreamEndPoint,
            IExternalProxy? upStreamProxy,
            string cacheKey,
            RemoteCertificateValidationCallback? remoteCertificateValidationCallback,
            CancellationToken cancellationToken,
            bool failFastHandshake = true,
            UpstreamTlsMaterial? tlsMaterial = null)
        {
            var count = Interlocked.Increment(ref _createCount);
            if (DuringHandshake != null)
                await DuringHandshake(cancellationToken);
            else if (HandshakeDelay > TimeSpan.Zero)
                await Task.Delay(HandshakeDelay, cancellationToken);
            else
                await Task.Yield();

            var connection = QuicServerConnection.CreateDetachedForTests(_proxy, sniHost, port, cacheKey);
            lock (_created)
                _created.Add(connection);
            if (count == 1)
                OnCreated?.Invoke(connection);
            else
                OnCreated?.Invoke(connection);
            return connection;
        }
    }
}

/// <summary>
///     The environment override is process-wide, so this class does not run beside other tests.
/// </summary>
[TestClass]
[DoNotParallelize]
public class QuicConnectionPoolEnvCapTests
{
    private const string Env = "TITANIUM_MAX_QUIC_CONNS_PER_ORIGIN";

    [TestMethod]
    public async Task EnvCapOne_SharesOneConnection_UntilAnExplicitLimitWins()
    {
        var previous = Environment.GetEnvironmentVariable(Env);
        Environment.SetEnvironmentVariable(Env, "1");
        try
        {
            using var proxy = new ProxyServer(false, false, false);
            proxy.ResourceLimits = proxy.ResourceLimits.WithMaxConcurrentStreamsPerConnection(16);
            var factory = new CountingFactory(proxy);
            await using var pool = new QuicConnectionPool(proxy, factory);

            var first = await Acquire(pool);
            var second = await Acquire(pool);
            Assert.AreSame(first, second);
            Assert.AreEqual(1, factory.CreateCount);
            await QuicConnectionPool.ReleaseAsync(first);
            await QuicConnectionPool.ReleaseAsync(second);

            proxy.ResourceLimits = proxy.ResourceLimits.WithMaxOriginQuicConnectionsPerAuthority(4);
            var third = await Acquire(pool);
            var fourth = await Acquire(pool);
            Assert.AreNotSame(third, fourth);
            Assert.AreEqual(2, factory.CreateCount);
            await QuicConnectionPool.ReleaseAsync(third);
            await QuicConnectionPool.ReleaseAsync(fourth);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Env, previous);
        }
    }

    private static ValueTask<QuicServerConnection> Acquire(QuicConnectionPool pool) =>
        pool.GetOrCreateAsync("origin.example", 443, null, null, null, CancellationToken.None,
            precomputedCacheKey: "env-key");

    private sealed class CountingFactory : IQuicConnectionFactory
    {
        private readonly ProxyServer _proxy;
        private int _createCount;

        public CountingFactory(ProxyServer proxy) => _proxy = proxy;

        public int CreateCount => Volatile.Read(ref _createCount);

        public async Task<QuicServerConnection> CreateAsync(
            string connectHost, string sniHost, int port, IPEndPoint? upStreamEndPoint,
            IExternalProxy? upStreamProxy, string cacheKey,
            RemoteCertificateValidationCallback? remoteCertificateValidationCallback,
            CancellationToken cancellationToken, bool failFastHandshake = true,
            UpstreamTlsMaterial? tlsMaterial = null)
        {
            Interlocked.Increment(ref _createCount);
            await Task.Yield();
            return QuicServerConnection.CreateDetachedForTests(_proxy, sniHost, port, cacheKey);
        }
    }
}
