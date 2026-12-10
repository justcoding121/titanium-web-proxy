using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Quic.Tests;

/// <summary>The connection options decide whether the every-fourth acknowledgement experiment can run: never with a fingerprint profile.</summary>
[TestClass]
public sealed class QuicAckPolicyGateTests
{
    [TestMethod]
    public async Task OnlyAConnectionWithNoFingerprintProfileCanRunTheExperimentAndOnlyWhenItIsSwitchedOn()
    {
        using X509Certificate2 certificate = Certificate();
        foreach ((bool switchOn, bool profile, bool expected) in new[]
        {
            (false, false, false),
            (true, false, true),
            (false, true, false),
            (true, true, false),
        })
        {
            await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                    AcknowledgeEveryFourthInOrderPacket = switchOn,
                    FingerprintProfile = profile ? TlsFingerprintProfiles.Chrome : null,
                }),
            });
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
                AcknowledgeEveryFourthInOrderPacket = switchOn,
                FingerprintProfile = profile ? TlsFingerprintProfiles.Chrome : null,
            }, cancel.Token);
            await using ManagedQuicConnection server = await accepted;
            string name = "switch " + switchOn + ", profile " + profile;
            Assert.AreEqual(expected, client.AcknowledgesEveryFourthInOrderPacket, "client, " + name);
            Assert.AreEqual(expected, server.AcknowledgesEveryFourthInOrderPacket, "server, " + name);
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}