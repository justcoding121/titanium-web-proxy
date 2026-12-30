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
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class ServerHandshakeTests
{
    private static readonly byte[] HelloRetryRequestRandom =
    [
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    ];

    private static bool IsHelloRetryRequest(TlsOutput output) =>
        output.Bytes.Length >= 43 && output.Bytes.Slice(11, 32).SequenceEqual(HelloRetryRequestRandom);

    [TestMethod]
    public void ClientAndServerFinishTheHandshake()
    {
        using var pair = HandshakePair.Run();
        Assert.AreEqual(TlsEngineState.Connected, pair.Client.State);
        Assert.AreEqual(TlsEngineState.Connected, pair.Server.State);
    }

    [TestMethod]
    public void RejectedHelloIsHandshakeFailure()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(false, output);
        Assert.AreEqual(40, output.Bytes[6]);
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    [TestMethod]
    public async Task CallbackExceptionIsInternalError()
    {
        using var client = new TlsEngine(TlsRole.Client);
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        await Task.Yield();
        server.Resume(static _ => throw new InvalidOperationException("selection failed"), output);
        Assert.AreEqual(80, output.Bytes[6]);
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    [TestMethod]
    public void ServerNameIsVisibleToTheCallback()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        string? seen = null;
        using X509Certificate2 certificate = Certificate();
        server.Resume(info =>
        {
            seen = info.ServerName;
            return new TlsServerSelection { Certificate = certificate };
        }, output);
        Assert.AreEqual("localhost", seen);
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
    }

    [TestMethod]
    public void ZeroLengthRecordWhileWaitingForFinishedCloses()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        using X509Certificate2 certificate = Certificate();
        server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
        var alert = new TlsOutput();
        byte[] empty = [23, 3, 3, 0, 0];
        server.Advance(empty, out _, alert);
        output = alert;
        Assert.AreEqual(TlsEngineState.Closed, server.State);
        Assert.IsTrue(output.Bytes.Length > 0, "a zero-length record must produce an alert");
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ZeroLengthRecordOnTheSocketWritesAnAlert()
    {
        using X509Certificate2 certificate = Certificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<Exception?> serverTask = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var stream = new TlsStream(accepted.GetStream());
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls13,
                });
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        });

        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var flight = new TlsOutput();
        client.Advance([], out _, flight);
        using var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, port);
        NetworkStream raw = tcp.GetStream();
        raw.ReadTimeout = 500;
        raw.Write(flight.Bytes);
        var buffer = new byte[8192];
        int received = 0;
        while (true)
        {
            try
            {
                int n = raw.Read(buffer, 0, buffer.Length);
                if (n <= 0)
                {
                    break;
                }

                received += n;
            }
            catch (IOException)
            {
                break;
            }
        }

        Assert.IsTrue(received > 0, "the server must answer the ClientHello");
        raw.Write(new byte[] { 23, 3, 3, 0, 0 });
        raw.ReadTimeout = 2000;
        int alertBytes;
        try
        {
            alertBytes = raw.Read(buffer, 0, buffer.Length);
        }
        catch (IOException error)
        {
            Exception? pending = serverTask.IsCompleted ? await serverTask : null;
            Assert.Fail($"no alert arrived ({pending?.GetType().Name}: {pending?.Message}): {error.Message}");
            return;
        }

        Assert.IsTrue(alertBytes > 0);
        Exception? serverError = await serverTask;
        Assert.IsInstanceOfType<TlsAlertException>(serverError);
    }

    [TestMethod]
    public void SelectSharedGroup_KeepsPreferenceOrderWhenNoNistCurveIsFirst()
    {
        Assert.IsNull(TlsEngine.SelectSharedGroup([]));
        Assert.AreEqual(0, TlsEngine.SelectSharedGroup([NamedGroup.X25519, NamedGroup.Secp256r1]));
        Assert.AreEqual(0, TlsEngine.SelectSharedGroup([NamedGroup.X25519]));
        Assert.AreEqual(0, TlsEngine.SelectSharedGroup(
            [NamedGroup.X25519MlKem768, NamedGroup.X25519, NamedGroup.Secp256r1]));
    }

    [TestMethod]
    public void SelectSharedGroup_PrefersX25519OverNistBecauseNistGoesThroughCng()
    {
        // P-256 first, X25519 later: a CNG key import plus a CNG agreement per handshake is replaced by
        // a managed agreement for the same classical security.
        Assert.AreEqual(1, TlsEngine.SelectSharedGroup([NamedGroup.Secp256r1, NamedGroup.X25519]));
        Assert.AreEqual(1, TlsEngine.SelectSharedGroup([NamedGroup.Secp384r1, NamedGroup.X25519]));
        Assert.AreEqual(2, TlsEngine.SelectSharedGroup(
            [NamedGroup.Secp256r1, NamedGroup.Secp384r1, NamedGroup.X25519]));
    }

    [TestMethod]
    public void SelectSharedGroup_KeepsANistCurveWhenNoX25519WasShared()
    {
        Assert.AreEqual(0, TlsEngine.SelectSharedGroup([NamedGroup.Secp256r1]));
        Assert.AreEqual(0, TlsEngine.SelectSharedGroup([NamedGroup.Secp384r1, NamedGroup.Secp256r1]));
    }

    [TestMethod]
    public void SelectSharedGroup_KeepsAPostQuantumHybridAheadOfX25519()
    {
        // The hybrid's security argument is not the X25519 half, so it is never displaced.
        Assert.AreEqual(0, TlsEngine.SelectSharedGroup(
            [NamedGroup.X25519MlKem768, NamedGroup.Secp256r1, NamedGroup.X25519]));
    }

    [TestMethod]
    public void ServerPreferringNistStillFinishesWithTheClientsX25519Share()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        client.FingerprintProfile = new ChromeFingerprintProfile(new SystemEntropy(), TlsFingerprintFidelity.Full);
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);

        // A server that would prefer the CNG-backed P-256 must still use the X25519 share this client
        // sent instead of spending a HelloRetryRequest asking for a group it does not need.
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            Groups = [NamedGroup.Secp256r1, NamedGroup.X25519],
        }, output);

        Assert.AreEqual(NamedGroup.X25519, server.NegotiatedGroup);
        Assert.IsFalse(IsHelloRetryRequest(output), "A HelloRetryRequest was sent for a group the client already shared.");
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
    }

    [TestMethod]
    public void ServerHelloRandomStartingWithCfIsNotMistakenForHelloRetryRequest()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        client.FingerprintProfile = new ChromeFingerprintProfile(new SystemEntropy(), TlsFingerprintFidelity.Full);
        byte[] script = new byte[64];
        script.AsSpan(0, 32).Fill(0x42);
        script[32] = 0xCF;
        script.AsSpan(33, 31).Fill(0x5A);
        using var server = new TlsEngine(TlsRole.Server, entropy: new FixedEntropy(script));
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            Groups = [NamedGroup.Secp256r1, NamedGroup.X25519],
        }, output);

        Assert.AreEqual(NamedGroup.X25519, server.NegotiatedGroup);
        Assert.AreEqual(0xCF, output.Bytes[11], "the scripted ServerHello random must start with 0xCF");
        Assert.IsFalse(IsHelloRetryRequest(output), "A HelloRetryRequest was sent for a group the client already shared.");
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
    }

    [TestMethod]
    public void ServerWithOnlyNistConfiguredNegotiatesThatCurve()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            Groups = [NamedGroup.Secp256r1],
        }, output);

        // The default client shares only X25519, so P-256 needs the retry the earlier test relies on.
        Assert.IsTrue(IsHelloRetryRequest(output));
    }

    [TestMethod]
    public void HelloRetryThenFinishes()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate, Groups = [NamedGroup.Secp256r1] }, output);
        Assert.IsTrue(IsHelloRetryRequest(output));
        client.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual(TlsEngineState.WaitServerHelloOrHrr, client.State);
        server.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
        client.Advance(output.Bytes.ToArray(), out _, output);
        client.Resume(true, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual(TlsEngineState.Connected, client.State);
        Assert.AreEqual(TlsEngineState.Connected, server.State);
    }

    [TestMethod]
    public void PskIdentitiesMatchAcrossTicketAgeChangesOnly()
    {
        byte[] identity = [1, 2, 3];
        byte[] other = [1, 2, 4];
        Assert.IsTrue(TlsEngine.SamePskIdentities(PskIdentityList((identity, 100)), PskIdentityList((identity, 2_000))));
        Assert.IsFalse(TlsEngine.SamePskIdentities(PskIdentityList((identity, 100)), PskIdentityList((other, 100))));
        Assert.IsFalse(TlsEngine.SamePskIdentities(PskIdentityList((identity, 100)), PskIdentityList((identity, 100), (other, 100))));
        Assert.IsFalse(TlsEngine.SamePskIdentities([0, 5, 1], [0, 5, 1]));
        Assert.IsFalse(TlsEngine.SamePskIdentities([0, 3, 0, 5, 1, 2, 3], [0, 3, 0, 5, 1, 2, 3]));
        Assert.IsFalse(TlsEngine.SamePskIdentities([0, 7, 0, 3, 1, 2, 3], [0, 7, 0, 3, 1, 2, 3]));
    }

    private static byte[] PskIdentityList(params (byte[] Identity, uint Age)[] entries)
    {
        var list = new System.Collections.Generic.List<byte>();
        foreach ((byte[] identity, uint age) in entries)
        {
            list.Add((byte)(identity.Length >> 8));
            list.Add((byte)identity.Length);
            list.AddRange(identity);
            list.Add((byte)(age >> 24));
            list.Add((byte)(age >> 16));
            list.Add((byte)(age >> 8));
            list.Add((byte)age);
        }

        var body = new System.Collections.Generic.List<byte> { (byte)(list.Count >> 8), (byte)list.Count };
        body.AddRange(list);
        return body.ToArray();
    }

    [TestMethod]
    public void HelloRetryAcceptsTicketAgeUpdatedInTheSecondHello()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();
        using HandshakePair seed = Complete(certificate, tickets, cache, clientClock: 1_000, serverClock: 1_000);
        Assert.AreEqual(TlsEngineState.Connected, seed.Server.State);

        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = 1_001 };
        using var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = 1_001 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            Tickets = tickets,
            Groups = [NamedGroup.Secp256r1],
        }, output);
        Assert.IsTrue(IsHelloRetryRequest(output));

        // RFC 8446 section 4.1.2 allows the retry to update obfuscated_ticket_age.
        client.UnixTimeSeconds = 1_002;
        client.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreNotEqual(TlsEngineState.Closed, client.State, "client: " + Convert.ToHexString(output.Bytes.ToArray()));
        server.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreNotEqual(TlsEngineState.Closed, server.State, "server: " + Convert.ToHexString(output.Bytes.ToArray()));
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
        Assert.IsTrue(server.IsResumption, "the server did not resume the retried handshake");

        client.Advance(output.Bytes.ToArray(), out _, output);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, output);
        }

        server.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual(TlsEngineState.Connected, client.State);
        Assert.AreEqual(TlsEngineState.Connected, server.State);
    }

    [DataTestMethod]
    [DataRow((ushort)0x001D)]
    [DataRow((ushort)0x0017)]
    [DataRow((ushort)0x0018)]
    [DataRow((ushort)0x11EC)]
    public void ChromeProfileFinishesWithTheGroupTheServerNames(ushort groupId)
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        client.FingerprintProfile = new ChromeFingerprintProfile(new SystemEntropy(), TlsFingerprintFidelity.Full);
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate, Groups = [(NamedGroup)groupId] }, output);
        for (int i = 0; i < 4 && client.State != TlsEngineState.Connected; i++)
        {
            byte[] toClient = output.Bytes.ToArray();
            client.Advance(toClient, out _, output);
            Assert.AreNotEqual(TlsEngineState.Closed, client.State, groupId + " closed the client: " + Convert.ToHexString(output.Bytes.ToArray()));
            if (client.State == TlsEngineState.WaitCertificateDecision)
            {
                client.Resume(true, output);
            }

            byte[] toServer = output.Bytes.ToArray();
            if (toServer.Length > 0)
            {
                server.Advance(toServer, out _, output);
                Assert.AreNotEqual(TlsEngineState.Closed, server.State, groupId + " closed the server: " + Convert.ToHexString(output.Bytes.ToArray()));
            }
        }

        Assert.AreEqual(TlsEngineState.Connected, client.State, groupId.ToString());
    }

    // A Schannel server without X25519 answers the Chrome hello with a HelloRetryRequest for P-256
    // and its own cipher preference, TLS_AES_256_GCM_SHA384. RFC 8446 section 4.1.4 lets the
    // retry name any suite the hello offered, and section 4.4.1 hashes the first hello with that suite.
    [DataTestMethod]
    [DataRow((ushort)0x1301, TlsFingerprintFidelity.ReducedNoPostQuantum)]
    [DataRow((ushort)0x1302, TlsFingerprintFidelity.ReducedNoPostQuantum)]
    [DataRow((ushort)0x1303, TlsFingerprintFidelity.ReducedNoPostQuantum)]
    [DataRow((ushort)0x1302, TlsFingerprintFidelity.Full)]
    [DataRow((ushort)0x1303, TlsFingerprintFidelity.Full)]
    public void ChromeProfileFinishesAHelloRetryThatNamesTheServerCipher(ushort cipher, TlsFingerprintFidelity fidelity)
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        client.FingerprintProfile = new ChromeFingerprintProfile(new SystemEntropy(), fidelity);
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            Groups = [NamedGroup.Secp256r1],
            CipherSuites = [cipher],
        }, output);
        Assert.IsTrue(IsHelloRetryRequest(output));
        for (int i = 0; i < 4 && client.State != TlsEngineState.Connected; i++)
        {
            byte[] toClient = output.Bytes.ToArray();
            client.Advance(toClient, out _, output);
            Assert.AreNotEqual(TlsEngineState.Closed, client.State, cipher.ToString("x4") + " closed the client: " + Convert.ToHexString(output.Bytes.ToArray()));
            if (client.State == TlsEngineState.WaitCertificateDecision)
            {
                client.Resume(true, output);
            }

            byte[] toServer = output.Bytes.ToArray();
            if (toServer.Length > 0)
            {
                server.Advance(toServer, out _, output);
                Assert.AreNotEqual(TlsEngineState.Closed, server.State, cipher.ToString("x4") + " closed the server: " + Convert.ToHexString(output.Bytes.ToArray()));
            }
        }

        Assert.AreEqual(TlsEngineState.Connected, client.State, cipher.ToString("x4"));
        Assert.AreEqual(TlsEngineState.Connected, server.State, cipher.ToString("x4"));
    }

    [TestMethod]
    public void NoCommonCipherOrGroupFails()
    {
        using X509Certificate2 certificate = Certificate();
        AssertAlert(certificate, new TlsServerSelection { Certificate = certificate, CipherSuites = [0x1302] }, 40);
        AssertAlert(certificate, new TlsServerSelection { Certificate = certificate, Groups = [NamedGroup.Secp384r1] }, 40);
    }

    [TestMethod]
    public void TheServerPreferenceOrdersTheCipherUnlessTheClientOrderIsForced()
    {
        byte[] hello = ScriptedHello([0x1303, 0x1301], alpn: null);
        using X509Certificate2 certificate = Certificate();
        // The default is the server's own order, so AES-128-GCM-SHA256 wins even though the client listed
        // ChaCha20 first: RFC 8446 section 4.1.3 leaves the choice to the server.
        byte[] serverFirst = Answer(hello, new TlsServerSelection { Certificate = certificate });
        Assert.AreEqual(0x1301, Cipher(serverFirst));
        byte[] explicitOrder = Answer(hello, new TlsServerSelection { Certificate = certificate, CipherSuites = [0x1303, 0x1301] });
        Assert.AreEqual(0x1303, Cipher(explicitOrder), "an explicit CipherSuites list is the server's order too");
        byte[] clientOrder = Answer(hello, new TlsServerSelection { Certificate = certificate, CipherSuites = [0x1301, 0x1303], PreferServerCipherOrder = false });
        Assert.AreEqual(0x1303, Cipher(clientOrder), "only an explicit opt-out honors the client order");
    }

    [TestMethod]
    public void ApplicationProtocolMismatchCanBeRequired()
    {
        byte[] hello = ScriptedHello([0x1301], "h2");
        using X509Certificate2 certificate = Certificate();
        var output = new TlsOutput();
        using (var server = new TlsEngine(TlsRole.Server))
        {
            server.Advance(hello, out _, output);
            server.Resume(_ => new TlsServerSelection
            {
                Certificate = certificate,
                ApplicationProtocols = ["http/1.1"],
                RequireApplicationProtocol = true,
            }, output);
            Assert.AreEqual(120, output.Bytes[6]);
        }

        using var selected = new TlsEngine(TlsRole.Server);
        selected.Advance(hello, out _, output);
        selected.Resume(_ => new TlsServerSelection { Certificate = certificate, ApplicationProtocols = ["h2"] }, output);
        Assert.AreEqual("h2", selected.SelectedApplicationProtocol);
        Assert.AreEqual(TlsEngineState.WaitFinished, selected.State);
    }

    [TestMethod]
    public void RsaCertificateIsAcceptedWhenPssIsOffered()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var client = new TlsEngine(TlsRole.Client);
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        Assert.AreEqual(TlsEngineState.WaitFinished, server.State);
    }

    [TestMethod]
    public void RsaCertificateBelow2048Fails()
    {
        using var rsa = RSA.Create(1024);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        AssertAlert(certificate, new TlsServerSelection { Certificate = certificate }, 40);
    }

    [TestMethod]
    public void RequiredClientCertificateRejectsAnEmptyList()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            RequestClientCertificate = true,
            RequireClientCertificate = true,
        }, output);
        client.Advance(output.Bytes.ToArray(), out _, output);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, output);
        }

        server.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual((byte)116, server.LastLocalAlert);
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    [TestMethod]
    public void RequestedClientCertificateDoesNotResume()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();
        using HandshakePair first = Complete(certificate, tickets, cache, clientClock: 1_000, serverClock: 1_000);
        Assert.AreEqual(TlsEngineState.Connected, first.Client.State);
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = 1_001 };
        using var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = 1_001 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            Tickets = tickets,
            RequestClientCertificate = true,
            RequireClientCertificate = true,
        }, output);
        Assert.IsFalse(server.IsResumption);
        Assert.AreEqual(TlsEngineState.WaitClientCertificate, server.State);
    }

    [TestMethod]
    public void ResumptionUsesTheTicketTwiceAndRejectsABadOne()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();
        using var first = Complete(certificate, tickets, cache, clientClock: 1_000, serverClock: 1_000);
        Assert.AreEqual(TlsEngineState.Connected, first.Client.State, first.Client.State + " " + first.Server.State);
        Assert.IsTrue(cache.TryGet("localhost", "tls", 1_000, out _), first.Client.State + "/" + first.Server.State);
        using var resumed = Complete(certificate, tickets, cache, clientClock: 1_001, serverClock: 1_001);
        Assert.IsTrue(resumed.Server.IsResumption);
        Assert.AreEqual(TlsEngineState.Connected, resumed.Client.State);
        using var replayed = Complete(certificate, tickets, cache, clientClock: 1_002, serverClock: 1_002);
        Assert.IsTrue(replayed.Server.IsResumption);

        tickets.ForceRotate();
        using var afterRotation = Complete(certificate, tickets, cache, clientClock: 1_003, serverClock: 1_003);
        Assert.IsTrue(afterRotation.Server.IsResumption);

        using X509Certificate2 other = Certificate();
        using var differentCertificate = Complete(other, tickets, cache, clientClock: 1_004, serverClock: 1_004);
        Assert.IsFalse(differentCertificate.Server.IsResumption);
        Assert.AreEqual(TlsEngineState.Connected, differentCertificate.Client.State);
    }

    [TestMethod]
    public void ExpiredTamperedAndReboundTicketsFallBack()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 5_000 };
        var cache = new MemoryTlsSessionCache();
        Complete(certificate, tickets, cache, clientClock: 5_000, serverClock: 5_000);

        using var expired = Complete(certificate, tickets, cache, clientClock: 5_001, serverClock: 5_000 + (7 * 60 * 60));
        Assert.IsFalse(expired.Server.IsResumption);

        Assert.IsTrue(cache.TryGet("localhost", "tls", 5_001, out TlsResumptionTicket stored));
        RejectOfferedTicket(certificate, tickets, cache, before: null, hello => hello[^1] ^= 0xFF, fallback: false);
        RejectOfferedTicket(certificate, tickets, cache, before: () => stored.Ticket[3] ^= 0xFF, hello => { }, fallback: true);
    }

    private static void RejectOfferedTicket(X509Certificate2 certificate, MemoryTicketProtector tickets, MemoryTlsSessionCache cache, Action? before, Action<byte[]> mutateHello, bool fallback)
    {
        before?.Invoke();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = 5_010 };
        using var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = 5_010 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        mutateHello(hello);
        server.Advance(hello, out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate, Tickets = tickets }, output);
        Assert.IsFalse(server.IsResumption);
        Assert.AreEqual(fallback ? TlsEngineState.WaitFinished : TlsEngineState.Closed, server.State);
    }

    [TestMethod]
    public void TicketProtectorKeepsThePreviousKey()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 10 };
        byte[] first = tickets.Protect([1, 2, 3, 4]);
        tickets.ForceRotate();
        var plain = new byte[4];
        Assert.IsTrue(tickets.TryUnprotect(first, plain, out int written));
        Assert.AreEqual(4, written);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, plain);
        byte[] second = tickets.Protect([9]);
        tickets.ForceRotate();
        Assert.IsFalse(tickets.TryUnprotect(first, plain, out _));
        Assert.IsTrue(tickets.TryUnprotect(second, plain, out written));
        Assert.AreEqual(1, written);
    }

    private static void AssertAlert(X509Certificate2 certificate, TlsServerSelection selection, byte description)
    {
        using var client = new TlsEngine(TlsRole.Client);
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => selection, output);
        Assert.AreEqual(description, output.Bytes[6]);
        Assert.AreEqual(TlsEngineState.Closed, server.State);
        _ = certificate;
    }

    private static byte[] Answer(byte[] hello, TlsServerSelection selection)
    {
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        server.Advance(hello, out _, output);
        server.Resume(_ => selection, output);
        return output.Bytes.ToArray();
    }

    private static int Cipher(byte[] record)
    {
        int session = record[43];
        int at = 5 + 4 + 2 + 32 + 1 + session;
        return (record[at] << 8) | record[at + 1];
    }

    private static HandshakePair Complete(X509Certificate2 certificate, MemoryTicketProtector tickets, MemoryTlsSessionCache cache, long clientClock, long serverClock)
    {
        var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = clientClock };
        var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = serverClock };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = certificate, Tickets = tickets }, output);
        client.Advance(output.Bytes.ToArray(), out _, output);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, output);
        }
        byte[] finished = output.Bytes.ToArray();
        server.Advance(finished, out _, output);
        if (output.Bytes.Length > 0)
        {
            client.Advance(output.Bytes.ToArray(), out _, output);
        }

        return new HandshakePair(client, server, certificate, ownCertificate: false);
    }

    private static byte[] ScriptedHello(ushort[] ciphers, string? alpn)
    {
        var scalar = new byte[32];
        scalar[0] = 9;
        var share = new byte[32];
        X25519.PublicKey(scalar, share);
        var body = new System.Collections.Generic.List<byte> { 1, 0, 0, 0, 3, 3 };
        body.AddRange(new byte[32]);
        body.Add(32);
        body.AddRange(new byte[32]);
        var cipherBytes = new byte[ciphers.Length * 2];
        for (int i = 0; i < ciphers.Length; i++)
        {
            cipherBytes[i * 2] = (byte)(ciphers[i] >> 8);
            cipherBytes[(i * 2) + 1] = (byte)ciphers[i];
        }

        AddVector(body, cipherBytes);
        body.Add(1);
        body.Add(0);
        int extensionsAt = body.Count;
        body.Add(0);
        body.Add(0);
        AddExtension(body, 0x000A, [0x00, 0x04, 0x00, 0x1D, 0x00, 0x17]);
        AddExtension(body, 0x000D, [0x00, 0x02, 0x04, 0x03]);
        AddExtension(body, 0x002B, [0x02, 0x03, 0x04]);
        var keyShare = new byte[4 + 2 + share.Length];
        keyShare[1] = (byte)(2 + 2 + share.Length);
        keyShare[3] = 0x1D;
        keyShare[5] = 32;
        share.CopyTo(keyShare.AsSpan(6));
        AddExtension(body, 0x0033, keyShare);
        if (alpn is not null)
        {
            byte[] name = System.Text.Encoding.ASCII.GetBytes(alpn);
            var protocol = new byte[2 + 1 + name.Length];
            protocol[1] = (byte)(1 + name.Length);
            protocol[2] = (byte)name.Length;
            name.CopyTo(protocol.AsSpan(3));
            AddExtension(body, 0x0010, protocol);
        }

        int extensionLength = body.Count - extensionsAt - 2;
        body[extensionsAt] = (byte)(extensionLength >> 8);
        body[extensionsAt + 1] = (byte)extensionLength;
        int handshakeLength = body.Count - 4;
        body[1] = (byte)(handshakeLength >> 16);
        body[2] = (byte)(handshakeLength >> 8);
        body[3] = (byte)handshakeLength;
        var record = new byte[5 + body.Count];
        record[0] = 22;
        record[1] = 3;
        record[2] = 1;
        record[3] = (byte)(body.Count >> 8);
        record[4] = (byte)body.Count;
        body.CopyTo(record, 5);
        return record;
    }

    private static void AddVector(System.Collections.Generic.List<byte> destination, byte[] value)
    {
        destination.Add((byte)(value.Length >> 8));
        destination.Add((byte)value.Length);
        destination.AddRange(value);
    }

    private static void AddExtension(System.Collections.Generic.List<byte> destination, ushort type, byte[] contents)
    {
        destination.Add((byte)(type >> 8));
        destination.Add((byte)type);
        destination.Add((byte)(contents.Length >> 8));
        destination.Add((byte)contents.Length);
        destination.AddRange(contents);
    }

    internal static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}

internal sealed class HandshakePair : IDisposable
{
    internal HandshakePair(TlsEngine client, TlsEngine server, X509Certificate2 certificate, bool ownCertificate)
    {
        Client = client;
        Server = server;
        Certificate = certificate;
        _ownCertificate = ownCertificate;
    }

    private readonly bool _ownCertificate;

    internal TlsEngine Client { get; }

    internal TlsEngine Server { get; }

    internal X509Certificate2 Certificate { get; }

    internal static HandshakePair Run()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        server.Advance(hello, out _, output);
        int thread = Environment.CurrentManagedThreadId;
        server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
        Assert.AreEqual(thread, Environment.CurrentManagedThreadId);
        byte[] flight = output.Bytes.ToArray();
        client.Advance(flight, out _, output);
        client.Resume(true, output);
        byte[] finished = output.Bytes.ToArray();
        server.Advance(finished, out _, output);
        return new HandshakePair(client, server, certificate, ownCertificate: true);
    }

    public void Dispose()
    {
        Client.Dispose();
        Server.Dispose();
        if (_ownCertificate)
        {
            Certificate.Dispose();
        }
    }
}
