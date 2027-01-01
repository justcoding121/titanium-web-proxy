using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class Tls12HandshakeAndInteropTests
{
    private const int BulkLength = (64 * 1024) + 100;

    [TestMethod]
    public void DefaultEngineClientHelloStaysTls13Only()
    {
        byte[] script = new byte[96];
        script.AsSpan().Fill(0x11);
        using var engine = new TlsEngine(TlsRole.Client, entropy: new FixedEntropy(script), serverName: "localhost");
        var output = new TlsOutput();
        engine.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        Assert.AreEqual(22, hello[0]);
        Assert.AreEqual(0x0301, (hello[1] << 8) | hello[2]);
        Assert.AreEqual(0, hello[76]);
        Assert.AreEqual(2, hello[77]);
        Assert.AreEqual(0x13, hello[78]);
        Assert.AreEqual(0x01, hello[79]);
        Assert.IsTrue(hello.AsSpan(5).IndexOf(new byte[] { 0x03, 0x04 }) > 0);
        Assert.AreEqual(-1, hello.AsSpan(76, 4).IndexOf(new byte[] { 0xC0, 0x2B }));
    }

    [TestMethod]
    public void PinnedTls12ClientHelloOffersOnlyThePinnedSuite()
    {
        using var inner = new MemoryStream();
        using var stream = new TlsStream(inner, new TlsStreamOptions { CipherSuites = [0xC02F] });
        Assert.ThrowsExactly<IOException>(() => stream.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12,
        }));
        byte[] record = inner.ToArray();
        Assert.IsTrue(HandshakeFraming.TryUnwrapHandshakeRecord(record, out ReadOnlySpan<byte> hello, out _, out _), "the client did not write a handshake record");
        Assert.IsTrue(HandshakeMessages.TryReadClientHello(hello, out ClientHelloView view, out _));
        CollectionAssert.AreEqual(new byte[] { 0xC0, 0x2F }, view.CipherSuites.ToArray());
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DowngradeSentinelIsIllegalWhenTls13WasOffered(bool tls11Sentinel)
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            EnabledProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] record = ServerHelloRecord(0xC02B, tls11Sentinel ? SentinelTls11 : SentinelTls12);
        client.Advance(record, out int consumed, output);
        Assert.AreEqual(record.Length, consumed);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(47, client.LastLocalAlert);
    }

    [TestMethod]
    public void UnofferedCipherIsIllegalParameter()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            EnabledProtocols = SslProtocols.Tls12,
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] record = ServerHelloRecord(0xC013, sentinel: null);
        client.Advance(record, out int consumed, output);
        Assert.AreEqual(record.Length, consumed);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(47, client.LastLocalAlert);
    }

    [TestMethod]
    public void OfferedLegacyCipherFailsClosed()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            EnabledProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] record = ServerHelloRecord(0xC013, sentinel: null);
        TlsUnsupportedCipherException error = Assert.ThrowsExactly<TlsUnsupportedCipherException>(() => client.Advance(record, out _, output));
        Assert.AreEqual(0xC013, error.CipherSuite);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(47, client.LastLocalAlert);
    }

    [TestMethod]
    public void DualStackServerWritesTheTls12DowngradeSentinel()
    {
        using X509Certificate2 certificate = Issue("p256");
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            EnabledProtocols = SslProtocols.Tls12,
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        using var server = new TlsEngine(TlsRole.Server)
        {
            EnabledProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        };
        server.Advance(hello, out _, output);
        Assert.AreEqual(TlsEngineState.WaitClientHelloDecision, server.State);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        byte[] flight = output.Bytes.ToArray();
        Assert.AreEqual(22, flight[0]);
        Assert.AreEqual(2, flight[5]);
        CollectionAssert.AreEqual(SentinelTls12, flight.AsSpan(11 + 24, 8).ToArray());
    }

    [TestMethod]
    public void LegacyProtocolMasksAreRejected()
    {
        using var inner = new MemoryStream();
        using var stream = new TlsStream(inner);
        Assert.ThrowsExactly<TlsVersionNotSupportedException>(() => stream.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = (SslProtocols)768,
        }));
        using var second = new MemoryStream();
        using var again = new TlsStream(second);
        Assert.ThrowsExactly<TlsVersionNotSupportedException>(() => again.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | (SslProtocols)192,
        }));
    }

    [DataTestMethod]
    [DataRow(0xC02B, "p256", "h2", false)]
    [DataRow(0xC02C, "p256", "h2", false)]
    [DataRow(0xCCA9, "p256", "h2", false)]
    [DataRow(0xC02B, "p384", "h2", false)]
    [DataRow(0xC02C, "p384", "h2", false)]
    [DataRow(0xCCA9, "p384", "h2", false)]
    [DataRow(0xC02F, "rsa", "h2", false)]
    [DataRow(0xC030, "rsa", "h2", false)]
    [DataRow(0xCCA8, "rsa", "h2", false)]
    [DataRow(0xC02B, "p256", "http/1.1", false)]
    [DataRow(0xC02F, "rsa", "h2", true)]
    [DataRow(0xC02C, "p384", "http/1.1", true)]
    [Timeout(60000)]
    public async Task ManagedPeersCompleteTls12(int cipher, string certificateKind, string protocol, bool suppressExtendedMasterSecret)
    {
        using X509Certificate2 certificate = Issue(certificateKind);
        SslApplicationProtocol application = protocol == "h2" ? SslApplicationProtocol.Http2 : SslApplicationProtocol.Http11;
        (TlsStream client, TlsStream server) pair = await OpenManagedPair(
            certificate,
            SslProtocols.Tls12,
            SslProtocols.Tls12,
            application,
            (ushort)cipher,
            suppressExtendedMasterSecret);
        await using (pair.client)
        await using (pair.server)
        {
            Assert.AreEqual(SslProtocols.Tls12, pair.client.SslProtocol);
            Assert.AreEqual(SslProtocols.Tls12, pair.server.SslProtocol);
            Assert.AreEqual((TlsCipherSuite)cipher, pair.client.NegotiatedCipherSuite);
            Assert.AreEqual((TlsCipherSuite)cipher, pair.server.NegotiatedCipherSuite);
            Assert.AreEqual(application, pair.client.NegotiatedApplicationProtocol);
            Assert.AreEqual(application, pair.server.NegotiatedApplicationProtocol);
            await RoundTrip(pair.client, pair.server);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Tls12ClientAgainstDualServerNegotiatesTls12()
    {
        using X509Certificate2 certificate = Issue("p256");
        (TlsStream client, TlsStream server) pair = await OpenManagedPair(
            certificate,
            SslProtocols.Tls12,
            SslProtocols.Tls12 | SslProtocols.Tls13,
            SslApplicationProtocol.Http2,
            cipher: null,
            suppressExtendedMasterSecret: false);
        await using (pair.client)
        await using (pair.server)
        {
            Assert.AreEqual(SslProtocols.Tls12, pair.client.SslProtocol);
            Assert.AreEqual(SslProtocols.Tls12, pair.server.SslProtocol);
            Assert.AreEqual(TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, pair.client.NegotiatedCipherSuite);
            await RoundTrip(pair.client, pair.server);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task DualStackPeersStillNegotiateTls13()
    {
        using X509Certificate2 certificate = Issue("p256");
        (TlsStream client, TlsStream server) pair = await OpenManagedPair(
            certificate,
            SslProtocols.None,
            SslProtocols.None,
            SslApplicationProtocol.Http2,
            cipher: null,
            suppressExtendedMasterSecret: false);
        await using (pair.client)
        await using (pair.server)
        {
            Assert.AreEqual(SslProtocols.Tls13, pair.client.SslProtocol);
            Assert.AreEqual(SslProtocols.Tls13, pair.server.SslProtocol);
            Assert.AreEqual(TlsCipherSuite.TLS_AES_128_GCM_SHA256, pair.client.NegotiatedCipherSuite);
            Assert.AreEqual(TlsCipherSuite.TLS_AES_128_GCM_SHA256, pair.server.NegotiatedCipherSuite);
            await RoundTrip(pair.client, pair.server);
        }
    }

    [TestMethod]
    public void ConnectedPeersRejectRenegotiation()
    {
        using X509Certificate2 certificate = Issue("p256");
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        using var server = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes, out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        byte[] serverFlight = output.Bytes.ToArray();
        client.Advance(serverFlight, out int consumed, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State);
        client.Resume(true, output);
        client.Advance(serverFlight.AsSpan(consumed), out _, output);
        byte[] clientFlight = output.Bytes.ToArray();
        Assert.AreEqual(TlsEngineState.WaitTls12ServerChangeCipherSpec, client.State);
        server.Advance(clientFlight, out _, output);
        Assert.AreEqual(TlsEngineState.Connected, server.State);
        client.Advance(output.Bytes, out _, output);
        Assert.AreEqual(TlsEngineState.Connected, client.State);

        server.AdvanceDatagram([1, 0, 0, 0], output);
        Assert.AreEqual(TlsEngineState.Closed, server.State);
        Assert.AreEqual(100, server.LastLocalAlert);
        client.AdvanceDatagram([0, 0, 0, 0], output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(100, client.LastLocalAlert);
    }

    [TestMethod]
    public void ServerResumesATls12SessionThatRepeatsTheClientHello()
    {
        byte[] script = new byte[512];
        script.AsSpan().Fill(0x5A);
        using X509Certificate2 certificate = Issue("p256");
        var output = new TlsOutput();
        byte[] issuedSession;
        using (var client = new TlsEngine(TlsRole.Client, entropy: new FixedEntropy((byte[])script.Clone()), serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 })
        using (var server = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12 })
        {
            client.Advance([], out _, output);
            server.Advance(output.Bytes, out _, output);
            server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
            byte[] serverFlight = output.Bytes.ToArray();
            Assert.IsTrue(serverFlight.Length > 76 && serverFlight[43] == 32);
            issuedSession = serverFlight.AsSpan(44, 32).ToArray();
            client.Advance(serverFlight, out int consumed, output);
            client.Resume(true, output);
            client.Advance(serverFlight.AsSpan(consumed), out _, output);
            server.Advance(output.Bytes, out _, output);
            client.Advance(output.Bytes, out _, output);
            Assert.AreEqual(TlsEngineState.Connected, server.State);
            Assert.AreEqual(TlsEngineState.Connected, client.State);
        }

        issuedSession.CopyTo(script.AsSpan(32));
        output.Clear();
        using var again = new TlsEngine(TlsRole.Client, entropy: new FixedEntropy(script), serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        using var resumed = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12 };
        again.Advance([], out _, output);
        resumed.Advance(output.Bytes, out _, output);
        resumed.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        Assert.AreEqual(TlsEngineState.WaitTls12ClientChangeCipherSpec, resumed.State);
        byte[] resumedFlight = output.Bytes.ToArray();
        Assert.IsTrue(resumedFlight.Length > 40);
        again.Advance(resumedFlight, out _, output);
        Assert.AreEqual(TlsEngineState.Closed, again.State);
        Assert.AreNotEqual(0, again.LastLocalAlert);
    }

    [TestMethod]
    public void ResumeFollowsRfc7627WhenTheExtendedMasterSecretBitChanges()
    {
        using X509Certificate2 certificate = Issue("p256");

        // A stored session that did not use EMS, and a ClientHello that offers it, declines the abbreviation
        // and continues the full handshake. RFC 7627 section 5.3.
        byte[] withoutEms = EstablishTls12Session(certificate, serverSuppressEms: true);
        var output = new TlsOutput();
        using (var client = new TlsEngine(TlsRole.Client, entropy: new FixedEntropy(withoutEms), serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 })
        using (var server = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12 })
        {
            client.Advance([], out _, output);
            server.Advance(output.Bytes, out _, output);
            server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
            Assert.AreEqual(0, server.LastLocalAlert);
            Assert.AreEqual(TlsEngineState.WaitTls12ClientKeyExchange, server.State);
        }

        // The dangerous direction aborts: the stored session used EMS and the new ClientHello omits it.
        byte[] withEms = EstablishTls12Session(certificate, serverSuppressEms: false);
        output.Clear();
        using var omitting = new TlsEngine(TlsRole.Client, entropy: new FixedEntropy(withEms), serverName: "localhost")
        {
            EnabledProtocols = SslProtocols.Tls12,
            SuppressExtendedMasterSecret = true,
        };
        using var resumed = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12 };
        omitting.Advance([], out _, output);
        resumed.Advance(output.Bytes, out _, output);
        resumed.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        Assert.AreEqual(TlsEngineState.Closed, resumed.State);
        Assert.AreEqual(40, resumed.LastLocalAlert);
    }

    [DataTestMethod]
    [DataRow("p256")]
    [DataRow("rsa")]
    [Timeout(60000)]
    public async Task ManagedClientSpeaksTls12ToSslStream(string certificateKind)
    {
        using X509Certificate2 certificate = Issue(certificateKind);
        using TcpListener listener = Listen();
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var ssl = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false, static (_, _, _, _) => true);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            });
            Assert.AreEqual(SslProtocols.Tls12, ssl.SslProtocol);
            Assert.AreEqual(SslApplicationProtocol.Http2, ssl.NegotiatedApplicationProtocol);
            await Echo(ssl);
        });
        using TcpClient tcp = Connect(listener);
        await using var client = new TlsStream(tcp.GetStream(), StreamOptions(null, false));
        await client.AuthenticateAsClientAsync(ClientOptions(SslProtocols.Tls12, SslApplicationProtocol.Http2));
        Assert.AreEqual(SslProtocols.Tls12, client.SslProtocol);
        Assert.AreEqual(SslApplicationProtocol.Http2, client.NegotiatedApplicationProtocol);
        Assert.IsTrue(IsTls12Aead((ushort)client.NegotiatedCipherSuite));
        await Speak(client, server);
    }

    [DataTestMethod]
    [DataRow("p256")]
    [DataRow("rsa")]
    [Timeout(60000)]
    public async Task SslStreamClientSpeaksTls12ToManagedServer(string certificateKind)
    {
        using X509Certificate2 certificate = Issue(certificateKind);
        using TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptManaged(listener, certificate, SslProtocols.Tls12, SslApplicationProtocol.Http2, null, false);
        using TcpClient tcp = Connect(listener);
        await using var ssl = new SslStream(tcp.GetStream());
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12,
            ApplicationProtocols = [SslApplicationProtocol.Http2],
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        });
        await using TlsStream server = await accepted;
        listener.Stop();
        Assert.AreEqual(SslProtocols.Tls12, ssl.SslProtocol);
        Assert.AreEqual(SslProtocols.Tls12, server.SslProtocol);
        Assert.AreEqual(SslApplicationProtocol.Http2, ssl.NegotiatedApplicationProtocol);
        Assert.AreEqual(SslApplicationProtocol.Http2, server.NegotiatedApplicationProtocol);
        Assert.IsTrue(IsTls12Aead((ushort)server.NegotiatedCipherSuite));
        await RoundTrip(ssl, server);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task DualManagedClientFallsBackToAnSslStreamTls12Server()
    {
        using X509Certificate2 certificate = Issue("rsa");
        using TcpListener listener = Listen();
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var ssl = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false, static (_, _, _, _) => true);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            });
            Assert.AreEqual(SslProtocols.Tls12, ssl.SslProtocol);
            await Echo(ssl);
        });
        using TcpClient tcp = Connect(listener);
        await using var client = new TlsStream(tcp.GetStream(), StreamOptions(null, false));
        await client.AuthenticateAsClientAsync(ClientOptions(SslProtocols.Tls12 | SslProtocols.Tls13, SslApplicationProtocol.Http11));
        Assert.AreEqual(SslProtocols.Tls12, client.SslProtocol);
        Assert.AreEqual(SslApplicationProtocol.Http11, client.NegotiatedApplicationProtocol);
        Assert.IsTrue(IsTls12Aead((ushort)client.NegotiatedCipherSuite));
        await Speak(client, server);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task DualSslStreamClientNegotiatesTls12WithAManagedServer()
    {
        using X509Certificate2 certificate = Issue("p256");
        using TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptManaged(listener, certificate, SslProtocols.Tls12, SslApplicationProtocol.Http2, null, false);
        using TcpClient tcp = Connect(listener);
        await using var ssl = new SslStream(tcp.GetStream());
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ApplicationProtocols = [SslApplicationProtocol.Http2],
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        });
        await using TlsStream server = await accepted;
        listener.Stop();
        Assert.AreEqual(SslProtocols.Tls12, ssl.SslProtocol);
        Assert.AreEqual(SslProtocols.Tls12, server.SslProtocol);
        Assert.AreEqual(SslApplicationProtocol.Http2, server.NegotiatedApplicationProtocol);
        await RoundTrip(ssl, server);
    }

    private static async Task<(TlsStream Client, TlsStream Server)> OpenManagedPair(
        X509Certificate2 certificate,
        SslProtocols clientProtocols,
        SslProtocols serverProtocols,
        SslApplicationProtocol protocol,
        ushort? cipher,
        bool suppressExtendedMasterSecret)
    {
        TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptManaged(listener, certificate, serverProtocols, protocol, cipher, suppressExtendedMasterSecret);
        TcpClient tcp = Connect(listener);
        var client = new TlsStream(tcp.GetStream(), StreamOptions(null, false));
        await client.AuthenticateAsClientAsync(ClientOptions(clientProtocols, protocol));
        TlsStream server = await accepted;
        listener.Stop();
        return (client, server);
    }

    private static async Task<TlsStream> AcceptManaged(
        TcpListener listener,
        X509Certificate2 certificate,
        SslProtocols protocols,
        SslApplicationProtocol protocol,
        ushort? cipher,
        bool suppressExtendedMasterSecret)
    {
        (TcpClient tcp, TlsStream stream) accepted = await AcceptManagedRaw(listener, certificate, protocols, protocol, cipher, suppressExtendedMasterSecret);
        return accepted.stream;
    }

    private static Task<(TcpClient Tcp, TlsStream Stream)> AcceptManagedRaw(
        TcpListener listener,
        X509Certificate2 certificate,
        SslProtocols protocols,
        SslApplicationProtocol protocol,
        ushort? cipher = null,
        bool suppressExtendedMasterSecret = false)
    {
        return Task.Run(async () =>
        {
            TcpClient accepted = await listener.AcceptTcpClientAsync();
            accepted.NoDelay = true;
            var stream = new TlsStream(accepted.GetStream(), StreamOptions(cipher, suppressExtendedMasterSecret));
            await stream.AuthenticateAsServerAsync(ServerOptions(certificate, protocols, protocol));
            return (accepted, stream);
        });
    }

    private static async Task RoundTrip(Stream left, Stream right)
    {
        byte[] payload = new byte[BulkLength];
        RandomNumberGenerator.Fill(payload);
        Task<byte[]> reading = ReadExact(right, payload.Length);
        await left.WriteAsync(payload);
        CollectionAssert.AreEqual(payload, await reading);
        Task<byte[]> returning = ReadExact(left, payload.Length);
        await right.WriteAsync(payload);
        CollectionAssert.AreEqual(payload, await returning);
    }

    private static async Task Echo(Stream stream)
    {
        byte[] payload = await ReadExact(stream, BulkLength);
        await stream.WriteAsync(payload);
    }

    private static async Task Speak(Stream client, Task server)
    {
        byte[] payload = new byte[BulkLength];
        RandomNumberGenerator.Fill(payload);
        await client.WriteAsync(payload);
        byte[] echoed = await ReadExact(client, payload.Length);
        CollectionAssert.AreEqual(payload, echoed);
        await server;
    }

    private static async Task<byte[]> ReadExact(Stream stream, int count)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset));
            Assert.AreNotEqual(0, read);
            offset += read;
        }

        return buffer;
    }

    [TestMethod]
    public async Task SchannelClientResumesTls12BySessionId()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("macOS Network.framework does not abbreviate TLS 1.2 session-id resumption.");
        }

        using X509Certificate2 certificate = Issue("rsa");
        using TcpListener listener = Listen();
        int full = await ExchangeAsync(listener, certificate);
        int resumed = await ExchangeAsync(listener, certificate);
        Assert.IsTrue(full > 600, "A full handshake wrote " + full + " bytes.");
        Assert.IsTrue(resumed < 500, "A resumed handshake wrote " + resumed + " bytes.");
    }

    private static async Task<int> ExchangeAsync(TcpListener listener, X509Certificate2 certificate)
    {
        Task<int> accepted = AcceptAsync(listener, certificate);
        using var tcp = new TcpClient();
        tcp.NoDelay = true;
        tcp.Connect((IPEndPoint)listener.LocalEndpoint);
        using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsClientAsync(ClientOptions(SslProtocols.Tls12, SslApplicationProtocol.Http11));
        await ssl.WriteAsync(new byte[] { 1, 2, 3, 4 });
        return await accepted;
    }

    private static async Task<int> AcceptAsync(TcpListener listener, X509Certificate2 certificate)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync();
        client.NoDelay = true;
        var counted = new CountingStream(client.GetStream());
        await using var tls = new TlsStream(counted, leaveInnerStreamOpen: true, new TlsStreamOptions { AllowManagedStackUnderFips = true });
        await tls.AuthenticateAsServerAsync(ServerOptions(certificate, SslProtocols.Tls12, SslApplicationProtocol.Http11));
        var buffer = new byte[4];
        int read = await tls.ReadAsync(buffer);
        Assert.AreEqual(4, read);
        Assert.AreEqual(SslProtocols.Tls12, tls.SslProtocol);
        return counted.Written;
    }

    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;

        internal CountingStream(Stream inner) => _inner = inner;

        internal int Written { get; private set; }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            Written += count;
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Written += buffer.Length;
            _inner.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Written += buffer.Length;
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static TcpClient Connect(TcpListener listener)
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        client.NoDelay = true;
        return client;
    }

    private static TlsStreamOptions StreamOptions(ushort? cipher, bool suppressExtendedMasterSecret) => new()
    {
        CipherSuites = cipher is ushort selected ? [selected] : null,
        SuppressExtendedMasterSecret = suppressExtendedMasterSecret,
    };

    private static SslClientAuthenticationOptions ClientOptions(SslProtocols protocols, SslApplicationProtocol protocol) => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = protocols,
        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        ApplicationProtocols = [protocol],
    };

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate, SslProtocols protocols, SslApplicationProtocol protocol) => new()
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = protocols,
        ApplicationProtocols = [protocol],
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
    };

    private static byte[] ServerHelloRecord(ushort cipher, byte[]? sentinel)
    {
        var random = new byte[32];
        sentinel?.CopyTo(random, 24);
        var handshake = new byte[42];
        handshake[0] = 2;
        handshake[3] = 38;
        handshake[4] = 3;
        handshake[5] = 3;
        random.CopyTo(handshake, 6);
        handshake[39] = (byte)(cipher >> 8);
        handshake[40] = (byte)cipher;
        var record = new byte[5 + handshake.Length];
        record[0] = 22;
        record[1] = 3;
        record[2] = 3;
        record[4] = (byte)handshake.Length;
        handshake.CopyTo(record, 5);
        return record;
    }

    private static bool IsTls12Aead(ushort cipher) => cipher is 0xC02B or 0xC02F or 0xC02C or 0xC030 or 0xCCA9 or 0xCCA8;

    private static byte[] EstablishTls12Session(X509Certificate2 certificate, bool serverSuppressEms)
    {
        byte[] script = new byte[512];
        script.AsSpan().Fill(0x5A);
        var output = new TlsOutput();
        using var client = new TlsEngine(TlsRole.Client, entropy: new FixedEntropy((byte[])script.Clone()), serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        using var server = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12, SuppressExtendedMasterSecret = serverSuppressEms };
        client.Advance([], out _, output);
        server.Advance(output.Bytes, out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        byte[] serverFlight = output.Bytes.ToArray();
        Assert.IsTrue(serverFlight.Length > 76 && serverFlight[43] == 32, "the full handshake has to issue a 32-byte session id");
        serverFlight.AsSpan(44, 32).CopyTo(script.AsSpan(32));
        client.Advance(serverFlight, out int consumed, output);
        client.Resume(true, output);
        client.Advance(serverFlight.AsSpan(consumed), out _, output);
        server.Advance(output.Bytes, out _, output);
        client.Advance(output.Bytes, out _, output);
        Assert.AreEqual(TlsEngineState.Connected, server.State);
        Assert.AreEqual(TlsEngineState.Connected, client.State);
        Assert.AreEqual(0, server.LastLocalAlert);
        return script;
    }

    private static X509Certificate2 Issue(string kind)
    {
        AsymmetricAlgorithm key = kind switch
        {
            "p384" => ECDsa.Create(ECCurve.NamedCurves.nistP384),
            "rsa" => RSA.Create(2048),
            _ => ECDsa.Create(ECCurve.NamedCurves.nistP256),
        };
        using (key)
        {
            CertificateRequest request = key switch
            {
                ECDsa ecdsa => new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256),
                RSA rsa => new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                _ => throw new InvalidOperationException("Unsupported test key."),
            };
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
            using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        }
    }

    private static readonly byte[] SentinelTls12 = [0x44, 0x4F, 0x57, 0x4E, 0x47, 0x52, 0x44, 0x01];

    private static readonly byte[] SentinelTls11 = [0x44, 0x4F, 0x57, 0x4E, 0x47, 0x52, 0x44, 0x00];
}
