using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     The concrete platform resolvers: their snapshot caching, refresh, and real-reader constructors. The
///     real readers are only asserted to be non-throwing - on a host with no such configuration they
///     legitimately report nothing - so no OS setting is read destructively and nothing escalates.
/// </summary>
[TestClass]
public class PlatformResolverBehaviorTests
{
    private static SystemProxyConfiguration Snapshot(string host)
    {
        var settings = new SystemProxyConfiguration();
        settings.WithProxy(ExternalProxyProtocol.Http, SystemProxyCandidate.Create(host, 8080));
        settings.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create(host, 8080));
        return settings;
    }

    [TestMethod]
    public async Task WindowsResolver_ReadsTheSnapshotOnlyOnce()
    {
        var reads = 0;
        using var resolver = new WindowsUpstreamProxyResolver(() =>
        {
            reads++;
            return Snapshot("win.corp");
        }, () => []);

        Assert.AreEqual(SystemProxySource.WindowsWinInet, resolver.Source);

        await resolver.ResolveAsync(new Uri("https://a.example/"), CancellationToken.None);
        await resolver.ResolveAsync(new Uri("https://b.example/"), CancellationToken.None);

        Assert.AreEqual(1, reads, "The platform configuration is read once and reused, not per request.");
    }

    [TestMethod]
    public async Task WindowsResolver_Refresh_RereadsTheSnapshot()
    {
        var reads = 0;
        using var resolver = new WindowsUpstreamProxyResolver(() =>
        {
            reads++;
            return Snapshot(reads == 1 ? "first.corp" : "second.corp");
        }, () => []);

        var before = await resolver.ResolveAsync(new Uri("https://a.example/"), CancellationToken.None);
        Assert.AreEqual("first.corp", before[0].HostName);

        await resolver.RefreshAsync(CancellationToken.None);

        var after = await resolver.ResolveAsync(new Uri("https://a.example/"), CancellationToken.None);
        Assert.AreEqual("second.corp", after[0].HostName, "Refresh must make the next resolution observe the change.");
        Assert.AreEqual(2, reads);
    }

    [TestMethod]
    public async Task WindowsResolver_RefreshCancelled_DoesNotChangeState()
    {
        using var resolver = new WindowsUpstreamProxyResolver(() => Snapshot("win.corp"), () => []);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // The caller's cancellation surfaces as a cancellation, not a fault; the cached snapshot, if any,
        // is untouched because the read never started.
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await resolver.RefreshAsync(cts.Token));
    }

    [TestMethod]
    public void WindowsResolver_RejectsNullDelegates()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new WindowsUpstreamProxyResolver((Func<SystemProxyConfiguration>)null!, () => []));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new WindowsUpstreamProxyResolver(() => new SystemProxyConfiguration(), null!));
    }

    [TestMethod]
    public void WindowsResolver_RealConstructor_DoesNotThrowOnAnyHost()
    {
        using var resolver = new WindowsUpstreamProxyResolver(() => []);
        Assert.AreEqual(SystemProxySource.WindowsWinInet, resolver.Source);
    }

    [TestMethod]
    public async Task MacOsResolver_ReaderIsUsedAndReportsItsSource()
    {
        var reads = 0;
        using var resolver = new MacOsUpstreamProxyResolver(
            new Func<SystemProxyConfiguration>(() =>
            {
                reads++;
                return Snapshot("mac.corp");
            }), () => [], scriptTimeout: null);

        Assert.AreEqual(SystemProxySource.MacOs, resolver.Source);

        var candidates = await resolver.ResolveAsync(new Uri("https://a.example/"), CancellationToken.None);
        Assert.AreEqual("mac.corp", candidates[0].HostName);

        await resolver.ResolveAsync(new Uri("https://b.example/"), CancellationToken.None);
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public void MacOsResolver_RealConstructors_DoNotThrowOnAnyHost()
    {
        using var bare = new MacOsUpstreamProxyResolver();
        Assert.AreEqual(SystemProxySource.MacOs, bare.Source);

        using var withPorts = new MacOsUpstreamProxyResolver(() => [8080], null);
        Assert.AreEqual(SystemProxySource.MacOs, withPorts.Source);

        using var withRunner = new MacOsUpstreamProxyResolver(new MissingProcessRunner(), null);
        Assert.AreEqual(SystemProxySource.MacOs, withRunner.Source);
    }

    [TestMethod]
    public void MacOsResolver_RejectsANullReader()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new MacOsUpstreamProxyResolver((Func<SystemProxyConfiguration>)null!, null, null));
    }

    [TestMethod]
    public async Task LinuxResolver_ReaderIsUsedAndReportsItsSource()
    {
        var reads = 0;
        using var resolver = new LinuxUpstreamProxyResolver(
            new Func<SystemProxyConfiguration>(() =>
            {
                reads++;
                return Snapshot("linux.corp");
            }), () => [], scriptTimeout: null);

        Assert.AreEqual(SystemProxySource.Gnome, resolver.Source);

        var candidates = await resolver.ResolveAsync(new Uri("https://a.example/"), CancellationToken.None);
        Assert.AreEqual("linux.corp", candidates[0].HostName);

        await resolver.ResolveAsync(new Uri("https://b.example/"), CancellationToken.None);
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public void LinuxResolver_RealConstructors_DoNotThrowOnAnyHost()
    {
        using var bare = new LinuxUpstreamProxyResolver();
        Assert.AreEqual(SystemProxySource.Gnome, bare.Source);

        using var withPorts = new LinuxUpstreamProxyResolver(() => [8080], null);
        Assert.AreEqual(SystemProxySource.Gnome, withPorts.Source);

        using var withRunner = new LinuxUpstreamProxyResolver(new MissingProcessRunner(), null);
        Assert.AreEqual(SystemProxySource.Gnome, withRunner.Source);
    }

    [TestMethod]
    public void LinuxResolver_RejectsANullReader()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new LinuxUpstreamProxyResolver((Func<SystemProxyConfiguration>)null!, null, null));
    }

    [TestMethod]
    public async Task EnvironmentResolver_ReaderIsUsedAndReportsItsSource()
    {
        using var resolver = new EnvironmentUpstreamProxyResolver(name => name switch
        {
            "HTTPS_PROXY" => "http://env.corp:3128",
            _ => null,
        }, () => []);

        Assert.AreEqual(SystemProxySource.Environment, resolver.Source);

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.AreEqual("env.corp", candidates[0].HostName);
        Assert.AreEqual(3128, candidates[0].Port);
    }

    [TestMethod]
    public async Task EnvironmentResolver_NoProxyMatchWinsOverTheProxy()
    {
        using var resolver = new EnvironmentUpstreamProxyResolver(name => name switch
        {
            "HTTPS_PROXY" => "http://env.corp:3128",
            "NO_PROXY" => "example.com",
            _ => null,
        }, () => []);

        var bypassed = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.IsTrue(bypassed[0].IsDirect, "NO_PROXY is authoritative for a listed destination.");

        var proxied = await resolver.ResolveAsync(new Uri("https://other.example/"), CancellationToken.None);
        Assert.AreEqual("env.corp", proxied[0].HostName);
    }

    [TestMethod]
    public async Task EnvironmentResolver_NoProxyPortEntry_RequiresThePort()
    {
        using var resolver = new EnvironmentUpstreamProxyResolver(name => name switch
        {
            "HTTPS_PROXY" => "http://env.corp:3128",
            "NO_PROXY" => "example.com:8443",
            _ => null,
        }, () => []);

        var otherPort = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.AreEqual("env.corp", otherPort[0].HostName);

        var listedPort = await resolver.ResolveAsync(new Uri("https://example.com:8443/"), CancellationToken.None);
        Assert.IsTrue(listedPort[0].IsDirect);
    }

    [TestMethod]
    public async Task EnvironmentResolver_SelfReferenceIsSkipped()
    {
        using var resolver = new EnvironmentUpstreamProxyResolver(name => name switch
        {
            "HTTPS_PROXY" => "http://127.0.0.1:8080",
            _ => null,
        }, () => [8080]);

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public void EnvironmentResolver_RealConstructor_DoesNotThrow()
    {
        using var resolver = new EnvironmentUpstreamProxyResolver(() => []);
        Assert.AreEqual(SystemProxySource.Environment, resolver.Source);

        using var withLookup = new EnvironmentUpstreamProxyResolver(
            new Func<string, string?>(_ => null), () => []);
        Assert.AreEqual(SystemProxySource.Environment, withLookup.Source);
    }

    [TestMethod]
    public void EnvironmentResolver_RejectsNullArguments()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new EnvironmentUpstreamProxyResolver((Func<SystemProxyConfiguration>)null!, () => []));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new EnvironmentUpstreamProxyResolver((Func<string, string?>)null!, () => []));
    }
}
