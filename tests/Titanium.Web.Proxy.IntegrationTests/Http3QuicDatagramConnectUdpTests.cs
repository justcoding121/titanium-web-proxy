#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Quic;
using Http3Frame = Titanium.Web.Proxy.Http3.Http3Frame;
using Http3QuicDatagramChannel = Titanium.Web.Proxy.Http3.Http3QuicDatagramChannel;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
/// CONNECT-UDP over HTTP/3 when the managed QUIC stack carries RFC 9297 datagrams,
/// and the capsule fallback when the peer does not negotiate SETTINGS_H3_DATAGRAM.
/// </summary>
[DoNotParallelize]
[TestClass]
public sealed class Http3QuicDatagramConnectUdpTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectUdp_UsesQuicDatagramsWhenBothPeersNegotiate()
    {
        using var echo = new UdpEcho();
        using var proxy = StartTransparent(echo.Port, out int port);
        await using var session = await ManagedH3.ConnectAsync(port, h3Datagram: true);
        var path = $"/.well-known/masque/udp/127.0.0.1/{echo.Port}/";
        ManagedQuicStream stream = await session.OpenConnectUdpAsync(path);
        Assert.AreEqual(200, await session.ReadStatusAsync(stream));

        byte[] payload = [9, 8, 7, 6, 5];
        await session.SendUdpAsync(stream.Id, payload);
        byte[] echoed = await session.ReceiveUdpAsync(stream.Id, TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(payload, echoed);
        Assert.IsTrue(echo.Received > 0);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectUdp_FallsBackToCapsulesWhenPeerOmitsH3Datagram()
    {
        using var echo = new UdpEcho();
        using var proxy = StartTransparent(echo.Port, out int port);
        await using var session = await ManagedH3.ConnectAsync(port, h3Datagram: false);
        var path = $"/.well-known/masque/udp/127.0.0.1/{echo.Port}/";
        ManagedQuicStream stream = await session.OpenConnectUdpAsync(path);
        Assert.AreEqual(200, await session.ReadStatusAsync(stream));

        byte[] payload = [4, 3, 2, 1];
        var capsule = new byte[payload.Length + 16];
        int written = CapsuleReader.WriteDatagram(capsule, payload);
        Assert.IsTrue(written > 0);
        await Http3Frame.WriteAsync(stream, Http3FrameType.Data, capsule.AsMemory(0, written), session.Token);
        await session.Connection.PingAsync(session.Token);

        var reader = new CapsuleReader();
        byte[]? echoed = null;
        var deadline = Environment.TickCount64 + 10_000;
        while (echoed is null && Environment.TickCount64 < deadline)
        {
            Http3Frame? frame = await Http3Frame.ReadAsync(stream, 64 * 1024, session.Token);
            if (frame is null)
            {
                break;
            }

            if (frame.Type == Http3FrameType.Data)
            {
                reader.Feed(frame.Payload.Span, span => echoed = span.ToArray());
            }

            frame.ReturnPayload();
        }

        Assert.IsNotNull(echoed);
        CollectionAssert.AreEqual(payload, echoed);
        Assert.IsTrue(echo.Received > 0);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConnectUdp_QuicDatagrams_InnerQuicMitmReachesOrigin()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
        }

        using var origin = new TestSuite();
        int httpsPort = origin.GetServer().HttpsListeningPort;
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
        using var proxy = StartExplicit(httpsPort, () => Interlocked.Increment(ref gets), () => Interlocked.Increment(ref responses));
        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        await using var session = await ManagedH3.ConnectAsync(endpoint.Port, h3Datagram: true);
        var path = $"/.well-known/masque/udp/localhost/{httpsPort}/";
        ManagedQuicStream stream = await session.OpenConnectUdpAsync(path);
        Assert.AreEqual(200, await session.ReadStatusAsync(stream));

        await using var shim = new DatagramShim(session, stream.Id);
        shim.Start();
        await using var inner = await QuicHttp3Client.ConnectAsync(shim.LocalEndPoint, "localhost");
        var response = await inner.SendAsync("GET", $"localhost:{httpsPort}", "/from-inner-quic");
        Assert.AreEqual(200, response.StatusCode);
        StringAssert.Contains(response.TextBody, "origin-ok");

        Assert.IsTrue(gets > 0, "BeforeRequest did not see the inner HTTP/3 request.");
        Assert.IsTrue(responses > 0, "BeforeResponse did not see the inner HTTP/3 response.");
        Assert.IsTrue(hits > 0, "The origin did not see the forwarded request.");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConnectUdp_QuicDatagrams_DecryptSslFalse_StaysOpaque()
    {
        using var echo = new UdpEcho();
        var innerGets = 0;
        using var proxy = StartExplicit(
            echo.Port,
            () => Interlocked.Increment(ref innerGets),
            () => { },
            decryptSsl: false);
        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        Assert.IsFalse(endpoint.DecryptSsl);
        Assert.IsTrue(endpoint.AcceptConnectUdp);
        var certificates = proxy.CertificateManager.CachedCertificateCount;

        await using var session = await ManagedH3.ConnectAsync(endpoint.Port, h3Datagram: true);
        var path = $"/.well-known/masque/udp/127.0.0.1/{echo.Port}/";
        ManagedQuicStream stream = await session.OpenConnectUdpAsync(path);
        Assert.AreEqual(200, await session.ReadStatusAsync(stream));

        var duringRelay = 0;
        proxy.BeforeRequest += (_, _) =>
        {
            Interlocked.Increment(ref duringRelay);
            return Task.CompletedTask;
        };

        var initial = new byte[1200];
        initial[0] = 0xC0;
        initial[1] = 0x11;
        initial[^1] = 0x5A;
        Assert.IsTrue(await session.SendUdpAsync(stream.Id, initial));
        byte[] echoedInitial = await session.ReceiveUdpAsync(stream.Id, TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(initial, echoedInitial);

        byte[] payload = [1, 2, 3, 4];
        Assert.IsTrue(await session.SendUdpAsync(stream.Id, payload));
        byte[] echoed = await session.ReceiveUdpAsync(stream.Id, TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(payload, echoed);

        Assert.IsTrue(echo.Received >= 2, "The UDP socket did not receive the opaque datagrams.");
        Assert.AreEqual(0, duringRelay, "QUIC datagrams fired BeforeRequest.");
        Assert.AreEqual(0, innerGets, "An inner request was decrypted.");
        Assert.AreEqual(certificates, proxy.CertificateManager.CachedCertificateCount);
    }

    private static ProxyServer StartTransparent(int echoPort, out int port)
    {
        using var testSuite = new TestSuite();
        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = testSuite.GetServer().HttpsListeningPort,
            AcceptConnectUdp = true,
        };
        var policy = quicEp.ConnectUdpHost.Options;
        policy.RequireAuth = false;
        policy.BlockPrivateTargets = false;
        policy.AllowedPorts = [echoPort];
        policy.IdleTimeout = TimeSpan.FromSeconds(15);

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            EnableRfc8441 = false,
            UseManagedQuicStack = true,
            AllowManagedStackUnderFips = true,
        };
        InstallTrust(proxy);
        proxy.AddEndPoint(quicEp);
        proxy.Start();
        port = quicEp.Port;
        return proxy;
    }

    private static ProxyServer StartExplicit(int allowedPort, Action onGet, Action onResponse, bool decryptSsl = true)
    {
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            UseManagedQuicStack = true,
            AllowManagedStackUnderFips = true,
        };
        InstallTrust(proxy);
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
                onResponse();
            }

            return Task.CompletedTask;
        };

        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl)
        {
            AcceptConnectUdp = true,
            EnableHttp3 = true,
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
        };
        endpoint.ConnectUdpHost.Options.RequireAuth = false;
        endpoint.ConnectUdpHost.Options.BlockPrivateTargets = false;
        endpoint.ConnectUdpHost.Options.AllowedPorts = [allowedPort];
        endpoint.ConnectUdpHost.Options.IdleTimeout = TimeSpan.FromSeconds(20);
        endpoint.BeforeTunnelConnectRequest += (_, e) =>
        {
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return proxy;
    }

    private static void InstallTrust(ProxyServer proxy)
    {
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
    }

    private sealed class UdpEcho : IDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource cancellation = new();

        public UdpEcho()
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _ = Task.Run(EchoAsync);
        }

        public int Port { get; }

        public int Received { get; private set; }

        public void Dispose()
        {
            cancellation.Cancel();
            socket.Dispose();
            cancellation.Dispose();
        }

        private async Task EchoAsync()
        {
            var buffer = new byte[2048];
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var received = await socket.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0), cancellation.Token);
                    Received++;
                    await socket.SendToAsync(
                        buffer.AsMemory(0, received.ReceivedBytes),
                        SocketFlags.None,
                        received.RemoteEndPoint,
                        cancellation.Token);
                }
            }
            catch (Exception)
            {
                // The socket close ends the echo.
            }
        }
    }

    private sealed class DatagramShim : IAsyncDisposable
    {
        private readonly ManagedH3 session;
        private readonly long streamId;
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource stop = new();
        private IPEndPoint? client;
        private Task? fromClient;
        private Task? toClient;

        internal DatagramShim(ManagedH3 session, long streamId)
        {
            this.session = session;
            this.streamId = streamId;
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
                // The connection close ends the datagram read.
            }

            stop.Dispose();
        }

        private async Task PumpFromClientAsync()
        {
            var buffer = new byte[65535];
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var received = await socket.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0), stop.Token);
                    client = (IPEndPoint)received.RemoteEndPoint;
                    await session.SendUdpAsync(streamId, buffer.AsMemory(0, received.ReceivedBytes), stop.Token);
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
                    byte[] udp = await session.ReceiveUdpAsync(streamId, TimeSpan.FromSeconds(30), stop.Token);
                    if (client is null)
                    {
                        continue;
                    }

                    socket.SendTo(udp, client);
                }
            }
            catch (Exception)
            {
                // The tunnel read ends with the test.
            }
        }
    }

    private sealed class ManagedH3 : IAsyncDisposable
    {
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(25));

        private ManagedH3(ManagedQuicConnection connection)
        {
            Connection = connection;
            _ = DrainPeerAsync();
        }

        internal ManagedQuicConnection Connection { get; }

        internal CancellationToken Token => lifetime.Token;

        internal static async Task<ManagedH3> ConnectAsync(int port, bool h3Datagram)
        {
            var connection = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                HandshakeTimeout = TimeSpan.FromSeconds(10),
                MaxDatagramFrameSize = 65535,
                MaxInboundUnidirectionalStreams = 8,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                        cert != null && TestCertificateAuthority.Validate(cert, errors),
                },
            });
            var session = new ManagedH3(connection);
            await session.WriteControlAsync(h3Datagram);
            return session;
        }

        internal async Task<ManagedQuicStream> OpenConnectUdpAsync(string path)
        {
            ManagedQuicStream stream = await Connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, Token);
            var headers = new List<(string Name, string Value)>
            {
                (":method", "CONNECT"),
                (":protocol", "connect-udp"),
                (":scheme", "https"),
                (":authority", "localhost"),
                (":path", path),
                ("capsule-protocol", "?1"),
            };
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), Token);
            await Connection.PingAsync(Token);
            return stream;
        }

        internal async Task<int> ReadStatusAsync(ManagedQuicStream stream)
        {
            Http3Frame? frame = await Http3Frame.ReadAsync(stream, 64 * 1024, Token);
            if (frame is null || frame.Type != Http3FrameType.Headers)
            {
                throw new AssertFailedException("Expected response HEADERS.");
            }

            List<(string Name, string Value)> decoded = QpackDecoder.Decode(frame.Payload.Span);
            frame.ReturnPayload();
            foreach ((string name, string value) in decoded)
            {
                if (name == ":status" && int.TryParse(value, out int code))
                {
                    return code;
                }
            }

            return 0;
        }

        internal Task<bool> SendUdpAsync(long streamId, ReadOnlyMemory<byte> udp, CancellationToken cancellationToken = default)
        {
            CancellationToken token = cancellationToken == default ? Token : cancellationToken;
            return SendUdpCoreAsync(streamId, udp, token);
        }

        internal async Task<byte[]> ReceiveUdpAsync(long streamId, TimeSpan budget, CancellationToken cancellationToken = default)
        {
            CancellationToken token = cancellationToken == default ? Token : cancellationToken;
            var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(2));
                ReadOnlyMemory<byte> datagram;
                try
                {
                    datagram = await Connection.ReceiveDatagramAsync(wait.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    continue;
                }

                if (Http3QuicDatagramChannel.TryDecode(datagram.Span, out long id, out ReadOnlySpan<byte> udp) && id == streamId)
                {
                    return udp.ToArray();
                }
            }

            throw new AssertFailedException("Timed out waiting for an HTTP/3 datagram.");
        }

        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            await Connection.DisposeAsync();
            lifetime.Dispose();
        }

        private async Task<bool> SendUdpCoreAsync(long streamId, ReadOnlyMemory<byte> udp, CancellationToken token)
        {
            byte[] encoded = Http3QuicDatagramChannel.Encode(streamId, udp.Span);
            for (int attempt = 0; attempt < 8 && !token.IsCancellationRequested; attempt++)
            {
                try
                {
                    await Connection.SendDatagramAsync(encoded, token);
                    return true;
                }
                catch (ArgumentOutOfRangeException)
                {
                    await Task.Delay(20, token);
                }
            }

            return false;
        }

        private async Task WriteControlAsync(bool h3Datagram)
        {
            ManagedQuicStream control = await Connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, Token);
            var type = new byte[8];
            int count = Http3VarInt.Write(type, Http3StreamType.Control);
            await control.WriteAsync(type.AsMemory(0, count), Token);
            var settings = new Http3Settings();
            settings.SetMaxFieldSectionSize(16384);
            if (h3Datagram)
            {
                settings.SetEnableH3Datagram(true);
            }

            await Http3Frame.WriteAsync(control, Http3FrameType.Settings, settings.Serialize(), Token);
            await Connection.PingAsync(Token);
        }

        private async Task DrainPeerAsync()
        {
            try
            {
                while (!Token.IsCancellationRequested)
                {
                    ManagedQuicStream inbound = await Connection.AcceptInboundUnidirectionalStreamAsync(Token);
                    _ = DrainOneAsync(inbound);
                }
            }
            catch (Exception)
            {
                // The connection close ends the accept.
            }
        }

        private async Task DrainOneAsync(ManagedQuicStream stream)
        {
            var buffer = new byte[1024];
            try
            {
                while (!Token.IsCancellationRequested)
                {
                    int count = await stream.ReadAsync(buffer, Token);
                    if (count == 0)
                    {
                        return;
                    }
                }
            }
            catch (Exception)
            {
                // The stream ends with the connection.
            }
        }
    }
}
