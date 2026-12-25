#pragma warning disable CA1416 // The test names the BCL error type. It does not open a platform listener.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicIdleOverflowLiveTests
{
    private const ulong HugeIdleMs = (1UL << 62) - 1;

    [TestMethod]
    public async Task AHugePeerIdleInOneInitialLeavesTheListenerAccepting()
    {
        await AssertListenerSurvivesHugePeerIdle(splitHello: false);
    }

    [TestMethod]
    public async Task AHugePeerIdleSplitAcrossTwoDatagramsLeavesTheListenerAccepting()
    {
        await AssertListenerSurvivesHugePeerIdle(splitHello: true);
    }

    private static async Task AssertListenerSurvivesHugePeerIdle(bool splitHello)
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                IdleTimeout = TimeSpan.Zero,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int firstFlight = await DriveHugeClientAsync(listener.LocalEndPoint, splitHello, cancel.Token);
        if (splitHello)
        {
            Assert.IsTrue(firstFlight >= 2, "the ClientHello was not split across two datagrams: " + firstFlight);
        }
        else
        {
            Assert.AreEqual(1, firstFlight, "the ClientHello was not sent in one Initial: " + firstFlight);
        }

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        Assert.IsFalse(server.SessionForTest.IsClosed, "a later client could not use the listener after the huge idle announcement");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    private static async Task<int> DriveHugeClientAsync(IPEndPoint listener, bool splitHello, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.ReceiveTimeout = 200;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        PathInfo path = QuicConnectionSession.PathOf(local, listener);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] remoteId = QuicConnectionSession.NewConnectionId();
        using var client = new QuicConnectionCore();
        client.StartClient(path, clientId, remoteId, Parameters(clientId, splitHello), serverName: "localhost");
        // The ClientHello already carries 2^62-1. Drop local enforcement so a missing clamp faults the
        // listener rather than this sender.
        client.SetLocalIdleTimeout(0);

        byte[] send = new byte[2048];
        byte[] recv = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
        int firstFlight = 0;
        bool sawReply = false;
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTimeOffset.UtcNow < giveUp && !client.HandshakeComplete && !client.IsClosed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = client.PollTransmit(DateTimeOffset.UtcNow, send, out _);
            if (count > 0)
            {
                socket.SendTo(send.AsSpan(0, count), listener);
                if (!sawReply)
                {
                    firstFlight++;
                }

                continue;
            }

            try
            {
                int received = socket.ReceiveFrom(recv, ref remote);
                if (received > 0)
                {
                    sawReply = true;
                    client.HandleDatagram(DateTimeOffset.UtcNow, recv.AsSpan(0, received), path);
                }
            }
            catch (SocketException)
            {
                await Task.Delay(10, cancellationToken);
            }
        }

        return firstFlight;
    }

    private static byte[] Parameters(byte[] clientId, bool splitHello)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = clientId,
            MaxIdleTimeout = HugeIdleMs,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
        byte[] buffer = new byte[512 + (splitHello ? 2416 : 0)];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        if (splitHello)
        {
            written += AppendUnknownParameter(buffer.AsSpan(written), 2400);
        }

        return buffer[..written];
    }

    private static int AppendUnknownParameter(Span<byte> destination, int payloadBytes)
    {
        Span<byte> header = stackalloc byte[16];
        int headerLength = QuicVarInt.Encode(0x21, header);
        headerLength += QuicVarInt.Encode((ulong)payloadBytes, header[headerLength..]);
        header[..headerLength].CopyTo(destination);
        destination.Slice(headerLength, payloadBytes).Clear();
        return headerLength + payloadBytes;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
