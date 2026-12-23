using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicReceiveWindowTests
{
    private const int Chunk = 16 * 1024;

    [TestMethod]
    public void TransportParametersAdvertiseTheConnectionAndStreamWindows()
    {
        byte[] encoded = QuicConnectionSession.Parameters(client: false, new byte[8]);
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(encoded, fromServer: true, retryReceived: false, out QuicTransportParameters read, out _));

        Assert.AreEqual(QuicFlow.ReceiveWindowBytes, read.InitialMaxData);
        Assert.AreEqual(QuicFlow.StreamReceiveWindowBytes, read.InitialMaxStreamDataBidiLocal);
        Assert.AreEqual(QuicFlow.StreamReceiveWindowBytes, read.InitialMaxStreamDataBidiRemote);
        Assert.AreEqual(QuicFlow.StreamReceiveWindowBytes, read.InitialMaxStreamDataUni);

        // A single 4 MiB upload must fit inside one stream window, and the connection window must cover several.
        Assert.IsTrue(QuicFlow.StreamReceiveWindowBytes >= 4UL << 20);
        Assert.IsTrue(QuicFlow.ReceiveWindowBytes >= QuicFlow.StreamReceiveWindowBytes);
        Assert.IsTrue(QuicFlow.ReceiveCreditRefreshAt <= QuicFlow.ReceiveWindowHalfBytes);
        Assert.IsTrue(QuicFlow.StreamReceiveCreditRefreshAt <= (long)(QuicFlow.StreamReceiveWindowBytes / 2));
    }

    [TestMethod]
    public void ConnectionMaxDataIsAdvertisedAtTheHalfWindowRefreshThreshold()
    {
        var flow = new QuicFlow();
        QuicTransportParameters parameters = Wide();
        flow.SetLocal(parameters, client: false);
        flow.SetPeer(parameters);
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));

        // Put the connection at its full advertised window with nothing consumed yet.
        flow.FastForwardReceiveForTest(id, 0, QuicFlow.ReceiveWindowBytes);

        // At half the connection window the remainder still equals the refresh threshold, so no credit is staged.
        long below = (long)(QuicFlow.ReceiveWindowBytes / 2);
        Assert.IsFalse(flow.TryExtendReadWindow(id, below, out _, out _));

        // One byte past half: the connection window is tight and MAX_DATA is staged at consumed + window.
        long past = below + 1;
        Assert.IsTrue(flow.TryExtendReadWindow(id, past, out ulong streamLimit, out ulong connectionLimit));
        Assert.AreEqual((ulong)past + QuicFlow.ReceiveWindowBytes, connectionLimit);
        Assert.AreEqual((ulong)past + QuicFlow.StreamReceiveWindowBytes, streamLimit);

        // A repeated or smaller consumed offset never lowers the advertised limits.
        Assert.IsFalse(flow.TryExtendReadWindow(id, past, out _, out _));
        Assert.IsFalse(flow.TryExtendReadWindow(id, below, out _, out _));
    }

    [TestMethod]
    public void AFourMiBUploadIsNotBlockedByThePerStreamWindow()
    {
        var flow = new QuicFlow();
        QuicTransportParameters parameters = Wide();
        flow.SetLocal(parameters, client: false);
        flow.SetPeer(parameters);
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));

        const int total = 4 * 1024 * 1024;
        byte[] chunk = new byte[Chunk];
        for (int offset = 0; offset < total; offset += Chunk)
        {
            Assert.IsTrue(flow.AcceptStream(id, (ulong)offset, chunk, out ulong error), $"offset {offset} error {error}");
            Assert.AreEqual(0UL, error);
        }

        // The whole 4 MiB is delivered and the stream is still open for more credit.
        byte[] read = new byte[Chunk];
        long consumed = 0;
        while (consumed < total)
        {
            int count = flow.CopyDelivered(id, consumed, read);
            Assert.IsTrue(count > 0);
            consumed += count;
        }

        Assert.AreEqual(total, consumed);
        Assert.IsTrue(flow.TryExtendReadWindow(id, consumed, out ulong streamLimit, out ulong connectionLimit));
        Assert.AreEqual((ulong)consumed + QuicFlow.StreamReceiveWindowBytes, streamLimit);
        Assert.IsTrue(connectionLimit >= (ulong)consumed);
    }

    [TestMethod]
    public void Concurrent4MiBStreamsFitTheConnectionWindow()
    {
        var flow = new QuicFlow();
        QuicTransportParameters parameters = Wide();
        flow.SetLocal(parameters, client: false);
        flow.SetPeer(parameters);

        const int total = 4 * 1024 * 1024;
        int streams = (int)(QuicFlow.ReceiveWindowBytes / (ulong)total);
        Assert.IsTrue(streams >= 2);
        byte[] chunk = new byte[Chunk];
        for (int stream = 0; stream < streams; stream++)
        {
            Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));
            for (int offset = 0; offset < total; offset += Chunk)
            {
                Assert.IsTrue(flow.AcceptStream(id, (ulong)offset, chunk, out ulong error), $"stream {stream} offset {offset} error {error}");
                Assert.AreEqual(0UL, error);
            }
        }
    }

    private static QuicTransportParameters Wide() => new()
    {
        InitialMaxData = QuicFlow.ReceiveWindowBytes,
        InitialMaxStreamDataBidiLocal = QuicFlow.StreamReceiveWindowBytes,
        InitialMaxStreamDataBidiRemote = QuicFlow.StreamReceiveWindowBytes,
        InitialMaxStreamDataUni = QuicFlow.StreamReceiveWindowBytes,
        InitialMaxStreamsBidi = 16,
        InitialMaxStreamsUni = 16,
    };
}