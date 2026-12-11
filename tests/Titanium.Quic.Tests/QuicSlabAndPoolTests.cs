using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSlabAndPoolTests
{
    [TestMethod]
    public void ASmallWriteRentsOneKibibyteAndABulkWriteGrowsToSixteen()
    {
        var send = new QuicSendBuffer();
        byte[] tiny = new byte[100];
        tiny[10] = 0x3C;
        send.Write(tiny);
        Assert.AreEqual(1024, send.FirstCapacity);
        Assert.AreEqual(1, send.PooledBlockCount);

        send.Write(new byte[2000]);
        Assert.AreEqual(4096, send.TailCapacity);

        byte[] bulk = new byte[20 * 1024];
        bulk[^1] = 0x5A;
        send.Write(bulk);
        Assert.AreEqual(QuicSendBuffer.BlockSize, send.TailCapacity);
        int last = 100 + 2000 + bulk.Length - 1;
        Assert.AreEqual(0x3C, send.Read(10, 1)[0]);
        Assert.AreEqual(0x5A, send.Read(last, 1)[0]);

        var ring = new QuicReceiveRing();
        ring.Write(0, tiny);
        Assert.AreEqual(1024, ring.FirstCapacity);
        ring.Write(100, new byte[2000]);
        Assert.AreEqual(4096, ring.TailCapacity);
        byte[] got = new byte[1];
        Assert.AreEqual(1, ring.CopyTo(10, got));
        Assert.AreEqual(0x3C, got[0]);
    }

    [TestMethod]
    public void CompletedClientBidiShellsReuseAndOutOfOrderStillReassembles()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong first));
        Assert.AreEqual(4, flow.Queue(first, [1, 2, 3, 4], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(first);
        Assert.IsTrue(flow.AcceptStream(first, 0, [9, 8], out _, fin: true));
        byte[] reply = new byte[2];
        Assert.AreEqual(2, flow.CopyDelivered(first, 0, reply));
        flow.TryExtendReadWindow(first, 2, out _, out _);
        Assert.AreEqual(1, flow.PooledClientBidiShells);

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong second));
        Assert.AreEqual(0, flow.PooledClientBidiShells);
        Assert.AreEqual(1, flow.Queue(second, [7], out _));
        IReadOnlyList<Outgoing> ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(1, ready[0].Length);

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong gap));
        Assert.IsTrue(flow.AcceptStream(gap, 2, [3, 4], out _, fin: false));
        byte[] joined = new byte[4];
        Assert.AreEqual(0, flow.CopyDelivered(gap, 0, joined));
        Assert.IsTrue(flow.AcceptStream(gap, 0, [1, 2], out _, fin: false));
        Assert.AreEqual(4, flow.CopyDelivered(gap, 0, joined));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, joined);
        Assert.IsTrue(flow.AcceptStream(gap, 4, [], out _, fin: true));
    }

    private static QuicTransportParameters Parameters(
        ulong maxData, ulong bidiLocal, ulong bidiRemote, ulong uni, ulong maxBidi, ulong maxUni)
    {
        return new QuicTransportParameters
        {
            InitialMaxData = maxData,
            InitialMaxStreamDataBidiLocal = bidiLocal,
            InitialMaxStreamDataBidiRemote = bidiRemote,
            InitialMaxStreamDataUni = uni,
            InitialMaxStreamsBidi = maxBidi,
            InitialMaxStreamsUni = maxUni,
        };
    }
}
