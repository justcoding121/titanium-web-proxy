using System;
using System.Net;
using System.Security.Authentication.ExtendedProtection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     End-to-end coverage for origin TLS channel binding (extended protection) capture on the real
///     <see cref="Network.Tcp.TcpConnectionFactory" /> TLS path.
///     <para>
///         The loopback <see cref="TestServer" /> listens on 127.0.0.1 only, so this suite never raises a
///         Windows Firewall or UAC prompt.
///     </para>
/// </summary>
[DoNotParallelize]
[TestClass]
public class OriginChannelBindingCaptureTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task PlatformTlsOriginConnection_ExposesTheEndpointChannelBinding()
    {
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("bound"));

        // The binding comes from SslStream's transport context, which only the platform stack exposes.
        using var proxy = CreateProxy(suite, managedTls: false);
        proxy.EnableConnectionPool = true;

        ChannelBinding? captured = null;
        var reportedUnavailable = false;

        proxy.BeforeResponse += (sender, e) =>
        {
            if (e.HttpClient.HasConnection) captured = e.HttpClient.Connection.OriginChannelBinding;
            return Task.CompletedTask;
        };
        proxy.AuthDiagnostic += (_, args) =>
        {
            if (args.Kind == AuthDiagnosticKind.ChannelBindingUnavailable) reportedUnavailable = true;
        };

        using var client = suite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl + "/cbt").ConfigureAwait(false);

        Assert.AreEqual("bound", body);
        Assert.IsNotNull(captured, "a platform-stack HTTPS origin hop must expose its endpoint channel binding");
        Assert.IsFalse(captured!.IsInvalid);
        Assert.IsTrue(captured.Size > 0);
        Assert.IsFalse(reportedUnavailable, "the binding was captured, so nothing is missing on this hop");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginConnection_WithoutChannelBindingCapture_StillCompletes()
    {
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("unbound"));

        using var proxy = CreateProxy(suite, managedTls: false);
        proxy.EnableConnectionPool = true;
        proxy.EnableWinAuthChannelBinding = false;

        ChannelBinding? captured = null;
        proxy.BeforeResponse += (sender, e) =>
        {
            if (e.HttpClient.HasConnection) captured = e.HttpClient.Connection.OriginChannelBinding;
            return Task.CompletedTask;
        };

        using var client = suite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl + "/nocbt").ConfigureAwait(false);

        Assert.AreEqual("unbound", body, "disabling capture must not affect the exchange itself");
        Assert.IsNull(captured);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ManagedTlsOriginConnection_ReportsTheMissingBindingOncePerConnection()
    {
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("managed"));

        using var proxy = CreateProxy(suite, managedTls: true);
        proxy.EnableConnectionPool = true;

        var unavailable = 0;
        proxy.AuthDiagnostic += (_, args) =>
        {
            if (args.Kind == AuthDiagnosticKind.ChannelBindingUnavailable) unavailable++;
        };

        // A re-authentication is what asks for the binding, which is exactly what extended protection does.
        proxy.BeforeResponse += (sender, e) =>
        {
            if (!e.HttpClient.HasConnection) return Task.CompletedTask;
            proxy.ResolveOriginChannelBinding(e);
            return Task.CompletedTask;
        };

        using var client = suite.GetClient(proxy);
        Assert.AreEqual("managed",
            await client.GetStringAsync(server.ListeningHttpsUrl + "/managed").ConfigureAwait(false));
        Assert.AreEqual("managed",
            await client.GetStringAsync(server.ListeningHttpsUrl + "/managed-again").ConfigureAwait(false));

        Assert.AreEqual(1, unavailable,
            "the managed stack exposes no binding, and the condition must be reported once per connection");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CleartextOriginConnection_HasNoChannelBinding()
    {
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("plain"));

        using var proxy = CreateProxy(suite, managedTls: false);
        proxy.EnableConnectionPool = true;

        ChannelBinding? captured = null;
        var unavailable = 0;
        proxy.BeforeResponse += (sender, e) =>
        {
            if (!e.HttpClient.HasConnection) return Task.CompletedTask;
            captured = e.HttpClient.Connection.OriginChannelBinding;
            proxy.ResolveOriginChannelBinding(e);
            return Task.CompletedTask;
        };
        proxy.AuthDiagnostic += (_, args) =>
        {
            if (args.Kind == AuthDiagnosticKind.ChannelBindingUnavailable) unavailable++;
        };

        using var client = suite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpUrl + "/plain").ConfigureAwait(false);

        Assert.AreEqual("plain", body);
        Assert.IsNull(captured, "a cleartext hop has no TLS endpoint to bind");
        Assert.AreEqual(0, unavailable, "a cleartext hop is not a missing-binding problem");
    }

    /// <summary>
    ///     Builds and starts an explicit loopback proxy with the TLS stack chosen up front:
    ///     <see cref="ProxyServer.UseManagedTlsStack" /> cannot be assigned once the proxy is running.
    /// </summary>
    private static ProxyServer CreateProxy(TestSuite suite, bool managedTls)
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

        proxy.UseManagedTlsStack = managedTls;

        // 127.0.0.1, not a wildcard: the same reachability without a Windows inbound firewall prompt.
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0));
        proxy.Start();
        return proxy;
    }
}

