#pragma warning disable CA1416
using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class QuicServerConnectionManagedStateTests
{
    [TestMethod]
    public async Task IsClosedReflectsTheManagedConnectionAndThePoolDropsTheClosedMember()
    {
        using var proxy = new ProxyServer(false, false, false);
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        ManagedQuicConnection managed = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = static (_, presented, _, _) => presented != null,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        var connection = new QuicServerConnection(proxy, managed, "localhost", 443, null, null, "managed-key");
        const string key = "managed-key";
        await using var pool = new QuicConnectionPool(proxy, new ThrowingFactory(), startBackgroundSweep: false);
        try
        {
            Assert.IsFalse(connection.IsClosed);
            pool.AddLiveMemberForTests(key, connection);
            Assert.AreEqual(1, pool.LiveConnectionCountForTests(key));
            Assert.IsTrue(connection.TryAcquireStream());
            await QuicConnectionPool.ReleaseAsync(connection);
            Assert.IsFalse(connection.IsClosed, "an open managed connection stays pooled after its last stream");
            Assert.AreEqual(1, pool.LiveConnectionCountForTests(key));

            await server.CloseAsync(0, cancel.Token);
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!connection.IsClosed && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, cancel.Token);
            }

            Assert.IsTrue(connection.IsClosed, "the peer-closed managed connection must report closed");
            Assert.AreEqual(0, pool.LiveConnectionCountForTests(key), "a peer-closed origin connection is not retained");
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class ThrowingFactory : IQuicConnectionFactory
    {
        public Task<QuicServerConnection> CreateAsync(
            string connectHost,
            string sniHost,
            int port,
            IPEndPoint? upStreamEndPoint,
            IExternalProxy? upStreamProxy,
            string cacheKey,
            RemoteCertificateValidationCallback? remoteCertificateValidationCallback,
            CancellationToken cancellationToken,
            bool failFastHandshake = true,
            UpstreamTlsMaterial? tlsMaterial = null)
        {
            throw new InvalidOperationException("the test publishes its own connection");
        }
    }
}
