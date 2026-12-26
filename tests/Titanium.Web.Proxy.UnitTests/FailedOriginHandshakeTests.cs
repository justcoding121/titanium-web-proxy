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
using Titanium.Tls;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class FailedOriginHandshakeTests
{
    [TestMethod]
    [Timeout(15_000)]
    public async Task OriginThatRefusesTheOfferedProtocol_EndsTheHandshake()
    {
        using X509Certificate2 certificate = Certificate();
        Exception failure = await FailedHandshake(proxy => { }, async stream =>
        {
            using var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            });
        });

        Assert.IsTrue(failure is AuthenticationException or IOException or TlsAlertException, failure.ToString());
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task OriginThatNeverAnswersTheHandshake_EndsAtTheConnectLimit()
    {
        Exception failure = await FailedHandshake(proxy => proxy.ConnectTimeOutSeconds = 1, async stream =>
        {
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        });

        Assert.IsInstanceOfType<ProxyTimeoutException>(failure, failure.ToString());
    }

    /// <summary>
    ///     On Linux the origin stream holds a reference to the socket handle, and closing a socket waits for that reference.
    ///     Closing the socket before the stream therefore never returned, and the caller never saw the failure.
    /// </summary>
    private static async Task<Exception> FailedHandshake(Action<ProxyServer> configure, Func<NetworkStream, Task> serve)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            try
            {
                using TcpClient accepted = await listener.AcceptTcpClientAsync();
                await serve(accepted.GetStream());
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException)
            {
                // The client gave up on the handshake, which is what these tests cause.
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        configure(proxy);
        using var session = MakeSession(proxy);
        Task<TcpServerConnection?> handshake = proxy.TcpConnectionFactory.GetServerConnection(
            proxy, "localhost", port, HttpHeader.Version20, true,
            [SslApplicationProtocol.Http2], false, session, null, null, true, false,
            CancellationToken.None, "127.0.0.1", port);
        Task ended = await Task.WhenAny(handshake, Task.Delay(TimeSpan.FromSeconds(8)));
        Assert.AreSame(handshake, ended, "The failed handshake never returned to its caller.");
        Exception? failure = handshake.Exception?.InnerException;
        Assert.IsNotNull(failure, "The handshake was expected to fail.");
        await server.WaitAsync(TimeSpan.FromSeconds(5));
        return failure;
    }
    private static SessionEventArgs MakeSession(ProxyServer proxy)
    {
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        return new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
    }

    private static X509Certificate2 Certificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
