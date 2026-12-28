using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class TcpConnectionPoolStressTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task ConcurrentRentReleaseSweepAndClear_DoNotDoubleLeaseOrLeak()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.MaxCachedConnections = 64;
        proxy.ConnectionTimeOutSeconds = 60;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var connections = new List<LeaseProbe>();
        try
        {
            for (var i = 0; i < 32; i++)
            {
                var (local, peer) = Pair();
                peers.Add(peer);
                var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
                var connection = new LeaseProbe(proxy, local, stream, "pool-stress");
                connections.Add(connection);
                await factory.Release(connection);
            }

            var doubles = 0;
            var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            var rented = 0;
            using var stop = new CancellationTokenSource();
            var sweep = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        factory.EvictStalePooledConnections();
                        if (Volatile.Read(ref rented) > 100)
                        {
                            factory.ClearPools();
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }

                    await Task.Delay(1);
                }
            });

            var workers = new Task[16];
            for (var t = 0; t < workers.Length; t++)
            {
                workers[t] = Task.Run(async () =>
                {
                    try
                    {
                        for (var n = 0; n < 5000; n++)
                        {
                            if (!factory.TryRentPooled(proxy, "pool-stress", null, out var connection) || connection == null)
                            {
                                continue;
                            }

                            var probe = (LeaseProbe)connection;
                            if (Interlocked.CompareExchange(ref probe.Owner, 1, 0) != 0)
                            {
                                Interlocked.Increment(ref doubles);
                            }

                            Interlocked.Increment(ref rented);
                            Interlocked.Exchange(ref probe.Owner, 0);
                            await factory.Release(connection);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                });
            }

            await Task.WhenAll(workers);
            await stop.CancelAsync();
            await sweep;
            factory.ClearPools();

            Assert.AreEqual(0, Volatile.Read(ref doubles), "a pooled socket was leased twice");
            if (!errors.IsEmpty && errors.TryPeek(out var first))
            {
                Assert.Fail(first.ToString());
            }

            Assert.IsTrue(Volatile.Read(ref rented) > 0, "the pool never handed a socket out");
            foreach (var connection in connections)
            {
                Assert.AreEqual(1, connection.DisposeCount, "socket dispose count");
            }
        }
        finally
        {
            foreach (var connection in connections)
            {
                if (connection.DisposeCount == 0)
                {
                    connection.Dispose();
                }
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task HotRentSkipsAStaleSocketAndHonorsTheCapAndProtocol()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.MaxCachedConnections = 2;
        proxy.ConnectionTimeOutSeconds = 30;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var connections = new List<LeaseProbe>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                connections.Add(Open(proxy, peers, "pool-rules"));
            }

            foreach (var connection in connections)
            {
                await factory.Release(connection);
            }

            var held = new List<TcpServerConnection>();
            while (factory.TryRentPooled(proxy, "pool-rules", null, out var connection) && connection != null)
            {
                held.Add(connection);
            }

            Assert.AreEqual(2, held.Count);
            foreach (var connection in held)
            {
                await factory.Release(connection);
            }

            factory.ClearPools();

            var stale = Open(proxy, peers, "pool-stale");
            connections.Add(stale);
            await factory.Release(stale);
            stale.LastAccessTick64 = 1;
            Assert.IsFalse(factory.TryRentPooled(proxy, "pool-stale", null, out _));
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, stale.DisposeCount);

            var mismatched = Open(proxy, peers, "pool-alpn");
            connections.Add(mismatched);
            mismatched.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;
            mismatched.Http2SessionStarted = true;
            await factory.Release(mismatched);
            Assert.IsFalse(factory.TryRentPooled(
                proxy, "pool-alpn", new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 }, out _));

            var unstarted = Open(proxy, peers, "pool-h2");
            connections.Add(unstarted);
            unstarted.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;
            await factory.Release(unstarted);
            Assert.IsFalse(factory.TryRentPooled(proxy, "pool-h2", null, out _));

            var closed = Open(proxy, peers, "pool-close");
            connections.Add(closed);
            await factory.Release(closed, close: true);
            Assert.IsFalse(factory.TryRentPooled(proxy, "pool-close", null, out _));
            factory.EvictStalePooledConnections();
            factory.ClearPools();
        }
        finally
        {
            foreach (var connection in connections)
            {
                if (connection.DisposeCount == 0)
                {
                    connection.Dispose();
                }
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    private static LeaseProbe Open(ProxyServer proxy, List<Socket> peers, string cacheKey)
    {
        var (local, peer) = Pair();
        peers.Add(peer);
        var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
        return new LeaseProbe(proxy, local, stream, cacheKey);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ImmediateForceClose_DisposesSocketAndBufferWithoutTheOneSecondDelay()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var (local, peer) = Pair();
        try
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new LeaseProbe(proxy, local, stream, "pool-immediate");
            await factory.Release(connection, close: true, immediateClose: true);

            Assert.AreEqual(1, connection.DisposeCount);
            Assert.IsTrue(connection.IsClosed, "the force-closed origin stream is closed synchronously");
            Assert.IsFalse(factory.TryRentPooled(proxy, "pool-immediate", null, out _));

            peer.ReceiveTimeout = 500;
            var observedClosed = false;
            try
            {
                observedClosed = peer.Receive(new byte[1], SocketFlags.None) == 0;
            }
            catch (SocketException)
            {
                observedClosed = true;
            }

            Assert.IsTrue(observedClosed, "the peer observes the closed socket immediately");
            Assert.AreEqual(1, connection.DisposeCount, "a later sweep must not dispose the connection twice");
            factory.EvictStalePooledConnections();
            factory.ClearPools();
        }
        finally
        {
            peer.Dispose();
        }
    }

    [TestMethod]
    [Timeout(10000)]
    public void DisposeImmediately_IsIdempotent_WhenAlreadyScheduled()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var (local, peer) = Pair();
        try
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new LeaseProbe(proxy, local, stream, "pool-immediate-idempotent");
            var method = typeof(TcpConnectionFactory).GetMethod(
                "DisposeImmediately", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);

            method!.Invoke(null, new object[] { connection });
            Assert.AreEqual(1, connection.DisposeCount);
            Assert.IsTrue(connection.IsClosed, "the first close disposes the origin socket synchronously");
            Assert.IsTrue(connection.IsDisposalScheduled);

            method.Invoke(null, new object[] { connection });
            Assert.AreEqual(1, connection.DisposeCount,
                "a second close must hit the disposal-scheduled guard and not dispose again");
            Assert.IsTrue(connection.IsClosed);
        }
        finally
        {
            peer.Dispose();
        }
    }

    [TestMethod]
    public async Task DefensivePoolBranchesDisposeExactlyOnce()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.ConnectionTimeOutSeconds = 60;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var connections = new List<LeaseProbe>();
        try
        {
            Assert.IsFalse((bool)Call(factory, "TryEvictOneIdle", "missing-pool"));

            var evict = Open(proxy, peers, "pool-evict");
            connections.Add(evict);
            await factory.Release(evict);
            Assert.IsTrue((bool)Call(factory, "TryEvictOneIdle", evict.CacheKey));
            Assert.IsFalse((bool)Call(factory, "TryEvictOneIdle", evict.CacheKey));

            var early = Open(proxy, peers, "pool-early");
            connections.Add(early);
            early.ExitLease();
            Set(early, "disposalScheduled", 1);
            Call(factory, "PoolReleased", early);
            Assert.AreEqual(0, early.DisposeCount);
            early.Dispose();

            var flagged = Open(proxy, peers, "pool-flagged");
            connections.Add(flagged);
            await factory.Release(flagged);
            Set(flagged, "disposalScheduled", 1);
            Assert.IsFalse(factory.TryRentPooled(proxy, flagged.CacheKey, null, out _));
            Assert.AreEqual(0, flagged.DisposeCount);
            flagged.Dispose();

            var shutdown = Open(proxy, peers, "pool-shutdown");
            connections.Add(shutdown);
            shutdown.ExitLease();
            Set(factory, "_shuttingDown", true);
            Call(factory, "PoolReleased", shutdown);
            Set(factory, "_shuttingDown", false);

            var removed = Open(proxy, peers, "pool-removed");
            connections.Add(removed);
            var dead = NewBucket();
            Call(dead, "MarkRemoved");
            AddCache(factory, removed.CacheKey, dead);
            await factory.Release(removed);

            var detached = Open(proxy, peers, "pool-detach");
            connections.Add(detached);
            detached.ExitLease();
            var gone = NewBucket();
            Call(gone, "MarkRemoved");
            Set(factory, "_shuttingDown", true);
            Call(factory, "PushAndConfirm", gone, detached);
            Call(factory, "PoolReleased", detached);
            Set(factory, "_shuttingDown", false);

            var deep = new List<LeaseProbe>();
            for (var i = 0; i < 3; i++)
            {
                var item = Open(proxy, peers, "pool-deep");
                connections.Add(item);
                deep.Add(item);
                item.ExitLease();
            }

            var stack = NewBucket();
            foreach (var item in deep)
            {
                Call(stack, "Push", item);
            }

            Assert.IsTrue((bool)Call(factory, "TryDetach", stack, deep[0]));
            Call(stack, "MarkRemoved");
            Call(factory, "DrainRemoved", stack);
            Set(factory, "_shuttingDown", true);
            Call(factory, "PoolReleased", deep[0]);
            Set(factory, "_shuttingDown", false);

            var orphan = Open(proxy, peers, "pool-orphan");
            connections.Add(orphan);
            orphan.ExitLease();
            var heldAside = Open(proxy, peers, "pool-held");
            connections.Add(heldAside);
            heldAside.ExitLease();
            var doomed = NewBucket();
            Call(doomed, "Push", heldAside);
            Call(doomed, "MarkRemoved");
            Assert.IsFalse((bool)Call(factory, "TryDetach", doomed, orphan));
            Assert.AreEqual(0, orphan.DisposeCount);
            orphan.Dispose();

            var swept = Open(proxy, peers, "pool-sweep");
            connections.Add(swept);
            await factory.Release(swept);
            swept.LastAccessTick64 = 1;
            factory.EvictStalePooledConnections();

            var disabled = Open(proxy, peers, "pool-disabled");
            connections.Add(disabled);
            await factory.Release(disabled);
            proxy.EnableConnectionPool = false;
            factory.EvictStalePooledConnections();
            proxy.EnableConnectionPool = true;

            var marked = Open(proxy, peers, "pool-marked");
            connections.Add(marked);
            await factory.Release(marked);
            Call(Bucket(factory, marked.CacheKey), "MarkRemoved");
            factory.EvictStalePooledConnections();

            var drained = Open(proxy, peers, "pool-drain");
            connections.Add(drained);
            drained.ExitLease();
            var hold = NewBucket();
            Call(hold, "Push", drained);
            Call(factory, "DrainRemoved", hold);

            var empty = NewBucket();
            AddCache(factory, "pool-empty", empty);
            Call(factory, "RemoveBucketIfEmpty", "pool-empty", empty);
            Call(factory, "RemoveBucketIfEmpty", "pool-empty", empty);

            var shutting = Open(proxy, peers, "pool-shutdown-sweep");
            connections.Add(shutting);
            await factory.Release(shutting);
            Set(factory, "_shuttingDown", true);
            factory.EvictStalePooledConnections();
            Set(factory, "_shuttingDown", false);

            Call(factory, "DrainDisposalBag");
            foreach (var connection in connections)
            {
                Assert.AreEqual(1, connection.DisposeCount, connection.CacheKey);
            }
        }
        finally
        {
            Set(factory, "_shuttingDown", false);
            Call(factory, "DrainDisposalBag");
            foreach (var connection in connections)
            {
                if (connection.DisposeCount == 0)
                {
                    connection.Dispose();
                }
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    private static object Call(object target, string name, params object?[] args)
    {
        var method = target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .First(candidate => candidate.Name == name && candidate.GetParameters().Length == args.Length);
        return method.Invoke(target, args)!;
    }

    private static void Set(object target, string name, object value)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field == null)
            {
                continue;
            }

            field.SetValue(target, value);
            return;
        }

        Assert.Fail("Missing field " + name);
    }

    private static object Cache(TcpConnectionFactory factory)
    {
        var field = typeof(TcpConnectionFactory).GetField("cache", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return field.GetValue(factory)!;
    }

    private static void AddCache(TcpConnectionFactory factory, string key, object bucket)
    {
        object cache = Cache(factory);
        var tryAdd = cache.GetType().GetMethods().First(candidate => candidate.Name == "TryAdd" && candidate.GetParameters().Length == 2);
        tryAdd.Invoke(cache, new[] { key, bucket });
    }

    private static object Bucket(TcpConnectionFactory factory, string key)
    {
        object cache = Cache(factory);
        var tryGet = cache.GetType().GetMethods().First(candidate => candidate.Name == "TryGetValue");
        var args = new object?[] { key, null };
        Assert.IsTrue((bool)tryGet.Invoke(cache, args)!);
        return args[1]!;
    }

    private static object NewBucket()
    {
        var type = typeof(TcpConnectionFactory).GetNestedType("ConnectionBucket", BindingFlags.Public | BindingFlags.NonPublic);
        Assert.IsNotNull(type);
        return Activator.CreateInstance(type, true)!;
    }

    [TestMethod]
    public async Task ALeasedSocketLeftInThePoolIsNotDisposedByTheRenter()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var (local, peer) = Pair();
        using (peer)
        {
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new LeaseProbe(proxy, local, stream, "pool-lease");
            await factory.Release(connection);
            var lease = typeof(TcpServerConnection).GetField("leaseState", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(lease);
            lease.SetValue(connection, 1);
            Assert.IsFalse(factory.TryRentPooled(proxy, "pool-lease", null, out _));
            Assert.AreEqual(0, connection.DisposeCount);
            factory.ClearPools();
            connection.Dispose();
            Assert.AreEqual(1, connection.DisposeCount);
        }
    }

    private static (Socket Local, Socket Peer) Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        local.Connect(listener.LocalEndPoint!);
        var peer = listener.Accept();
        return (local, peer);
    }

    private sealed class LeaseProbe : TcpServerConnection
    {
        private int _disposeCount;

        internal LeaseProbe(ProxyServer proxy, Socket socket, HttpServerStream stream, string cacheKey)
            : base(proxy, socket, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, cacheKey)
        {
        }

        internal int Owner;

        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposeCount, 1) != 0)
            {
                return;
            }

            base.Dispose(disposing);
        }
    }
}
