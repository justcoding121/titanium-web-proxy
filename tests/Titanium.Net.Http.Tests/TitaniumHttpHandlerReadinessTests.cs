using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Tls;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class TitaniumHttpHandlerReadinessTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task FipsModeRefusesSendUntilTheHandlerAllowsIt()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE");
        FipsEnvironment.Use(new EnabledFipsProbe());
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", null);
            await using MiniServer server = await MiniServer.StartAsync(static app => app.MapGet("/hello", () => Results.Text("ok")));
            using TitaniumHttpHandler handler = Handler(allowFips: false);
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            using HttpRequestMessage blocked = Get(server, "/hello");
            NotSupportedException denied = await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await client.SendAsync(blocked));
            StringAssert.Contains(denied.Message, "AllowManagedStackUnderFips");
            StringAssert.Contains(denied.Message, "TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1");

            PlatformTls.RequireTls13();
            handler.AllowManagedStackUnderFips = true;
            using HttpRequestMessage allowed = Get(server, "/hello");
            using HttpResponseMessage response = await client.SendAsync(allowed);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
            Assert.AreSame(allowed, response.RequestMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", previous);
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11TimeoutCancelsASlowResponseBody()
    {
        TaskCompletionSource headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MiniServer server = await MiniServer.StartAsync(app => app.MapGet("/slow", async context =>
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("o");
            await context.Response.Body.FlushAsync();
            headers.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        }));
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
        using HttpRequestMessage request = Get(server, "/slow");
        await AssertSlowBodyTimesOutAsync(client, request, headers.Task);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3TimeoutCancelsASlowResponseBody()
    {
        using X509Certificate2 certificate = CreateCertificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        TaskCompletionSource headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/slow")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request);
        ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Task stalled = StallHttp3BodyAsync(server, headers, release.Task, cancel.Token);
        try
        {
            long started = Environment.TickCount64;
            await headers.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
            Assert.IsTrue(Environment.TickCount64 - started < 12000);
        }
        finally
        {
            release.TrySetResult();
            await server.DisposeAsync();
            try
            {
                await stalled.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ConcurrentRequestsStayWithinTheConnectionCap()
    {
        int connections = 0;
        await using MiniServer server = await MiniServer.StartAsync(
            static app => app.MapGet("/hello", () => Results.Text("ok")),
            () => Interlocked.Increment(ref connections));
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        handler.MaxConnectionsPerServer = 2;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<string>[] bodies = new Task<string>[8];
        for (int i = 0; i < bodies.Length; i++)
        {
            bodies[i] = ReadAsync(client, Get(server, "/hello"));
        }

        string[] text = await Task.WhenAll(bodies);
        foreach (string body in text)
        {
            Assert.AreEqual("ok", body);
        }

        Assert.IsTrue(connections is > 0 and <= 2, connections.ToString(CultureInfo.InvariantCulture));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ConcurrentRequestsShareOneConnection()
    {
        using X509Certificate2 certificate = CreateCertificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> extra = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        handler.MaxConnectionsPerServer = 1;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        Task<string>[] bodies = new Task<string>[8];
        for (int i = 0; i < bodies.Length; i++)
        {
            bodies[i] = ReadAsync(client, new HttpRequestMessage(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version30,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            });
        }

        ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        for (int i = 0; i < bodies.Length; i++)
        {
            await ReplyAsync(server, "ok"u8.ToArray(), null, cancel.Token);
        }

        string[] text = await Task.WhenAll(bodies);
        foreach (string body in text)
        {
            Assert.AreEqual("ok", body);
        }

        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            await extra.WaitAsync(extraLimit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(extra.IsCompletedSuccessfully);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DecompressesGzip()
    {
        await AssertHttp3DecompressesAsync("gzip", EncodeGzip("hello"u8.ToArray()), DecompressionMethods.GZip);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DecompressesBrotli()
    {
        await AssertHttp3DecompressesAsync("br", EncodeBrotli("hello"u8.ToArray()), DecompressionMethods.Brotli);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3OrLowerFallsBackThroughTheProxy()
    {
        await AssertHttp3UsesTheProxyAsync(HttpVersionPolicy.RequestVersionOrLower);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3OrHigherFallsBackThroughTheProxy()
    {
        await AssertHttp3UsesTheProxyAsync(HttpVersionPolicy.RequestVersionOrHigher);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3UseProxyFalseReachesTheOrigin()
    {
        await AssertDirectHttp3Async(bypassLocal: false, useProxy: false);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3BypassOnLocalReachesTheOrigin()
    {
        await AssertDirectHttp3Async(bypassLocal: true, useProxy: true);
    }

    private static async Task AssertHttp3DecompressesAsync(string encoding, byte[] payload, DecompressionMethods methods)
    {
        using X509Certificate2 certificate = CreateCertificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        handler.AutomaticDecompression = methods;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/packed")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        string? accept = await ReplyAsync(server, payload, encoding, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse(response.Content.Headers.Contains("Content-Encoding"));
        Assert.IsFalse(response.Content.Headers.Contains("Content-Length"));
        Assert.AreEqual("hello", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.IsTrue(accept?.Contains(encoding, StringComparison.OrdinalIgnoreCase) ?? false, accept);
        Assert.AreEqual(3, response.Version.Major);
        await server.DisposeAsync();
    }

    private static async Task AssertHttp3UsesTheProxyAsync(HttpVersionPolicy policy)
    {
        int connections = 0;
        await using OriginWithUdpProbe origin = await StartOriginWithUdpProbeAsync(
            () => Interlocked.Increment(ref connections));
        MiniServer server = origin.Server;
        Socket udp = origin.Udp;
        // A refused attempt may have started an origin before it gave up, so count from this one.
        Volatile.Write(ref connections, 0);
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + ((IPEndPoint)proxy.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = policy,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxy.AcceptTcpClientAsync(cancel.Token);
        Task tunnel = TunnelAsync(accepted, server.Port, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxied", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreEqual(1, Volatile.Read(ref connections));
        Assert.IsFalse(DatagramArrived(udp));
        await cancel.CancelAsync();
        try
        {
            await tunnel.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
    }

    /// <summary>
    ///     Starts a loopback HTTPS origin on a UDP-bindable port and keeps the UDP probe bound to that
    ///     same port number, retrying while Windows refuses it.
    /// </summary>
    /// <remarks>
    ///     A TCP-only ephemeral port can land in a Windows excluded/reserved range (Hyper-V / WinNAT),
    ///     where binding the same number over UDP fails with WSAEACCES (10013). Pick the port by binding
    ///     a UDP socket to loopback port 0 first, keep that socket bound as the probe, and start the
    ///     origin on the same port number. TCP and UDP are separate namespaces, so the origin's TCP
    ///     listener does not conflict with the held UDP probe. The retry stays as a safety net for a
    ///     TCP port that is already in use.
    /// </remarks>
    private static async Task<OriginWithUdpProbe> StartOriginWithUdpProbeAsync(Action onConnection, int maxAttempts = 20)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                int port = ((IPEndPoint)udp.LocalEndPoint!).Port;
                MiniServer server = await MiniServer.StartAsync(
                    static app => app.MapGet("/hello", () => Results.Text("proxied")),
                    onConnection,
                    port);
                return new OriginWithUdpProbe(server, udp);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                last = ex;
                udp.Dispose();
            }
            catch
            {
                udp.Dispose();
                throw;
            }
        }

        throw new AssertFailedException(
            $"Could not bind a UDP probe on the origin's loopback port after {maxAttempts} attempts." +
            (last is null ? string.Empty : $" Last error: {last.GetType().Name}: {last.Message}"));
    }

    /// <summary>An HTTPS origin and the UDP probe bound to its port number, owned together.</summary>
    private sealed class OriginWithUdpProbe(MiniServer server, Socket udp) : IAsyncDisposable
    {
        public MiniServer Server { get; } = server;

        public Socket Udp { get; } = udp;

        public async ValueTask DisposeAsync()
        {
            Udp.Dispose();
            await Server.DisposeAsync();
        }
    }

    private static async Task AssertDirectHttp3Async(bool bypassLocal, bool useProxy)
    {
        using X509Certificate2 certificate = CreateCertificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler(allowFips: true);
        handler.UseProxy = useProxy;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + ((IPEndPoint)proxy.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture))
        {
            BypassProxyOnLocal = bypassLocal,
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        await ReplyAsync(server, "ok"u8.ToArray(), null, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
        using CancellationTokenSource extra = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extra.CancelAfter(TimeSpan.FromMilliseconds(300));
        bool proxyAccepted = false;
        try
        {
            using TcpClient proxyClient = await proxy.AcceptTcpClientAsync(extra.Token);
            proxyAccepted = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(proxyAccepted);
        await server.DisposeAsync();
    }

    private static async Task AssertSlowBodyTimesOutAsync(HttpClient client, HttpRequestMessage request, Task headers)
    {
        long started = Environment.TickCount64;
        Task<HttpResponseMessage> pending = client.SendAsync(request);
        await headers.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
        Assert.IsTrue(Environment.TickCount64 - started < 12000);
    }

    private static async Task<string> ReadAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        {
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
    }

    private static HttpRequestMessage Get(MiniServer server, string path) =>
        new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + path)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

    private static TitaniumHttpHandler Handler(bool allowFips) 
    {
        TitaniumHttpHandler handler = new()
        {
            AllowManagedStackUnderFips = allowFips,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        return handler;
    }

    private static async Task<ManagedQuicListener> ListenAsync(X509Certificate2 certificate)
    {
        return await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            AllowManagedStackUnderFips = true,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                AllowManagedStackUnderFips = true,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
    }

    private static async Task StallHttp3BodyAsync(
        ManagedQuicConnection server,
        TaskCompletionSource headers,
        Task release,
        CancellationToken cancellationToken)
    {
        ManagedQuicStream request = await server.AcceptInboundStreamAsync(cancellationToken);
        await DrainAsync(request, cancellationToken);
        await WriteFrameAsync(request, Http3FrameType.Headers, QpackEncoder.Encode([(":status", "200")]), cancellationToken);
        await WriteFrameAsync(request, Http3FrameType.Data, [1], cancellationToken);
        headers.TrySetResult();
        await release.WaitAsync(cancellationToken);
    }

    private static async Task<string?> ReplyAsync(ManagedQuicConnection server, byte[] payload, string? encoding, CancellationToken cancellationToken)
    {
        ManagedQuicStream request = await server.AcceptInboundStreamAsync(cancellationToken);
        string? accept = await ReadAcceptEncodingAsync(request, cancellationToken);
        var fields = new List<(string Name, string Value)> { (":status", "200") };
        if (encoding is not null)
        {
            fields.Add(("content-encoding", encoding));
            fields.Add(("content-type", "text/plain"));
            fields.Add(("content-length", payload.Length.ToString(CultureInfo.InvariantCulture)));
        }

        await WriteFrameAsync(request, Http3FrameType.Headers, QpackEncoder.Encode(fields), cancellationToken);
        if (payload.Length > 0)
        {
            await WriteFrameAsync(request, Http3FrameType.Data, payload, cancellationToken);
        }

        await request.CompleteWritesAsync(cancellationToken);
        return accept;
    }

    private static async Task<string?> ReadAcceptEncodingAsync(Stream stream, CancellationToken cancellationToken)
    {
        string? accept = null;
        while (await ReadFrameAsync(stream, cancellationToken) is byte[] payload)
        {
            foreach ((string name, string value) in QpackDecoder.Decode(payload))
            {
                if (name.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase))
                {
                    accept = value;
                }
            }
        }

        return accept;
    }

    private static async Task DrainAsync(Stream stream, CancellationToken cancellationToken)
    {
        while (await ReadFrameAsync(stream, cancellationToken) is not null)
        {
        }
    }

    private static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken);
        if (type is null)
        {
            return null;
        }

        ulong? length = await Http3VarInt.ReadAsync(stream, cancellationToken);
        if (length is null)
        {
            return null;
        }

        byte[] payload = new byte[(int)length.Value];
        int read = 0;
        while (read < payload.Length)
        {
            int count = await stream.ReadAsync(payload.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                return null;
            }

            read += count;
        }

        return payload;
    }

    private static async Task WriteFrameAsync(Stream stream, ulong type, byte[] payload, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[payload.Length + 16];
        int written = Http3FrameCodec.Write(frame, type, payload);
        await stream.WriteAsync(frame.AsMemory(0, written), cancellationToken);
    }

    private static byte[] EncodeGzip(byte[] plain)
    {
        using MemoryStream encoded = new();
        using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(plain);
        }

        return encoded.ToArray();
    }

    private static byte[] EncodeBrotli(byte[] plain)
    {
        using MemoryStream encoded = new();
        using (BrotliStream brotli = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(plain);
        }

        return encoded.ToArray();
    }

    private static bool DatagramArrived(Socket udp)
    {
        udp.ReceiveTimeout = 200;
        try
        {
            byte[] buffer = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            return udp.ReceiveFrom(buffer, ref remote) > 0;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task TunnelAsync(TcpClient proxyClient, int originPort, CancellationToken cancellationToken)
    {
        await using NetworkStream inbound = proxyClient.GetStream();
        byte[] buffer = new byte[1024];
        int length = 0;
        while (length < 4
            || buffer[length - 4] != (byte)'\r'
            || buffer[length - 3] != (byte)'\n'
            || buffer[length - 2] != (byte)'\r'
            || buffer[length - 1] != (byte)'\n')
        {
            int count = await inbound.ReadAsync(buffer.AsMemory(length, 1), cancellationToken);
            if (count == 0)
            {
                throw new IOException("The proxy client closed.");
            }

            length += count;
        }

        string headers = Encoding.ASCII.GetString(buffer, 0, length);
        if (!headers.StartsWith("CONNECT ", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(headers);
        }

        await inbound.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancellationToken);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, originPort, cancellationToken);
        await using NetworkStream outbound = origin.GetStream();
        Task forward = CopyAsync(inbound, outbound, cancellationToken);
        Task backward = CopyAsync(outbound, inbound, cancellationToken);
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        while (true)
        {
            int count = await from.ReadAsync(buffer, cancellationToken);
            if (count == 0)
            {
                break;
            }

            await to.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class EnabledFipsProbe : IFipsProbe
    {
        public bool IsWindows => true;

        public bool IsLinux => false;

        public bool IsMacOs => false;

        public int? WindowsEnabled => 1;

        public string? LinuxFile => null;
    }

    private sealed class MiniServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly X509Certificate2 _certificate;

        private MiniServer(WebApplication app, X509Certificate2 certificate, int port)
        {
            _app = app;
            _certificate = certificate;
            Port = port;
        }

        public int Port { get; }

        public static async Task<MiniServer> StartAsync(Action<WebApplication> map, Action? onConnection = null, int port = 0)
        {
            X509Certificate2 certificate = CreateCertificate();
            try
            {
                WebApplicationBuilder builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Listen(IPAddress.Loopback, port, listen =>
                    {
                        if (onConnection is not null)
                        {
                            listen.Use(next => connection =>
                            {
                                onConnection();
                                return next(connection);
                            });
                        }

                        listen.Protocols = HttpProtocols.Http1;
                        listen.UseHttps(certificate);
                    });
                });
                WebApplication app = builder.Build();
                map(app);
                await app.StartAsync();
                IServerAddressesFeature? addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                string? address = null;
                if (addresses is not null)
                {
                    foreach (string candidate in addresses.Addresses)
                    {
                        address = candidate;
                    }
                }

                if (address is null)
                {
                    await app.DisposeAsync();
                    throw new InvalidOperationException("Kestrel did not publish an address.");
                }

                return new MiniServer(app, certificate, new Uri(address).Port);
            }
            catch
            {
                certificate.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _certificate.Dispose();
        }
    }
}
