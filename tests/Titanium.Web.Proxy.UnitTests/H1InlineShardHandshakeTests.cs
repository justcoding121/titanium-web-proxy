using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class H1InlineShardHandshakeTests
{
    private static bool IsLinux => OperatingSystem.IsLinux();

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsServerHandshake_OffersSocketBeforeComplete_AndResumesSecondConnection()
    {
        using var cert = CreateCert();
        using var tickets = new MemoryTicketProtector();
        using var cache = new MemoryTlsSessionCache();
        var serverOptions = new SslServerAuthenticationOptions
        {
            ServerCertificate = cert,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            EnabledSslProtocols = SslProtocols.Tls13,
        };
        var streamOptions = new TlsStreamOptions { Tickets = tickets };

        await using var first = await LoopbackExchange.StartAsync(cert, cache, serverOptions, streamOptions,
            expectResumption: false);
        await using var second = await LoopbackExchange.StartAsync(cert, cache, serverOptions, streamOptions,
            expectResumption: true);

        Assert.IsTrue(first.SawClientHelloPending, "the server must emit its flight from the first record alone");
        Assert.IsTrue(first.Completed, "the first client handshake must finish on the driver");
        Assert.IsTrue(second.Completed, "the second client handshake must finish on the driver");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ShardListener_OffersAcceptedSocketBeforeHandshake_AndResumedRequestSucceeds()
    {
        if (!IsLinux)
        {
            Assert.Inconclusive("The epoll shard handshake runs only on Linux.");
            return;
        }

        using var cert = CreateCert();
        await using var origin = await KeepAliveOrigin.Start();
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = true,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            H1InlineReactor.ResetCounters();
            using var cache = new MemoryTlsSessionCache();
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                EnabledSslProtocols = SslProtocols.Tls13,
            };

            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
                Assert.IsTrue(await WaitFor(() => H1InlineReactor.HandshakesStarted, 1),
                    "the accepted socket must reach the shard before any ClientHello is sent");
                await using var tls = new TlsStream(tcp.GetStream(), new TlsStreamOptions { SessionCache = cache });
                await tls.AuthenticateAsClientAsync(options);
                Assert.AreEqual("ok", await SendAndReadAsync(tls));
            }

            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
                Assert.IsTrue(await WaitFor(() => H1InlineReactor.HandshakesStarted, 2),
                    "the second accepted socket must also reach the shard before its handshake");
                await using var tls = new TlsStream(tcp.GetStream(), new TlsStreamOptions { SessionCache = cache });
                await tls.AuthenticateAsClientAsync(options);
                Assert.IsTrue(tls.AcceptedResumption, "the second connection must resume the TLS session");
                Assert.AreEqual("ok", await SendAndReadAsync(tls));
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2),
                "both requests must be relayed on the inline path");
            Assert.AreEqual(0, H1InlineReactor.Handoffs, "neither request needs the session path");
        }
        finally
        {
            proxy.Stop();
        }
    }

    private const int HandshakeClientDescriptor = 10;

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandshakeAdmission_ReleasedAfterSuccessfulHandoffAndRelayClose()
    {
        using var cert = CreateCert();
        using var tickets = new MemoryTicketProtector();
        using var cache = new MemoryTlsSessionCache();
        TlsServerHandshake handshake =
            await CreateCompletedHandshakeAsync(CreateServerOptions(cert), tickets, cache);
        var kernel = new HandshakeKernel();
        var sink = new RecordingHandshakeSink();
        using var proxy = CreateProxy();
        var target = CreateTarget(proxy);
        try
        {
            Assert.IsTrue(proxy.TryAdmitInlineClient(target.EndPoint));
            AssertAdmission(proxy, target, 1);
            var connection = new H1InlineHandshakeConnection(kernel, proxy, target, sink,
                HandshakeClientDescriptor, handshake);
            Assert.IsTrue(connection.Register());

            connection.OnEvent(HandshakeClientDescriptor, H1InlineReady.Read);

            Assert.AreEqual(1, sink.CompletedCount);
            Assert.IsNotNull(sink.Handoff);
            Assert.AreEqual(1, kernel.ReleaseCalls);
            Assert.AreEqual(0, kernel.CloseCalls, "a successful handoff leaves the descriptor to its new owner");
            AssertAdmission(proxy, target, 1);

            sink.Handoff!.DisposeKeys();
            proxy.ReleaseInlineClient(target.EndPoint);
            AssertAdmission(proxy, target, 0);
        }
        finally
        {
            handshake.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void HandshakeAdmission_ReleasedWhenClosedBeforeCompletion()
    {
        using var cert = CreateCert();
        using var tickets = new MemoryTicketProtector();
        using var handshake = new TlsServerHandshake(new TlsStreamOptions { Tickets = tickets },
            CreateServerOptions(cert));
        var kernel = new HandshakeKernel();
        var sink = new RecordingHandshakeSink();
        using var proxy = CreateProxy();
        var target = CreateTarget(proxy);

        Assert.IsTrue(proxy.TryAdmitInlineClient(target.EndPoint));
        AssertAdmission(proxy, target, 1);
        var connection = new H1InlineHandshakeConnection(kernel, proxy, target, sink,
            HandshakeClientDescriptor, handshake);
        Assert.IsTrue(connection.Register());

        connection.OnEvent(HandshakeClientDescriptor, H1InlineReady.Closed);

        Assert.AreEqual(1, sink.ClosedCount);
        Assert.AreEqual(0, sink.CompletedCount);
        Assert.AreEqual(1, kernel.CloseCalls);
        Assert.AreEqual(0, kernel.ReleaseCalls);
        AssertAdmission(proxy, target, 0);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandshakeAdmission_ReleasedWhenHandoffThrows()
    {
        using var cert = CreateCert();
        using var tickets = new MemoryTicketProtector();
        using var cache = new MemoryTlsSessionCache();
        TlsServerHandshake handshake =
            await CreateCompletedHandshakeAsync(CreateServerOptions(cert), tickets, cache);
        var kernel = new HandshakeKernel();
        bool threw = false;
        var sink = new RecordingHandshakeSink(_ =>
        {
            threw = true;
            throw new InvalidOperationException("forced handoff failure");
        });
        using var proxy = CreateProxy();
        var target = CreateTarget(proxy);
        try
        {
            Assert.IsTrue(proxy.TryAdmitInlineClient(target.EndPoint));
            AssertAdmission(proxy, target, 1);
            var connection = new H1InlineHandshakeConnection(kernel, proxy, target, sink,
                HandshakeClientDescriptor, handshake);
            Assert.IsTrue(connection.Register());

            connection.OnEvent(HandshakeClientDescriptor, H1InlineReady.Read);

            Assert.IsTrue(threw, "the completed handshake must reach the handoff");
            Assert.AreEqual(1, sink.CompletedCount);
            Assert.AreEqual(1, kernel.ReleaseCalls);
            Assert.AreEqual(1, kernel.CloseCalls, "a failed handoff must close the client descriptor");
            AssertAdmission(proxy, target, 0);
        }
        finally
        {
            handshake.Dispose();
        }
    }

    private static ProxyServer CreateProxy() =>
        new(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };

    private static H1InlineRelayTarget CreateTarget(ProxyServer proxy)
    {
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, 8080, lane);
        return new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
    }

    private static SslServerAuthenticationOptions CreateServerOptions(X509Certificate2 cert) =>
        new()
        {
            ServerCertificate = cert,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            EnabledSslProtocols = SslProtocols.Tls13,
        };

    private static void AssertAdmission(ProxyServer proxy, H1InlineRelayTarget target, int expected)
    {
        Assert.AreEqual(expected, proxy.InlineAdmittedConnectionCount, "inline admission count");
        Assert.AreEqual(expected, proxy.AdmittedClientConnectionCount, "global admission count");
        Assert.AreEqual(expected, target.EndPoint.AdmittedClientCount, "endpoint admission count");
    }

    private static async Task<TlsServerHandshake> CreateCompletedHandshakeAsync(
        SslServerAuthenticationOptions serverOptions, MemoryTicketProtector tickets, MemoryTlsSessionCache cache)
    {
        var streamOptions = new TlsStreamOptions { Tickets = tickets };
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient? client = null;
        TcpClient? server = null;
        TlsStream? clientTls = null;
        TlsServerHandshake? handshake = null;
        bool returned = false;
        try
        {
            client = new TcpClient();
            Task connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            server = await listener.AcceptTcpClientAsync();
            await connect;

            clientTls = new TlsStream(client.GetStream(), new TlsStreamOptions { SessionCache = cache });
            handshake = new TlsServerHandshake(streamOptions, serverOptions);
            Task auth = clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                EnabledSslProtocols = SslProtocols.Tls13,
            });

            var buffer = new byte[16384];
            NetworkStream stream = server.GetStream();
            while (!handshake.IsCompleted)
            {
                WriteOutput(handshake, stream);
                int read = await stream.ReadAsync(buffer);
                Assert.IsTrue(read > 0, "the client handshake must make progress");
                handshake.Advance(buffer.AsSpan(0, read));
                Assert.IsFalse(handshake.IsFailed, $"handshake failed with alert {handshake.LastAlert}");
            }

            WriteOutput(handshake, stream);
            handshake.ClearOutput();
            await auth.WaitAsync(TimeSpan.FromSeconds(10));
            returned = true;
            return handshake;
        }
        finally
        {
            if (!returned)
            {
                handshake?.Dispose();
            }

            if (clientTls is not null)
            {
                await clientTls.DisposeAsync();
            }

            client?.Dispose();
            server?.Dispose();
            listener.Stop();
        }
    }

    private static void WriteOutput(TlsServerHandshake handshake, NetworkStream stream)
    {
        if (handshake.Output.Length > 0)
        {
            stream.Write(handshake.Output);
            stream.Flush();
        }
    }

    private static async Task<string> SendAndReadAsync(TlsStream tls)
    {
        await tls.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        await tls.FlushAsync();
        var data = new List<byte>();
        var buffer = new byte[1024];
        while (true)
        {
            int read = await tls.ReadAsync(buffer);
            if (read == 0)
            {
                break;
            }

            data.AddRange(buffer.AsSpan(0, read).ToArray());
            string text = Encoding.ASCII.GetString(data.ToArray());
            int head = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (head >= 0 && text[(head + 4)..].StartsWith("ok", StringComparison.Ordinal))
            {
                return "ok";
            }
        }

        return Encoding.ASCII.GetString(data.ToArray());
    }

    private static async Task<bool> WaitFor(Func<long> value, long expected, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (value() >= expected)
            {
                return true;
            }

            await Task.Delay(10);
        }

        return value() >= expected;
    }

    private static X509Certificate2 CreateCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable);
    }

    private sealed class HandshakeKernel : IH1InlineKernel
    {
        private static readonly byte[] Input = [0];

        internal int ReleaseCalls;
        internal int CloseCalls;
        internal int SendCalls;
        internal int RecvCalls;

        public bool WriteInterestIsOneShot => false;

        public int SendFlags => 0;

        public int PeekFlags => 0;

        public int RecvFlags => 0;

        public bool RegisterRead(int descriptor) => true;

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted) => true;

        public void Detach(H1InlineConnection connection, int client, int origin)
        {
        }

        public void Release(int descriptor) => ReleaseCalls++;

        public void ShutdownWrite(int descriptor)
        {
        }

        public bool SetLinger(int descriptor, int seconds) => true;

        public void Attach(H1InlineConnection connection, int client, int origin)
        {
        }

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
            true;

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
        {
            RecvCalls++;
            if (buffer.IsEmpty)
            {
                return new H1InlineIoResult(0, 0);
            }

            Input.AsSpan().CopyTo(buffer);
            return new H1InlineIoResult(Input.Length, 0);
        }

        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags)
        {
            SendCalls++;
            return new H1InlineIoResult(buffer.Length, 0);
        }

        public int Close(int descriptor)
        {
            CloseCalls++;
            return 0;
        }
    }

    private sealed class RecordingHandshakeSink : IH1InlineHandshakeSink
    {
        private readonly Action<H1InlineTlsHandoff>? _onCompleted;

        internal RecordingHandshakeSink(Action<H1InlineTlsHandoff>? onCompleted = null)
        {
            _onCompleted = onCompleted;
        }

        internal int CompletedCount { get; private set; }

        internal int ClosedCount { get; private set; }

        internal H1InlineTlsHandoff? Handoff { get; private set; }

        public void HandshakeCompleted(int client, H1InlineTlsHandoff handoff)
        {
            CompletedCount++;
            Handoff = handoff;
            _onCompleted?.Invoke(handoff);
        }

        public void HandshakeClosed(int client, H1InlineHandshakeConnection connection) => ClosedCount++;
    }

    private sealed class LoopbackExchange : IAsyncDisposable
    {
        private readonly TcpClient _client;
        private readonly TcpClient _server;
        private readonly TlsStream _clientTls;
        private readonly TlsServerHandshake _handshake;

        private LoopbackExchange(TcpClient client, TcpClient server, TlsStream clientTls,
            TlsServerHandshake handshake)
        {
            _client = client;
            _server = server;
            _clientTls = clientTls;
            _handshake = handshake;
        }

        internal bool SawClientHelloPending { get; private set; }

        internal bool Completed { get; private set; }

        internal static async Task<LoopbackExchange> StartAsync(X509Certificate2 cert, MemoryTlsSessionCache cache,
            SslServerAuthenticationOptions serverOptions, TlsStreamOptions streamOptions, bool expectResumption)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var client = new TcpClient();
                Task connect = client.ConnectAsync(IPAddress.Loopback,
                    ((IPEndPoint)listener.LocalEndpoint).Port);
                TcpClient server = await listener.AcceptTcpClientAsync();
                await connect;

                var clientTls = new TlsStream(client.GetStream(), new TlsStreamOptions { SessionCache = cache });
                var handshake = new TlsServerHandshake(streamOptions, serverOptions);
                Task auth = clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                });

                var exchange = new LoopbackExchange(client, server, clientTls, handshake);
                await exchange.DriveAsync(auth);
                Assert.AreEqual(expectResumption, handshake.AcceptedResumption,
                    $"resumption mismatch for expect={expectResumption}");
                return exchange;
            }
            finally
            {
                listener.Stop();
            }
        }

        private async Task DriveAsync(Task auth)
        {
            var buffer = new byte[16384];
            NetworkStream stream = _server.GetStream();
            bool sawHello = false;
            while (!Completed)
            {
                WriteOutput(stream);
                int read = await stream.ReadAsync(buffer);
                if (read == 0)
                {
                    break;
                }

                _handshake.Advance(buffer.AsSpan(0, read));
                if (!sawHello && _handshake.Output.Length > 0)
                {
                    sawHello = true;
                    SawClientHelloPending = !_handshake.IsCompleted;
                }

                if (_handshake.IsFailed)
                {
                    Assert.Fail($"handshake failed with alert {_handshake.LastAlert}");
                }

                if (_handshake.IsCompleted)
                {
                    WriteOutput(stream);
                    Completed = true;
                    break;
                }
            }

            await auth.WaitAsync(TimeSpan.FromSeconds(10));
            using var cts = new CancellationTokenSource(200);
            try
            {
                int drained = await _clientTls.ReadAsync(new byte[16], cts.Token);
                _ = drained;
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void WriteOutput(NetworkStream stream)
        {
            if (_handshake.Output.Length > 0)
            {
                stream.Write(_handshake.Output);
                stream.Flush();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _clientTls.DisposeAsync();
            _handshake.Dispose();
            _client.Dispose();
            _server.Dispose();
        }
    }

    private sealed class KeepAliveOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = new();
        private readonly Task _loop;

        private KeepAliveOrigin()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        internal int Port { get; }

        internal static Task<KeepAliveOrigin> Start() => Task.FromResult(new KeepAliveOrigin());

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_clients)
                    {
                        _clients.Add(client);
                    }

                    _ = HandleAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var head = new List<byte>();
                var scratch = new byte[1024];
                while (true)
                {
                    int read = await stream.ReadAsync(scratch, _stop.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    head.AddRange(scratch.AsSpan(0, read).ToArray());
                    if (Encoding.ASCII.GetString(head.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        byte[] response = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
                        await stream.WriteAsync(response, _stop.Token);
                        await stream.FlushAsync(_stop.Token);
                        head.Clear();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                           or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
            {
                foreach (TcpClient client in _clients)
                {
                    client.Dispose();
                }
            }

            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }

            _stop.Dispose();
        }
    }
}
