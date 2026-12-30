#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Net;
using System.Net.Quic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicWriteAfterPeerStopTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void SendStoppedByPeerReportsThePeerAbort()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        InjectClientStreamStopSending(clientCore, 42);

        QuicException failure = Assert.ThrowsExactly<QuicException>(() => session.Send(0, [1, 2, 3]));

        Assert.AreEqual(QuicError.OperationAborted, failure.QuicError);
        Assert.AreEqual(42L, failure.ApplicationErrorCode);
        Assert.AreEqual("The stream was aborted.", failure.Message);
    }

    [TestMethod]
    public void SendWithCompletionStoppedByPeerReportsThePeerAbort()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        InjectClientStreamStopSending(clientCore, 42);

        QuicException failure = Assert.ThrowsExactly<QuicException>(() => session.Send(0, [1, 2, 3], completeWrites: true));

        Assert.AreEqual(QuicError.OperationAborted, failure.QuicError);
        Assert.AreEqual(42L, failure.ApplicationErrorCode);
        Assert.AreEqual("The stream was aborted.", failure.Message);
    }

    [TestMethod]
    public void SendAndScheduleFlushStoppedByPeerReportsThePeerAbort()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        InjectClientStreamStopSending(clientCore, 42);

        bool completed = false;
        ulong written = 0;
        QuicException failure = Assert.ThrowsExactly<QuicException>(() =>
            session.SendAndScheduleFlush(0, [1, 2, 3], completeWrites: false, ref completed, ref written));

        Assert.AreEqual(QuicError.OperationAborted, failure.QuicError);
        Assert.AreEqual(42L, failure.ApplicationErrorCode);
        Assert.AreEqual("The stream was aborted.", failure.Message);
        Assert.IsFalse(completed);
        Assert.AreEqual(0UL, written);
    }

    [TestMethod]
    public void QueueOutgoingStoppedByPeerReportsThePeerAbort()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        InjectClientStreamStopSending(clientCore, 42);

        QuicException? failure = null;
        session.RunWithGate(() =>
            failure = Assert.ThrowsExactly<QuicException>(() => session.QueueOutgoingHeld(0, [1, 2, 3], completeWrites: false)));

        Assert.IsNotNull(failure);
        Assert.AreEqual(QuicError.OperationAborted, failure.QuicError);
        Assert.AreEqual(42L, failure.ApplicationErrorCode);
        Assert.AreEqual("The stream was aborted.", failure.Message);
    }

    [TestMethod]
    public void OwnedSendStoppedByPeerReportsThePeerAbortAndReturnsTheBufferOnce()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        InjectClientStreamStopSending(clientCore, 42);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(QuicBufferCache.StreamBytes);
        int returned = 0;
        byte[]? returnedBuffer = null;
        try
        {
            bool completed = false;
            ulong written = 0;
            QuicException failure = Assert.ThrowsExactly<QuicException>(() =>
                session.SendAndScheduleFlushOwned(
                    new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional),
                    new QuicConnectionSession.OwnedWrite(
                        buffer,
                        4,
                        4096,
                        b =>
                        {
                            returned++;
                            returnedBuffer = b;
                        }),
                    completeWrites: false,
                    ref completed,
                    ref written));

            Assert.AreEqual(QuicError.OperationAborted, failure.QuicError);
            Assert.AreEqual(42L, failure.ApplicationErrorCode);
            Assert.AreEqual("The stream was aborted.", failure.Message);
            Assert.AreEqual(1, returned);
            Assert.AreSame(buffer, returnedBuffer);
            Assert.IsFalse(completed);
            Assert.AreEqual(0UL, written);
        }
        finally
        {
            if (returned == 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    [TestMethod]
    public void LargeCopiedSendStoppedByPeerReturnsItsRentedBufferOnce()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        InjectClientStreamStopSending(clientCore, 42);
        int before = clientCore.Buffers.StreamPoolCountForTest;

        byte[] payload = new byte[5000];
        Assert.ThrowsExactly<QuicException>(() => session.Send(0, payload));
        Assert.AreEqual(before + 1, clientCore.Buffers.StreamPoolCountForTest);

        Assert.ThrowsExactly<QuicException>(() => session.Send(0, payload, completeWrites: true));
        Assert.AreEqual(before + 1, clientCore.Buffers.StreamPoolCountForTest);
    }

    [TestMethod]
    public void WriteRefusedAfterLocalResetReportsTheResetError()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        session.Send(0, [1, 2, 3]);
        session.Reset(0, 77, 3);

        QuicException failure = Assert.ThrowsExactly<QuicException>(() => session.Send(0, [4, 5, 6]));

        Assert.AreEqual(QuicError.OperationAborted, failure.QuicError);
        Assert.AreEqual(77L, failure.ApplicationErrorCode);
        Assert.AreEqual("The stream was aborted.", failure.Message);
    }

    [TestMethod]
    public void QueuedWriteAfterLocalCloseReportsTheConnectionClosedError()
    {
        using var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, Certificate());
        using var session = Session(clientCore);
        session.Close(0);

        QuicException? failure = null;
        session.RunWithGate(() =>
            failure = Assert.ThrowsExactly<QuicException>(() => session.QueueOutgoingHeld(0, [1, 2, 3], completeWrites: false)));

        Assert.IsNotNull(failure);
        Assert.AreEqual(QuicError.ConnectionAborted, failure.QuicError);
        Assert.AreEqual(0L, failure.ApplicationErrorCode);
        Assert.AreEqual("The connection closed with error 0x0.", failure.Message);
    }

    private static QuicConnectionSession Session(QuicConnectionCore core) =>
        new(core, new NullTransport(), new IPEndPoint(IPAddress.Parse("10.0.0.1"), 443), new IPEndPoint(IPAddress.Parse("10.0.0.2"), 50000), ownsTransport: false);

    private static void InjectClientStreamStopSending(QuicConnectionCore core, long applicationError)
    {
        Assert.IsTrue(core.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(0UL, streamId);
        Span<byte> frame = stackalloc byte[24];
        var stop = new QuicFrame { Kind = QuicFrameKind.StopSending, StreamId = streamId, ErrorCode = (ulong)applicationError };
        int written = QuicFrameWriter.Write(in stop, default, frame);
        core.InjectApplicationPayload(frame[..written]);
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        using (certificate)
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
        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Parse("10.0.0.1"), 443);

        public int MaximumDatagramSize => 2048;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            new(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            new(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, LocalEndpoint));

        public void Dispose()
        {
        }
    }
}
