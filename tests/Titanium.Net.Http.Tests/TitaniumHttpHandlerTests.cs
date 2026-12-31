#pragma warning disable CA1416 // QuicStreamType is the BCL name. The platform listener starts only off Windows, and only when TITANIUM_QUIC_PLATFORM_LISTENER is 1.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Tls;
using Titanium.Quic;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class TitaniumHttpHandlerTests
{
    private static readonly string[] TraceOneTwo = ["one", "two"];

    private static readonly string[] HeadMethod = ["HEAD"];

    private static readonly string[] TraceOne = ["one"];

    private static readonly string[] TraceJoined = ["one, two"];

    [TestMethod]
    public void HttpsDefaultPortStays443()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.com/a?b=1");
        using HttpRequestMessage inner = TitaniumHttpHandler.CreateInnerRequest(
            request,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionExact);

        Assert.AreEqual("https", request.RequestUri!.Scheme);
        Assert.AreEqual("http", inner.RequestUri!.Scheme);
        Assert.AreEqual(443, inner.RequestUri.Port);
        Assert.AreEqual("/a", inner.RequestUri.AbsolutePath);
        Assert.AreEqual("?b=1", inner.RequestUri.Query);
        Assert.AreEqual("example.com", inner.Headers.Host);
        Assert.IsTrue(inner.Options.TryGetValue(TitaniumHttpHandler.ManagedTlsOption, out bool tls) && tls);
    }

    [TestMethod]
    public void ExplicitHttpsPortIsKept()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.com:8443/a");
        request.Headers.Host = "example.com:8443";
        using HttpRequestMessage inner = TitaniumHttpHandler.CreateInnerRequest(
            request,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionExact);

        Assert.AreEqual("http", inner.RequestUri!.Scheme);
        Assert.AreEqual(8443, inner.RequestUri.Port);
        Assert.AreEqual("example.com:8443", inner.Headers.Host);
    }

    [TestMethod]
    public void HttpUriIsNotRewritten()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "http://example.com/a");
        using HttpRequestMessage inner = TitaniumHttpHandler.CreateInnerRequest(
            request,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionExact);

        Assert.AreEqual("http", inner.RequestUri!.Scheme);
        Assert.AreEqual(80, inner.RequestUri.Port);
        Assert.IsFalse(inner.Options.TryGetValue(TitaniumHttpHandler.ManagedTlsOption, out _));
    }

    [TestMethod]
    public void HttpsIpv6DefaultPortHostIsBracketed()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "https://[::1]/hello");
        using HttpRequestMessage inner = TitaniumHttpHandler.CreateInnerRequest(
            request,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionExact);

        Assert.AreEqual("http", inner.RequestUri!.Scheme);
        Assert.AreEqual(443, inner.RequestUri.Port);
        Assert.AreEqual("[::1]", inner.Headers.Host);
        Assert.AreEqual("https", request.RequestUri!.Scheme);
    }

    [TestMethod]
    public void HttpsIdnHostIsPunycode()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "https://b\u00fccher.example/hello");
        using HttpRequestMessage inner = TitaniumHttpHandler.CreateInnerRequest(
            request,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionExact);

        Assert.AreEqual("http", inner.RequestUri!.Scheme);
        Assert.AreEqual(443, inner.RequestUri.Port);
        Assert.AreEqual("xn--bcher-kva.example", inner.Headers.Host);
        Assert.AreEqual("https", request.RequestUri!.Scheme);
    }

    [TestMethod]
    public void Http3Ipv6AuthorityUsesBrackets()
    {
        Assert.AreEqual("[::1]", Http3Client.Authority(new Uri("https://[::1]/hello")));
        Assert.AreEqual("[::1]:9", Http3Client.Authority(new Uri("https://user:secret@[::1]:9/hello")));
        Assert.AreEqual("127.0.0.1:9", Http3Client.Authority(new Uri("https://127.0.0.1:9/hello")));
        Assert.AreEqual("example.com", Http3Client.Authority(new Uri("https://example.com/hello")));
    }

    [TestMethod]
    public void AssemblyReferencesTheManagedStackOnly()
    {
        string[] names = typeof(TitaniumHttpHandler).Assembly.GetReferencedAssemblies()
            .Select(static reference => reference.Name ?? string.Empty)
            .ToArray();
        Assert.IsTrue(names.Contains("Titanium.Tls"));
        Assert.IsTrue(names.Contains("Titanium.Quic"));
        Assert.IsTrue(names.Contains("Titanium.Http3"));
        foreach (string name in names)
        {
            Assert.IsFalse(name.Contains("Titanium.Web.Proxy", StringComparison.Ordinal), name);
            Assert.IsFalse(string.Equals(name, "Titanium.Net.Compatibility", StringComparison.Ordinal), name);
        }
    }

    [TestMethod]
    public void PropertiesRoundTripToTheInnerHandler()
    {
        using TitaniumHttpHandler handler = new()
        {
            UseProxy = false,
            MaxConnectionsPerServer = 4,
            AllowAutoRedirect = false,
            MaxAutomaticRedirections = 2,
            AutomaticDecompression = DecompressionMethods.GZip,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(3),
            UseCookies = false,
            EnableAltSvc = true,
            AllowManagedStackUnderFips = true,
            Proxy = null,
        };
        CookieContainer cookies = new();
        handler.CookieContainer = cookies;

        Assert.IsFalse(handler.UseProxy);
        Assert.IsNull(handler.Proxy);
        Assert.AreEqual(4, handler.MaxConnectionsPerServer);
        Assert.IsFalse(handler.AllowAutoRedirect);
        Assert.AreEqual(2, handler.MaxAutomaticRedirections);
        Assert.AreEqual(DecompressionMethods.GZip, handler.AutomaticDecompression);
        Assert.AreEqual(TimeSpan.FromMinutes(1), handler.PooledConnectionLifetime);
        Assert.AreEqual(TimeSpan.FromSeconds(30), handler.PooledConnectionIdleTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(3), handler.ConnectTimeout);
        Assert.IsFalse(handler.UseCookies);
        Assert.IsTrue(handler.EnableAltSvc);
        Assert.IsTrue(handler.AllowManagedStackUnderFips);
        Assert.AreSame(cookies, handler.CookieContainer);
    }

    [TestMethod]
    public void SocketsHandlerPropertiesMatchDefaultsAndRoundTrip()
    {
        using SocketsHttpHandler reference = new();
        using TitaniumHttpHandler defaults = new();
        Assert.AreEqual(reference.EnableMultipleHttp2Connections, defaults.EnableMultipleHttp2Connections);
        Assert.AreEqual(reference.EnableMultipleHttp3Connections, defaults.EnableMultipleHttp3Connections);
        Assert.AreEqual(reference.KeepAlivePingDelay, defaults.KeepAlivePingDelay);
        Assert.AreEqual(reference.KeepAlivePingTimeout, defaults.KeepAlivePingTimeout);
        Assert.AreEqual(reference.KeepAlivePingPolicy, defaults.KeepAlivePingPolicy);
        Assert.AreEqual(reference.Expect100ContinueTimeout, defaults.Expect100ContinueTimeout);
        Assert.AreEqual(reference.MaxResponseHeadersLength, defaults.MaxResponseHeadersLength);
        Assert.AreEqual(reference.MaxResponseDrainSize, defaults.MaxResponseDrainSize);
        Assert.AreEqual(reference.ResponseDrainTimeout, defaults.ResponseDrainTimeout);
        Assert.AreEqual(reference.InitialHttp2StreamWindowSize, defaults.InitialHttp2StreamWindowSize);
        Assert.AreEqual(reference.Credentials, defaults.Credentials);
        Assert.AreEqual(reference.DefaultProxyCredentials, defaults.DefaultProxyCredentials);
        Assert.AreEqual(reference.PreAuthenticate, defaults.PreAuthenticate);
        Assert.AreSame(reference.ActivityHeadersPropagator, defaults.ActivityHeadersPropagator);

        NetworkCredential credentials = new("user", "secret");
        NetworkCredential proxyCredentials = new("proxy", "secret");
        DistributedContextPropagator propagator = DistributedContextPropagator.CreateDefaultPropagator();
        using TitaniumHttpHandler handler = new()
        {
            EnableMultipleHttp2Connections = true,
            EnableMultipleHttp3Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(5),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            Expect100ContinueTimeout = TimeSpan.FromSeconds(2),
            MaxResponseHeadersLength = 128,
            MaxResponseDrainSize = 4096,
            ResponseDrainTimeout = TimeSpan.FromSeconds(5),
            InitialHttp2StreamWindowSize = 131072,
            Credentials = credentials,
            DefaultProxyCredentials = proxyCredentials,
            PreAuthenticate = true,
            ActivityHeadersPropagator = propagator,
        };

        Assert.IsTrue(handler.EnableMultipleHttp2Connections);
        Assert.IsTrue(handler.EnableMultipleHttp3Connections);
        Assert.AreEqual(TimeSpan.FromSeconds(5), handler.KeepAlivePingDelay);
        Assert.AreEqual(TimeSpan.FromSeconds(15), handler.KeepAlivePingTimeout);
        Assert.AreEqual(HttpKeepAlivePingPolicy.WithActiveRequests, handler.KeepAlivePingPolicy);
        Assert.AreEqual(TimeSpan.FromSeconds(2), handler.Expect100ContinueTimeout);
        Assert.AreEqual(128, handler.MaxResponseHeadersLength);
        Assert.AreEqual(4096, handler.MaxResponseDrainSize);
        Assert.AreEqual(TimeSpan.FromSeconds(5), handler.ResponseDrainTimeout);
        Assert.AreEqual(131072, handler.InitialHttp2StreamWindowSize);
        Assert.AreSame(credentials, handler.Credentials);
        Assert.AreSame(proxyCredentials, handler.DefaultProxyCredentials);
        Assert.IsTrue(handler.PreAuthenticate);
        Assert.AreSame(propagator, handler.ActivityHeadersPropagator);

        handler.Credentials = null;
        handler.DefaultProxyCredentials = null;
        handler.ActivityHeadersPropagator = null;
        Assert.IsNull(handler.Credentials);
        Assert.IsNull(handler.DefaultProxyCredentials);
        Assert.IsNull(handler.ActivityHeadersPropagator);
    }

    [TestMethod]
    public void CopySslOptionsPreservesEveryOptionAndAllowTlsResume()
    {
        RemoteCertificateValidationCallback remote = static (_, _, _, _) => true;
        LocalCertificateSelectionCallback local = static (_, _, _, _, _) => null!;
        X509CertificateCollection certificates = new();
        X509ChainPolicy chainPolicy = new();
        CipherSuitesPolicy? cipherSuites = OperatingSystem.IsWindows()
            ? null
            : new CipherSuitesPolicy([TlsCipherSuite.TLS_AES_128_GCM_SHA256]);
        SslClientAuthenticationOptions source = new()
        {
            TargetHost = "source.example",
            ClientCertificates = certificates,
            CertificateRevocationCheckMode = X509RevocationMode.Offline,
            CertificateChainPolicy = chainPolicy,
            EncryptionPolicy = EncryptionPolicy.RequireEncryption,
            EnabledSslProtocols = SslProtocols.Tls13,
            RemoteCertificateValidationCallback = remote,
            LocalCertificateSelectionCallback = local,
            CipherSuitesPolicy = cipherSuites,
            AllowTlsResume = true,
        };
        List<SslApplicationProtocol> protocols = [SslApplicationProtocol.Http11];

        SslClientAuthenticationOptions copy = TitaniumHttpHandler.CopySslOptions(source, "target.example", allowTlsResume: true, protocols);

        Assert.AreEqual("target.example", copy.TargetHost);
        Assert.AreSame(certificates, copy.ClientCertificates);
        Assert.AreEqual(X509RevocationMode.Offline, copy.CertificateRevocationCheckMode);
        Assert.AreSame(chainPolicy, copy.CertificateChainPolicy);
        Assert.AreEqual(EncryptionPolicy.RequireEncryption, copy.EncryptionPolicy);
        Assert.AreEqual(SslProtocols.Tls13, copy.EnabledSslProtocols);
        Assert.AreSame(remote, copy.RemoteCertificateValidationCallback);
        Assert.AreSame(local, copy.LocalCertificateSelectionCallback);
        Assert.AreSame(cipherSuites, copy.CipherSuitesPolicy);
        Assert.IsTrue(copy.AllowTlsResume);
        Assert.IsFalse(copy.AllowRenegotiation);
        Assert.AreSame(protocols, copy.ApplicationProtocols);

        Assert.IsFalse(TitaniumHttpHandler.CopySslOptions(source, "target.example", allowTlsResume: false, protocols).AllowTlsResume);
        source.AllowTlsResume = false;
        Assert.IsFalse(TitaniumHttpHandler.CopySslOptions(source, "target.example", allowTlsResume: true, protocols).AllowTlsResume);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task RedirectEnabledGetAndHeadWithEmptyContentAreNotBuffered()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapMethods("/echo", ["GET", "HEAD"], async context =>
            {
                using StreamReader reader = new(context.Request.Body);
                string body = await reader.ReadToEndAsync();
                await context.Response.WriteAsync(context.Request.Method + ":" + body);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/echo";

        ObservedContent getContent = new([]);
        using (HttpRequestMessage get = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = getContent,
        })
        using (HttpResponseMessage response = await client.SendAsync(get))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("GET:", await response.Content.ReadAsStringAsync());
        }

        Assert.IsFalse(getContent.SawBufferStream, "an empty GET body must not be buffered for redirects");

        ObservedContent headContent = new([]);
        using (HttpRequestMessage head = new(HttpMethod.Head, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = headContent,
        })
        using (HttpResponseMessage response = await client.SendAsync(head))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.IsFalse(headContent.SawBufferStream, "an empty HEAD body must not be buffered for redirects");

        ObservedContent getWithBody = new("payload"u8.ToArray());
        using (HttpRequestMessage withBody = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = getWithBody,
        })
        using (HttpResponseMessage response = await client.SendAsync(withBody))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("GET:payload", await response.Content.ReadAsStringAsync());
        }

        Assert.IsTrue(getWithBody.SawBufferStream, "a GET with a body must stay buffered so a redirect can replay it");
    }

    [TestMethod]
    public void SslOptionsRejectsNull()
    {
        using TitaniumHttpHandler handler = Handler();
        ArgumentNullException ex = Assert.ThrowsExactly<ArgumentNullException>(() => handler.SslOptions = null!);
        Assert.AreEqual("value", ex.ParamName);
    }

    [TestMethod]
    public void AltSvcMissingMaLasts24Hours()
    {
        AltSvcCache cache = new();
        Uri uri = new("https://127.0.0.1:1234/tcp");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        cache.Note(uri, "h3=\":443\"", now);
        Assert.IsTrue(cache.TryGet(uri, now.AddSeconds(AltSvcCache.DefaultMaxAgeSeconds).AddTicks(-1), out int port));
        Assert.AreEqual(443, port);
        Assert.IsFalse(cache.TryGet(uri, now.AddSeconds(AltSvcCache.DefaultMaxAgeSeconds), out _));
    }

    [TestMethod]
    public void AltSvcCacheHolds256Origins()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AltSvcCache full = new();
        for (int port = 1; port <= AltSvcCache.MaxEntries; port++)
        {
            full.Note(Origin(port), "h3=\":443\"; ma=60", now);
        }

        full.Note(Origin(1), "h3=\":7\"; ma=60", now);
        Assert.IsTrue(full.TryGet(Origin(1), now, out int refreshed));
        Assert.AreEqual(7, refreshed);
        Assert.IsTrue(full.TryGet(Origin(2), now, out _));

        full.Note(Origin(AltSvcCache.MaxEntries + 1), "h3=\":9\"; ma=60", now);
        Assert.IsTrue(full.TryGet(Origin(AltSvcCache.MaxEntries + 1), now, out int replaced));
        Assert.AreEqual(9, replaced);
        Assert.IsFalse(full.TryGet(Origin(1), now, out _));
        Assert.IsFalse(full.TryGet(Origin(2), now, out _));

        AltSvcCache mixed = new();
        for (int port = 1; port < AltSvcCache.MaxEntries; port++)
        {
            mixed.Note(Origin(port), "h3=\":443\"; ma=60", now);
        }

        mixed.Note(Origin(AltSvcCache.MaxEntries), "h3=\":443\"; ma=60", now.AddMinutes(-2));
        mixed.Note(Origin(AltSvcCache.MaxEntries + 1), "h3=\":9\"; ma=60", now);
        Assert.IsTrue(mixed.TryGet(Origin(AltSvcCache.MaxEntries + 1), now, out int kept));
        Assert.AreEqual(9, kept);
        Assert.IsTrue(mixed.TryGet(Origin(1), now, out _));
        Assert.IsFalse(mixed.TryGet(Origin(AltSvcCache.MaxEntries), now, out _));
    }

    [TestMethod]
    public void AltSvcLastTokenWins()
    {
        AltSvcCache cache = new();
        Uri uri = new("https://127.0.0.1:1234/tcp");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        cache.Note(uri, "clear, h3=\":9\"; ma=60", now);
        Assert.IsTrue(cache.TryGet(uri, now, out int port));
        Assert.AreEqual(9, port);
        cache.Note(uri, "h3=\":9\"; ma=60, clear", now);
        Assert.IsFalse(cache.TryGet(uri, now, out _));
    }

    [TestMethod]
    public void AltSvcAuthorityChoosesThePort()
    {
        AltSvcCache cache = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Uri v4 = new("https://127.0.0.1:1234/tcp");
        cache.Note(v4, "h3=\"127.0.0.1\"; ma=60", now);
        Assert.IsTrue(cache.TryGet(v4, now, out int omitted));
        Assert.AreEqual(443, omitted);

        Uri v6 = new("https://[::1]:1234/tcp");
        cache.Note(v6, "h3=\"[::1]:9\"; ma=60", now);
        Assert.IsTrue(cache.TryGet(v6, now, out int matched));
        Assert.AreEqual(9, matched);
        cache.Note(v6, "h3=\"[::2]:8\"; ma=60", now);
        Assert.IsTrue(cache.TryGet(v6, now, out int kept));
        Assert.AreEqual(9, kept);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11DisposedHandlerRejectsTheNextRequest()
    {
        int hits = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/hello", () =>
            {
                Interlocked.Increment(ref hits);
                return Results.Text("ok");
            }),
            null,
            HttpProtocols.Http1);
        TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using (HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        })
        {
            using HttpResponseMessage response = await client.SendAsync(first);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
            Assert.AreSame(first, response.RequestMessage);
        }

        handler.Dispose();
        handler.Dispose();
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await client.SendAsync(second));
        Assert.AreEqual(1, hits);
    }

    private static Uri Origin(int port) =>
        new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/");

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AgainstLoopbackReturnsTheBody()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3CompletedRequestDisposesItsRequestStream()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        int port = listener.LocalEndPoint.Port;
        Uri uri = new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello");
        (ManagedQuicConnection connection, ManagedQuicStream encoder) = await Http3Client.ConnectAsync(handler, uri, port, cancel.Token);
        await using ManagedQuicConnection client = connection;
        await using QpackContext qpack = new(Http3Client.TableCapacity);
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        int releases = 0;
        Task<HttpResponseMessage> pending = Http3Client.ExchangeAsync(
            new Http3Client.Http3Exchange
            {
                Connection = client,
                Request = request,
                Uri = uri,
                Release = () => { releases++; return Task.CompletedTask; },
                Qpack = qpack,
                Encoder = encoder,
                Decompression = DecompressionMethods.None,
            },
            cancel.Token);
        ManagedQuicConnection server = await accepted;
        await using (server)
        {
            await ReplyAsync(server, cancel.Token);
            using HttpResponseMessage response = await pending;
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(1, Http3Client.ActiveBidirectionalStreamsForTest(client));
            Assert.AreEqual(0, releases);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(0, Http3Client.ActiveBidirectionalStreamsForTest(client));
            Assert.AreEqual(1, releases);
            response.Dispose();
            Assert.AreEqual(1, releases);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ResponseErrorBeforeBodyDisposesItsRequestStream()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        int port = listener.LocalEndPoint.Port;
        Uri uri = new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello");
        (ManagedQuicConnection connection, ManagedQuicStream encoder) = await Http3Client.ConnectAsync(handler, uri, port, cancel.Token);
        await using ManagedQuicConnection client = connection;
        await using QpackContext qpack = new(Http3Client.TableCapacity);
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        Task<HttpResponseMessage> pending = Http3Client.ExchangeAsync(
            new Http3Client.Http3Exchange
            {
                Connection = client,
                Request = request,
                Uri = uri,
                Release = static () => Task.CompletedTask,
                Qpack = qpack,
                Encoder = encoder,
                Decompression = DecompressionMethods.None,
            },
            cancel.Token);
        ManagedQuicConnection server = await accepted;
        await using (server)
        {
            ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
            await using (inbound)
            {
                while (await ReadFrameAsync(inbound, cancel.Token) is not null)
                {
                }

                await WriteFrameAsync(inbound, Http3FrameType.Data, "bad"u8.ToArray(), cancel.Token);
                await inbound.CompleteWritesAsync(cancel.Token);
                HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
                Assert.AreEqual("The HTTP/3 response sent a body before headers.", error.Message);
                Assert.AreEqual(0, Http3Client.ActiveBidirectionalStreamsForTest(client));
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ExactRequestWithAProxyFailsClosed()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        NotSupportedException ex = await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await client.SendAsync(request, cancel.Token));
        Assert.IsTrue(ex.Message.Contains("HTTP/3 over an HTTP proxy is not supported.", StringComparison.Ordinal), ex.Message);
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        bool arrived = false;
        try
        {
            ManagedQuicConnection server = await accepted.WaitAsync(extraLimit.Token);
            arrived = true;
            await server.DisposeAsync();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        try
        {
            using TcpClient proxyClient = await proxy.AcceptTcpClientAsync(extraLimit.Token);
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(arrived);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ClientHelloMatchesTheProfileJa4()
    {
        await AssertProfileJa4Async(HttpVersion.Version11, ["http/1.1"]);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ClientHelloMatchesTheProfileJa4()
    {
        await AssertProfileJa4Async(HttpVersion.Version20, ["h2", "http/1.1"]);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11GetSucceedsWithTheChromeProfile()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", () => Results.Text("ok")),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        handler.FingerprintProfile = TlsFingerprintProfiles.Chrome;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    private static async Task AssertProfileJa4Async(Version version, string[] alpn)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.AreNotEqual(0, port);
        Assert.IsFalse(port is 8000 or 8866 or 9080 or 9464);
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        ChromeFingerprintProfile profile = TlsFingerprintProfiles.Chrome;
        handler.FingerprintProfile = profile;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = version,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request);
        using TcpClient accepted = await listener.AcceptTcpClientAsync();
        await using NetworkStream stream = accepted.GetStream();
        byte[] flight = new byte[16384];
        int got = 0;
        while (got < 5)
        {
            int count = await stream.ReadAsync(flight.AsMemory(got));
            Assert.IsTrue(count > 0);
            got += count;
        }

        int record = 5 + ((flight[3] << 8) | flight[4]);
        Assert.IsTrue(record <= flight.Length);
        while (got < record)
        {
            int count = await stream.ReadAsync(flight.AsMemory(got, record - got));
            Assert.IsTrue(count > 0);
            got += count;
        }

        var reference = new ArrayBufferWriter<byte>();
        var shares = new Dictionary<ushort, byte[]> { [0x001D] = new byte[32] };
        if (profile.Fidelity == TlsFingerprintFidelity.Full)
        {
            shares[0x11EC] = new byte[1216];
        }

        profile.BuildClientHello(new ClientHelloContext
        {
            ServerName = "127.0.0.1",
            ApplicationProtocols = alpn,
            KeyShares = shares,
        }, reference);
        Assert.AreEqual(HandlerJa4.Fingerprint(reference.WrittenSpan), HandlerJa4.Fingerprint(flight.AsSpan(0, record)));
        accepted.Close();
        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ReachesAPlatformQuicServer()
    {
        // QuicListener opens a wildcard UDP socket. This PC must not start it.
        bool allowed = !OperatingSystem.IsWindows()
            && string.Equals(Environment.GetEnvironmentVariable("TITANIUM_QUIC_PLATFORM_LISTENER"), "1", StringComparison.Ordinal);
        if (!allowed)
        {
            return;
        }

        Assert.IsTrue(QuicListener.IsSupported, "Platform QUIC is not supported on this machine.");

        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", () => Results.Text("ok")),
            null,
            HttpProtocols.Http3);
        Assert.AreNotEqual(0, server.Port);
        Assert.IsFalse(server.Port is 8000 or 8866 or 9080 or 9464);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3PostReachesAPlatformQuicServer()
    {
        bool allowed = !OperatingSystem.IsWindows()
            && string.Equals(Environment.GetEnvironmentVariable("TITANIUM_QUIC_PLATFORM_LISTENER"), "1", StringComparison.Ordinal);
        if (!allowed)
        {
            return;
        }

        Assert.IsTrue(QuicListener.IsSupported, "Platform QUIC is not supported on this machine.");
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapPost("/echo", async (HttpRequest incoming) =>
            {
                using StreamReader reader = new(incoming.Body, System.Text.Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                string body = await reader.ReadToEndAsync();
                return Results.Text(body);
            }),
            null,
            HttpProtocols.Http3);
        Assert.AreNotEqual(0, server.Port);
        Assert.IsFalse(server.Port is 8000 or 8866 or 9080 or 9464);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/echo")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload", System.Text.Encoding.ASCII),
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("payload", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DecodesGzipWhenDecompressionIsEnabled()
    {
        byte[] payload;
        using (MemoryStream encoded = new())
        {
            using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write("hello"u8);
            }

            payload = encoded.ToArray();
        }

        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.AutomaticDecompression = DecompressionMethods.GZip;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/gzip")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        bool askedForGzip = false;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (string.Equals(name, "accept-encoding", StringComparison.OrdinalIgnoreCase)
                && value.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                askedForGzip = true;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        byte[] block = QpackEncoder.Encode([(":status", "200"), ("content-encoding", "gzip")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, block, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, payload, cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(body.AsSpan().SequenceEqual("hello"u8));
        Assert.IsTrue(askedForGzip);
        Assert.AreEqual(3, response.Version.Major);
        Assert.IsFalse(response.Content.Headers.ContentEncoding.Contains("gzip"));
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DirectRequestLeavesTheCookieContainerUnchanged()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        Uri uri = new("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        CookieContainer cookies = new();
        cookies.Add(uri, new Cookie("session", "one"));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.CookieContainer = cookies;
        handler.UseCookies = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        (string path, string cookie) = await ReadPathAndCookieAsync(inbound, cancel.Token);
        Assert.IsTrue(path.EndsWith("/hello", StringComparison.Ordinal), path);
        Assert.AreEqual(string.Empty, cookie);
        byte[] block = QpackEncoder.Encode([(":status", "200"), ("set-cookie", "next=two")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, block, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
        CookieCollection stored = cookies.GetCookies(uri);
        Assert.AreEqual(1, stored.Count);
        Assert.AreEqual("session", stored[0]!.Name);
        Assert.AreEqual("one", stored[0]!.Value);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DirectRequestSendsACookieHeader()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseCookies = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        (string path, string cookie) = await ReadPathAndCookieAsync(inbound, cancel.Token);
        Assert.IsTrue(path.EndsWith("/hello", StringComparison.Ordinal), path);
        Assert.AreEqual("sid=manual", cookie);
        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3Ipv6AuthorityIsBracketed()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate, IPAddress.IPv6Loopback);
        string port = listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://user:secret@[::1]:" + port + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        string authority = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":authority")
            {
                authority = value;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("[::1]:" + port, authority);
        Assert.IsFalse(authority.Contains("user", StringComparison.Ordinal), authority);
        Assert.IsFalse(authority.Contains("secret", StringComparison.Ordinal), authority);
        Assert.AreEqual("user:secret", request.RequestUri!.UserInfo);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DirectRequestSendsAuthorization()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        (string path, string authorization) = await ReadPathAndAuthorizationAsync(inbound, cancel.Token);
        Assert.IsTrue(path.EndsWith("/hello", StringComparison.Ordinal), path);
        Assert.AreEqual("Bearer secret", authorization);
        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DirectRequestUsesTheUriAsAuthority()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        string port = listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = "app.example";
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        string authority = string.Empty;
        bool sawHost = false;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":authority")
            {
                authority = value;
            }
            else if (name == "host")
            {
                sawHost = true;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("127.0.0.1:" + port, authority);
        Assert.IsFalse(sawHost);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RequestSendsTheHttpsScheme()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        string port = listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        string scheme = string.Empty;
        string method = string.Empty;
        string path = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":scheme")
            {
                scheme = value;
            }
            else if (name == ":method")
            {
                method = value;
            }
            else if (name == ":path")
            {
                path = value;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("https", scheme);
        Assert.AreEqual("GET", method);
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DirectRequestSendsACallerHeaderAndLeavesConnectionOff()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("X-Trace", "one");
        request.Headers.TryAddWithoutValidation("Connection", "close");
        request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        request.Headers.TryAddWithoutValidation("Keep-Alive", "timeout=5");
        request.Headers.TryAddWithoutValidation("Proxy-Connection", "keep-alive");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        string trace = string.Empty;
        bool sawConnectionHeader = false;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == "x-trace")
            {
                trace = value;
            }
            else if (name is "connection" or "upgrade" or "keep-alive" or "proxy-connection")
            {
                sawConnectionHeader = true;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("one", trace);
        Assert.IsFalse(sawConnectionHeader);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RequestSendsEveryValueOfARepeatedHeader()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", TraceOneTwo));
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        var traces = new List<string>();
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == "x-trace")
            {
                traces.Add(value);
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        CollectionAssert.AreEqual(TraceOneTwo, traces);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3PostSendsTheContentType()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/post")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        using var posted = new MemoryStream();
        while (await ReadFrameAsync(inbound, cancel.Token) is byte[] frame)
        {
            posted.Write(frame);
        }

        string contentType = string.Empty;
        string method = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == "content-type")
            {
                contentType = value;
            }
            else if (name == ":method")
            {
                method = value;
            }
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("POST", method);
        Assert.IsTrue(contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase), contentType);
        Assert.AreEqual("payload", System.Text.Encoding.UTF8.GetString(posted.ToArray()));
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RequestLeavesTransferEncodingOff()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Assert.IsTrue(request.Headers.TryAddWithoutValidation("Transfer-Encoding", "chunked"));
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        bool sawTransferEncoding = false;
        foreach ((string name, _) in QpackDecoder.Decode(headers))
        {
            if (name == "transfer-encoding")
            {
                sawTransferEncoding = true;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.IsFalse(sawTransferEncoding);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3EmptyPostSendsNoDataFrame()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/post")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent(string.Empty),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(headers);
        int extraFrames = 0;
        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
            extraFrames++;
        }

        string method = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":method")
            {
                method = value;
            }
        }

        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("POST", method);
        Assert.AreEqual(0, extraFrames);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RequestKeepsTheQueryOnThePath()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello?x=1")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("/hello?x=1", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DataBeforeHeadersFailsTheRequest()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "early"u8.ToArray(), cancel.Token);
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.IsTrue(HasMessage(ex, "The HTTP/3 response sent a body before headers."));
        Assert.AreEqual("/hello", path);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3TruncatedFrameFailsTheRequest()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        byte[] header = new byte[16];
        int written = Http3VarInt.Write(header, Http3FrameType.Headers);
        written += Http3VarInt.Write(header.AsSpan(written), 8);
        await inbound.WriteAsync(header.AsMemory(0, written), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.IsTrue(HasMessage(ex, "The HTTP/3 frame ended early."));
        Assert.AreEqual("/hello", path);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3UnknownFrameBeforeHeadersIsSkipped()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        await WriteFrameAsync(inbound, 0x21, "skip"u8.ToArray(), cancel.Token);
        await ReplyTextAsync(inbound, "ok", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ResponseWithNoHeadersFailsTheRequest()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.IsTrue(HasMessage(ex, "The HTTP/3 response had no headers."));
        Assert.AreEqual("/hello", path);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3UsesTargetHostAsTheServerName()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        TaskCompletionSource<string> serverName = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            AllowManagedStackUnderFips = true,
            ConnectionOptionsCallback = (_, hello, _) =>
            {
                serverName.TrySetResult(hello.ServerName);
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    AllowManagedStackUnderFips = true,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                    },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.TargetHost = "app.example";
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("app.example", await serverName.Task);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3UsesQuicOptionsLocalEndPoint()
    {
        using Socket reserved = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int localPort = ((IPEndPoint)reserved.LocalEndPoint!).Port;
        reserved.Close();
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.QuicOptions = new ManagedQuicClientConnectionOptions
        {
            LocalEndPoint = new IPEndPoint(IPAddress.Loopback, localPort),
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(localPort, server.RemoteEndPoint.Port);
        Assert.AreEqual(IPAddress.Loopback, server.RemoteEndPoint.Address);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3HandshakeTimeoutStopsASilentPeerWhenConnectTimeoutIsInfinite()
    {
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)udp.LocalEndPoint!).Port;
        using TitaniumHttpHandler handler = Handler();
        handler.ConnectTimeout = Timeout.InfiniteTimeSpan;
        handler.QuicOptions = new ManagedQuicClientConnectionOptions
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(400),
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        DateTime started = DateTime.UtcNow;
        Http3ConnectException ex = await Assert.ThrowsExactlyAsync<Http3ConnectException>(async () => await client.SendAsync(request));
        Assert.IsInstanceOfType<QuicException>(ex.InnerException);
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3UnresolvableHostFailsBeforeAConnection()
    {
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://no-such-host.invalid/hello");
        Http3ConnectException ex = await Assert.ThrowsExactlyAsync<Http3ConnectException>(async () => await client.SendAsync(request));
        Assert.AreEqual("The HTTP/3 connection failed before the request was sent.", ex.Message);
        Assert.IsInstanceOfType<SocketException>(ex.InnerException);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectIsFollowedOnTheSameConnection()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream first = await server.AcceptInboundStreamAsync(cancel.Token);
        string firstPath = await ReadRequestPathAsync(first, cancel.Token);
        Assert.IsTrue(firstPath.EndsWith("/from", StringComparison.Ordinal));
        byte[] redirect = QpackEncoder.Encode([(":status", "302"), ("location", "/land")]);
        await WriteFrameAsync(first, Http3FrameType.Headers, redirect, cancel.Token);
        await first.CompleteWritesAsync(cancel.Token);
        ManagedQuicStream second = await server.AcceptInboundStreamAsync(cancel.Token);
        string secondPath = await ReadRequestPathAsync(second, cancel.Token);
        Assert.IsTrue(secondPath.EndsWith("/land", StringComparison.Ordinal));
        await ReplyOnAcceptedAsync(second, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(new Version(3, 0), response.Version);
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3PostRedirectTurnsFoundIntoGetAndKeepsTemporaryRedirect()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage found = new(HttpMethod.Post, address + "/found")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(found, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (string method, string path, string body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/found", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(hop, "302", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("GET", method);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual(string.Empty, body);
        await ReplyTextAsync(hop, "GET:", cancel.Token);
        using HttpResponseMessage foundResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("GET:", await foundResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(found, foundResponse.RequestMessage);

        using HttpRequestMessage keep = new(HttpMethod.Post, address + "/keep")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        pending = client.SendAsync(keep, cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/keep", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(hop, "307", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await ReplyTextAsync(hop, "POST:payload", cancel.Token);
        using HttpResponseMessage keepResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("POST:payload", await keepResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(keep, keepResponse.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3SeeOtherTurnsPostIntoGetAndKeepsHead()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage post = new(HttpMethod.Post, address + "/see")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(post, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (string method, string path, string body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/see", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(hop, "303", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("GET", method);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual(string.Empty, body);
        await ReplyTextAsync(hop, "GET:", cancel.Token);
        using HttpResponseMessage postResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("GET:", await postResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(post, postResponse.RequestMessage);

        using HttpRequestMessage head = new(HttpMethod.Head, address + "/see-head");
        head.Version = HttpVersion.Version30;
        head.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        pending = client.SendAsync(head, cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("HEAD", method);
        Assert.IsTrue(path.EndsWith("/see-head", StringComparison.Ordinal));
        await WriteRedirectAsync(hop, "303", "/head-land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("HEAD", method);
        Assert.IsTrue(path.EndsWith("/head-land", StringComparison.Ordinal));
        Assert.AreEqual(string.Empty, body);
        await ReplySawAsync(hop, "HEAD", cancel.Token);
        using HttpResponseMessage headResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, headResponse.StatusCode);
        Assert.AreEqual("HEAD", headResponse.Headers.GetValues("X-Saw").Single());
        Assert.AreSame(head, headResponse.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3MovedPermanentlyTurnsPostIntoGetAndPermanentRedirectKeepsIt()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage moved = new(HttpMethod.Post, address + "/moved")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(moved, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (string method, string path, string body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/moved", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(hop, "301", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("GET", method);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual(string.Empty, body);
        await ReplyTextAsync(hop, "GET:", cancel.Token);
        using HttpResponseMessage movedResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("GET:", await movedResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(moved, movedResponse.RequestMessage);

        using HttpRequestMessage keep = new(HttpMethod.Post, address + "/keep")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        pending = client.SendAsync(keep, cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/keep", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(hop, "308", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await ReplyTextAsync(hop, "POST:payload", cancel.Token);
        using HttpResponseMessage keepResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("POST:payload", await keepResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(keep, keepResponse.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AllowAutoRedirectFalseReturnsTheRedirect()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.AllowAutoRedirect = false;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(hop, "302", "/land", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        Assert.IsTrue(response.Headers.Location?.OriginalString.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual(new Version(3, 0), response.Version);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectLimitStopsALongerChain()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/a";
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.MaxAutomaticRedirections = 1;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage limited = Request(address);
        Task<HttpResponseMessage> pending = client.SendAsync(limited, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ServeRedirectChainAsync(server, finish: false, cancel.Token);
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.AreEqual("The redirect limit was reached.", ex.Message);
        await server.DisposeAsync();

        accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler longer = Handler();
        longer.MaxAutomaticRedirections = 2;
        using HttpClient again = new(longer, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage allowed = Request(address);
        pending = again.SendAsync(allowed, cancel.Token);
        server = await accepted;
        await ServeRedirectChainAsync(server, finish: true, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("landed", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(new Version(3, 0), response.Version);
        Assert.AreSame(allowed, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectCopiesACookieHeaderOnlyWhenCookiesAreOff()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from";
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler manual = Handler();
        manual.UseCookies = false;
        using HttpClient manualClient = new(manual, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage manualRequest = Request(address);
        manualRequest.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
        Task<HttpResponseMessage> pending = manualClient.SendAsync(manualRequest, cancel.Token);
        ManagedQuicConnection server = await accepted;
        string copied = await ReadRedirectCookieAsync(server, cancel.Token);
        Assert.AreEqual("sid=manual", copied);
        using HttpResponseMessage manualResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("sid=manual", await manualResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(manualRequest, manualResponse.RequestMessage);
        await server.DisposeAsync();

        accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler stored = Handler();
        stored.UseCookies = true;
        using HttpClient storedClient = new(stored, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage storedRequest = Request(address);
        storedRequest.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
        pending = storedClient.SendAsync(storedRequest, cancel.Token);
        server = await accepted;
        string dropped = await ReadRedirectCookieAsync(server, cancel.Token);
        Assert.AreEqual(string.Empty, dropped);
        using HttpResponseMessage storedResponse = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("none", await storedResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(storedRequest, storedResponse.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectDoesNotCopyTheHostHeader()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string port = listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        string expected = "127.0.0.1:" + port;
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + port + "/from");
        request.Headers.Host = "evil.example";
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        string authority = await ReadRedirectAuthorityAsync(server, expected, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(expected, authority);
        Assert.AreEqual(expected, await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectDropsAuthorizationWhenTheHostChanges()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener origin = await ListenHttp3Async(certificate);
        await using ManagedQuicListener next = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string originPort = origin.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        string nextPort = next.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture);
        Task<ManagedQuicConnection> acceptedOrigin = origin.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> acceptedNext = next.AcceptConnectionAsync(cancel.Token).AsTask();
        using (TitaniumHttpHandler handler = Handler())
        using (HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) })
        {
            using HttpRequestMessage changed = Request("https://127.0.0.1:" + originPort + "/drop");
            changed.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
            Task<HttpResponseMessage> pending = client.SendAsync(changed, cancel.Token);
            ManagedQuicConnection server = await acceptedOrigin;
            ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
            (string path, string authorization) = await ReadPathAndAuthorizationAsync(hop, cancel.Token);
            Assert.IsTrue(path.EndsWith("/drop", StringComparison.Ordinal));
            Assert.AreEqual("Bearer secret", authorization);
            await WriteRedirectAsync(hop, "302", "https://localhost:" + nextPort + "/see", cancel.Token);
            ManagedQuicConnection landed = await acceptedNext;
            hop = await landed.AcceptInboundStreamAsync(cancel.Token);
            (path, authorization) = await ReadPathAndAuthorizationAsync(hop, cancel.Token);
            Assert.IsTrue(path.EndsWith("/see", StringComparison.Ordinal));
            Assert.AreEqual(string.Empty, authorization);
            await ReplyTextAsync(hop, "absent", cancel.Token);
            using HttpResponseMessage dropped = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("absent", await dropped.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreSame(changed, dropped.RequestMessage);
            await server.DisposeAsync();
            await landed.DisposeAsync();
        }

        Task<ManagedQuicConnection> acceptedKeep = next.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler again = Handler();
        using HttpClient keepClient = new(again, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage same = Request("https://localhost:" + nextPort + "/keep");
        same.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
        Task<HttpResponseMessage> keptPending = keepClient.SendAsync(same, cancel.Token);
        ManagedQuicConnection keepServer = await acceptedKeep;
        ManagedQuicStream keepHop = await keepServer.AcceptInboundStreamAsync(cancel.Token);
        (string keepPath, string keptAuthorization) = await ReadPathAndAuthorizationAsync(keepHop, cancel.Token);
        Assert.IsTrue(keepPath.EndsWith("/keep", StringComparison.Ordinal));
        Assert.AreEqual("Bearer secret", keptAuthorization);
        await WriteRedirectAsync(keepHop, "302", "/see", cancel.Token);
        keepHop = await keepServer.AcceptInboundStreamAsync(cancel.Token);
        (keepPath, keptAuthorization) = await ReadPathAndAuthorizationAsync(keepHop, cancel.Token);
        Assert.IsTrue(keepPath.EndsWith("/see", StringComparison.Ordinal));
        Assert.AreEqual("Bearer secret", keptAuthorization);
        await ReplyTextAsync(keepHop, "present", cancel.Token);
        using HttpResponseMessage kept = await keptPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("present", await kept.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(same, kept.RequestMessage);
        await keepServer.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3MultipleChoicesTurnsPostIntoGet()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/choice";
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, address)
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (string method, string path, string body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/choice", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(hop, "300", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (method, path, body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("GET", method);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual(string.Empty, body);
        await ReplyTextAsync(hop, "GET:", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("GET:", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(new Version(3, 0), response.Version);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectToHttpIsFetchedAsHttp11()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int clearPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> clearAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(
            hop,
            "302",
            "http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture) + "/land",
            cancel.Token);
        using TcpClient clear = await clearAccepted;
        await using NetworkStream stream = clear.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /land HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nclear"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("clear", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectReturnsToHttp3AfterACleartextHop()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int clearPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int quicPort = listener.LocalEndPoint.Port;
        Task<TcpClient> clearAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + quicPort.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(
            hop,
            "302",
            "http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture) + "/mid",
            cancel.Token);
        using TcpClient clear = await clearAccepted;
        await using NetworkStream stream = clear.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /mid HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        string back = "https://127.0.0.1:" + quicPort.ToString(CultureInfo.InvariantCulture) + "/land";
        await stream.WriteAsync(
            System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: " + back + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
            cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal), path);
        await ReplyTextAsync(hop, "landed", cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("landed", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(new Version(3, 0), response.Version);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3TemporaryRedirectKeepsThePostBodyOnACleartextHop()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int clearPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> clearAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/keep")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        (string method, string path, string body) = await ReadPostedRequestAsync(hop, cancel.Token);
        Assert.AreEqual("POST", method);
        Assert.IsTrue(path.EndsWith("/keep", StringComparison.Ordinal));
        Assert.AreEqual("payload", body);
        await WriteRedirectAsync(
            hop,
            "307",
            "http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture) + "/land",
            cancel.Token);
        using TcpClient clear = await clearAccepted;
        await using NetworkStream stream = clear.GetStream();
        (string headers, string posted) = await ReadHttpRequestWithBodyAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("POST /land HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        Assert.AreEqual("payload", posted);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 12\r\nConnection: close\r\n\r\nPOST:payload"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("POST:payload", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3CleartextHopDecompressesGzip()
    {
        using var encoded = new MemoryStream();
        using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write("hello"u8);
        }

        byte[] payload = encoded.ToArray();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int clearPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> clearAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        handler.AutomaticDecompression = DecompressionMethods.GZip;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(
            hop,
            "302",
            "http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture) + "/land",
            cancel.Token);
        using TcpClient clear = await clearAccepted;
        await using NetworkStream stream = clear.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /land HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        Assert.IsTrue(headers.Contains("Accept-Encoding:", StringComparison.OrdinalIgnoreCase), headers);
        byte[] status = System.Text.Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: " + payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(status, cancel.Token);
        await stream.WriteAsync(payload, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("hello", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3CleartextHopSendsAStoredCookie()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int clearPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> clearAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        handler.UseCookies = true;
        CookieContainer cookies = new();
        cookies.Add(new Uri("http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture) + "/"), new Cookie("sid", "abc"));
        handler.CookieContainer = cookies;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(
            hop,
            "302",
            "http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture) + "/land",
            cancel.Token);
        using TcpClient clear = await clearAccepted;
        await using NetworkStream stream = clear.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /land HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        Assert.IsTrue(headers.Contains("Cookie: sid=abc", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nabc"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("abc", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3CleartextHopStoresASetCookie()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int clearPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        string clearHost = "http://127.0.0.1:" + clearPort.ToString(CultureInfo.InvariantCulture);
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> clearAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        handler.UseCookies = true;
        CookieContainer cookies = new();
        handler.CookieContainer = cookies;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(hop, "302", clearHost + "/land", cancel.Token);
        using (TcpClient clear = await clearAccepted)
        await using (NetworkStream stream = clear.GetStream())
        {
            string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
            Assert.IsTrue(headers.StartsWith("GET /land HTTP/1.1\r\n", StringComparison.Ordinal), headers);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nSet-Cookie: sid=fromhop; Path=/\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), cancel.Token);
        }

        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("fromhop", cookies.GetCookies(new Uri(clearHost + "/")).FirstOrDefault(static cookie => cookie.Name == "sid")?.Value);
        await server.DisposeAsync();

        Task<TcpClient> againAccepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        using HttpRequestMessage again = new(HttpMethod.Get, clearHost + "/again")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> second = client.SendAsync(again, cancel.Token);
        using TcpClient next = await againAccepted;
        await using NetworkStream nextStream = next.GetStream();
        string nextHeaders = await ReadHttpHeadersAsync(nextStream, cancel.Token);
        Assert.IsTrue(nextHeaders.StartsWith("GET /again HTTP/1.1\r\n", StringComparison.Ordinal), nextHeaders);
        Assert.IsTrue(nextHeaders.Contains("Cookie: sid=fromhop", StringComparison.Ordinal), nextHeaders);
        await nextStream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nagain"u8.ToArray(), cancel.Token);
        using HttpResponseMessage secondResponse = await second.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("again", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(again, secondResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RedirectStopsWhenTheRequestIsCancelled()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var requestCancel = new CancellationTokenSource();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/from");
        Task<HttpResponseMessage> pending = client.SendAsync(request, requestCancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(hop, cancel.Token);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        await WriteRedirectAsync(hop, "302", "/land", cancel.Token);
        hop = await server.AcceptInboundStreamAsync(cancel.Token);
        DateTime started = DateTime.UtcNow;
        requestCancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ReusesOneConnectionForTheSameAuthority()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage first = Request(address);
        Task<HttpResponseMessage> pending = client.SendAsync(first, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage firstResponse = await pending;
        Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));

        using HttpRequestMessage second = Request(address);
        Task<HttpResponseMessage> again = client.SendAsync(second, cancel.Token);
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage secondResponse = await again;
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));

        using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try
        {
            ManagedQuicConnection extra = await listener.AcceptConnectionAsync(late.Token);
            await extra.DisposeAsync();
            Assert.Fail("A second HTTP/3 connection was opened.");
        }
        catch (OperationCanceledException)
        {
        }

        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3GoAwayOpensAnotherConnection()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage first = Request(address);
        Task<HttpResponseMessage> pending = client.SendAsync(first, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage firstResponse = await pending;
        Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));

        await SendGoAwayAsync(server, 0, cancel.Token);
        await handler.Pool.GoAwayObserved.WaitAsync(cancel.Token);
        Assert.AreEqual(0, handler.Pool.ConnectionCount);

        Task<ManagedQuicConnection> next = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage second = Request(address);
        Task<HttpResponseMessage> again = client.SendAsync(second, cancel.Token);
        ManagedQuicConnection server2 = await next;
        await ReplyAsync(server2, cancel.Token);
        using HttpResponseMessage secondResponse = await again;
        Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        await server.DisposeAsync();
        await server2.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3GoAwayClosesTheConnectionWhenTheBodyFinishes()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(1, handler.Pool.ConnectionCount);
        await SendGoAwayAsync(server, 0, cancel.Token);
        await handler.Pool.GoAwayObserved.WaitAsync(cancel.Token);
        Assert.AreEqual(1, handler.Pool.ConnectionCount);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(0, handler.Pool.ConnectionCount);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3DynamicTableDecodesAPeerInsert()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        await using QpackContext table = new(Http3Client.TableCapacity);
        table.MaxTableCapacityFromPeer = Http3Client.TableCapacity;
        table.OutboundEncoderTable.Insert("x-dyn", "yes", null);
        byte[] block = QpackEncoder.Encode([(":status", "200"), ("x-dyn", "yes")], table);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await SendEncoderInsertAsync(server, "x-dyn", "yes", cancel.Token);
        await handler.Pool.EncoderInsertObserved.WaitAsync(cancel.Token);
        await ReplyWithBlockAsync(server, block, cancel.Token);
        using HttpResponseMessage response = await pending;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues("x-dyn", out IEnumerable<string>? values));
        Assert.AreEqual("yes", values!.Single());
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcUsesTheAdvertisedPort()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                response.Headers.Append("Alt-Svc", "h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=60");
                return "tcp";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
        Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
        ManagedQuicConnection quic = await accepted;
        await ReplyAsync(quic, cancel.Token);
        using HttpResponseMessage secondResponse = await pending;
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual(new Version(3, 0), secondResponse.Version);
        Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        await quic.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcClearThenH3UsesTheAdvertisedPort()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                response.Headers.Append("Alt-Svc", "clear, h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=60");
                return "tcp";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
        Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
        ManagedQuicConnection quic = await accepted;
        await ReplyAsync(quic, cancel.Token);
        using HttpResponseMessage secondResponse = await pending;
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual(new Version(3, 0), secondResponse.Version);
        Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(second, secondResponse.RequestMessage);
        await quic.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcExpiresWhenMaElapses()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        int tcpHits = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                int hit = Interlocked.Increment(ref tcpHits);
                if (hit == 1)
                {
                    response.Headers.Append("Alt-Svc", "h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=2");
                    return "tcp";
                }

                return "stayed";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using (HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        })
        {
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
        }

        DateTimeOffset notedAt = DateTimeOffset.UtcNow;
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using (HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        })
        {
            Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
            ManagedQuicConnection quic = await accepted;
            await ReplyAsync(quic, cancel.Token);
            using HttpResponseMessage secondResponse = await pending;
            Assert.AreEqual(new Version(3, 0), secondResponse.Version);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            await quic.DisposeAsync();
        }

        TimeSpan remaining = notedAt.AddSeconds(2.5) - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, cancel.Token);
        }

        using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        Task<ManagedQuicConnection> refused = listener.AcceptConnectionAsync(late.Token).AsTask();
        using HttpRequestMessage third = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> stayed = client.SendAsync(third, cancel.Token);
        try
        {
            ManagedQuicConnection extra = await refused;
            await extra.DisposeAsync();
            Assert.Fail("HTTP/3 was used after ma elapsed.");
        }
        catch (OperationCanceledException)
        {
        }

        using HttpResponseMessage thirdResponse = await stayed;
        Assert.AreEqual("stayed", await thirdResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, thirdResponse.Version.Major);
        Assert.AreSame(third, thirdResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcMissingMaUsesTheAdvertisedPort()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                response.Headers.Append("Alt-Svc", "h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"");
                return "tcp";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
        Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
        ManagedQuicConnection quic = await accepted;
        await ReplyAsync(quic, cancel.Token);
        using HttpResponseMessage secondResponse = await pending;
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual(new Version(3, 0), secondResponse.Version);
        Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(second, secondResponse.RequestMessage);
        await quic.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcMaZeroDoesNotUpgrade()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                response.Headers.Append("Alt-Svc", "h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=0");
                return "tcp";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using (HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token))
        {
            Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
        }

        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
        using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        try
        {
            ManagedQuicConnection extra = await listener.AcceptConnectionAsync(late.Token);
            await extra.DisposeAsync();
            Assert.Fail("HTTP/3 was used after ma=0.");
        }
        catch (OperationCanceledException)
        {
        }

        using HttpResponseMessage secondResponse = await pending;
        Assert.AreEqual("tcp", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcClearDropsTheCachedPort()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        int tcpHits = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                int hit = Interlocked.Increment(ref tcpHits);
                if (hit == 1)
                {
                    response.Headers.Append("Alt-Svc", "h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=60");
                    return "tcp";
                }

                if (hit == 2)
                {
                    response.Headers.Append("Alt-Svc", "clear");
                    return "cleared";
                }

                return "stayed";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using (HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        })
        {
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
        }

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using (HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        })
        {
            Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
            ManagedQuicConnection quic = await accepted;
            await ReplyAsync(quic, cancel.Token);
            using HttpResponseMessage secondResponse = await pending;
            Assert.AreEqual(new Version(3, 0), secondResponse.Version);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            await quic.DisposeAsync();
        }

        using (HttpRequestMessage clear = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        })
        {
            using HttpResponseMessage clearResponse = await client.SendAsync(clear, cancel.Token);
            Assert.AreEqual("cleared", await clearResponse.Content.ReadAsStringAsync(cancel.Token));
        }

        using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        Task<ManagedQuicConnection> refused = listener.AcceptConnectionAsync(late.Token).AsTask();
        using HttpRequestMessage third = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> stayed = client.SendAsync(third, cancel.Token);
        try
        {
            ManagedQuicConnection extra = await refused;
            await extra.DisposeAsync();
            Assert.Fail("HTTP/3 was used after Alt-Svc: clear.");
        }
        catch (OperationCanceledException)
        {
        }

        using HttpResponseMessage thirdResponse = await stayed;
        Assert.AreEqual("stayed", await thirdResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, thirdResponse.Version.Major);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcIgnoresADifferentHost()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        int quicPort = listener.LocalEndPoint.Port;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                response.Headers.Append(
                    "Alt-Svc",
                    "h3=\"other.example:" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=60");
                return "tcp";
            });
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
        Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
        using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        Task<ManagedQuicConnection> refused = listener.AcceptConnectionAsync(late.Token).AsTask();
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(second, cancel.Token);
        try
        {
            ManagedQuicConnection extra = await refused;
            await extra.DisposeAsync();
            Assert.Fail("HTTP/3 was used for a different Alt-Svc host.");
        }
        catch (OperationCanceledException)
        {
        }

        using HttpResponseMessage secondResponse = await pending;
        Assert.AreEqual("tcp", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, secondResponse.Version.Major);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3AltSvcFallsBackWhenTheUpgradeHandshakeFails()
    {
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int quicPort = ((IPEndPoint)udp.LocalEndPoint!).Port;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/tcp", (HttpResponse response) =>
            {
                response.Headers.Append("Alt-Svc", "h3=\":" + quicPort.ToString(CultureInfo.InvariantCulture) + "\"; ma=60");
                return "tcp";
            });
        });
        using TitaniumHttpHandler handler = Handler();
        handler.EnableAltSvc = true;
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(400);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first);
        Assert.AreEqual("tcp", await firstResponse.Content.ReadAsStringAsync());
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        DateTime started = DateTime.UtcNow;
        using HttpResponseMessage secondResponse = await client.SendAsync(second);
        string body = await secondResponse.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode, body);
        Assert.AreEqual("tcp", body);
        Assert.AreNotEqual(3, secondResponse.Version.Major);
        Assert.AreSame(second, secondResponse.RequestMessage);
        Assert.AreEqual("https", secondResponse.RequestMessage!.RequestUri!.Scheme);
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3HeadersReturnBeforeTheBody()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream stream = await HeadersAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        await WriteFrameAsync(stream, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await stream.CompleteWritesAsync(cancel.Token);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3TrailersArriveWhileTheBodyIsRead()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream stream = await HeadersAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await WriteFrameAsync(stream, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        byte[] trailer = QpackEncoder.Encode([("x-sum", "2")]);
        await WriteFrameAsync(stream, Http3FrameType.Headers, trailer, cancel.Token);
        await stream.CompleteWritesAsync(cancel.Token);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.IsTrue(response.TrailingHeaders.TryGetValues("x-sum", out IEnumerable<string>? values));
        Assert.AreEqual("2", values!.Single());
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3UnknownFrameWhileTheBodyIsReadIsSkipped()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream stream = await HeadersAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await WriteFrameAsync(stream, Http3FrameType.Data, "ab"u8.ToArray(), cancel.Token);
        await WriteFrameAsync(stream, 0x21, "no"u8.ToArray(), cancel.Token);
        await WriteFrameAsync(stream, Http3FrameType.Data, "cd"u8.ToArray(), cancel.Token);
        await stream.CompleteWritesAsync(cancel.Token);
        Assert.AreEqual("abcd", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3EmptyDataFrameWhileTheBodyIsReadIsSkipped()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream stream = await HeadersAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await WriteFrameAsync(stream, Http3FrameType.Data, "ab"u8.ToArray(), cancel.Token);
        await WriteFrameAsync(stream, Http3FrameType.Data, [], cancel.Token);
        await WriteFrameAsync(stream, Http3FrameType.Data, "cd"u8.ToArray(), cancel.Token);
        await stream.CompleteWritesAsync(cancel.Token);
        Assert.AreEqual("abcd", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ResponseContentTypeIsReadable()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        byte[] headers = QpackEncoder.Encode([(":status", "200"), ("content-type", "text/plain")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, headers, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ResponseContentLengthIsReadable()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        byte[] headers = QpackEncoder.Encode([(":status", "200"), ("content-length", "2")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, headers, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(2, response.Content.Headers.ContentLength);
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ResponseKeepsEveryValueOfARepeatedHeader()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        byte[] headers = QpackEncoder.Encode([(":status", "200"), ("x-trace", "one"), ("x-trace", "two")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, headers, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.IsTrue(response.Headers.TryGetValues("x-trace", out IEnumerable<string>? values));
        CollectionAssert.AreEqual(TraceOneTwo, values!.ToArray());
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3NotFoundIsReturnedWithItsBody()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/missing");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        byte[] headers = QpackEncoder.Encode([(":status", "404")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, headers, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "missing"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("missing", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("/missing", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3HeadSendsTheMethodAndReturnsAnEmptyBody()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Head, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? requestHeaders = await ReadFrameAsync(inbound, cancel.Token);
        Assert.IsNotNull(requestHeaders);
        string method = string.Empty;
        string path = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(requestHeaders))
        {
            if (name == ":method")
            {
                method = value;
            }
            else if (name == ":path")
            {
                path = value;
            }
        }

        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        byte[] headers = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, headers, cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("HEAD", method);
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3NoContentIsReturnedWithAnEmptyBody()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ListenHttp3Async(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        string path = await ReadRequestPathAsync(inbound, cancel.Token);
        byte[] headers = QpackEncoder.Encode([(":status", "204")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, headers, cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("/hello", path);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3IdleConnectionIsNotReused()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using TitaniumHttpHandler handler = Handler();
        handler.PooledConnectionIdleTimeout = TimeSpan.FromMilliseconds(200);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<ManagedQuicConnection> firstAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage firstRequest = Request(address);
        Task<HttpResponseMessage> firstPending = client.SendAsync(firstRequest, cancel.Token);
        ManagedQuicConnection firstServer = await firstAccepted;
        await ReplyAsync(firstServer, cancel.Token);
        using HttpResponseMessage firstResponse = await firstPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, firstResponse.StatusCode);
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancel.Token);
        Task<ManagedQuicConnection> secondAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage secondRequest = Request(address);
        Task<HttpResponseMessage> secondPending = client.SendAsync(secondRequest, cancel.Token);
        ManagedQuicConnection secondServer = await secondAccepted.WaitAsync(TimeSpan.FromSeconds(3), cancel.Token);
        await ReplyAsync(secondServer, cancel.Token);
        using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        await firstServer.DisposeAsync();
        await secondServer.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ConnectionLifetimeOpensAnotherConnection()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using TitaniumHttpHandler handler = Handler();
        handler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(200);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<ManagedQuicConnection> firstAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage firstRequest = Request(address);
        Task<HttpResponseMessage> firstPending = client.SendAsync(firstRequest, cancel.Token);
        ManagedQuicConnection firstServer = await firstAccepted;
        await ReplyAsync(firstServer, cancel.Token);
        using HttpResponseMessage firstResponse = await firstPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, firstResponse.StatusCode);
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancel.Token);
        Task<ManagedQuicConnection> secondAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using HttpRequestMessage secondRequest = Request(address);
        Task<HttpResponseMessage> secondPending = client.SendAsync(secondRequest, cancel.Token);
        ManagedQuicConnection secondServer = await secondAccepted.WaitAsync(TimeSpan.FromSeconds(3), cancel.Token);
        await ReplyAsync(secondServer, cancel.Token);
        using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        await firstServer.DisposeAsync();
        await secondServer.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3SequentialRequestsReuseOneConnectionPastPeerLimit()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<ManagedQuicConnection> firstAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        ManagedQuicConnection firstServer = null!;
        for (int i = 0; i < 20; i++)
        {
            using HttpRequestMessage request = Request(address);
            Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
            if (i == 0)
            {
                firstServer = await firstAccepted;
            }

            await ReplyAsync(firstServer, cancel.Token);
            using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try
        {
            ManagedQuicConnection extra = await listener.AcceptConnectionAsync(late.Token);
            await extra.DisposeAsync();
            Assert.Fail("A second HTTP/3 connection was opened for sequential requests.");
        }
        catch (OperationCanceledException)
        {
        }

        await firstServer.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3ConcurrentRequestsBeyondPeerLimitOpenAnotherConnection()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<ManagedQuicConnection> firstAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> secondAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using var serving = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);

        static async Task ServeAsync(ManagedQuicConnection server, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    ManagedQuicStream stream = await server.AcceptInboundStreamAsync(token);
                    await ReplyOnAcceptedAsync(stream, token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        const int Concurrent = 20;
        Task<HttpResponseMessage>[] pending = new Task<HttpResponseMessage>[Concurrent];
        for (int i = 0; i < Concurrent; i++)
        {
            pending[i] = client.SendAsync(Request(address), cancel.Token);
        }

        ManagedQuicConnection firstServer = await firstAccepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Task firstServe = ServeAsync(firstServer, serving.Token);
        ManagedQuicConnection secondServer = await secondAccepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Task secondServe = ServeAsync(secondServer, serving.Token);

        HttpResponseMessage[] responses = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(20), cancel.Token);
        foreach (HttpResponseMessage response in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            response.Dispose();
        }

        Assert.AreEqual(2, handler.Pool.ConnectionCount);
        serving.Cancel();
        try
        {
            await Task.WhenAll(firstServe, secondServe).WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        catch (OperationCanceledException)
        {
        }

        await firstServer.DisposeAsync();
        await secondServer.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3WaitsInsteadOfPassingMaxConnectionsPerServer()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using TitaniumHttpHandler handler = Handler();
        handler.MaxConnectionsPerServer = 1;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<ManagedQuicConnection> firstAccepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<HttpResponseMessage>[] heldTasks = new Task<HttpResponseMessage>[16];
        for (int i = 0; i < heldTasks.Length; i++)
        {
            heldTasks[i] = client.SendAsync(Request(address), cancel.Token);
        }

        ManagedQuicConnection firstServer = await firstAccepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        ManagedQuicStream[] heldStreams = new ManagedQuicStream[heldTasks.Length];
        for (int i = 0; i < heldStreams.Length; i++)
        {
            heldStreams[i] = await firstServer.AcceptInboundStreamAsync(cancel.Token);
        }

        // Accepting a stream only allocates its numeric id; wait for every held request so all 16 stream
        // slots are in use before the extra request is queued, otherwise it can take one of the 16 slots
        // and a held request becomes the queued one.
        for (int i = 0; i < heldStreams.Length; i++)
        {
            await ReadRequestAsync(heldStreams[i], cancel.Token);
        }

        using HttpRequestMessage extra = Request(address);
        Task<HttpResponseMessage> extraPending = client.SendAsync(extra, cancel.Token);
        using var probe = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        Task<ManagedQuicConnection> refused = listener.AcceptConnectionAsync(probe.Token).AsTask();
        try
        {
            ManagedQuicConnection unexpected = await refused;
            await unexpected.DisposeAsync();
            Assert.Fail("A second HTTP/3 connection was opened while the first was busy.");
        }
        catch (OperationCanceledException)
        {
        }

        await WriteReplyAsync(heldStreams[0], cancel.Token);
        Task<HttpResponseMessage> completed = await Task.WhenAny(heldTasks).WaitAsync(TimeSpan.FromSeconds(20), cancel.Token);
        using HttpResponseMessage heldResponse = await completed.WaitAsync(TimeSpan.FromSeconds(20), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, heldResponse.StatusCode);

        ManagedQuicStream extraStream = await firstServer.AcceptInboundStreamAsync(cancel.Token);
        await ReplyOnAcceptedAsync(extraStream, cancel.Token);
        using HttpResponseMessage extraResponse = await extraPending.WaitAsync(TimeSpan.FromSeconds(20), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, extraResponse.StatusCode);

        for (int i = 1; i < heldStreams.Length; i++)
        {
            await WriteReplyAsync(heldStreams[i], cancel.Token);
        }

        HttpResponseMessage[] remaining = await Task.WhenAll(heldTasks).WaitAsync(TimeSpan.FromSeconds(20), cancel.Token);
        foreach (HttpResponseMessage response in remaining)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            if (!ReferenceEquals(response, heldResponse))
            {
                response.Dispose();
            }
        }

        await firstServer.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3BodyReadStopsWhenCancelled()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await HeadersAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancel.Token);
        using var readCancel = new CancellationTokenSource();
        ValueTask<int> read = body.ReadAsync(new byte[8], readCancel.Token);
        readCancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await read);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3RequestInsertsAFieldThatIsNotInTheStaticTable()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        Task<HttpResponseMessage> first = client.SendAsync(Request(address), cancel.Token);
        ManagedQuicConnection server = await accepted;
        QpackContext table = new(4096);
        Task reading = ReadClientEncoderAsync(server, table, cancel.Token);
        await SendQpackSettingsAsync(server, cancel.Token);
        await ReplyOnceAsync(server, cancel.Token);
        using HttpResponseMessage warmed = await first.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, warmed.StatusCode);
        await handler.Pool.PeerSettingsObserved.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);

        using HttpRequestMessage request = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("x-row", "alpha");
        Task<HttpResponseMessage> second = client.SendAsync(request, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[]? headers = null;
        while (await ReadFrameAsync(inbound, cancel.Token) is byte[] frame)
        {
            headers = frame;
            break;
        }

        Assert.IsNotNull(headers);
        List<(string Name, string Value)> fields = await DecodeWhenInsertedAsync(headers!, table, cancel.Token);
        Assert.IsTrue(fields.Exists(static field => field.Name == "x-row" && field.Value == "alpha"));
        await ReplyOnStreamAsync(inbound, cancel.Token);
        using HttpResponseMessage response = await second.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        cancel.Cancel();
        await reading;
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3LargeUploadAndDownloadMatchTheirHashes()
    {
        byte[] upload = Pattern(1024 * 1024);
        byte[] download = Pattern(1024 * 1024 + 17);
        string uploadHash = Convert.ToHexString(SHA256.HashData(upload));
        string downloadHash = Convert.ToHexString(SHA256.HashData(download));
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/blob")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(upload),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        using IncrementalHash received = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (await ReadTypedFrameAsync(inbound, cancel.Token) is (ulong type, byte[] payload))
        {
            if (type == Http3FrameType.Data)
            {
                received.AppendData(payload);
            }
        }

        byte[] block = QpackEncoder.Encode([(":status", "200"), ("x-upload-sha256", Convert.ToHexString(received.GetHashAndReset()))]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, block, cancel.Token);
        Task writing = WriteDownloadAsync(inbound, download, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues("x-upload-sha256", out IEnumerable<string>? hashes));
        Assert.AreEqual(uploadHash, hashes!.Single());
        await using Stream body = await response.Content.ReadAsStreamAsync(cancel.Token);
        using IncrementalHash got = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = new byte[8192];
        while (true)
        {
            int count = await body.ReadAsync(chunk, cancel.Token);
            if (count == 0)
            {
                break;
            }

            got.AppendData(chunk.AsSpan(0, count));
        }

        Assert.AreEqual(downloadHash, Convert.ToHexString(got.GetHashAndReset()));
        Assert.AreSame(request, response.RequestMessage);
        await writing;
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3StreamsALargeSingleDataFrame()
    {
        byte[] download = Pattern(256 * 1024 + 13);
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/large");
        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        byte[] block = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, block, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, download, cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        byte[] received = await response.Content.ReadAsByteArrayAsync(cancel.Token);
        CollectionAssert.AreEqual(download, received);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3LargeRequestHeaderUsesTheSeparateHeaderWritePath()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string address = "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/large-header";
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = Request(address);
            request.Headers.TryAddWithoutValidation("X-Large", new string('a', 70000));
            Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
            ManagedQuicConnection server = await accepted;
            await ReplyAsync(server, cancel.Token);
            using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            if (attempt == 0)
            {
                accepted = Task.FromResult(server);
            }
        }

        await accepted.Result.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3OversizedMetadataFrameIsRejectedBeforeReading()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = Request("https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/oversized");
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        byte[] header = new byte[16];
        int written = Http3FrameCodec.WriteHeader(header, Http3FrameType.Headers, 70000);
        await inbound.WriteAsync(header.AsMemory(0, written), cancel.Token);
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        Assert.AreEqual("The HTTP/3 metadata frame is longer than the pooled limit.", error.Message);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11AgainstLoopbackReturnsTheBody()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/", (HttpRequest request) => request.Protocol);
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://localhost:" + server.Port.ToString() + "/")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("HTTP/1.1", await response.Content.ReadAsStringAsync());
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http10RequestIsSentAsHttp11()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/", (HttpRequest request) => request.Protocol),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/")
        {
            Version = new Version(1, 0),
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("HTTP/1.1", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreEqual(1, response.Version.Minor);
        Assert.AreEqual(new Version(1, 0), request.Version);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http10OrHigherUsesHttp2()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2OneOkAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = new Version(1, 0),
                VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreEqual(new Version(1, 0), request.Version);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11NotFoundIsReturnedWithItsBody()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/missing", () => Results.Text("missing", statusCode: 404)),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/missing")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, body);
        Assert.AreEqual("missing", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11HeadSendsTheMethodAndReturnsAnEmptyBody()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapMethods(
                "/hello",
                HeadMethod,
                (HttpRequest request) =>
                {
                    request.HttpContext.Response.Headers["X-Method"] = request.Method;
                    return Results.Text("ignored");
                }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Head, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual(string.Empty, body);
        Assert.IsTrue(response.Headers.TryGetValues("X-Method", out IEnumerable<string>? methods));
        Assert.AreEqual("HEAD", methods!.Single());
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11NoContentIsReturnedWithAnEmptyBody()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", () => Results.NoContent()),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode, body);
        Assert.AreEqual(string.Empty, body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PropertyChangeAfterTheFirstRequestThrows()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/ping", () => Results.Text("pong"));
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/ping")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual("pong", await response.Content.ReadAsStringAsync());
        InvalidOperationException ex = Assert.ThrowsExactly<InvalidOperationException>(() => handler.MaxConnectionsPerServer = 2);
        Assert.AreEqual("This instance has already started one or more requests. Properties can only be modified before sending the first request.", ex.Message);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11BodyReadStopsWhenCancelled()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/slow", async context =>
            {
                context.Response.ContentLength = 8;
                await context.Response.Body.FlushAsync();
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://localhost:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/slow")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancel.Token);
        using var readCancel = new CancellationTokenSource();
        ValueTask<int> read = body.ReadAsync(new byte[8], readCancel.Token);
        readCancel.Cancel();
        long started = Environment.TickCount64;
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await read);
        Assert.IsTrue(Environment.TickCount64 - started < 2000);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestStopsWhenCancelledBeforeTheStatusLine()
    {
        TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/wait", async context =>
            {
                arrived.TrySetResult();
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/wait")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var requestCancel = new CancellationTokenSource();
        Task<HttpResponseMessage> pending = client.SendAsync(request, requestCancel.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        long started = Environment.TickCount64;
        requestCancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
        Assert.IsTrue(Environment.TickCount64 - started < 2000);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ReusesAConnectionUntilItsLifetime()
    {
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/ping", () => Results.Text("pong")),
            () => Interlocked.Increment(ref connections));
        using TitaniumHttpHandler handler = Handler();
        handler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(300);
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/ping";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using (HttpResponseMessage firstResponse = await client.SendAsync(first))
        {
            Assert.AreEqual("pong", await firstResponse.Content.ReadAsStringAsync());
        }

        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using (HttpResponseMessage secondResponse = await client.SendAsync(second))
        {
            Assert.AreEqual("pong", await secondResponse.Content.ReadAsStringAsync());
        }

        Assert.AreEqual(1, connections);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        using HttpRequestMessage third = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage thirdResponse = await client.SendAsync(third);
        Assert.AreEqual("pong", await thirdResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(2, connections);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11WaitsInsteadOfPassingMaxConnectionsPerServer()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/hold", async () =>
            {
                started.TrySetResult();
                await release.Task;
                return Results.Text("done");
            }),
            () => Interlocked.Increment(ref connections));
        using TitaniumHttpHandler handler = Handler();
        handler.MaxConnectionsPerServer = 1;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hold";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> firstPending = client.SendAsync(first);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, connections);
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> secondPending = client.SendAsync(second);
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        Assert.AreEqual(1, connections);
        Assert.IsFalse(secondPending.IsCompleted);
        release.SetResult();
        using HttpResponseMessage firstResponse = await firstPending.WaitAsync(TimeSpan.FromSeconds(5));
        using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("done", await firstResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("done", await secondResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(1, connections);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestGoesThroughTheProxy()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string originUri = "http://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Get, originUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET " + originUri + " HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nproxy"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxy", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual(originUri, response.RequestMessage!.RequestUri!.AbsoluteUri);
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyCredentialsStayOffACleartextRequest()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
        {
            Credentials = new NetworkCredential("user", "secret"),
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string originUri = "http://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Get, originUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string host = "127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture);
        Assert.AreEqual("GET " + originUri + " HTTP/1.1\r\nHost: " + host + "\r\n\r\n", headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nproxy"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxy", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11CleartextUserInfoStaysOffTheProxyRequest()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
        {
            BypassProxyOnLocal = false,
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string host = "127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage request = new(HttpMethod.Get, "http://user:secret@" + host + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.AreEqual("GET http://" + host + "/hello HTTP/1.1\r\nHost: " + host + "\r\n\r\n", headers);
        Assert.IsFalse(headers.Contains("user", StringComparison.Ordinal), headers);
        Assert.IsFalse(headers.Contains("secret", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nproxy"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxy", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("user:secret", request.RequestUri!.UserInfo);
        Assert.AreSame(request, response.RequestMessage);
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11BypassOnLocalReachesTheOrigin()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("direct"));
        });
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
        {
            BypassProxyOnLocal = true,
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task winner = await Task.WhenAny(pending, proxyAccepted).WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        if (winner == proxyAccepted)
        {
            using TcpClient accepted = await proxyAccepted;
            Assert.Fail("The proxy accepted a connection.");
        }

        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("direct", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        bool arrived = false;
        try
        {
            using TcpClient proxyClient = await proxy.AcceptTcpClientAsync(extraLimit.Token);
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(arrived);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11BypassListReachesTheOrigin()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("listed"));
        });
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
        {
            BypassProxyOnLocal = false,
            BypassList = ["127\\.0\\.0\\.1"],
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task winner = await Task.WhenAny(pending, proxyAccepted).WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        if (winner == proxyAccepted)
        {
            using TcpClient accepted = await proxyAccepted;
            Assert.Fail("The proxy accepted a connection.");
        }

        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("listed", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        bool arrived = false;
        try
        {
            using TcpClient proxyClient = await proxy.AcceptTcpClientAsync(extraLimit.Token);
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(arrived);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UnmatchedBypassListStillTunnels()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("tunneled"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
        {
            BypassProxyOnLocal = false,
            BypassList = ["example\\.invalid"],
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
        Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("tunneled", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PostBodyReachesTheProxy()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string originUri = "http://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Post, originUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string raw = await ReadHttpHeadersAsync(stream, cancel.Token);
        int split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.IsTrue(split >= 0, raw);
        string headers = raw[..split];
        string tail = raw[(split + 4)..];
        Assert.IsTrue(headers.StartsWith("POST " + originUri + " HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        Assert.IsTrue(headers.EndsWith("\r\nContent-Length: 7", StringComparison.Ordinal), headers);
        Assert.IsFalse(headers.Contains("Transfer-Encoding", StringComparison.OrdinalIgnoreCase), headers);
        byte[] body = new byte[7];
        int copied = System.Text.Encoding.ASCII.GetBytes(tail, body);
        while (copied < body.Length)
        {
            int read = await stream.ReadAsync(body.AsMemory(copied), cancel.Token);
            Assert.IsTrue(read > 0);
            copied += read;
        }

        Assert.AreEqual("payload", System.Text.Encoding.ASCII.GetString(body));
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nproxy"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxy", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11HttpsPostBodyGoesThroughTheTunnel()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapPost("/hello", static async (HttpRequest httpRequest) =>
            {
                using StreamReader reader = new(httpRequest.Body);
                return Results.Text(await reader.ReadToEndAsync());
            });
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string authority = "127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        Assert.AreEqual("CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n", headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("payload", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11CallerHeaderGoesThroughTheTunnel()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", static (HttpRequest httpRequest) => Results.Text(httpRequest.Headers["X-Trace"].ToString()));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", "one"));
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string authority = "127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        Assert.AreEqual("CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n", headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("one", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ConnectResponseHeadersStillOpenTheTunnel()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("tunneled"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
        Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\nProxy-Agent: local\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("tunneled", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11TunnelIsReusedForTheNextRequest()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("ok"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
        Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage first = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual("ok", await first.Content.ReadAsStringAsync(cancel.Token));
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> secondPending = client.SendAsync(second, cancel.Token);
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        bool anotherConnection = false;
        try
        {
            using TcpClient extra = await proxy.AcceptTcpClientAsync(extraLimit.Token);
            anotherConnection = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.IsFalse(anotherConnection);
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, secondResponse.Version.Major);
        Assert.AreSame(second, secondResponse.RequestMessage);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11TunnelLifetimeOpensAnotherConnection()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("ok"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(200);
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
        List<TcpClient> clients = [];
        List<Task> copies = [];
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
            TcpClient firstProxy = await proxy.AcceptTcpClientAsync(cancel.Token);
            clients.Add(firstProxy);
            NetworkStream firstStream = firstProxy.GetStream();
            string headers = await ReadHttpHeadersAsync(firstStream, cancel.Token);
            Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
            await firstStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
            TcpClient firstOrigin = new();
            clients.Add(firstOrigin);
            await firstOrigin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
            NetworkStream firstOriginStream = firstOrigin.GetStream();
            copies.Add(CopyBytesAsync(firstStream, firstOriginStream, cancel.Token));
            copies.Add(CopyBytesAsync(firstOriginStream, firstStream, cancel.Token));
            using HttpResponseMessage first = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("ok", await first.Content.ReadAsStringAsync(cancel.Token));
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancel.Token);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> secondPending = client.SendAsync(second, cancel.Token);
            TcpClient secondProxy = await proxy.AcceptTcpClientAsync(cancel.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            clients.Add(secondProxy);
            NetworkStream secondStream = secondProxy.GetStream();
            string secondHeaders = await ReadHttpHeadersAsync(secondStream, cancel.Token);
            Assert.IsTrue(secondHeaders.StartsWith(connect, StringComparison.Ordinal), secondHeaders);
            await secondStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
            TcpClient secondOrigin = new();
            clients.Add(secondOrigin);
            await secondOrigin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
            NetworkStream secondOriginStream = secondOrigin.GetStream();
            copies.Add(CopyBytesAsync(secondStream, secondOriginStream, cancel.Token));
            copies.Add(CopyBytesAsync(secondOriginStream, secondStream, cancel.Token));
            using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
        }
        finally
        {
            await cancel.CancelAsync();
            try
            {
                await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
            {
            }

            foreach (TcpClient clientSocket in clients)
            {
                clientSocket.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11TunnelIdleTimeoutReusesTheConnection()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("ok"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.PooledConnectionIdleTimeout = TimeSpan.FromMilliseconds(200);
        handler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
        List<TcpClient> clients = [];
        List<Task> copies = [];
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
            TcpClient firstProxy = await proxy.AcceptTcpClientAsync(cancel.Token);
            clients.Add(firstProxy);
            NetworkStream firstStream = firstProxy.GetStream();
            string headers = await ReadHttpHeadersAsync(firstStream, cancel.Token);
            Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
            await firstStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
            TcpClient firstOrigin = new();
            clients.Add(firstOrigin);
            await firstOrigin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
            NetworkStream firstOriginStream = firstOrigin.GetStream();
            copies.Add(CopyBytesAsync(firstStream, firstOriginStream, cancel.Token));
            copies.Add(CopyBytesAsync(firstOriginStream, firstStream, cancel.Token));
            using HttpResponseMessage first = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("ok", await first.Content.ReadAsStringAsync(cancel.Token));
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancel.Token);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> secondPending = client.SendAsync(second, cancel.Token);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool anotherConnection = false;
            try
            {
                TcpClient extra = await proxy.AcceptTcpClientAsync(extraLimit.Token);
                clients.Add(extra);
                anotherConnection = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(anotherConnection);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
        }
        finally
        {
            await cancel.CancelAsync();
            try
            {
                await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
            {
            }

            foreach (TcpClient clientSocket in clients)
            {
                clientSocket.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11TunnelWaitsAtOneConnection()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/hold", async () =>
            {
                started.TrySetResult();
                await release.Task;
                return Results.Text("done");
            }),
            () => Interlocked.Increment(ref connections));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        List<TcpClient> clients = [];
        List<Task> copies = [];
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.UseProxy = true;
            handler.MaxConnectionsPerServer = 1;
            handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hold";
            string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> firstPending = client.SendAsync(first, cancel.Token);
            TcpClient firstProxy = await proxy.AcceptTcpClientAsync(cancel.Token);
            clients.Add(firstProxy);
            NetworkStream stream = firstProxy.GetStream();
            string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
            Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
            await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
            TcpClient origin = new();
            clients.Add(origin);
            await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
            NetworkStream originStream = origin.GetStream();
            copies.Add(CopyBytesAsync(stream, originStream, cancel.Token));
            copies.Add(CopyBytesAsync(originStream, stream, cancel.Token));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(1, connections);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> secondPending = client.SendAsync(second, cancel.Token);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(400));
            bool anotherConnection = false;
            try
            {
                TcpClient extra = await proxy.AcceptTcpClientAsync(extraLimit.Token);
                clients.Add(extra);
                anotherConnection = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(anotherConnection);
            Assert.IsFalse(secondPending.IsCompleted);
            Assert.AreEqual(1, connections);
            release.TrySetResult();
            using HttpResponseMessage firstResponse = await firstPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("done", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("done", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, firstResponse.Version.Major);
            Assert.AreEqual(1, secondResponse.Version.Major);
            Assert.AreSame(first, firstResponse.RequestMessage);
            Assert.AreSame(second, secondResponse.RequestMessage);
            Assert.AreEqual(1, connections);
        }
        finally
        {
            release.TrySetResult();
            await cancel.CancelAsync();
            try
            {
                await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
            {
            }

            foreach (TcpClient clientSocket in clients)
            {
                clientSocket.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SecondOriginWaitsWhileTheFirstRequestIsOutstanding()
    {
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstConnections = 0;
        int secondConnections = 0;
        await using LoopbackServer firstServer = await LoopbackServer.StartAsync(
            app => app.MapGet("/hold", async () =>
            {
                firstStarted.TrySetResult();
                await firstRelease.Task;
                return Results.Text("one");
            }),
            () => Interlocked.Increment(ref firstConnections));
        await using LoopbackServer secondServer = await LoopbackServer.StartAsync(
            app => app.MapGet("/hold", async () =>
            {
                secondStarted.TrySetResult();
                await secondRelease.Task;
                return Results.Text("two");
            }),
            () => Interlocked.Increment(ref secondConnections));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        List<TcpClient> clients = [];
        List<Task> copies = [];
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.UseProxy = true;
            handler.MaxConnectionsPerServer = 1;
            handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };

            async Task OpenAsync(int port)
            {
                TcpClient accepted = await proxy.AcceptTcpClientAsync(cancel.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
                clients.Add(accepted);
                NetworkStream stream = accepted.GetStream();
                string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
                string connect = "CONNECT 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
                Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
                await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
                TcpClient origin = new();
                clients.Add(origin);
                await origin.ConnectAsync(IPAddress.Loopback, port, cancel.Token);
                NetworkStream originStream = origin.GetStream();
                copies.Add(CopyBytesAsync(stream, originStream, cancel.Token));
                copies.Add(CopyBytesAsync(originStream, stream, cancel.Token));
            }

            string firstAddress = "https://127.0.0.1:" + firstServer.Port.ToString(CultureInfo.InvariantCulture) + "/hold";
            string secondAddress = "https://127.0.0.1:" + secondServer.Port.ToString(CultureInfo.InvariantCulture) + "/hold";
            using HttpRequestMessage first = new(HttpMethod.Get, firstAddress)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> firstPending = client.SendAsync(first, cancel.Token);
            await OpenAsync(firstServer.Port);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            using HttpRequestMessage second = new(HttpMethod.Get, secondAddress)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> secondPending = client.SendAsync(second, cancel.Token);
            Task<TcpClient> secondAccept = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
            await Task.Delay(TimeSpan.FromMilliseconds(400), cancel.Token);
            Assert.IsFalse(secondAccept.IsCompleted);
            Assert.IsFalse(secondPending.IsCompleted);
            Assert.AreEqual(1, firstConnections);
            Assert.AreEqual(0, secondConnections);
            firstRelease.TrySetResult();
            using HttpResponseMessage firstResponse = await firstPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("one", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreSame(first, firstResponse.RequestMessage);
            await cancel.CancelAsync();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await secondPending);
            try
            {
                await secondAccept;
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
            await cancel.CancelAsync();
            try
            {
                await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
            {
            }

            foreach (TcpClient clientSocket in clients)
            {
                clientSocket.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UseProxyFalseIgnoresTheProxy()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "http://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await originAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\norigin"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("origin", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.IsFalse(proxyAccepted.IsCompleted);
        proxy.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11HttpsRequestTunnelsThroughTheProxy()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("tunneled"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string connect = "CONNECT 127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n";
        Assert.IsTrue(headers.StartsWith(connect, StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("tunneled", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyCredentialsStayOffTheConnectRequest()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/hello", () => Results.Text("tunneled"));
        });
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
        {
            Credentials = new NetworkCredential("user", "secret"),
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello";
        using HttpRequestMessage request = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        string authority = "127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        string connect = "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n";
        Assert.AreEqual(connect, headers);
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancel.Token);
        using TcpClient origin = new();
        await origin.ConnectAsync(IPAddress.Loopback, server.Port, cancel.Token);
        await using NetworkStream originStream = origin.GetStream();
        Task forward = CopyBytesAsync(stream, originStream, cancel.Token);
        Task backward = CopyBytesAsync(originStream, stream, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("tunneled", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        cancel.Cancel();
        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestWithAProxyFailsBeforeAConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TcpListener origin = new(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint!).Port;
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request, cancel.Token));
        Assert.IsTrue(HasMessage(ex, "unable to establish HTTP/2 connection"), ex.ToString());
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        Task<TcpClient> proxyAccept = proxy.AcceptTcpClientAsync(extraLimit.Token).AsTask();
        Task<TcpClient> originAccept = origin.AcceptTcpClientAsync(extraLimit.Token).AsTask();
        bool arrived = false;
        try
        {
            using TcpClient proxyClient = await proxyAccept;
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        try
        {
            using TcpClient originClient = await originAccept;
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(arrived);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2UseProxyFalseReachesTheOrigin()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener origin = new(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint!).Port;
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2OneOkAsync(origin, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.UseProxy = false;
            handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool proxyAccepted = false;
            try
            {
                using TcpClient proxyClient = await proxy.AcceptTcpClientAsync(extraLimit.Token);
                proxyAccepted = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(proxyAccepted);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            origin.Stop();
            proxy.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2OrLowerWithAProxyFailsBeforeAConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TcpListener origin = new(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint!).Port;
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request, cancel.Token));
        Assert.IsTrue(HasMessage(ex, "RequestVersionExact"), ex.ToString());
        Assert.IsTrue(HasMessage(ex, "unable to establish HTTP/2 connection"), ex.ToString());
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        Task<TcpClient> proxyAccept = proxy.AcceptTcpClientAsync(extraLimit.Token).AsTask();
        Task<TcpClient> originAccept = origin.AcceptTcpClientAsync(extraLimit.Token).AsTask();
        bool arrived = false;
        try
        {
            using TcpClient proxyClient = await proxyAccept;
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        try
        {
            using TcpClient originClient = await originAccept;
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(arrived);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11OrHigherWithAProxyFailsBeforeAConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TcpListener origin = new(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint!).Port;
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () =>
            await client.SendAsync(request, cancel.Token).WaitAsync(TimeSpan.FromSeconds(3), cancel.Token));
        Assert.IsTrue(HasMessage(ex, "RequestVersionExact"), ex.ToString());
        Assert.IsTrue(HasMessage(ex, "unable to establish HTTP/2 connection"), ex.ToString());
        using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
        Task<TcpClient> proxyAccept = proxy.AcceptTcpClientAsync(extraLimit.Token).AsTask();
        Task<TcpClient> originAccept = origin.AcceptTcpClientAsync(extraLimit.Token).AsTask();
        bool arrived = false;
        try
        {
            using TcpClient proxyClient = await proxyAccept;
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        try
        {
            using TcpClient originClient = await originAccept;
            arrived = true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
        }

        Assert.IsFalse(arrived);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyRefusalFailsBeforeTheTlsHandshake()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await using NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("CONNECT 127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        long started = Environment.TickCount64;
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancel.Token);
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.IsTrue(Environment.TickCount64 - started < 2000);
        Assert.IsTrue(HasMessage(ex, "The proxy refused the tunnel."), ex.ToString());
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyCloseFailsBeforeTheTlsHandshake()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("CONNECT 127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        long started = Environment.TickCount64;
        accepted.Close();
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.IsTrue(Environment.TickCount64 - started < 2000);
        Assert.IsTrue(HasMessage(ex, "The proxy closed the connection."), ex.ToString());
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyHeadersTooLongFailsBeforeTheTlsHandshake()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> originAccepted = origin.AcceptTcpClientAsync(cancel.Token).AsTask();
        Task<TcpClient> proxyAccepted = proxy.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = true;
        handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient accepted = await proxyAccepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        NetworkStream stream = accepted.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("CONNECT 127.0.0.1:" + originPort.ToString(CultureInfo.InvariantCulture) + " HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        byte[] huge = new byte[1024];
        huge.AsSpan().Fill((byte)'x');
        long started = Environment.TickCount64;
        await stream.WriteAsync(huge, cancel.Token);
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await pending);
        Assert.IsTrue(Environment.TickCount64 - started < 2000);
        Assert.IsTrue(HasMessage(ex, "The proxy response headers are too long."), ex.ToString());
        Assert.IsFalse(originAccepted.IsCompleted);
        origin.Stop();
    }

    private static bool HasMessage(Exception exception, string text)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains(text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task CopyBytesAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        try
        {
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
        catch (IOException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestIsCleartext()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> accepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient clear = await accepted;
        await using NetworkStream stream = clear.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nplain"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("plain", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("http", response.RequestMessage!.RequestUri!.Scheme);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task HttpVersion3OnAnHttpUriIsCleartextHttp11()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<TcpClient> accepted = tcp.AcceptTcpClientAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        handler.UseProxy = false;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        using TcpClient clear = await accepted;
        await using NetworkStream stream = clear.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, cancel.Token);
        Assert.IsTrue(headers.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), headers);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nplain"u8.ToArray(), cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("plain", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreNotEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("http", response.RequestMessage!.RequestUri!.Scheme);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RedirectsAcrossSchemesAndKeepsTheCookie()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/from", (HttpContext context) =>
            {
                int port = context.Connection.LocalPort;
                context.Response.Headers.Append("Set-Cookie", "sid=abc; Path=/");
                context.Response.Redirect("https://localhost:" + port.ToString(CultureInfo.InvariantCulture) + "/land");
                return Task.CompletedTask;
            });
            app.MapGet("/land", async context =>
            {
                if (context.Request.Cookies["sid"] != "abc")
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                byte[] plain = "hello"u8.ToArray();
                using MemoryStream encoded = new();
                using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gzip.Write(plain);
                }

                context.Response.Headers.ContentEncoding = "gzip";
                context.Response.ContentType = "text/plain";
                await context.Response.Body.WriteAsync(encoded.ToArray());
            });
        });
        using TitaniumHttpHandler handler = Handler();
        handler.AutomaticDecompression = DecompressionMethods.GZip;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://localhost:" + server.Port.ToString() + "/from")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("hello", body);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RedirectDropsAuthorizationWhenTheHostChanges()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/drop", (HttpContext context) =>
            {
                int port = context.Connection.LocalPort;
                context.Response.Redirect("https://localhost:" + port.ToString(CultureInfo.InvariantCulture) + "/see");
                return Task.CompletedTask;
            });
            app.MapGet("/keep", (HttpContext context) =>
            {
                int port = context.Connection.LocalPort;
                context.Response.Redirect("https://localhost:" + port.ToString(CultureInfo.InvariantCulture) + "/see");
                return Task.CompletedTask;
            });
            app.MapGet("/see", (HttpRequest request) =>
                request.Headers.Authorization.Count == 0 ? "absent" : "present");
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string port = server.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage changed = new(HttpMethod.Get, "https://127.0.0.1:" + port + "/drop")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        changed.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
        using HttpResponseMessage dropped = await client.SendAsync(changed);
        Assert.AreEqual("absent", await dropped.Content.ReadAsStringAsync());
        Assert.AreSame(changed, dropped.RequestMessage);
        using HttpRequestMessage same = new(HttpMethod.Get, "https://localhost:" + port + "/keep")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        same.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
        using HttpResponseMessage kept = await client.SendAsync(same);
        Assert.AreEqual("present", await kept.Content.ReadAsStringAsync());
        Assert.AreSame(same, kept.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PostRedirectTurnsFoundIntoGetAndKeepsTemporaryRedirect()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapPost("/found", (HttpContext context) =>
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = "/land";
                return Task.CompletedTask;
            });
            app.MapPost("/keep", (HttpContext context) =>
            {
                context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                context.Response.Headers.Location = "/land";
                return Task.CompletedTask;
            });
            app.MapMethods("/land", ["GET", "POST"], async context =>
            {
                using StreamReader reader = new(context.Request.Body);
                string body = await reader.ReadToEndAsync();
                await context.Response.WriteAsync(context.Request.Method + ":" + body);
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage found = new(HttpMethod.Post, address + "/found")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage foundResponse = await client.SendAsync(found);
        Assert.AreEqual("GET:", await foundResponse.Content.ReadAsStringAsync());
        Assert.AreSame(found, foundResponse.RequestMessage);
        using HttpRequestMessage keep = new(HttpMethod.Post, address + "/keep")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage keepResponse = await client.SendAsync(keep);
        Assert.AreEqual("POST:payload", await keepResponse.Content.ReadAsStringAsync());
        Assert.AreSame(keep, keepResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11MovedPermanentlyTurnsPostIntoGetAndPermanentRedirectKeepsIt()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapPost("/moved", (HttpContext context) =>
            {
                context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
                context.Response.Headers.Location = "/land";
                return Task.CompletedTask;
            });
            app.MapPost("/keep", (HttpContext context) =>
            {
                context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
                context.Response.Headers.Location = "/land";
                return Task.CompletedTask;
            });
            app.MapMethods("/land", ["GET", "POST"], async context =>
            {
                using StreamReader reader = new(context.Request.Body);
                string body = await reader.ReadToEndAsync();
                await context.Response.WriteAsync(context.Request.Method + ":" + body);
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage moved = new(HttpMethod.Post, address + "/moved")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage movedResponse = await client.SendAsync(moved);
        Assert.AreEqual("GET:", await movedResponse.Content.ReadAsStringAsync());
        Assert.AreSame(moved, movedResponse.RequestMessage);
        using HttpRequestMessage keep = new(HttpMethod.Post, address + "/keep")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage keepResponse = await client.SendAsync(keep);
        Assert.AreEqual("POST:payload", await keepResponse.Content.ReadAsStringAsync());
        Assert.AreSame(keep, keepResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SeeOtherTurnsPostIntoGetAndKeepsHead()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapPost("/see", (HttpContext context) =>
            {
                context.Response.StatusCode = StatusCodes.Status303SeeOther;
                context.Response.Headers.Location = "/land";
                return Task.CompletedTask;
            });
            app.MapMethods("/see-head", [HttpMethods.Head], (HttpContext context) =>
            {
                context.Response.StatusCode = StatusCodes.Status303SeeOther;
                context.Response.Headers.Location = "/head-land";
                return Task.CompletedTask;
            });
            app.MapGet("/land", async context =>
            {
                using StreamReader reader = new(context.Request.Body);
                string body = await reader.ReadToEndAsync();
                await context.Response.WriteAsync(context.Request.Method + ":" + body);
            });
            app.MapMethods("/head-land", [HttpMethods.Head], (HttpContext context) =>
            {
                context.Response.Headers["X-Saw"] = context.Request.Method;
                return Task.CompletedTask;
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage post = new(HttpMethod.Post, address + "/see")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage postResponse = await client.SendAsync(post);
        Assert.AreEqual("GET:", await postResponse.Content.ReadAsStringAsync());
        Assert.AreSame(post, postResponse.RequestMessage);
        using HttpRequestMessage head = new(HttpMethod.Head, address + "/see-head")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage headResponse = await client.SendAsync(head);
        Assert.AreEqual(HttpStatusCode.OK, headResponse.StatusCode);
        Assert.AreEqual("HEAD", headResponse.Headers.GetValues("X-Saw").Single());
        Assert.AreSame(head, headResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RedirectLimitStopsALongerChain()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/a", (HttpContext context) =>
            {
                context.Response.Redirect("/b");
                return Task.CompletedTask;
            });
            app.MapGet("/b", (HttpContext context) =>
            {
                context.Response.Redirect("/c");
                return Task.CompletedTask;
            });
            app.MapGet("/c", () => "landed");
        });
        using TitaniumHttpHandler handler = Handler();
        handler.MaxAutomaticRedirections = 1;
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/a";
        using HttpRequestMessage limited = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(limited));
        Assert.AreEqual("The redirect limit was reached.", ex.Message);
        using TitaniumHttpHandler longer = Handler();
        longer.MaxAutomaticRedirections = 2;
        using HttpClient again = new(longer, disposeHandler: false);
        using HttpRequestMessage allowed = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await again.SendAsync(allowed);
        Assert.AreEqual("landed", await response.Content.ReadAsStringAsync());
        Assert.AreSame(allowed, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11AllowAutoRedirectFalseReturnsTheRedirect()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/from", (HttpContext context) =>
            {
                context.Response.Redirect("/land");
                return Task.CompletedTask;
            });
            app.MapGet("/land", () => "landed");
        });
        using TitaniumHttpHandler handler = Handler();
        handler.AllowAutoRedirect = false;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/from")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        Assert.IsTrue(response.Headers.Location?.OriginalString.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RedirectWithoutALocationIsReturned()
    {
        int hits = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapGet("/from", async context =>
            {
                Interlocked.Increment(ref hits);
                context.Response.StatusCode = StatusCodes.Status302Found;
                await context.Response.WriteAsync("here");
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/from")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode, body);
        Assert.AreEqual("here", body);
        Assert.IsNull(response.Headers.Location);
        Assert.AreEqual(1, hits);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RelativeLocationIsResolvedAgainstTheRequestPath()
    {
        string? seen = null;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app =>
            {
                app.MapGet("/dir/from", context =>
                {
                    context.Response.StatusCode = StatusCodes.Status302Found;
                    context.Response.Headers.Location = "land";
                    return Task.CompletedTask;
                });
                app.MapGet("/dir/land", (HttpContext context) =>
                {
                    seen = context.Request.Path.Value;
                    return Results.Text("landed");
                });
            },
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/dir/from")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("landed", body);
        Assert.AreEqual("/dir/land", seen);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RedirectCopiesACookieHeaderOnlyWhenCookiesAreOff()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/from", (HttpContext context) =>
            {
                context.Response.Redirect("/land");
                return Task.CompletedTask;
            });
            app.MapGet("/land", (HttpRequest request) =>
            {
                string cookie = request.Headers.Cookie.ToString();
                return cookie.Length == 0 ? "none" : cookie;
            });
        });
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/from";
        using TitaniumHttpHandler manual = Handler();
        manual.UseCookies = false;
        using HttpClient manualClient = new(manual, disposeHandler: false);
        using HttpRequestMessage manualRequest = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        manualRequest.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
        using HttpResponseMessage manualResponse = await manualClient.SendAsync(manualRequest);
        Assert.AreEqual("sid=manual", await manualResponse.Content.ReadAsStringAsync());
        using TitaniumHttpHandler stored = Handler();
        stored.UseCookies = true;
        using HttpClient storedClient = new(stored, disposeHandler: false);
        using HttpRequestMessage storedRequest = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        storedRequest.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
        using HttpResponseMessage storedResponse = await storedClient.SendAsync(storedRequest);
        Assert.AreEqual("none", await storedResponse.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RedirectDoesNotCopyTheHostHeader()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/from", (HttpContext context) =>
            {
                context.Response.Redirect("/land");
                return Task.CompletedTask;
            });
            app.MapGet("/land", (HttpRequest request) => request.Host.Value);
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string port = server.Port.ToString(CultureInfo.InvariantCulture);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port + "/from")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = "evil.example";
        using HttpResponseMessage response = await client.SendAsync(request);
        string host = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, host);
        Assert.AreEqual("127.0.0.1:" + port, host);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11LargeUploadAndDownloadMatchTheirHashes()
    {
        byte[] upload = Pattern(1024 * 1024);
        byte[] download = Pattern(1024 * 1024 + 17);
        string uploadHash = Convert.ToHexString(SHA256.HashData(upload));
        string downloadHash = Convert.ToHexString(SHA256.HashData(download));
        await using LoopbackServer server = await LoopbackServer.StartAsync(app =>
        {
            app.MapPost("/blob", async context =>
            {
                using IncrementalHash received = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[8192];
                while (true)
                {
                    int count = await context.Request.Body.ReadAsync(buffer);
                    if (count == 0)
                    {
                        break;
                    }

                    received.AppendData(buffer.AsSpan(0, count));
                }

                context.Response.Headers.Append("X-Upload-Sha256", Convert.ToHexString(received.GetHashAndReset()));
                context.Response.ContentLength = download.Length;
                await context.Response.Body.WriteAsync(download);
            });
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Post, "https://localhost:" + server.Port.ToString() + "/blob")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(upload),
        };

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues("X-Upload-Sha256", out IEnumerable<string>? hashes));
        Assert.AreEqual(uploadHash, hashes!.Single());
        await using Stream body = await response.Content.ReadAsStreamAsync();
        using IncrementalHash got = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = new byte[8192];
        while (true)
        {
            int count = await body.ReadAsync(chunk);
            if (count == 0)
            {
                break;
            }

            got.AppendData(chunk.AsSpan(0, count));
        }

        Assert.AreEqual(downloadHash, Convert.ToHexString(got.GetHashAndReset()));
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ConnectTimeoutStopsASilentTcpHandshake()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> held = listener.AcceptTcpClientAsync();
        using TitaniumHttpHandler handler = Handler();
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(400);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture) + "/")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        DateTime started = DateTime.UtcNow;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request));
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        listener.Stop();
        if (held.IsCompletedSuccessfully)
        {
            held.Result.Dispose();
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ConnectTimeoutStopsASilentHttp2Handshake()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> held = listener.AcceptTcpClientAsync();
        using TitaniumHttpHandler handler = Handler();
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(400);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        DateTime started = DateTime.UtcNow;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request));
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        listener.Stop();
        if (held.IsCompletedSuccessfully)
        {
            held.Result.Dispose();
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ConnectTimeoutStopsASilentHttp3Handshake()
    {
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)udp.LocalEndPoint!).Port;
        using TitaniumHttpHandler handler = Handler();
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(400);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        DateTime started = DateTime.UtcNow;
        Http3ConnectException ex = await Assert.ThrowsExactlyAsync<Http3ConnectException>(async () => await client.SendAsync(request));
        Assert.IsInstanceOfType<QuicException>(ex.InnerException);
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    public void PooledInnerRequestIsReusedAndClearedBetweenCalls()
    {
        using HttpRequestMessage first = new(HttpMethod.Get, "https://example.com/first");
        first.Headers.TryAddWithoutValidation("X-Leak", "1");
        HttpRequestMessage inner = TitaniumHttpHandler.RentInnerForTest(
            first,
            HttpVersion.Version20,
            HttpVersionPolicy.RequestVersionExact);
        Assert.AreEqual(HttpMethod.Get, inner.Method);
        Assert.AreEqual(HttpVersion.Version20, inner.Version);
        Assert.AreEqual(HttpVersionPolicy.RequestVersionExact, inner.VersionPolicy);
        Assert.AreEqual("http://example.com:443/first", inner.RequestUri!.ToString());
        Assert.AreEqual("example.com", inner.Headers.Host);
        Assert.IsTrue(inner.Headers.NonValidated.TryGetValues("X-Leak", out _));
        TitaniumHttpHandler.ReleaseInnerForTest(inner, https: true);

        using HttpRequestMessage second = new(HttpMethod.Get, "https://example.com/second");
        HttpRequestMessage reused = TitaniumHttpHandler.RentInnerForTest(
            second,
            HttpVersion.Version20,
            HttpVersionPolicy.RequestVersionExact);
        Assert.AreSame(inner, reused);
        Assert.AreEqual("http://example.com:443/second", reused.RequestUri!.ToString());
        Assert.AreEqual("example.com", reused.Headers.Host);
        Assert.IsFalse(reused.Headers.NonValidated.TryGetValues("X-Leak", out _));
        Assert.AreEqual(HttpVersion.Version20, reused.Version);
        Assert.AreEqual(HttpVersionPolicy.RequestVersionExact, reused.VersionPolicy);
        Assert.IsNull(reused.Content);
        Assert.IsTrue(reused.Options.TryGetValue(TitaniumHttpHandler.ManagedTlsOption, out bool managed) && managed);

        int before = TitaniumHttpHandler.PooledInnerCountForTest;
        TitaniumHttpHandler.ReleaseInnerForTest(reused, https: true);
        Assert.AreEqual(before + 1, TitaniumHttpHandler.PooledInnerCountForTest);
        using HttpRequestMessage third = new(HttpMethod.Get, "https://example.com/second");
        HttpRequestMessage fast = TitaniumHttpHandler.RentInnerForTest(
            third,
            HttpVersion.Version20,
            HttpVersionPolicy.RequestVersionExact);
        Assert.AreEqual(before, TitaniumHttpHandler.PooledInnerCountForTest);
        Assert.AreSame(reused, fast);
        Assert.AreEqual("http://example.com:443/second", fast.RequestUri!.ToString());
        Assert.AreEqual("example.com", fast.Headers.Host);
        TitaniumHttpHandler.ReleaseInnerForTest(fast, https: true);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ExactUsesThePlainPathAndSendsTheCallerHeader()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> server = ServeHttp2CallerHeaderAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TryAddWithoutValidation("X-Trace", "one");
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreEqual(HttpVersion.Version20, request.Version);
            Assert.AreEqual(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            byte[] headers = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("GET", ReadHttp2Method(headers), Convert.ToHexString(headers));
            Assert.AreEqual("one", ReadHttp2HeaderValue(headers, "x-trace"), Convert.ToHexString(headers));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2OrLowerStillFallsBackOverHttp11()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/protocol", (HttpRequest request) => Results.Text(request.Protocol)),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/protocol")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("HTTP/1.1", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2HttpsExactGetSucceedsAgainstKestrel()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/helloh2", (HttpRequest request) => Results.Text(request.Protocol + ":" + request.Scheme)),
            null,
            HttpProtocols.Http1AndHttp2);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/helloh2")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("HTTP/2:https", body);
        Assert.AreEqual(2, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ExactDoesNotFallBackWhenTheServerResetsTheStream()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> server = ServeHttp2ResetStreamAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request, cancel.Token));
            Assert.AreEqual(HttpRequestError.HttpProtocolError, ex.HttpRequestError);
            release.TrySetResult();
            Assert.IsFalse(await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2PostDoesNotRetryWhenTheServerResetsTheStream()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> server = ServeHttp2ResetStreamAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                Content = new StringContent("payload"),
            };
            HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request, cancel.Token));
            Assert.AreEqual(HttpRequestError.HttpProtocolError, ex.HttpRequestError);
            release.TrySetResult();
            Assert.IsFalse(await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    private static async Task<bool> ServeHttp2ResetStreamAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            byte[] reset = Http2Frame(3, 0, streamId, [0, 0, 0, 1]);
            await origin.WriteAsync(reset, cancellationToken);
            await origin.FlushAsync(cancellationToken);
            using CancellationTokenSource extra = new(TimeSpan.FromMilliseconds(300));
            bool secondArrived = false;
            try
            {
                using TcpClient extraClient = await listener.AcceptTcpClientAsync(extra.Token);
                secondArrived = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await release.WaitAsync(cancellationToken);
            return secondArrived;
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2PostIsRetriedWhenAlpnSelectsHttp11()
    {
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapPost("/hello", async (HttpRequest httpRequest) =>
            {
                using StreamReader reader = new(httpRequest.Body);
                string body = await reader.ReadToEndAsync();
                return Results.Text(httpRequest.Protocol + ":" + body);
            }),
            () => Interlocked.Increment(ref connections),
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("HTTP/1.1:payload", body);
        Assert.AreEqual(2, connections);
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ExactIsNotRetriedWhenAlpnSelectsHttp11()
    {
        int connections = 0;
        int seen = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapPost("/hello", () =>
            {
                Interlocked.Increment(ref seen);
                return Results.Text("seen");
            }),
            () => Interlocked.Increment(ref connections),
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request));
        Assert.IsTrue(HasMessage(ex, "The server selected HTTP/1.1."), ex.ToString());
        Assert.AreEqual(1, connections);
        Assert.AreEqual(0, seen);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11OrHigherFallsBackWhenAlpnSelectsHttp11AndReusesTheConnection()
    {
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/ping", (HttpRequest httpRequest) => Results.Text(httpRequest.Protocol)),
            () => Interlocked.Increment(ref connections),
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/ping";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using (HttpResponseMessage firstResponse = await client.SendAsync(first))
        {
            Assert.AreEqual("HTTP/1.1", await firstResponse.Content.ReadAsStringAsync());
            Assert.AreSame(first, firstResponse.RequestMessage);
        }

        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using (HttpResponseMessage secondResponse = await client.SendAsync(second))
        {
            Assert.AreEqual("HTTP/1.1", await secondResponse.Content.ReadAsStringAsync());
        }

        Assert.AreEqual(2, connections);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11OrHigherOnAnotherPortStillTriesAHigherVersion()
    {
        int firstConnections = 0;
        int secondConnections = 0;
        await using LoopbackServer first = await LoopbackServer.StartAsync(
            static app => app.MapGet("/ping", () => Results.Text("one")),
            () => Interlocked.Increment(ref firstConnections),
            HttpProtocols.Http1);
        await using LoopbackServer second = await LoopbackServer.StartAsync(
            static app => app.MapGet("/ping", () => Results.Text("two")),
            () => Interlocked.Increment(ref secondConnections),
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage firstRequest = new(HttpMethod.Get, "https://127.0.0.1:" + first.Port.ToString(CultureInfo.InvariantCulture) + "/ping")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using (HttpResponseMessage firstResponse = await client.SendAsync(firstRequest))
        {
            Assert.AreEqual("one", await firstResponse.Content.ReadAsStringAsync());
        }

        Assert.AreEqual(2, firstConnections);
        using HttpRequestMessage secondRequest = new(HttpMethod.Get, "https://127.0.0.1:" + second.Port.ToString(CultureInfo.InvariantCulture) + "/ping")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        using (HttpResponseMessage secondResponse = await client.SendAsync(secondRequest))
        {
            Assert.AreEqual("two", await secondResponse.Content.ReadAsStringAsync());
        }

        Assert.AreEqual(2, secondConnections);
        Assert.AreEqual(2, firstConnections);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PresentsTheClientCertificate()
    {
        PlatformTls.RequireTls13();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/who", (HttpContext context) =>
            {
                string subject = context.Connection.ClientCertificate?.Subject ?? "none";
                return Results.Text(subject);
            }),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: true);
        using X509Certificate2 clientCertificate = CreateClientCertificate();
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCertificate };
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/who")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.IsTrue(body.Contains("CN=client", StringComparison.Ordinal), body);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SelectionCallbackChoosesTheClientCertificate()
    {
        PlatformTls.RequireTls13();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/who", (HttpContext context) =>
            {
                string subject = context.Connection.ClientCertificate?.Subject ?? "none";
                return Results.Text(subject);
            }),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: true);
        using X509Certificate2 first = CreateClientCertificate("first");
        using X509Certificate2 second = CreateClientCertificate("second");
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { first, second };
        handler.SslOptions.LocalCertificateSelectionCallback = static (_, _, localCertificates, _, _) => localCertificates[1];
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/who")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.IsTrue(body.Contains("CN=second", StringComparison.Ordinal), body);
        Assert.IsFalse(body.Contains("CN=first", StringComparison.Ordinal), body);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SkipsAClientCertificateWithoutAPrivateKey()
    {
        PlatformTls.RequireTls13();
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/who", (HttpContext context) =>
            {
                string subject = context.Connection.ClientCertificate?.Subject ?? "none";
                return Results.Text(subject);
            }),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: true);
        using X509Certificate2 source = CreateClientCertificate("bare");
        using X509Certificate2 bare = X509CertificateLoader.LoadCertificate(source.Export(X509ContentType.Cert));
        using X509Certificate2 kept = CreateClientCertificate("kept");
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { bare, kept };
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/who")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.IsTrue(body.Contains("CN=kept", StringComparison.Ordinal), body);
        Assert.IsFalse(body.Contains("CN=bare", StringComparison.Ordinal), body);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UsesTargetHostAsTheServerName()
    {
        TaskCompletionSource<string> serverName = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", () => Results.Text("ok")),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: false,
            observedServerName: serverName);
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.TargetHost = "app.example";
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("ok", body);
        Assert.AreEqual("app.example", await serverName.Task);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11EmptyTargetHostSendsTheUriHost()
    {
        TaskCompletionSource<string> serverName = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", () => Results.Text("ok")),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: false,
            observedServerName: serverName);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("ok", body);
        Assert.AreEqual("127.0.0.1", await serverName.Task);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SendsTheCallerHost()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpRequest request) => request.Host.Value),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = "app.example";
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("app.example", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UserInfoStaysOffTheRequest()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://user:secret@127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nHost: 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("user", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("secret", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Authorization:", StringComparison.OrdinalIgnoreCase), raw);
            Assert.AreEqual("user:secret", request.RequestUri!.UserInfo);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11Ipv6LoopbackSendsTheBracketedHost()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.IPv6Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://[::1]:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(
                raw.Contains("\r\nHost: [::1]:" + port.ToString(CultureInfo.InvariantCulture) + "\r\n", StringComparison.Ordinal),
                raw);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyConnectToIpv6UsesBrackets()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener origin = new(IPAddress.IPv6Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint!).Port;
        TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<(string Connect, string Request)> wire = AcceptConnectThenHttpsAsync(proxy, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.UseProxy = true;
            handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture))
            {
                BypassProxyOnLocal = false,
            };
            using HttpClient client = new(handler, disposeHandler: false);
            string authority = "[::1]:" + originPort.ToString(CultureInfo.InvariantCulture);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://" + authority + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            (string connect, string tunneled) = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(connect.StartsWith("CONNECT " + authority + " HTTP/1.1\r\n", StringComparison.Ordinal), connect);
            Assert.IsTrue(connect.Contains("\r\nHost: " + authority + "\r\n", StringComparison.Ordinal), connect);
            Assert.IsTrue(tunneled.StartsWith("GET http://" + authority + "/hello HTTP/1.1\r\n", StringComparison.Ordinal), tunneled);
            Assert.IsTrue(tunneled.Contains("\r\nHost: " + authority + "\r\n", StringComparison.Ordinal), tunneled);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            origin.Stop();
            proxy.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SendsACallerHeader()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpRequest request) => request.Headers["X-Trace"].ToString()),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("X-Trace", "one");
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("one", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsEveryValueOfARepeatedHeader()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpRequest request) => request.Headers["X-Trace"].ToString()),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", TraceOneTwo));
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("one, two", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SendsAuthorization()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpRequest request) => request.Headers.Authorization.ToString()),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("Bearer secret", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PostSendsTheContentType()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapPost("/post", async (HttpRequest request) =>
            {
                using StreamReader reader = new(request.Body);
                string posted = await reader.ReadToEndAsync();
                return Results.Text((request.ContentType ?? "none") + "\n" + posted);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/post")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        string[] lines = body.Split('\n');
        Assert.AreEqual(2, lines.Length, body);
        Assert.IsTrue(lines[0].Contains("text/plain", StringComparison.OrdinalIgnoreCase), body);
        Assert.AreEqual("payload", lines[1]);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ExpectContinueReachesTheOrigin()
    {
        string? expect = null;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapPost("/post", async (HttpRequest request) =>
            {
                expect = request.Headers.Expect.ToString();
                using StreamReader reader = new(request.Body);
                string posted = await reader.ReadToEndAsync();
                return Results.Text(posted);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/post")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("payload"),
        };
        request.Headers.ExpectContinue = true;
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("payload", body);
        Assert.IsTrue(expect?.Contains("100-continue", StringComparison.OrdinalIgnoreCase) ?? false, expect);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UnseekablePostIsSentWithContentLength()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using Stream body = new UnseekableReadStream("payload"u8.ToArray());
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StreamContent(body),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("POST /post HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nContent-Length: 7\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase), raw);
            Assert.IsTrue(raw.EndsWith("\r\n\r\npayload", StringComparison.Ordinal), raw);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UnseekablePostIsChunkedWhenRedirectsAreOff()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.AllowAutoRedirect = false;
            using HttpClient client = new(handler, disposeHandler: false);
            using Stream body = new UnseekableReadStream("payload"u8.ToArray());
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StreamContent(body),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("POST /post HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nTransfer-Encoding: chunked\r\n", StringComparison.OrdinalIgnoreCase), raw);
            Assert.IsFalse(raw.Contains("Content-Length:", StringComparison.OrdinalIgnoreCase), raw);
            Assert.IsTrue(raw.Contains("\r\n\r\n7\r\npayload\r\n0\r\n\r\n", StringComparison.Ordinal), raw);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestKeepsTheQuery()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpRequest request) => request.Path + request.QueryString),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello?x=1")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("/hello?x=1", body);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11EncodedPathStaysEncoded()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello%20world?x=%2F")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello%20world?x=%2F HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nHost: 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PlusInTheQueryStaysAPlus()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello?x=a+b&y=%2B")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello?x=a+b&y=%2B HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11NonAsciiPathIsUtf8Encoded()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/h\u00e9llo")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /h%C3%A9llo HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11CustomMethodIsSentAsWritten()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(new HttpMethod("QUERY"), "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("QUERY /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11GetSendsItsBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nContent-Length: 7\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.EndsWith("\r\n\r\npayload", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11CallerHeaderKeepsItsCase()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", "one"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nX-Trace: one\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11EmptyPostSendsContentLengthZero()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent(string.Empty),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("POST /post HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nContent-Length: 0\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Transfer-Encoding", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.EndsWith("\r\n\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SendsHopByHopHeaders()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", "one"));
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Connection", "close"));
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Upgrade", "websocket"));
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Keep-Alive", "timeout=5"));
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Proxy-Connection", "keep-alive"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nX-Trace: one\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nConnection: close\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nUpgrade: websocket\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nKeep-Alive: timeout=5\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nProxy-Connection: keep-alive\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SendsAHeaderNamedByConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Connection", "close, x-trace"));
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", "one"));
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Upgrade", "websocket"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nConnection: close, x-trace\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nX-Trace: one\r\n", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nUpgrade: websocket\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11KeepsTheReasonPhrase()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(listener, certificate, "Fine", cancellationToken: cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("Fine", response.ReasonPhrase);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsEveryValueOfARepeatedHeader()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Trace: one\r\nX-Trace: two\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Trace", out IEnumerable<string>? values), "missing X-Trace");
            CollectionAssert.AreEqual(TraceOneTwo, values!.ToArray());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentTypeIsReadable()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Type: text/plain\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseHeaderKeepsItsCase()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Trace: one\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string? observed = null;
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
            {
                if (string.Equals(header.Key, "X-Trace", StringComparison.OrdinalIgnoreCase))
                {
                    observed = header.Key;
                    CollectionAssert.AreEqual(TraceOne, header.Value.ToArray());
                }
            }

            Assert.AreEqual("X-Trace", observed);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ChunkedResponseReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2\r\nok\r\n0\r\n\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Content.Headers.ContentLength);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ConnectionCloseDelimitsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nok",
            closeNotify: true,
            cancellationToken: cancel.Token
        );
        try
        {
            using (TitaniumHttpHandler handler = Handler())
            using (HttpClient client = new(handler, disposeHandler: false))
            using (HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            })
            using (HttpResponseMessage response = await client.SendAsync(request, cancel.Token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
                Assert.AreEqual(2, response.Content.Headers.ContentLength);
                Assert.AreEqual(1, response.Version.Major);
                Assert.AreSame(request, response.RequestMessage);
            }

            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAnEmptyHeaderValue()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Trace:\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Trace", out IEnumerable<string>? values));
            CollectionAssert.AreEqual(new[] { string.Empty }, values!.ToArray());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseTrimsHeaderWhitespace()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Trace:  one \r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Trace", out IEnumerable<string>? values));
            CollectionAssert.AreEqual(TraceOne, values!.ToArray());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11FragmentStaysOffTheRequestLine()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello?x=1#section")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello?x=1 HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("#section", StringComparison.Ordinal), raw);
            Assert.AreEqual("#section", request.RequestUri!.Fragment);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentLengthIsReadable()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("hello", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(5, response.Content.Headers.ContentLength);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentTypeKeepsTheCharset()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Type: text/plain; charset=utf-8\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.AreEqual("utf-8", response.Content.Headers.ContentType?.CharSet);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestKeepsSpacesInAHeaderValue()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", "  one "));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nX-Trace:   one \r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsAnEmptyHeaderValue()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", string.Empty));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nX-Trace: \r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestLeavesUserAgentOff()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("User-Agent", StringComparison.OrdinalIgnoreCase), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsTheCallerUserAgent()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("User-Agent", "Titanium"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nUser-Agent: Titanium\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAnHttp10StatusLine()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.0 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreEqual(0, response.Version.Minor);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ChunkedResponseJoinsChunks()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2\r\nab\r\n1\r\nc\r\n0\r\n\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("abc", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(3, response.Content.Headers.ContentLength);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ChunkedResponseReadsAHexSize()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\na\r\n0123456789\r\n0\r\n\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("0123456789", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(10, response.Content.Headers.ContentLength);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ChunkedResponseIgnoresAChunkExtension()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2;ext=1\r\nok\r\n0\r\n\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Content.Headers.ContentLength);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsACommaInAHeaderValue()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Trace: one, two\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Trace", out IEnumerable<string>? values));
            CollectionAssert.AreEqual(TraceJoined, values!.ToArray());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestKeepsACommaInAHeaderValue()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", "one, two"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nX-Trace: one, two\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseReordersCacheControl()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Cache-Control: no-cache, no-store\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Cache-Control", out IEnumerable<string>? values));
            Assert.AreEqual("no-store, no-cache", string.Join("|", values!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseExposesAnETag()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "ETag: \"abc\"\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsNotNull(response.Headers.ETag);
            Assert.IsFalse(response.Headers.ETag.IsWeak);
            Assert.AreEqual("\"abc\"", response.Headers.ETag.Tag);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ConnectionCloseOpensAnotherConnection()
    {
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/ping", async context =>
            {
                context.Response.Headers.Connection = "close";
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync("pong");
            }),
            () => Interlocked.Increment(ref connections),
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        handler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        handler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/ping";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using (HttpResponseMessage firstResponse = await client.SendAsync(first))
        {
            Assert.AreEqual(HttpStatusCode.OK, firstResponse.StatusCode);
            Assert.AreEqual("pong", await firstResponse.Content.ReadAsStringAsync());
            Assert.AreSame(first, firstResponse.RequestMessage);
        }

        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage secondResponse = await client.SendAsync(second);
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual("pong", await secondResponse.Content.ReadAsStringAsync());
        Assert.AreSame(second, secondResponse.RequestMessage);
        Assert.AreEqual(2, connections);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11NotModifiedReturnsAnEmptyBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Not Modified",
            rawResponse: "HTTP/1.1 304 Not Modified\r\nContent-Length: 4\r\nConnection: close\r\n\r\nbody",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.NotModified, response.StatusCode);
            Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11CreatedReturnsItsBodyAndKeepsLocation()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Created",
            rawResponse: "HTTP/1.1 201 Created\r\nLocation: /land\r\nContent-Length: 4\r\nConnection: close\r\n\r\nmade",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            Assert.AreEqual("made", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.Location?.OriginalString.EndsWith("/land", StringComparison.Ordinal) ?? false);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("GET /land", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UnsolicitedContinueIsNotTheResponse()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(raw.Contains("Expect:", StringComparison.OrdinalIgnoreCase), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UnauthorizedReturnsItsBodyAndChallenge()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Unauthorized",
            rawResponse: "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"origin\"\r\nContent-Length: 6\r\nConnection: close\r\n\r\ndenied",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.AreEqual("denied", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("Basic realm=\"origin\"", response.Headers.WwwAuthenticate.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Authorization:", StringComparison.OrdinalIgnoreCase), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseDateIsTheParsedInstant()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Date: Sun, 06 Nov 1994 08:49:37 GMT\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero), response.Headers.Date);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11IdentityEncodingLeavesTheBodyUnchanged()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            rawResponse: "HTTP/1.1 200 OK\r\nContent-Encoding: identity\r\nContent-Length: 5\r\nConnection: close\r\n\r\nplain",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.AutomaticDecompression = DecompressionMethods.All;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("plain", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("identity", string.Join(",", response.Content.Headers.ContentEncoding));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("Accept-Encoding:", StringComparison.OrdinalIgnoreCase), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PartialContentReturnsTheBodyAndRange()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Partial Content",
            rawResponse: "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-4/10\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.AreEqual("hello", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("bytes 0-4/10", response.Content.Headers.ContentRange?.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseRetryAfterIsADelta()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Retry-After: 120\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(TimeSpan.FromSeconds(120), response.Headers.RetryAfter?.Delta);
            Assert.IsNull(response.Headers.RetryAfter?.Date);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestLeavesAcceptOff()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(raw.Split("\r\n").Any(line => line.StartsWith("Accept:", StringComparison.OrdinalIgnoreCase)), raw);
            Assert.AreEqual(0, request.Headers.Accept.Count);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11MethodNotAllowedReturnsTheBodyAndAllow()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Method Not Allowed",
            rawResponse: "HTTP/1.1 405 Method Not Allowed\r\nAllow: GET, HEAD\r\nContent-Length: 2\r\nConnection: close\r\n\r\nno",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            Assert.AreEqual("no", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("GET, HEAD", string.Join(", ", response.Content.Headers.Allow));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("POST /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentDispositionKeepsTheFileName()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Disposition: attachment; filename=\"report.txt\"\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.AreEqual("report.txt", response.Content.Headers.ContentDisposition?.FileName);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsIfNoneMatch()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.IfNoneMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"abc\""));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nIf-None-Match: \"abc\"\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsAByteRange()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 4);
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nRange: bytes=0-4\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ExpectationFailedIsReturned()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadExpectationFailedAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            request.Headers.ExpectContinue = true;
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.ExpectationFailed, response.StatusCode);
            Assert.AreEqual("no", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("POST /post HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("Expect: 100-continue", StringComparison.OrdinalIgnoreCase), raw);
            Assert.IsFalse(raw.Contains("payload", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }

        static async Task<string> ReadExpectationFailedAsync(
            TcpListener listener,
            X509Certificate2 certificate,
            CancellationToken cancellationToken)
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
            client.NoDelay = true;
            await using SslStream stream = new(client.GetStream());
            await AuthenticateServerAsync(stream, certificate, cancellationToken);
            string headers = await ReadHttpHeadersAsync(stream, cancellationToken);
            await stream.WriteAsync(
                "HTTP/1.1 417 Expectation Failed\r\nContent-Length: 2\r\nConnection: close\r\n\r\nno"u8.ToArray(),
                cancellationToken);
            return headers;
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ExactHttp10IsSentAsHttp11()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version10,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("HTTP/1.0", StringComparison.Ordinal), raw);
            Assert.AreEqual(HttpVersion.Version10, request.Version);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11InternalServerErrorReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Internal Server Error",
            rawResponse: "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 4\r\nConnection: close\r\n\r\ndown",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.AreEqual("down", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseLastModifiedIsTheParsedInstant()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Last-Modified: Sun, 06 Nov 1994 08:49:37 GMT\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero), response.Content.Headers.LastModified);
            Assert.IsNull(response.Headers.Date);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseAgeIsADelta()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Age: 30\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(TimeSpan.FromSeconds(30), response.Headers.Age);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseServerKeepsTheProduct()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Server: origin/1.0\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("origin/1.0", response.Headers.Server.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsReferer()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Referrer = new Uri("https://example.test/from");
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nReferer: https://example.test/from\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentLanguageKeepsTheTag()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Language: en\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("en", string.Join(", ", response.Content.Headers.ContentLanguage));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsFrom()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.From = "ada@example.test";
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nFrom: ada@example.test\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseVaryKeepsTheField()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Vary: Accept\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("Accept", response.Headers.Vary.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseViaKeepsTheHop()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Via: 1.1 edge\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("1.1 edge", response.Headers.Via.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentLocationStaysRelative()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Location: /report\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Uri? location = response.Content.Headers.ContentLocation;
            Assert.IsNotNull(location);
            Assert.IsFalse(location.IsAbsoluteUri);
            Assert.AreEqual("/report", location.ToString());
            Assert.AreEqual("https", request.RequestUri!.Scheme);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseWarningKeepsTheCode()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Warning: 199 - \"stale\"\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("199 - \"stale\"", response.Headers.Warning.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsMaxForwards()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Trace, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.MaxForwards = 4;
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("TRACE /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nMax-Forwards: 4\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsProxyAuthorization()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.ProxyAuthorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", "dTpw");
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsTrue(raw.Contains("\r\nProxy-Authorization: Basic dTpw\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponsePragmaStaysNoCache()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Pragma: no-cache\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("no-cache", response.Headers.Pragma.ToString());
            Assert.IsNull(response.Headers.CacheControl);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsACallerAccept()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/plain"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nAccept: text/plain\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsIfMatch()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"abc\""));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nIf-Match: \"abc\"\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseExpiresIsTheParsedInstant()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Expires: Sun, 06 Nov 1994 08:49:37 GMT\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero), response.Content.Headers.Expires);
            Assert.IsNull(response.Headers.Date);
            Assert.IsNull(response.Content.Headers.LastModified);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseAbsoluteContentLocationStaysHttps()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Location: https://example.test/report\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Uri? location = response.Content.Headers.ContentLocation;
            Assert.IsNotNull(location);
            Assert.IsTrue(location.IsAbsoluteUri);
            Assert.AreEqual("https://example.test/report", location.AbsoluteUri);
            Assert.AreEqual("https", request.RequestUri!.Scheme);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsAcceptLanguage()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.AcceptLanguage.Add(new System.Net.Http.Headers.StringWithQualityHeaderValue("en"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nAccept-Language: en\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsIfModifiedSince()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.IfModifiedSince = new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero);
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nIf-Modified-Since: Sun, 06 Nov 1994 08:49:37 GMT\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11BadGatewayReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Bad Gateway",
            rawResponse: "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 4\r\nConnection: close\r\n\r\nmiss",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.AreEqual("miss", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsALink()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Link: </style.css>; rel=stylesheet\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Link", out IEnumerable<string>? link));
            Assert.AreEqual("</style.css>; rel=stylesheet", string.Join(", ", link!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsTe()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TE.Add(new System.Net.Http.Headers.TransferCodingWithQualityHeaderValue("trailers"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nTE: trailers\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsUpgrade()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Upgrade: websocket\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Upgrade", out IEnumerable<string>? upgrade));
            Assert.AreEqual("websocket", string.Join(", ", upgrade!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(raw.Contains("Upgrade:", StringComparison.OrdinalIgnoreCase), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsAcceptCharset()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.AcceptCharset.Add(new System.Net.Http.Headers.StringWithQualityHeaderValue("utf-8"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nAccept-Charset: utf-8\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ProxyAuthenticationRequiredReturnsTheBodyAndChallenge()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Proxy Authentication Required",
            rawResponse: "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"proxy\"\r\nContent-Length: 2\r\nConnection: close\r\n\r\nno",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.ProxyAuthenticationRequired, response.StatusCode);
            Assert.AreEqual("no", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("Basic realm=\"proxy\"", response.Headers.ProxyAuthenticate.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsIfUnmodifiedSince()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.IfUnmodifiedSince = new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero);
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nIf-Unmodified-Since: Sun, 06 Nov 1994 08:49:37 GMT\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("If-Modified-Since:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseAcceptRangesStaysBytes()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Accept-Ranges: bytes\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("bytes", response.Headers.AcceptRanges.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Range:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsForwarded()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Forwarded", "for=192.0.2.43"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nForwarded: for=192.0.2.43\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Via:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAccessControlAllowOrigin()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Access-Control-Allow-Origin: https://example.test\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out IEnumerable<string>? origin));
            Assert.AreEqual("https://example.test", string.Join(", ", origin!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Origin:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11PreconditionFailedReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Precondition Failed",
            rawResponse: "HTTP/1.1 412 Precondition Failed\r\nContent-Length: 2\r\nConnection: close\r\n\r\nno",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.PreconditionFailed, response.StatusCode);
            Assert.AreEqual("no", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("If-Match:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("If-Unmodified-Since:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsPrefer()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Prefer", "return=minimal"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nPrefer: return=minimal\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Preference-Applied:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseRetryAfterIsAnHttpDate()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Retry-After: Sun, 06 Nov 1994 08:49:37 GMT\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero), response.Headers.RetryAfter?.Date);
            Assert.IsNull(response.Headers.RetryAfter?.Delta);
            Assert.IsNull(response.Headers.Date);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseContentDispositionKeepsTheExtendedFileName()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Disposition: attachment; filename*=UTF-8''report%20name.txt\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.AreEqual("report name.txt", response.Content.Headers.ContentDisposition?.FileNameStar);
            Assert.IsNull(response.Content.Headers.ContentDisposition?.FileName);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Content-Disposition:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseExposesAWeakETag()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "ETag: W/\"abc\"\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsNotNull(response.Headers.ETag);
            Assert.IsTrue(response.Headers.ETag.IsWeak);
            Assert.AreEqual("\"abc\"", response.Headers.ETag.Tag);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("If-None-Match:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("If-Match:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsPreferenceApplied()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Preference-Applied: return=minimal\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Preference-Applied", out IEnumerable<string>? applied));
            Assert.AreEqual("return=minimal", string.Join(", ", applied!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Prefer:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsIfRange()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.IfRange = new System.Net.Http.Headers.RangeConditionHeaderValue("\"abc\"");
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nIf-Range: \"abc\"\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nRange:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ServiceUnavailableReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Service Unavailable",
            rawResponse: "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 4\r\nConnection: close\r\n\r\nbusy",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.AreEqual("busy", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsNull(response.Headers.RetryAfter);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAcceptPatch()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Accept-Patch: application/merge-patch+json\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Accept-Patch", out IEnumerable<string>? patch));
            Assert.AreEqual("application/merge-patch+json", string.Join(", ", patch!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Accept-Patch:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsOrigin()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Origin", "https://example.test"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Access-Control-Allow-Origin", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nOrigin: https://example.test\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseCacheControlMaxAgeIsADelta()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Cache-Control: max-age=60\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(TimeSpan.FromSeconds(60), response.Headers.CacheControl?.MaxAge);
            Assert.IsFalse(response.Headers.CacheControl?.NoCache);
            Assert.IsFalse(response.Headers.CacheControl?.NoStore);
            Assert.AreEqual(string.Empty, response.Headers.Pragma.ToString());
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Cache-Control:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsContentMd5()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-MD5: REvLOj/Pg4kpbElGfyfh1g==\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Content.Headers.TryGetValues("Content-MD5", out IEnumerable<string>? digest));
            Assert.AreEqual("REvLOj/Pg4kpbElGfyfh1g==", string.Join(", ", digest!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Content-MD5:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsContentTypeOptions()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Content-Type-Options: nosniff\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Content-Type-Options", out IEnumerable<string>? options));
            Assert.AreEqual("nosniff", string.Join(", ", options!));
            Assert.IsNull(response.Content.Headers.ContentType);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("X-Content-Type-Options:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11GatewayTimeoutReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Gateway Timeout",
            rawResponse: "HTTP/1.1 504 Gateway Timeout\r\nContent-Length: 4\r\nConnection: close\r\n\r\nlate",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
            Assert.AreEqual("late", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsNull(response.Headers.RetryAfter);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsServerTiming()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Server-Timing: app;dur=12\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Server-Timing", out IEnumerable<string>? timing));
            Assert.AreEqual("app;dur=12", string.Join(", ", timing!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Server-Timing:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsPriority()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Priority", "u=1"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Priority", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nPriority: u=1\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsCacheControl()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsNull(response.Headers.CacheControl);
            Assert.AreEqual(string.Empty, response.Headers.Pragma.ToString());
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nCache-Control: no-cache\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("no-store", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsReferrerPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Referrer-Policy: no-referrer\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Referrer-Policy", out IEnumerable<string>? policy));
            Assert.AreEqual("no-referrer", string.Join(", ", policy!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Referer:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Referrer-Policy:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ConflictReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Conflict",
            rawResponse: "HTTP/1.1 409 Conflict\r\nContent-Length: 5\r\nConnection: close\r\n\r\nclash",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.AreEqual("clash", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsFrameOptions()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Frame-Options: DENY\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Frame-Options", out IEnumerable<string>? frame));
            Assert.AreEqual("DENY", string.Join(", ", frame!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("X-Frame-Options:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsStrictTransportSecurity()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Strict-Transport-Security: max-age=31536000\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Strict-Transport-Security", out IEnumerable<string>? policy));
            Assert.AreEqual("max-age=31536000", string.Join(", ", policy!));
            Assert.IsNull(response.Headers.CacheControl);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Strict-Transport-Security:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsSaveData()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Save-Data", "on"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Save-Data", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nSave-Data: on\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsPermissionsPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Permissions-Policy: camera=()\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Permissions-Policy", out IEnumerable<string>? policy));
            Assert.AreEqual("camera=()", string.Join(", ", policy!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Permissions-Policy:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAcceptCH()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Accept-CH: Sec-CH-UA\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Accept-CH", out IEnumerable<string>? hints));
            Assert.AreEqual("Sec-CH-UA", string.Join(", ", hints!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Accept-CH:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Sec-CH-UA:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsCrossOriginEmbedderPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Cross-Origin-Embedder-Policy: require-corp\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Cross-Origin-Embedder-Policy", out IEnumerable<string>? policy));
            Assert.AreEqual("require-corp", string.Join(", ", policy!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Cross-Origin-Embedder-Policy:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Origin:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11GoneReturnsTheBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "Gone",
            rawResponse: "HTTP/1.1 410 Gone\r\nContent-Length: 4\r\nConnection: close\r\n\r\ngone",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.Gone, response.StatusCode);
            Assert.AreEqual("gone", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsNull(response.Headers.Location);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsContentSecurityPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Content-Security-Policy: default-src 'none'\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Content-Security-Policy", out IEnumerable<string>? policy));
            Assert.AreEqual("default-src 'none'", string.Join(", ", policy!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Content-Security-Policy:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsClearSiteData()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Clear-Site-Data: \"cache\"\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Clear-Site-Data", out IEnumerable<string>? directive));
            Assert.AreEqual("\"cache\"", string.Join(", ", directive!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Clear-Site-Data:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsTimingAllowOrigin()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Timing-Allow-Origin: *\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Timing-Allow-Origin", out IEnumerable<string>? origin));
            Assert.AreEqual("*", string.Join(", ", origin!));
            Assert.IsFalse(response.Headers.TryGetValues("Server-Timing", out _));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Timing-Allow-Origin:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsOriginAgentCluster()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Origin-Agent-Cluster: ?1\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Origin-Agent-Cluster", out IEnumerable<string>? cluster));
            Assert.AreEqual("?1", string.Join(", ", cluster!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Origin-Agent-Cluster:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Origin:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsDnsPrefetchControl()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-DNS-Prefetch-Control: off\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-DNS-Prefetch-Control", out IEnumerable<string>? prefetch));
            Assert.AreEqual("off", string.Join(", ", prefetch!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("X-DNS-Prefetch-Control:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsDnt()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("DNT", "1"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("DNT", out _));
            Assert.IsFalse(response.Headers.TryGetValues("Tk", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nDNT: 1\r\n", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAcceptPost()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Accept-Post: application/json\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Accept-Post", out IEnumerable<string>? acceptPost));
            Assert.AreEqual("application/json", string.Join(", ", acceptPost!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nAccept-Post:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsServiceWorkerAllowed()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Service-Worker-Allowed: /\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Service-Worker-Allowed", out IEnumerable<string>? allowed));
            Assert.AreEqual("/", string.Join(", ", allowed!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nService-Worker-Allowed:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsSupportsLoadingMode()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Supports-Loading-Mode: credentialed-prerender\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Supports-Loading-Mode", out IEnumerable<string>? loading));
            Assert.AreEqual("credentialed-prerender", string.Join(", ", loading!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nSupports-Loading-Mode:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsRobotsTag()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Robots-Tag: noindex\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Robots-Tag", out IEnumerable<string>? robots));
            Assert.AreEqual("noindex", string.Join(", ", robots!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nX-Robots-Tag:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsSecFetchDest()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Sec-Fetch-Dest", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nSec-Fetch-Dest: document\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nSec-Fetch-Mode:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nSec-Fetch-Site:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsReportingEndpoints()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Reporting-Endpoints: default=\"https://example.test/reports\"\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Reporting-Endpoints", out IEnumerable<string>? endpoints));
            Assert.AreEqual("default=\"https://example.test/reports\"", string.Join(", ", endpoints!));
            Assert.IsFalse(response.Headers.TryGetValues("Report-To", out _));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nReporting-Endpoints:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsRefresh()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Refresh: 5\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Refresh", out IEnumerable<string>? refresh));
            Assert.AreEqual("5", string.Join(", ", refresh!));
            Assert.IsNull(response.Headers.Location);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nRefresh:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsDocumentPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Document-Policy: force-load-at-top\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Document-Policy", out IEnumerable<string>? policy));
            Assert.AreEqual("force-load-at-top", string.Join(", ", policy!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nDocument-Policy:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nRequire-Document-Policy:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsPrefersColorScheme()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Sec-CH-Prefers-Color-Scheme", "dark"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Sec-CH-Prefers-Color-Scheme", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nSec-CH-Prefers-Color-Scheme: dark\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nSec-CH-Prefers-Reduced-Motion:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsXssProtection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-XSS-Protection: 0\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-XSS-Protection", out IEnumerable<string>? xss));
            Assert.AreEqual("0", string.Join(", ", xss!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nX-XSS-Protection:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsPermittedCrossDomainPolicies()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Permitted-Cross-Domain-Policies: none\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Permitted-Cross-Domain-Policies", out IEnumerable<string>? policies));
            Assert.AreEqual("none", string.Join(", ", policies!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nX-Permitted-Cross-Domain-Policies:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsDownloadOptions()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-Download-Options: noopen\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-Download-Options", out IEnumerable<string>? download));
            Assert.AreEqual("noopen", string.Join(", ", download!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nX-Download-Options:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsWantDigest()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Want-Digest", "sha-256"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Want-Digest", out _));
            Assert.IsFalse(response.Headers.TryGetValues("Content-Digest", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nWant-Digest: sha-256\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nContent-Digest:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsSunset()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Sunset: Sun, 06 Nov 1994 08:49:37 GMT\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Sunset", out IEnumerable<string>? sunset));
            Assert.AreEqual("Sun, 06 Nov 1994 08:49:37 GMT", string.Join(", ", sunset!));
            Assert.IsNull(response.Headers.Date);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nSunset:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsAim()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("A-IM", "identity"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("A-IM", out _));
            Assert.IsFalse(response.Headers.TryGetValues("IM", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nA-IM: identity\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nIM:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsUpgradeInsecureRequests()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Upgrade-Insecure-Requests", out _));
            Assert.IsFalse(response.Headers.TryGetValues("Upgrade", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nUpgrade-Insecure-Requests: 1\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nUpgrade:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsCrossOriginOpenerPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Cross-Origin-Opener-Policy: same-origin\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Cross-Origin-Opener-Policy", out IEnumerable<string>? opener));
            Assert.AreEqual("same-origin", string.Join(", ", opener!));
            Assert.IsFalse(response.Headers.TryGetValues("Cross-Origin-Embedder-Policy", out _));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Cross-Origin-Opener-Policy:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Origin:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsCdnCacheControl()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "CDN-Cache-Control: no-store\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("CDN-Cache-Control", out IEnumerable<string>? cdn));
            Assert.AreEqual("no-store", string.Join(", ", cdn!));
            Assert.IsNull(response.Headers.CacheControl);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nCDN-Cache-Control:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nCache-Control:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsAccessControlAllowMethods()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "Access-Control-Allow-Methods: GET\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Methods", out IEnumerable<string>? methods));
            Assert.AreEqual("GET", string.Join(", ", methods!));
            Assert.IsFalse(response.Headers.TryGetValues("Access-Control-Allow-Origin", out _));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nAccess-Control-Allow-Methods:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("Origin:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ResponseKeepsUaCompatible()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestCoreAsync(
            listener,
            certificate,
            "OK",
            "X-UA-Compatible: IE=edge\r\n",
            cancellationToken: cancel.Token
        );
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsTrue(response.Headers.TryGetValues("X-UA-Compatible", out IEnumerable<string>? compatible));
            Assert.AreEqual("IE=edge", string.Join(", ", compatible!));
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("GET /hello HTTP/1.1", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nX-UA-Compatible:", StringComparison.Ordinal), raw);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsEct()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("ECT", "4g"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("ECT", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nECT: 4g\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nRTT:", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nDownlink:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11RequestSendsServiceWorker()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<string> wire = ReadHttps11RequestAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Service-Worker", "script"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.IsFalse(response.Headers.TryGetValues("Service-Worker", out _));
            Assert.IsFalse(response.Headers.TryGetValues("Service-Worker-Allowed", out _));
            string raw = await wire.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(raw.Contains("\r\nService-Worker: script\r\n", StringComparison.Ordinal), raw);
            Assert.IsFalse(raw.Contains("\r\nService-Worker-Allowed:", StringComparison.Ordinal), raw);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await wire.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11GetAndPostSucceedOnATls12OnlyServer()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app =>
            {
                app.MapGet("/hello", (HttpContext context) => Results.Text(NegotiatedTls(context)));
                app.MapPost("/echo", async (HttpContext context) =>
                {
                    string body = await new StreamReader(context.Request.Body).ReadToEndAsync();
                    return Results.Text(NegotiatedTls(context) + ":" + body);
                });
            },
            null,
            HttpProtocols.Http1,
            requestClientCertificate: false,
            observedServerName: null,
            tlsProtocols: SslProtocols.Tls12);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        await AssertHttp11Tls12Async(address, SslProtocols.Tls12);
        await AssertHttp11Tls12Async(address, SslProtocols.None);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11Tls12SucceedsWithTheChromeProfile()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpContext context) => Results.Text(NegotiatedTls(context))),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: false,
            observedServerName: null,
            tlsProtocols: SslProtocols.Tls12);
        using TitaniumHttpHandler handler = Handler();
        handler.FingerprintProfile = TlsFingerprintProfiles.Chrome;
        handler.SslOptions.EnabledSslProtocols = SslProtocols.None;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual("Tls12", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task DefaultProtocolsNegotiateTls13AndTls12()
    {
        PlatformTls.RequireTls13();
        await using LoopbackServer tls13 = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpContext context) => Results.Text(NegotiatedTls(context))),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: false,
            observedServerName: null,
            tlsProtocols: SslProtocols.Tls13);
        await using LoopbackServer tls12 = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpContext context) => Results.Text(NegotiatedTls(context))),
            null,
            HttpProtocols.Http1,
            requestClientCertificate: false,
            observedServerName: null,
            tlsProtocols: SslProtocols.Tls12);
        using TitaniumHttpHandler handler = Handler();
        Assert.AreEqual(SslProtocols.None, handler.SslOptions.EnabledSslProtocols);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage modern = new(HttpMethod.Get, "https://127.0.0.1:" + tls13.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage modernResponse = await client.SendAsync(modern);
        Assert.AreEqual("Tls13", await modernResponse.Content.ReadAsStringAsync());
        using HttpRequestMessage legacy = new(HttpMethod.Get, "https://127.0.0.1:" + tls12.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage legacyResponse = await client.SendAsync(legacy);
        Assert.AreEqual("Tls12", await legacyResponse.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task PlatformServerProtocolsCompleteAHandshakeWithTheManagedClient()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<SslProtocols> server = ServeOneProtocolHandshakeAsync(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(PlatformTls.ServerProtocols, await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
        }
    }

    private static async Task<SslProtocols> ServeOneProtocolHandshakeAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        SslProtocols negotiated = stream.SslProtocol;
        await ReadHeaderTextAsync(stream, cancellationToken);
        await stream.WriteAsync(
            System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"),
            cancellationToken);
        await stream.FlushAsync(cancellationToken);
        return negotiated;
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task LegacyTlsAndTls11AreRejected()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        try
        {
#pragma warning disable SYSLIB0039 // TLS 1.0 and 1.1 are the versions this test rejects.
            await AssertLegacyTlsRejectedAsync(port, SslProtocols.Tls);
            await AssertLegacyTlsRejectedAsync(port, SslProtocols.Tls11);
#pragma warning restore SYSLIB0039
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task AssertHttp11Tls12Async(string address, SslProtocols protocols)
    {
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.EnabledSslProtocols = protocols;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage get = new(HttpMethod.Get, address + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage got = await client.SendAsync(get);
        Assert.AreEqual(HttpStatusCode.OK, got.StatusCode);
        Assert.AreEqual("Tls12", await got.Content.ReadAsStringAsync());
        Assert.AreEqual(1, got.Version.Major);
        Assert.AreSame(get, got.RequestMessage);

        using HttpRequestMessage post = new(HttpMethod.Post, address + "/echo")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("ping"),
        };
        using HttpResponseMessage posted = await client.SendAsync(post);
        Assert.AreEqual(HttpStatusCode.OK, posted.StatusCode);
        Assert.AreEqual("Tls12:ping", await posted.Content.ReadAsStringAsync());
        Assert.AreEqual(1, posted.Version.Major);
        Assert.AreSame(post, posted.RequestMessage);
    }

    private static async Task AssertLegacyTlsRejectedAsync(int port, SslProtocols protocols)
    {
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.EnabledSslProtocols = protocols;
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(request));
        Assert.IsTrue(HasException<TlsVersionNotSupportedException>(ex), ex.ToString());
    }

    private static bool HasException<TException>(Exception exception)
        where TException : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException)
            {
                return true;
            }
        }

        return false;
    }

    private static string NegotiatedTls(HttpContext context)
    {
        ITlsHandshakeFeature? feature = context.Features.Get<ITlsHandshakeFeature>();
        return feature is null ? "none" : feature.Protocol.ToString();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3EmptyTargetHostSendsTheUriHost()
    {
        using X509Certificate2 certificate = CreateHttp3Certificate();
        TaskCompletionSource<string> serverName = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            AllowManagedStackUnderFips = true,
            ConnectionOptionsCallback = (_, hello, _) =>
            {
                serverName.TrySetResult(hello.ServerName);
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    AllowManagedStackUnderFips = true,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                    },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await ReplyAsync(server, cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual("127.0.0.1", await serverName.Task);
        Assert.AreEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        await server.DisposeAsync();
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11GzipStaysCompressedWhenDecompressionIsOff()
    {
        byte[] payload;
        using (MemoryStream encoded = new())
        {
            using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write("hello"u8);
            }

            payload = encoded.ToArray();
        }

        string? acceptEncoding = null;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/gzip", async context =>
            {
                acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
                context.Response.Headers.ContentEncoding = "gzip";
                context.Response.ContentType = "text/plain";
                context.Response.ContentLength = payload.Length;
                await context.Response.Body.WriteAsync(payload);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        Assert.AreEqual(DecompressionMethods.None, handler.AutomaticDecompression);
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/gzip")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        CollectionAssert.AreEqual(payload, body);
        Assert.AreEqual("gzip", string.Join(", ", response.Content.Headers.ContentEncoding));
        Assert.AreEqual("", acceptEncoding);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11DecompressesGzip()
    {
        byte[] payload;
        using (MemoryStream encoded = new())
        {
            using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write("hello"u8);
            }

            payload = encoded.ToArray();
        }

        string? acceptEncoding = null;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/gzip", async context =>
            {
                acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
                context.Response.Headers.ContentEncoding = "gzip";
                context.Response.ContentType = "text/plain";
                context.Response.ContentLength = payload.Length;
                await context.Response.Body.WriteAsync(payload);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        handler.AutomaticDecompression = DecompressionMethods.GZip;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/gzip")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("hello", body);
        Assert.IsTrue(acceptEncoding?.Contains("gzip", StringComparison.OrdinalIgnoreCase) ?? false, acceptEncoding);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11DeflateStaysCompressedWhenDecompressionIsOff()
    {
        byte[] payload;
        using (MemoryStream encoded = new())
        {
            using (DeflateStream deflate = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write("hello"u8);
            }

            payload = encoded.ToArray();
        }

        string? acceptEncoding = null;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/deflate", async context =>
            {
                acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
                context.Response.Headers.ContentEncoding = "deflate";
                context.Response.ContentType = "text/plain";
                context.Response.ContentLength = payload.Length;
                await context.Response.Body.WriteAsync(payload);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        Assert.AreEqual(DecompressionMethods.None, handler.AutomaticDecompression);
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/deflate")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        CollectionAssert.AreEqual(payload, body);
        Assert.AreEqual("deflate", string.Join(", ", response.Content.Headers.ContentEncoding));
        Assert.AreEqual("", acceptEncoding);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11DecompressesDeflate()
    {
        byte[] payload;
        using (MemoryStream encoded = new())
        {
            using (DeflateStream deflate = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write("hello"u8);
            }

            payload = encoded.ToArray();
        }

        string? acceptEncoding = null;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/deflate", async context =>
            {
                acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
                context.Response.Headers.ContentEncoding = "deflate";
                context.Response.ContentType = "text/plain";
                context.Response.ContentLength = payload.Length;
                await context.Response.Body.WriteAsync(payload);
            }),
            null,
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        handler.AutomaticDecompression = DecompressionMethods.Deflate;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/deflate")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("hello", body);
        Assert.IsTrue(acceptEncoding?.Contains("deflate", StringComparison.OrdinalIgnoreCase) ?? false, acceptEncoding);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SendsAndStoresACookie()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpContext context) =>
            {
                string incoming = context.Request.Cookies["session"] ?? "none";
                context.Response.Cookies.Append("next", "two");
                return Results.Text(incoming);
            }),
            null,
            HttpProtocols.Http1);
        Uri uri = new("https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        CookieContainer cookies = new();
        cookies.Add(uri, new Cookie("session", "one"));
        using TitaniumHttpHandler handler = Handler();
        handler.CookieContainer = cookies;
        handler.UseCookies = true;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("one", body);
        CookieCollection stored = cookies.GetCookies(uri);
        Assert.AreEqual("one", stored["session"]?.Value);
        Assert.AreEqual("two", stored["next"]?.Value);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11CookiePathLimitsWhereItIsSent()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app =>
            {
                app.MapGet("/only", (HttpContext context) =>
                {
                    context.Response.Cookies.Append("next", "two", new CookieOptions { Path = "/only" });
                    return Results.Text(context.Request.Cookies["next"] ?? "none");
                });
                app.MapGet("/other", (HttpContext context) => Results.Text(context.Request.Cookies["next"] ?? "none"));
            },
            null,
            HttpProtocols.Http1);
        string root = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
        CookieContainer cookies = new();
        using TitaniumHttpHandler handler = Handler();
        handler.CookieContainer = cookies;
        handler.UseCookies = true;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage first = new(HttpMethod.Get, root + "/only")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first);
        Assert.AreEqual("none", await firstResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("two", cookies.GetCookies(new Uri(root + "/only"))["next"]?.Value);
        Assert.IsNull(cookies.GetCookies(new Uri(root + "/other"))["next"]);

        using HttpRequestMessage other = new(HttpMethod.Get, root + "/other")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage otherResponse = await client.SendAsync(other);
        Assert.AreEqual("none", await otherResponse.Content.ReadAsStringAsync());
        Assert.AreSame(other, otherResponse.RequestMessage);

        using HttpRequestMessage again = new(HttpMethod.Get, root + "/only")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage againResponse = await client.SendAsync(again);
        Assert.AreEqual("two", await againResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(1, againResponse.Version.Major);
        Assert.AreSame(again, againResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11ExpiredSetCookieDropsTheStoredCookie()
    {
        int hits = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            app => app.MapGet("/hello", (HttpContext context) =>
            {
                int hit = Interlocked.Increment(ref hits);
                string incoming = context.Request.Cookies["next"] ?? "none";
                if (hit == 1)
                {
                    context.Response.Cookies.Append("next", "two");
                }
                else if (hit == 2)
                {
                    context.Response.Cookies.Delete("next");
                }

                return Results.Text(incoming);
            }),
            null,
            HttpProtocols.Http1);
        Uri uri = new("https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        CookieContainer cookies = new();
        using TitaniumHttpHandler handler = Handler();
        handler.CookieContainer = cookies;
        handler.UseCookies = true;
        using HttpClient client = new(handler, disposeHandler: false);

        using (HttpRequestMessage first = new(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        })
        {
            using HttpResponseMessage response = await client.SendAsync(first);
            Assert.AreEqual("none", await response.Content.ReadAsStringAsync());
            Assert.AreEqual("two", cookies.GetCookies(uri)["next"]?.Value);
        }

        using (HttpRequestMessage second = new(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        })
        {
            using HttpResponseMessage response = await client.SendAsync(second);
            Assert.AreEqual("two", await response.Content.ReadAsStringAsync());
            Assert.IsNull(cookies.GetCookies(uri)["next"]);
            Assert.AreSame(second, response.RequestMessage);
        }

        using HttpRequestMessage third = new(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage thirdResponse = await client.SendAsync(third);
        Assert.AreEqual("none", await thirdResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(1, thirdResponse.Version.Major);
        Assert.AreSame(third, thirdResponse.RequestMessage);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11UseCookiesFalseLeavesTheContainerUnused()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/hello", (HttpContext context) =>
            {
                string incoming = context.Request.Cookies["session"] ?? "none";
                context.Response.Cookies.Append("next", "two");
                return Results.Text(incoming);
            }),
            null,
            HttpProtocols.Http1);
        Uri uri = new("https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/hello");
        CookieContainer cookies = new();
        cookies.Add(uri, new Cookie("session", "one"));
        using TitaniumHttpHandler handler = Handler();
        handler.CookieContainer = cookies;
        handler.UseCookies = false;
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("none", body);
        CookieCollection stored = cookies.GetCookies(uri);
        Assert.AreEqual(1, stored.Count);
        Assert.AreEqual("one", stored["session"]?.Value);
        Assert.IsNull(stored["next"]);
        Assert.AreEqual(1, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
    }

    private static X509Certificate2 CreateClientCertificate() => CreateClientCertificate("client");

    private static X509Certificate2 CreateClientCertificate(string commonName)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=" + commonName, key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2PostBodyIsReturned()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SslApplicationProtocol> server = ServeHttp2EchoAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("payload", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            Assert.AreEqual(SslApplicationProtocol.Http2, await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2LargeUploadAndDownloadMatchTheirHashes()
    {
        byte[] upload = Pattern(1024 * 1024);
        byte[] download = Pattern(1024 * 1024 + 17);
        string uploadHash = Convert.ToHexString(SHA256.HashData(upload));
        string downloadHash = Convert.ToHexString(SHA256.HashData(download));
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2HashAsync(listener, certificate, download, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/blob")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(upload),
            };
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(2, response.Version.Major);
            Assert.IsTrue(response.Headers.TryGetValues("x-upload-sha256", out IEnumerable<string>? hashes));
            Assert.AreEqual(uploadHash, hashes!.Single());
            await using Stream body = await response.Content.ReadAsStreamAsync(cancel.Token);
            using IncrementalHash got = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] chunk = new byte[8192];
            while (true)
            {
                int count = await body.ReadAsync(chunk, cancel.Token);
                if (count == 0)
                {
                    break;
                }

                got.AppendData(chunk.AsSpan(0, count));
            }

            Assert.AreEqual(downloadHash, Convert.ToHexString(got.GetHashAndReset()));
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            Assert.AreEqual(uploadHash, await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2IdleConnectionIsReused()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(int FirstStream, int SecondStream)> server = ServeHttp2ReuseAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
            handler.PooledConnectionIdleTimeout = TimeSpan.FromMilliseconds(200);
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, firstResponse.Version.Major);
            Assert.AreSame(first, firstResponse.RequestMessage);
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancel.Token);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage secondResponse = await client.SendAsync(second, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool extraArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(extraLimit.Token);
                extraArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(extraArrived);
            release.TrySetResult();
            (int firstStream, int secondStream) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreNotEqual(firstStream, secondStream);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ConnectionLifetimeOpensAnotherConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2TwoConnectionsAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
            handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(200);
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, firstResponse.Version.Major);
            Assert.AreSame(first, firstResponse.RequestMessage);
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancel.Token);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage secondResponse = await client.SendAsync(second, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2MaxConnectionsPerServerKeepsTwoRequestsOnOneConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource firstHeaders = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<(int FirstStream, int SecondStream)> streamsSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2TwoInFlightAsync(listener, certificate, firstHeaders, streamsSeen, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.MaxConnectionsPerServer = 1;
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> firstPending = client.SendAsync(first, cancel.Token);
            await firstHeaders.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> secondPending = client.SendAsync(second, cancel.Token);
            (int firstStream, int secondStream) = await streamsSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreNotEqual(firstStream, secondStream);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool extraArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(extraLimit.Token);
                extraArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(extraArrived);
            using HttpResponseMessage firstResponse = await firstPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            using HttpResponseMessage secondResponse = await secondPending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, firstResponse.Version.Major);
            Assert.AreEqual(2, secondResponse.Version.Major);
            Assert.AreSame(first, firstResponse.RequestMessage);
            Assert.AreSame(second, secondResponse.RequestMessage);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ConcurrentRequestsSendMonotonicHeadersStreamIds()
    {
        const int RequestCount = 64;
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource<(bool Violation, List<int> StreamIds)> headerOrder = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2StrictHeaderOrderAsync(listener, certificate, RequestCount, headerOrder, release.Task, cancel.Token);
        List<HttpRequestMessage> requests = new(RequestCount);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.MaxConnectionsPerServer = 1;
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/concurrent";
            Task<HttpResponseMessage>[] pending = new Task<HttpResponseMessage>[RequestCount];
            for (int i = 0; i < RequestCount; i++)
            {
                HttpRequestMessage request = new(HttpMethod.Get, address + "?i=" + i.ToString(CultureInfo.InvariantCulture))
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                };
                requests.Add(request);
                pending[i] = client.SendAsync(request, cancel.Token);
            }

            HttpResponseMessage[] responses = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            foreach (HttpResponseMessage response in responses)
            {
                using (response)
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual(2, response.Version.Major);
                    Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
                }
            }

            release.TrySetResult();
            (bool violation, List<int> streamIds) = await headerOrder.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(violation, "The origin observed out-of-order or repeated HEADERS stream IDs: " + string.Join(",", streamIds));
            Assert.AreEqual(RequestCount, streamIds.Count);
            for (int i = 0; i < streamIds.Count; i++)
            {
                Assert.AreEqual(1 + (i * 2), streamIds[i], "HEADERS stream IDs were not strictly monotonic on the wire.");
            }

            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            foreach (HttpRequestMessage request in requests)
            {
                request.Dispose();
            }

            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ReservationReleasedBeforeHeadersDoesNotBurnStreamId()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2WaitForHeadersAsync(listener, certificate, arrived, release.Task, cancel.Token);
        Uri uri = new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello");
        try
        {
            using TitaniumHttpHandler handler = Handler();
            Http2Connection connection = await Http2Connection.ConnectAsync(handler, uri, port, static () => { }, cancel.Token);
            try
            {
                Assert.IsTrue(connection.TryAcquireStream());
                Assert.AreEqual(1, connection.ActiveStreams);
                using (HttpRequestMessage abandoned = new(HttpMethod.Get, uri))
                {
                    Http2Stream released = connection.CreateStream(abandoned, DecompressionMethods.None);
                    Assert.AreEqual(0, released.Id);
                    connection.ReleaseStream(released);
                    Assert.AreEqual(0, connection.ActiveStreams);
                    connection.ReleaseStream(released);
                    Assert.AreEqual(0, connection.ActiveStreams);
                    Assert.IsTrue(connection.TryAcquireStream());
                    Assert.AreEqual(1, connection.ActiveStreams);
                    Http2Stream aborted = connection.CreateStream(abandoned, DecompressionMethods.None);
                    Assert.AreEqual(0, aborted.Id);
                    connection.AbortStream(aborted);
                    connection.ReleaseStream(aborted);
                    Assert.AreEqual(0, connection.ActiveStreams);
                }

                Assert.IsTrue(connection.TryAcquireStream());
                using HttpRequestMessage request = new(HttpMethod.Get, uri);
                Http2Stream live = connection.CreateStream(request, DecompressionMethods.None);
                List<(string Name, string Value)> fields =
                [
                    (":method", "GET"),
                    (":scheme", "https"),
                    (":authority", uri.Authority),
                    (":path", "/hello"),
                ];
                await connection.SendRequestAsync(live, fields, cancel.Token);
                Assert.AreEqual(1, live.Id);
                await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
                connection.ReleaseStream(live);
                Assert.AreEqual(0, connection.ActiveStreams);
            }
            finally
            {
                connection.Dispose();
            }

            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2DecompressesGzip()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> server = ServeHttp2GzipAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.AutomaticDecompression = DecompressionMethods.GZip;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/gzip")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("hello", body);
            Assert.AreEqual(0, response.Content.Headers.ContentEncoding.Count);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string? acceptEncoding = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(acceptEncoding?.Contains("gzip", StringComparison.OrdinalIgnoreCase) ?? false, acceptEncoding);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2GoAwayOpensAnotherConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2GoAwayAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, firstResponse.Version.Major);
            Assert.AreSame(first, firstResponse.RequestMessage);
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage secondResponse = await client.SendAsync(second, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2PresentsTheClientCertificate()
    {
        PlatformTls.RequireTls13();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        using X509Certificate2 clientCertificate = CreateClientCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2ClientCertificateAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCertificate };
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/who")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.IsTrue(body.Contains("CN=client", StringComparison.Ordinal), body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string subject = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(subject.Contains("CN=client", StringComparison.Ordinal), subject);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SelectionCallbackChoosesTheClientCertificate()
    {
        PlatformTls.RequireTls13();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        using X509Certificate2 first = CreateClientCertificate("first");
        using X509Certificate2 second = CreateClientCertificate("second");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2ClientCertificateAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.SslOptions.ClientCertificates = new X509CertificateCollection { first, second };
            handler.SslOptions.LocalCertificateSelectionCallback = static (_, _, localCertificates, _, _) => localCertificates[1];
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/who")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.IsTrue(body.Contains("CN=second", StringComparison.Ordinal), body);
            Assert.IsFalse(body.Contains("CN=first", StringComparison.Ordinal), body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string subject = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(subject.Contains("CN=second", StringComparison.Ordinal), subject);
            Assert.IsFalse(subject.Contains("CN=first", StringComparison.Ordinal), subject);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SkipsAClientCertificateWithoutAPrivateKey()
    {
        PlatformTls.RequireTls13();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        using X509Certificate2 source = CreateClientCertificate("bare");
        using X509Certificate2 bare = X509CertificateLoader.LoadCertificate(source.Export(X509ContentType.Cert));
        using X509Certificate2 kept = CreateClientCertificate("kept");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2ClientCertificateAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.SslOptions.ClientCertificates = new X509CertificateCollection { bare, kept };
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/who")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.IsTrue(body.Contains("CN=kept", StringComparison.Ordinal), body);
            Assert.IsFalse(body.Contains("CN=bare", StringComparison.Ordinal), body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string subject = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsTrue(subject.Contains("CN=kept", StringComparison.Ordinal), subject);
            Assert.IsFalse(subject.Contains("CN=bare", StringComparison.Ordinal), subject);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SendsAndStoresACookie()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        Uri uri = new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello");
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> server = ServeHttp2CookieAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            CookieContainer cookies = new();
            cookies.Add(uri, new Cookie("session", "one"));
            using TitaniumHttpHandler handler = Handler();
            handler.CookieContainer = cookies;
            handler.UseCookies = true;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, uri)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string? cookie = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("session=one", cookie);
            CookieCollection stored = cookies.GetCookies(uri);
            Assert.AreEqual("one", stored["session"]?.Value);
            Assert.AreEqual("two", stored["next"]?.Value);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2UseCookiesFalseLeavesTheContainerUnused()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        Uri uri = new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello");
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> server = ServeHttp2CookieAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            CookieContainer cookies = new();
            cookies.Add(uri, new Cookie("session", "one"));
            using TitaniumHttpHandler handler = Handler();
            handler.CookieContainer = cookies;
            handler.UseCookies = false;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, uri)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string? cookie = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsNull(cookie);
            CookieCollection stored = cookies.GetCookies(uri);
            Assert.AreEqual(1, stored.Count);
            Assert.AreEqual("one", stored["session"]?.Value);
            Assert.IsNull(stored["next"]);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2BodyReadStopsWhenCancelled()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2OpenBodyAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/slow")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            await using Stream body = await response.Content.ReadAsStreamAsync(cancel.Token);
            using CancellationTokenSource readCancel = new();
            ValueTask<int> read = body.ReadAsync(new byte[8], readCancel.Token);
            readCancel.Cancel();
            long started = Environment.TickCount64;
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await read);
            Assert.IsTrue(Environment.TickCount64 - started < 2000);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestStopsWhenCancelledBeforeTheResponseHeaders()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2WaitForHeadersAsync(listener, certificate, arrived, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/wait")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using CancellationTokenSource requestCancel = new();
            Task<HttpResponseMessage> pending = client.SendAsync(request, requestCancel.Token);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            long started = Environment.TickCount64;
            requestCancel.Cancel();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
            Assert.IsTrue(Environment.TickCount64 - started < 2000);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SucceedsOnATls12OnlyServer()
    {
        Assert.AreEqual(SslProtocols.Tls12, await Http2Tls12RoundTripAsync(SslProtocols.Tls12, profile: null));
        Assert.AreEqual(SslProtocols.Tls12, await Http2Tls12RoundTripAsync(SslProtocols.None, profile: null));
        Assert.AreEqual(SslProtocols.Tls12, await Http2Tls12RoundTripAsync(SslProtocols.None, TlsFingerprintProfiles.Chrome));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2BodyDrainsAfterConnectionCloseFollowingEndStream()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        const string Body = "completed-body";
        Task server = ServeHttp2EndedBodyThenCloseAsync(listener, certificate, Body, cancel.Token);
        Uri uri = new("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello");
        try
        {
            using TitaniumHttpHandler handler = Handler();
            Http2Connection connection = await Http2Connection.ConnectAsync(handler, uri, port, static () => { }, cancel.Token);
            try
            {
                Assert.IsTrue(connection.TryAcquireStream());
                using HttpRequestMessage request = new(HttpMethod.Get, uri);
                Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
                List<(string Name, string Value)> fields =
                [
                    (":method", "GET"),
                    (":scheme", "https"),
                    (":authority", uri.Authority),
                    (":path", "/hello"),
                ];
                await connection.SendRequestAsync(stream, fields, cancel.Token);
                using HttpResponseMessage response = await stream.ResponseTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
                await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
                while (!connection.IsClosed)
                {
                    await Task.Delay(10, cancel.Token);
                }

                Assert.IsNull(stream.Error);
                string body = await response.Content.ReadAsStringAsync(cancel.Token);
                Assert.AreEqual(Body, body);
                Assert.IsNull(stream.Error);
            }
            finally
            {
                connection.Dispose();
            }
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2UsesTargetHostAsTheServerName()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2TargetHostAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.SslOptions.TargetHost = "app.example";
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            Assert.AreEqual("app.example", await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2EmptyTargetHostSendsTheUriHost()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2TargetHostAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            Assert.AreEqual("127.0.0.1", await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestReusesTheConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(int FirstStream, int SecondStream)> server = ServeHttp2ReuseAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("ok", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, firstResponse.Version.Major);
            Assert.AreSame(first, firstResponse.RequestMessage);

            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage secondResponse = await client.SendAsync(second, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("ok", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool extraArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(extraLimit.Token);
                extraArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(extraArrived);
            release.TrySetResult();
            (int firstStream, int secondStream) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreNotEqual(firstStream, secondStream);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestLeavesTransferEncodingOff()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(byte[] Headers, byte[] Body)> server = ServeHttp2PostAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("Transfer-Encoding", "chunked"));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            (byte[] headers, byte[] posted) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsNull(ReadHttp2HeaderValue(headers, "transfer-encoding"), Convert.ToHexString(headers));
            Assert.AreEqual("payload", System.Text.Encoding.ASCII.GetString(posted));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2EmptyPostSendsAnEmptyDataFrame()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(byte[] Headers, bool HeadersEnded, int DataFrames, int DataLength)> server =
            ServeHttp2EmptyPostAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent(string.Empty),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            (byte[] headers, bool headersEnded, int dataFrames, int dataLength) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("POST", ReadHttp2Method(headers), Convert.ToHexString(headers));
            Assert.IsFalse(headersEnded, Convert.ToHexString(headers));
            Assert.AreEqual(1, dataFrames);
            Assert.AreEqual(0, dataLength);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2PostSendsTheContentType()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(byte[] Headers, byte[] Body)> server = ServeHttp2PostAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/post")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            (byte[] headers, byte[] posted) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            string contentType = ReadHttp2HeaderValue(headers, "content-type") ?? string.Empty;
            Assert.AreEqual("POST", ReadHttp2Method(headers), Convert.ToHexString(headers));
            Assert.IsTrue(contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase), contentType + " " + Convert.ToHexString(headers));
            Assert.AreEqual("payload", System.Text.Encoding.ASCII.GetString(posted));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestJoinsARepeatedHeader()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> server = ServeHttp2CallerHeaderAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Assert.IsTrue(request.Headers.TryAddWithoutValidation("X-Trace", TraceOneTwo));
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            byte[] headers = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("one, two", ReadHttp2HeaderValue(headers, "x-trace"), Convert.ToHexString(headers));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestSendsACallerHeaderAndLeavesConnectionOff()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> server = ServeHttp2CallerHeaderAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TryAddWithoutValidation("X-Trace", "one");
            request.Headers.TryAddWithoutValidation("Connection", "close");
            request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
            request.Headers.TryAddWithoutValidation("Keep-Alive", "timeout=5");
            request.Headers.TryAddWithoutValidation("Proxy-Connection", "keep-alive");
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            byte[] headers = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("one", ReadHttp2HeaderValue(headers, "x-trace"), Convert.ToHexString(headers));
            Assert.IsNull(ReadHttp2HeaderValue(headers, "connection"), Convert.ToHexString(headers));
            Assert.IsNull(ReadHttp2HeaderValue(headers, "upgrade"), Convert.ToHexString(headers));
            Assert.AreEqual("timeout=5", ReadHttp2HeaderValue(headers, "keep-alive"), Convert.ToHexString(headers));
            Assert.IsNull(ReadHttp2HeaderValue(headers, "proxy-connection"), Convert.ToHexString(headers));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2CallerHostBecomesTheAuthority()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> server = ServeHttp2CallerHeaderAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Host = "app.example";
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("ok", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            byte[] headers = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("app.example", ReadHttp2HeaderValue(headers, ":authority"), Convert.ToHexString(headers));
            Assert.IsNull(ReadHttp2HeaderValue(headers, "host"), Convert.ToHexString(headers));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestSendsSchemeHttps()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> server = ServeHttp2CallerHeaderAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            byte[] headers = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("https", ReadHttp2HeaderValue(headers, ":scheme"), Convert.ToHexString(headers));
            Assert.AreEqual("GET", ReadHttp2HeaderValue(headers, ":method"), Convert.ToHexString(headers));
            Assert.AreEqual("/hello", ReadHttp2HeaderValue(headers, ":path"), Convert.ToHexString(headers));
            Assert.AreEqual("127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture), ReadHttp2HeaderValue(headers, ":authority"), Convert.ToHexString(headers));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RequestKeepsTheQueryOnThePath()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2QueryAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello?x=1")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("/hello?x=1", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string path = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("/hello?x=1", path);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2FragmentStaysOffThePath()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2QueryAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello?x=1#section")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("/hello?x=1", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string path = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("/hello?x=1", path);
            Assert.AreEqual("#section", request.RequestUri!.Fragment);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2EncodedPathStaysEncoded()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> server = ServeHttp2QueryAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello%20world?x=%2F")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("/hello%20world?x=%2F", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            string path = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("/hello%20world?x=%2F", path);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RedirectLimitStopsALongerChain()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(string First, string Second, string? Third, string Landed)> server =
            ServeHttp2RedirectLimitAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/a";
            using TitaniumHttpHandler handler = Handler();
            handler.MaxAutomaticRedirections = 1;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage limited = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await client.SendAsync(limited, cancel.Token));
            Assert.AreEqual("The redirect limit was reached.", ex.Message);

            using TitaniumHttpHandler longer = Handler();
            longer.MaxAutomaticRedirections = 2;
            using HttpClient again = new(longer, disposeHandler: false);
            using HttpRequestMessage allowed = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await again.SendAsync(allowed, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("landed", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(allowed, response.RequestMessage);
            release.TrySetResult();
            (string first, string second, string? third, string landed) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("/a", first);
            Assert.AreEqual("/b", second);
            Assert.IsNull(third);
            Assert.AreEqual("/c", landed);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2AllowAutoRedirectFalseReturnsTheRedirect()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> server = ServeHttp2RedirectWithoutFollowingAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.AllowAutoRedirect = false;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/from")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
            Assert.IsTrue(response.Headers.Location?.OriginalString.EndsWith("/land", StringComparison.Ordinal));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            bool followed = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(followed);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RedirectDoesNotCopyTheHostHeader()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2HostRedirectAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/from")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Host = "evil.example";
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string host = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, host);
            Assert.AreEqual("127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture), host);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RedirectCopiesACookieHeaderOnlyWhenCookiesAreOff()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2CookieRedirectAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/from";
            using TitaniumHttpHandler manual = Handler();
            manual.UseCookies = false;
            using HttpClient manualClient = new(manual, disposeHandler: false);
            using HttpRequestMessage manualRequest = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            manualRequest.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
            using HttpResponseMessage manualResponse = await manualClient.SendAsync(manualRequest, cancel.Token);
            string copied = await manualResponse.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, manualResponse.StatusCode, copied);
            Assert.AreEqual("sid=manual", copied);
            Assert.AreEqual(2, manualResponse.Version.Major);
            Assert.AreSame(manualRequest, manualResponse.RequestMessage);

            using TitaniumHttpHandler stored = Handler();
            stored.UseCookies = true;
            using HttpClient storedClient = new(stored, disposeHandler: false);
            using HttpRequestMessage storedRequest = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            storedRequest.Headers.TryAddWithoutValidation("Cookie", "sid=manual");
            using HttpResponseMessage storedResponse = await storedClient.SendAsync(storedRequest, cancel.Token);
            string omitted = await storedResponse.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, storedResponse.StatusCode, omitted);
            Assert.AreEqual("none", omitted);
            Assert.AreEqual(2, storedResponse.Version.Major);
            Assert.AreSame(storedRequest, storedResponse.RequestMessage);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RedirectDropsAuthorizationWhenTheHostChanges()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(string? Dropped, string? Landed, string? Kept, string? KeptHop)> server =
            ServeHttp2AuthorizationRedirectAsync(listener, certificate, port, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
            using HttpRequestMessage changed = new(HttpMethod.Get, address + "/drop")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            changed.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
            using HttpResponseMessage dropped = await client.SendAsync(changed, cancel.Token);
            Assert.AreEqual("absent", await dropped.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, dropped.Version.Major);
            Assert.AreSame(changed, dropped.RequestMessage);

            using TitaniumHttpHandler again = Handler();
            using HttpClient keepClient = new(again, disposeHandler: false);
            using HttpRequestMessage same = new(HttpMethod.Get, "https://localhost:" + port.ToString(CultureInfo.InvariantCulture) + "/keep")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            same.Headers.TryAddWithoutValidation("Authorization", "Bearer secret");
            using HttpResponseMessage kept = await keepClient.SendAsync(same, cancel.Token);
            Assert.AreEqual("present", await kept.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, kept.Version.Major);
            Assert.AreSame(same, kept.RequestMessage);
            release.TrySetResult();
            (string? droppedAuthorization, string? landedAuthorization, string? keptAuthorization, string? keptHopAuthorization) =
                await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual("Bearer secret", droppedAuthorization);
            Assert.IsNull(landedAuthorization);
            Assert.AreEqual("Bearer secret", keptAuthorization);
            Assert.AreEqual("Bearer secret", keptHopAuthorization);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2TemporaryRedirectKeepsThePostBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(SslApplicationProtocol Protocol, byte[] SecondHeaders, byte[] SecondBody)> server =
            ServeHttp2TemporaryRedirectAsync(listener, certificate, port, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("followed", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            (SslApplicationProtocol protocol, byte[] secondHeaders, byte[] secondBody) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, protocol);
            Assert.AreEqual("POST", ReadHttp2Method(secondHeaders), Convert.ToHexString(secondHeaders));
            Assert.AreEqual("payload", System.Text.Encoding.ASCII.GetString(secondBody));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SeeOtherKeepsHead()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(SslApplicationProtocol Protocol, byte[] FirstHeaders, byte[] SecondHeaders)> server =
            ServeHttp2SeeOtherAsync(listener, certificate, port, release.Task, true, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Head, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual(string.Empty, body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            (SslApplicationProtocol protocol, byte[] firstHeaders, byte[] secondHeaders) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, protocol);
            Assert.AreEqual("HEAD", ReadHttp2Method(firstHeaders), Convert.ToHexString(firstHeaders));
            Assert.AreEqual("HEAD", ReadHttp2Method(secondHeaders), Convert.ToHexString(secondHeaders));
            Assert.IsFalse(secondHeaders.Contains((byte)0x82), Convert.ToHexString(secondHeaders));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SeeOtherTurnsPostIntoGet()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(SslApplicationProtocol Protocol, byte[] FirstHeaders, byte[] SecondHeaders)> server =
            ServeHttp2SeeOtherAsync(listener, certificate, port, release.Task, false, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Post, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("payload"),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("followed", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            (SslApplicationProtocol protocol, byte[] firstHeaders, byte[] secondHeaders) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, protocol);
            Assert.IsTrue(firstHeaders.Contains((byte)0x83), Convert.ToHexString(firstHeaders));
            Assert.IsTrue(secondHeaders.Contains((byte)0x82), Convert.ToHexString(secondHeaders));
            Assert.IsFalse(secondHeaders.Contains((byte)0x83), Convert.ToHexString(secondHeaders));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2RedirectIsFollowedOnHttp2()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(SslApplicationProtocol Protocol, int FirstStream, int SecondStream)> server =
            ServeHttp2RedirectAsync(listener, certificate, port, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("followed", body);
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool extraArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(extraLimit.Token);
                extraArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(extraArrived);
            release.TrySetResult();
            (SslApplicationProtocol protocol, int firstStream, int secondStream) = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, protocol);
            Assert.AreNotEqual(firstStream, secondStream);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2TrailerIsReadable()
    {
        await AssertHttp2StatusIsReturned(
            HttpMethod.Get,
            HttpVersionPolicy.RequestVersionExact,
            Http2Status200TrailerAndBody,
            HttpStatusCode.OK,
            "ok",
            trailerName: "x-trace",
            trailerValue: "done");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ResponseKeepsEveryValueOfARepeatedHeader()
    {
        await AssertHttp2StatusIsReturned(
            HttpMethod.Get,
            HttpVersionPolicy.RequestVersionExact,
            Http2Status200RepeatedHeaderAndBody,
            HttpStatusCode.OK,
            "ok",
            headerName: "x-trace",
            headerValues: ["one", "two"]);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ResponseContentLengthIsReadable()
    {
        await AssertHttp2StatusIsReturned(
            HttpMethod.Get,
            HttpVersionPolicy.RequestVersionExact,
            Http2Status200ContentLengthAndBody,
            HttpStatusCode.OK,
            "ok",
            contentLength: 2);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ResponseContentTypeIsReadable()
    {
        await AssertHttp2StatusIsReturned(
            HttpMethod.Get,
            HttpVersionPolicy.RequestVersionExact,
            Http2Status200ContentTypeAndBody,
            HttpStatusCode.OK,
            "ok",
            contentMediaType: "text/plain");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ResponseHeaderIsReadable()
    {
        await AssertHttp2StatusIsReturned(
            HttpMethod.Get,
            HttpVersionPolicy.RequestVersionExact,
            Http2Status200HeaderAndBody,
            HttpStatusCode.OK,
            "ok",
            "x-trace",
            "one");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ResponseBodyIsReturned()
    {
        await AssertHttp2StatusIsReturned(HttpMethod.Get, HttpVersionPolicy.RequestVersionExact, Http2Status200AndBody, HttpStatusCode.OK, "ok");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ServerErrorIsReturnedWithoutRetrying()
    {
        await AssertHttp2StatusIsReturned(HttpMethod.Get, HttpVersionPolicy.RequestVersionOrLower, Http2Status500, HttpStatusCode.InternalServerError);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SucceedsWithFipsApprovedOnlyPolicy()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SslApplicationProtocol> server = ServeOneHttp2StatusManagedAsync(listener, certificate, Http2Status200AndBody, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            release.TrySetResult();
            Assert.AreEqual(SslApplicationProtocol.Http2, await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }
    [TestMethod]
    [Timeout(60000)]
    public async Task Http2PostReturnsABadRequestWithoutRetrying()
    {
        await AssertHttp2StatusIsReturned(HttpMethod.Post, HttpVersionPolicy.RequestVersionOrLower, Http2Status400, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ExactReturnsABadRequestWithoutRetrying()
    {
        await AssertHttp2StatusIsReturned(HttpMethod.Get, HttpVersionPolicy.RequestVersionExact, Http2Status400, HttpStatusCode.BadRequest);
    }

    private static Task AssertHttp2StatusIsReturned(HttpMethod method, HttpVersionPolicy policy, byte[] statusFrame, HttpStatusCode status) =>
        AssertHttp2StatusIsReturned(method, policy, statusFrame, status, string.Empty);

    private static async Task AssertHttp2StatusIsReturned(
        HttpMethod method,
        HttpVersionPolicy policy,
        byte[] statusFrame,
        HttpStatusCode status,
        string expectedBody,
        string? headerName = null,
        string? headerValue = null,
        string[]? headerValues = null,
        string? contentMediaType = null,
        long? contentLength = null,
        string? trailerName = null,
        string? trailerValue = null)
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SslApplicationProtocol> server = ServeOneHttp2StatusAsync(listener, certificate, statusFrame, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(method, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = policy,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(status, response.StatusCode);
            Assert.AreEqual(expectedBody, await response.Content.ReadAsStringAsync(cancel.Token));
            if (headerName is not null)
            {
                Assert.IsTrue(response.Headers.TryGetValues(headerName, out IEnumerable<string>? values), headerName);
                if (headerValues is not null)
                {
                    CollectionAssert.AreEqual(headerValues, values!.ToArray());
                }
                else
                {
                    Assert.AreEqual(headerValue, values!.Single());
                }
            }

            if (contentMediaType is not null)
            {
                Assert.AreEqual(contentMediaType, response.Content.Headers.ContentType?.MediaType);
            }

            if (contentLength is not null)
            {
                Assert.AreEqual(contentLength, response.Content.Headers.ContentLength);
            }

            if (trailerName is not null)
            {
                Assert.IsTrue(response.TrailingHeaders.TryGetValues(trailerName, out IEnumerable<string>? trailers), trailerName);
                Assert.AreEqual(trailerValue, trailers!.Single());
            }

            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            using CancellationTokenSource secondLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            secondLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool secondArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(secondLimit.Token);
                secondArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(secondArrived);
            release.TrySetResult();
            Assert.AreEqual(SslApplicationProtocol.Http2, await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2BadRequestIsRememberedAsHttp11()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<(SslApplicationProtocol First, SslApplicationProtocol Second, SslApplicationProtocol Third, string RetryHeaders, string NextHeaders)> server =
            ServeHttp2BadRequestThenTwoHttp11Async(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/scheme";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("downgraded", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            using HttpResponseMessage secondResponse = await client.SendAsync(second, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
            Assert.AreEqual("again", await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(1, secondResponse.Version.Major);
            (SslApplicationProtocol firstProtocol, SslApplicationProtocol secondProtocol, SslApplicationProtocol thirdProtocol, string retryHeaders, string nextHeaders) =
                await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, firstProtocol);
            Assert.AreEqual(SslApplicationProtocol.Http11, secondProtocol);
            Assert.AreEqual(SslApplicationProtocol.Http11, thirdProtocol);
            Assert.IsTrue(retryHeaders.StartsWith("GET /scheme HTTP/1.1\r\n", StringComparison.Ordinal), retryHeaders);
            Assert.IsTrue(nextHeaders.StartsWith("GET /scheme HTTP/1.1\r\n", StringComparison.Ordinal), nextHeaders);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool extraArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(extraLimit.Token);
                extraArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(extraArrived);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ExactStillTriesHttp2AfterTheAuthorityIsRemembered()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(SslApplicationProtocol First, SslApplicationProtocol Second, SslApplicationProtocol Third, string RetryHeaders)> server =
            ServeHttp2BadRequestThenHttp11ThenExactHttp2Async(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/scheme";
            using HttpRequestMessage first = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            using HttpResponseMessage firstResponse = await client.SendAsync(first, cancel.Token);
            Assert.AreEqual("downgraded", await firstResponse.Content.ReadAsStringAsync(cancel.Token));
            using HttpRequestMessage second = new(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage secondResponse = await client.SendAsync(second, cancel.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, secondResponse.StatusCode);
            Assert.AreEqual(string.Empty, await secondResponse.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, secondResponse.Version.Major);
            Assert.AreSame(second, secondResponse.RequestMessage);
            release.TrySetResult();
            (SslApplicationProtocol firstProtocol, SslApplicationProtocol secondProtocol, SslApplicationProtocol thirdProtocol, string retryHeaders) =
                await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, firstProtocol);
            Assert.AreEqual(SslApplicationProtocol.Http11, secondProtocol);
            Assert.AreEqual(SslApplicationProtocol.Http2, thirdProtocol);
            Assert.IsTrue(retryHeaders.StartsWith("GET /scheme HTTP/1.1\r\n", StringComparison.Ordinal), retryHeaders);
            using CancellationTokenSource extraLimit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            extraLimit.CancelAfter(TimeSpan.FromMilliseconds(300));
            bool extraArrived = false;
            try
            {
                using TcpClient extra = await listener.AcceptTcpClientAsync(extraLimit.Token);
                extraArrived = true;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
            }

            Assert.IsFalse(extraArrived);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2TraceBadRequestIsRetriedOverHttp11()
    {
        await AssertHttp2StatusIsRetriedOverHttp11(HttpMethod.Trace, Http2Status400, "downgraded");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2OptionsBadRequestIsRetriedOverHttp11()
    {
        await AssertHttp2StatusIsRetriedOverHttp11(HttpMethod.Options, Http2Status400, "downgraded");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2HeadBadRequestIsRetriedOverHttp11()
    {
        await AssertHttp2StatusIsRetriedOverHttp11(HttpMethod.Head, Http2Status400, string.Empty);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2MisdirectedRequestIsRetriedOverHttp11()
    {
        await AssertHttp2StatusIsRetriedOverHttp11(Http2Status421);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2BadRequestIsRetriedOverHttp11()
    {
        await AssertHttp2StatusIsRetriedOverHttp11(Http2Status400);
    }

    private static Task AssertHttp2StatusIsRetriedOverHttp11(byte[] statusFrame) =>
        AssertHttp2StatusIsRetriedOverHttp11(HttpMethod.Get, statusFrame, "downgraded");

    private static async Task AssertHttp2StatusIsRetriedOverHttp11(HttpMethod method, byte[] statusFrame, string expectedBody)
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<(SslApplicationProtocol First, SslApplicationProtocol Second, string RequestHeaders, int? ErrorCode)> server =
            ServeHttp2BadRequestThenHttp11Async(listener, certificate, statusFrame, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(method, "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint!).Port.ToString(CultureInfo.InvariantCulture) + "/scheme")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            string body = await response.Content.ReadAsStringAsync(cancel.Token);
            (SslApplicationProtocol first, SslApplicationProtocol second, string headers, int? errorCode) =
                await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual(expectedBody, body);
            Assert.AreEqual(1, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            Assert.AreEqual(SslApplicationProtocol.Http2, first);
            Assert.AreEqual(SslApplicationProtocol.Http11, second);
            Assert.IsTrue(headers.StartsWith(method.Method + " /scheme HTTP/1.1\r\n", StringComparison.Ordinal), headers);
            if (errorCode is int code)
            {
                Assert.AreNotEqual(1, code);
            }
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    private static X509Certificate2 CreateTlsServerCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static async Task<(SslApplicationProtocol Protocol, byte[] SecondHeaders, byte[] SecondBody)> ServeHttp2TemporaryRedirectAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int port,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        SslApplicationProtocol protocol = await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int firstStream, _) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        await stream.WriteAsync(Http2Redirect(firstStream, port, '7'), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        (int secondStream, byte[] secondHeaders) = await ReadNextHttp2HeadersAsync(stream, ackSettings: false, cancellationToken);
        byte[] secondBody = await ReadHttp2DataUntilEndAsync(stream, cancellationToken);
        await stream.WriteAsync(Http2Followed(secondStream), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return (protocol, secondHeaders, secondBody);
    }

    private static async Task<byte[]> ReadHttp2DataUntilEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream body = new();
        for (int i = 0; i < 20; i++)
        {
            (byte type, byte flags, _, byte[] payload) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
            if (type == 0)
            {
                body.Write(payload);
            }

            if (type is 0 or 1 && (flags & 0x1) != 0)
            {
                return body.ToArray();
            }
        }

        throw new InvalidOperationException("The HTTP/2 request body did not arrive.");
    }

    private static async Task<bool> ServeHttp2RedirectWithoutFollowingAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int originId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2RedirectTo(originId, "/land", '2'), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            using CancellationTokenSource extra = new(TimeSpan.FromMilliseconds(300));
            bool followed = false;
            try
            {
                while (!followed)
                {
                    (byte type, _, _, _) = await ReadHttp2FrameWithStreamAsync(origin, extra.Token);
                    followed = type == 1;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await release.WaitAsync(cancellationToken);
            return followed;
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<string> ServeHttp2ClientCertificateAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await stream.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                EnabledSslProtocols = PlatformTls.ServerProtocols,
                ApplicationProtocols = new List<SslApplicationProtocol>
                {
                    SslApplicationProtocol.Http2,
                    SslApplicationProtocol.Http11,
                },
            },
            cancellationToken);
        string subject = stream.RemoteCertificate?.Subject ?? "none";
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int streamId, _) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        await stream.WriteAsync(Http2Text(streamId, subject), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return subject;
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2GoAwayRetriesTraceWithContentOnAnotherConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2GoAwayRejectAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false);
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/trace";
            using HttpRequestMessage request = new(HttpMethod.Trace, address)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 }),
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            release.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SendsDeflateAcceptEncodingHeaderForAutomaticDecompression()
    {
        await AssertHttp2AcceptEncodingAsync(DecompressionMethods.Deflate, "deflate");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2SendsBrotliAcceptEncodingHeaderForAutomaticDecompression()
    {
        await AssertHttp2AcceptEncodingAsync(DecompressionMethods.Brotli, "br");
    }

    private static async Task AssertHttp2AcceptEncodingAsync(DecompressionMethods decompression, string expected)
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> server = ServeHttp2CallerHeaderAsync(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.AutomaticDecompression = decompression;
            using HttpClient client = new(handler, disposeHandler: false);
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/accept-encoding")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            release.TrySetResult();
            byte[] headers = await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.AreEqual(expected, ReadHttp2HeaderValue(headers, "accept-encoding"));
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }
    private static async Task<string> ServeHttp2TargetHostAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        TaskCompletionSource<string> serverName = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await stream.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, name) =>
                {
                    serverName.TrySetResult(name ?? string.Empty);
                    return certificate;
                },
                EnabledSslProtocols = PlatformTls.ServerProtocols,
                ApplicationProtocols = new List<SslApplicationProtocol>
                {
                    SslApplicationProtocol.Http2,
                    SslApplicationProtocol.Http11,
                },
            },
            cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int streamId, _) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        await stream.WriteAsync(Http2Text(streamId, "ok"), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return await serverName.Task.WaitAsync(cancellationToken);
    }

    private static async Task ServeHttp2GoAwayAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            byte[] response = Http2Text(streamId, "ok");
            byte[] goAway = Http2GoAway(streamId);
            byte[] both = new byte[response.Length + goAway.Length];
            response.CopyTo(both, 0);
            goAway.CopyTo(both.AsSpan(response.Length));
            await origin.WriteAsync(both, cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await ServeOneHttp2OkAsync(listener, certificate, clients, streams, cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2GoAwayRejectAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, _, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            byte[] goAway = Http2GoAway(0);
            await origin.WriteAsync(goAway, cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await ServeOneHttp2OkAsync(listener, certificate, clients, streams, cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }
    private static async Task ServeHttp2TwoConnectionsAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            await ServeOneHttp2OkAsync(listener, certificate, clients, streams, cancellationToken);
            await ServeOneHttp2OkAsync(listener, certificate, clients, streams, cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeOneHttp2OkAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        List<TcpClient> clients,
        List<SslStream> streams,
        CancellationToken cancellationToken)
    {
        (SslStream origin, int streamId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
        await origin.WriteAsync(Http2Text(streamId, "ok"), cancellationToken);
        await origin.FlushAsync(cancellationToken);
    }

    private static async Task<(int FirstStream, int SecondStream)> ServeHttp2ReuseAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int firstStream, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2Text(firstStream, "ok"), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            (int secondStream, _) = await ReadNextHttp2HeadersAsync(origin, ackSettings: false, cancellationToken);
            await origin.WriteAsync(Http2Text(secondStream, "ok"), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return (firstStream, secondStream);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2TwoInFlightAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        TaskCompletionSource firstHeaders,
        TaskCompletionSource<(int FirstStream, int SecondStream)> streamsSeen,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int firstStream, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            firstHeaders.TrySetResult();
            (int secondStream, _) = await ReadNextHttp2HeadersAsync(origin, ackSettings: false, cancellationToken);
            streamsSeen.TrySetResult((firstStream, secondStream));
            await origin.WriteAsync(Http2Text(firstStream, "ok"), cancellationToken);
            await origin.WriteAsync(Http2Text(secondStream, "ok"), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            firstHeaders.TrySetResult();
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2StrictHeaderOrderAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int expectedRequests,
        TaskCompletionSource<(bool Violation, List<int> StreamIds)> headerOrder,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
            client.NoDelay = true;
            clients.Add(client);
            SslStream origin = new(client.GetStream());
            streams.Add(origin);
            await AuthenticateServerAsync(origin, certificate, cancellationToken);
            byte[] preface = new byte[24];
            await ReadExactAsync(origin, preface, cancellationToken);
            List<int> streamIds = [];
            bool violation = false;
            bool settingsSent = false;
            int lastStreamId = 0;
            while (streamIds.Count < expectedRequests)
            {
                (byte type, byte flags, int streamId, _) = await ReadHttp2FrameWithStreamAsync(origin, cancellationToken);
                if (type == 4 && (flags & 0x1) == 0 && !settingsSent)
                {
                    await origin.WriteAsync(Http2ServerSettings, cancellationToken);
                    await origin.FlushAsync(cancellationToken);
                    settingsSent = true;
                }
                else if (type == 1)
                {
                    if (streamId <= lastStreamId)
                    {
                        violation = true;
                    }

                    lastStreamId = Math.Max(lastStreamId, streamId);
                    streamIds.Add(streamId);
                }
            }

            headerOrder.TrySetResult((violation, streamIds));
            foreach (int id in streamIds)
            {
                await origin.WriteAsync(Http2Text(id, "ok"), cancellationToken);
            }

            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            headerOrder.TrySetResult((false, []));
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2OneOkAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2Text(streamId, "ok"), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2WaitForHeadersAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        TaskCompletionSource arrived,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            _ = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            arrived.TrySetResult();
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            arrived.TrySetResult();
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2OpenBodyAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2Frame(1, 0x4, streamId, [0x88]), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<string?> ServeHttp2CookieAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, byte[] headers) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            string? cookie = ReadHttp2HeaderValue(headers, "cookie");
            await origin.WriteAsync(Http2SetCookie(streamId), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return cookie;
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<string?> ServeHttp2GzipAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, byte[] headers) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            string? acceptEncoding = ReadHttp2HeaderValue(headers, "accept-encoding");
            byte[] payload;
            using (MemoryStream encoded = new())
            {
                using (GZipStream gzip = new(encoded, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gzip.Write("hello"u8);
                }

                payload = encoded.ToArray();
            }

            await origin.WriteAsync(Http2Gzip(streamId, payload), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return acceptEncoding;
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<(byte[] Headers, bool HeadersEnded, int DataFrames, int DataLength)> ServeHttp2EmptyPostAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
            client.NoDelay = true;
            clients.Add(client);
            SslStream stream = new(client.GetStream());
            streams.Add(stream);
            await AuthenticateServerAsync(stream, certificate, cancellationToken);
            byte[] preface = new byte[24];
            await ReadExactAsync(stream, preface, cancellationToken);
            bool acked = false;
            bool sawHeaders = false;
            bool headersEnded = false;
            int streamId = 0;
            byte[] headers = [];
            int dataFrames = 0;
            int dataLength = 0;
            bool streamEnded = false;
            for (int i = 0; i < 20 && !streamEnded; i++)
            {
                (byte type, byte flags, int id, byte[] payload) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
                if (!acked && type == 4)
                {
                    await stream.WriteAsync(Http2ServerSettings, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    acked = true;
                }

                if (!sawHeaders && type == 1)
                {
                    sawHeaders = true;
                    streamId = id;
                    headers = payload;
                    headersEnded = (flags & 0x1) != 0;
                    streamEnded = headersEnded;
                }
                else if (sawHeaders && type == 0)
                {
                    dataFrames++;
                    dataLength += payload.Length;
                    streamEnded = (flags & 0x1) != 0;
                }
            }

            if (!sawHeaders)
            {
                throw new InvalidOperationException("The HTTP/2 request headers did not arrive.");
            }

            await stream.WriteAsync(Http2Text(streamId, "ok"), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return (headers, headersEnded, dataFrames, dataLength);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<(byte[] Headers, byte[] Body)> ServeHttp2PostAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int originId, byte[] headers) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            byte[] posted = await ReadHttp2DataUntilEndAsync(origin, cancellationToken);
            await origin.WriteAsync(Http2Text(originId, "ok"), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return (headers, posted);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<byte[]> ServeHttp2CallerHeaderAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int originId, byte[] headers) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2Text(originId, "ok"), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return headers;
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<string> ServeHttp2QueryAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int originId, byte[] headers) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            string path = ReadHttp2HeaderValue(headers, ":path") ?? string.Empty;
            await origin.WriteAsync(Http2Text(originId, path), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return path;
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<(string First, string Second, string? Third, string Landed)> ServeHttp2RedirectLimitAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (string first, string second, string? third) = await ServeHttp2RedirectChainAsync(listener, certificate, clients, streams, expectThird: false, cancellationToken);
            (_, _, string? landedPath) = await ServeHttp2RedirectChainAsync(listener, certificate, clients, streams, expectThird: true, cancellationToken);
            await release.WaitAsync(cancellationToken);
            return (first, second, third, landedPath ?? string.Empty);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<(string First, string Second, string? Third)> ServeHttp2RedirectChainAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        List<TcpClient> clients,
        List<SslStream> streams,
        bool expectThird,
        CancellationToken cancellationToken)
    {
        (SslStream origin, int originId, byte[] firstHeaders) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
        string first = ReadHttp2HeaderValue(firstHeaders, ":path") ?? string.Empty;
        await origin.WriteAsync(Http2RedirectTo(originId, "/b", '2'), cancellationToken);
        await origin.FlushAsync(cancellationToken);
        (int secondId, byte[] secondHeaders) = await ReadNextHttp2HeadersAsync(origin, ackSettings: false, cancellationToken);
        string second = ReadHttp2HeaderValue(secondHeaders, ":path") ?? string.Empty;
        await origin.WriteAsync(Http2RedirectTo(secondId, "/c", '2'), cancellationToken);
        await origin.FlushAsync(cancellationToken);
        if (!expectThird)
        {
            using CancellationTokenSource extra = new(TimeSpan.FromMilliseconds(300));
            string? third = null;
            try
            {
                while (third is null)
                {
                    (byte type, _, _, byte[] payload) = await ReadHttp2FrameWithStreamAsync(origin, extra.Token);
                    if (type == 1)
                    {
                        third = ReadHttp2HeaderValue(payload, ":path") ?? string.Empty;
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is OperationCanceledException or IOException)
            {
            }

            return (first, second, third);
        }

        (int thirdId, byte[] thirdHeaders) = await ReadNextHttp2HeadersAsync(origin, ackSettings: false, cancellationToken);
        string landed = ReadHttp2HeaderValue(thirdHeaders, ":path") ?? string.Empty;
        await origin.WriteAsync(Http2Text(thirdId, "landed"), cancellationToken);
        await origin.FlushAsync(cancellationToken);
        return (first, second, landed);
    }

    private static async Task ServeHttp2HostRedirectAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int originId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2RedirectTo(originId, "/land", '2'), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            (int hopId, byte[] hopHeaders) = await ReadNextHttp2HeadersAsync(origin, ackSettings: false, cancellationToken);
            string authority = ReadHttp2HeaderValue(hopHeaders, ":authority") ?? "missing";
            await origin.WriteAsync(Http2Text(hopId, authority), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2CookieRedirectAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            await ServeHttp2CookieHopAsync(listener, certificate, clients, streams, cancellationToken);
            await ServeHttp2CookieHopAsync(listener, certificate, clients, streams, cancellationToken);
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ServeHttp2CookieHopAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        List<TcpClient> clients,
        List<SslStream> streams,
        CancellationToken cancellationToken)
    {
        (SslStream origin, int originId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
        await origin.WriteAsync(Http2RedirectTo(originId, "/land", '2'), cancellationToken);
        await origin.FlushAsync(cancellationToken);
        (int hopId, byte[] hopHeaders) = await ReadNextHttp2HeadersAsync(origin, ackSettings: false, cancellationToken);
        string? cookie = ReadHttp2HeaderValue(hopHeaders, "cookie");
        string body = string.IsNullOrEmpty(cookie) ? "none" : cookie;
        await origin.WriteAsync(Http2Text(hopId, body), cancellationToken);
        await origin.FlushAsync(cancellationToken);
    }

    private static async Task<(string? Dropped, string? Landed, string? Kept, string? KeptHop)> ServeHttp2AuthorizationRedirectAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int port,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int originId, byte[] originHeaders) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            string? dropped = ReadHttp2HeaderValue(originHeaders, "authorization");
            await origin.WriteAsync(Http2RedirectTo(originId, "https://localhost:" + port.ToString(CultureInfo.InvariantCulture) + "/next", '2'), cancellationToken);
            await origin.FlushAsync(cancellationToken);

            (SslStream landedStream, int landedId, byte[] landedHeaders) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            string? landed = ReadHttp2HeaderValue(landedHeaders, "authorization");
            await landedStream.WriteAsync(Http2Text(landedId, "absent"), cancellationToken);
            await landedStream.FlushAsync(cancellationToken);

            (SslStream keptStream, int keptId, byte[] keptHeaders) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            string? kept = ReadHttp2HeaderValue(keptHeaders, "authorization");
            await keptStream.WriteAsync(Http2RedirectTo(keptId, "/see", '2'), cancellationToken);
            await keptStream.FlushAsync(cancellationToken);
            (int hopId, byte[] hopHeaders) = await ReadNextHttp2HeadersAsync(keptStream, ackSettings: false, cancellationToken);
            string? keptHop = ReadHttp2HeaderValue(hopHeaders, "authorization");
            await keptStream.WriteAsync(Http2Text(hopId, "present"), cancellationToken);
            await keptStream.FlushAsync(cancellationToken);
            await release.WaitAsync(cancellationToken);
            return (dropped, landed, kept, keptHop);
        }
        finally
        {
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<(SslStream Stream, int StreamId, byte[] Headers)> AcceptHttp2Async(
        TcpListener listener,
        X509Certificate2 certificate,
        List<TcpClient> clients,
        List<SslStream> streams,
        CancellationToken cancellationToken)
    {
        TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        clients.Add(client);
        SslStream stream = new(client.GetStream());
        streams.Add(stream);
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int streamId, byte[] headers) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        return (stream, streamId, headers);
    }

    private static Task<(SslApplicationProtocol Protocol, byte[] FirstHeaders, byte[] SecondHeaders)> ServeHttp2SeeOtherAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int port,
        Task release,
        CancellationToken cancellationToken) =>
        ServeHttp2SeeOtherAsync(listener, certificate, port, release, false, cancellationToken);

    private static async Task<(SslApplicationProtocol Protocol, byte[] FirstHeaders, byte[] SecondHeaders)> ServeHttp2SeeOtherAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int port,
        Task release,
        bool emptyBody,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        SslApplicationProtocol protocol = await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int firstStream, byte[] firstHeaders) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        await stream.WriteAsync(Http2SeeOther(firstStream, port), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        (int secondStream, byte[] secondHeaders) = await ReadNextHttp2HeadersAsync(stream, ackSettings: false, cancellationToken);
        await stream.WriteAsync(emptyBody ? Http2EmptyOk(secondStream) : Http2Followed(secondStream), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return (protocol, firstHeaders, secondHeaders);
    }

    private static async Task<(int StreamId, byte[] Headers)> ReadNextHttp2HeadersAsync(
        Stream stream,
        bool ackSettings,
        CancellationToken cancellationToken)
    {
        bool acked = !ackSettings;
        for (int i = 0; i < 20; i++)
        {
            (byte type, _, int streamId, byte[] payload) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
            if (!acked && type == 4)
            {
                await stream.WriteAsync(Http2ServerSettings, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                acked = true;
            }

            if (type == 1)
            {
                return (streamId, payload);
            }
        }

        throw new InvalidOperationException("The HTTP/2 request headers did not arrive.");
    }

    private static byte[] Http2SeeOther(int streamId, int port) => Http2Redirect(streamId, port, '3');

    private static async Task<(SslApplicationProtocol Protocol, int FirstStream, int SecondStream)> ServeHttp2RedirectAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int port,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        SslApplicationProtocol protocol = await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        bool acked = false;
        int firstStream = 0;
        bool sawHeaders = false;
        for (int i = 0; i < 20 && !sawHeaders; i++)
        {
            (byte type, _, int streamId, _) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
            if (!acked && type == 4)
            {
                await stream.WriteAsync(Http2ServerSettings, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                acked = true;
            }

            if (type == 1)
            {
                firstStream = streamId;
                sawHeaders = true;
            }
        }

        if (!sawHeaders)
        {
            throw new InvalidOperationException("The HTTP/2 request headers did not arrive.");
        }

        await stream.WriteAsync(Http2Redirect(firstStream, port), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        int secondStream = 0;
        sawHeaders = false;
        for (int i = 0; i < 20 && !sawHeaders; i++)
        {
            (byte type, _, int streamId, _) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
            if (type == 1)
            {
                secondStream = streamId;
                sawHeaders = true;
            }
        }

        if (!sawHeaders)
        {
            throw new InvalidOperationException("The HTTP/2 request headers did not arrive.");
        }

        await stream.WriteAsync(Http2Followed(secondStream), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return (protocol, firstStream, secondStream);
    }

    private static byte[] Http2Redirect(int streamId, int port, char units = '2') =>
        Http2RedirectTo(streamId, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/next", units);

    private static byte[] Http2RedirectTo(int streamId, string location, char units)
    {
        byte[] url = System.Text.Encoding.ASCII.GetBytes(location);
        byte[] payload = new byte[5 + 2 + 8 + 1 + url.Length];
        payload[0] = 0x08;
        payload[1] = 0x03;
        payload[2] = (byte)'3';
        payload[3] = (byte)'0';
        payload[4] = (byte)units;
        payload[5] = 0x00;
        payload[6] = 8;
        "location"u8.CopyTo(payload.AsSpan(7));
        payload[15] = (byte)url.Length;
        url.CopyTo(payload.AsSpan(16));
        return Http2Frame(1, 0x5, streamId, payload);
    }

    private static byte[] Http2Text(int streamId, string text)
    {
        byte[] headers = Http2Frame(1, 0x4, streamId, [0x88]);
        byte[] data = Http2Frame(0, 0x1, streamId, System.Text.Encoding.ASCII.GetBytes(text));
        byte[] response = new byte[headers.Length + data.Length];
        headers.CopyTo(response, 0);
        data.CopyTo(response.AsSpan(headers.Length));
        return response;
    }

    private static byte[] Http2SetCookie(int streamId)
    {
        byte[] value = "next=two"u8.ToArray();
        byte[] headerBlock = new byte[4 + value.Length];
        headerBlock[0] = 0x88;
        headerBlock[1] = 0x0F;
        headerBlock[2] = 0x28;
        headerBlock[3] = (byte)value.Length;
        value.CopyTo(headerBlock.AsSpan(4));
        byte[] headers = Http2Frame(1, 0x4, streamId, headerBlock);
        byte[] data = Http2Frame(0, 0x1, streamId, "ok"u8.ToArray());
        byte[] response = new byte[headers.Length + data.Length];
        headers.CopyTo(response, 0);
        data.CopyTo(response.AsSpan(headers.Length));
        return response;
    }

    private static byte[] Http2GoAway(int lastStreamId)
    {
        byte[] payload = new byte[8];
        payload[0] = (byte)((lastStreamId >> 24) & 0x7F);
        payload[1] = (byte)((lastStreamId >> 16) & 0xFF);
        payload[2] = (byte)((lastStreamId >> 8) & 0xFF);
        payload[3] = (byte)(lastStreamId & 0xFF);
        return Http2Frame(7, 0, 0, payload);
    }

    private static byte[] Http2Gzip(int streamId, byte[] payload)
    {
        byte[] headerBlock =
        [
            0x88,
            0x0F, 0x10,
            0x0A, (byte)'t', (byte)'e', (byte)'x', (byte)'t', (byte)'/', (byte)'p', (byte)'l', (byte)'a', (byte)'i', (byte)'n',
            0x0F, 0x0B,
            0x04, (byte)'g', (byte)'z', (byte)'i', (byte)'p',
        ];
        byte[] headers = Http2Frame(1, 0x4, streamId, headerBlock);
        byte[] data = Http2Frame(0, 0x1, streamId, payload);
        byte[] response = new byte[headers.Length + data.Length];
        headers.CopyTo(response, 0);
        data.CopyTo(response.AsSpan(headers.Length));
        return response;
    }

    private static byte[] Http2EmptyOk(int streamId) => Http2Frame(1, 0x5, streamId, [0x88]);

    private static string ReadHttp2Method(byte[] block)
    {
        List<(string Name, string Value)> dynamic = [];
        int i = 0;
        string? method = null;
        while (i < block.Length)
        {
            byte first = block[i];
            if ((first & 0x80) != 0)
            {
                int index = ReadHpackInt(block, ref i, 7);
                (string name, string value) = LookupHpack(index, dynamic);
                if (name == ":method")
                {
                    method = value;
                }
            }
            else if ((first & 0x40) != 0)
            {
                (string name, string value) = ReadHpackLiteral(block, ref i, 6, dynamic);
                dynamic.Insert(0, (name, value));
                if (name == ":method")
                {
                    method = value;
                }
            }
            else if ((first & 0x20) != 0)
            {
                _ = ReadHpackInt(block, ref i, 5);
            }
            else
            {
                (string name, string value) = ReadHpackLiteral(block, ref i, 4, dynamic);
                if (name == ":method")
                {
                    method = value;
                }
            }
        }

        return method ?? string.Empty;
    }

    private static string? ReadHttp2HeaderValue(byte[] block, string headerName)
    {
        List<string> values = ReadHttp2HeaderValues(block, headerName);
        return values.Count == 0 ? null : values[^1];
    }

    private static List<string> ReadHttp2HeaderValues(byte[] block, string headerName)
    {
        List<(string Name, string Value)> dynamic = [];
        List<string> found = [];
        int i = 0;
        while (i < block.Length)
        {
            byte first = block[i];
            string name;
            string value;
            if ((first & 0x80) != 0)
            {
                int index = ReadHpackInt(block, ref i, 7);
                (name, value) = LookupHpack(index, dynamic);
            }
            else if ((first & 0x40) != 0)
            {
                (name, value) = ReadHpackLiteral(block, ref i, 6, dynamic);
                dynamic.Insert(0, (name, value));
            }
            else if ((first & 0x20) != 0)
            {
                _ = ReadHpackInt(block, ref i, 5);
                continue;
            }
            else
            {
                (name, value) = ReadHpackLiteral(block, ref i, 4, dynamic);
            }

            if (name.Equals(headerName, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(value);
            }
        }

        return found;
    }

    private static (string Name, string Value) ReadHpackLiteral(byte[] block, ref int i, int prefixBits, List<(string Name, string Value)> dynamic)
    {
        int index = ReadHpackInt(block, ref i, prefixBits);
        string name = index == 0 ? ReadHpackString(block, ref i) : LookupHpack(index, dynamic).Name;
        string value = ReadHpackString(block, ref i);
        return (name, value);
    }

    private static (string Name, string Value) LookupHpack(int index, List<(string Name, string Value)> dynamic)
    {
        if (index == 1)
        {
            return (":authority", string.Empty);
        }

        if (index == 2)
        {
            return (":method", "GET");
        }

        if (index == 3)
        {
            return (":method", "POST");
        }

        if (index == 4)
        {
            return (":path", "/");
        }

        if (index == 6)
        {
            return (":scheme", "http");
        }

        if (index == 7)
        {
            return (":scheme", "https");
        }

        if (index == 16)
        {
            return ("accept-encoding", string.Empty);
        }

        if (index == 23)
        {
            return ("authorization", string.Empty);
        }

        if (index == 31)
        {
            return ("content-type", string.Empty);
        }

        if (index == 32)
        {
            return ("cookie", string.Empty);
        }

        if (index >= 62 && index - 62 < dynamic.Count)
        {
            return dynamic[index - 62];
        }

        return ("#" + index.ToString(CultureInfo.InvariantCulture), string.Empty);
    }

    private static string ReadHpackString(byte[] block, ref int i)
    {
        bool huffman = (block[i] & 0x80) != 0;
        int length = ReadHpackInt(block, ref i, 7);
        if (i + length > block.Length)
        {
            throw new IOException("The HTTP/2 header string is truncated.");
        }

        string value = huffman
            ? "huffman:" + Convert.ToHexString(block.AsSpan(i, length))
            : System.Text.Encoding.ASCII.GetString(block, i, length);
        i += length;
        return value;
    }

    private static int ReadHpackInt(byte[] block, ref int i, int prefixBits)
    {
        int mask = (1 << prefixBits) - 1;
        int value = block[i] & mask;
        i++;
        if (value < mask)
        {
            return value;
        }

        int shift = 0;
        while (i < block.Length)
        {
            byte next = block[i++];
            value += (next & 0x7F) << shift;
            if ((next & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
        }

        throw new IOException("The HTTP/2 header integer is truncated.");
    }

    private static byte[] Http2Followed(int streamId)
    {
        byte[] headers = Http2Frame(1, 0x4, streamId, [0x88]);
        byte[] data = Http2Frame(0, 0x1, streamId, "followed"u8.ToArray());
        byte[] response = new byte[headers.Length + data.Length];
        headers.CopyTo(response, 0);
        data.CopyTo(response.AsSpan(headers.Length));
        return response;
    }

    private static byte[] Http2Frame(byte type, byte flags, int streamId, byte[] payload)
    {
        byte[] frame = new byte[9 + payload.Length];
        frame[0] = (byte)((payload.Length >> 16) & 0xFF);
        frame[1] = (byte)((payload.Length >> 8) & 0xFF);
        frame[2] = (byte)(payload.Length & 0xFF);
        frame[3] = type;
        frame[4] = flags;
        frame[5] = (byte)((streamId >> 24) & 0x7F);
        frame[6] = (byte)((streamId >> 16) & 0xFF);
        frame[7] = (byte)((streamId >> 8) & 0xFF);
        frame[8] = (byte)(streamId & 0xFF);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static async Task<(byte Type, byte Flags, int StreamId, byte[] Payload)> ReadHttp2FrameWithStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[9];
        await ReadExactAsync(stream, header, cancellationToken);
        int length = (header[0] << 16) | (header[1] << 8) | header[2];
        if (length is < 0 or > 16384)
        {
            throw new IOException("The HTTP/2 frame is too long.");
        }

        byte[] payload = length == 0 ? [] : new byte[length];
        if (length > 0)
        {
            await ReadExactAsync(stream, payload, cancellationToken);
        }

        int streamId = ((header[5] & 0x7F) << 24) | (header[6] << 16) | (header[7] << 8) | header[8];
        return (header[3], header[4], streamId, payload);
    }

    private static async Task<string> ServeHttp2HashAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        byte[] download,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        await stream.WriteAsync(Http2Frame(4, 0, 0, [0x00, 0x04, 0x01, 0x00, 0x00, 0x00]), cancellationToken);
        await stream.WriteAsync(Http2Frame(8, 0, 0, [0x00, 0xFF, 0x00, 0x01]), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        using IncrementalHash received = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int streamId = 0;
        bool headersSeen = false;
        bool endStream = false;
        int connectionWindow = 65535;
        int streamWindow = 65535;
        int initialWindow = 65535;
        for (int i = 0; i < 256 && !endStream; i++)
        {
            (byte type, byte flags, int id, byte[] payload) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
            if (type == 4 && (flags & 0x1) == 0)
            {
                ApplyHttp2Settings(payload, ref streamWindow, ref initialWindow);
                await stream.WriteAsync(Http2Frame(4, 0x1, 0, []), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            else if (type == 6 && (flags & 0x1) == 0)
            {
                await stream.WriteAsync(Http2Frame(6, 0x1, 0, payload), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            else if (type == 8)
            {
                ApplyHttp2WindowUpdate(payload, id, streamId, ref connectionWindow, ref streamWindow);
            }
            else if (type == 1)
            {
                headersSeen = true;
                streamId = id;
                endStream = (flags & 0x1) != 0;
            }
            else if (headersSeen && type == 0 && id == streamId)
            {
                received.AppendData(payload);
                endStream = (flags & 0x1) != 0;
            }
        }

        if (!headersSeen || !endStream)
        {
            throw new InvalidOperationException("The HTTP/2 request body did not finish.");
        }

        string hash = Convert.ToHexString(received.GetHashAndReset());
        await stream.WriteAsync(Http2Frame(1, 0x4, streamId, EncodeHttp2StatusAndHash(hash)), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        int offset = 0;
        while (offset < download.Length)
        {
            while (connectionWindow == 0 || streamWindow == 0)
            {
                (byte type, byte flags, int id, byte[] payload) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
                if (type == 8)
                {
                    ApplyHttp2WindowUpdate(payload, id, streamId, ref connectionWindow, ref streamWindow);
                }
                else if (type == 6 && (flags & 0x1) == 0)
                {
                    await stream.WriteAsync(Http2Frame(6, 0x1, 0, payload), cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
            }

            int count = Math.Min(download.Length - offset, Math.Min(16384, Math.Min(connectionWindow, streamWindow)));
            bool last = offset + count == download.Length;
            await stream.WriteAsync(Http2Frame(0, last ? (byte)1 : (byte)0, streamId, download.AsSpan(offset, count).ToArray()), cancellationToken);
            connectionWindow -= count;
            streamWindow -= count;
            offset += count;
        }

        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return hash;
    }

    private static void ApplyHttp2Settings(byte[] payload, ref int streamWindow, ref int initialWindow)
    {
        for (int i = 0; i + 6 <= payload.Length; i += 6)
        {
            int id = (payload[i] << 8) | payload[i + 1];
            if (id != 4)
            {
                continue;
            }

            int value = (payload[i + 2] << 24) | (payload[i + 3] << 16) | (payload[i + 4] << 8) | payload[i + 5];
            streamWindow += value - initialWindow;
            initialWindow = value;
        }
    }

    private static void ApplyHttp2WindowUpdate(byte[] payload, int id, int streamId, ref int connectionWindow, ref int streamWindow)
    {
        if (payload.Length < 4)
        {
            return;
        }

        int increment = ((payload[0] & 0x7F) << 24) | (payload[1] << 16) | (payload[2] << 8) | payload[3];
        if (id == 0)
        {
            connectionWindow += increment;
        }
        else if (streamId == 0 || id == streamId)
        {
            streamWindow += increment;
        }
    }

    private static byte[] EncodeHttp2StatusAndHash(string hash)
    {
        byte[] name = "x-upload-sha256"u8.ToArray();
        byte[] value = System.Text.Encoding.ASCII.GetBytes(hash);
        byte[] block = new byte[3 + name.Length + 1 + value.Length];
        block[0] = 0x88;
        block[1] = 0x40;
        block[2] = (byte)name.Length;
        name.CopyTo(block.AsSpan(3));
        block[3 + name.Length] = (byte)value.Length;
        value.CopyTo(block.AsSpan(4 + name.Length));
        return block;
    }

    private static async Task<SslApplicationProtocol> ServeHttp2EchoAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        SslApplicationProtocol protocol = await AuthenticateServerAsync(stream, certificate, cancellationToken);
        string posted = await ReadHttp2RequestBodyAsync(stream, cancellationToken);
        await stream.WriteAsync(Http2EchoResponse(posted), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return protocol;
    }

    private static async Task<SslApplicationProtocol> ServeOneHttp2StatusManagedAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        byte[] statusFrame,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using NetworkStream stream = client.GetStream();
        await using TlsStream tls = new(stream, new TlsStreamOptions { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly });
        await tls.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ApplicationProtocols = new List<SslApplicationProtocol>
                {
                    SslApplicationProtocol.Http2,
                    SslApplicationProtocol.Http11,
                },
            },
            cancellationToken);
        await ReadHttp2UntilHeadersAsync(tls, cancellationToken);
        await tls.WriteAsync(statusFrame, cancellationToken);
        await tls.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return tls.NegotiatedApplicationProtocol;
    }

    private static async Task<SslApplicationProtocol> ServeOneHttp2StatusAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        byte[] statusFrame,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        SslApplicationProtocol protocol = await AuthenticateServerAsync(stream, certificate, cancellationToken);
        await ReadHttp2UntilHeadersAsync(stream, cancellationToken);
        await stream.WriteAsync(statusFrame, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return protocol;
    }

    private static async Task<(SslApplicationProtocol First, SslApplicationProtocol Second, string RequestHeaders, int? ErrorCode)> ServeHttp2BadRequestThenHttp11Async(
        TcpListener listener,
        X509Certificate2 certificate,
        byte[] statusFrame,
        CancellationToken cancellationToken)
    {
        using TcpClient firstClient = await listener.AcceptTcpClientAsync(cancellationToken);
        firstClient.NoDelay = true;
        await using SslStream first = new(firstClient.GetStream());
        SslApplicationProtocol firstProtocol = await AuthenticateServerAsync(first, certificate, cancellationToken);
        await ReadHttp2UntilHeadersAsync(first, cancellationToken);
        await first.WriteAsync(statusFrame, cancellationToken);
        await first.FlushAsync(cancellationToken);
        Task<int?> trailing = ReadHttp2ErrorCodeAsync(first, cancellationToken);
        (SslApplicationProtocol secondProtocol, string requestHeaders) = await ServeHttp11Async(listener, certificate, cancellationToken);
        return (firstProtocol, secondProtocol, requestHeaders, await trailing);
    }

    private static async Task<(SslApplicationProtocol First, SslApplicationProtocol Second, SslApplicationProtocol Third, string RetryHeaders)> ServeHttp2BadRequestThenHttp11ThenExactHttp2Async(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient firstClient = await listener.AcceptTcpClientAsync(cancellationToken);
        firstClient.NoDelay = true;
        SslStream first = new(firstClient.GetStream());
        SslApplicationProtocol firstProtocol;
        SslApplicationProtocol secondProtocol;
        string retryHeaders;
        try
        {
            firstProtocol = await AuthenticateServerAsync(first, certificate, cancellationToken);
            await ReadHttp2UntilHeadersAsync(first, cancellationToken);
            await first.WriteAsync(Http2Status400, cancellationToken);
            await first.FlushAsync(cancellationToken);
            (secondProtocol, retryHeaders) = await ServeHttp11Async(listener, certificate, "downgraded", cancellationToken);
        }
        finally
        {
            await first.DisposeAsync();
        }

        using TcpClient thirdClient = await listener.AcceptTcpClientAsync(cancellationToken);
        thirdClient.NoDelay = true;
        await using SslStream third = new(thirdClient.GetStream());
        SslApplicationProtocol thirdProtocol = await AuthenticateServerAsync(third, certificate, cancellationToken);
        await ReadHttp2UntilHeadersAsync(third, cancellationToken);
        await third.WriteAsync(Http2Status400, cancellationToken);
        await third.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        return (firstProtocol, secondProtocol, thirdProtocol, retryHeaders);
    }

    private static async Task<(SslApplicationProtocol First, SslApplicationProtocol Second, SslApplicationProtocol Third, string RetryHeaders, string NextHeaders)> ServeHttp2BadRequestThenTwoHttp11Async(
        TcpListener listener,
        X509Certificate2 certificate,
        CancellationToken cancellationToken)
    {
        using TcpClient firstClient = await listener.AcceptTcpClientAsync(cancellationToken);
        firstClient.NoDelay = true;
        await using SslStream first = new(firstClient.GetStream());
        SslApplicationProtocol firstProtocol = await AuthenticateServerAsync(first, certificate, cancellationToken);
        await ReadHttp2UntilHeadersAsync(first, cancellationToken);
        await first.WriteAsync(Http2Status400, cancellationToken);
        await first.FlushAsync(cancellationToken);
        (SslApplicationProtocol secondProtocol, string retryHeaders) = await ServeHttp11Async(listener, certificate, "downgraded", cancellationToken);
        (SslApplicationProtocol thirdProtocol, string nextHeaders) = await ServeHttp11Async(listener, certificate, "again", cancellationToken);
        return (firstProtocol, secondProtocol, thirdProtocol, retryHeaders, nextHeaders);
    }

    private static Task<(SslApplicationProtocol Protocol, string RequestHeaders)> ServeHttp11Async(
        TcpListener listener,
        X509Certificate2 certificate,
        CancellationToken cancellationToken) =>
        ServeHttp11Async(listener, certificate, "downgraded", cancellationToken);

    private static async Task<(SslApplicationProtocol Protocol, string RequestHeaders)> ServeHttp11Async(
        TcpListener listener,
        X509Certificate2 certificate,
        string body,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        SslApplicationProtocol protocol = await AuthenticateServerAsync(stream, certificate, cancellationToken);
        string headers = await ReadHeaderTextAsync(stream, cancellationToken);
        string response = "HTTP/1.1 200 OK\r\nContent-Length: "
            + body.Length.ToString(CultureInfo.InvariantCulture)
            + "\r\nConnection: close\r\n\r\n"
            + body;
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        return (protocol, headers);
    }

    private static Task<SslApplicationProtocol> AuthenticateServerAsync(
        SslStream stream,
        X509Certificate2 certificate,
        CancellationToken cancellationToken) =>
        AuthenticateServerAsync(stream, certificate, PlatformTls.ServerProtocols, cancellationToken);

    private static async Task<SslApplicationProtocol> AuthenticateServerAsync(
        SslStream stream,
        X509Certificate2 certificate,
        SslProtocols protocols,
        CancellationToken cancellationToken)
    {
        await stream.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = protocols,
                ApplicationProtocols = new List<SslApplicationProtocol>
                {
                    SslApplicationProtocol.Http2,
                    SslApplicationProtocol.Http11,
                },
            },
            cancellationToken);
        return stream.NegotiatedApplicationProtocol;
    }

    private static async Task<SslProtocols> Http2Tls12RoundTripAsync(SslProtocols clientProtocols, TlsFingerprintProfile? profile)
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SslProtocols> server = ServeOneHttp2Tls12Async(listener, certificate, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.FingerprintProfile = profile;
            handler.SslOptions.EnabledSslProtocols = clientProtocols;
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            Assert.AreEqual(2, response.Version.Major);
            Assert.AreSame(request, response.RequestMessage);
            release.TrySetResult();
            return await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
        }
    }

    private static async Task<SslProtocols> ServeOneHttp2Tls12Async(
        TcpListener listener,
        X509Certificate2 certificate,
        Task release,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await AuthenticateServerAsync(stream, certificate, SslProtocols.Tls12, cancellationToken);
        SslProtocols negotiated = stream.SslProtocol;
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int streamId, _) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        await stream.WriteAsync(Http2Text(streamId, "ok"), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await release.WaitAsync(cancellationToken);
        await stream.ShutdownAsync().WaitAsync(cancellationToken);
        return negotiated;
    }

    private static async Task ServeHttp2EndedBodyThenCloseAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        string body,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        (int streamId, _) = await ReadNextHttp2HeadersAsync(stream, ackSettings: true, cancellationToken);
        byte[] payload = System.Text.Encoding.ASCII.GetBytes(body);
        int split = payload.Length / 2;
        byte[] headers = Http2Frame(1, 0x4, streamId, [0x88]);
        byte[] first = Http2Frame(0, 0x0, streamId, payload[..split]);
        byte[] second = Http2Frame(0, 0x1, streamId, payload[split..]);
        byte[] response = new byte[headers.Length + first.Length + second.Length];
        headers.CopyTo(response, 0);
        first.CopyTo(response.AsSpan(headers.Length));
        second.CopyTo(response.AsSpan(headers.Length + first.Length));
        await stream.WriteAsync(response, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2TimeoutCancelsASlowResponseBody()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        TaskCompletionSource headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = ServeHttp2StallBodyAsync(listener, certificate, headers, release.Task, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
            using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/slow")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            long started = Environment.TickCount64;
            Task<HttpResponseMessage> pending = client.SendAsync(request);
            await headers.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
            Assert.IsTrue(Environment.TickCount64 - started < 12000);
        }
        finally
        {
            release.TrySetResult();
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2ConcurrentRequestsShareOneConnection()
    {
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using X509Certificate2 certificate = CreateTlsServerCertificate();
        Task<int> server = ServeHttp2ManyAsync(listener, certificate, 8, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler();
            handler.MaxConnectionsPerServer = 1;
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            string address = "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello";
            Task<string>[] bodies = new Task<string>[8];
            for (int i = 0; i < bodies.Length; i++)
            {
                HttpRequestMessage request = new(HttpMethod.Get, address)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                };
                bodies[i] = ReadBodyAsync(client, request, cancel.Token);
            }

            string[] text = await Task.WhenAll(bodies);
            foreach (string body in text)
            {
                Assert.AreEqual("ok", body);
            }

            Assert.AreEqual(1, await server.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
        }
    }

    private static async Task<string> ReadBodyAsync(HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(2, response.Version.Major);
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
    }

    private static async Task ServeHttp2StallBodyAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        TaskCompletionSource headers,
        Task release,
        CancellationToken cancellationToken)
    {
        List<TcpClient> clients = [];
        List<SslStream> streams = [];
        try
        {
            (SslStream origin, int streamId, _) = await AcceptHttp2Async(listener, certificate, clients, streams, cancellationToken);
            await origin.WriteAsync(Http2Frame(1, 0x4, streamId, [0x88]), cancellationToken);
            await origin.FlushAsync(cancellationToken);
            headers.TrySetResult();
            await release.WaitAsync(cancellationToken);
        }
        finally
        {
            headers.TrySetResult();
            foreach (SslStream stream in streams)
            {
                await stream.DisposeAsync();
            }

            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<int> ServeHttp2ManyAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        int count,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        int seen = 0;
        bool acked = false;
        while (seen < count)
        {
            (byte type, _, int streamId, _) = await ReadHttp2FrameWithStreamAsync(stream, cancellationToken);
            if (!acked && type == 4)
            {
                await stream.WriteAsync(Http2ServerSettings, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                acked = true;
            }

            if (type == 1)
            {
                await stream.WriteAsync(Http2Text(streamId, "ok"), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                seen++;
            }
        }

        using CancellationTokenSource extra = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        extra.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            using TcpClient second = await listener.AcceptTcpClientAsync(extra.Token);
            return 2;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 1;
        }
    }

    private static async Task ReadHttp2UntilHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        bool acked = false;
        for (int i = 0; i < 20; i++)
        {
            (byte type, _, _) = await ReadHttp2FrameAsync(stream, cancellationToken);
            if (!acked && type == 4)
            {
                await stream.WriteAsync(Http2ServerSettings, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                acked = true;
            }

            if (type == 1)
            {
                return;
            }
        }

        throw new InvalidOperationException("The HTTP/2 request headers did not arrive.");
    }

    private static async Task<int?> ReadHttp2ErrorCodeAsync(Stream stream, CancellationToken cancellationToken)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            (byte type, _, byte[] payload) = await ReadHttp2FrameAsync(stream, limit.Token);
            if (type is not (0x3 or 0x7))
            {
                return null;
            }

            int offset = type == 0x7 ? 4 : 0;
            if (payload.Length < offset + 4)
            {
                return null;
            }

            return (payload[offset] << 24) | (payload[offset + 1] << 16) | (payload[offset + 2] << 8) | payload[offset + 3];
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<(byte Type, byte Flags, byte[] Payload)> ReadHttp2FrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[9];
        await ReadExactAsync(stream, header, cancellationToken);
        int length = (header[0] << 16) | (header[1] << 8) | header[2];
        if (length is < 0 or > 16384)
        {
            throw new IOException("The HTTP/2 frame is too long.");
        }

        byte[] payload = length == 0 ? [] : new byte[length];
        if (length > 0)
        {
            await ReadExactAsync(stream, payload, cancellationToken);
        }

        return (header[3], header[4], payload);
    }

    private static async Task<string> ReadHttp2RequestBodyAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] preface = new byte[24];
        await ReadExactAsync(stream, preface, cancellationToken);
        bool acked = false;
        bool headersSeen = false;
        bool endStream = false;
        using MemoryStream body = new();
        for (int i = 0; i < 20 && !endStream; i++)
        {
            (byte type, byte flags, byte[] payload) = await ReadHttp2FrameAsync(stream, cancellationToken);
            if (!acked && type == 4)
            {
                await stream.WriteAsync(Http2ServerSettings, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                acked = true;
            }

            if (type == 1)
            {
                headersSeen = true;
                endStream = (flags & 0x1) != 0;
            }
            else if (headersSeen && type == 0)
            {
                body.Write(payload);
                endStream = (flags & 0x1) != 0;
            }
        }

        if (!headersSeen)
        {
            throw new InvalidOperationException("The HTTP/2 request headers did not arrive.");
        }

        return System.Text.Encoding.ASCII.GetString(body.ToArray());
    }

    private static byte[] Http2EchoResponse(string body)
    {
        byte[] data = System.Text.Encoding.ASCII.GetBytes(body);
        byte[] response = new byte[19 + data.Length];
        response[2] = 1;
        response[3] = 1;
        response[4] = 0x4;
        response[8] = 1;
        response[9] = 0x88;
        response[10] = (byte)((data.Length >> 16) & 0xFF);
        response[11] = (byte)((data.Length >> 8) & 0xFF);
        response[12] = (byte)(data.Length & 0xFF);
        response[14] = 0x1;
        response[18] = 1;
        data.CopyTo(response.AsSpan(19));
        return response;
    }

    private static async Task ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer[read..], cancellationToken);
            if (count == 0)
            {
                throw new IOException("The connection closed early.");
            }

            read += count;
        }
    }

    private static async Task<string> ReadHeaderTextAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1024];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken);
            if (read == 0)
            {
                break;
            }

            length++;
            if (length >= 4
                && buffer[length - 4] == (byte)'\r'
                && buffer[length - 3] == (byte)'\n'
                && buffer[length - 2] == (byte)'\r'
                && buffer[length - 1] == (byte)'\n')
            {
                return System.Text.Encoding.ASCII.GetString(buffer, 0, length);
            }
        }

        throw new IOException("The HTTP/1.1 request headers did not arrive.");
    }

    private static readonly byte[] Http2ServerSettings = [0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 4, 1, 0, 0, 0, 0];

    private static readonly byte[] Http2Status400 = [0, 0, 1, 1, 5, 0, 0, 0, 1, 0x8C];

    private static readonly byte[] Http2Status500 = [0, 0, 1, 1, 5, 0, 0, 0, 1, 0x8E];

    private static readonly byte[] Http2Status200AndBody =
    [
        0, 0, 1, 1, 0x4, 0, 0, 0, 1, 0x88,
        0, 0, 2, 0, 0x1, 0, 0, 0, 1, (byte)'o', (byte)'k',
    ];

    private static readonly byte[] Http2Status200HeaderAndBody =
    [
        0, 0, 14, 1, 0x4, 0, 0, 0, 1,
        0x88,
        0x00, 0x07, (byte)'x', (byte)'-', (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'e',
        0x03, (byte)'o', (byte)'n', (byte)'e',
        0, 0, 2, 0, 0x1, 0, 0, 0, 1, (byte)'o', (byte)'k',
    ];

    private static readonly byte[] Http2Status200ContentTypeAndBody =
    [
        0, 0, 14, 1, 0x4, 0, 0, 0, 1,
        0x88,
        0x0F, 0x10,
        0x0A, (byte)'t', (byte)'e', (byte)'x', (byte)'t', (byte)'/', (byte)'p', (byte)'l', (byte)'a', (byte)'i', (byte)'n',
        0, 0, 2, 0, 0x1, 0, 0, 0, 1, (byte)'o', (byte)'k',
    ];

    private static readonly byte[] Http2Status200ContentLengthAndBody =
    [
        0, 0, 5, 1, 0x4, 0, 0, 0, 1,
        0x88,
        0x0F, 0x0D,
        0x01, (byte)'2',
        0, 0, 2, 0, 0x1, 0, 0, 0, 1, (byte)'o', (byte)'k',
    ];

    private static readonly byte[] Http2Status200RepeatedHeaderAndBody =
    [
        0, 0, 27, 1, 0x4, 0, 0, 0, 1,
        0x88,
        0x00, 0x07, (byte)'x', (byte)'-', (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'e',
        0x03, (byte)'o', (byte)'n', (byte)'e',
        0x00, 0x07, (byte)'x', (byte)'-', (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'e',
        0x03, (byte)'t', (byte)'w', (byte)'o',
        0, 0, 2, 0, 0x1, 0, 0, 0, 1, (byte)'o', (byte)'k',
    ];

    private static readonly byte[] Http2Status200TrailerAndBody =
    [
        0, 0, 1, 1, 0x4, 0, 0, 0, 1, 0x88,
        0, 0, 2, 0, 0, 0, 0, 0, 1, (byte)'o', (byte)'k',
        0, 0, 14, 1, 0x5, 0, 0, 0, 1,
        0x00, 0x07, (byte)'x', (byte)'-', (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'e',
        0x04, (byte)'d', (byte)'o', (byte)'n', (byte)'e',
    ];

    private static readonly byte[] Http2Status421 = [0, 0, 5, 1, 5, 0, 0, 0, 1, 0x08, 0x03, 0x34, 0x32, 0x31];

    [TestMethod]
    [Timeout(60000)]
    public async Task Http2OrLowerRetriesWhenTheServerRejectsTheScheme()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/scheme", (HttpRequest request) =>
                request.Protocol == "HTTP/2"
                    ? Results.StatusCode(StatusCodes.Status421MisdirectedRequest)
                    : Results.Text("downgraded"));
        });
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://localhost:" + server.Port.ToString() + "/scheme")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("downgraded", body);
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11IsRememberedAfterTheServerSelectsIt()
    {
        int connections = 0;
        await using LoopbackServer server = await LoopbackServer.StartAsync(
            static app => app.MapGet("/scheme", () => Results.Text("http11")),
            () => Interlocked.Increment(ref connections),
            HttpProtocols.Http1);
        using TitaniumHttpHandler handler = Handler();
        using HttpClient client = new(handler, disposeHandler: false);
        string address = "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/scheme";
        using HttpRequestMessage first = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        using HttpResponseMessage firstResponse = await client.SendAsync(first);
        Assert.AreEqual("http11", await firstResponse.Content.ReadAsStringAsync());
        using HttpRequestMessage second = new(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        using HttpResponseMessage secondResponse = await client.SendAsync(second);
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.AreEqual("http11", await secondResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(2, connections);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3OrLowerFallsBackWhenTheHandshakeFails()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync(static app =>
        {
            app.MapGet("/down", () => Results.Text("http11"));
        });
        using TitaniumHttpHandler handler = Handler();
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(400);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(HttpMethod.Get, "https://127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture) + "/down")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        DateTime started = DateTime.UtcNow;
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("http11", body);
        Assert.AreNotEqual(3, response.Version.Major);
        Assert.AreSame(request, response.RequestMessage);
        Assert.AreEqual("https", response.RequestMessage!.RequestUri!.Scheme);
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    private static HttpRequestMessage Request(string address) => new(HttpMethod.Get, address)
    {
        Version = HttpVersion.Version30,
        VersionPolicy = HttpVersionPolicy.RequestVersionExact,
    };

    private static byte[] Pattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 17) + 3);
        }

        return data;
    }

    private static TitaniumHttpHandler Handler()
    {
        TitaniumHttpHandler handler = new()
        {
            AllowManagedStackUnderFips = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        return handler;
    }

    private static X509Certificate2 CreateHttp3Certificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static async Task SendQpackSettingsAsync(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        Http3Settings settings = new();
        settings.SetQpackMaxTableCapacity(4096);
        settings.SetQpackBlockedStreams(16);
        ManagedQuicStream control = await server.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);
        byte[] type = new byte[8];
        int typeLength = Http3VarInt.Write(type, Http3StreamType.Control);
        await control.WriteAsync(type.AsMemory(0, typeLength), cancellationToken);
        await WriteFrameAsync(control, Http3FrameType.Settings, settings.Serialize(), cancellationToken);
    }

    private static async Task ReadClientEncoderAsync(ManagedQuicConnection server, QpackContext table, CancellationToken cancellationToken)
    {
        try
        {
            for (int i = 0; i < 3; i++)
            {
                ManagedQuicStream stream = await server.AcceptInboundUnidirectionalStreamAsync(cancellationToken);
                ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken);
                if (type == Http3StreamType.QpackEncoder)
                {
                    await QpackEncoderStreamReader.ProcessAsync(stream, table, cancellationToken);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (QuicException)
        {
        }
    }

    private static async Task<List<(string Name, string Value)>> DecodeWhenInsertedAsync(
        byte[] headers,
        QpackContext table,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < 50; i++)
        {
            try
            {
                List<(string Name, string Value)> fields = QpackDecoder.Decode(headers, table, cancellationToken);
                if (fields.Exists(static field => field.Name == "x-row"))
                {
                    return fields;
                }
            }
            catch (Http3ConnectionException)
            {
            }

            await Task.Delay(20, cancellationToken);
        }

        return QpackDecoder.Decode(headers, table, cancellationToken);
    }

    private static async Task ReplyOnceAsync(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        ManagedQuicStream request = await server.AcceptInboundStreamAsync(cancellationToken);
        await ReplyOnStreamAsync(request, cancellationToken);
    }

    private static async Task ReplyOnStreamAsync(ManagedQuicStream request, CancellationToken cancellationToken)
    {
        byte[] block = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(request, Http3FrameType.Headers, block, cancellationToken);
        await WriteFrameAsync(request, Http3FrameType.Data, "ok"u8.ToArray(), cancellationToken);
        await request.CompleteWritesAsync(cancellationToken);
    }

    private static async Task<(string Headers, string Body)> ReadHttpRequestWithBodyAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[1024];
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int count = await stream.ReadAsync(chunk, cancellationToken);
            if (count == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, count);
            headerEnd = buffer.GetBuffer().AsSpan(0, (int)buffer.Length).IndexOf("\r\n\r\n"u8);
        }

        if (headerEnd < 0)
        {
            return (System.Text.Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), string.Empty);
        }

        string headers = System.Text.Encoding.ASCII.GetString(buffer.GetBuffer(), 0, headerEnd);
        int length = 0;
        foreach (string line in headers.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan(15).Trim(), out int parsed))
            {
                length = parsed;
            }
        }

        int have = (int)buffer.Length - (headerEnd + 4);
        while (have < length)
        {
            int count = await stream.ReadAsync(chunk, cancellationToken);
            if (count == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, count);
            have += count;
        }

        string posted = System.Text.Encoding.ASCII.GetString(buffer.GetBuffer(), headerEnd + 4, Math.Min(length, have));
        return (headers, posted);
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[1024];
        while (true)
        {
            int count = await stream.ReadAsync(chunk, cancellationToken);
            if (count == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, count);
            if (buffer.GetBuffer().AsSpan(0, (int)buffer.Length).IndexOf("\r\n\r\n"u8) >= 0)
            {
                break;
            }
        }

        return System.Text.Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static async Task<(string Connect, string Request)> AcceptConnectThenHttpsAsync(
        TcpListener proxy,
        X509Certificate2 certificate,
        CancellationToken cancellationToken)
    {
        using TcpClient client = await proxy.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using NetworkStream network = client.GetStream();
        string connect = await ReadHttpHeadersAsync(network, cancellationToken);
        await network.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), cancellationToken);
        await using SslStream stream = new(network, leaveInnerStreamOpen: true);
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        string request = await ReadHttpHeadersAsync(stream, cancellationToken);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), cancellationToken);
        return (connect, request);
    }

    private static Task<string> ReadHttps11RequestAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        CancellationToken cancellationToken) =>
        ReadHttps11RequestCoreAsync(listener, certificate, "OK", cancellationToken: cancellationToken);

    private static async Task<string> ReadHttps11RequestCoreAsync(
        TcpListener listener,
        X509Certificate2 certificate,
        string reasonPhrase,
        string extraHeaders = "",
        string? rawResponse = null,
        bool closeNotify = false,
        CancellationToken cancellationToken = default)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        client.NoDelay = true;
        await using SslStream stream = new(client.GetStream());
        await AuthenticateServerAsync(stream, certificate, cancellationToken);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[1024];
        while (true)
        {
            int count = await stream.ReadAsync(chunk, cancellationToken);
            if (count == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, count);
            string text = System.Text.Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0)
            {
                continue;
            }

            string headers = text[..split];
            string rest = text[(split + 4)..];
            bool complete = headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)
                ? rest.Contains("\r\n0\r\n\r\n", StringComparison.Ordinal) || rest.EndsWith("0\r\n\r\n", StringComparison.Ordinal)
                : RestCoversContentLength(headers, rest);
            if (!complete)
            {
                continue;
            }

            await stream.WriteAsync(
                System.Text.Encoding.ASCII.GetBytes(rawResponse ?? "HTTP/1.1 200 " + reasonPhrase + "\r\n" + extraHeaders + "Content-Length: 2\r\nConnection: close\r\n\r\nok"),
                cancellationToken);
            if (closeNotify)
            {
                await stream.ShutdownAsync().WaitAsync(cancellationToken);
            }

            return text;
        }

        return System.Text.Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static bool RestCoversContentLength(string headers, string rest)
    {
        foreach (string line in headers.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int length))
            {
                return rest.Length >= length;
            }
        }

        return true;
    }

    private static async Task<ManagedQuicListener> ListenHttp3Async(X509Certificate2 certificate, IPAddress? address = null) =>
        await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(address ?? IPAddress.Loopback, 0),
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

    private static async Task<(string Path, string Authorization)> ReadPathAndAuthorizationAsync(
        ManagedQuicStream request,
        CancellationToken cancellationToken)
    {
        byte[]? headers = await ReadFrameAsync(request, cancellationToken);
        Assert.IsNotNull(headers);
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }

        string path = string.Empty;
        string authorization = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":path")
            {
                path = value;
            }
            else if (string.Equals(name, "authorization", StringComparison.OrdinalIgnoreCase))
            {
                authorization = value;
            }
        }

        return (path, authorization);
    }

    private static async Task<string> ReadRedirectAuthorityAsync(
        ManagedQuicConnection server,
        string expected,
        CancellationToken cancellationToken)
    {
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancellationToken);
        (string path, string authority) = await ReadPathAndAuthorityAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        Assert.AreEqual(expected, authority);
        await WriteRedirectAsync(hop, "302", "/land", cancellationToken);
        hop = await server.AcceptInboundStreamAsync(cancellationToken);
        (path, authority) = await ReadPathAndAuthorityAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        Assert.AreEqual(expected, authority);
        await ReplyTextAsync(hop, authority, cancellationToken);
        return authority;
    }

    private static async Task<(string Path, string Authority)> ReadPathAndAuthorityAsync(
        ManagedQuicStream request,
        CancellationToken cancellationToken)
    {
        byte[]? headers = await ReadFrameAsync(request, cancellationToken);
        Assert.IsNotNull(headers);
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }

        string path = string.Empty;
        string authority = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":path")
            {
                path = value;
            }
            else if (name == ":authority")
            {
                authority = value;
            }

            Assert.AreNotEqual("evil.example", value, name);
            Assert.AreNotEqual("host", name, value);
        }

        return (path, authority);
    }

    private static async Task<string> ReadRedirectCookieAsync(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancellationToken);
        (string path, string cookie) = await ReadPathAndCookieAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/from", StringComparison.Ordinal));
        Assert.AreEqual("sid=manual", cookie);
        await WriteRedirectAsync(hop, "302", "/land", cancellationToken);
        hop = await server.AcceptInboundStreamAsync(cancellationToken);
        (path, cookie) = await ReadPathAndCookieAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/land", StringComparison.Ordinal));
        await ReplyTextAsync(hop, cookie.Length == 0 ? "none" : cookie, cancellationToken);
        return cookie;
    }

    private static async Task<(string Path, string Cookie)> ReadPathAndCookieAsync(
        ManagedQuicStream request,
        CancellationToken cancellationToken)
    {
        byte[]? headers = await ReadFrameAsync(request, cancellationToken);
        Assert.IsNotNull(headers);
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }

        string path = string.Empty;
        string cookie = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":path")
            {
                path = value;
            }
            else if (string.Equals(name, "cookie", StringComparison.OrdinalIgnoreCase))
            {
                cookie = value;
            }
        }

        return (path, cookie);
    }

    private static async Task ServeRedirectChainAsync(ManagedQuicConnection server, bool finish, CancellationToken cancellationToken)
    {
        ManagedQuicStream hop = await server.AcceptInboundStreamAsync(cancellationToken);
        string path = await ReadRequestPathAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/a", StringComparison.Ordinal));
        await WriteRedirectAsync(hop, "302", "/b", cancellationToken);
        hop = await server.AcceptInboundStreamAsync(cancellationToken);
        path = await ReadRequestPathAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/b", StringComparison.Ordinal));
        await WriteRedirectAsync(hop, "302", "/c", cancellationToken);
        if (!finish)
        {
            return;
        }

        hop = await server.AcceptInboundStreamAsync(cancellationToken);
        path = await ReadRequestPathAsync(hop, cancellationToken);
        Assert.IsTrue(path.EndsWith("/c", StringComparison.Ordinal));
        await ReplyTextAsync(hop, "landed", cancellationToken);
    }

    private static async Task<(string Method, string Path, string Body)> ReadPostedRequestAsync(
        ManagedQuicStream request,
        CancellationToken cancellationToken)
    {
        byte[]? headers = await ReadFrameAsync(request, cancellationToken);
        Assert.IsNotNull(headers);
        using var body = new MemoryStream();
        while (await ReadFrameAsync(request, cancellationToken) is byte[] frame)
        {
            body.Write(frame);
        }

        string method = string.Empty;
        string path = string.Empty;
        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":method")
            {
                method = value;
            }
            else if (name == ":path")
            {
                path = value;
            }
        }

        return (method, path, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private static async Task WriteRedirectAsync(
        ManagedQuicStream stream,
        string status,
        string location,
        CancellationToken cancellationToken)
    {
        byte[] headers = QpackEncoder.Encode([(":status", status), ("location", location)]);
        await WriteFrameAsync(stream, Http3FrameType.Headers, headers, cancellationToken);
        await stream.CompleteWritesAsync(cancellationToken);
    }

    private static async Task ReplySawAsync(ManagedQuicStream stream, string saw, CancellationToken cancellationToken)
    {
        byte[] headers = QpackEncoder.Encode([(":status", "200"), ("x-saw", saw)]);
        await WriteFrameAsync(stream, Http3FrameType.Headers, headers, cancellationToken);
        await stream.CompleteWritesAsync(cancellationToken);
    }

    private static async Task ReplyTextAsync(ManagedQuicStream stream, string text, CancellationToken cancellationToken)
    {
        byte[] headers = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(stream, Http3FrameType.Headers, headers, cancellationToken);
        await WriteFrameAsync(stream, Http3FrameType.Data, System.Text.Encoding.UTF8.GetBytes(text), cancellationToken);
        await stream.CompleteWritesAsync(cancellationToken);
    }

    private static async Task<string> ReadRequestPathAsync(ManagedQuicStream request, CancellationToken cancellationToken)
    {
        byte[]? headers = await ReadFrameAsync(request, cancellationToken);
        Assert.IsNotNull(headers);
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }

        foreach ((string name, string value) in QpackDecoder.Decode(headers))
        {
            if (name == ":path")
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static async Task ReplyAsync(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        ManagedQuicStream request = await server.AcceptInboundStreamAsync(cancellationToken);
        await ReplyOnAcceptedAsync(request, cancellationToken);
    }

    private static async Task ReplyOnAcceptedAsync(ManagedQuicStream request, CancellationToken cancellationToken)
    {
        await ReadRequestAsync(request, cancellationToken);
        await WriteReplyAsync(request, cancellationToken);
    }

    private static async Task ReadRequestAsync(ManagedQuicStream request, CancellationToken cancellationToken)
    {
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }
    }

    private static async Task WriteReplyAsync(ManagedQuicStream request, CancellationToken cancellationToken)
    {
        byte[] block = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(request, Http3FrameType.Headers, block, cancellationToken);
        await WriteFrameAsync(request, Http3FrameType.Data, "ok"u8.ToArray(), cancellationToken);
        await request.CompleteWritesAsync(cancellationToken);
    }

    private static async Task<ManagedQuicStream> HeadersAsync(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        ManagedQuicStream request = await server.AcceptInboundStreamAsync(cancellationToken);
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }

        byte[] block = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(request, Http3FrameType.Headers, block, cancellationToken);
        return request;
    }

    private static async Task SendGoAwayAsync(ManagedQuicConnection server, ulong streamId, CancellationToken cancellationToken)
    {
        ManagedQuicStream control = await server.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);
        byte[] type = new byte[8];
        int typeLength = Http3VarInt.Write(type, Http3StreamType.Control);
        await control.WriteAsync(type.AsMemory(0, typeLength), cancellationToken);
        byte[] id = new byte[8];
        int idLength = Http3VarInt.Write(id, streamId);
        byte[] payload = new byte[idLength];
        id.AsSpan(0, idLength).CopyTo(payload);
        await WriteFrameAsync(control, Http3FrameType.GoAway, payload, cancellationToken);
    }

    private static async Task SendEncoderInsertAsync(ManagedQuicConnection server, string name, string value, CancellationToken cancellationToken)
    {
        ManagedQuicStream encoder = await server.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);
        byte[] type = new byte[8];
        int typeLength = Http3VarInt.Write(type, Http3StreamType.QpackEncoder);
        await encoder.WriteAsync(type.AsMemory(0, typeLength), cancellationToken);
        byte[] nameBytes = System.Text.Encoding.Latin1.GetBytes(name);
        byte[] valueBytes = System.Text.Encoding.Latin1.GetBytes(value);
        byte[] instruction = new byte[1 + 1 + nameBytes.Length + 1 + valueBytes.Length];
        instruction[0] = 0x20;
        instruction[1] = (byte)nameBytes.Length;
        nameBytes.CopyTo(instruction.AsSpan(2));
        instruction[2 + nameBytes.Length] = (byte)valueBytes.Length;
        valueBytes.CopyTo(instruction.AsSpan(3 + nameBytes.Length));
        await encoder.WriteAsync(instruction, cancellationToken);
    }

    private static async Task ReplyWithBlockAsync(ManagedQuicConnection server, byte[] block, CancellationToken cancellationToken)
    {
        ManagedQuicStream request = await server.AcceptInboundStreamAsync(cancellationToken);
        while (await ReadFrameAsync(request, cancellationToken) is not null)
        {
        }

        await WriteFrameAsync(request, Http3FrameType.Headers, block, cancellationToken);
        await WriteFrameAsync(request, Http3FrameType.Data, "ok"u8.ToArray(), cancellationToken);
        await request.CompleteWritesAsync(cancellationToken);
    }

    private static async Task WriteDownloadAsync(ManagedQuicStream stream, byte[] download, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < download.Length)
        {
            int count = Math.Min(16 * 1024, download.Length - offset);
            byte[] slice = new byte[count];
            download.AsSpan(offset, count).CopyTo(slice);
            await WriteFrameAsync(stream, Http3FrameType.Data, slice, cancellationToken);
            offset += count;
        }

        await stream.CompleteWritesAsync(cancellationToken);
    }

    private static async Task<(ulong Type, byte[] Payload)?> ReadTypedFrameAsync(Stream stream, CancellationToken cancellationToken)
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

        return (type.Value, payload);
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

    private sealed class ObservedContent : HttpContent
    {
        private readonly byte[] _bytes;

        public ObservedContent(byte[] bytes) => _bytes = bytes;

        public bool SawBufferStream { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => WriteAsync(stream);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => WriteAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        private static bool IsBufferStream(Stream stream) =>
            stream is MemoryStream
            || stream.GetType().Name is "LimitArrayPoolWriteStream" or "LimitMemoryStream";

        private async Task WriteAsync(Stream stream)
        {
            if (IsBufferStream(stream))
            {
                SawBufferStream = true;
            }

            await stream.WriteAsync(_bytes.AsMemory(), CancellationToken.None);
        }
    }

    private sealed class UnseekableReadStream : Stream
    {
        private readonly byte[] _bytes;
        private int _offset;

        public UnseekableReadStream(byte[] bytes) => _bytes = bytes;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, _bytes.Length - _offset);
            _bytes.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly X509Certificate2 _certificate;

        private LoopbackServer(WebApplication app, X509Certificate2 certificate, int port)
        {
            _app = app;
            _certificate = certificate;
            Port = port;
        }

        public int Port { get; }

        public static Task<LoopbackServer> StartAsync(Action<WebApplication> map) =>
            StartAsync(map, null, HttpProtocols.Http1AndHttp2);

        public static Task<LoopbackServer> StartAsync(Action<WebApplication> map, Action? onConnection) =>
            StartAsync(map, onConnection, HttpProtocols.Http1AndHttp2);

        public static Task<LoopbackServer> StartAsync(Action<WebApplication> map, Action? onConnection, HttpProtocols protocols) =>
            StartAsync(map, onConnection, protocols, requestClientCertificate: false);

        public static async Task<LoopbackServer> StartAsync(
            Action<WebApplication> map,
            Action? onConnection,
            HttpProtocols protocols,
            bool requestClientCertificate,
            TaskCompletionSource<string>? observedServerName = null,
            SslProtocols tlsProtocols = SslProtocols.None)
        {
            X509Certificate2 certificate = CreateCertificate();
            try
            {
                WebApplicationBuilder builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Listen(IPAddress.Loopback, 0, listen =>
                    {
                        if (onConnection is not null)
                        {
                            listen.Use(next => connection =>
                            {
                                onConnection();
                                return next(connection);
                            });
                        }

                        listen.Protocols = protocols;
                        if (requestClientCertificate)
                        {
                            listen.UseHttps(adapter =>
                            {
                                adapter.ServerCertificate = certificate;
                                adapter.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.RequireCertificate;
                                adapter.ClientCertificateValidation = static (_, _, _) => true;
                            });
                        }
                        else if (observedServerName is not null)
                        {
                            listen.UseHttps(new Microsoft.AspNetCore.Server.Kestrel.Https.TlsHandshakeCallbackOptions
                            {
                                OnConnection = context =>
                                {
                                    observedServerName.TrySetResult(context.ClientHelloInfo.ServerName);
                                    List<SslApplicationProtocol> applicationProtocols = new();
                                    if ((protocols & HttpProtocols.Http2) != 0)
                                    {
                                        applicationProtocols.Add(SslApplicationProtocol.Http2);
                                    }

                                    if ((protocols & HttpProtocols.Http1) != 0)
                                    {
                                        applicationProtocols.Add(SslApplicationProtocol.Http11);
                                    }

                                    SslServerAuthenticationOptions serverOptions = new()
                                    {
                                        ServerCertificate = certificate,
                                        ApplicationProtocols = applicationProtocols,
                                    };
                                    if (tlsProtocols != SslProtocols.None)
                                    {
                                        serverOptions.EnabledSslProtocols = tlsProtocols;
                                    }

                                    return new ValueTask<SslServerAuthenticationOptions>(serverOptions);
                                },
                            });
                        }
                        else if (tlsProtocols == SslProtocols.None)
                        {
                            listen.UseHttps(certificate);
                        }
                        else
                        {
                            listen.UseHttps(certificate, https =>
                            {
                                https.SslProtocols = tlsProtocols;
                            });
                        }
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

                return new LoopbackServer(app, certificate, new Uri(address).Port);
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

        private static X509Certificate2 CreateCertificate()
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
            using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(
                created.Export(X509ContentType.Pfx),
                null,
                X509KeyStorageFlags.Exportable);
        }
    }
}
