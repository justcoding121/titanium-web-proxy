#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
///     A write that ends the stream must travel as one STREAM frame with <c>FIN</c> set inside one packet. The two-call form it
///     replaced sent the payload and then a zero-length STREAM-only packet for the FIN, which doubled the datagrams on every
///     request and every response of an HTTP/3 exchange.
/// </summary>
[TestClass]
public sealed class QuicStreamFinTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void ACompletingWriteSendsPayloadAndFinInOnePacket()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, streamData: 1 << 20);
        Drain(client, server);

        byte[] payload = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];

        // The completion is requested in the same call as the payload, which is what ManagedQuicStream.WriteAsync(buffer,
        // completeWrites: true) does.
        Assert.AreEqual(payload.Length, client.SendStream(0, payload, completeWrites: true));

        int datagrams = Drain(client, server);

        // One packet carries the STREAM frame with the payload and the FIN bit. A separate zero-length FIN-only packet is what
        // this test fails on.
        Assert.AreEqual(1, datagrams, "a completing write sent " + datagrams + " datagrams");
        CollectionAssert.AreEqual(payload, server.ReceivedStream);
        Assert.IsTrue(server.IsStreamReadClosed(0, payload.Length), "the stream is not read-closed after the FIN");
        Assert.IsFalse(server.IsClosed);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void AWriteSplitByFlowControlKeepsFinForTheLastByte()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();

        // Four bytes of stream credit against an eight-byte write that also ends the stream. Attaching FIN to the four-byte
        // prefix would declare a final size of four, and the rest of the payload would then be a FINAL_SIZE_ERROR.
        Connect(client, server, certificate, streamData: 4);
        Drain(client, server);

        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.AreEqual(4, client.SendStream(0, payload, completeWrites: true));
        Drain(client, server);

        Assert.IsFalse(server.IsClosed, "the peer closed on a FIN that arrived before the last byte");
        Assert.IsFalse(server.IsStreamReadClosed(0, 4), "the stream read-closed on a partial payload");
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, server.ReceivedStream);

        server.GrantStreamCredit(0, 8, 8);
        Drain(client, server);

        Assert.IsFalse(server.IsClosed);
        CollectionAssert.AreEqual(payload, server.ReceivedStream);
        Assert.IsTrue(server.IsStreamReadClosed(0, payload.Length), "the FIN did not ride the last byte after the credit arrived");
    }

    [TestMethod]
    public void ACompletionAfterACompletingWriteStagesNothing()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, streamData: 1 << 20);
        Drain(client, server);

        Assert.AreEqual(3, client.SendStream(0, [9, 9, 9], completeWrites: true));
        int first = Drain(client, server);
        Assert.AreEqual(1, first, "the completing write sent " + first + " datagrams");

        // A completion with no payload after the send side already closed reports nothing queued and, more importantly, stages
        // no second STREAM frame. A zero-length STREAM frame carrying FIN after the final size is a FINAL_SIZE_ERROR at the peer.
        Assert.AreEqual(0, client.SendStream(0, ReadOnlySpan<byte>.Empty, completeWrites: true));

        Assert.AreEqual(0, Drain(client, server), "the completion after a completing write staged a packet");
        Assert.IsFalse(server.IsClosed, "a duplicate FIN closed the connection");
        CollectionAssert.AreEqual(new byte[] { 9, 9, 9 }, server.ReceivedStream);
    }

    [TestMethod]
    public async Task AStreamWriteWithCompletionSealsOneFrameOnTheWire()
    {
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);

        byte[] payload = [0xA1, 0xA2, 0xA3, 0xA4, 0xA5];
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

        Assert.IsFalse(outbound.CanWrite, "the send side is still open after a completing write");

        var received = new byte[payload.Length];
        int total = 0;
        while (total < received.Length)
        {
            int count = await inbound.ReadAsync(received.AsMemory(total), cancel.Token);
            if (count == 0)
            {
                break;
            }

            total += count;
        }

        CollectionAssert.AreEqual(payload, received);

        // The write closed the stream, so the reader sees end-of-stream at the final size without a second FIN frame.
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[1], cancel.Token));

        // A completion issued after the write does nothing and does not close the connection.
        await outbound.CompleteWritesAsync(cancel.Token);
        await client.PingAsync(cancel.Token);
        Assert.IsFalse(client.SessionForTest.IsClosed);
    }

    [TestMethod]
    public void APeerThatAdvertisesTwoHundredAndFiftySixStreamsIsReadAsTwoHundredAndFiftySix()
    {
        // The origin the client legs run against (QuicHttp3OriginHost) advertises MaxInboundBidirectionalStreams = 256. The
        // transport parameter has to arrive as 256 and stay 256, because a client that reads it as the 16 it advertises itself
        // would park a third of its request streams on MAX_STREAMS credit on every connection.
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, 1 << 20, bidi: 0, uni: 3));
        server.StartServer(ServerId, certificate, Parameters(client: false, 1 << 20, bidi: 256, uni: 3));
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
        Assert.AreEqual(256UL, client.PeerBidirectionalStreamLimit);

        int opened = 0;
        while (client.TryAllocateLocal(unidirectional: false, out _))
        {
            opened++;
        }

        Assert.AreEqual(256, opened, "the client could open " + opened + " bidirectional streams");
        Assert.AreEqual(3UL, client.PeerUnidirectionalStreamLimit);
    }

    private static int Drain(QuicConnectionCore left, QuicConnectionCore right)
    {
        int sent = 0;
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                sent++;
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }

        return sent;
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate, int streamData)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, streamData));
        server.StartServer(ServerId, certificate, Parameters(client: false, streamData));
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

    private static byte[] Parameters(bool client, int streamData, ulong bidi = 4, ulong uni = 4)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = (ulong)streamData,
            InitialMaxStreamDataBidiRemote = (ulong)streamData,
            InitialMaxStreamDataUni = (ulong)streamData,
            InitialMaxStreamsBidi = bidi,
            InitialMaxStreamsUni = uni,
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
}
#pragma warning restore CA1416
