using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Windows upstream discovery: WinINet current-user configuration with a machine-wide WinHTTP
///     fallback.
///     <para>
///         The snapshot is read once per resolver and reused, because Internet Options changes are rare
///         and a per-request registry/interop round trip is measurable. <see cref="RefreshAsync" /> is
///         available for a caller that wants to re-read after a configuration change.
///     </para>
/// </summary>
internal sealed class WindowsUpstreamProxyResolver : SystemUpstreamProxyResolverBase
{
    private readonly SemaphoreSlim refreshLock = new(1, 1);

    /// <summary>Creates a Windows resolver over the real WinINet configuration.</summary>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    public WindowsUpstreamProxyResolver(Func<IReadOnlyList<int>> ownPorts)
        : this(ReadPlatformConfiguration, ownPorts)
    {
    }

    /// <summary>Creates a Windows resolver over a supplied reader, for tests and for embedders.</summary>
    /// <param name="read">Reads the platform configuration.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeout">Overrides the PAC download timeout.</param>
    public WindowsUpstreamProxyResolver(Func<SystemProxyConfiguration> read, Func<IReadOnlyList<int>> ownPorts,
        TimeSpan? scriptTimeout = null)
        : base((_, _) => new ValueTask<SystemProxyConfiguration>(read()), ownPorts, scriptTimeout)
    {
        ArgumentNullException.ThrowIfNull(read);
        Source = SystemProxySource.WindowsWinInet;
        CacheSnapshot = true;
    }

    /// <inheritdoc />
    public override SystemProxySource Source { get; }

    /// <summary>
    ///     Re-reads the platform configuration, so a later resolution sees the current setting.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the cached snapshot has been dropped.</returns>
    public async ValueTask RefreshAsync(CancellationToken cancellationToken)
    {
        await refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InvalidateSnapshot();
        }
        finally
        {
            refreshLock.Release();
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing) refreshLock.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>
    ///     Reads the platform configuration, tolerating a runtime that has no WinINet (a non-Windows host
    ///     that forced this resolver, for example in a test).
    /// </summary>
    /// <returns>The settings; empty when the platform has no WinINet.</returns>
    private static SystemProxyConfiguration ReadPlatformConfiguration()
    {
        if (!OperatingSystem.IsWindows()) return new SystemProxyConfiguration
        {
            Source = SystemProxySource.WindowsWinInet,
        };

        return WinInetProxyConfigurationReader.Read();
    }
}

/// <summary>
///     macOS upstream discovery over <c>scutil --proxy</c>.
///     <para>
///         The snapshot is read once and reused; CFNetwork's effective configuration changes rarely, and
///         a per-request <c>scutil</c> launch would cost tens of milliseconds.
///     </para>
/// </summary>
internal sealed class MacOsUpstreamProxyResolver : SystemUpstreamProxyResolverBase
{
    /// <summary>Creates a macOS resolver over the real <c>scutil</c> output.</summary>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeout">Overrides the PAC download timeout.</param>
    public MacOsUpstreamProxyResolver(Func<IReadOnlyList<int>> ownPorts, TimeSpan? scriptTimeout)
        : this(() => MacOsProxyConfigurationReader.Read(), ownPorts, scriptTimeout)
    {
    }

    /// <summary>Creates a macOS resolver over the real <c>scutil</c> output with no loop-avoidance ports.</summary>
    public MacOsUpstreamProxyResolver()
        : this(() => MacOsProxyConfigurationReader.Read(), null, null)
    {
    }

    /// <summary>Creates a macOS resolver with a supplied command runner, for tests.</summary>
    /// <param name="runner">Runs <c>scutil</c>.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    internal MacOsUpstreamProxyResolver(Helpers.IProcessRunner runner, Func<IReadOnlyList<int>>? ownPorts)
        : this(() => MacOsProxyConfigurationReader.Read(runner), ownPorts, null)
    {
    }

    /// <summary>Creates a macOS resolver over a supplied reader, for tests and for embedders.</summary>
    /// <param name="read">Reads the platform configuration.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeout">Overrides the PAC download timeout.</param>
    internal MacOsUpstreamProxyResolver(Func<SystemProxyConfiguration> read,
        Func<IReadOnlyList<int>>? ownPorts, TimeSpan? scriptTimeout)
        : base((_, _) => new ValueTask<SystemProxyConfiguration>(read()),
            ownPorts ?? (() => Array.Empty<int>()), scriptTimeout)
    {
        ArgumentNullException.ThrowIfNull(read);
        Source = SystemProxySource.MacOs;
        CacheSnapshot = true;
    }

    /// <inheritdoc />
    public override SystemProxySource Source { get; }
}

/// <summary>
///     Linux upstream discovery: GNOME gsettings, then KDE <c>kioslaverc</c>, then the process
///     environment.
///     <para>
///         The order mirrors what desktop applications themselves do: a GNOME session follows
///         <c>org.gnome.system.proxy</c>, a KDE session follows <c>kioslaverc</c>, and the environment
///         variables are the fallback every command-line tool honors.
///     </para>
/// </summary>
internal sealed class LinuxUpstreamProxyResolver : SystemUpstreamProxyResolverBase
{
    /// <summary>Creates a Linux resolver over the real desktop configuration.</summary>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeout">Overrides the PAC download timeout.</param>
    public LinuxUpstreamProxyResolver(Func<IReadOnlyList<int>> ownPorts, TimeSpan? scriptTimeout)
        : this(() => LinuxProxyConfigurationReader.Read(), ownPorts, scriptTimeout)
    {
    }

    /// <summary>Creates a Linux resolver over the real desktop configuration with no loop-avoidance ports.</summary>
    public LinuxUpstreamProxyResolver()
        : this(() => LinuxProxyConfigurationReader.Read(), null, null)
    {
    }

    /// <summary>Creates a Linux resolver with a supplied command runner, for tests.</summary>
    /// <param name="runner">Runs <c>gsettings</c>.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    internal LinuxUpstreamProxyResolver(Helpers.IProcessRunner runner, Func<IReadOnlyList<int>>? ownPorts)
        : this(() => LinuxProxyConfigurationReader.Read(runner), ownPorts, null)
    {
    }

    /// <summary>Creates a Linux resolver over a supplied reader, for tests and for embedders.</summary>
    /// <param name="read">Reads the platform configuration.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeout">Overrides the PAC download timeout.</param>
    internal LinuxUpstreamProxyResolver(Func<SystemProxyConfiguration> read,
        Func<IReadOnlyList<int>>? ownPorts, TimeSpan? scriptTimeout)
        : base((_, _) => new ValueTask<SystemProxyConfiguration>(read()),
            ownPorts ?? (() => Array.Empty<int>()), scriptTimeout)
    {
        ArgumentNullException.ThrowIfNull(read);
        Source = SystemProxySource.Gnome;
        CacheSnapshot = true;
    }

    /// <inheritdoc />
    public override SystemProxySource Source { get; }
}

/// <summary>
///     Environment-variable upstream discovery (<c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>,
///     <c>ALL_PROXY</c>, <c>NO_PROXY</c>), with port-aware, CIDR-aware, and wildcard-aware bypass
///     matching.
/// </summary>
internal sealed class EnvironmentUpstreamProxyResolver : SystemUpstreamProxyResolverBase
{
    /// <summary>Creates an environment resolver over the process environment.</summary>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    public EnvironmentUpstreamProxyResolver(Func<IReadOnlyList<int>> ownPorts)
        : this(EnvironmentProxyParser.Parse, ownPorts)
    {
    }

    /// <summary>Creates an environment resolver over a supplied lookup, for tests and embedders.</summary>
    /// <param name="lookup">Reads one variable; returns <see langword="null" /> when unset.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    public EnvironmentUpstreamProxyResolver(Func<string, string?> lookup, Func<IReadOnlyList<int>> ownPorts)
        : this(() => EnvironmentProxyParser.Parse(lookup), ownPorts)
    {
        ArgumentNullException.ThrowIfNull(lookup);
    }

    /// <summary>Creates an environment resolver over a supplied reader.</summary>
    /// <param name="read">Reads the environment configuration.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    public EnvironmentUpstreamProxyResolver(Func<SystemProxyConfiguration> read, Func<IReadOnlyList<int>> ownPorts)
        : base((_, _) => new ValueTask<SystemProxyConfiguration>(read()), ownPorts)
    {
        ArgumentNullException.ThrowIfNull(read);
        Source = SystemProxySource.Environment;
    }

    /// <inheritdoc />
    public override SystemProxySource Source { get; }

    /// <inheritdoc />
    protected override IReadOnlyList<SystemProxyCandidate> BuildStaticCandidates(
        SystemProxyConfiguration snapshot, Uri destination)
    {
        // no_proxy is matched by NoProxyMatcher rather than by SystemProxyBypass: the two conventions
        // differ on ports and on leading-dot suffix semantics, and NO_PROXY is the stricter one.
        var isHttps = destination.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        int port;
        if (destination.IsDefaultPort) port = isHttps ? 443 : 80;
        else port = destination.Port;

        if (NoProxyMatcher.IsMatch(snapshot.RawBypass, destination.Host, port))
            return [SystemProxyCandidate.Direct];

        var staticProxy = snapshot.FindStatic(isHttps);
        return staticProxy is null ? [SystemProxyCandidate.Direct] : [staticProxy];
    }
}
