using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     The resolution pipeline: static entries, script evaluation, the self-proxy loop guard, and the
///     ordered failover cursor. No resolver here reads a real OS setting; each is constructed over a
///     supplied snapshot reader.
/// </summary>
[TestClass]
public class SystemUpstreamProxyResolverTests
{
    private static readonly Uri Destination = new("https://example.com/path");

    /// <summary>A resolver over a fixed snapshot, with a script and discovery switched off.</summary>
    private sealed class FixedResolver : SystemUpstreamProxyResolverBase
    {
        public FixedResolver(SystemProxyConfiguration snapshot, IReadOnlyList<int> ownPorts)
            : base((_, _) => new ValueTask<SystemProxyConfiguration>(snapshot), () => ownPorts)
        {
        }

        public override SystemProxySource Source => SystemProxySource.Unknown;
    }

    private static SystemProxyConfiguration Static(string host, int port, string? bypass = null)
    {
        var settings = new SystemProxyConfiguration();
        settings.WithProxy(ExternalProxyProtocol.Http, SystemProxyCandidate.Create(host, port));
        settings.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create(host, port));
        settings.WithBypass(bypass);
        return settings;
    }

    [TestMethod]
    public async Task Resolve_StaticProxy_ReturnsItThenDirect()
    {
        using var resolver = new FixedResolver(Static("10.0.0.1", 8080), []);
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual(2, candidates.Count);
        Assert.AreEqual("10.0.0.1", candidates[0].HostName);
        Assert.AreEqual(8080, candidates[0].Port);
        Assert.IsTrue(candidates[1].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_NothingConfigured_IsDirectOnly()
    {
        using var resolver = new FixedResolver(new SystemProxyConfiguration(), []);
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_BypassedDestination_IsDirect()
    {
        using var resolver = new FixedResolver(Static("10.0.0.1", 8080, "*.example.com"), []);
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_ProxyOnOwnPort_IsSkippedInsteadOfDialed()
    {
        // The classic loop: the proxy is the system proxy, so discovery reads back its own entry.
        using var resolver = new FixedResolver(Static("127.0.0.1", 8080), [8080]);
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual(1, candidates.Count, "The self-referential entry is dropped, not thrown from.");
        Assert.IsTrue(candidates[0].IsDirect, "The request still has a route: DIRECT.");
    }

    [TestMethod]
    public async Task Resolve_ProxyOnOwnPortButRemoteHost_IsKept()
    {
        using var resolver = new FixedResolver(Static("203.0.113.9", 8080), [8080]);
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual("203.0.113.9", candidates[0].HostName,
            "A same-port proxy on a remote host is a real upstream, not a loop.");
    }

    [TestMethod]
    public async Task Resolve_ProxyOnAnotherPortOfThisHost_IsKept()
    {
        using var resolver = new FixedResolver(Static("127.0.0.1", 9090), [8080]);
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual(9090, candidates[0].Port);
    }

    [TestMethod]
    public async Task Resolve_ReaderThrows_FallsBackToDirect()
    {
        using var resolver = new ThrowingResolver();
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect, "Discovery is a convenience, not a precondition.");
    }

    [TestMethod]
    public async Task Resolve_Cancelled_IsDirect()
    {
        using var resolver = new CancelledResolver();
        var candidates = await resolver.ResolveAsync(Destination, CancellationToken.None);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public void IsSelfProxy_MatchesLoopbackWildcardAndMachineName()
    {
        IReadOnlyList<int> ports = [8080];

        Assert.IsTrue(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create("127.0.0.1", 8080), ports));
        Assert.IsTrue(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create("::1", 8080), ports));
        Assert.IsTrue(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create("localhost", 8080), ports));
        Assert.IsTrue(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create("0.0.0.0", 8080), ports));
        Assert.IsTrue(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create(Environment.MachineName, 8080), ports));

        Assert.IsFalse(SystemUpstreamProxyResolverBase.IsSelfProxy(SystemProxyCandidate.Direct, ports));
        Assert.IsFalse(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create("127.0.0.1", 9090), ports));
        Assert.IsFalse(SystemUpstreamProxyResolverBase.IsSelfProxy(
            SystemProxyCandidate.Create("127.0.0.1", 8080), []));
    }

    [DataTestMethod]
    [DataRow("localhost", true)]
    [DataRow("LOCALHOST", true)]
    [DataRow("127.0.0.1", true)]
    [DataRow("::1", true)]
    [DataRow("[::1]", true)]
    [DataRow("0.0.0.0", true)]
    [DataRow("::", true)]
    [DataRow("api.localhost", true)]
    [DataRow("proxy.corp.example", false)]
    [DataRow("10.0.0.1", false)]
    [DataRow("", false)]
    public void IsLocalHost_ClassifiesWithoutADnsLookup(string host, bool local)
    {
        Assert.AreEqual(local, SystemUpstreamProxyResolverBase.IsLocalHost(host));
    }

    [TestMethod]
    public void IsLocalHost_Null_IsFalse()
    {
        Assert.IsFalse(SystemUpstreamProxyResolverBase.IsLocalHost(null));
    }

    private sealed class ThrowingResolver : SystemUpstreamProxyResolverBase
    {
        public ThrowingResolver()
            : base((_, _) => throw new System.Net.Sockets.SocketException(), () => Array.Empty<int>())
        {
        }

        public override SystemProxySource Source => SystemProxySource.Unknown;
    }

    private sealed class CancelledResolver : SystemUpstreamProxyResolverBase
    {
        public CancelledResolver()
            : base((_, _) => throw new OperationCanceledException(), () => Array.Empty<int>())
        {
        }

        public override SystemProxySource Source => SystemProxySource.Unknown;
    }
}

[TestClass]
public class SystemProxySourceTests
{
    [TestMethod]
    public void NullResolver_IsDirectWithNoSource()
    {
        using var resolver = NullSystemUpstreamProxyResolver.Instance;
        Assert.AreEqual(SystemProxySource.Unknown, resolver.Source);
        Assert.IsFalse(resolver.UsesScript);

        var candidates = resolver.ResolveAsync(new Uri("http://example.com/"), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public void Factory_PlatformOverride_BuildsTheRightResolverType()
    {
        static IReadOnlyList<int> Ports() => [];

        using var windows = SystemUpstreamProxyResolverFactory.Create(Ports,
            SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.Windows);
        Assert.IsInstanceOfType<WindowsUpstreamProxyResolver>(windows);

        using var mac = SystemUpstreamProxyResolverFactory.Create(Ports,
            SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.MacOs);
        Assert.IsInstanceOfType<MacOsUpstreamProxyResolver>(mac);

        using var linux = SystemUpstreamProxyResolverFactory.Create(Ports,
            SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.Linux);
        Assert.IsInstanceOfType<LinuxUpstreamProxyResolver>(linux);

        using var environment = SystemUpstreamProxyResolverFactory.Create(Ports,
            SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.Environment);
        Assert.IsInstanceOfType<EnvironmentUpstreamProxyResolver>(environment);

        using var none = SystemUpstreamProxyResolverFactory.Create(Ports,
            SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.None);
        Assert.AreSame(NullSystemUpstreamProxyResolver.Instance, none);
    }

    [TestMethod]
    public void Factory_Detect_ReturnsAPlatformForTheRunningHost()
    {
        var detected = SystemUpstreamProxyResolverFactory.Detect();
        if (OperatingSystem.IsWindows())
            Assert.AreEqual(SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.Windows, detected);
        else if (OperatingSystem.IsMacOS())
            Assert.AreEqual(SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.MacOs, detected);
        else if (OperatingSystem.IsLinux())
            Assert.AreEqual(SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.Linux, detected);
        else
            Assert.AreEqual(SystemUpstreamProxyResolverFactory.UpstreamResolverPlatform.Environment, detected);
    }

    [TestMethod]
    public void Factory_CreateFromEnvironment_IsTheEnvironmentResolver()
    {
        using var resolver = SystemUpstreamProxyResolverFactory.CreateFromEnvironment(() => []);
        Assert.IsInstanceOfType<EnvironmentUpstreamProxyResolver>(resolver);
        Assert.AreEqual(SystemProxySource.Environment, resolver.Source);
    }

    [TestMethod]
    public void Factory_Create_RejectsANullPortProvider()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            SystemUpstreamProxyResolverFactory.Create(null!));
    }
}

[TestClass]
public class UpstreamFailoverStateTests
{
    [TestMethod]
    public void Cursor_AdvancesToTheNextCandidateAndStopsAtTheLast()
    {
        var state = new UpstreamFailoverState(new List<SystemProxyCandidate>
        {
            SystemProxyCandidate.Create("a", 80),
            SystemProxyCandidate.Create("b", 8080),
            SystemProxyCandidate.Direct,
        });

        Assert.AreEqual("a", state.Current.HostName);
        Assert.IsTrue(state.HasNext);

        Assert.AreEqual("b", state.Next()!.HostName);
        Assert.AreEqual("b", state.Current.HostName);
        Assert.AreEqual(1, state.Attempts);

        Assert.IsTrue(state.Next()!.IsDirect);
        Assert.IsFalse(state.HasNext, "The terminal DIRECT is the last candidate.");
        Assert.IsNull(state.Next());
    }

    [TestMethod]
    public void Cursor_EmptyList_IsASingleDirect()
    {
        var state = new UpstreamFailoverState([]);
        Assert.AreEqual(1, state.Candidates.Count);
        Assert.IsTrue(state.Current.IsDirect);
        Assert.IsFalse(state.HasNext);
        Assert.IsNull(state.Next());
    }

    [TestMethod]
    public void Cursor_NullList_IsRejected()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new UpstreamFailoverState(null!));
    }
}

[TestClass]
public class TcpConnectionFactoryFailoverTests
{
    [TestMethod]
    public void HasRemainingFailoverCandidate_MatchesTheAttemptThatFailed()
    {
        var state = new UpstreamFailoverState(new List<SystemProxyCandidate>
        {
            SystemProxyCandidate.Create("a", 80),
            SystemProxyCandidate.Direct,
        });

        Assert.IsTrue(Titanium.Web.Proxy.Network.Tcp.TcpConnectionFactory.HasRemainingFailoverCandidate(
            state, new Models.ExternalProxy("a", 80) { ProxyType = Models.ExternalProxyType.Http }));
        Assert.IsFalse(Titanium.Web.Proxy.Network.Tcp.TcpConnectionFactory.HasRemainingFailoverCandidate(
            state, new Models.ExternalProxy("other", 80) { ProxyType = Models.ExternalProxyType.Http }),
            "An attempt that is not the plan's current candidate must not advance the plan.");
    }

    [TestMethod]
    public void HasRemainingFailoverCandidate_LastCandidate_HasNoNext()
    {
        var state = new UpstreamFailoverState(new List<SystemProxyCandidate> { SystemProxyCandidate.Direct });
        Assert.IsFalse(Titanium.Web.Proxy.Network.Tcp.TcpConnectionFactory.HasRemainingFailoverCandidate(
            state, attempted: null));
    }

    [TestMethod]
    public void HasRemainingFailoverCandidate_DirectCandidateMatchesANullAttempt()
    {
        var candidate = new UpstreamFailoverState(new List<SystemProxyCandidate>
        {
            SystemProxyCandidate.Direct,
            SystemProxyCandidate.Create("b", 8080),
        });

        Assert.IsTrue(Titanium.Web.Proxy.Network.Tcp.TcpConnectionFactory.HasRemainingFailoverCandidate(
            candidate, attempted: null));
    }
}
