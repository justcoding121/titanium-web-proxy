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
using Titanium.Http3;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     CONNECT-UDP terminates inner QUIC only when decryption is on. Otherwise, and for
///     non-QUIC payloads, the tunnel stays an opaque UDP relay.
/// </summary>
[DoNotParallelize]
[TestClass]
public class ConnectUdpInnerQuicMitmTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task ConnectUdpOverH2_Decrypt_ReachesOrigin()
    {
        await AssertInnerQuicReachesOriginAsync(http3Outer: false).ConfigureAwait(false);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConnectUdpOverH3_Decrypt_ReachesOrigin()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
        }

        await AssertInnerQuicReachesOriginAsync(http3Outer: true).ConfigureAwait(false);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectUdp_BeforeTunnelConnectClearsDecrypt_StaysOpaque()
    {
        using var echo = new UdpEcho();
        using var origin = new TestSuite();
        var quicAuth = 0;
        var gets = 0;
        using var proxy = StartExplicit(origin, decryptSsl: true, enableHttp3: false, echo.Port, endpoint =>
        {
            endpoint.BeforeTunnelConnectRequest += (_, e) =>
            {
                e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
                e.AllowHttpProtocolTranslation = true;
                if (e.HttpClient.Request.RequestUri.Port == echo.Port)
                {
                    e.DecryptSsl = false;
                }

                return Task.CompletedTask;
            };
            endpoint.BeforeQuicAuthenticate += (_, _) =>
            {
                Interlocked.Increment(ref quicAuth);
                return Task.CompletedTask;
            };
        }, () => Interlocked.Increment(ref gets));

        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        using var raw = await Http2RawClient.ConnectAsync(endpoint.Port, "localhost", origin.GetServer().TcpListeningPort);
        await OpenH2TunnelAsync(raw, "127.0.0.1", echo.Port);
        var payload = new byte[1200];
        payload[0] = 0xC0;
        payload[4] = 2;
        var echoed = await ExchangeH2Async(raw, payload);
        CollectionAssert.AreEqual(payload, echoed);
        Assert.IsTrue(echo.Received > 0);
        Assert.AreEqual(0, quicAuth);
        Assert.AreEqual(0, gets);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectUdpOverH3_DecryptSslFalse_StaysOpaque()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
        }

        using var echo = new UdpEcho();
        using var origin = new TestSuite();
        var gets = 0;
        using var proxy = StartExplicit(origin, decryptSsl: false, enableHttp3: true, echo.Port, _ => { },
            () => Interlocked.Increment(ref gets));
        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endpoint.Port), "localhost");
        var path = $"/.well-known/masque/udp/127.0.0.1/{echo.Port}/";
        await using var tunnel = await client.OpenExtendedConnectAsync(
            "localhost", path, "connect-udp", [("capsule-protocol", "?1")]);
        Assert.AreEqual(200, tunnel.Status);

        var payload = new byte[1200];
        payload[0] = 0xC0;
        payload[5] = 4;
        var capsule = new byte[payload.Length + 16];
        var written = CapsuleReader.WriteDatagram(capsule, payload);
        await tunnel.SendAsync(capsule.AsSpan(0, written).ToArray());
        var echoed = await ReadOneDatagramAsync(tunnel);
        CollectionAssert.AreEqual(payload, echoed);
        Assert.IsTrue(echo.Received > 0);
        Assert.AreEqual(0, gets);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectUdp_NonQuicDatagram_StaysOpaqueWhenDecryptIsOn()
    {
        using var echo = new UdpEcho();
        using var origin = new TestSuite();
        var gets = 0;
        using var proxy = StartExplicit(origin, decryptSsl: true, enableHttp3: false, echo.Port, endpoint =>
        {
            endpoint.BeforeTunnelConnectRequest += (_, e) =>
            {
                e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
                e.AllowHttpProtocolTranslation = true;
                return Task.CompletedTask;
            };
        }, () => Interlocked.Increment(ref gets));

        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        using var raw = await Http2RawClient.ConnectAsync(endpoint.Port, "localhost", origin.GetServer().TcpListeningPort);
        await OpenH2TunnelAsync(raw, "127.0.0.1", echo.Port);
        var payload = new byte[] { 9, 8, 7 };
        var echoed = await ExchangeH2Async(raw, payload);
        CollectionAssert.AreEqual(payload, echoed);
        Assert.IsTrue(echo.Received > 0);
        Assert.AreEqual(0, gets);
    }

    private static async Task AssertInnerQuicReachesOriginAsync(bool http3Outer)
    {
        using var origin = new TestSuite();
        var httpsPort = origin.GetServer().HttpsListeningPort;
        var hits = 0;
        origin.GetServer().HandleRequest(context =>
        {
            if (context.Request.Path.Value?.Contains("from-inner-quic", StringComparison.Ordinal) == true)
            {
                Interlocked.Increment(ref hits);
            }

            context.Response.StatusCode = 200;
            return context.Response.WriteAsync("origin-ok");
        });

        var gets = 0;
        var responses = 0;
        using var proxy = StartExplicit(origin, decryptSsl: true, http3Outer, httpsPort, endpoint =>
        {
            endpoint.BeforeTunnelConnectRequest += (_, e) =>
            {
                e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
                e.AllowHttpProtocolTranslation = true;
                return Task.CompletedTask;
            };
        }, () => Interlocked.Increment(ref gets), () => Interlocked.Increment(ref responses));

        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        if (http3Outer)
        {
            await using var outer = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, endpoint.Port), "localhost");
            var path = $"/.well-known/masque/udp/localhost/{httpsPort}/";
            await using var tunnel = await outer.OpenExtendedConnectAsync(
                "localhost", path, "connect-udp", [("capsule-protocol", "?1")]);
            Assert.AreEqual(200, tunnel.Status);
            await using var shim = new UdpCapsuleShim(
                (payload, token) => tunnel.SendAsync(payload.ToArray(), token),
                async token => await tunnel.ReceiveAsync(token));
            shim.Start();
            await ExchangeInnerGetAsync(shim.LocalEndPoint, httpsPort).ConfigureAwait(false);
        }
        else
        {
            using var raw = await Http2RawClient.ConnectAsync(
                endpoint.Port, "localhost", origin.GetServer().TcpListeningPort);
            await OpenH2TunnelAsync(raw, "localhost", httpsPort);
            // The shim already writes a datagram capsule. Write the frame bytes as they are.
            var shim = new UdpCapsuleShim(
                (payload, _) => WriteH2DataAsync(raw, payload),
                _ => ReadH2ChunkAsync(raw));
            shim.Start();
            try
            {
                await ExchangeInnerGetAsync(shim.LocalEndPoint, httpsPort).ConfigureAwait(false);
            }
            finally
            {
                raw.Dispose();
                await shim.DisposeAsync().ConfigureAwait(false);
            }
        }

        Assert.IsTrue(gets > 0, "BeforeRequest did not see the inner HTTP/3 request.");
        Assert.IsTrue(responses > 0, "BeforeResponse did not see the inner HTTP/3 response.");
        Assert.IsTrue(hits > 0, "The origin did not see the forwarded request.");
    }

    private static async Task ExchangeInnerGetAsync(IPEndPoint shim, int httpsPort)
    {
        await using var inner = await QuicHttp3Client.ConnectAsync(shim, "localhost");
        var response = await inner.SendAsync("GET", $"localhost:{httpsPort}", "/from-inner-quic");
        Assert.AreEqual(200, response.StatusCode);
        StringAssert.Contains(response.TextBody, "origin-ok");
    }

    private static ProxyServer StartExplicit(
        TestSuite origin,
        bool decryptSsl,
        bool enableHttp3,
        int allowedPort,
        Action<ExplicitProxyEndPoint> configure,
        Action onGet,
        Action? onResponse = null)
    {
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            EnableHttp3 = enableHttp3,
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
        proxy.BeforeRequest += (_, args) =>
        {
            if (string.Equals(args.HttpClient.Request.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && args.HttpClient.Request.RequestUriString.Contains("from-inner-quic", StringComparison.Ordinal))
            {
                onGet();
            }

            return Task.CompletedTask;
        };
        proxy.BeforeResponse += (_, args) =>
        {
            if (args.HttpClient.Request.RequestUriString.Contains("from-inner-quic", StringComparison.Ordinal))
            {
                onResponse?.Invoke();
            }

            return Task.CompletedTask;
        };

        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl)
        {
            AcceptConnectUdp = true,
            EnableHttp3 = enableHttp3,
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
        };
        endpoint.ConnectUdpHost.Options.RequireAuth = false;
        endpoint.ConnectUdpHost.Options.BlockPrivateTargets = false;
        endpoint.ConnectUdpHost.Options.AllowedPorts = [allowedPort];
        configure(endpoint);
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        _ = origin;
        return proxy;
    }

    private static async Task OpenH2TunnelAsync(Http2RawClient client, string host, int port)
    {
        var path = $"/.well-known/masque/udp/{host}/{port}/";
        var block = client.Connection.EncodeHeaders(
        [
            (":method", "CONNECT"),
            (":protocol", "connect-udp"),
            (":scheme", "https"),
            (":authority", "localhost"),
            (":path", path),
        ], [("capsule-protocol", "?1")]);
        await client.Connection.WriteHeaderBlockAsync(1, block, false);
        var (_, headers, _) = await client.Connection.ReadHeaderBlockAsync();
        Assert.AreEqual("200", headers.Find(header => header.Name == ":status").Value);
    }

    private static async Task<byte[]> ExchangeH2Async(Http2RawClient client, byte[] payload)
    {
        await WriteH2CapsuleAsync(client, payload);
        var reader = new CapsuleReader();
        byte[]? echoed = null;
        var deadline = Environment.TickCount64 + 10_000;
        while (echoed is null && Environment.TickCount64 < deadline)
        {
            var chunk = await ReadH2ChunkAsync(client);
            if (chunk.Length == 0)
            {
                continue;
            }

            reader.Feed(chunk.Span, span => echoed = span.ToArray());
        }

        Assert.IsNotNull(echoed);
        return echoed;
    }

    private static async Task WriteH2CapsuleAsync(Http2RawClient client, ReadOnlyMemory<byte> payload)
    {
        var capsule = new byte[payload.Length + 16];
        var written = CapsuleReader.WriteDatagram(capsule, payload.Span);
        Assert.IsTrue(written > 0);
        await WriteH2DataAsync(client, capsule.AsMemory(0, written));
    }

    private static Task WriteH2DataAsync(Http2RawClient client, ReadOnlyMemory<byte> framePayload)
    {
        return client.Connection.WriteFrameAsync(Http2FrameType.Data, 1, 0, framePayload.ToArray());
    }

    private static async Task<ReadOnlyMemory<byte>> ReadH2ChunkAsync(Http2RawClient client)
    {
        var frame = await client.Connection.ReadFrameAsync();
        if (frame.Type != Http2FrameType.Data || frame.StreamId != 1 || frame.Payload.Length == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        return frame.Payload;
    }

    private static async Task<byte[]> ReadOneDatagramAsync(H3Tunnel tunnel)
    {
        var reader = new CapsuleReader();
        byte[]? echoed = null;
        var deadline = Environment.TickCount64 + 10_000;
        while (echoed is null && Environment.TickCount64 < deadline)
        {
            var frame = await tunnel.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (frame.Length == 0)
            {
                continue;
            }

            reader.Feed(frame, span => echoed = span.ToArray());
        }

        Assert.IsNotNull(echoed);
        return echoed;
    }

    private sealed class UdpCapsuleShim : IAsyncDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource stop = new();
        private readonly CapsuleReader reader = new();
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task> writeCapsule;
        private readonly Func<CancellationToken, Task<ReadOnlyMemory<byte>>> readChunk;
        private IPEndPoint? client;
        private Task? fromClient;
        private Task? toClient;

        internal UdpCapsuleShim(
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> writeCapsule,
            Func<CancellationToken, Task<ReadOnlyMemory<byte>>> readChunk)
        {
            this.writeCapsule = writeCapsule;
            this.readChunk = readChunk;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        }

        internal IPEndPoint LocalEndPoint { get; }

        internal void Start()
        {
            fromClient = PumpFromClientAsync();
            toClient = PumpToClientAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            socket.Dispose();
            try
            {
                if (fromClient is not null)
                {
                    await fromClient;
                }
            }
            catch (Exception)
            {
                // The socket close ends the receive loop.
            }

            try
            {
                if (toClient is not null)
                {
                    await toClient;
                }
            }
            catch (Exception)
            {
                // The tunnel read ends with the test.
            }

            stop.Dispose();
        }

        private async Task PumpFromClientAsync()
        {
            var buffer = new byte[2048];
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var received = await socket.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0), stop.Token);
                    client = (IPEndPoint)received.RemoteEndPoint;
                    var capsule = new byte[received.ReceivedBytes + 16];
                    var written = CapsuleReader.WriteDatagram(capsule, buffer.AsSpan(0, received.ReceivedBytes));
                    if (written > 0)
                    {
                        await writeCapsule(capsule.AsMemory(0, written), stop.Token);
                    }
                }
            }
            catch (Exception)
            {
                // The test disposes the socket.
            }
        }

        private async Task PumpToClientAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var chunk = await readChunk(stop.Token);
                    if (chunk.Length == 0 || client is null)
                    {
                        continue;
                    }

                    var destination = client;
                    reader.Feed(chunk.Span, span =>
                    {
                        try
                        {
                            socket.SendTo(span.ToArray(), destination);
                        }
                        catch (ObjectDisposedException)
                        {
                            // The shim is closing.
                        }
                    });
                }
            }
            catch (Exception)
            {
                // The tunnel closed.
            }
        }
    }

    private sealed class UdpEcho : IDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource cancellation = new();

        public UdpEcho()
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _ = Task.Run(LoopAsync);
        }

        public int Port { get; }

        public int Received { get; private set; }

        public void Dispose()
        {
            cancellation.Cancel();
            socket.Dispose();
            cancellation.Dispose();
        }

        private async Task LoopAsync()
        {
            var buffer = new byte[2048];
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None,
                        new IPEndPoint(IPAddress.Loopback, 0), cancellation.Token);
                    Received++;
                    await socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None,
                        received.RemoteEndPoint, cancellation.Token);
                }
            }
            catch (Exception)
            {
                // The test disposes the socket.
            }
        }
    }
}
