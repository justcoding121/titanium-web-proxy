using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCommit9HTests
{
    [TestMethod]
    public void StreamCredit_SmallLimitEmitsImmediately_LargeLimitBatchesUntilQuarterOrHalfWindow()
    {
        Assert.IsFalse(QuicFlow.ShouldAdvertiseStreams(100, 0, 100, 0));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(1, 1, 1, 1));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(3, 1, 3, 1));
        Assert.IsFalse(QuicFlow.ShouldAdvertiseStreams(100, 24, 100, 24));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(100, 25, 100, 25));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(100, 1, 100, 50));
        Assert.IsFalse(QuicFlow.ShouldAdvertiseStreams(100, 1, 100, 49));

        var small = ServerFlow(2);
        RetirePeer(small, 0);
        Assert.IsTrue(small.TryPeekMaxStreams(out bool smallUni, out ulong smallLimit));
        Assert.IsFalse(smallUni);
        Assert.AreEqual(3UL, smallLimit);

        var large = ServerFlow(100);
        for (int i = 0; i < 24; i++)
        {
            RetirePeer(large, (ulong)(i * 4));
            Assert.IsFalse(large.TryPeekMaxStreams(out _, out _), "request {0} must stay batched", i);
        }

        RetirePeer(large, 96);
        Assert.IsTrue(large.TryPeekMaxStreams(out bool batchedUni, out ulong batched));
        Assert.IsFalse(batchedUni);
        Assert.AreEqual(125UL, batched);

        var half = ServerFlow(100);
        for (int i = 0; i < 50; i++)
        {
            Assert.IsTrue(half.AcceptStream((ulong)(i * 4), 0, [1], out _, fin: true));
        }

        Assert.AreEqual(1, half.Queue(0, [2], out _));
        half.NoteLocalSendClosed(0);
        Assert.IsTrue(half.TryPeekMaxStreams(out _, out ulong halfLimit));
        Assert.AreEqual(101UL, halfLimit);

        var capped = ServerFlow(QuicFrameReader.MaxStreamsLimit);
        RetirePeer(capped, 0);
        Assert.IsFalse(capped.TryPeekMaxStreams(out _, out _), "a limit already at the cap does not grow");
        Assert.IsTrue(capped.AcceptStream(2, 0, [1], out _, fin: true));
        Assert.AreEqual(1, capped.Queue(2, [2], out _));
        capped.NoteLocalSendClosed(2);
        Assert.IsFalse(capped.TryPeekMaxStreams(out _, out _));
    }

    [TestMethod]
    public void ListenerDefersStandaloneAckWhenAStreamIsWaitingBelowTheBurst()
    {
        Assert.IsTrue(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1));
        Assert.IsTrue(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 7));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 8));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: false, awaitingAck: 2));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: false, awaitingAck: 8));
    }

    [TestMethod]
    public void LinuxUdp_TryAddress_PacksIpv4AndIpv6WithoutACopy()
    {
        Assert.IsTrue(LinuxUdp.TryAddress(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 443), out LinuxUdp.SockAddr v4, out int v4Length));
        Assert.AreEqual(LinuxUdp.AddressLengthV4, v4Length);
        Assert.AreEqual((ushort)LinuxUdp.FamilyInet, v4.Family);
        Assert.AreEqual(unchecked((ushort)((443 >> 8) | (443 << 8))), v4.Port);
        Assert.AreEqual(127u | (1u << 24), v4.Address);

        Assert.IsTrue(LinuxUdp.TryAddress(new IPEndPoint(IPAddress.IPv6Loopback, 443), out LinuxUdp.SockAddr v6, out int v6Length));
        Assert.AreEqual(LinuxUdp.AddressLengthV6, v6Length);
        Assert.AreEqual((ushort)LinuxUdp.FamilyInet6, v6.Family);
        Span<byte> raw = stackalloc byte[16];
        v6.Sixteen(raw);
        Assert.AreEqual(1, raw[15]);
        Assert.AreEqual(0, raw[0]);
    }

    [TestMethod]
    public void EndpointFor_Ipv4MappedAddress_ReusesTheSameEndpoint()
    {
        using var transport = new UdpSocketTransport();
        Span<byte> mapped = stackalloc byte[16];
        mapped[10] = 0xFF;
        mapped[11] = 0xFF;
        mapped[12] = 127;
        mapped[15] = 1;

        IPEndPoint first = transport.EndpointFor(mapped, 443);
        IPEndPoint second = transport.EndpointFor(mapped, 443);
        Assert.AreSame(first, second);
        Assert.AreEqual(AddressFamily.InterNetwork, first.AddressFamily);
        Assert.AreEqual(IPAddress.Parse("127.0.0.1"), first.Address);
        Assert.AreEqual(443, first.Port);

        Span<byte> realV6 = stackalloc byte[16];
        realV6[15] = 1;
        IPEndPoint v6 = transport.EndpointFor(realV6, 443);
        Assert.AreEqual(AddressFamily.InterNetworkV6, v6.AddressFamily);
        Assert.AreNotSame(first, v6);

        Span<byte> nonZeroPrefix = stackalloc byte[16];
        nonZeroPrefix[0] = 0x20;
        nonZeroPrefix[15] = 1;
        IPEndPoint prefixed = transport.EndpointFor(nonZeroPrefix, 443);
        Assert.AreEqual(AddressFamily.InterNetworkV6, prefixed.AddressFamily);
    }

    private static QuicFlow ServerFlow(ulong bidi)
    {
        var flow = new QuicFlow();
        var parameters = new QuicTransportParameters
        {
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = bidi,
            InitialMaxStreamsUni = bidi,
        };
        flow.SetLocal(parameters, client: false);
        flow.SetPeer(parameters);
        return flow;
    }

    private static void RetirePeer(QuicFlow flow, ulong streamId)
    {
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [1], out _, fin: true));
        Assert.AreEqual(1, flow.Queue(streamId, [2], out _));
        flow.NoteLocalSendClosed(streamId);
    }
}
