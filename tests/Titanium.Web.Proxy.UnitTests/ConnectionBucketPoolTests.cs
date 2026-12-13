using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class ConnectionBucketPoolTests
{
    [TestMethod]
    public void LifoReuseGrowsAndClearsPoppedSlots()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var bucket = new TcpConnectionFactory.ConnectionBucket();
        Assert.IsTrue(bucket.IsEmpty);
        Assert.IsFalse(bucket.TryPop(out TcpServerConnection? empty));
        Assert.IsNull(empty);
        Assert.IsFalse(bucket.IsRemoved);
        bucket.MarkRemoved();
        Assert.IsTrue(bucket.IsRemoved);

        bucket = new TcpConnectionFactory.ConnectionBucket();
        List<Held> held = Open(proxy, 20);
        try
        {
            for (int i = 0; i < held.Count; i++)
                bucket.Push(held[i].Connection);

            Assert.IsFalse(bucket.IsEmpty);
            for (int i = held.Count - 1; i >= 0; i--)
            {
                Assert.IsTrue(bucket.TryPop(out TcpServerConnection? connection));
                Assert.AreSame(held[i].Connection, connection);
            }

            Assert.IsTrue(bucket.IsEmpty);
            Assert.IsFalse(bucket.TryPop(out _));
            TcpServerConnection?[] slots = Slots(bucket);
            Assert.IsTrue(Array.TrueForAll(slots, static slot => slot is null));
        }
        finally
        {
            Release(held);
        }
    }

    [TestMethod]
    public void PushBoundedEvictsOldestOverTheCap()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var bucket = new TcpConnectionFactory.ConnectionBucket();
        var disposal = new ConcurrentBag<TcpServerConnection>();
        List<Held> held = Open(proxy, 5);
        try
        {
            bucket.PushBounded(held[4].Connection, 0, disposal);
            Assert.AreEqual(0, disposal.Count);
            Assert.IsTrue(bucket.TryPop(out TcpServerConnection? only));
            Assert.AreSame(held[4].Connection, only);

            bucket.PushBounded(held[0].Connection, 2, disposal);
            bucket.PushBounded(held[1].Connection, 2, disposal);
            bucket.PushBounded(held[2].Connection, 2, disposal);
            bucket.PushBounded(held[3].Connection, 2, disposal);

            Assert.IsTrue(disposal.Contains(held[1].Connection));
            Assert.IsTrue(disposal.Contains(held[2].Connection));
            Assert.IsTrue(held[1].Connection.IsDisposalScheduled);
            Assert.IsTrue(held[2].Connection.IsDisposalScheduled);
            Assert.IsFalse(held[0].Connection.IsDisposalScheduled);
            Assert.IsFalse(held[3].Connection.IsDisposalScheduled);

            Assert.IsTrue(bucket.TryPop(out TcpServerConnection? newest));
            Assert.AreSame(held[3].Connection, newest);
            Assert.IsTrue(bucket.TryPop(out TcpServerConnection? oldest));
            Assert.AreSame(held[0].Connection, oldest);
            Assert.IsTrue(bucket.IsEmpty);
        }
        finally
        {
            Release(held);
        }
    }

    [TestMethod]
    public void ConcurrentPushAndPopReturnEachConnectionOnce()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var bucket = new TcpConnectionFactory.ConnectionBucket();
        List<Held> held = Open(proxy, 32);
        try
        {
            Parallel.For(0, held.Count, i => bucket.Push(held[i].Connection));
            var seen = new ConcurrentBag<TcpServerConnection>();
            Parallel.For(0, 8, _ =>
            {
                while (bucket.TryPop(out TcpServerConnection? connection) && connection != null)
                    seen.Add(connection);
            });

            var unique = new HashSet<TcpServerConnection>(seen);
            Assert.AreEqual(held.Count, unique.Count);
            Assert.IsTrue(bucket.IsEmpty);
            Assert.IsTrue(Array.TrueForAll(Slots(bucket), static slot => slot is null));
        }
        finally
        {
            Release(held);
        }
    }

    [TestMethod]
    public void IdleSweepDropsStaleSocketsAndKeepsTheFreshOne()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var bucket = new TcpConnectionFactory.ConnectionBucket();
        List<Held> held = Open(proxy, 2);
        try
        {
            held[0].Connection.ExitLease();
            held[0].Connection.LastAccessTick64 = Environment.TickCount64 - 60_000;
            held[1].Connection.ExitLease();
            held[1].Connection.LastAccessTick64 = Environment.TickCount64;
            bucket.Push(held[0].Connection);
            bucket.Push(held[1].Connection);

            MethodInfo sweep = typeof(TcpConnectionFactory).GetMethod(
                "SweepBucket", BindingFlags.Instance | BindingFlags.NonPublic)!;
            sweep.Invoke(proxy.TcpConnectionFactory, new object[] { "sweep", bucket, Environment.TickCount64 - 1_000 });

            Assert.IsTrue(held[0].Connection.IsDisposalScheduled);
            Assert.IsFalse(held[1].Connection.IsDisposalScheduled);
            Assert.IsTrue(bucket.TryPop(out TcpServerConnection? fresh));
            Assert.AreSame(held[1].Connection, fresh);
            Assert.IsTrue(bucket.IsEmpty);
        }
        finally
        {
            Release(held);
        }
    }

    private static TcpServerConnection?[] Slots(TcpConnectionFactory.ConnectionBucket bucket) =>
        (TcpServerConnection?[])typeof(TcpConnectionFactory.ConnectionBucket)
            .GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(bucket)!;

    private static List<Held> Open(ProxyServer proxy, int count)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(count);
        var held = new List<Held>(count);
        for (int i = 0; i < count; i++)
        {
            var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            local.Connect(listener.LocalEndPoint!);
            Socket peer = listener.Accept();
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "bucket");
            held.Add(new Held(peer, connection));
        }

        return held;
    }

    private static void Release(List<Held> held)
    {
        foreach (Held item in held)
        {
            item.Peer.Dispose();
            item.Connection.Dispose();
        }
    }

    private sealed class Held(Socket peer, TcpServerConnection connection)
    {
        public Socket Peer { get; } = peer;
        public TcpServerConnection Connection { get; } = connection;
    }
}
