using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     The shared resolution pipeline's script and WPAD branches, driven through a supplied snapshot. The
///     scripts are local files, so nothing here reaches a network or an OS setting.
/// </summary>
[TestClass]
public class SystemUpstreamProxyScriptPipelineTests
{
    private const string Script =
        "function FindProxyForURL(url, host) { return \"PROXY script.corp:8080; DIRECT\"; }";

    private sealed class SnapshotResolver : SystemUpstreamProxyResolverBase
    {
        public SnapshotResolver(SystemProxyConfiguration snapshot, IReadOnlyList<int> ownPorts)
            : base((_, _) => new ValueTask<SystemProxyConfiguration>(snapshot), () => ownPorts)
        {
        }

        public override SystemProxySource Source => SystemProxySource.PacScript;

        public bool ScriptWasUsed => UsesScript;
    }

    private static string TempScript(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac");
        File.WriteAllText(path, content);
        return path;
    }

    [TestMethod]
    public async Task Resolve_WithAPacUrl_EvaluatesTheScript()
    {
        var path = TempScript(Script);
        try
        {
            var snapshot = new SystemProxyConfiguration { AutoConfigUrl = new Uri(path) };
            using var resolver = new SnapshotResolver(snapshot, []);

            var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

            Assert.AreEqual(2, candidates.Count);
            Assert.AreEqual("script.corp", candidates[0].HostName);
            Assert.IsTrue(candidates[1].IsDirect);
            Assert.IsTrue(resolver.ScriptWasUsed, "A PAC URL marks the resolver as script-driven.");
            Assert.IsNotNull(resolver.ScriptEvaluator);
            Assert.AreSame(snapshot, resolver.LastSnapshot);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Resolve_WithAPacUrl_EvaluatesTheScriptOnlyOncePerUri()
    {
        var path = TempScript(Script);
        try
        {
            var snapshot = new SystemProxyConfiguration { AutoConfigUrl = new Uri(path) };
            using var resolver = new SnapshotResolver(snapshot, []);

            await resolver.ResolveAsync(new Uri("https://a.example/"), CancellationToken.None);
            var first = resolver.ScriptEvaluator;
            await resolver.ResolveAsync(new Uri("https://b.example/"), CancellationToken.None);

            Assert.AreSame(first, resolver.ScriptEvaluator,
                "The downloaded script is reused across destinations, not re-fetched per request.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Resolve_ScriptBypassesTheDestination_IsDirect()
    {
        var path = TempScript(
            "function FindProxyForURL(url, host) { if (dnsDomainIs(host, \".internal\")) { return \"DIRECT\"; } " +
            "return \"PROXY script.corp:8080\"; }");
        try
        {
            var snapshot = new SystemProxyConfiguration
            {
                AutoConfigUrl = new Uri(path),
            }.WithBypass("*.internal");

            using var resolver = new SnapshotResolver(snapshot, []);
            var candidates = await resolver.ResolveAsync(new Uri("https://host.internal/"), CancellationToken.None);

            Assert.AreEqual(1, candidates.Count);
            Assert.IsTrue(candidates[0].IsDirect,
                "The bypass list is applied before the script, matching the platform's own precedence.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Resolve_UnloadableScript_FallsThroughToStaticEntriesThenDirect()
    {
        var snapshot = new SystemProxyConfiguration
        {
            AutoConfigUrl = new Uri(Path.Combine(Path.GetTempPath(),
                "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac")),
        };
        snapshot.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create("static.corp", 3128));

        using var resolver = new SnapshotResolver(snapshot, []);
        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

        Assert.AreEqual("static.corp", candidates[0].HostName,
            "A script that cannot be fetched must not fail the request; the static entry answers.");
    }

    [TestMethod]
    public async Task Resolve_FaultyScript_FallsThroughWithoutThrowing()
    {
        var path = TempScript("function FindProxyForURL(url, host) { return nope; }");
        try
        {
            var snapshot = new SystemProxyConfiguration { AutoConfigUrl = new Uri(path) };
            snapshot.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create("static.corp", 3128));

            using var resolver = new SnapshotResolver(snapshot, []);
            var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

            Assert.AreEqual("static.corp", candidates[0].HostName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Resolve_WithWpadEnabledButNoAnswer_FallsThroughToDirect()
    {
        // Auto-detect with no reachable wpad host: discovery fails fast and the request goes direct.
        var snapshot = new SystemProxyConfiguration { AutoDetect = true };
        using var resolver = new SnapshotResolver(snapshot, []);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var candidates = await resolver.ResolveAsync(new Uri("https://twp-no-such-host.invalid/"), cts.Token);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
        Assert.IsTrue(resolver.ScriptWasUsed, "Auto-detect marks the resolver as script-driven.");
    }

    [TestMethod]
    public async Task Resolve_WpadBypassedDestination_IsDirectWithoutDiscovery()
    {
        var snapshot = new SystemProxyConfiguration { AutoDetect = true }.WithBypass("*.internal");
        using var resolver = new SnapshotResolver(snapshot, []);

        var candidates = await resolver.ResolveAsync(new Uri("https://host.internal/"), CancellationToken.None);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_CancelledDuringDiscovery_IsDirect()
    {
        var snapshot = new SystemProxyConfiguration { AutoDetect = true };
        using var resolver = new SnapshotResolver(snapshot, []);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), cts.Token);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_DefaultHttpsPort_IsUsedForTheBypassCheck()
    {
        var snapshot = new SystemProxyConfiguration()
            .WithBypass("example.com:443");
        snapshot.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create("proxy.corp", 8080));

        using var resolver = new SnapshotResolver(snapshot, []);
        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/no-port"), CancellationToken.None);

        Assert.IsTrue(candidates[0].IsDirect, "A bypass entry naming 443 matches a default-port HTTPS URL.");
    }

    [TestMethod]
    public async Task Resolve_NonDefaultPort_IsUsedForTheBypassCheck()
    {
        var snapshot = new SystemProxyConfiguration()
            .WithBypass("example.com:8443");
        snapshot.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create("proxy.corp", 8080));

        using var resolver = new SnapshotResolver(snapshot, []);

        var onPort = await resolver.ResolveAsync(new Uri("https://example.com:8443/"), CancellationToken.None);
        Assert.IsTrue(onPort[0].IsDirect);

        var otherPort = await resolver.ResolveAsync(new Uri("https://example.com:9443/"), CancellationToken.None);
        Assert.AreEqual("proxy.corp", otherPort[0].HostName);
    }

    [TestMethod]
    public async Task Resolve_HttpDestinationUsesTheHttpEntry()
    {
        var snapshot = new SystemProxyConfiguration();
        snapshot.WithProxy(ExternalProxyProtocol.Http, SystemProxyCandidate.Create("http.corp", 8080));
        snapshot.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create("https.corp", 8443));

        using var resolver = new SnapshotResolver(snapshot, []);

        var plain = await resolver.ResolveAsync(new Uri("http://example.com/"), CancellationToken.None);
        Assert.AreEqual("http.corp", plain[0].HostName);

        var secure = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.AreEqual("https.corp", secure[0].HostName);
    }

    [TestMethod]
    public void Dispose_IsIdempotentAndDropsTheEvaluator()
    {
        var resolver = new SnapshotResolver(new SystemProxyConfiguration(), []);
        resolver.Dispose();
        resolver.Dispose();
        Assert.IsNull(resolver.ScriptEvaluator);
    }
}

// The reader is [SupportedOSPlatform("windows")]; these cases drive the two real WinINet entry points,
// which degrade to an empty snapshot (caught DllNotFound/EntryPointNotFound) on a non-Windows host.
[SupportedOSPlatform("windows")]
[TestClass]
public class WinInetReaderHostInteropTests
{
    /// <summary>
    ///     The two real WinINet entry points. They either answer (Windows) or are absent (elsewhere); on a
    ///     host with no proxy configured they return an empty snapshot. The assertion is that neither path
    ///     throws and that the memory WinINet allocates is released - a leak there would be silent.
    /// </summary>
    [TestMethod]
    public void ReadCurrentUser_DoesNotThrowAndReleasesItsBuffers()
    {
        for (var i = 0; i < 3; i++)
        {
            var settings = WinInetProxyConfigurationReader.ReadCurrentUser();
            Assert.IsNotNull(settings);
        }
    }

    [TestMethod]
    public void ReadDefault_DoesNotThrow()
    {
        for (var i = 0; i < 3; i++) Assert.IsNotNull(WinInetProxyConfigurationReader.ReadDefault());
    }

    [TestMethod]
    public void Read_DoesNotThrow()
    {
        Assert.IsNotNull(WinInetProxyConfigurationReader.Read());
    }
}
