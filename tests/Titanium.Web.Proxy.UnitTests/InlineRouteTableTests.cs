using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class InlineRouteTableTests
{
    private static bool IsInlineHost => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static TransparentProxyEndPoint Listener(string host = "127.0.0.1", int port = 8080) => new(IPAddress.Loopback, 0, false)
    {
        ForwardHost = host,
        ForwardPort = port,
        ForwardCleartext = true,
    };

    private static async Task<ClusterManager> ManagerAsync(params ClusterConfig[] clusters)
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(clusters);
        return manager;
    }

    private static ClusterConfig Cluster(string id, params DestinationConfig[] destinations) => new()
    {
        Id = id,
        Destinations = destinations,
    };

    private static DestinationConfig Destination(string id = "d", string address = "127.0.0.1", int port = 8080, bool https = false) => new()
    {
        Id = id,
        Address = address,
        Port = port,
        UseHttps = https,
    };

    private static ReverseProxyOptions Options(ClusterManager manager, params RouteConfig[] routes) => new()
    {
        Routes = routes,
        ClusterManager = manager,
        LoadBalancer = new LoadBalancer(),
    };

    private static RouteConfig Route(string id, string clusterId, RouteMatch match, Action<RouteConfigBuilder>? configure = null)
    {
        var builder = new RouteConfigBuilder(id, clusterId, match);
        configure?.Invoke(builder);
        return builder.Build();
    }

    private sealed class RouteConfigBuilder(string id, string clusterId, RouteMatch match)
    {
        public IReadOnlyList<TransformConfig>? Transforms { get; set; }
        public IReadOnlyList<string>? Policies { get; set; }
        public int RetryAttempts { get; set; }
        public bool DirectResponse { get; set; }
        public IReadOnlyList<WeightedCluster>? Clusters { get; set; }
        public bool GrpcWeb { get; set; }
        public string? Compression { get; set; }
        public int Order { get; set; }

        public RouteConfig Build() => new()
        {
            Id = id,
            ClusterId = clusterId,
            Match = match,
            Transforms = Transforms,
            Policies = Policies,
            Retry = RetryAttempts > 0 ? new RetryConfig { Attempts = RetryAttempts } : null,
            DirectResponse = DirectResponse ? new DirectResponseConfig() : null,
            Clusters = Clusters,
            GrpcWeb = GrpcWeb,
            Compression = Compression,
            Order = Order,
        };
    }

    private static H1FlatRequestHead Head(string method, string target, string? host, out byte[] message)
    {
        var text = host is null
            ? method + " " + target + " HTTP/1.1\r\n\r\n"
            : method + " " + target + " HTTP/1.1\r\nHost: " + host + "\r\n\r\n";
        message = Encoding.ASCII.GetBytes(text);
        var methodEnd = text.IndexOf(' ');
        var targetEnd = text.IndexOf(' ', methodEnd + 1);
        var hostStart = host is null ? -1 : text.IndexOf("Host: ", StringComparison.Ordinal) + 6;
        return new H1FlatRequestHead
        {
            Kind = H1FlatHeadKind.Ready,
            HeadLength = message.Length,
            MethodOffset = 0,
            MethodLength = methodEnd,
            TargetOffset = methodEnd + 1,
            TargetLength = targetEnd - methodEnd - 1,
            HostValueOffset = hostStart,
            HostValueLength = host is null ? 0 : host.Length,
        };
    }

    [TestMethod]
    public async Task IsEligible_AdmitsAHostAndPrefixConstrainedSingleDestinationRoute()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var manager = await ManagerAsync(Cluster("c", Destination()));
        server.ReverseProxy = Options(manager, Route("r", "c", new RouteMatch
        {
            Host = "api.example.test",
            Path = "/v1",
            PathKind = PathMatchKind.Prefix,
        }));

        Assert.IsTrue(H1InlineEndpoint.IsEligible(server, Listener(), out var host, out var port, out var lane));
        Assert.AreEqual("127.0.0.1", host);
        Assert.AreEqual(8080, port);
        Assert.IsNotNull(lane.HostOverrideBytes);

        var table = InlineRouteTable.For(server, Listener());
        Assert.IsNotNull(table);
        Assert.IsTrue(table!.HasEligibleRoute);
        Assert.IsFalse(table.HasUnmatchableRoute);
        var head = Head("GET", "/v1/items?a=1", "api.example.test:8080", out var message);
        Assert.IsTrue(table.AllowsRequest(head, message));
        head = Head("POST", "/v1/items", "API.EXAMPLE.TEST", out message);
        Assert.IsTrue(table.AllowsRequest(head, message));
        head = Head("GET", "/v2/items", "api.example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message), "a non-matching path is handed to the session path");
        head = Head("GET", "/v1/items", "other.example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message), "a non-matching host is handed to the session path");
        head = Head("GET", "/v1/items", null, out message);
        Assert.IsFalse(table.AllowsRequest(head, message), "a missing Host cannot satisfy a host constraint");
    }

    [TestMethod]
    public async Task Table_CachesWhileConfigurationIsUnchangedAndRebuildsAfterARouteChange()
    {
        using var server = new ProxyServer(false, false, false);
        var manager = await ManagerAsync(Cluster("c", Destination()));
        var route = Route("r", "c", new RouteMatch { Path = "/a", PathKind = PathMatchKind.Prefix });
        server.ReverseProxy = Options(manager, route);
        var listener = Listener();

        var first = InlineRouteTable.For(server, listener);
        var second = InlineRouteTable.For(server, listener);
        Assert.IsNotNull(first);
        Assert.AreSame(first, second);

        server.ReverseProxy = Options(manager, Route("r", "c", new RouteMatch { Path = "/b", PathKind = PathMatchKind.Prefix }));
        var third = InlineRouteTable.For(server, listener);
        Assert.IsNotNull(third);
        Assert.AreNotSame(first, third);
    }

    [TestMethod]
    public async Task IsEligible_DefaultDeniesRoutesThatNeedTheSessionPath()
    {
        using var server = new ProxyServer(false, false, false);
        var match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix };
        var unhealthyManager = await ManagerAsync(Cluster("c", Destination()));
        var multiManager = await ManagerAsync(Cluster("c", Destination("d1"), Destination("d2")));
        var healthyManager = await ManagerAsync(Cluster("c", Destination()));

        var cases = new (string Name, ReverseProxyOptions Options)[]
        {
            ("transform", Options(healthyManager, Route("r", "c", match, r => r.Transforms =
                [new TransformConfig { Kind = "requestHeaderSet" }]))),
            ("policy", Options(healthyManager, Route("r", "c", match, r => r.Policies = ["auth"]))),
            ("retry", Options(healthyManager, Route("r", "c", match, r => r.RetryAttempts = 1))),
            ("direct", Options(healthyManager, Route("r", "c", match, r => r.DirectResponse = true))),
            ("split", Options(healthyManager, Route("r", "c", match, r => r.Clusters = [new WeightedCluster { ClusterId = "c" }]))),
            ("grpcweb", Options(healthyManager, Route("r", "c", match, r => r.GrpcWeb = true))),
            ("compression", Options(healthyManager, Route("r", "c", match, r => r.Compression = "off"))),
            ("multi-destination", Options(multiManager, Route("r", "c", match))),
            ("constraint", Options(healthyManager, Route("r", "c", new RouteMatch { Host = "a.test" }))),
        };

        foreach (var (name, options) in cases)
        {
            server.ReverseProxy = options;
            var listener = Listener();
            var eligible = H1InlineEndpoint.IsEligible(server, listener, out _, out _, out _);
            var expected = name == "constraint" && IsInlineHost;
            Assert.AreEqual(expected, eligible, name);
        }

        server.ReverseProxy = Options(healthyManager, Route("r", "c", new RouteMatch { Path = "^/a.*$", PathKind = PathMatchKind.Regex }));
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server, Listener(), out _, out _, out _),
            "a regex matcher cannot be evaluated per request without allocating");

        server.ReverseProxy = Options(healthyManager, Route("r", "c", new RouteMatch { Path = "/a", PathCaseSensitive = false }));
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server, Listener(), out _, out _, out _),
            "a case-insensitive path matcher is default-denied");

        unhealthyManager.SetDestinationState("d", DestinationState.Unhealthy);
        server.ReverseProxy = Options(unhealthyManager, Route("r", "c", match));
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server, Listener(), out _, out _, out _),
            "an unhealthy destination takes the session path");
    }

    [TestMethod]
    public async Task MixedRoutes_AdmitEligibleRequestsAndHandOffSessionOnlyOnes()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var manager = await ManagerAsync(Cluster("c", Destination()));
        server.ReverseProxy = Options(manager,
            Route("plain", "c", new RouteMatch { Path = "/plain", PathKind = PathMatchKind.Prefix }),
            Route("rewrite", "c", new RouteMatch { Path = "/rewrite", PathKind = PathMatchKind.Prefix },
                r => r.Transforms = [new TransformConfig { Kind = "pathPrefix", Parameters = new Dictionary<string, string> { ["value"] = "/x" } }]));

        Assert.IsTrue(H1InlineEndpoint.IsEligible(server, Listener(), out _, out _, out var lane));
        var table = InlineRouteTable.For(server, Listener());
        Assert.IsNotNull(table);
        Assert.IsTrue(table!.HasEligibleRoute);
        Assert.IsFalse(table.HasUnmatchableRoute);

        var head = Head("GET", "/plain/x", "example.test", out var message);
        Assert.IsTrue(table.AllowsRequest(head, message));
        head = Head("GET", "/rewrite/x", "example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message), "a transform route hands off to the session path");
        head = Head("GET", "/none", "example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message), "an unmatched request hands off for the session 404");

        var listener = Listener();
        var endpoint = new H1InlineEndpoint(server, listener, IPAddress.Loopback, 8080, lane);
        Assert.AreSame(table, endpoint.RouteTable);
    }

    [TestMethod]
    public async Task Table_MatchesWildcardAndListedHostsAndMethodAndAsteriskTarget()
    {
        using var server = new ProxyServer(false, false, false);
        var manager = await ManagerAsync(Cluster("c", Destination()));
        server.ReverseProxy = Options(manager,
            Route("wild", "c", new RouteMatch { Host = "*.example.test", Path = "/w", PathKind = PathMatchKind.SegmentPrefix }),
            Route("list", "c", new RouteMatch { Hosts = ["one.test", "two.test"], Path = "/exact", PathKind = PathMatchKind.Exact }));
        var table = InlineRouteTable.For(server, Listener())!;

        Assert.IsTrue(table.AllowsRequest(Head("GET", "/w/a", "api.example.test", out var message), message));
        Assert.IsFalse(table.AllowsRequest(Head("GET", "/w2/a", "api.example.test", out message), message),
            "a segment prefix does not match a longer segment");
        Assert.IsTrue(table.AllowsRequest(Head("GET", "/exact", "two.test:8080", out message), message));
        Assert.IsFalse(table.AllowsRequest(Head("GET", "/exact/more", "two.test", out message), message));
        Assert.IsFalse(table.AllowsRequest(Head("GET", "/exact", "three.test", out message), message));
        Assert.IsFalse(table.AllowsRequest(Head("OPTIONS", "*", "one.test", out message), message),
            "an asterisk-form target is never routed inline");
        Assert.IsFalse(table.AllowsRequest(Head("GET", "http://one.test/exact", "one.test", out message), message),
            "an absolute-form target hands off");
    }

    [TestMethod]
    public async Task Table_MatchesIpv6HostAndLongestTieBreakAndReturnsNullWithoutRoutes()
    {
        using var server = new ProxyServer(false, false, false);
        var plain = Listener();
        Assert.IsNull(InlineRouteTable.For(server, plain), "a listener without routes keeps its unrestricted lane");

        var manager = await ManagerAsync(Cluster("c", Destination()));
        server.ReverseProxy = Options(manager,
            Route("broad", "c", new RouteMatch { Host = "::1", Path = "/", PathKind = PathMatchKind.Prefix }),
            Route("narrow", "c", new RouteMatch { Host = "::1", Path = "/api", PathKind = PathMatchKind.Prefix }));
        var table = InlineRouteTable.For(server, plain)!;
        Assert.IsTrue(table.HasEligibleRoute);
        Assert.IsTrue(table.AllowsRequest(Head("GET", "/api/x", "[::1]:8080", out var message), message));
        Assert.IsTrue(table.AllowsRequest(Head("GET", "/other", "[::1]", out message), message));

        server.ReverseProxy = Options(manager,
            Route("bracketed", "c", new RouteMatch { Host = "[::1]", Path = "/", PathKind = PathMatchKind.Prefix }));
        var bracketed = InlineRouteTable.For(server, plain)!;
        Assert.IsFalse(bracketed.AllowsRequest(Head("GET", "/other", "[::1]:8080", out message), message),
            "a bracketed route host does not match the unbracketed host-only value");

        var badHost = new H1FlatRequestHead { TargetOffset = -1, TargetLength = 1 };
        Assert.IsFalse(table.AllowsRequest(badHost, message));
    }

    [TestMethod]
    public async Task Table_DoesNotStripANonNumericColonSuffixFromTheHost()
    {
        using var server = new ProxyServer(false, false, false);
        var manager = await ManagerAsync(Cluster("c", Destination()));
        server.ReverseProxy = Options(manager,
            Route("r", "c", new RouteMatch { Host = "example.test", Path = "/", PathKind = PathMatchKind.Prefix }));
        var table = InlineRouteTable.For(server, Listener())!;
        Assert.IsTrue(table.AllowsRequest(Head("GET", "/x", "example.test:8080", out var message), message));
        Assert.IsFalse(table.AllowsRequest(Head("GET", "/x", "example.test:http", out message), message),
            "a non-numeric colon suffix is not a port and must not be stripped");
    }

    [TestMethod]
    public async Task Specificity_MoreSpecificSessionOnlyRouteIsNeverShadowedByABroaderEligibleRoute()
    {
        using var server = new ProxyServer(false, false, false);
        var manager = await ManagerAsync(
            Cluster("c", Destination()),
            Cluster("session", Destination("s1", "127.0.0.1", 8080), Destination("s2", "127.0.0.1", 8080)));
        server.ReverseProxy = Options(manager,
            Route("broad", "c", new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix }),
            Route("session-host", "session",
                new RouteMatch { Host = "api.example.test", Path = "/", PathKind = PathMatchKind.Prefix }));
        var table = InlineRouteTable.For(server, Listener())!;
        Assert.IsTrue(table.HasEligibleRoute);
        Assert.IsFalse(table.HasUnmatchableRoute);

        var head = Head("GET", "/x", "api.example.test", out var message);
        Assert.IsFalse(table.AllowsRequest(head, message),
            "the host-constrained session-only route outranks the broader hostless eligible route");
        head = Head("GET", "/x", "other.example.test", out message);
        Assert.IsTrue(table.AllowsRequest(head, message),
            "the eligible route still serves requests the session-only route does not match");

        server.ReverseProxy = Options(manager,
            Route("session-order", "session", new RouteMatch { Path = "/api", PathKind = PathMatchKind.Prefix },
                r => r.Order = 5),
            Route("eligible", "c", new RouteMatch { Path = "/api/v1", PathKind = PathMatchKind.Exact }, r => r.Order = 6));
        table = InlineRouteTable.For(server, Listener())!;
        head = Head("GET", "/api/v1", "other.example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message),
            "a lower-order session-only route outranks a more specific eligible route");
    }

    [TestMethod]
    public async Task MethodConstrainedRoute_CoexistingWithEligibleRouteDeniesTheListenerAndHandsOff()
    {
        using var server = new ProxyServer(false, false, false);
        var manager = await ManagerAsync(Cluster("c", Destination()));
        server.ReverseProxy = Options(manager,
            Route("broad", "c", new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix }),
            Route("post-only", "c",
                new RouteMatch { Method = "POST", Path = "/api", PathKind = PathMatchKind.Prefix }));

        var table = InlineRouteTable.For(server, Listener())!;
        Assert.IsTrue(table.HasEligibleRoute);
        Assert.IsTrue(table.HasUnmatchableRoute);
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(server, Listener(), null, null),
            "a table with a match the inline reactor cannot evaluate is denied as a whole");

        var head = Head("POST", "/api/x", "example.test", out var message);
        Assert.IsFalse(table.AllowsRequest(head, message),
            "the method-constrained session-only route hands off instead of being shadowed");
        head = Head("GET", "/api/x", "example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message));
        head = Head("GET", "/other", "example.test", out message);
        Assert.IsFalse(table.AllowsRequest(head, message));
    }
}
