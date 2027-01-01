using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Managed loopback origin that serves a fixed-size body and drains request bodies. Shared by every proxy arm.
/// </summary>
internal sealed class OriginServer : IAsyncDisposable
{
    public const string ResponseBody = "{\"ok\":true,\"payload\":\"0123456789abcdef0123456789abcdef\"}";

    /// <summary>Value of the single realistic request/response header the <c>-hdr</c> arms carry.</summary>
    public static readonly string LargeHeaderValue = new('h', 4 * 1024);

    /// <summary>Events one <c>-sse</c> response writes, and the pause between them.</summary>
    public const int ServerSentEventCount = 8;

    public const int ServerSentEventDelayMs = 8;

    private readonly IHost host;
    private readonly X509Certificate2? serverCertificate;
    private readonly List<X509Certificate2> extraCertificates = new();

    public int HttpPort { get; }
    public int HttpsPort { get; }
    public IReadOnlyList<int> ExtraHttpsPorts { get; }
    public string HttpUrl => $"http://127.0.0.1:{HttpPort}/";
    public string HttpsUrl => $"https://127.0.0.1:{HttpsPort}/";

    /// <summary>
    ///     TLS versions this origin's HTTPS listener accepts. Always
    ///     <see cref="TitaniumCliHost.OriginSslProtocol"/>, never the client leg's list: on macOS the
    ///     origin child runs on Secure Transport (see <c>ChildProcessStack.OriginChildEnv</c>) and a
    ///     TLS 1.3-only listener there is a process that cannot complete a handshake at all.
    /// </summary>
    internal static SslProtocols OriginSslProtocols => TitaniumCliHost.OriginSslProtocol;

    /// <summary>
    ///     Windows Schannel has no per-listener cipher suite policy in .NET; non-Windows pins the same
    ///     AES-128-GCM suites the peer-proxy hosts pin so the origin leg matches the managed peer.
    /// </summary>
    internal static bool PinsCipherSuitesOnServer => !OperatingSystem.IsWindows();

    /// <summary>AES-128-GCM suite(s) for the TLS version(s) the origin listener serves.</summary>
    internal static IReadOnlyList<TlsCipherSuite> PinnedCipherSuites
    {
        get
        {
            var protocols = OriginSslProtocols;
            var suites = new List<TlsCipherSuite>(2);
            if ((protocols & SslProtocols.Tls13) != 0)
                suites.Add(YarpProxyHost.Tls13CipherSuite);
            if ((protocols & SslProtocols.Tls12) != 0)
                suites.Add(YarpProxyHost.Tls12CipherSuite);
            return suites;
        }
    }

    internal static void ConfigureHttps(HttpsConnectionAdapterOptions https, X509Certificate2? certificate)
    {
        https.ServerCertificate = certificate;
        https.SslProtocols = OriginSslProtocols;
        ApplyCipherPolicy(https);
    }

    internal static void ApplyCipherPolicy(HttpsConnectionAdapterOptions https)
    {
        if (!PinsCipherSuitesOnServer)
            return;
        https.OnAuthenticate = (_, ssl) =>
            ssl.CipherSuitesPolicy = new CipherSuitesPolicy(PinnedCipherSuites);
    }

    private OriginServer(IHost host, int httpPort, int httpsPort, IReadOnlyList<int> extraHttpsPorts,
        X509Certificate2? serverCertificate)
    {
        this.host = host;
        HttpPort = httpPort;
        HttpsPort = httpsPort;
        ExtraHttpsPorts = extraHttpsPorts;
        this.serverCertificate = serverCertificate;
    }

    public static byte[] BuildResponseBody(int responseBytes)
    {
        var tiny = Encoding.UTF8.GetBytes(ResponseBody);
        if (responseBytes <= tiny.Length)
            return tiny;

        var body = new byte[responseBytes];
        tiny.CopyTo(body, 0);
        for (var i = tiny.Length; i < body.Length; i++)
            body[i] = (byte)'x';
        return body;
    }

    public static OriginListenOptions MergeWorkload(OriginListenOptions options, WorkloadOptions? workload)
    {
        if (workload == null)
            return options;
        return new OriginListenOptions
        {
            EnableHttp = options.EnableHttp,
            EnableHttps = options.EnableHttps,
            ExtraHttpsOriginCount = options.ExtraHttpsOriginCount,
            HttpProtocols = options.HttpProtocols,
            HttpsProtocols = options.HttpsProtocols,
            ResponseBytes = workload.ResponseBytes,
            EarlyResponseAfterBytes = workload.EarlyResponseAfterBytes,
            EnableWebSockets = workload.IsWebSocket,
            EnableGrpc = workload.IsGrpc,
            EnableServerSentEvents = workload.IsServerSentEvents,
            EnableLargeResponseHeaders = workload.IsLargeHeaders,
            CacheControl = options.CacheControl,
            ResponseDelayMs = options.ResponseDelayMs
        };
    }

    public static async Task<OriginServer> StartAsync(OriginListenOptions options,
        CancellationToken cancellationToken = default, WorkloadOptions? workload = null)
    {
        options = MergeWorkload(options, workload);
        var httpPort = options.EnableHttp ? GetFreeTcpPort() : 0;
        var httpsPort = options.EnableHttps ? GetFreeTcpPort() : 0;
        var extraHttpsPorts = new List<int>();
        for (var i = 0; i < options.ExtraHttpsOriginCount; i++)
            extraHttpsPorts.Add(GetFreeTcpPort());

        X509Certificate2? cert = options.EnableHttps || options.ExtraHttpsOriginCount > 0
            ? LoopbackCertificateAuthority.ServerCertificate
            : null;

        var responseBody = BuildResponseBody(options.ResponseBytes);
        var earlyAfter = Math.Max(0, options.EarlyResponseAfterBytes);
        var enableWebSockets = options.EnableWebSockets;
        var enableGrpc = options.EnableGrpc;
        var enableSse = options.EnableServerSentEvents;
        var largeHeaders = options.EnableLargeResponseHeaders;
        var responseDelayMs = Math.Max(0, options.ResponseDelayMs);
        var cacheControl = options.CacheControl
                           ?? Environment.GetEnvironmentVariable("TWP_RPS_ORIGIN_CACHE_CONTROL");
        var protocols = enableGrpc
            ? HttpProtocols.Http2
            : options.HttpsProtocols;
        var builder = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.ConfigureServices(services =>
                {
                    if (enableGrpc)
                        services.AddGrpc();
                });
                webBuilder.ConfigureKestrel(kestrel =>
                {
                    // Large POST/GET bodies under reverse proxy load.
                    kestrel.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
                    kestrel.Limits.Http2.MaxStreamsPerConnection = 1024;
                    kestrel.Limits.Http2.InitialConnectionWindowSize = 1024 * 1024;
                    kestrel.Limits.Http2.InitialStreamWindowSize = 768 * 1024;
                    if (options.EnableHttp)
                    {
                        kestrel.Listen(IPAddress.Loopback, httpPort, listenOptions =>
                        {
                            listenOptions.Protocols = options.HttpProtocols;
                        });
                    }

                    if (cert != null && httpsPort > 0)
                    {
                        kestrel.Listen(IPAddress.Loopback, httpsPort, listenOptions =>
                        {
                            listenOptions.Protocols = protocols;
                            listenOptions.UseHttps(https => ConfigureHttps(https, cert));
                        });
                    }

                    foreach (var port in extraHttpsPorts)
                    {
                        kestrel.Listen(IPAddress.Loopback, port, listenOptions =>
                        {
                            listenOptions.Protocols = protocols;
                            listenOptions.UseHttps(https => ConfigureHttps(https, cert!));
                        });
                    }
                });
                webBuilder.Configure(app =>
                {
                    if (enableGrpc)
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints =>
                        {
                            endpoints.MapGrpcService<EchoGrpcService>();
                        });
                        return;
                    }

                    if (enableWebSockets)
                    {
                        app.UseWebSockets();
                        app.Use(async (context, next) =>
                        {
                            if (context.Request.Path.StartsWithSegments("/ws") &&
                                context.WebSockets.IsWebSocketRequest)
                            {
                                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                                await EchoWebSocketAsync(socket, context.RequestAborted);
                                return;
                            }

                            await next();
                        });
                    }

                    app.Run(async context =>
                    {
                        if (responseDelayMs > 0)
                            await Task.Delay(responseDelayMs, context.RequestAborted);

                        var hasBody = context.Request.ContentLength is > 0
                                      || context.Request.Headers.ContainsKey("Transfer-Encoding");
                        if (hasBody && earlyAfter > 0)
                            await HandleEarlyResponseAsync(context, responseBody, earlyAfter);
                        else if (enableSse)
                            await HandleServerSentEventsAsync(context, responseBody);
                        else
                        {
                            if (hasBody)
                                await context.Request.Body.CopyToAsync(Stream.Null);

                            context.Response.ContentType = "application/octet-stream";
                            if (!string.IsNullOrWhiteSpace(cacheControl))
                                context.Response.Headers["Cache-Control"] = cacheControl;
                            if (largeHeaders)
                                context.Response.Headers["x-rps-blob"] = LargeHeaderValue;
                            // Fixed Content-Length avoids Transfer-Encoding: chunked, which stressed the
                            // H2→H1 bridge keep-alive path under multiplexed load.
                            context.Response.ContentLength = responseBody.Length;
                            await context.Response.Body.WriteAsync(responseBody);
                        }
                    });
                });
            });

        var host = builder.Build();
        await host.StartAsync(cancellationToken);
        return new OriginServer(host, httpPort, httpsPort, extraHttpsPorts, cert);
    }

    /// <summary>
    /// <c>text/event-stream</c> reply: <see cref="ServerSentEventCount"/> events of
    /// <c>responseBody.Length</c> bytes, flushed <see cref="ServerSentEventDelayMs"/> apart, so a
    /// streaming relay has to forward many small DATA/body chunks rather than one coalesced body.
    /// </summary>
    private static async Task HandleServerSentEventsAsync(HttpContext context, byte[] responseBody)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.StartAsync(context.RequestAborted);
        for (var i = 0; i < ServerSentEventCount; i++)
        {
            var payload = new byte[responseBody.Length + 6];
            responseBody.CopyTo(payload, 0);
            payload[^6] = (byte)'\n';
            payload[^5] = (byte)'\n';
            payload[^4] = (byte)'i';
            payload[^3] = (byte)'d';
            payload[^2] = (byte)':';
            payload[^1] = (byte)('0' + (i % 10));
            await context.Response.Body.WriteAsync(payload, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            if (i + 1 < ServerSentEventCount)
                await Task.Delay(ServerSentEventDelayMs, context.RequestAborted);
        }
    }

    private static async Task HandleEarlyResponseAsync(HttpContext context, byte[] responseBody, int earlyAfter)
    {
        var scratch = new byte[Math.Min(16 * 1024, Math.Max(earlyAfter, 1))];
        var seen = 0;
        while (seen < earlyAfter)
        {
            var n = await context.Request.Body.ReadAsync(scratch.AsMemory(0, Math.Min(scratch.Length, earlyAfter - seen)));
            if (n == 0)
                break;
            seen += n;
        }

        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = responseBody.Length;
        var write = context.Response.Body.WriteAsync(responseBody).AsTask();
        var drain = context.Request.Body.CopyToAsync(Stream.Null);
        await Task.WhenAll(write, drain);
    }

    private static async Task EchoWebSocketAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cancellationToken);
                return;
            }

            await socket.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage,
                cancellationToken);
        }
    }

    /// <summary> Backward-compatible helper used by HTTP/1 arms. </summary>
    public static Task<OriginServer> StartAsync(bool enableHttps, CancellationToken cancellationToken = default) =>
        StartAsync(new OriginListenOptions
        {
            EnableHttp = true,
            EnableHttps = enableHttps,
            HttpsProtocols = HttpProtocols.Http1AndHttp2
        }, cancellationToken);

    public static Task<OriginServer> StartAsync(bool enableHttps, int responseBytes,
        CancellationToken cancellationToken = default, WorkloadOptions? workload = null) =>
        StartAsync(new OriginListenOptions
        {
            EnableHttp = true,
            EnableHttps = enableHttps,
            HttpsProtocols = HttpProtocols.Http1AndHttp2,
            ResponseBytes = responseBytes
        }, cancellationToken, workload);

    public async ValueTask DisposeAsync()
    {
        await host.StopAsync(TimeSpan.FromSeconds(5));
        host.Dispose();
        serverCertificate?.Dispose();
        foreach (var c in extraCertificates)
            c.Dispose();
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

internal sealed class OriginListenOptions
{
    public bool EnableHttp { get; init; } = true;
    public bool EnableHttps { get; init; }
    public int ExtraHttpsOriginCount { get; init; }
    /// <summary>Protocols on the cleartext HTTP listen (default HTTP/1; use <see cref="HttpProtocols.Http2"/> for prior-knowledge h2c).</summary>
    public HttpProtocols HttpProtocols { get; init; } = HttpProtocols.Http1;
    public HttpProtocols HttpsProtocols { get; init; } = HttpProtocols.Http1AndHttp2;
    public int ResponseBytes { get; init; } = WorkloadOptions.TinyJsonBytes;
    public int EarlyResponseAfterBytes { get; init; }
    public bool EnableWebSockets { get; init; }
    /// <summary>
    /// Map unary Echo gRPC service. With HTTPS listen → H2 TLS origin; with HttpProtocols.Http2 on
    /// cleartext listen → h2c origin (compare-grpc H2→h2c arms).
    /// </summary>
    public bool EnableGrpc { get; init; }
    /// <summary>Answer with a <c>text/event-stream</c> body of small flushed events (compare-sse arms).</summary>
    public bool EnableServerSentEvents { get; init; }
    /// <summary>Echo a 4 KiB response header so the <c>-hdr</c> arms measure real header blocks.</summary>
    public bool EnableLargeResponseHeaders { get; init; }
    /// <summary>Optional Cache-Control response header (edition cache-hit arm).</summary>
    public string? CacheControl { get; init; }
    /// <summary>Wait before every response, so the origin looks slow (slow-upstream script arms). 0 = none.</summary>
    public int ResponseDelayMs { get; init; }
}
