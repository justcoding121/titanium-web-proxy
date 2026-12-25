#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Collections.Generic;
using System.IO;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

/// <summary>
/// H3 to HTTPS HTTP/1.1 when the origin certificate is accepted only by
/// <see cref="ProxyServer.ServerCertificateValidationCallback"/>.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class Commit9LH3TlsTests
{
    [TestMethod]
    [Timeout(40_000)]
    public async Task FlatRunnerAndFlatForwardBothReturn200ForAnUntrustedOrigin()
    {
        using var certificate = CreateLocalhostCertificate();
        await using var origin = await HttpsOrigin.Start(certificate);
        using var proxy = new ProxyServer(false, false, false);
        Assert.IsFalse(proxy.IgnoreServerCertificateErrors);
        Assert.IsFalse(proxy.HasClientCertificateSelectionCallback);
        Task SelectClient(object sender, CertificateSelectionEventArgs args) => Task.CompletedTask;
        proxy.ClientCertificateSelectionCallback += SelectClient;
        Assert.IsTrue(proxy.HasClientCertificateSelectionCallback);
        proxy.ClientCertificateSelectionCallback -= SelectClient;
        Assert.IsFalse(proxy.HasClientCertificateSelectionCallback);
        var callbacks = 0;
        SslPolicyErrors seen = SslPolicyErrors.None;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            Interlocked.Increment(ref callbacks);
            seen |= args.SslPolicyErrors;
            args.IsValid = true;
            return Task.CompletedTask;
        };

        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "localhost", "127.0.0.1", origin.Port,
            new IPEndPoint(IPAddress.Loopback, origin.Port), new IPEndPoint(IPAddress.Loopback, 9));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        var client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var connection = Http3Connection.CreateForTest(
            new LoopbackConnection(), endpoint, auth, proxy, NullLogger.Instance, cts.Token, client);

        long completions = H3FlatRequestRunner.Completions;
        var sink = new MemoryStream();
        await WriteHeaders(sink);
        sink.Position = 0;
        connection.DispatchForTest(new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true), cts.Token);
        await connection.DrainBackgroundForTest();
        string runnerBody = Encoding.ASCII.GetString(sink.ToArray());
        Assert.IsTrue(runnerBody.Contains("ok-tls", StringComparison.Ordinal), runnerBody);
        Assert.AreEqual(completions + 1, H3FlatRequestRunner.Completions);
        Assert.IsTrue(callbacks > 0);
        Assert.AreNotEqual(SslPolicyErrors.None, seen);
        StringAssert.Contains(origin.LastRequest, "GET / HTTP/1.1");
        StringAssert.Contains(origin.LastRequest, "host: localhost");

        var forwardSink = new MemoryStream();
        var respond = new Http3QuicStream(forwardSink, requiresExplicitFlush: false);
        await Http3OriginBridge.ForwardOverTcpFlatAsync(
            endpoint, "GET", "localhost", "/", true, new List<(string, string)>(), null,
            proxy, NullLogger.Instance, cts.Token, qpackContext: null,
            new QuicClientConnection(proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12346)),
            auth, respond);
        string forwardBody = Encoding.ASCII.GetString(forwardSink.ToArray());
        Assert.IsTrue(forwardBody.Contains("ok-tls", StringComparison.Ordinal), forwardBody);
        Assert.IsTrue(callbacks > 1);
        StringAssert.Contains(origin.LastRequest, "host: localhost");
        Assert.IsFalse(proxy.IgnoreServerCertificateErrors);
    }

    private static async Task WriteHeaders(Stream stream)
    {
        var fields = new List<(string Name, string Value)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", "localhost"),
            (":path", "/"),
        };
        byte[] block = QpackEncoder.Encode(fields);
        var framed = new MemoryStream();
        await Http3Frame.WriteAsync(framed, Titanium.Web.Proxy.Http3.Http3FrameType.Headers, block, CancellationToken.None);
        framed.Position = 0;
        await stream.WriteAsync(framed.ToArray());
    }

    private static X509Certificate2 CreateLocalhostCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        byte[] pfx = created.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private sealed class HttpsOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;

        private HttpsOrigin(TcpListener listener, X509Certificate2 certificate, int port)
        {
            _listener = listener;
            _certificate = certificate;
            Port = port;
            _accept = AcceptLoop();
        }

        public int Port { get; }

        public string LastRequest { get; private set; } = string.Empty;

        public static Task<HttpsOrigin> Start(X509Certificate2 certificate)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            return Task.FromResult(new HttpsOrigin(listener, certificate, port));
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _accept;
            }
            catch (Exception)
            {
                // The accept loop ends when the listener stops.
            }

            _stop.Dispose();
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                try
                {
                    await ServeAsync(client);
                }
                catch (Exception)
                {
                    client.Dispose();
                }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            await using (var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                }, _stop.Token);
                var buffer = new byte[4096];
                int count = 0;
                while (count < buffer.Length)
                {
                    int read = await ssl.ReadAsync(buffer.AsMemory(count), _stop.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    count += read;
                    if (buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8) >= 0)
                    {
                        break;
                    }
                }

                LastRequest = Encoding.ASCII.GetString(buffer, 0, count);
                byte[] response = "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nok-tls"u8.ToArray();
                await ssl.WriteAsync(response, _stop.Token);
            }
        }
    }

    private sealed class LoopbackConnection : IHttp3QuicConnection
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public bool SupportsDatagrams => false;

        public long PeerMaxDatagramFrameSize => 0;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }
}
#pragma warning restore CA1416
#pragma warning restore TWP001
