using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

[TestClass]
public class WpadDiscoveryClientTests
{
    private static readonly string[] ExpectedAttemptedHosts = new[] { "wpad.www.example.com", "wpad.example.com" };
    private static readonly string[] ExpectedPublicSuffix = new[] { "wpad.www.example.co.uk", "wpad.example.co.uk" };
    private static readonly string[] ExpectedSingleLabel = new[] { "wpad.example.com" };
    private static readonly string[] ExpectedDevolved = new[] { "wpad.www.a.example.com", "wpad.a.example.com", "wpad.example.com" };
    [TestMethod]
    public void BuildCandidates_DevolvesOneLabelAtATime()
    {
        var client = new WpadDiscoveryClient();
        var candidates = client.BuildCandidates("www.a.example.com");

        CollectionAssert.AreEqual(
            ExpectedDevolved,
            System.Linq.Enumerable.ToArray(candidates));
    }

    [TestMethod]
    public void BuildCandidates_NeverCrossesIntoTheTopLevelDomain()
    {
        var client = new WpadDiscoveryClient();
        var candidates = client.BuildCandidates("example.com");

        CollectionAssert.AreEqual(ExpectedSingleLabel, System.Linq.Enumerable.ToArray(candidates));
    }

    [TestMethod]
    public void BuildCandidates_MultiLabelPublicSuffix_RaisesTheFloor()
    {
        var client = new WpadDiscoveryClient();
        var candidates = client.BuildCandidates("www.example.co.uk");

        CollectionAssert.AreEqual(
            ExpectedPublicSuffix,
            System.Linq.Enumerable.ToArray(candidates),
            "Devolution must stop at the registrable domain, not query wpad.co.uk.");
    }

    [TestMethod]
    public void BuildCandidates_CapsTheNumberOfSteps()
    {
        var client = new WpadDiscoveryClient(maxDepth: 2);
        var candidates = client.BuildCandidates("a.b.c.d.e.f.example.com");
        Assert.AreEqual(2, candidates.Count);
    }

    [TestMethod]
    public void BuildCandidates_RejectsAddressLiteralsAndBareNames()
    {
        var client = new WpadDiscoveryClient();
        Assert.AreEqual(0, client.BuildCandidates("127.0.0.1").Count);
        Assert.AreEqual(0, client.BuildCandidates("[::1]").Count);
        Assert.AreEqual(0, client.BuildCandidates("intranet").Count);
        Assert.AreEqual(0, client.BuildCandidates(null).Count);
        Assert.AreEqual(0, client.BuildCandidates("   ").Count);
    }

    [TestMethod]
    public void BuildCandidates_TrimsTheRootDot()
    {
        var client = new WpadDiscoveryClient();
        CollectionAssert.AreEqual(ExpectedSingleLabel,
            System.Linq.Enumerable.ToArray(client.BuildCandidates("example.com.")));
    }

    [DataTestMethod]
    [DataRow("http://wpad.example.com/wpad.dat", true)]
    [DataRow("https://wpad.example.com/wpad.dat", true)]
    [DataRow("ftp://wpad.example.com/wpad.dat", false)]
    [DataRow("file:///etc/passwd", false)]
    [DataRow("http://127.0.0.1/wpad.dat", false)]
    [DataRow("http://[::1]/wpad.dat", false)]
    [DataRow("http://0.0.0.0/wpad.dat", false)]
    [DataRow("http://169.254.169.254/latest/meta-data", false)]
    public void IsAllowedScriptUri_RejectsUnsafeTargets(string url, bool allowed)
    {
        Assert.AreEqual(allowed, WpadDiscoveryClient.IsAllowedScriptUri(new Uri(url)));
    }

    [TestMethod]
    public void IsAllowedScriptUri_RejectsNullAndRelative()
    {
        Assert.IsFalse(WpadDiscoveryClient.IsAllowedScriptUri(null));
        Assert.IsFalse(WpadDiscoveryClient.IsAllowedScriptUri(new Uri("/wpad.dat", UriKind.Relative)));
    }

    [TestMethod]
    public async Task DiscoverAsync_ReturnsTheFirstScriptThatAnswers()
    {
        var attempted = new List<string>();
        var client = new WpadDiscoveryClient(
            (host, _) =>
            {
                attempted.Add(host);
                return new ValueTask<IReadOnlyList<IPAddress>>(host == "wpad.example.com"
                    ? new[] { IPAddress.Parse("203.0.113.5") }
                    : Array.Empty<IPAddress>());
            },
            (uri, _) => new ValueTask<string?>(
                uri.Host == "wpad.example.com" ? "function FindProxyForURL(u,h){return \"DIRECT\";}" : null));

        var script = await client.DiscoverAsync("www.example.com", CancellationToken.None);

        Assert.IsNotNull(script);
        CollectionAssert.AreEqual(ExpectedAttemptedHosts,
            attempted.ToArray());
    }

    [TestMethod]
    public async Task DiscoverAsync_NothingResolves_ReturnsNull()
    {
        var client = new WpadDiscoveryClient(
            (_, _) => new ValueTask<IReadOnlyList<IPAddress>>(Array.Empty<IPAddress>()),
            (_, _) => new ValueTask<string?>("should not be fetched"));

        Assert.IsNull(await client.DiscoverAsync("www.example.com", CancellationToken.None));
        Assert.IsNull(await client.DiscoverAsync(null, CancellationToken.None));
    }

    [TestMethod]
    public async Task DiscoverAsync_ResolverThrows_IsTreatedAsNoAnswer()
    {
        var client = new WpadDiscoveryClient(
            (_, _) => throw new System.Net.Sockets.SocketException((int)SocketError.HostNotFound),
            (_, _) => new ValueTask<string?>("nope"));

        Assert.IsNull(await client.DiscoverAsync("www.example.com", CancellationToken.None));
    }

    [TestMethod]
    public async Task DiscoverAsync_OnlyLoopbackLinkLocalOrWildcardAnswers_ReturnsNull()
    {
        var client = new WpadDiscoveryClient(
            (_, _) => new ValueTask<IReadOnlyList<IPAddress>>(new[]
            {
                IPAddress.Any, IPAddress.Parse("127.0.0.1"), IPAddress.Parse("169.254.1.1"),
            }),
            (_, _) => new ValueTask<string?>("nope"));

        Assert.IsNull(await client.DiscoverAsync("www.example.com", CancellationToken.None));
    }

    [TestMethod]
    public async Task DiscoverAsync_FetcherThrows_IsTreatedAsNoAnswer()
    {
        var client = new WpadDiscoveryClient(
            (_, _) => new ValueTask<IReadOnlyList<IPAddress>>(new[] { IPAddress.Parse("203.0.113.5") }),
            (_, _) => throw new HttpRequestException("boom"));

        Assert.IsNull(await client.DiscoverAsync("www.example.com", CancellationToken.None));
    }

    [TestMethod]
    public void DescribeCandidates_JoinsTheAttemptOrder()
    {
        var client = new WpadDiscoveryClient();
        Assert.AreEqual("wpad.a.example.com, wpad.example.com",
            client.DescribeCandidates("a.example.com"));
        Assert.AreEqual(string.Empty, client.DescribeCandidates(null));
    }

    [TestMethod]
    public void IsMultiLabelPublicSuffix_RecognizesTheKnownSet()
    {
        Assert.IsTrue(WpadDiscoveryClient.IsMultiLabelPublicSuffix("co.uk"));
        Assert.IsTrue(WpadDiscoveryClient.IsMultiLabelPublicSuffix("com.au"));
        Assert.IsTrue(WpadDiscoveryClient.IsMultiLabelPublicSuffix(" CO.JP "));
        Assert.IsFalse(WpadDiscoveryClient.IsMultiLabelPublicSuffix("com"));
        Assert.IsFalse(WpadDiscoveryClient.IsMultiLabelPublicSuffix(null));
    }

    [TestMethod]
    public void FormatTimestamp_IsIso8601Utc()
    {
        var formatted = WpadDiscoveryClient.FormatTimestamp(
            new DateTimeOffset(2026, 12, 13, 15, 30, 45, TimeSpan.FromHours(2)));
        Assert.AreEqual("2026-12-13T13:30:45Z", formatted);
    }

    [TestMethod]
    public void Timeout_DefaultsToThreeSecondsAndIsConfigurable()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(3), new WpadDiscoveryClient().Timeout);
        Assert.AreEqual(TimeSpan.FromSeconds(7), new WpadDiscoveryClient(timeout: TimeSpan.FromSeconds(7)).Timeout);
    }

    [TestMethod]
    public void MaxDepth_IsClampedToASaneRange()
    {
        Assert.AreEqual(1, new WpadDiscoveryClient(maxDepth: 0).BuildCandidates("a.b.c.d.example.com").Count);
        Assert.AreEqual(32, new WpadDiscoveryClient(maxDepth: 1000).BuildCandidates(
            "1.2.3.4.5.6.7.8.9.10.11.12.13.14.15.16.17.18.19.20.21.22.23.24.25.26.27.28.29.30.31.32.33.34.35.example.com").Count,
            "A deep name is bounded by the clamp, not by the label count.");
    }
}
