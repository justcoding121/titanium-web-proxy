using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class ScidShardRoutingTests
{
    private static readonly int[] BalancedShardCounts = [4, 4, 4, 4];

    [TestMethod]
    public void StampShardByteMapsEveryRandomByteToTheRequestedShard()
    {
        byte[] masks = [0x00, 0x01, 0x55, 0xA5, 0xFF];
        for (int shardCount = 2; shardCount <= 12; shardCount++)
        {
            foreach (byte mask in masks)
            {
                for (int shard = 0; shard < shardCount; shard++)
                {
                    for (int randomByte = 0; randomByte < 256; randomByte++)
                    {
                        byte stamped = QuicIdentity.StampShardByte((byte)randomByte, shard, shardCount, mask);
                        Assert.AreEqual(shard, (stamped ^ mask) % shardCount,
                            $"shardCount={shardCount} mask={mask} shard={shard} randomByte={randomByte}");
                    }
                }
            }
        }
    }

    [TestMethod]
    public void AttachRejectsInvalidArguments()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        Assert.IsFalse(SocketOptionInterop.TryAttachReusePortScidRouting(socket, 0, 0x5A));
        Assert.IsFalse(SocketOptionInterop.TryAttachReusePortScidRouting(socket, 1, 0x5A));
    }

    [TestMethod]
    [Timeout(30000)]
    public void ShortHeaderDatagramsLandOnTheStampedShardOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_ATTACH_REUSEPORT_CBPF is Linux-only.");
            return;
        }

        const int Shards = 4;
        const byte Mask = 0x5A;
        Socket[] receivers = BindGroup(Shards, Mask);
        var senders = new List<Socket>();
        try
        {
            for (int i = 0; i < Shards; i++)
            {
                var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                senders.Add(sender);
            }

            var target = (IPEndPoint)receivers[0].LocalEndPoint!;
            int sent = 0;
            for (int shard = 0; shard < Shards; shard++)
            {
                for (int n = 0; n < 4; n++)
                {
                    byte[] payload = new byte[24];
                    payload[0] = 0x40;
                    payload[1] = QuicIdentity.StampShardByte((byte)(shard * 17 + n * 31), shard, Shards, Mask);
                    senders[sent++ % senders.Count].SendTo(payload, target);
                }
            }

            int[] counts = ReceiveCounts(receivers, 16);
            CollectionAssert.AreEqual(BalancedShardCounts, counts);
        }
        finally
        {
            foreach (Socket sender in senders)
            {
                sender.Dispose();
            }

            foreach (Socket receiver in receivers)
            {
                receiver.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public void LongAndShortDatagramsRouteBySourcePortOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_ATTACH_REUSEPORT_CBPF is Linux-only.");
            return;
        }

        const int Shards = 4;
        const byte Mask = 0x3C;
        Socket[] receivers = BindGroup(Shards, Mask);
        var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int sourcePort = ((IPEndPoint)sender.LocalEndPoint!).Port;
            int expected = sourcePort % Shards;
            var target = (IPEndPoint)receivers[0].LocalEndPoint!;

            byte[] longHeader = new byte[24];
            longHeader[0] = 0xC0;
            longHeader[1] = 0x41;
            sender.SendTo(longHeader, target);

            byte[] tooShort = [0x00];
            sender.SendTo(tooShort, target);

            byte[] counts = new byte[Shards];
            int total = 0;
            var deadline = Stopwatch.StartNew();
            while (total < 2 && deadline.ElapsedMilliseconds < 3000)
            {
                for (int i = 0; i < Shards; i++)
                {
                    while (receivers[i].Available > 0 && total < 2)
                    {
                        receivers[i].Receive(new byte[64]);
                        counts[i]++;
                        total++;
                    }
                }
            }

            Assert.AreEqual(2, total, "Long or short datagrams were dropped.");
            for (int i = 0; i < Shards; i++)
            {
                Assert.AreEqual(i == expected ? 2 : 0, counts[i], $"shard {i} count, source port {sourcePort}");
            }
        }
        finally
        {
            sender.Dispose();
            foreach (Socket receiver in receivers)
            {
                receiver.Dispose();
            }
        }
    }

    private static Socket[] BindGroup(int count, byte mask)
    {
        var receivers = new Socket[count];
        for (int i = 0; i < count; i++)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            SocketOptionInterop.SetReusePort(socket);
            receivers[i] = socket;
        }

        receivers[0].Bind(IPEndPoint.Parse("127.0.0.1:0"));
        IPEndPoint first = (IPEndPoint)receivers[0].LocalEndPoint!;
        var shared = new IPEndPoint(IPAddress.Loopback, first.Port);
        for (int i = 1; i < count; i++)
        {
            receivers[i].Bind(shared);
        }

        Assert.IsTrue(
            SocketOptionInterop.TryAttachReusePortScidRouting(receivers[0], count, mask),
            "SO_ATTACH_REUSEPORT_CBPF was refused.");
        return receivers;
    }

    private static int[] ReceiveCounts(Socket[] sockets, int expected)
    {
        var counts = new int[sockets.Length];
        int total = 0;
        var deadline = Stopwatch.StartNew();
        while (total < expected && deadline.ElapsedMilliseconds < 3000)
        {
            for (int i = 0; i < sockets.Length; i++)
            {
                while (sockets[i].Available > 0 && total < expected)
                {
                    sockets[i].Receive(new byte[64]);
                    counts[i]++;
                    total++;
                }
            }
        }

        Assert.AreEqual(expected, total, "Some short-header datagrams were not delivered.");
        return counts;
    }
}
