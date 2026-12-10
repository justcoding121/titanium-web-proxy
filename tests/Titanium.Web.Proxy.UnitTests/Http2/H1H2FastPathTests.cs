using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Middleware;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H1H2FastPathTests
{
    [TestMethod]
    public void ConnectionEligible_RequiresFlatDestination_AndNoSessionHooks()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 9,
        };
        Assert.IsTrue(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));

        proxy.Enable100ContinueBehaviour = true;
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));
        proxy.Enable100ContinueBehaviour = false;

        proxy.EnableWinAuth = true;
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));
        proxy.EnableWinAuth = false;

        proxy.GetCustomUpStreamProxyFunc = _ => Task.FromResult<IExternalProxy?>(null);
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));
        proxy.GetCustomUpStreamProxyFunc = null;

        proxy.ResponseHeaderContributor = _ => { };
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));
        proxy.ResponseHeaderContributor = null;

        proxy.AfterResponse += (_, _) => Task.CompletedTask;
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));
    }

    [TestMethod]
    public void ConnectionEligible_RejectsMiddlewareAndExplicitListeners()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            ReverseProxy = new Abstractions.ReverseProxyOptions
            {
                GlobalMiddleware = new List<IProxyMiddleware> { new NopMiddleware() },
            },
        };
        var transparent = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 9,
        };
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, transparent));
        Assert.IsFalse(H1H2SessionlessFastPath.ConnectionEligible(proxy, new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false)));
    }

    [TestMethod]
    public async Task ConnectionEligible_AllowsEmptyForwardHostWhenClusterIsFlat()
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = 9 },
                    new DestinationConfig { Id = "b", Address = "127.0.0.1", Port = 10 },
                ],
            },
        ]);
        using var proxy = new ProxyServer(false, false, false)
        {
            ReverseProxy = new Abstractions.ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "all",
                        ClusterId = "c",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                    },
                ],
                ClusterManager = manager,
            },
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        Assert.IsTrue(string.IsNullOrEmpty(endpoint.ForwardHost));
        Assert.IsTrue(H1H2SessionlessFastPath.ConnectionEligible(proxy, endpoint));
    }

    [TestMethod]
    public void Scanner_RejectsSmugglingBeforeTheFastPathAccepts()
    {
        Assert.AreEqual(H1FlatHeadKind.Fallback, H1FlatWireRelay.TryScanRequestHead(
            "GET / HTTP/1.1\nHost: h\n\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback, H1FlatWireRelay.TryScanRequestHead(
            "POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback, H1FlatWireRelay.TryScanRequestHead(
            "GET / HTTP/1.1\r\nHost: h\r\n folded\r\n\r\n"u8).Kind);
        var post = H1FlatWireRelay.TryScanRequestHead(
            "POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 4\r\n\r\n"u8);
        Assert.AreEqual(H1FlatHeadKind.Ready, post.Kind);
        Assert.IsFalse(post.IsIdempotent);
        Assert.AreEqual(4, post.ContentLength);
    }

    private sealed class NopMiddleware : IProxyMiddleware
    {
        public ValueTask InvokeAsync(ProxyMiddlewareContext context, ProxyMiddlewareDelegate next, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
