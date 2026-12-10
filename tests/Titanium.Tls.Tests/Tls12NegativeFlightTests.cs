using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// Malformed TLS 1.2 flights and cipher-suite policies. The happy-path suites never take these
/// decode and unexpected-message branches.
/// </summary>
[TestClass]
public sealed class Tls12NegativeFlightTests
{
    [TestMethod]
    public void ClientClosesOnMalformedServerFlights()
    {
        Rejects(ServerHello(0xC02B, 0x0301, sessionId: null, random: null, extensions: null));
        Rejects(ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: Extension(0x002B, [0x03])));
        Rejects(ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: Extension(0x002B, [0x03, 0x04])));
        Rejects(ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: Extension(23, [0x00])));
        Rejects(ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: Extension(0xFF01, [0x01, 0x00])));
        Rejects(ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: Extension(11, [0x00])));
        Rejects(ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: Extension(51, [0x00, 0x1D])));
        Rejects(Handshake(20, []));
        Rejects(Handshake(11, []));
        Rejects(Handshake(14, []));
        Rejects(AlertRecord(47));

        byte[] hello = ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: null);
        RejectsAfter(hello, Handshake(11, [0x00, 0x00, 0x00]));
        RejectsAfter(hello, Handshake(11, [0x00, 0x00]));
        RejectsAfter(hello, Handshake(11, [0x00, 0x03, 0x00, 0x00, 0x00]));
        RejectsAfter(hello, Handshake(12, [0x01, 0x02]));
        RejectsAfter(hello, Handshake(12, [0x02]));
        RejectsAfter(hello, Handshake(22, [0x01, 0x00]));
        RejectsAfter(hello, Handshake(4, [0x00]));
        RejectsAfter(hello, Handshake(13, []));
        RejectsAfter(hello, Handshake(20, [0x00]));
        RejectsAfter(hello, Handshake(0, []));
        RejectsAfter(hello, Handshake(15, [0x04, 0x03, 0x00, 0x00]));
        RejectsAfter(hello, ApplicationData([1, 2, 3, 4]));
        RejectsAfterCertificate(acceptCertificate: false, follow: null);
        RejectsAfterCertificate(acceptCertificate: true, follow: Handshake(12, [0x02]));
        RejectsAfterCertificate(acceptCertificate: true, follow: KeyExchange(curveType: 3, namedCurve: 0x001D, point: [0x00], signature: [0x00]));
        RejectsAfterCertificate(acceptCertificate: true, follow: KeyExchange(curveType: 3, namedCurve: 0x0017, point: new byte[65], signature: new byte[32]));
    }

    [TestMethod]
    public void ClientClosesOnMalformedTls13ServerFlights()
    {
        byte[] versions = Extension(43, [0x03, 0x04]);
        Rejects13(session => ServerHello(0x1301, 0x0301, session, random: null, extensions: versions));
        Rejects13(session => ServerHello(0x1301, 0x0303, [], random: null, extensions: versions));
        Rejects13(session => ServerHello(0x00FF, 0x0303, session, random: null, extensions: versions));
        Rejects13(session => ServerHello(0x1301, 0x0303, session, random: null, extensions: versions));
        Rejects13(session => ServerHello(0x1301, 0x0303, session, random: null, extensions: Concat(versions, Extension(51, [0x00, 0x1D, 0x01, 0x00]))));
        Rejects13(session => ServerHello(0x1301, 0x0303, session, random: null, extensions: Concat(versions, Extension(42, []))));
        Rejects13(session => ServerHello(0x1301, 0x0303, session, HelloRetryRandom, extensions: versions));
        Rejects13(session => ServerHello(0x1301, 0x0303, session, HelloRetryRandom, extensions: Concat(versions, Extension(51, [0x00, 0x1D]))));

        using var retrying = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var retryOutput = new TlsOutput();
        retrying.Advance([], out _, retryOutput);
        byte[] sessionId = SessionId(retryOutput.Bytes);
        byte[] retry = ServerHello(0x1301, 0x0303, sessionId, HelloRetryRandom, extensions: Concat(versions, Extension(44, [9, 9, 9])));
        retryOutput.Clear();
        retrying.Advance(retry, out _, retryOutput);
        Assert.AreEqual(TlsEngineState.WaitServerHelloOrHrr, retrying.State, "the first HelloRetryRequest was rejected");
        Assert.IsTrue(retryOutput.Bytes.Length > 0, "the retry did not produce a second ClientHello");
        try
        {
            retrying.Advance(retry, out _, retryOutput);
        }
        catch (Exception ex) when (ex is TlsAlertException or TlsVersionNotSupportedException or TlsUnsupportedCipherException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, retrying.State, "a second HelloRetryRequest was accepted");
    }

    [TestMethod]
    public void ServerClosesOnMalformedClientFlights()
    {
        using X509Certificate2 certificate = Issue();
        byte[] hello = ClientHello();
        RejectsServer(null, Handshake(11, [0x00, 0x00, 0x00]), certificate);
        RejectsServer(hello, Handshake(16, [0x01]), certificate);
        RejectsServer(hello, Handshake(20, [0x11, 0x22]), certificate);
        RejectsServer(hello, Handshake(15, [0x04, 0x03, 0x00, 0x00]), certificate);
        RejectsServer(hello, Handshake(11, [0x00, 0x00, 0x00]), certificate);
        RejectsServer(hello, AlertRecord(0), certificate);
        RejectsServer(Handshake(1, [0x03, 0x03]), Handshake(16, []), certificate);
        RejectsServer(ClientHello(), Handshake(16, []), certificate, cipherSuites: [0xC013]);
        byte[] groups = ClientHello();
        int at = groups.AsSpan().IndexOf(new byte[] { 0x00, 0x06, 0x00, 0x1D, 0x00, 0x17, 0x00, 0x18 });
        Assert.IsTrue(at > 0, "the TLS 1.2 hello did not advertise the expected groups");
        groups[at + 3] = 0x19;
        groups[at + 5] = 0x19;
        groups[at + 7] = 0x19;
        RejectsServer(groups, Handshake(16, []), certificate);
    }

#pragma warning disable CA1416
    [TestMethod]
    public void CipherPolicyWithoutAes128IsRejectedBeforeTheHandshake()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Cipher suite policy is a Linux API.");
            return;
        }

        using var inner = new MemoryStream();
        using var stream = new TlsStream(inner);
        var policy = new CipherSuitesPolicy([TlsCipherSuite.TLS_AES_256_GCM_SHA384]);
        AuthenticationException error = Assert.ThrowsException<AuthenticationException>(() => stream.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            CipherSuitesPolicy = policy,
        }));
        StringAssert.Contains(error.Message, "TLS_AES_128_GCM_SHA256");

        using var tls12 = new MemoryStream();
        using var legacy = new TlsStream(tls12);
        var tls12Policy = new CipherSuitesPolicy([TlsCipherSuite.TLS_AES_128_GCM_SHA256]);
        AuthenticationException legacyError = Assert.ThrowsException<AuthenticationException>(() => legacy.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12,
            CipherSuitesPolicy = tls12Policy,
        }));
        StringAssert.Contains(legacyError.Message, "TLS 1.2");
    }

    [TestMethod]
    public void CipherPolicyThatAllowsAes128CompletesWithAlpn()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Cipher suite policy is a Linux API.");
            return;
        }

        using X509Certificate2 certificate = Issue();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(() =>
        {
            using TcpClient accepted = listener.AcceptTcpClient();
            using var stream = new TlsStream(accepted.GetStream());
            stream.AuthenticateAsServer(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                CipherSuitesPolicy = new CipherSuitesPolicy([TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256]),
            });
            Assert.AreEqual(SslApplicationProtocol.Http2, stream.NegotiatedApplicationProtocol);
        });

        using TcpClient clientTcp = new();
        clientTcp.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var client = new TlsStream(clientTcp.GetStream());
        client.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            ApplicationProtocols = [SslApplicationProtocol.Http2],
            CipherSuitesPolicy = new CipherSuitesPolicy([
                TlsCipherSuite.TLS_AES_128_GCM_SHA256,
                TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
                TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            ]),
        });
        Assert.AreEqual(SslApplicationProtocol.Http2, client.NegotiatedApplicationProtocol);
        server.GetAwaiter().GetResult();
        listener.Stop();
    }
#pragma warning restore CA1416

    [TestMethod]
    public async Task RejectedCertificatesTakeTheSyncAndAsyncAlertPaths()
    {
        using X509Certificate2 certificate = Issue();
        await Assert.ThrowsExceptionAsync<AuthenticationException>(() => RejectedClientAsync(certificate, async: false));
        await Assert.ThrowsExceptionAsync<AuthenticationException>(() => RejectedClientAsync(certificate, async: true));
        await Assert.ThrowsExceptionAsync<AuthenticationException>(() => RejectedServerAsync(certificate, async: false));
        await Assert.ThrowsExceptionAsync<AuthenticationException>(() => RejectedServerAsync(certificate, async: true));
        await AcceptedMutualAsync(certificate);
    }

    private static async Task AcceptedMutualAsync(X509Certificate2 certificate)
    {
        using X509Certificate2 clientCertificate = Issue();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(() =>
        {
            using TcpClient accepted = listener.AcceptTcpClient();
            using var stream = new TlsStream(accepted.GetStream());
            stream.AuthenticateAsServer(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            });
            Assert.IsNotNull(stream.RemoteCertificate);
            stream.Write(new byte[] { 7 }, 0, 1);
            Assert.ThrowsException<NotSupportedException>(() => _ = stream.Length);
        });
        using TcpClient clientTcp = new();
        clientTcp.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var client = new TlsStream(clientTcp.GetStream());
        await client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            ClientCertificates = [clientCertificate],
        });
        byte[] got = new byte[1];
        int read = await client.ReadAsync(got);
        Assert.AreEqual(1, read);
        Assert.AreEqual(7, got[0]);
        await server;
        listener.Stop();
    }

    private static async Task RejectedClientAsync(X509Certificate2 certificate, bool async)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(() =>
        {
            using TcpClient accepted = listener.AcceptTcpClient();
            using var stream = new TlsStream(accepted.GetStream());
            try
            {
                stream.AuthenticateAsServer(new SslServerAuthenticationOptions { ServerCertificate = certificate });
            }
            catch (IOException)
            {
            }
            catch (AuthenticationException)
            {
            }
        });
        using TcpClient clientTcp = new();
        clientTcp.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var client = new TlsStream(clientTcp.GetStream());
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            RemoteCertificateValidationCallback = static (_, _, _, _) => false,
        };
        if (async)
        {
            await client.AuthenticateAsClientAsync(options);
        }
        else
        {
            client.AuthenticateAsClient(options);
        }

        await server;
        listener.Stop();
    }

    private static async Task RejectedServerAsync(X509Certificate2 certificate, bool async)
    {
        using X509Certificate2 clientCertificate = Issue();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = listener.AcceptTcpClient();
            using var stream = new TlsStream(accepted.GetStream());
            var options = new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = static (_, _, _, _) => false,
            };
            if (async)
            {
                await stream.AuthenticateAsServerAsync(options);
            }
            else
            {
                stream.AuthenticateAsServer(options);
            }
        });
        using TcpClient clientTcp = new();
        clientTcp.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var client = new TlsStream(clientTcp.GetStream());
        var clientOptions = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            ClientCertificates = [clientCertificate],
        };
        try
        {
            if (async)
            {
                await client.AuthenticateAsClientAsync(clientOptions);
            }
            else
            {
                client.AuthenticateAsClient(clientOptions);
            }
        }
        catch (IOException)
        {
        }
        catch (AuthenticationException)
        {
        }

        await server;
        listener.Stop();
    }

    private static void Rejects(byte[] record)
    {
        using TlsEngine client = NewClient();
        var output = new TlsOutput();
        try
        {
            client.Advance(record, out _, output);
        }
        catch (Exception ex) when (ex is TlsAlertException or TlsVersionNotSupportedException or TlsUnsupportedCipherException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, client.State, "flight was accepted");
    }

    private static void Rejects13(Func<byte[], byte[]> flight)
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] session = SessionId(output.Bytes);
        output.Clear();
        try
        {
            client.Advance(flight(session), out _, output);
        }
        catch (Exception ex) when (ex is TlsAlertException or TlsVersionNotSupportedException or TlsUnsupportedCipherException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, client.State, "flight was accepted");
    }

    private static void RejectsAfterCertificate(bool acceptCertificate, byte[]? follow)
    {
        using TlsEngine client = NewClient();
        using X509Certificate2 certificate = Issue();
        var output = new TlsOutput();
        byte[] hello = ServerHello(0xC02B, 0x0303, sessionId: null, random: null, extensions: null);
        client.Advance(hello, out _, output);
        Assert.AreEqual(TlsEngineState.WaitTls12Certificate, client.State);
        client.Advance(Certificate(certificate), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State);
        client.Resume(acceptCertificate, output);
        if (!acceptCertificate)
        {
            Assert.AreEqual(TlsEngineState.Closed, client.State);
            return;
        }

        Assert.AreEqual(TlsEngineState.WaitTls12ServerKeyExchange, client.State);
        try
        {
            client.Advance(follow!, out _, output);
        }
        catch (Exception ex) when (ex is TlsAlertException or AuthenticationException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, client.State, "the key exchange was accepted");
    }

    private static void RejectsAfter(byte[] first, byte[] second)
    {
        using TlsEngine client = NewClient();
        var output = new TlsOutput();
        client.Advance(first, out _, output);
        Assert.AreNotEqual(TlsEngineState.Closed, client.State, "the server hello itself closed the client");
        try
        {
            client.Advance(second, out _, output);
        }
        catch (TlsAlertException)
        {
        }
        catch (AuthenticationException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, client.State, "the follow-up flight was accepted");
    }

    private static void RejectsServer(byte[]? hello, byte[] follow, X509Certificate2 certificate, ushort[]? cipherSuites = null)
    {
        using var server = new TlsEngine(TlsRole.Server) { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        byte[] clientHello = hello ?? ClientHello();
        try
        {
            server.Advance(clientHello, out _, output);
            if (server.State == TlsEngineState.WaitClientHelloDecision)
            {
                server.Resume(_ => new TlsServerSelection { Certificate = certificate, CipherSuites = cipherSuites }, output);
            }

            if (server.State != TlsEngineState.Closed)
            {
                server.Advance(follow, out _, output);
            }
        }
        catch (TlsAlertException)
        {
        }
        catch (AuthenticationException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    private static TlsEngine NewClient()
    {
        var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        return client;
    }

    private static byte[] ClientHello()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        return output.Bytes.ToArray();
    }

    private static readonly byte[] HelloRetryRandom =
    [
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    ];

    private static byte[] ServerHello(ushort cipher, ushort version, byte[]? sessionId, byte[]? random, byte[]? extensions)
    {
        sessionId ??= [];
        random ??= new byte[32];
        int extensionBytes = extensions?.Length ?? 0;
        int body = 2 + 32 + 1 + sessionId.Length + 2 + 1 + (extensionBytes == 0 ? 0 : 2 + extensionBytes);
        var handshake = new byte[4 + body];
        handshake[0] = 2;
        handshake[1] = (byte)(body >> 16);
        handshake[2] = (byte)(body >> 8);
        handshake[3] = (byte)body;
        handshake[4] = (byte)(version >> 8);
        handshake[5] = (byte)version;
        random.CopyTo(handshake.AsSpan(6, 32));
        handshake[38] = (byte)sessionId.Length;
        sessionId.CopyTo(handshake.AsSpan(39));
        int cipherAt = 39 + sessionId.Length;
        handshake[cipherAt] = (byte)(cipher >> 8);
        handshake[cipherAt + 1] = (byte)cipher;
        if (extensionBytes > 0)
        {
            int extensionAt = cipherAt + 3;
            handshake[extensionAt] = (byte)(extensionBytes >> 8);
            handshake[extensionAt + 1] = (byte)extensionBytes;
            extensions!.CopyTo(handshake.AsSpan(extensionAt + 2));
        }

        return Record(22, handshake);
    }

    private static byte[] SessionId(ReadOnlySpan<byte> clientHello)
    {
        // Content header, handshake header, version, and random sit in front of the session id.
        int length = clientHello[43];
        return clientHello.Slice(44, length).ToArray();
    }

    private static byte[] Certificate(X509Certificate2 certificate)
    {
        byte[] der = certificate.RawData;
        int list = 3 + der.Length;
        var body = new byte[3 + list];
        body[0] = (byte)(list >> 16);
        body[1] = (byte)(list >> 8);
        body[2] = (byte)list;
        body[3] = (byte)(der.Length >> 16);
        body[4] = (byte)(der.Length >> 8);
        body[5] = (byte)der.Length;
        der.CopyTo(body, 6);
        return Handshake(11, body);
    }

    private static byte[] KeyExchange(byte curveType, ushort namedCurve, byte[] point, byte[] signature)
    {
        var body = new byte[1 + 2 + 1 + point.Length + 2 + 2 + signature.Length];
        body[0] = curveType;
        body[1] = (byte)(namedCurve >> 8);
        body[2] = (byte)namedCurve;
        body[3] = (byte)point.Length;
        point.CopyTo(body, 4);
        int at = 4 + point.Length;
        body[at] = 0x04;
        body[at + 1] = 0x03;
        body[at + 2] = (byte)(signature.Length >> 8);
        body[at + 3] = (byte)signature.Length;
        signature.CopyTo(body, at + 4);
        return Handshake(12, body);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts)
        {
            length += part.Length;
        }

        var bytes = new byte[length];
        int at = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(bytes, at);
            at += part.Length;
        }

        return bytes;
    }

    private static byte[] Extension(ushort type, byte[] data)
    {
        var bytes = new byte[4 + data.Length];
        bytes[0] = (byte)(type >> 8);
        bytes[1] = (byte)type;
        bytes[2] = (byte)(data.Length >> 8);
        bytes[3] = (byte)data.Length;
        data.CopyTo(bytes, 4);
        return bytes;
    }

    private static byte[] Handshake(byte type, byte[] body)
    {
        var handshake = new byte[4 + body.Length];
        handshake[0] = type;
        handshake[2] = (byte)(body.Length >> 8);
        handshake[3] = (byte)body.Length;
        body.CopyTo(handshake, 4);
        return Record(22, handshake);
    }

    private static byte[] AlertRecord(byte description)
    {
        return Record(21, [2, description]);
    }

    private static byte[] ApplicationData(byte[] payload) => Record(23, payload);

    private static byte[] Record(byte contentType, byte[] fragment)
    {
        var record = new byte[5 + fragment.Length];
        record[0] = contentType;
        record[1] = 3;
        record[2] = 3;
        record[3] = (byte)(fragment.Length >> 8);
        record[4] = (byte)fragment.Length;
        fragment.CopyTo(record, 5);
        return record;
    }

    private static X509Certificate2 Issue()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
