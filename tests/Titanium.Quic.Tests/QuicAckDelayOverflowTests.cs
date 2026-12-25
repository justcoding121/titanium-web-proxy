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
public sealed class QuicAckDelayOverflowTests
{
    [TestMethod]
    public void AHugeAckDelayDoesNotOverflowTimeSpan()
    {
        TimeSpan delay = QuicConnectionCore.DecodeAckDelay((1UL << 62) - 1);
        Assert.IsTrue(delay > TimeSpan.Zero);
        Assert.AreEqual(TimeSpan.FromTicks(long.MaxValue / 80 * 80), delay);
    }

    [TestMethod]
    public void AckDelayUsesTheGivenExponent()
    {
        Assert.AreEqual(TimeSpan.FromTicks(10), QuicConnectionCore.DecodeAckDelay(1, 0));
        Assert.AreEqual(TimeSpan.FromTicks(80), QuicConnectionCore.DecodeAckDelay(1, 3));
        Assert.AreEqual(TimeSpan.FromTicks(10L << 20), QuicConnectionCore.DecodeAckDelay(1, 20));
        Assert.AreEqual(TimeSpan.Zero, QuicConnectionCore.DecodeAckDelay(0, 3));
    }

    [TestMethod]
    public void AHugeAckDelayWithExponentTwentyDoesNotOverflowTimeSpan()
    {
        TimeSpan delay = QuicConnectionCore.DecodeAckDelay((1UL << 62) - 1, 20);
        Assert.IsTrue(delay > TimeSpan.Zero);
        long ticksPerUnit = 10L << 20;
        Assert.AreEqual(TimeSpan.FromTicks(long.MaxValue / ticksPerUnit * ticksPerUnit), delay);
    }

    [TestMethod]
    public Task AHandshakeWithExponentZeroStillConnects() => ConnectWithExponent(0);

    [TestMethod]
    public Task AHandshakeWithExponentThreeStillConnects() => ConnectWithExponent(3);

    [TestMethod]
    public Task AHandshakeWithExponentTwentyStillConnects() => ConnectWithExponent(20);

    [TestMethod]
    public async Task AHugeAckDelayAfterTheHandshakeLeavesTheConnectionOpen()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        client.SessionForTest.ForceHugeAckDelayForTest();
        await client.PingAsync(cancel.Token);
        Assert.IsFalse(server.SessionForTest.IsClosed, "a huge ACK delay closed the server");
        Assert.IsFalse(client.SessionForTest.IsClosed, "a huge ACK delay closed the client");
        await client.PingAsync(cancel.Token);
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    private static async Task ConnectWithExponent(ulong exponent)
    {
        ulong previous = QuicConnectionSession.AckDelayExponentForTest;
        QuicConnectionSession.AckDelayExponentForTest = exponent;
        try
        {
            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await Listen(certificate);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
            await using ManagedQuicConnection server = await accept;
            Assert.AreEqual(exponent, server.SessionForTest.PeerAckDelayExponent);
            await client.PingAsync(cancel.Token);
            Assert.IsFalse(server.SessionForTest.IsClosed);
            await client.CloseAsync(0, cancel.Token);
            await server.CloseAsync(0, cancel.Token);
        }
        finally
        {
            QuicConnectionSession.AckDelayExponentForTest = previous;
        }
    }

    private static ValueTask<ManagedQuicListener> Listen(X509Certificate2 certificate) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

    private static ValueTask<ManagedQuicConnection> Connect(IPEndPoint remote, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancellationToken);

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
