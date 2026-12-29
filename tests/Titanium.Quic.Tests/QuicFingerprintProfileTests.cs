#pragma warning disable CA1416 // QuicStreamType is the BCL enum. The loopback listener binds 127.0.0.1 only.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Quic.Tests;

/// <summary>
/// The fingerprint profile over QUIC. A full profile ClientHello is larger than one Initial datagram, so it is
/// split across several CRYPTO packets. A reduced profile drops the post-quantum key share and may fit in one.
/// These tests prove the split seals at or below the path ceiling, pads the first Initial to the RFC 9000
/// section 14.1 minimum, splits a hello that is oversized on every platform, and that the peer reassembles and
/// completes.
/// </summary>
[TestClass]
public sealed class QuicFingerprintProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([127, 0, 0, 1], 443, [127, 0, 0, 1], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    /// <summary>
    /// A full profile hello carries the 1216-byte X25519MLKEM768 share and always needs more than one Initial.
    /// A reduced profile drops that share (no MLKem on this platform, or a FIPS policy), so its hello can fit
    /// exactly one Initial datagram at the 1200-byte unprobed ceiling.
    /// </summary>
    private static readonly bool FullProfile = TlsFingerprintProfiles.Chrome.Fidelity == TlsFingerprintFidelity.Full;

    private static readonly int ProfileMinimumInitialPackets = FullProfile ? 2 : 1;

    private static readonly string ProfileFidelity = FullProfile ? "full" : "reduced";

    [TestMethod]
    public void AProfileClientHelloIsSplitAcrossInitialPacketsThatFitThePath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, match: true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], FingerprintProfile = TlsFingerprintProfiles.Chrome });
        server.StartServer(ServerId, certificate, Parameters(client: false, match: true));

        var sizes = new List<int>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 4; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count == 0)
            {
                break;
            }

            sizes.Add(count);
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsTrue(sizes.Count >= ProfileMinimumInitialPackets, "a " + ProfileFidelity + " profile ClientHello needs at least " + ProfileMinimumInitialPackets + " Initial packet(s): " + sizes.Count + " of " + Join(sizes));
        foreach (int size in sizes)
        {
            // RFC 9000 section 14.1: every datagram that carries an Initial packet is expanded to at least 1200
            // bytes. A peer discards an undersized one, so the tail of a split hello would never arrive.
            Assert.IsTrue(size >= 1200, "every Initial datagram is padded to at least 1200 bytes, got " + size + " in " + Join(sizes));
            Assert.IsTrue(size <= client.PathMtu, "a datagram of " + size + " bytes is over the path ceiling of " + client.PathMtu);
        }
    }

    [TestMethod]
    public void AnOversizedProfileClientHelloIsSplitAcrossInitialPacketsOnEveryPlatform()
    {
        // A reduced profile drops the 1216-byte post-quantum share, so its hello can fit one Initial. A hello
        // that is over one Initial on every platform still has to fragment, so this proves the CRYPTO split runs
        // whether or not MLKem is supported. The bytes come from a transport parameter this endpoint does not
        // understand, which RFC 9000 section 18.1 tells the peer to ignore.
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        byte[] oversized = Parameters(client: true, match: true, extraParameterBytes: 2400);
        client.StartClient(Path, ClientId, ServerId, oversized, new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], FingerprintProfile = TlsFingerprintProfiles.Chrome });
        server.StartServer(ServerId, certificate, Parameters(client: false, match: true));

        var sizes = new List<int>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count == 0)
            {
                break;
            }

            sizes.Add(count);
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsTrue(sizes.Count >= 2, "an oversized ClientHello needs more than one Initial packet: " + sizes.Count + " of " + Join(sizes));
        foreach (int size in sizes)
        {
            // RFC 9000 section 14.1 pads every Initial datagram, not only the first.
            Assert.IsTrue(size >= 1200, "every Initial datagram is padded to at least 1200 bytes, got " + size + " in " + Join(sizes));
            Assert.IsTrue(size <= client.PathMtu, "a datagram of " + size + " bytes is over the path ceiling of " + client.PathMtu);
        }

        Pump(client, server);
        Assert.IsTrue(server.HandshakeComplete, "server: " + server.HandshakeCloseDetail());
        Assert.IsTrue(client.HandshakeComplete, "client: " + client.HandshakeCloseDetail());
    }

    [TestMethod]
    public void AProfileHandshakeCompletesAndCarriesStreamBytes()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, match: true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], FingerprintProfile = TlsFingerprintProfiles.Chrome });
        server.StartServer(ServerId, certificate, Parameters(client: false, match: true));
        Pump(client, server);

        Assert.IsTrue(client.HandshakeComplete, "client: " + client.HandshakeCloseDetail());
        Assert.IsTrue(server.HandshakeComplete, "server: " + server.HandshakeCloseDetail());
        Assert.IsFalse(client.IsClosed);
        Assert.IsFalse(server.IsClosed);

        Assert.AreEqual(1, client.SendStream(0, [0x5A]));
        Pump(client, server);
        Assert.AreEqual((byte)0x5A, server.ReceivedStreamByte);
    }

    [TestMethod]
    public void AProfileConnectionKeepsTheDefaultAcknowledgementPolicy()
    {
        // The profile suppresses the every-fourth experiment, the same rule the connection options apply.
        var options = new ManagedQuicClientConnectionOptions
        {
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
            AcknowledgeEveryFourthInOrderPacket = true,
        };
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.ConfigureAcknowledgementExperiment(options.AcknowledgeEveryFourthInOrderPacket, options.FingerprintProfile is not null);
        server.ConfigureAcknowledgementExperiment(options.AcknowledgeEveryFourthInOrderPacket, options.FingerprintProfile is not null);
        Assert.IsFalse(client.AcknowledgeEveryFourthInOrderPacket);
        Assert.IsFalse(server.AcknowledgeEveryFourthInOrderPacket);
    }

    [TestMethod]
    public async Task ALoopbackManagedConnectionWithAProfileCompletesAndTransfersStreamBytes()
    {
        using X509Certificate2 certificate = Certificate();
        string? offeredProtocol = null;
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, hello, _) =>
            {
                offeredProtocol = hello.ServerName;
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = [SslApplicationProtocol.Http3],
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        Assert.AreEqual("localhost", offeredProtocol);
        Assert.IsTrue(client.HandshakeCompleted);
        Assert.IsTrue(server.HandshakeCompleted);

        // The first Initial datagram carried the profile ClientHello, and both sides still reached application
        // data. The path stays at the unprobed 1200-byte ceiling.
        Assert.AreEqual(1200, client.PathMtu);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] payload = RandomNumberGenerator.GetBytes(256);
        await outbound.WriteAsync(payload, cancel.Token);
        await outbound.CompleteWritesAsync(cancel.Token);
        byte[] received = new byte[payload.Length];
        int read = 0;
        while (read < received.Length)
        {
            int count = await inbound.ReadAsync(received.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0);
            read += count;
        }

        CollectionAssert.AreEqual(payload, received);
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public void ARetryRestagesTheWholeProfileClientHello()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, match: true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], FingerprintProfile = TlsFingerprintProfiles.Chrome });
        server.StartServer(ServerId, certificate, Parameters(client: false, match: true));
        byte[] token = [0x71, 0x72, 0x73, 0x74, 0x75];
        server.ArmRetry(token);

        byte[] buffer = new byte[16384];
        int first = client.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(first > 0);
        server.HandleDatagram(Now, buffer.AsSpan(0, first), path);

        // The whole first flight leaves before the Retry arrives, so nothing of it is left staged.
        int drained = 1;
        for (int count = client.PollTransmit(Now, buffer, out path); count > 0 && drained < 8; count = client.PollTransmit(Now, buffer, out path))
        {
            drained++;
        }

        Assert.IsTrue(drained >= ProfileMinimumInitialPackets, "the first flight needed at least " + ProfileMinimumInitialPackets + " Initial packet(s), got " + drained);

        int retry = server.PollTransmit(Now, buffer, out path);
        Assert.IsTrue(retry > 0);
        Assert.AreEqual(0xF0, buffer[0], "the server answered with a Retry");
        client.HandleDatagram(Now, buffer.AsSpan(0, retry), path);

        // The retried hello is staged again from the start, so every packet carries the token: a full profile
        // splits it across several Initials, and a reduced profile's hello may fit in one. Every datagram stays
        // inside the path ceiling.
        int retried = 0;
        for (int i = 0; i < 4; i++)
        {
            int count = client.PollTransmit(Now, buffer, out path);
            if (count == 0)
            {
                break;
            }

            retried++;
            Assert.IsTrue(count >= 1200, "every retried Initial datagram is padded to at least 1200 bytes, got " + count);
            Assert.IsTrue(count <= client.PathMtu, "a retried datagram of " + count + " bytes is over the path ceiling");
            var reader = new QuicDatagramReader(buffer.AsSpan(0, count), 0);
            Assert.IsTrue(reader.TryRead(out QuicPacket packet));
            Assert.AreEqual(QuicPacketKind.Initial, packet.Kind);
            CollectionAssert.AreEqual(token, packet.Token.ToArray());
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsTrue(retried >= ProfileMinimumInitialPackets, "the retried hello needs at least " + ProfileMinimumInitialPackets + " Initial packet(s), got " + retried);
        CollectionAssert.AreEqual(token, server.ReceivedInitialToken);
        Pump(client, server);
        Assert.IsTrue(server.HandshakeComplete, "server: " + server.HandshakeCloseDetail());
        Assert.IsTrue(client.HandshakeComplete, "client: " + client.HandshakeCloseDetail());
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 24; i++)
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

    private static byte[] Parameters(bool client, bool match, int extraParameterBytes = 0)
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
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = match ? ServerId : [0xFF];
        }

        byte[] buffer = new byte[512 + extraParameterBytes + 16];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        Assert.IsTrue(written > 0);
        if (extraParameterBytes > 0)
        {
            written += AppendUnknownParameter(buffer.AsSpan(written), extraParameterBytes);
        }

        return buffer[..written];
    }

    /// <summary>
    /// Appends one transport parameter with an unassigned identifier (0x21). RFC 9000 section 18.1 requires a
    /// peer to ignore a parameter it does not understand, so the bytes enlarge the ClientHello without
    /// changing the handshake.
    /// </summary>
    private static int AppendUnknownParameter(Span<byte> destination, int payloadBytes)
    {
        Span<byte> header = stackalloc byte[16];
        int headerLength = QuicVarInt.Encode(0x21, header);
        headerLength += QuicVarInt.Encode((ulong)payloadBytes, header[headerLength..]);
        Assert.IsTrue(headerLength > 0 && destination.Length >= headerLength + payloadBytes);
        header[..headerLength].CopyTo(destination);
        destination.Slice(headerLength, payloadBytes).Clear();
        return headerLength + payloadBytes;
    }

    private static string Join(List<int> sizes)
    {
        var text = new System.Text.StringBuilder("[");
        for (int i = 0; i < sizes.Count; i++)
        {
            if (i > 0)
            {
                text.Append(", ");
            }

            text.Append(sizes[i]);
        }

        return text.Append(']').ToString();
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
