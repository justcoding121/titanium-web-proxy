using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Pac;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Cli.Tests;

/// <summary>
///     The Phase 5 configuration surface: system-proxy discovery selection, the local PAC endpoint, and
///     opt-in OS registration. Every case applies config to an in-memory <see cref="ProxyServer" /> and
///     asserts the resulting fields; nothing starts a listener or writes an OS setting.
/// </summary>
[TestClass]
public class ServerConfigApplierPhaseFiveTests
{
    private static readonly string[] ExpectedBypassHosts = ["*.corp", "10.0.0.0/8"];

    private static ProxyServer NewProxy() => new(false, false, false);

    [TestMethod]
    public void SystemDiscovery_Omitted_LeavesThePlatformDefault()
    {
        using var proxy = NewProxy();

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig { ForwardToUpstreamGateway = true },
        });

        Assert.IsTrue(proxy.ForwardToUpstreamGateway);
        Assert.IsNull(proxy.SystemUpstreamProxyResolver,
            "Null lets Start() build the platform resolver, which is the documented default.");
    }

    [TestMethod]
    public void SystemDiscovery_Platform_LeavesTheDefaultResolver()
    {
        using var proxy = NewProxy();

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig { SystemDiscovery = "platform" },
        });

        Assert.IsNull(proxy.SystemUpstreamProxyResolver);
    }

    [TestMethod]
    public void SystemDiscovery_Environment_BuildsTheEnvironmentResolver()
    {
        using var proxy = NewProxy();

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig { SystemDiscovery = "environment" },
        });

        Assert.IsNotNull(proxy.SystemUpstreamProxyResolver);
        Assert.AreEqual(SystemProxySource.Environment, proxy.SystemUpstreamProxyResolver!.Source);
    }

    [TestMethod]
    public void SystemDiscovery_None_DisablesDiscoveryAndDoesNotOwnTheSharedResolver()
    {
        using var proxy = NewProxy();
        proxy.ForwardToUpstreamGateway = true;

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig { SystemDiscovery = "none" },
        });

        Assert.IsFalse(proxy.ForwardToUpstreamGateway);
        Assert.AreSame(NullSystemUpstreamProxyResolver.Instance, proxy.SystemUpstreamProxyResolver);
        Assert.IsFalse(proxy.OwnsSystemUpstreamProxyResolver,
            "The shared null resolver must never be disposed by one proxy instance.");
    }

    [TestMethod]
    public void SystemDiscovery_Unknown_IsRejectedWithTheAcceptedValues()
    {
        using var proxy = NewProxy();

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => ServerConfigApplier.Apply(proxy,
            new ServerConfig { Upstream = new UpstreamConfig { SystemDiscovery = "gsettings" } }));
        StringAssert.Contains(ex.Message, "platform");
        StringAssert.Contains(ex.Message, "environment");
        StringAssert.Contains(ex.Message, "none");
    }

    [TestMethod]
    public void PacServer_OmittedOrDisabled_BindsNothing()
    {
        using var proxy = NewProxy();
        ServerConfigApplier.Apply(proxy, new ServerConfig());
        Assert.IsFalse(proxy.EnablePacServer);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            PacServer = new PacServerConfig { Enabled = false },
        });
        Assert.IsFalse(proxy.EnablePacServer);
    }

    [TestMethod]
    public void PacServer_Enabled_ConfiguresTheEndpoint()
    {
        using var proxy = NewProxy();

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            PacServer = new PacServerConfig
            {
                Enabled = true,
                ListenAddress = "127.0.0.1",
                Port = 8118,
                AdvertisingHost = "10.0.0.5",
                AdvertisingPort = 8080,
                BypassHosts = ["*.corp", " ", "10.0.0.0/8"],
                ServeWpadPath = false,
            },
        });

        Assert.IsTrue(proxy.EnablePacServer);
        var options = proxy.PacServerOptions;
        Assert.AreEqual(IPAddress.Loopback, options.ListenAddress);
        Assert.AreEqual(8118, options.Port);
        Assert.AreEqual("10.0.0.5", options.AdvertisingHost);
        Assert.AreEqual(8080, options.AdvertisingPort);
        CollectionAssert.AreEqual(ExpectedBypassHosts, options.BypassHosts.ToArray(),
            "Blank entries are dropped.");
        Assert.IsTrue(options.ServePacPath);
        Assert.IsFalse(options.ServeWpadPath);
    }

    [TestMethod]
    public void PacServer_DefaultsBindLoopbackOnAnEphemeralPort()
    {
        using var proxy = NewProxy();

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            PacServer = new PacServerConfig { Enabled = true },
        });

        Assert.AreEqual(IPAddress.Loopback, proxy.PacServerOptions.ListenAddress);
        Assert.AreEqual(0, proxy.PacServerOptions.Port);
    }

    [TestMethod]
    public void PacServer_NonIpListenAddress_IsRejected()
    {
        using var proxy = NewProxy();

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => ServerConfigApplier.Apply(proxy,
            new ServerConfig
            {
                PacServer = new PacServerConfig { Enabled = true, ListenAddress = "not-an-ip" },
            }));
        StringAssert.Contains(ex.Message, "listenAddress");
    }

    [TestMethod]
    public void PacServer_PortOutOfRange_IsRejected()
    {
        using var proxy = NewProxy();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ServerConfigApplier.Apply(proxy,
            new ServerConfig
            {
                PacServer = new PacServerConfig { Enabled = true, Port = 70000 },
            }));
    }

    [TestMethod]
    public void SystemProxy_Registration_IsOffByDefault()
    {
        using var proxy = NewProxy();
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));

        Assert.IsNull(ServerConfigApplier.TryRegisterSystemProxy(proxy, null));
        Assert.IsNull(ServerConfigApplier.TryRegisterSystemProxy(proxy,
            new SystemProxyRegistrationConfig { Enabled = false }),
            "Registering the OS proxy must be opt-in; it can prompt for elevation.");
    }

    [TestMethod]
    public void SystemProxy_Registration_WithoutAnExplicitListener_FailsWithAReason()
    {
        using var proxy = NewProxy();

        var result = ServerConfigApplier.TryRegisterSystemProxy(proxy,
            new SystemProxyRegistrationConfig { Enabled = true });

        Assert.IsTrue(result.HasValue);
        Assert.IsFalse(result.Value.Succeeded);
        StringAssert.Contains(result.Value.Message, "explicit listener");
    }

    [TestMethod]
    public void SystemProxy_Registration_BadProtocols_IsRejectedWithTheAcceptedValues()
    {
        using var proxy = NewProxy();
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            ServerConfigApplier.TryRegisterSystemProxy(proxy,
                new SystemProxyRegistrationConfig { Enabled = true, Protocols = "socks" }));
        StringAssert.Contains(ex.Message, "httpAndHttps");
    }

    [TestMethod]
    public void SystemProxy_Registration_RejectsANullProxy()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            ServerConfigApplier.TryRegisterSystemProxy(null!, new SystemProxyRegistrationConfig()));
    }

    [DataTestMethod]
    [DataRow(null, ProxyProtocolType.AllHttp)]
    [DataRow("http", ProxyProtocolType.Http)]
    [DataRow("https", ProxyProtocolType.Https)]
    [DataRow("httpAndHttps", ProxyProtocolType.AllHttp)]
    [DataRow("  ALL  ", ProxyProtocolType.AllHttp)]
    [DataRow("allhttp", ProxyProtocolType.AllHttp)]
    public void ParseRegistrationProtocols_AcceptsTheDocumentedNames(string? value, ProxyProtocolType expected)
    {
        Assert.AreEqual(expected, ServerConfigApplier.ParseRegistrationProtocols(value));
    }

    [DataTestMethod]
    [DataRow("socks")]
    [DataRow("")]
    [DataRow("  ")]
    public void ParseRegistrationProtocols_RejectsAnythingElse(string value)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            ServerConfigApplier.ParseRegistrationProtocols(value));
    }

    [TestMethod]
    public void SystemProxy_Registration_WithNoExplicitListener_ReportsTheReasonWithoutTouchingTheOs()
    {
        using var proxy = NewProxy();

        // The guard runs before any backend call, so this never writes the OS proxy.
        var result = ServerConfigApplier.TryRegisterSystemProxy(proxy, new SystemProxyRegistrationConfig
        {
            Enabled = true,
            Protocols = "http",
            BypassHosts = ["*.corp"],
        });

        Assert.IsTrue(result.HasValue);
        Assert.IsFalse(result.Value.Succeeded);
        StringAssert.Contains(result.Value.Message, "explicit listener");
    }

    [TestMethod]
    public void SystemProxy_Registration_BypassHostsAreCarriedIntoTheOverride()
    {
        // Replace mode makes the configured list authoritative for the *factory* identity defaults; the
        // current OS override is still merged in unless SystemProxySettings.BypassRuleMode says otherwise.
        var settings = MitmExclusionDefaults.CreateSystemProxySettings(
            proxyLoopback: true,
            ["*.corp", "10.0.0.0/8"],
            MitmExclusionMode.Replace);

        var proxyOverride = settings.BuildProxyOverride("existing.example");

        StringAssert.Contains(proxyOverride, "*.corp");
        StringAssert.Contains(proxyOverride, "10.0.0.0/8");
        StringAssert.Contains(proxyOverride, "existing.example",
            "The default merge rule preserves the user's existing bypass list.");

        foreach (var identityRule in MitmExclusionDefaults.SystemProxyBypassRules)
            Assert.IsFalse(proxyOverride.Contains(identityRule, StringComparison.Ordinal),
                $"Replace mode must not re-inject the factory rule '{identityRule}'.");
    }
}

/// <summary>
///     The PAC endpoint as the CLI wires it: the same listener Titanium.Cli starts, bound to loopback on
///     an ephemeral port, exercised through the public <see cref="PacServerOptions" /> contract.
/// </summary>
[TestClass]
public class PacServerConfigIntegrationTests
{
    [TestMethod]
    public async System.Threading.Tasks.Task ConfiguredEndpoint_ServesTheAdvertisedProxy()
    {
        using var proxy = new ProxyServer(false, false, false);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            PacServer = new PacServerConfig
            {
                Enabled = true,
                ListenAddress = "127.0.0.1",
                BypassHosts = ["*.internal"],
            },
        });

        Assert.IsTrue(proxy.EnablePacServer);

        // The listener is created from the same options the CLI gives it. Start it directly rather than
        // through ProxyServer.Start() so no proxy listener is bound in a unit test.
        await using var server = new LocalPacServer(proxy.PacServerOptions);
        var url = server.Start();

        using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false });
        using var cancellation = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        var script = await client.GetStringAsync(url, cancellation.Token);

        Assert.IsTrue(script.Contains("FindProxyForURL", StringComparison.Ordinal));
        Assert.IsTrue(script.Contains("*.internal", StringComparison.Ordinal));
    }
}
