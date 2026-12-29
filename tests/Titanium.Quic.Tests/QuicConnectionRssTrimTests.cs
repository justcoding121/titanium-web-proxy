#pragma warning disable CA1416 // The tests use the BCL stream-type enum; the listener is the managed stack.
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
public sealed class QuicConnectionRssTrimTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void ReleaseAfterCloseWaitsForAnOpenConnectionOrStagedPacketOrFlightHold()
    {
        using (var open = new QuicConnectionCore())
        {
            open.ReleaseAfterClose();
            Assert.IsFalse(open.ClosedResourcesReleasedForTest, "an open connection keeps its resources");
            open.Dispose();
            Assert.IsTrue(open.ClosedResourcesReleasedForTest);
        }

        using (var staged = new QuicConnectionCore())
        {
            staged.Close(0);
            Assert.IsTrue(staged.IsClosed);
            staged.EnqueueStagedMarkerForTest(1);
            Assert.AreEqual(1, staged.StagedCountForTest);
            staged.ReleaseAfterClose();
            Assert.IsFalse(staged.ClosedResourcesReleasedForTest, "a staged packet keeps the closed resources");
            staged.RetireStagedFrontForTest();
            staged.ReleaseAfterClose();
            Assert.IsTrue(staged.ClosedResourcesReleasedForTest);
            staged.ReleaseAfterClose();
            Assert.IsTrue(staged.ClosedResourcesReleasedForTest, "a second release is idempotent");
            staged.Dispose();
            Assert.AreEqual(0, staged.Buffers.CountForTest);
        }

        using (var held = new QuicConnectionCore())
        {
            held.Close(0);
            held.HoldFlight();
            held.ReleaseAfterClose();
            Assert.IsFalse(held.ClosedResourcesReleasedForTest, "an in-flight flight slice keeps the closed resources");
            held.EndFlightSend();
            held.ReleaseAfterClose();
            Assert.IsTrue(held.ClosedResourcesReleasedForTest);
            held.Dispose();
            Assert.AreEqual(0, held.Buffers.CountForTest);
        }
    }

    [TestMethod]
    public void ReleaseAfterCloseReleasesFlightAndSlabWhenTheCloseFlushCompletes()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        client.Buffers.Return(client.Buffers.Rent(1));
        Assert.IsTrue(client.Buffers.CountForTest >= 1);
        Assert.AreEqual(200, client.SendStream(4, Pattern(200)));
        client.PrepareTransmit(Now);
        Assert.IsTrue(client.PreviewTransmit(8192, out bool shared, out _));
        Assert.IsTrue(shared, "the payload seals into the flight buffer");
        Assert.IsTrue(client.DrainOne(8192, Span<byte>.Empty, out _, out _, out _) > 0);
        client.ReleaseDrainedOwned();
        client.HoldFlight();
        client.EndFlightSend();
        Assert.AreEqual(0, client.StagedCountForTest);
        Assert.IsTrue(client.FlightBufferRetainedForTest);

        client.Close(0);
        Assert.IsTrue(client.IsClosed);
        client.ReleaseAfterClose();
        Assert.IsFalse(client.ClosedResourcesReleasedForTest, "the staged close packet delays the release");

        byte[] buffer = new byte[16384];
        while (client.PollTransmit(Now, buffer, out _) > 0)
        {
        }

        Assert.AreEqual(0, client.StagedCountForTest);
        client.ReleaseAfterClose();
        Assert.IsTrue(client.ClosedResourcesReleasedForTest);
        Assert.IsFalse(client.FlightBufferRetainedForTest, "the flight buffer returns to the shared pool");
        Assert.AreEqual(0, client.Buffers.CountForTest, "the slab returns to the shared pool");

        client.ReleaseAfterClose();
        client.Dispose();
        Assert.AreEqual(0, client.Buffers.CountForTest, "dispose after the release is idempotent");
    }

    [TestMethod]
    public void TrimIdleReleasesIdleBuffersAndLetsTheConnectionRentTheFlightAgain()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        client.Buffers.Return(client.Buffers.Rent(1));
        client.Buffers.ReturnStream(client.Buffers.RentStream(QuicBufferCache.StreamBytes));
        client.Buffers.ReturnDrain(client.Buffers.RentDrain());
        Assert.AreEqual(200, client.SendStream(4, Pattern(200)));
        client.PrepareTransmit(Now);
        Assert.IsTrue(client.PreviewTransmit(8192, out bool shared, out _));
        Assert.IsTrue(shared, "the payload seals into the flight buffer");
        Assert.IsTrue(client.DrainOne(8192, Span<byte>.Empty, out _, out _, out _) > 0);
        client.ReleaseDrainedOwned();
        client.HoldFlight();
        Assert.AreEqual(0, client.StagedCountForTest);
        Assert.IsTrue(client.FlightBufferRetainedForTest);

        client.TrimIdle();
        Assert.IsTrue(client.FlightBufferRetainedForTest, "an active flight hold is not trimmed");
        Assert.AreEqual(1, client.Buffers.StreamPoolCountForTest, "slab slots wait while the flight is held");

        client.EndFlightSend();
        client.TrimIdle();
        Assert.IsFalse(client.FlightBufferRetainedForTest, "the idle flight buffer is released");
        Assert.AreEqual(0, client.Buffers.CountForTest);
        Assert.AreEqual(0, client.Buffers.StreamPoolCountForTest);
        Assert.AreEqual(0, client.Buffers.DrainPoolCountForTest);

        DateTimeOffset later = Now + TimeSpan.FromMilliseconds(50);
        Assert.AreEqual(200, client.SendStream(8, Pattern(200)));
        client.PrepareTransmit(later);
        Assert.IsTrue(client.PreviewTransmit(8192, out bool resealed, out _));
        Assert.IsTrue(resealed, "the flight buffer is rented again for the next send");
        Assert.IsTrue(client.DrainOne(8192, Span<byte>.Empty, out _, out _, out _) > 0);
        client.ReleaseDrainedOwned();
        client.HoldFlight();
        client.EndFlightSend();
        Assert.IsTrue(client.FlightBufferRetainedForTest);
    }

    [TestMethod]
    public async Task CloseAsyncReleasesTheClosedConnectionBeforeDispose()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(Pattern(200), cancel.Token);
        await outbound.FlushBufferedAsync(cancel.Token);
        await client.CloseAsync(0, cancel.Token);

        QuicConnectionCore core = client.SessionForTest.CoreForTest;
        Assert.IsTrue(core.IsClosed);
        Assert.IsTrue(core.ClosedResourcesReleasedForTest, "the close flush releases the closed connection resources");
        Assert.IsFalse(core.FlightBufferRetainedForTest);
        Assert.AreEqual(0, core.Buffers.CountForTest);
    }

    [TestMethod]
    public async Task APeerCloseReleasesTheClosedConnectionResources()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        await server.CloseAsync(0, cancel.Token);
        QuicConnectionCore core = client.SessionForTest.CoreForTest;
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!core.ClosedResourcesReleasedForTest && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, cancel.Token);
        }

        Assert.IsTrue(core.IsClosed, "the peer close closed the client connection");
        Assert.IsTrue(core.ClosedResourcesReleasedForTest, "the peer close released the closed connection resources");
        Assert.AreEqual(0, core.Buffers.CountForTest);
    }

    private static async Task<ManagedQuicListener> Listen(X509Certificate2 certificate)
    {
        return await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
    }

    private static Task<ManagedQuicConnection> Connect(IPEndPoint remote, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = static (_, presented, _, _) => presented != null,
            },
        }, cancellationToken).AsTask();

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

        Assert.IsTrue(client.HandshakeComplete, "client handshake close 0x" + client.CloseError.ToString("x"));
        Assert.IsTrue(server.HandshakeComplete, "server handshake close 0x" + server.CloseError.ToString("x"));
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(i * 31);
        }

        return data;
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
            InitialMaxStreamsBidi = 8,
            InitialMaxStreamsUni = 8,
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
