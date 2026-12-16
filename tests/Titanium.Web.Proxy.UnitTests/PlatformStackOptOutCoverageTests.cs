#pragma warning disable TWP001
using System;
using System.IO;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Routing;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Platform-stack opt-out paths. The managed stacks are the default, so the SslStream and
/// <see cref="System.Net.Quic"/> arms only run when the flags are set false before start.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlatformStackOptOutCoverageTests
{
    [TestMethod]
    public void SessionCancellationPool_ReusesResetsAndDropsOverflow()
    {
        using var proxy = new ProxyServer(false, false, false);
        var rented = new CancellationTokenSource[300];
        for (var i = 0; i < rented.Length; i++)
        {
            rented[i] = proxy.RentSessionCancellation();
        }

        for (var i = 0; i < rented.Length; i++)
        {
            proxy.ReturnSessionCancellation(rented[i]);
        }

        var again = proxy.RentSessionCancellation();
        Assert.IsTrue(Array.IndexOf(rented, again) >= 0, "A returned source should be rented again.");
        proxy.ReturnSessionCancellation(again);
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task ProxyProtocol_DropsABadPreambleAndContinuesAfterAValidOne()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            AcceptProxyProtocol = true,
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            using (var rejected = new TcpClient())
            {
                await rejected.ConnectAsync(IPAddress.Loopback, endPoint.Port);
                NetworkStream rejectedStream = rejected.GetStream();
                await rejectedStream.WriteAsync("PROXY NOT-A-HEADER\r\n"u8.ToArray());
                var ignored = new byte[8];
                int read = await rejectedStream.ReadAsync(ignored);
                Assert.AreEqual(0, read);
            }

            using var accepted = new TcpClient();
            await accepted.ConnectAsync(IPAddress.Loopback, endPoint.Port);
            NetworkStream acceptedStream = accepted.GetStream();
            await acceptedStream.WriteAsync("PROXY TCP4 10.1.1.1 10.1.1.2 12345 443\r\n"u8.ToArray());
            accepted.Client.Shutdown(SocketShutdown.Send);
            var tail = new byte[8];
            int rest = await acceptedStream.ReadAsync(tail);
            Assert.AreEqual(0, rest);
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TlsTerminate_PlatformStack_RelaysCleartextToTheOrigin()
    {
        using var certificate = CreateLeaf();
        await using var origin = await PlainOrigin.StartAsync();
        await using var rig = await TerminateRig.StartAsync(certificate, "c", origin.Port, useHttps: false);
        Assert.IsFalse(rig.Proxy.UseManagedTlsStack);
        string echoed = await RoundTripAsync(rig.Port, certificate, "hello");
        Assert.AreEqual("plain:hello", echoed);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TlsTerminate_PlatformStack_ReencryptsToAnHttpsOrigin()
    {
        using var certificate = CreateLeaf();
        await using var origin = await TlsOrigin.StartAsync(certificate);
        await using var rig = await TerminateRig.StartAsync(certificate, "c", origin.Port, useHttps: true);

        string echoed = await RoundTripAsync(rig.Port, certificate, "ok");
        Assert.AreEqual("tls:ok", echoed);
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task TlsTerminate_PlatformStack_NoRouteClosesAfterTheHandshake()
    {
        using var certificate = CreateLeaf();
        await using var rig = await TerminateRig.StartAsync(certificate, clusterId: null, originPort: 9, useHttps: false);

        await Assert.ThrowsExactlyAsync<IOException>(async () => await RoundTripAsync(rig.Port, certificate, "x"));
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task TlsTerminate_PlatformStack_MissingCertificateFailsTheHandshake()
    {
        await using var rig = await TerminateRig.StartAsync(certificate: null, clusterId: "c", originPort: 9, useHttps: false);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, rig.Port);
        using var ssl = new SslStream(tcp.GetStream(), false, static (_, _, _, _) => true);
        await Assert.ThrowsExactlyAsync<IOException>(
            () => ssl.AuthenticateAsClientAsync("localhost"));
    }

    [TestMethod]
    [Timeout(40_000)]
    public async Task QuicListen_PlatformStack_AcceptsOneLoopbackHandshake()
    {
        if (OperatingSystem.IsWindows())
        {
            // The platform QUIC listener opens wildcard UDP sockets on Windows, which raises a
            // firewall prompt for testhost.exe. The test runs only off Windows.
            Assert.Inconclusive("The platform QUIC listener opens wildcard UDP sockets on Windows, so this test does not run here.");
            return;
        }

        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("System.Net.Quic is not supported on this host.");
            return;
        }

        string? allow = Environment.GetEnvironmentVariable("TITANIUM_ALLOW_WILDCARD_BIND_TESTS");
        Environment.SetEnvironmentVariable("TITANIUM_ALLOW_WILDCARD_BIND_TESTS", "1");
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            UseManagedQuicStack = false,
        };
        try
        {
            proxy.CertificateManager.RootCertificateName = IsolatedTestCa.NewRootName();
            proxy.CertificateManager.CreateRootCertificate(false);
            var endPoint = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
            {
                ForwardHost = "localhost",
                ForwardPort = 443,
            };
            proxy.AddEndPoint(endPoint);
            proxy.Start(changeSystemProxySettings: false);
            Assert.IsFalse(proxy.UseManagedQuicStack);
            Assert.AreNotEqual(0, endPoint.Port);

            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using QuicConnection connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, endPoint.Port),
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 0,
                HandshakeTimeout = TimeSpan.FromSeconds(15),
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
                    RemoteCertificateValidationCallback = static (_, presented, _, _) => presented != null,
                },
            }, cancel.Token);
            Assert.IsNotNull(connection.RemoteEndPoint);
            await connection.CloseAsync(0, cancel.Token);
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }

            Environment.SetEnvironmentVariable("TITANIUM_ALLOW_WILDCARD_BIND_TESTS", allow);
        }
    }

    private static async Task<string> RoundTripAsync(int port, X509Certificate2 expected, string payload)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, presented, _, errors) =>
            errors == SslPolicyErrors.None
            || (presented != null
                && string.Equals(presented.GetCertHashString(), expected.GetCertHashString(), StringComparison.OrdinalIgnoreCase)));
        await ssl.AuthenticateAsClientAsync("localhost");
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(payload));
        var buffer = new byte[64];
        int read = await ssl.ReadAsync(buffer);
        if (read == 0)
        {
            throw new IOException("The proxy closed the TLS session before a reply.");
        }

        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static X509Certificate2 CreateLeaf()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(
            created.Export(X509ContentType.Pfx),
            null,
            X509KeyStorageFlags.Exportable);
    }

    private sealed class TerminateRig : IAsyncDisposable
    {
        private readonly ClusterManager _manager;

        private TerminateRig(ProxyServer proxy, TransparentProxyEndPoint endPoint, ClusterManager manager)
        {
            Proxy = proxy;
            Port = endPoint.Port;
            _manager = manager;
        }

        internal ProxyServer Proxy { get; }

        internal int Port { get; }

        internal static async Task<TerminateRig> StartAsync(X509Certificate2? certificate, string? clusterId, int originPort, bool useHttps)
        {
            var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
            proxy.UseManagedTlsStack = false;
            proxy.UseManagedQuicStack = false;
            var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
            {
                Passthrough = true,
                TerminateTls = true,
                GenericCertificate = certificate,
            };
            if (clusterId != null)
            {
                endPoint.PassthroughDefaultClusterId = clusterId;
            }
            else
            {
                // A forward host admits the socket into the terminate handler. With no default
                // cluster and no SNI table, the handshake completes and the relay reports no route.
                endPoint.ForwardHost = "127.0.0.1";
                endPoint.ForwardPort = originPort;
            }

            proxy.AddEndPoint(endPoint);
            var manager = new ClusterManager();
            var balancer = new LoadBalancer();
            manager.AttachHealthTracker(balancer.Health);
            if (clusterId != null)
            {
                var cluster = new ClusterConfig
                {
                    Id = clusterId,
                    Destinations =
                    [
                        new DestinationConfig
                        {
                            Id = "o1",
                            Address = "127.0.0.1",
                            Port = originPort,
                            UseHttps = useHttps,
                        },
                    ],
                    HttpClient = useHttps ? new ClusterHttpClientConfig { AcceptAnyServerCertificate = true } : null,
                };
                await manager.ApplyAsync([cluster]);
                proxy.ReverseProxy = new ReverseProxyOptions
                {
                    Clusters = [cluster],
                    ClusterManager = manager,
                    RouteMatcher = new RouteMatcher(),
                    LoadBalancer = balancer,
                };
            }

            proxy.Start(changeSystemProxySettings: false);
            return new TerminateRig(proxy, endPoint, manager);
        }

        public async ValueTask DisposeAsync()
        {
            if (Proxy.ProxyRunning)
            {
                Proxy.Stop();
            }

            Proxy.Dispose();
            await _manager.DisposeAsync();
        }
    }

    private sealed class PlainOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();

        private PlainOrigin(TcpListener listener)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        internal int Port { get; }

        internal static Task<PlainOrigin> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new PlainOrigin(listener));
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var buffer = new byte[64];
                        int read = await socket.ReceiveAsync(buffer, _stop.Token);
                        if (read > 0)
                        {
                            byte[] reply = Encoding.ASCII.GetBytes("plain:" + Encoding.ASCII.GetString(buffer, 0, read));
                            await socket.SendAsync(reply, _stop.Token);
                        }
                    }
                    catch (Exception)
                    {
                        // The client or the proxy closed the relay.
                    }
                    finally
                    {
                        socket.Dispose();
                    }
                });
            }
        }
    }

    private sealed class TlsOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();

        private TlsOrigin(TcpListener listener, X509Certificate2 certificate)
        {
            _listener = listener;
            _certificate = certificate;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        internal int Port { get; }

        internal static Task<TlsOrigin> StartAsync(X509Certificate2 certificate)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new TlsOrigin(listener, certificate));
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await using var network = new NetworkStream(socket, ownsSocket: true);
                        await using var ssl = new SslStream(network, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        }, _stop.Token);
                        var buffer = new byte[64];
                        int read = await ssl.ReadAsync(buffer, _stop.Token);
                        if (read > 0)
                        {
                            byte[] reply = Encoding.ASCII.GetBytes("tls:" + Encoding.ASCII.GetString(buffer, 0, read));
                            await ssl.WriteAsync(reply, _stop.Token);
                        }
                    }
                    catch (Exception)
                    {
                        try
                        {
                            socket.Dispose();
                        }
                        catch (Exception)
                        {
                            // Already closed.
                        }
                    }
                });
            }
        }
    }
}
