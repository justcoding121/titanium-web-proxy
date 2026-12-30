using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class TcpConnectionPoolCacheTests
{
    [TestMethod]
    public async Task ReleaseRemembersTheBucketAndSkipsTheDictionary()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var (local, peer) = Pair();
        using (peer)
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "pool-cache");
            await factory.Release(connection);
            TcpConnectionFactory.ConnectionBucket? bucket = connection.PoolBucket;
            Assert.IsNotNull(bucket);
            Assert.IsFalse(bucket.IsRemoved);

            Assert.IsTrue(factory.TryRentPooled(proxy, "pool-cache", null, out TcpServerConnection? rented));
            Assert.AreSame(connection, rented);
            ConcurrentDictionary<string, TcpConnectionFactory.ConnectionBucket> cache = Cache(factory);
            Assert.IsTrue(cache.TryRemove("pool-cache", out TcpConnectionFactory.ConnectionBucket? removed));
            Assert.AreSame(bucket, removed);

            await factory.Release(connection);
            Assert.IsFalse(cache.ContainsKey("pool-cache"));
            Assert.AreSame(bucket, connection.PoolBucket);
            Assert.IsTrue(bucket.TryPop(out TcpServerConnection? popped));
            Assert.AreSame(connection, popped);
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task LaneCacheRentsFromTheBucketAfterTheKeyLeavesTheDictionary()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var (local, peer) = Pair();
        using (peer)
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "lane-a");
            await factory.Release(connection);
            var lane = new H1FlatWireRelay.LanePool();
            Assert.IsTrue(H1FlatWireRelay.TryRentLane(proxy, "lane-a", lane, out TcpServerConnection? first));
            Assert.AreSame(connection, first);
            Assert.IsTrue(lane.TryGet("lane-a", out TcpConnectionFactory.ConnectionBucket? cached));
            Assert.IsNotNull(cached);

            await factory.Release(connection);
            ConcurrentDictionary<string, TcpConnectionFactory.ConnectionBucket> cache = Cache(factory);
            Assert.IsTrue(cache.TryRemove("lane-a", out _));
            Assert.IsFalse(cache.ContainsKey("lane-a"));
            Assert.IsTrue(H1FlatWireRelay.TryRentLane(proxy, "lane-a", lane, out TcpServerConnection? second));
            Assert.AreSame(connection, second);
            Assert.IsFalse(cache.ContainsKey("lane-a"));

            var other = new H1FlatWireRelay.LanePool();
            other.Remember(connection);
            Assert.IsFalse(H1FlatWireRelay.TryRentLane(proxy, "lane-b", other, out _));
            await factory.Release(connection);
            Assert.IsTrue(cached.TryPop(out TcpServerConnection? popped));
            Assert.AreSame(connection, popped);
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task LaneCacheDropsARemovedBucketAndRejectsBufferedBytes()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var empty = new H1FlatWireRelay.LanePool();
        empty.Remember(null);
        Assert.IsFalse(empty.TryGet("missing", out _));

        var (local, peer) = Pair();
        using (peer)
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "stale-lane");
            try
            {
                Assert.IsTrue(stream.TryPrepareFill(out Memory<byte> destination));
                destination.Span[0] = (byte)'Q';
                stream.CommitDirectFill(1);
                Assert.AreEqual(1, stream.UnreadCount);

                await factory.Release(connection);
                var lane = new H1FlatWireRelay.LanePool();
                Assert.IsFalse(H1FlatWireRelay.TryRentLane(proxy, "stale-lane", lane, out _));

                await factory.Release(connection);
                TcpConnectionFactory.ConnectionBucket? bucket = connection.PoolBucket;
                Assert.IsNotNull(bucket);
                lane.Remember(connection);
                bucket.MarkRemoved();
                Assert.IsFalse(lane.TryGet("stale-lane", out _));
                Assert.IsFalse(factory.TryRentFromBucket(proxy, bucket, null, out _));
            }
            finally
            {
                connection.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task PinnedOriginSocketIsPooledOnlyForItsShard()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var (local, peer) = Pair();
        using (peer)
        {
            var pinned = new LinuxEpollStream(local, ownsSocket: true, pinnedShardIndex: 1);
            Assert.IsTrue(pinned.IsShardPinned);
            var stream = new HttpServerStream(proxy, pinned, proxy.BufferPool, CancellationToken.None);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default,
                new Version(1, 1), null, null, "pinned-origin");

            await factory.Release(connection);

            Assert.IsNotNull(connection.PoolBucket, "pinned origin stays poolable under its shard bucket");
            Assert.IsFalse(factory.TryRentPooled(proxy, "pinned-origin", null, out _),
                "pinned origin is never placed in the shared unpinned bucket");
            Assert.IsFalse(factory.TryRentPooled(proxy, "pinned-origin", null, 2, out _),
                "another shard must not rent this origin");
            Assert.IsFalse(factory.TryRentPooled(proxy, "pinned-origin", null, 0, out _),
                "another shard must not rent this origin");
            Assert.IsTrue(factory.TryRentPooled(proxy, "pinned-origin", null, 1, out TcpServerConnection? rented));
            Assert.AreSame(connection, rented, "only the pinned shard rents the origin back");
            connection.Dispose();
        }

        var unpinnedLocal = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var unpinned = new LinuxEpollStream(unpinnedLocal, ownsSocket: true);
        Assert.IsFalse(unpinned.IsShardPinned);
    }

    [TestMethod]
    public async Task PinnedOriginSocketWrappedInLoopFacadeIsPooledOnlyForItsShard()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var (local, peer) = Pair();
        using (peer)
        {
            var pinned = new LinuxEpollStream(local, ownsSocket: true, pinnedShardIndex: 1);
            var stream = new HttpServerStream(proxy, pinned, proxy.BufferPool, CancellationToken.None);
            using var loop = new H2H1OriginLoop(new StubOriginSink());
            var wrapped = new H2H1LoopOriginStream(pinned, loop);
            Assert.IsTrue(wrapped.IsShardPinnedOrigin);
            stream.AdoptTransport(wrapped);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default,
                new Version(1, 1), null, null, "wrapped-pinned-origin");

            await factory.Release(connection);

            Assert.IsNotNull(connection.PoolBucket, "wrapped pinned origin stays poolable under its shard bucket");
            Assert.IsFalse(factory.TryRentPooled(proxy, "wrapped-pinned-origin", null, out _));
            Assert.IsFalse(factory.TryRentPooled(proxy, "wrapped-pinned-origin", null, 2, out _));
            Assert.IsTrue(factory.TryRentPooled(proxy, "wrapped-pinned-origin", null, 1,
                out TcpServerConnection? rented));
            Assert.AreSame(connection, rented);
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task ShardPinnedOriginsNeverCrossShardBuckets()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;

        var (local0, peer0) = Pair();
        var (local1, peer1) = Pair();
        using (peer0)
        using (peer1)
        {
            var pinned0 = new LinuxEpollStream(local0, ownsSocket: true, pinnedShardIndex: 0);
            var pinned1 = new LinuxEpollStream(local1, ownsSocket: true, pinnedShardIndex: 1);
            var connection0 = new TcpServerConnection(proxy, local0,
                new HttpServerStream(proxy, pinned0, proxy.BufferPool, CancellationToken.None),
                "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "shared-shard-key");
            var connection1 = new TcpServerConnection(proxy, local1,
                new HttpServerStream(proxy, pinned1, proxy.BufferPool, CancellationToken.None),
                "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "shared-shard-key");

            await factory.Release(connection0);
            await factory.Release(connection1);

            Assert.IsTrue(factory.TryRentPooled(proxy, "shared-shard-key", null, 0, out TcpServerConnection? rented0));
            Assert.IsTrue(factory.TryRentPooled(proxy, "shared-shard-key", null, 1, out TcpServerConnection? rented1));
            Assert.AreSame(connection0, rented0, "shard 0 rents only the shard-0 origin");
            Assert.AreSame(connection1, rented1, "shard 1 rents only the shard-1 origin");
            connection0.Dispose();
            connection1.Dispose();
        }
    }

    private sealed class StubOriginSink : IH2H1LoopOriginSink
    {
        public bool TryPost(Action work) => false;

        public bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
            out Exception? error)
        {
            count = 0;
            wouldBlock = true;
            eof = false;
            error = null;
            return true;
        }

        public bool TryWriteNonBlocking(ReadOnlySpan<byte> buffer, out int count, out bool wouldBlock,
            out Exception? error)
        {
            count = 0;
            wouldBlock = true;
            error = null;
            return true;
        }

        public void SetReadReadyCallback(Action? callback) { }

        public void SetWriteReadyCallback(Action? callback) { }
    }

    [TestMethod]
    public void ExchangeAgeUsesTheTickClock()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var (local, peer) = Pair();
        using (peer)
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "ticks");
            try
            {
                Assert.AreEqual(TimeSpan.MaxValue, connection.SinceLastExchangeStarted);
                Assert.IsFalse(connection.HasBeenIdleSinceLastExchange(TimeSpan.FromSeconds(1)));
                Assert.IsFalse(connection.MarkExchangeStarted());
                Assert.IsTrue(connection.SinceLastExchangeStarted < TimeSpan.FromSeconds(2));
                Assert.IsFalse(connection.HasBeenIdleSinceLastExchange(TimeSpan.FromSeconds(1)));
                Assert.IsTrue(connection.MarkExchangeStarted());

                FieldInfo? field = typeof(TcpServerConnection).GetField("lastExchangeStartTick64", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(field);
                field.SetValue(connection, Environment.TickCount64 - 5000);
                Assert.IsTrue(connection.SinceLastExchangeStarted >= TimeSpan.FromSeconds(4));
                Assert.IsTrue(connection.HasBeenIdleSinceLastExchange(TimeSpan.FromSeconds(1)));
                field.SetValue(connection, Environment.TickCount64 + 10_000);
                Assert.AreEqual(TimeSpan.Zero, connection.SinceLastExchangeStarted);
            }
            finally
            {
                connection.Dispose();
            }
        }
    }

    private static ConcurrentDictionary<string, TcpConnectionFactory.ConnectionBucket> Cache(TcpConnectionFactory factory)
    {
        FieldInfo? field = typeof(TcpConnectionFactory).GetField("cache", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return (ConcurrentDictionary<string, TcpConnectionFactory.ConnectionBucket>)field.GetValue(factory)!;
    }

    private static (Socket Local, Socket Peer) Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        local.Connect(listener.LocalEndPoint!);
        Socket peer = listener.Accept();
        return (local, peer);
    }
}
