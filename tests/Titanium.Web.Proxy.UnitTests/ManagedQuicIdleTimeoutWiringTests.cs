#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Net;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class ManagedQuicIdleTimeoutWiringTests
{
    [TestMethod]
    public async Task EndpointIdleTimeoutReachesTheManagedListenerOptions()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            UseManagedQuicStack = true,
        };
        proxy.CertificateManager.RootCertificateName = IsolatedTestCa.NewRootName();
        proxy.CertificateManager.CreateRootCertificate(false);

        var idle = TimeSpan.FromSeconds(17);
        var endPoint = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = 443,
            IdleTimeout = idle,
        };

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
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = static (_, presented, _, _) => presented != null,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        var hello = new SslClientHelloInfo("localhost", System.Security.Authentication.SslProtocols.Tls13);
        ManagedQuicServerConnectionOptions handler = await proxy.GetManagedQuicServerConnectionOptionsAsync(
            endPoint, server, hello, cancel.Token);
        Assert.AreEqual(idle, handler.IdleTimeout, "QuicClientHandler dropped the endpoint idle timeout");

        var pending = new ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs>();
        ManagedQuicServerConnectionOptions injected = await proxy.CreateInjectedQuicOptionsAsync(
            server, endPoint, "localhost", 443, hello, cancel.Token, pending);
        Assert.AreEqual(idle, injected.IdleTimeout, "InjectedQuicMitm dropped the endpoint idle timeout");

        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
