using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     End-to-end coverage for the Phase 3 authentication behaviors that only a real protocol hop can show:
///     the HTTP/2 <c>HTTP_1_1_REQUIRED</c> downgrade for a connection-bound challenge, and the
///     <see cref="ProxyServer.WinAuthHosts" /> ALPN override that avoids it in the first place.
///     <para>Every listener binds 127.0.0.1/loopback only, so no firewall or UAC prompt is raised.</para>
/// </summary>
[DoNotParallelize]
[TestClass]
public class Http2ConnectionBoundAuthDowngradeTests
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    [Timeout(90_000)]
    public async Task Http2Stream_OriginNegotiateChallenge_IsResetWithHttp11Required()
    {
        using var proxy = CreateProxy();
        using var origin = new ScriptedHttp11OriginServer(TestCertificateAuthority.ServerCertificate, 401,
            "Unauthorized", "denied", ("WWW-Authenticate", "Negotiate"));

        var diagnostics = new ConcurrentQueue<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, args) => diagnostics.Enqueue(args);

        using var client = TestHelper.GetHttp2Client(proxy);

        // HTTP/2 cannot carry the handshake, so the stream is reset; the client observes a failed exchange
        // rather than a usable 401 and retries over HTTP/1.1 when it can.
        try
        {
            using var _ = await client.GetAsync(origin.Url).WaitAsync(RequestTimeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            // Expected: the stream was retired with HTTP_1_1_REQUIRED.
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        AuthDiagnosticEventArgs? report = null;
        while (report == null && DateTime.UtcNow < deadline)
        {
            report = diagnostics.FirstOrDefault(d => d.Kind == AuthDiagnosticKind.Http11Required);
            if (report == null)
                await Task.Delay(50).ConfigureAwait(false);
        }

        Assert.IsNotNull(report, "the HTTP_1_1_REQUIRED downgrade must be reported");
        Assert.AreEqual(401, report!.StatusCode);
        Assert.AreEqual("Negotiate", report.Scheme);
        StringAssert.Contains(report.Detail, "HTTP/1.1");
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task Http2Stream_PasswordChallenge_IsNotDowngraded()
    {
        using var proxy = CreateProxy();
        using var origin = new ScriptedHttp11OriginServer(TestCertificateAuthority.ServerCertificate, 401,
            "Unauthorized", "denied", ("WWW-Authenticate", "Basic realm=\"origin\""));

        var downgrades = new int[1];
        proxy.AuthDiagnostic += (_, args) =>
        {
            if (args.Kind == AuthDiagnosticKind.Http11Required) downgrades[0]++;
        };

        using var client = TestHelper.GetHttp2Client(proxy);
        using var response = await client.GetAsync(origin.Url).WaitAsync(RequestTimeout).ConfigureAwait(false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode,
            "a Basic challenge is not connection-bound, so it must reach the client untouched");
        Assert.AreEqual(0, downgrades[0]);
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task WinAuthHosts_ForceHttp11_SoTheHandshakeHasARealConnection()
    {
        using var proxy = CreateProxy();
        using var origin = new ScriptedHttp11OriginServer(TestCertificateAuthority.ServerCertificate, 401,
            "Unauthorized", "denied", ("WWW-Authenticate", "Negotiate"));

        // Forcing http/1.1 for this host means the proxy never offers h2 to the client, so the origin's
        // challenge arrives as a normal 401 on a real connection instead of a reset HTTP/2 stream.
        proxy.WinAuthHosts = new[] { "localhost" };

        var downgrades = new int[1];
        var originProtocols = new ConcurrentQueue<string>();
        proxy.AuthDiagnostic += (_, args) =>
        {
            if (args.Kind == AuthDiagnosticKind.Http11Required) downgrades[0]++;
        };
        proxy.BeforeResponse += (sender, e) =>
        {
            if (e.HttpClient.HasConnection)
                originProtocols.Enqueue(e.HttpClient.Connection.NegotiatedApplicationProtocol.ToString());
            return Task.CompletedTask;
        };

        using var client = TestHelper.GetHttpClient(proxy.ProxyEndPoints[0].Port);
        using var response = await client.GetAsync(origin.Url).WaitAsync(RequestTimeout).ConfigureAwait(false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode,
            "a host in WinAuthHosts is negotiated over HTTP/1.1, so the origin's challenge reaches the client");
        Assert.AreEqual(new Version(1, 1), response.Version);
        Assert.AreEqual(0, downgrades[0],
            "the ALPN override happens before the request, so no per-stream downgrade is needed");

        Assert.IsTrue(originProtocols.TryPeek(out var originProtocol),
            "the origin hop must have completed a TLS handshake");
        Assert.AreEqual(SslApplicationProtocol.Http11.ToString(), originProtocol,
            "the origin hop offers only http/1.1 for a WinAuthHosts host, so a challenge has a connection to bind to");
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task Http2H2Relay_OriginNegotiateChallenge_ResetsTheStreamWithHttp11Required()
    {
        using var rawOrigin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        rawOrigin.HandleConnection(async connection =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, _, _) = await connection.ReadRequestAsync();
            var headers = connection.EncodeHeaders(new[] { (":status", "401") },
                new[] { ("www-authenticate", "Negotiate") });
            await connection.WriteHeaderBlockAsync(streamId, headers, true);
        });

        using var proxy = CreateProxy();

        // Any response hook enables header interception, so the origin's HEADERS block is decoded rather
        // than relayed opaquely - which is the path that can recognize a connection-bound challenge.
        proxy.BeforeResponse += (sender, e) => Task.CompletedTask;

        var diagnostics = new ConcurrentQueue<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, args) => diagnostics.Enqueue(args);

        var authority = $"localhost:{rawOrigin.Port}";
        using var rawClient = await Http2RawClient.ConnectAsync(proxy.ProxyEndPoints[0].Port, "localhost",
            rawOrigin.Port).WaitAsync(RequestTimeout).ConfigureAwait(false);

        var requestHeaders = rawClient.Connection.EncodeHeaders(
            new[]
            {
                (":method", "GET"), (":scheme", "https"), (":authority", authority), (":path", "/")
            },
            Array.Empty<(string, string)>());
        await rawClient.Connection.WriteHeaderBlockAsync(1, requestHeaders, true);

        var (responseHeaders, _, errorCode) = await rawClient.Connection.ReadHeadersOrRstAsync(1)
            .WaitAsync(RequestTimeout).ConfigureAwait(false);

        Assert.IsNull(responseHeaders,
            "an NTLM/Negotiate challenge cannot be relayed on an HTTP/2 stream, so no 401 may reach the client");
        Assert.AreEqual(Http2ErrorCode.Http11Required, errorCode);

        var report = diagnostics.FirstOrDefault(d => d.Kind == AuthDiagnosticKind.Http11Required);
        Assert.IsNotNull(report, "the downgrade must be reported through AuthDiagnostic");
        Assert.AreEqual("Negotiate", report!.Scheme);
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task Http2H2Relay_BasicChallenge_IsRelayedToTheClient()
    {
        using var rawOrigin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        rawOrigin.HandleConnection(async connection =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, _, _) = await connection.ReadRequestAsync();
            var headers = connection.EncodeHeaders(new[] { (":status", "401") },
                new[] { ("www-authenticate", "Basic realm=\"origin\"") });
            await connection.WriteHeaderBlockAsync(streamId, headers, true);
        });

        using var proxy = CreateProxy();
        var downgrades = new int[1];
        proxy.AuthDiagnostic += (_, args) =>
        {
            if (args.Kind == AuthDiagnosticKind.Http11Required) downgrades[0]++;
        };

        var authority = $"localhost:{rawOrigin.Port}";
        using var rawClient = await Http2RawClient.ConnectAsync(proxy.ProxyEndPoints[0].Port, "localhost",
            rawOrigin.Port).WaitAsync(RequestTimeout).ConfigureAwait(false);

        var requestHeaders = rawClient.Connection.EncodeHeaders(
            new[]
            {
                (":method", "GET"), (":scheme", "https"), (":authority", authority), (":path", "/")
            },
            Array.Empty<(string, string)>());
        await rawClient.Connection.WriteHeaderBlockAsync(1, requestHeaders, true);

        var (responseHeaders, _, errorCode) = await rawClient.Connection.ReadHeadersOrRstAsync(1)
            .WaitAsync(RequestTimeout).ConfigureAwait(false);

        Assert.IsNotNull(responseHeaders, "a Basic challenge is not connection-bound and must be relayed");
        Assert.AreEqual("401", responseHeaders!.First(h => h.Name == ":status").Value);
        Assert.AreEqual(Http2ErrorCode.NoError, errorCode);
        Assert.AreEqual(0, downgrades[0]);
    }

    /// <summary>
    ///     A loopback explicit proxy with HTTP/2 enabled, using the platform TLS stack so the origin endpoint
    ///     binding is captured (Phase 3's extended-protection path).
    /// </summary>
    private static ProxyServer CreateProxy()
    {
        var proxy = new ProxyServer(false, false, false);
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };

        proxy.UseManagedTlsStack = false;
        proxy.EnableHttp2 = true;
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0));
        proxy.Start();
        return proxy;
    }
}
