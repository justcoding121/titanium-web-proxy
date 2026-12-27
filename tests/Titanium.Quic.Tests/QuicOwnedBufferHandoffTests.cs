#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
        session.RefreshPeerAbortEpochForTest();

        var returned = new List<byte[]>();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        await Assert.ThrowsExceptionAsync<QuicException>(async () =>
            await stream.WriteOwnedAsync(rented, 0, 8, completeWrites: false, returned.Add));
        Assert.AreEqual(1, returned.Count);
        Assert.AreSame(rented, returned[0]);
    }

    [TestMethod]
    public async Task WriteCoreThrowsWhenThePeerStoppedSending()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        int epoch = session.PeerAbortEpoch;
        core.NotePeerStopForTest(0, 42);
        session.RefreshPeerAbortEpochForTest();
        Assert.AreNotEqual(epoch, session.PeerAbortEpoch);
        Assert.IsTrue(stream.PeerStoppedSending);

        QuicException error = await Assert.ThrowsExceptionAsync<QuicException>(async () =>
            await stream.WriteCore(new byte[] { 1 }, completeWrites: false));
        Assert.AreEqual(QuicError.OperationAborted, error.QuicError);
        Assert.AreEqual(42, error.ApplicationErrorCode);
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

    [TestMethod]
    public void AnOwnedSendThatThrowsAfterAcceptanceIsReturnedOnceByTheConnection()
    {
        using X509Certificate2 certificate = Certificate();
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, certificate);
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var transport = new NullTransport();
        var session = new QuicConnectionSession(clientCore, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var stream = session.RentStream(0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] rented = ArrayPool<byte>.Shared.Rent(8192);
        int returned = 0;
        clientCore.SendStreamOwnedThrowForTest = 2;
        Assert.ThrowsException<InvalidOperationException>(() =>
            stream.WriteOwnedAsync(
                rented,
                0,
                8192,
                completeWrites: false,
                buffer =>
                {
                    Interlocked.Increment(ref returned);
                    ArrayPool<byte>.Shared.Return(buffer);
                }).AsTask().GetAwaiter().GetResult());
        clientCore.SendStreamOwnedThrowForTest = 0;
        Assert.AreEqual(0, Volatile.Read(ref returned), "the accepted buffer stayed with the connection");
        session.Dispose();
        Assert.AreEqual(1, Volatile.Read(ref returned), "the accepted buffer returned exactly once");
    }

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = server.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }

        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class NullTransport : IUdpPacketTransport
    {
        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 2048;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagrams.Length);

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new UdpReceived(0, LocalEndpoint);
        }

        public void Dispose()
        {
        }
    }

    [TestMethod]
    public void AdoptOfSixtyFourKilobytesAfterHeadersTakesTheBufferAndReadsAcrossTheEdge()
    {
        var send = new QuicSendBuffer();
        byte[] adopted = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        try
        {
            byte[] header = new byte[10];
            for (int i = 0; i < header.Length; i++)
                header[i] = (byte)(0x10 + i);
            send.Write(header);

            const int length = 64 * 1024;
            for (int i = 0; i < length; i++)
                adopted[i] = (byte)(i * 7 + 3);

            send.Adopt(adopted, 0, length, returned.Add);

            Assert.AreEqual(0, returned.Count, "a 64 KB adopt is taken whole, not copied");
            Assert.AreEqual(header.Length + length, send.End);
            Assert.AreEqual(2, send.PooledBlockCount);
            Assert.AreEqual(header.Length, send.FirstCapacity, "the header block is sealed at its written bytes");
            Assert.AreEqual(length, send.TailCapacity);

            (byte[] array, int offset) = send.PayloadSpan(header.Length);
            Assert.AreSame(adopted, array);
            Assert.AreEqual(0, offset);

            byte[] all = send.ToArray(0, header.Length + length);
            CollectionAssert.AreEqual(header, all.AsSpan(0, header.Length).ToArray());
            CollectionAssert.AreEqual(adopted.AsSpan(0, length).ToArray(), all.AsSpan(header.Length, length).ToArray());
        }
        finally
        {
            send.Discard();
            if (returned.Count == 0)
                ArrayPool<byte>.Shared.Return(adopted);
        }
    }

    [TestMethod]
    public void AdoptOfSixtyFourKilobytesWhileTheHeaderBlockIsReferencedStillTakesTheBuffer()
    {
        var send = new QuicSendBuffer();
        byte[] adopted = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        try
        {
            byte[] header = new byte[10];
            for (int i = 0; i < header.Length; i++)
                header[i] = (byte)(0x20 + i);
            send.Write(header);
            send.Retain(0, header.Length);

            const int length = 64 * 1024;
            for (int i = 0; i < length; i++)
                adopted[i] = (byte)(i * 5 + 1);

            send.Adopt(adopted, 0, length, returned.Add);

            Assert.AreEqual(0, returned.Count, "the referenced header block is not returned and the adopt is taken whole");
            Assert.AreEqual(2, send.PooledBlockCount);
            Assert.AreEqual(header.Length, send.FirstCapacity);

            (byte[] array, int offset) = send.PayloadSpan(header.Length);
            Assert.AreSame(adopted, array);
            Assert.AreEqual(0, offset);

            byte[] all = send.ToArray(0, header.Length + length);
            CollectionAssert.AreEqual(header, all.AsSpan(0, header.Length).ToArray());
            CollectionAssert.AreEqual(adopted.AsSpan(0, length).ToArray(), all.AsSpan(header.Length, length).ToArray());

            send.Release(0, header.Length);
        }
        finally
        {
            send.Discard();
            if (returned.Count == 0)
                ArrayPool<byte>.Shared.Return(adopted);
        }
    }

    [TestMethod]
    public void AdoptBelowTheCopyThresholdStillCopies()
    {
        var send = new QuicSendBuffer();
        byte[] adopted = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var returned = new List<byte[]>();
        try
        {
            byte[] header = new byte[10];
            for (int i = 0; i < header.Length; i++)
                header[i] = (byte)(0x30 + i);
            send.Write(header);

            const int length = 4095;
            byte[] expected = new byte[length];
            for (int i = 0; i < length; i++)
                expected[i] = (byte)(i * 3 + 2);
            expected.CopyTo(adopted, 0);

            send.Adopt(adopted, 0, length, returned.Add);

            Assert.AreEqual(1, returned.Count, "an adopt below 4,096 bytes is copied and the buffer returned immediately");
            Assert.AreSame(adopted, returned[0]);
            Assert.AreEqual(header.Length + length, send.End);

            byte[] all = send.ToArray(0, header.Length + length);
            CollectionAssert.AreEqual(header, all.AsSpan(0, header.Length).ToArray());
            CollectionAssert.AreEqual(expected, all.AsSpan(header.Length, length).ToArray());
        }
        finally
        {
            send.Discard();
            if (returned.Count == 0)
                ArrayPool<byte>.Shared.Return(adopted);
        }
    }

}
