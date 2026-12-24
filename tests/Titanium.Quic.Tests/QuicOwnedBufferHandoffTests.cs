#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicOwnedBufferHandoffTests
{
    private static QuicTransportParameters Wide() => new()
    {
        InitialMaxData = QuicFlow.ReceiveWindowBytes,
        InitialMaxStreamDataBidiLocal = QuicFlow.ReceiveWindowBytes,
        InitialMaxStreamDataBidiRemote = QuicFlow.ReceiveWindowBytes,
        InitialMaxStreamDataUni = QuicFlow.ReceiveWindowBytes,
        InitialMaxStreamsBidi = 16,
        InitialMaxStreamsUni = 16,
    };

    [TestMethod]
    public void AdoptWithOffsetAndReturnerReadsThePayloadAndReturnsTheWholeArray()
    {
        var send = new QuicSendBuffer();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        try
        {
            for (int i = 0; i < 16; i++)
                rented[8 + i] = (byte)(0xA0 + i);

            send.Adopt(rented, 8, 16, returned.Add);

            Assert.AreEqual(16L, send.End);
            Assert.AreEqual(0xA0, send.Read(0, 1)[0]);
            Assert.AreEqual(0xAF, send.Read(15, 1)[0]);
            (byte[] array, int offset) = send.PayloadSpan(0);
            Assert.AreSame(rented, array);
            Assert.AreEqual(8, offset);
            CollectionAssert.AreEqual(rented.AsSpan(8, 16).ToArray(), send.ToArray(0, 16));
            Assert.AreEqual(0, returned.Count, "the buffer is still owned by the send buffer");

            send.Discard();
            Assert.AreEqual(1, returned.Count);
            Assert.AreSame(rented, returned[0]);
        }
        finally
        {
            if (returned.Count == 0)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [TestMethod]
    public void AdoptIntoATailWithCapacityCopiesAndReturnsTheForeignBufferImmediately()
    {
        var send = new QuicSendBuffer();
        byte[] second = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        try
        {
            send.Write(new byte[10]);
            send.Adopt(second, 4, 8, returned.Add);

            Assert.AreEqual(1, returned.Count, "the foreign buffer is returned immediately when copied");
            Assert.AreSame(second, returned[0]);
            Assert.AreEqual(18L, send.End);
        }
        finally
        {
            send.Discard();
            if (returned.Count == 0)
                ArrayPool<byte>.Shared.Return(second);
        }
    }

    [TestMethod]
    public void QueueOwnedWithOffsetSendsThePayloadAndReturnsTheBufferToItsOwnPool()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Wide(), client: true);
        flow.SetPeer(Wide());
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong id));

        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        for (int i = 0; i < 32; i++)
            rented[10 + i] = (byte)(i + 1);

        Assert.AreEqual(32, flow.QueueOwned(id, rented, 10, 32, out bool blocked, finish: false, returned.Add));
        Assert.IsFalse(blocked);
        var ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        CollectionAssert.AreEqual(rented.AsSpan(10, 32).ToArray(), ready[0].ToArray());

        flow.Discard();
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(rented, returned[0]);
    }

    [TestMethod]
    public void QueueOwnedRejectedPathsReturnTheBufferToItsOwnPool()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Wide(), client: true);
        flow.SetPeer(Wide());
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong id));

        var returned = new List<byte[]>();
        byte[] badOffset = ArrayPool<byte>.Shared.Rent(16);
        Assert.AreEqual(0, flow.QueueOwned(id, badOffset, 10, 10, out bool blocked, finish: false, returned.Add));
        Assert.IsTrue(blocked);
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(badOffset, returned[0]);

        byte[] zero = ArrayPool<byte>.Shared.Rent(16);
        Assert.AreEqual(0, flow.QueueOwned(id, zero, 0, 0, out bool blocked2, finish: false, returned.Add));
        Assert.IsTrue(blocked2);
        Assert.AreEqual(2, returned.Count);
        Assert.AreSame(zero, returned[1]);
    }

    [TestMethod]
    public void SendStreamOwnedBeforeHandshakeReturnsTheBufferToItsOwnPool()
    {
        using var core = new QuicConnectionCore();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        Assert.AreEqual(0, core.SendStreamOwned(0, rented, 4, 8, completeWrites: false, returned.Add));
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(rented, returned[0]);
    }

    [TestMethod]
    public async Task WriteOwnedAsyncReturnsTheBufferOnEveryEarlyExit()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);

        var returned = new List<byte[]>();
        byte[] cancelled = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () =>
                await stream.WriteOwnedAsync(cancelled, 0, 8, completeWrites: false, returned.Add, cts.Token));
        }

        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(cancelled, returned[0]);

        byte[] empty = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await stream.WriteOwnedAsync(empty, 0, 0, completeWrites: false, returned.Add);
        Assert.AreEqual(2, returned.Count);
        Assert.AreSame(empty, returned[1]);

        stream.CompleteWrites();
        byte[] afterComplete = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await stream.WriteOwnedAsync(afterComplete, 0, 8, completeWrites: true, returned.Add);
        Assert.AreEqual(3, returned.Count);
        Assert.AreSame(afterComplete, returned[2]);

        byte[] afterCompleteNoFin = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await Assert.ThrowsExceptionAsync<QuicException>(async () =>
            await stream.WriteOwnedAsync(afterCompleteNoFin, 0, 8, completeWrites: false, returned.Add));
        Assert.AreEqual(4, returned.Count);
        Assert.AreSame(afterCompleteNoFin, returned[3]);
    }

    [TestMethod]
    public async Task WriteOwnedAsyncHandsTheBufferToTheStreamAndReturnsItWhenTheSendIsRejected()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);

        var returned = new List<byte[]>();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await Assert.ThrowsExceptionAsync<QuicException>(async () =>
            await stream.WriteOwnedAsync(rented, 0, 8, completeWrites: false, returned.Add));
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(rented, returned[0]);
    }

    [TestMethod]
    public async Task WriteOwnedAsyncReturnsTheBufferWhenThePeerStoppedSending()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        core.NotePeerStopForTest(0, 42);

        var returned = new List<byte[]>();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await Assert.ThrowsExceptionAsync<QuicException>(async () =>
            await stream.WriteOwnedAsync(rented, 0, 8, completeWrites: false, returned.Add));
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(rented, returned[0]);
    }

    [TestMethod]
    public async Task WriteOwnedAsyncReturnsTheBufferWhenWritesAreCoalesced()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var first = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        var second = new ManagedQuicStream(session, 4, QuicStreamType.Bidirectional);
        session.AddStream(first);
        session.AddStream(second);
        session.EnableCoalesceForTest();

        var returned = new List<byte[]>();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await first.WriteOwnedAsync(rented, 0, 8, completeWrites: false, returned.Add);
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(rented, returned[0]);
    }
}
