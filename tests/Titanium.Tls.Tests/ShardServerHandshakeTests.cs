using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class ShardServerHandshakeTests
{
    [TestMethod]
    public void HandshakeExposesNegotiatedValuesAndWritesTheKeyLog()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        var keyLog = new RecordingKeyLog();
        var streamOptions = new TlsStreamOptions { KeyLog = keyLog };
        using var server = new TlsServerHandshake(streamOptions,
            ServerOptions(certificate, SslProtocols.Tls13, SslApplicationProtocol.Http11));
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        client.ApplicationProtocols = ["http/1.1"];

        Exchange(client, server);

        Assert.IsTrue(server.IsCompleted, "the handshake must complete");
        Assert.IsFalse(server.IsFailed);
        Assert.AreEqual(SslProtocols.Tls13, server.NegotiatedProtocol);
        Assert.AreEqual(TlsCipherSuite.TLS_AES_128_GCM_SHA256, server.NegotiatedCipherSuite);
        Assert.AreEqual("http/1.1", Encoding.ASCII.GetString(server.NegotiatedApplicationProtocol.Protocol.Span));
        Assert.IsFalse(server.AcceptedResumption);
        Assert.AreEqual((byte)0, server.LastAlert, "a completed handshake has no local alert");
        Assert.IsTrue(keyLog.Lines.Count > 0, "the configured key log sink must receive the traffic secrets");
    }

    [TestMethod]
    public void HandshakeWithoutAlpnReportsTheDefaultProtocol()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        using var server = new TlsServerHandshake(new TlsStreamOptions(),
            ServerOptions(certificate, SslProtocols.Tls13, alpn: null));
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");

        Exchange(client, server);

        Assert.IsTrue(server.IsCompleted);
        Assert.AreEqual(default(SslApplicationProtocol), server.NegotiatedApplicationProtocol);
    }

    [TestMethod]
    public void EmptyApplicationProtocolListIsTreatedAsNoAlpn()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        SslServerAuthenticationOptions options = ServerOptions(certificate, SslProtocols.Tls13, alpn: null);
        options.ApplicationProtocols = new List<SslApplicationProtocol>();
        using var server = new TlsServerHandshake(new TlsStreamOptions(), options);
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");

        Exchange(client, server);

        Assert.IsTrue(server.IsCompleted);
        Assert.AreEqual(default(SslApplicationProtocol), server.NegotiatedApplicationProtocol);
    }

    [TestMethod]
    public void ProtocolSelectionRejectsLegacyOnlyConfigurations()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        using var none = new TlsServerHandshake(new TlsStreamOptions(),
            ServerOptions(certificate, SslProtocols.None, alpn: null));
        Assert.IsFalse(none.IsCompleted);
#pragma warning disable SYSLIB0039 // Legacy protocols are the rejected input under test.
        Assert.ThrowsExactly<TlsVersionNotSupportedException>(() =>
            new TlsServerHandshake(new TlsStreamOptions(),
                ServerOptions(certificate, SslProtocols.Tls11, alpn: null)));
        Assert.ThrowsExactly<TlsVersionNotSupportedException>(() =>
            new TlsServerHandshake(new TlsStreamOptions(),
                ServerOptions(certificate, SslProtocols.Tls12 | SslProtocols.Tls, alpn: null)));
#pragma warning restore SYSLIB0039
    }

    [TestMethod]
    public void PeerAlertIsReportedAsTheLastAlert()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        using var server = new TlsServerHandshake(new TlsStreamOptions(),
            ServerOptions(certificate, SslProtocols.Tls13, alpn: null));
        byte[] alert = [21, 3, 3, 0, 2, 2, 40];

        int consumed = server.Advance(alert);

        Assert.AreEqual(alert.Length, consumed);
        Assert.IsTrue(server.IsFailed);
        Assert.AreEqual((byte)40, server.LastAlert);
        Assert.AreEqual(0, server.Output.Length);
    }

    [TestMethod]
    public void TamperedClientFlightWritesTheDeferredEncryptedAlert()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        using var server = new TlsServerHandshake(new TlsStreamOptions(),
            ServerOptions(certificate, SslProtocols.Tls13, alpn: null));
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var clientOutput = new TlsOutput();
        client.Advance(ReadOnlySpan<byte>.Empty, out _, clientOutput);
        server.Advance(clientOutput.Bytes.ToArray());
        Assert.IsTrue(server.Output.Length > 0, "the server must send its flight");
        client.Advance(server.Output.ToArray(), out _, clientOutput);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, clientOutput);
        }

        byte[] finished = clientOutput.Bytes.ToArray();
        Assert.IsTrue(finished.Length > 0, "the client must send its Finished flight");
        finished[^1] ^= 0xFF;

        server.Advance(finished);

        Assert.IsTrue(server.IsFailed);
        Assert.IsTrue(server.Output.Length > 0, "the sealed alert must be emitted by the deferred alert path");
        Assert.AreNotEqual((byte)0, server.LastAlert);
    }

    [TestMethod]
    public void ClientCertificateCallbackCompletesTheHandshake()
    {
        using X509Certificate2 serverCertificate = ServerHandshakeTests.Certificate();
        using X509Certificate2 clientCertificate = ClientCertificate();
        SslServerAuthenticationOptions options =
            ServerOptions(serverCertificate, SslProtocols.Tls13, SslApplicationProtocol.Http11);
        options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        using var tickets = new MemoryTicketProtector();
        using var cache = new MemoryTlsSessionCache();
        var streamOptions = new TlsStreamOptions { RequestClientCertificate = true, Tickets = tickets };
        using var server = new TlsServerHandshake(streamOptions, options);
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache)
        {
            LocalCertificate = clientCertificate,
        };
        client.ApplicationProtocols = ["http/1.1"];

        Exchange(client, server);

        Assert.IsTrue(server.IsCompleted, "the client certificate event must resume the handshake");
        Assert.IsFalse(server.IsFailed);
    }

    [TestMethod]
    public void HandshakeWithCertificateContextCompletes()
    {
        using X509Certificate2 certificate = ServerHandshakeTests.Certificate();
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null),
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            EnabledSslProtocols = SslProtocols.Tls13,
        };
        using var server = new TlsServerHandshake(new TlsStreamOptions(), options);
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");

        Exchange(client, server);

        Assert.IsTrue(server.IsCompleted);
        Assert.IsFalse(server.IsFailed);
    }

    private static void Exchange(TlsEngine client, TlsServerHandshake server)
    {
        var clientOutput = new TlsOutput();
        client.Advance(ReadOnlySpan<byte>.Empty, out _, clientOutput);
        for (int round = 0; round < 8 && !(server.IsCompleted && client.State == TlsEngineState.Connected); round++)
        {
            if (clientOutput.Bytes.Length > 0)
            {
                server.Advance(clientOutput.Bytes.ToArray());
            }

            if (server.IsFailed || server.Output.Length == 0)
            {
                break;
            }

            client.Advance(server.Output.ToArray(), out _, clientOutput);
            if (client.State == TlsEngineState.WaitCertificateDecision)
            {
                client.Resume(true, clientOutput);
            }
        }
    }

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate,
        SslProtocols protocols, SslApplicationProtocol? alpn)
    {
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            EnabledSslProtocols = protocols,
        };
        if (alpn is { } protocol)
        {
            options.ApplicationProtocols = [protocol];
        }

        return options;
    }

    private static X509Certificate2 ClientCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=client", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class RecordingKeyLog : ITlsKeyLogSink
    {
        internal List<string> Lines { get; } = [];

        public void Write(string line) => Lines.Add(line);
    }
}
