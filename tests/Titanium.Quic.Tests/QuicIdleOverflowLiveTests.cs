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

    private const ulong SixtyDayIdleMs = 60UL * 24 * 60 * 60 * 1000;

    private const ulong TenThousandYearIdleMs = 10000UL * 365 * 24 * 60 * 60 * 1000;

    [TestMethod]
    public async Task AHugePeerIdleInOneInitialLeavesTheListenerAccepting()
    {
        await AssertListenerSurvivesPeerIdle(HugeIdleMs, splitHello: false);
    }

    [TestMethod]
    public async Task AHugePeerIdleSplitAcrossTwoDatagramsLeavesTheListenerAccepting()
    {
        await AssertListenerSurvivesPeerIdle(HugeIdleMs, splitHello: true);
    }

    [TestMethod]
    public async Task ASixtyDayPeerIdleLeavesTheListenerAccepting()
    {
        await AssertListenerSurvivesPeerIdle(SixtyDayIdleMs, splitHello: false);
    }

    [TestMethod]
    public async Task ATenThousandYearPeerIdleLeavesTheListenerAccepting()
    {
        await AssertListenerSurvivesPeerIdle(TenThousandYearIdleMs, splitHello: false);
    }

    [TestMethod]
    public async Task AHugePeerIdleLeavesTheManagedClientConnected()
    {
        await AssertClientSurvivesPeerIdle(HugeIdleMs);
    }

    [TestMethod]
    public async Task ASixtyDayPeerIdleLeavesTheManagedClientConnected()
    {
        await AssertClientSurvivesPeerIdle(SixtyDayIdleMs);
    }

    [TestMethod]
    public async Task ATenThousandYearPeerIdleLeavesTheManagedClientConnected()
    {
        await AssertClientSurvivesPeerIdle(TenThousandYearIdleMs);
    }

    private static async Task AssertListenerSurvivesPeerIdle(ulong idleMs, bool splitHello)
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
        int firstFlight = await DriveClientAsync(listener.LocalEndPoint, splitHello, idleMs, cancel.Token);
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
        Assert.IsFalse(server.SessionForTest.IsClosed, "a later client could not use the listener after a peer announced idle " + idleMs);
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    private static async Task AssertClientSurvivesPeerIdle(ulong idleMs)
    {
        using X509Certificate2 certificate = Certificate();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)socket.LocalEndPoint!;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task server = Task.Run(() => DriveServerAsync(socket, certificate, idleMs, cancel.Token), cancel.Token);
        try
        {
            await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = endpoint,
                IdleTimeout = TimeSpan.Zero,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                },
            }, cancel.Token);
            await Task.Delay(300, cancel.Token);
            Assert.IsFalse(client.SessionForTest.IsClosed, "the client closed after a peer announced idle " + idleMs);
            Assert.AreNotEqual(0L, client.SessionForTest.NextTimeoutTicksFast(), "the client published no deadline for the peer idle timeout");
            await client.CloseAsync(0, cancel.Token);
            cancel.Cancel();
            try
            {
                await server;
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            cancel.Cancel();
        }
    }

    private static async Task<int> DriveClientAsync(IPEndPoint listener, bool splitHello, ulong idleMs, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.ReceiveTimeout = 200;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        PathInfo path = QuicConnectionSession.PathOf(local, listener);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] remoteId = QuicConnectionSession.NewConnectionId();
        using var client = new QuicConnectionCore();
        client.StartClient(path, clientId, remoteId, Parameters(clientId, splitHello, idleMs), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost" });
        // The ClientHello already carries the peer value. Drop local enforcement so a missing clamp faults the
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

    private static async Task DriveServerAsync(Socket socket, X509Certificate2 certificate, ulong idleMs, CancellationToken cancellationToken)
    {
        socket.ReceiveTimeout = 100;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        QuicConnectionCore? server = null;
        byte[] send = new byte[4096];
        byte[] recv = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
        PathInfo path = default;
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        try
        {
            while (!cancellationToken.IsCancellationRequested && DateTimeOffset.UtcNow < giveUp)
            {
                if (server is not null)
                {
                    int count = server.PollTransmit(DateTimeOffset.UtcNow, send, out _);
                    if (count > 0)
                    {
                        socket.SendTo(send.AsSpan(0, count), remote);
                        continue;
                    }
                }

                try
                {
                    int received = socket.ReceiveFrom(recv, ref remote);
                    if (received > 0)
                    {
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        path = QuicConnectionSession.PathOf(local, (IPEndPoint)remote);
                        if (server is null)
                        {
                            byte[] serverId = DestinationIdOf(recv.AsSpan(0, received));
                            server = new QuicConnectionCore();
                            server.StartServer(serverId, certificate, Parameters(serverId, splitHello: false, idleMs, client: false));
                        }

                        server.HandleDatagram(now, recv.AsSpan(0, received), path);
                    }
                }
                catch (SocketException)
                {
                    await Task.Delay(10, cancellationToken);
                }
            }
        }
        finally
        {
            server?.Dispose();
        }
    }

    private static byte[] DestinationIdOf(ReadOnlySpan<byte> datagram)
    {
        int length = datagram[5];
        return datagram.Slice(6, length).ToArray();
    }

    private static byte[] Parameters(byte[] localId, bool splitHello, ulong idleMs, bool client = true)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = localId,
            MaxIdleTimeout = idleMs,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = localId;
        }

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
