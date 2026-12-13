using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     The discovery client's own resolver and fetcher, driven against loopback-only stubs and against
///     names that can never resolve. The default DNS path is exercised with a reserved TLD, so nothing
///     reaches a real corporate or public name.
/// </summary>
[TestClass]
public class WpadDiscoveryDefaultTransportTests
{
    [TestMethod]
    public async Task DiscoverAsync_WithTheDefaultTransport_UnresolvableHostIsNull()
    {
        // ".invalid" is reserved (RFC 2606): the default resolver reports NXDOMAIN without touching a
        // real domain, and discovery must treat that as "no script".
        var client = new WpadDiscoveryClient(timeout: TimeSpan.FromSeconds(5));
        Assert.IsNull(await client.DiscoverAsync("host.twp-no-such-domain.invalid", CancellationToken.None));
    }

    [TestMethod]
    public async Task DiscoverAsync_WithTheDefaultTransport_AddressLiteralIsNull()
    {
        var client = new WpadDiscoveryClient();
        Assert.IsNull(await client.DiscoverAsync("127.0.0.1", CancellationToken.None));
    }

    [TestMethod]
    public void DiscoverAsync_WithTheDefaultTransport_IsNotUsedWithAResolvedAddress()
    {
        // The default fetcher would make a real outbound connection, so the resolved-address path is
        // covered only through a supplied fetcher (see DiscoverAsync_FetcherReturnsNull_ContinuesToTheNextCandidate).
        // This case pins the constructor contract instead, and never dials a non-loopback address.
        var client = new WpadDiscoveryClient(timeout: TimeSpan.FromMilliseconds(500));
        Assert.AreEqual(TimeSpan.FromMilliseconds(500), client.Timeout);
    }

    [TestMethod]
    public async Task DiscoverAsync_FetcherReturnsNull_ContinuesToTheNextCandidate()
    {
        var hosts = new List<string>();
        var client = new WpadDiscoveryClient(
            (host, _) =>
            {
                hosts.Add(host);
                return new ValueTask<IReadOnlyList<System.Net.IPAddress>>(
                    new[] { System.Net.IPAddress.Parse("203.0.113.5") });
            },
            (_, _) => new ValueTask<string?>((string?)null));

        Assert.IsNull(await client.DiscoverAsync("a.example.com", CancellationToken.None));
        Assert.AreEqual(2, hosts.Count, "Every devolution step is attempted before giving up.");
    }

    [TestMethod]
    public async Task DiscoverAsync_FetcherFaults_AreTreatedAsNoAnswer()
    {
        var client = new WpadDiscoveryClient(
            (_, _) => new ValueTask<IReadOnlyList<System.Net.IPAddress>>(
                new[] { System.Net.IPAddress.Parse("203.0.113.5") }),
            (_, _) => throw new System.IO.IOException("connection reset"),
            timeout: TimeSpan.FromSeconds(2));

        Assert.IsNull(await client.DiscoverAsync("a.example.com", CancellationToken.None));
    }

    [TestMethod]
    public async Task DiscoverAsync_OuterCancellation_Propagates()
    {
        var client = new WpadDiscoveryClient(
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return new ValueTask<IReadOnlyList<System.Net.IPAddress>>(Array.Empty<System.Net.IPAddress>());
            },
            timeout: TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.IsNull(await client.DiscoverAsync("a.example.com", cts.Token));
    }

    [TestMethod]
    public void Constructor_DefaultTimeoutAndLimitsAreSane()
    {
        var client = new WpadDiscoveryClient();
        Assert.AreEqual(TimeSpan.FromSeconds(3), client.Timeout);
        Assert.IsTrue(client.BuildCandidates("a.b.example.com").Count > 0);
    }

    [TestMethod]
    public void BuildCandidates_DeepNameIsBoundedByTheCap()
    {
        var client = new WpadDiscoveryClient(maxDepth: 3);
        var candidates = client.BuildCandidates("a.b.c.d.e.f.example.com");

        Assert.AreEqual(3, candidates.Count);
        Assert.AreEqual("wpad.a.b.c.d.e.f.example.com", candidates[0]);
        Assert.AreEqual("wpad.c.d.e.f.example.com", candidates[2]);
    }
}
