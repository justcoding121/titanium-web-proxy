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

[TestClass]
public sealed class QuicDatagramTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void DatagramsRoundTripAndAFullQueueDropsTheOldest()
    {
        using var pair = Handshake(65535, 65535);
        Assert.AreEqual(65535UL, pair.Client.PeerMaxDatagramFrameSize);
        Assert.AreEqual(65535UL, pair.Server.PeerMaxDatagramFrameSize);

        byte[] payload = [9, 8, 7, 6];
        Assert.AreEqual(DatagramSendStatus.Sent, pair.Client.TrySendDatagram(payload));
        Pump(pair.Client, pair.Server);
        Assert.IsTrue(pair.Server.TryReceiveDatagram(out byte[] received));
        CollectionAssert.AreEqual(payload, received);

        Assert.AreEqual(DatagramSendStatus.Sent, pair.Server.TrySendDatagram(new byte[] { 4 }));
        Pump(pair.Client, pair.Server);
        Assert.IsTrue(pair.Client.TryReceiveDatagram(out byte[] back));
        CollectionAssert.AreEqual(new byte[] { 4 }, back);

        for (int i = 0; i < 40; i++)
        {
            Assert.AreEqual(DatagramSendStatus.Sent, pair.Client.TrySendDatagram(new byte[] { (byte)i }));
        }

        Pump(pair.Client, pair.Server);
        int got = 0;
        byte last = 0;
        while (pair.Server.TryReceiveDatagram(out byte[] item))
        {
            got++;
            last = item[0];
        }

        Assert.AreEqual(QuicDatagramInbox.Capacity, got);
        Assert.AreEqual(39, last);
        Assert.IsFalse(pair.Server.IsClosed);
    }

    [TestMethod]
    public void AnUnnegotiatedDatagramClosesWithProtocolViolation()
    {
        using var pair = Handshake(0, 0);
        Assert.AreEqual(DatagramSendStatus.NotNegotiated, pair.Client.TrySendDatagram(new byte[] { 1 }));
        Assert.AreEqual(DatagramSendStatus.Sent, pair.Client.TrySendDatagram(new byte[] { 1, 2, 3 }, enforcePeerLimit: false));
        Pump(pair.Client, pair.Server);
        Assert.IsTrue(pair.Server.IsClosed);
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, pair.Server.CloseError);
    }

    [TestMethod]
    public void AnOversizedDatagramIsRejected()
    {
        using var pair = Handshake(65535, 32);
        Assert.AreEqual(DatagramSendStatus.TooLarge, pair.Client.TrySendDatagram(new byte[64]));
        Assert.IsFalse(pair.Server.IsClosed);

        Assert.AreEqual(DatagramSendStatus.Sent, pair.Client.TrySendDatagram(new byte[64], enforcePeerLimit: false));
        Pump(pair.Client, pair.Server);
        Assert.IsTrue(pair.Server.IsClosed);
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, pair.Server.CloseError);
    }

    [TestMethod]
    public async Task ManagedConnectionsExchangeOneDatagram()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                MaxDatagramFrameSize = 65535,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            MaxDatagramFrameSize = 2048,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "example.test",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        Assert.AreEqual(2048L, server.PeerMaxDatagramFrameSize);
        Assert.AreEqual(65535L, client.PeerMaxDatagramFrameSize);

        byte[] payload = [1, 2, 3, 4, 5];
        await client.SendDatagramAsync(payload, cancel.Token);
        ReadOnlyMemory<byte> received = await server.ReceiveDatagramAsync(cancel.Token);
        CollectionAssert.AreEqual(payload, received.ToArray());

        byte[] large = new byte[1200];
        large[0] = 9;
        await client.SendDatagramAsync(large, cancel.Token);
        ReadOnlyMemory<byte> largeReceived = await server.ReceiveDatagramAsync(cancel.Token);
        CollectionAssert.AreEqual(large, largeReceived.ToArray());

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await client.SendDatagramAsync(new byte[65536], cancel.Token));
    }

    private static Pair Handshake(ulong clientMax, ulong serverMax)
    {
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, clientMax));
        server.StartServer(ServerId, Certificate(), Parameters(client: false, serverMax));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
        return new Pair(client, server);
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 80; i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }
    }

    private static byte[] Parameters(bool client, ulong maxDatagram)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
            MaxDatagramFrameSize = maxDatagram,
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

    private sealed class Pair(QuicConnectionCore client, QuicConnectionCore server) : IDisposable
    {
        internal QuicConnectionCore Client { get; } = client;

        internal QuicConnectionCore Server { get; } = server;

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }
}
