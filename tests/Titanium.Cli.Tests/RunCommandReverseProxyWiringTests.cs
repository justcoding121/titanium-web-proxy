#pragma warning disable TWP001
using System.Net;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Cli.Parsers;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Models;

namespace Titanium.Cli.Tests;

/// <summary>
///     Wire-path coverage for the CLI reverse-proxy gate and the H3 flat-runner upstream protocol:
///     a plain <c>forwardHost</c> listener must leave <see cref="ProxyServer.ReverseProxy" /> null and
///     pin the QUIC upstream protocol to HTTP/1.1 so the H3 flat runner stays eligible, while a genuine
///     reverse-proxy or re-encrypting config is unchanged.
/// </summary>
[TestClass]
public class RunCommandReverseProxyWiringTests
{
    private static readonly BindingFlags PrivStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly BindingFlags PrivInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private string _tempDir = null!;

    [TestInitialize]
    public void Init()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "twp-cli-reverse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [TestMethod]
    public void PlainForwardHostConfig_LeavesReverseProxyNull()
    {
        var path = Path.Combine(_tempDir, "forward.yaml");
        File.WriteAllText(path, """
            schemaVersion: "7.1"
            listeners:
              - host: "127.0.0.1"
                port: 18080
                decryptSsl: false
                forwardHost: "127.0.0.1"
                forwardPort: 18081
            """);

        var loaded = ConfigLoader.Load(path);
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        RunCommand.ApplyReverseProxy(proxy, WiringFrom(loaded.Config), new LoadBalancer());

        Assert.IsNull(proxy.ReverseProxy, "a plain forwardHost config must not force the reverse-proxy path");
    }

    [TestMethod]
    public void ReverseProxyConfig_SetsReverseProxy()
    {
        var path = Path.Combine(_tempDir, "reverse.yaml");
        File.WriteAllText(path, """
            schemaVersion: "7.1"
            listeners:
              - host: "127.0.0.1"
                port: 18080
                decryptSsl: false
            clusters:
              - id: backend
                destinations:
                  - id: d1
                    address: "127.0.0.1"
                    port: 18081
            routes:
              - id: api
                match:
                  path: /api
                  pathKind: Prefix
                clusterId: backend
            """);

        var loaded = ConfigLoader.Load(path);
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        RunCommand.ApplyReverseProxy(proxy, WiringFrom(loaded.Config), new LoadBalancer());

        Assert.IsNotNull(proxy.ReverseProxy, "a route table must still wire the reverse-proxy options");
        Assert.AreEqual(1, proxy.ReverseProxy!.Routes!.Count);
    }

    [TestMethod]
    public void PolicyOnlyConfig_SetsReverseProxy()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var wiring = new RunCommand.ReverseProxyWiring
        {
            Policies = [new RoutePolicyConfig { Name = "p", Kind = "maxRequestBodySize" }],
        };
        RunCommand.ApplyReverseProxy(proxy, wiring, new LoadBalancer());

        Assert.IsNotNull(proxy.ReverseProxy);
        Assert.AreEqual(1, proxy.ReverseProxy!.Policies!.Count);
    }

    [TestMethod]
    public void IsActive_False_ForPlainForwardHostState()
    {
        Assert.IsFalse(new RunCommand.ReverseProxyWiring().IsActive);
    }

    [TestMethod]
    public void PlainForwardHostHttp3Cleartext_PinsQuicUpstreamToHttp11_AndSatisfiesFlatRunnerGate()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var ep = CreateTransparentEndPoint(new ListenerConfig
        {
            Port = 0,
            DecryptSsl = true,
            EnableHttp3 = true,
            EnableHttp2 = false,
            ForwardHost = "127.0.0.1",
            ForwardPort = 18081,
            GenericCertificateName = "localhost",
        });

        Assert.IsTrue(ep.ForwardCleartext, "a forwardHost listener without forwardHttps forwards cleartext");
        Assert.IsTrue(ep.EnableHttp3);
        Assert.IsNull(GetEventBackingField(ep, "BeforeSslAuthenticate"),
            "no BeforeSslAuthenticate handler may block the inline H1 relay");

        var args = InvokeQuicAuth(proxy, ep);
        Assert.AreEqual(UpstreamHttpProtocol.Http11, args.UpstreamHttpProtocol,
            "a cleartext forwardHost H3 listener must pin the QUIC upstream to HTTP/1.1");
        Assert.IsTrue(CanAttemptFlatRunner(proxy, ep, args),
            "the H3 flat request runner gate must be satisfied for a plain forwardHost H3->H1 listener");
    }

    [TestMethod]
    public void ReencryptForwardHostHttp3_LeavesQuicUpstreamAuto()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var ep = CreateTransparentEndPoint(new ListenerConfig
        {
            Port = 0,
            DecryptSsl = true,
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = 18443,
            ForwardHttps = true,
            GenericCertificateName = "localhost",
        });

        Assert.IsFalse(ep.ForwardCleartext);
        var args = InvokeQuicAuth(proxy, ep);
        Assert.AreEqual(UpstreamHttpProtocol.Auto, args.UpstreamHttpProtocol,
            "a re-encrypting forwardHost listener keeps the origin ALPN negotiable");
    }

    [TestMethod]
    public void PlainForwardHostWithoutHttp3_LeavesQuicUpstreamAuto()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var ep = CreateTransparentEndPoint(new ListenerConfig
        {
            Port = 0,
            DecryptSsl = false,
            ForwardHost = "127.0.0.1",
            ForwardPort = 18081,
        });

        Assert.IsFalse(ep.EnableHttp3);
        var args = InvokeQuicAuth(proxy, ep);
        Assert.AreEqual(UpstreamHttpProtocol.Auto, args.UpstreamHttpProtocol);
    }

    [TestMethod]
    public void PassthroughForwardHost_LeavesQuicUpstreamAuto()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var ep = CreateTransparentEndPoint(new ListenerConfig
        {
            Port = 0,
            DecryptSsl = false,
            EnableHttp3 = true,
            Passthrough = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = 18081,
        });

        var args = InvokeQuicAuth(proxy, ep);
        Assert.AreEqual(UpstreamHttpProtocol.Auto, args.UpstreamHttpProtocol,
            "a passthrough listener does not parse HTTP and must not pin an upstream protocol");
    }

    private static TransparentProxyEndPoint CreateTransparentEndPoint(ListenerConfig listener)
    {
        var method = typeof(RunCommand).GetMethods(PrivStatic)
            .Single(m => m.Name == "CreateTransparentEndPoint" && m.GetParameters().Length == 3);
        return (TransparentProxyEndPoint)method.Invoke(null, [IPAddress.Loopback, listener, null])!;
    }

    private static object? GetEventBackingField(TransparentProxyEndPoint ep, string name) =>
        typeof(TransparentProxyEndPoint).GetField(name, PrivInstance)?.GetValue(ep);

    private static BeforeQuicAuthenticateEventArgs InvokeQuicAuth(ProxyServer proxy, TransparentProxyEndPoint ep)
    {
        using var cts = new CancellationTokenSource();
        var ctor = typeof(BeforeQuicAuthenticateEventArgs)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(c => c.GetParameters().Length == 7);
        var args = (BeforeQuicAuthenticateEventArgs)ctor.Invoke(
        [
            proxy,
            cts,
            "localhost",
            "127.0.0.1",
            18081,
            new IPEndPoint(IPAddress.Loopback, 50000),
            new IPEndPoint(IPAddress.Loopback, 443),
        ]);

        var handler = (AsyncEventHandler<BeforeQuicAuthenticateEventArgs>?)GetEventBackingField(ep, "BeforeQuicAuthenticate");
        if (handler != null)
        {
            handler(proxy, args).GetAwaiter().GetResult();
        }

        return args;
    }

    private static bool CanAttemptFlatRunner(ProxyServer proxy, ProxyEndPoint ep, BeforeQuicAuthenticateEventArgs args)
    {
        var runnerType = typeof(ProxyServer).Assembly.GetType(
            "Titanium.Web.Proxy.Http3.H3FlatRequestRunner", throwOnError: true)!;
        var canAttempt = runnerType.GetMethod(
            "CanAttempt", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        return (bool)canAttempt.Invoke(null, [proxy, ep, args])!;
    }

    private static RunCommand.ReverseProxyWiring WiringFrom(TwpConfig config) => new()
    {
        Routes = config.Routes.ToList(),
        ClusterManager = new ClusterManager(),
        Middleware = [],
        Policies = config.Policies.ToList(),
    };
}
