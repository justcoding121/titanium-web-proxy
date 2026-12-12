#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     A redirected QUIC datagram must finish an HTTP/3 request on the injected accept loop:
///     <c>BeforeRequest</c>, origin forward, and <c>BeforeResponse</c>. A version-negotiation reply is not enough.
/// </summary>
[DoNotParallelize]
[TestClass]
public class Http3TransparentInjectTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task InjectedConnection_CompletesRequestThroughBeforeRequestAndBeforeResponse()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
        }

        using var origin = new TestSuite();
        var httpsPort = origin.GetServer().HttpsListeningPort;
        var hits = 0;
        origin.GetServer().HandleRequest(context =>
        {
            if (context.Request.Path.Value?.Contains("from-inject", StringComparison.Ordinal) == true)
            {
                Interlocked.Increment(ref hits);
            }

            context.Response.StatusCode = 200;
            return context.Response.WriteAsync("origin-ok");
        });

        var requests = 0;
        var responses = 0;
        using var proxy = CreateProxy(
            () => Interlocked.Increment(ref requests),
            () => Interlocked.Increment(ref responses));
        await using var relay = new DatagramRelay(proxy, new IPEndPoint(IPAddress.Loopback, httpsPort));
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var client = await QuicHttp3Client.ConnectAsync(
            relay.LocalEndPoint, "localhost", cancellationToken: budget.Token);
        var response = await client.SendAsync(
            "GET", $"localhost:{httpsPort}", "/from-inject", cancellationToken: budget.Token);

        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        StringAssert.Contains(response.TextBody, "origin-ok");
        Assert.IsTrue(requests > 0, "BeforeRequest did not see the injected HTTP/3 request.");
        Assert.IsTrue(responses > 0, "BeforeResponse did not see the injected HTTP/3 response.");
        Assert.IsTrue(hits > 0, "The origin did not see the forwarded request.");
    }

    private static ProxyServer CreateProxy(Action onRequest, Action onResponse)
    {
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            EnableHttp3 = false,
            EnableHttpsSvcbDnsDiscovery = false,
            UseManagedQuicStack = true,
            AllowManagedStackUnderFips = true,
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
        proxy.BeforeRequest += (_, _) =>
        {
            onRequest();
            return Task.CompletedTask;
        };
        proxy.BeforeResponse += (_, _) =>
        {
            onResponse();
            return Task.CompletedTask;
        };
        proxy.Start(false);
        return proxy;
    }

    /// <summary>
    ///     Loopback UDP stand-in for a redirect. Client datagrams are injected as if they had been
    ///     addressed to <see cref="originalDestination"/>. Replies go back to the client.
    /// </summary>
    private sealed class DatagramRelay : IAsyncDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;

        internal DatagramRelay(ProxyServer proxy, IPEndPoint originalDestination)
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
            pump = PumpAsync(proxy, originalDestination);
        }

        internal IPEndPoint LocalEndPoint { get; }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            socket.Dispose();
            try
            {
                await pump;
            }
            catch (Exception)
            {
                // The socket close ends the receive loop.
            }

            stop.Dispose();
        }

        private async Task PumpAsync(ProxyServer proxy, IPEndPoint originalDestination)
        {
            var buffer = new byte[65535];
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var received = await socket.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0), stop.Token);
                    if (received.RemoteEndPoint is not IPEndPoint from)
                    {
                        continue;
                    }

                    var datagram = buffer.AsMemory(0, received.ReceivedBytes).ToArray();
                    await proxy.HandleTransparentQuicDatagramAsync(
                        datagram,
                        from,
                        originalDestination,
                        (reply, destination, _) =>
                        {
                            try
                            {
                                socket.SendTo(reply.Span.ToArray(), destination);
                            }
                            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                            {
                                // The relay is closing.
                            }

                            return ValueTask.CompletedTask;
                        },
                        stop.Token);
                }
            }
            catch (Exception)
            {
                // The test disposes the socket.
            }
        }
    }
}
