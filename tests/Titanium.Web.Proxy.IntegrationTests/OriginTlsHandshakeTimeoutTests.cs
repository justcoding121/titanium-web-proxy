#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.WebTransport;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
[DoNotParallelize]
public class OriginTlsHandshakeTimeoutTests
{
    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task NormalRequest_SilentOrigin_TimesOutWithinBudget_AndClosesSocket(bool managedTls)
    {
        using var origin = new SilentTlsOrigin();
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 1);
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(8);

        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/");
        elapsed.Stop();

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5),
            $"normal request took {elapsed.Elapsed} against a 1s connect budget");
        Assert.IsTrue(await origin.WaitForAnyClosedAsync(TimeSpan.FromSeconds(3)),
            "the origin socket must be closed when the TLS handshake budget expires");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task Prefetch_SilentOrigin_TimesOutWithinBudget_AndClosesSocket(bool managedTls)
    {
        using var origin = new SilentTlsOrigin();
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: true, connectTimeoutSeconds: 1);
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(8);

        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/prefetch");
        elapsed.Stop();

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5),
            $"prefetch request took {elapsed.Elapsed} against a 1s connect budget");
        Assert.IsTrue(await origin.WaitForAnyClosedAsync(TimeSpan.FromSeconds(3)),
            "the prefetched origin socket must be closed when the TLS handshake budget expires");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task Http2Probe_SilentOrigin_TimesOutWithinBudget_AndClosesSocket(bool managedTls)
    {
        using var origin = new SilentTlsOrigin();
        var logs = new LevelCapturingLoggerFactory();
        using var proxy = new OwnedProxy(managedTls, enableHttp2: true, enablePrefetch: false, connectTimeoutSeconds: 1,
            configure: p =>
            {
                p.Logging.LoggerFactory = logs;
                p.ApplyLoggingConfiguration();
            });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n");
        var elapsed = Stopwatch.StartNew();
        await stream.WriteAsync(request);
        var headers = await ReadHeadersAsync(stream, TimeSpan.FromSeconds(5));
        Assert.IsTrue(headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), headers);

        Assert.IsTrue(await origin.WaitForAcceptedAsync(1, TimeSpan.FromSeconds(3)),
            "the HTTP/2 capability probe must connect to the origin");
        Assert.IsTrue(await origin.WaitForAnyClosedAsync(TimeSpan.FromSeconds(4)),
            "the HTTP/2 probe handshake did not stop within the connect budget");
        elapsed.Stop();

        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5),
            $"the HTTP/2 probe took {elapsed.Elapsed} against a 1s connect budget");
        var timeoutDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < timeoutDeadline)
        {
            var entries = string.Join(Environment.NewLine, logs.Entries);
            if (entries.Contains("Timed out connecting to 127.0.0.1", StringComparison.Ordinal)) return;
            await Task.Delay(50);
        }

        Assert.Fail("the HTTP/2 probe did not record a connect timeout failure:" + Environment.NewLine +
                    string.Join(Environment.NewLine, logs.Entries));
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task OriginAnswersJustWithinBudget_Succeeds(bool managedTls)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.FromMilliseconds(1200));
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 2);
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/slow");
        var body = await response.Content.ReadAsStringAsync();
        elapsed.Stop();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body + " | origin error: " + origin.LastError);
        Assert.AreEqual("ok", body);
        Assert.IsTrue(elapsed.Elapsed >= TimeSpan.FromMilliseconds(1000),
            $"origin delay was not honored: {elapsed.Elapsed}");
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(8),
            $"origin answering within budget took {elapsed.Elapsed}");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task SlowServerCertificateValidationCallback_IsNotCutOffByHandshakeBudget(bool managedTls)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.Zero);
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 1,
            registerTestValidation: false,
            configure: p => p.ServerCertificateValidationCallback += async (_, args) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
                args.IsValid = TestCertificateAuthority.Validate(args.Certificate,
                    args.SslPolicyErrors & ~SslPolicyErrors.RemoteCertificateNameMismatch);
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/callback");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body + " | origin error: " + origin.LastError);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task Prefetch_EndsWhenClientGoesAway(bool managedTls)
    {
        using var origin = new SilentTlsOrigin();
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: true, connectTimeoutSeconds: 5);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"));
        var headers = await ReadHeadersAsync(stream, TimeSpan.FromSeconds(5));
        Assert.IsTrue(headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), headers);

        var tlsClient = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
        var authTask = tlsClient.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1"
        });
        Assert.IsTrue(await origin.WaitForAcceptedAsync(1, TimeSpan.FromSeconds(5)),
            "the prefetch must reach the origin before the client aborts");

        var elapsed = Stopwatch.StartNew();
        tlsClient.Dispose();
        client.Dispose();
        _ = authTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        Assert.IsTrue(await origin.WaitForAnyClosedAsync(TimeSpan.FromSeconds(3)),
            "the prefetch handshake must end when the client goes away");
        elapsed.Stop();
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(4), $"{elapsed.Elapsed}");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task HttpsUpstreamProxyTls_SilentProxy_TimesOutWithinBudget_AndClosesSocket(bool managedTls)
    {
        using var upstream = new SilentTlsOrigin();
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 1,
            configure: p => p.UpStreamHttpsProxy = new ExternalProxy("127.0.0.1", upstream.Port)
            {
                ProxyType = ExternalProxyType.Https
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(8);

        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync("https://example.invalid/");
        elapsed.Stop();

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"{elapsed.Elapsed}");
        Assert.IsTrue(await upstream.WaitForAnyClosedAsync(TimeSpan.FromSeconds(3)),
            "the upstream proxy TLS socket must be closed when the handshake budget expires");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task HttpUpstreamProxyConnect_SilentProxy_TimesOutWithinBudget_AndClosesSocket(bool managedTls)
    {
        using var upstream = new SilentTlsOrigin();
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 1,
            configure: p => p.UpStreamHttpsProxy = new ExternalProxy("127.0.0.1", upstream.Port)
            {
                ProxyType = ExternalProxyType.Http
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(8);

        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync("https://example.invalid/");
        elapsed.Stop();

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"{elapsed.Elapsed}");
        Assert.IsTrue(await upstream.WaitForAnyClosedAsync(TimeSpan.FromSeconds(3)),
            "the upstream proxy CONNECT socket must be closed when the answer budget expires");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task HttpsUpstreamProxyConnect_OriginTlsCompletesThroughTunnel(bool managedTls)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.Zero);
        using var upstream = new FakeTlsUpstreamProxy(origin.Port);
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 2,
            configure: p => p.UpStreamHttpsProxy = new ExternalProxy("127.0.0.1", upstream.Port)
            {
                ProxyType = ExternalProxyType.Https
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/tunnelled");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(true, DisplayName = "ManagedTls")]
    [DataRow(false, DisplayName = "PlatformTls")]
    public async Task WebTransportOriginTls_SilentOrigin_TimesOutWithinBudget_AndClosesSocket(bool managedTls)
    {
        using var origin = new SilentTlsOrigin();
        var elapsed = Stopwatch.StartNew();
        var exception = await Assert.ThrowsExceptionAsync<ProxyTimeoutException>(() =>
            WebTransportOrigin.OpenHttp11Async("127.0.0.1", origin.Port, true, "/",
                CancellationToken.None, managedTls, tlsOptions: null, connectTimeout: TimeSpan.FromSeconds(1)));
        elapsed.Stop();

        Assert.AreEqual(ProxyTimeoutKind.Connect, exception.Kind);
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"{elapsed.Elapsed}");
        Assert.IsTrue(await origin.WaitForAnyClosedAsync(TimeSpan.FromSeconds(3)),
            "the WebTransport origin socket must be closed when the handshake budget expires");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(0L, true, DisplayName = "Managed Unlimited")]
    [DataRow(0L, false, DisplayName = "Platform Unlimited")]
    [DataRow(10000L, true, DisplayName = "Managed Longer")]
    [DataRow(10000L, false, DisplayName = "Platform Longer")]
    public async Task Prefetch_TimesOutUnderServerDefault_RequestLongerOrUnlimitedLimitRetriesAndSucceeds(
        long milliseconds, bool managedTls)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.FromMilliseconds(1500));
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: true, connectTimeoutSeconds: 1,
            configure: p => p.BeforeRequest += (_, e) =>
            {
                e.ConnectTimeout = TimeSpan.FromMilliseconds(milliseconds);
                return Task.CompletedTask;
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(12);

        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/longer");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body + " | origin error: " + origin.LastError);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(1000L, DisplayName = "Same")]
    [DataRow(500L, DisplayName = "Shorter")]
    public async Task Prefetch_TimesOutUnderServerDefault_RequestSameOrShorterLimitFailsWithoutSecondAttempt(
        long milliseconds)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.FromMilliseconds(1500));
        using var proxy = new OwnedProxy(false, enableHttp2: false, enablePrefetch: true, connectTimeoutSeconds: 1,
            configure: p => p.BeforeRequest += (_, e) =>
            {
                e.ConnectTimeout = TimeSpan.FromMilliseconds(milliseconds);
                return Task.CompletedTask;
            });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"));
        var headers = await ReadHeadersAsync(stream, TimeSpan.FromSeconds(5));
        Assert.IsTrue(headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), headers);

        var tlsClient = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await tlsClient.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1"
        });
        Assert.IsTrue(await WaitForConditionAsync(() => origin.Accepted >= 1, TimeSpan.FromSeconds(3)),
            "the prefetch must reach the origin before the request");
        await tlsClient.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /same-or-shorter HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\nConnection: close\r\n\r\n"));
        var responseHeaders = await ReadHeadersAsync(tlsClient, TimeSpan.FromSeconds(8));

        Assert.IsTrue(responseHeaders.StartsWith("HTTP/1.1 504", StringComparison.Ordinal), responseHeaders);
        Assert.AreEqual(1, origin.Accepted, "no second origin connection should be opened");
    }

    [TestMethod]
    [Timeout(10_000)]
    [DataRow(0L, DisplayName = "Zero")]
    [DataRow(-1L, DisplayName = "Minus1ms")]
    [DataRow(-5000L, DisplayName = "Minus5s")]
    [DataRow(60L * 24 * 60 * 60 * 1000, DisplayName = "60d")]
    public async Task WebTransportOrigin_NonPositiveOrLongConnectTimeout_DoesNotOverflowOrCancelImmediately(
        long milliseconds)
    {
        using var origin = new PlainHttpOrigin();
        var opened = await WebTransportOrigin.OpenHttp11Async("127.0.0.1", origin.Port, false, "/",
            CancellationToken.None, connectTimeout: TimeSpan.FromMilliseconds(milliseconds));

        Assert.IsNull(opened, "a non-101 answer must return null rather than throwing or cancelling immediately");
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(0L, DisplayName = "Zero")]
    [DataRow(-1L, DisplayName = "Minus1ms")]
    [DataRow(-5000L, DisplayName = "Minus5s")]
    [DataRow(60L * 24 * 60 * 60 * 1000, DisplayName = "60d")]
    public async Task SessionConnectTimeout_NonPositiveOrLong_TcpConnectSucceeds(long milliseconds)
    {
        using var origin = new PlainHttpOrigin();
        using var proxy = new OwnedProxy(false, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: 1,
            configure: p => p.BeforeRequest += (_, e) =>
            {
                e.ConnectTimeout = TimeSpan.FromMilliseconds(milliseconds);
                return Task.CompletedTask;
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        using var response = await client.GetAsync($"http://127.0.0.1:{origin.Port}/session-tcp");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(0, DisplayName = "Zero")]
    [DataRow(-1, DisplayName = "Minus1s")]
    [DataRow(-5, DisplayName = "Minus5s")]
    [DataRow(60 * 24 * 60 * 60, DisplayName = "60d")]
    public async Task ServerConnectTimeout_NonPositiveOrLong_TcpConnectSucceeds(int seconds)
    {
        using var origin = new PlainHttpOrigin();
        using var proxy = new OwnedProxy(false, enableHttp2: false, enablePrefetch: false, connectTimeoutSeconds: seconds);
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        using var response = await client.GetAsync($"http://127.0.0.1:{origin.Port}/server-tcp");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(0L, true, DisplayName = "Managed Zero")]
    [DataRow(0L, false, DisplayName = "Platform Zero")]
    [DataRow(-1L, true, DisplayName = "Managed Minus1ms")]
    [DataRow(-1L, false, DisplayName = "Platform Minus1ms")]
    [DataRow(-5000L, true, DisplayName = "Managed Minus5s")]
    [DataRow(-5000L, false, DisplayName = "Platform Minus5s")]
    [DataRow(60L * 24 * 60 * 60 * 1000, true, DisplayName = "Managed 60d")]
    [DataRow(60L * 24 * 60 * 60 * 1000, false, DisplayName = "Platform 60d")]
    public async Task SessionConnectTimeout_NonPositiveOrLong_TlsHandshakeNotTimedOut(long milliseconds,
        bool managedTls)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.FromMilliseconds(1200));
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false,
            connectTimeoutSeconds: 1,
            configure: p => p.BeforeRequest += (_, e) =>
            {
                e.ConnectTimeout = TimeSpan.FromMilliseconds(milliseconds);
                return Task.CompletedTask;
            });
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/session-tls");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body + " | origin error: " + origin.LastError);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    [DataRow(0, true, DisplayName = "Managed Zero")]
    [DataRow(0, false, DisplayName = "Platform Zero")]
    [DataRow(-1, true, DisplayName = "Managed Minus1s")]
    [DataRow(-1, false, DisplayName = "Platform Minus1s")]
    [DataRow(-5, true, DisplayName = "Managed Minus5s")]
    [DataRow(-5, false, DisplayName = "Platform Minus5s")]
    [DataRow(60 * 24 * 60 * 60, true, DisplayName = "Managed 60d")]
    [DataRow(60 * 24 * 60 * 60, false, DisplayName = "Platform 60d")]
    public async Task ServerConnectTimeout_NonPositiveOrLong_TlsHandshakeNotTimedOut(int seconds, bool managedTls)
    {
        using var origin = new DelayedTlsOrigin(TimeSpan.FromMilliseconds(1200));
        using var proxy = new OwnedProxy(managedTls, enableHttp2: false, enablePrefetch: false,
            connectTimeoutSeconds: seconds);
        using var client = TestHelper.GetHttpClient(proxy.Port);
        client.Timeout = TimeSpan.FromSeconds(10);

        using var response = await client.GetAsync($"https://127.0.0.1:{origin.Port}/server-tls");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body + " | origin error: " + origin.LastError);
        Assert.AreEqual("ok", body);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Prefetch_SuccessfulConnection_ClosesSocketAndRestoresCountWhenClientLeaves()
    {
        using var origin = new CountingTlsOrigin();
        using var proxy = new OwnedProxy(false, enableHttp2: false, enablePrefetch: true, connectTimeoutSeconds: 5);
        var startCount = proxy.Proxy.ServerConnectionCount;
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"));
        var headers = await ReadHeadersAsync(stream, TimeSpan.FromSeconds(5));
        Assert.IsTrue(headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), headers);

        var tlsClient = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
        var authTask = tlsClient.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1"
        });
        Assert.IsTrue(await WaitForConditionAsync(() => proxy.Proxy.ServerConnectionCount > startCount,
            TimeSpan.FromSeconds(10)),
            "the prefetch connection must complete before the client leaves");

        tlsClient.Dispose();
        client.Dispose();
        _ = authTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        Assert.IsTrue(await WaitForStableAsync(() => origin.OpenConnections == 0 &&
                                                     proxy.Proxy.ServerConnectionCount == startCount,
                TimeSpan.FromSeconds(15)),
            $"origin open {origin.OpenConnections}, server count {proxy.Proxy.ServerConnectionCount} (start {startCount})");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Prefetch_CancelledClients_CloseOriginSocketsAndRestoreServerConnectionCount()
    {
        const int clientCount = 200;
        using var origin = new CountingTlsOrigin();
        using var proxy = new OwnedProxy(false, enableHttp2: true, enablePrefetch: true, connectTimeoutSeconds: 5);
        var startCount = proxy.Proxy.ServerConnectionCount;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(100);
        var unobserved = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            unobserved.Add(e.Exception);
            e.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var clients = new Task[clientCount];
            for (var i = 0; i < clients.Length; i++)
            {
                clients[i] = Task.Run(async () =>
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, proxy.Port).ConfigureAwait(false);
                    using var stream = client.GetStream();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"))
                        .ConfigureAwait(false);
                    var headers = await ReadHeadersAsync(stream, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    Assert.IsTrue(headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), headers);
                    Assert.IsTrue(await WaitForConditionAsync(() => origin.Handshaken > 0, TimeSpan.FromSeconds(10))
                        .ConfigureAwait(false),
                        "the origin handshake must reach the origin while the clients are connected");
                });
            }

            await Task.WhenAll(clients);
            Assert.IsTrue(await WaitForConditionAsync(() => origin.Accepted > 0, TimeSpan.FromSeconds(5)),
                "the CONNECT probes/prefetches must reach the origin");
            Assert.IsTrue(await WaitForStableAsync(() => origin.OpenConnections == 0 &&
                                                         proxy.Proxy.ServerConnectionCount == startCount,
                    TimeSpan.FromSeconds(25)),
                $"origin accepted {origin.Accepted}, open {origin.OpenConnections}, server count " +
                $"{proxy.Proxy.ServerConnectionCount} (start {startCount})");

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(100);
            Assert.AreEqual(0, unobserved.Count, string.Join(Environment.NewLine, unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    private static async Task<bool> WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }

        return condition();
    }

    private static async Task<bool> WaitForStableAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        long stableSince = 0;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                if (stableSince == 0) stableSince = Environment.TickCount64;
                else if (Environment.TickCount64 - stableSince >= 500) return true;
            }
            else
            {
                stableSince = 0;
            }

            await Task.Delay(50);
        }

        return false;
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task ConnectHandshakeBudget_CallbackLongerThanBudget_ExpiresAfterCallbackReturns()
    {
        using var budget = new ConnectHandshakeBudget(CancellationToken.None, TimeSpan.FromMilliseconds(100));
        budget.BeginCallback();
        await Task.Delay(TimeSpan.FromMilliseconds(250));
        budget.EndCallback();

        Assert.IsFalse(budget.Expired);
        Assert.IsFalse(budget.Token.IsCancellationRequested);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.IsTrue(budget.Expired);
        Assert.IsTrue(budget.Token.IsCancellationRequested);
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task ConnectHandshakeBudget_CloseFailure_StillThrowsConnectTimeout()
    {
        var timeout = TimeSpan.FromMilliseconds(50);
        using var budget = new ConnectHandshakeBudget(CancellationToken.None, timeout);
        var handshake = Task.Delay(Timeout.InfiniteTimeSpan, budget.Token);

        var exception = await Assert.ThrowsExceptionAsync<ProxyTimeoutException>(() =>
            ConnectHandshakeBudget.AwaitHandshakeAsync(handshake, budget,
                () => throw new InvalidOperationException("close failed"),
                "127.0.0.1", 443, timeout, "0.05s"));

        Assert.AreEqual(ProxyTimeoutKind.Connect, exception.Kind);
        Assert.AreEqual(timeout, exception.ConfiguredTimeout);
    }

    private static async Task<string> ReadHeadersAsync(Stream stream, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var builder = new StringBuilder();
        var one = new byte[1];
        while (builder.Length < 16384)
        {
            var read = await stream.ReadAsync(one, cts.Token);
            if (read == 0) break;
            builder.Append((char)one[0]);
            if (builder.Length >= 4 && builder[^4] == '\r' && builder[^3] == '\n' &&
                builder[^2] == '\r' && builder[^1] == '\n')
                return builder.ToString();
        }

        return builder.ToString();
    }

    private sealed class OwnedProxy : IDisposable
    {
        private readonly ProxyServer proxy;

        internal OwnedProxy(bool useManagedTls, bool enableHttp2, bool enablePrefetch, int connectTimeoutSeconds,
            bool registerTestValidation = true, Action<ProxyServer>? configure = null,
            Action<ExplicitProxyEndPoint>? configureEndPoint = null)
        {
            proxy = new ProxyServer(false, false, false);
            proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
            proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
            proxy.CertificateManager.SaveFakeCertificates = false;
            proxy.UseManagedTlsStack = useManagedTls;
            proxy.EnableHttp2 = enableHttp2;
            proxy.EnableTcpServerConnectionPrefetch = enablePrefetch;
            proxy.ConnectTimeOutSeconds = connectTimeoutSeconds;
            if (registerTestValidation)
            {
                proxy.ServerCertificateValidationCallback += (_, args) =>
                {
                    args.IsValid = TestCertificateAuthority.Validate(args.Certificate,
                        args.SslPolicyErrors & ~SslPolicyErrors.RemoteCertificateNameMismatch);
                    return Task.CompletedTask;
                };
            }

            configure?.Invoke(proxy);
            var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0);
            configureEndPoint?.Invoke(endPoint);
            proxy.AddEndPoint(endPoint);
            proxy.Start();
        }

        internal int Port => proxy.ProxyEndPoints[0].Port;

        internal ProxyServer Proxy => proxy;

        public void Dispose()
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    private sealed class PlainHttpOrigin : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();

        internal PlainHttpOrigin()
        {
            listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception)
            {
                // listener stopped
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var head = new MemoryStream();
                    while (head.Length < 65536)
                    {
                        var read = await stream.ReadAsync(buffer, cts.Token);
                        if (read <= 0) return;
                        head.Write(buffer, 0, read);
                        var bytes = head.GetBuffer();
                        var length = (int)head.Length;
                        if (length >= 4 && bytes[length - 4] == '\r' && bytes[length - 3] == '\n' &&
                            bytes[length - 2] == '\r' && bytes[length - 1] == '\n')
                            break;
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), cts.Token);
                    await stream.FlushAsync(cts.Token);
                }
            }
            catch (Exception)
            {
                // connection reset or cancelled
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }
    }

    private sealed class CountingTlsOrigin : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();
        private readonly X509Certificate2 certificate = TestCertificateAuthority.ServerCertificate;
        private int accepted;
        private int open;
        private int handshaken;

        internal CountingTlsOrigin()
        {
            listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        internal int Accepted => Volatile.Read(ref accepted);

        internal int OpenConnections => Volatile.Read(ref open);

        internal int Handshaken => Volatile.Read(ref handshaken);

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    Interlocked.Increment(ref accepted);
                    Interlocked.Increment(ref open);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception)
            {
                // listener stopped
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.None,
                        ApplicationProtocols = new()
                        {
                            SslApplicationProtocol.Http11,
                            SslApplicationProtocol.Http2
                        },
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, cts.Token);
                    Interlocked.Increment(ref handshaken);
                    var buffer = new byte[1024];
                    while (await ssl.ReadAsync(buffer, cts.Token) > 0)
                    {
                    }
                }
            }
            catch (Exception)
            {
                // connection reset or cancelled
            }
            finally
            {
                Interlocked.Decrement(ref open);
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            certificate.Dispose();
            cts.Dispose();
        }
    }

    private sealed class SilentTlsOrigin : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();
        private readonly SemaphoreSlim acceptedSignal = new(0);
        private readonly TaskCompletionSource closedAny =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int accepted;
        private int closed;

        internal SilentTlsOrigin()
        {
            listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    Interlocked.Increment(ref accepted);
                    acceptedSignal.Release();
                    _ = Task.Run(() => HoldUntilClosedAsync(client));
                }
            }
            catch (Exception)
            {
                // listener stopped
            }
        }

        private async Task HoldUntilClosedAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    await using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    while (await stream.ReadAsync(buffer, cts.Token) > 0)
                    {
                    }
                }
            }
            catch (Exception)
            {
                // reset or cancelled
            }
            finally
            {
                Interlocked.Increment(ref closed);
                closedAny.TrySetResult();
            }
        }

        internal async Task<bool> WaitForAcceptedAsync(int count, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref accepted) < count)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return false;
                if (!await acceptedSignal.WaitAsync(remaining).ConfigureAwait(false)) return false;
            }

            return true;
        }

        internal async Task<bool> WaitForAnyClosedAsync(TimeSpan timeout)
        {
            if (Volatile.Read(ref closed) > 0) return true;
            try
            {
                await closedAny.Task.WaitAsync(timeout).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
            acceptedSignal.Dispose();
        }
    }

    private sealed class DelayedTlsOrigin : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();
        private readonly TimeSpan delay;
        private readonly X509Certificate2 certificate = TestCertificateAuthority.ServerCertificate;
        private int accepted;

        internal Exception? LastError { get; private set; }

        internal int Accepted => Volatile.Read(ref accepted);

        internal DelayedTlsOrigin(TimeSpan delay)
        {
            this.delay = delay;
            listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    Interlocked.Increment(ref accepted);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception)
            {
                // listener stopped
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                    await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ApplicationProtocols = new() { SslApplicationProtocol.Http11 },
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, cts.Token);
                    var buffer = new byte[4096];
                    var head = new MemoryStream();
                    while (head.Length < 65536)
                    {
                        var read = await ssl.ReadAsync(buffer, cts.Token);
                        if (read <= 0) return;
                        head.Write(buffer, 0, read);
                        var bytes = head.GetBuffer();
                        var length = (int)head.Length;
                        if (length >= 4 && bytes[length - 4] == '\r' && bytes[length - 3] == '\n' &&
                            bytes[length - 2] == '\r' && bytes[length - 1] == '\n')
                            break;
                    }

                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), cts.Token);
                    await ssl.FlushAsync(cts.Token);
                }
            }
            catch (Exception ex)
            {
                LastError = ex;
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
            certificate.Dispose();
        }
    }
}
