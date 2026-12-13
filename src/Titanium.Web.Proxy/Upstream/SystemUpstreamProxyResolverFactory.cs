using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Chooses the upstream-proxy resolver for the current platform.
///     <para>
///         Windows reads WinINet with a machine-wide WinHTTP fallback, macOS reads <c>scutil --proxy</c>,
///         and Linux reads GNOME gsettings, then KDE <c>kioslaverc</c>, then the process environment.
///         Any platform can be overridden by assigning
///         <see cref="ProxyServer.SystemUpstreamProxyResolver" />.
///     </para>
/// </summary>
public static class SystemUpstreamProxyResolverFactory
{
    /// <summary>Creates the resolver for the current platform.</summary>
    /// <param name="ownPorts">Returns the ports this proxy listens on, so a self-referential upstream is skipped.</param>
    /// <param name="platformOverride">
    ///     Forces one platform's resolver, for tests and for embedders that know better than the runtime
    ///     check. <see langword="null" /> uses the real platform.
    /// </param>
    /// <returns>The resolver; never <see langword="null" />.</returns>
    public static ISystemUpstreamProxyResolver Create(Func<IReadOnlyList<int>> ownPorts,
        UpstreamResolverPlatform? platformOverride = null)
    {
        ArgumentNullException.ThrowIfNull(ownPorts);

        var platform = platformOverride ?? Detect();
        return platform switch
        {
            UpstreamResolverPlatform.Windows => new WindowsUpstreamProxyResolver(ownPorts),
            UpstreamResolverPlatform.MacOs => new MacOsUpstreamProxyResolver(ownPorts, null),
            UpstreamResolverPlatform.Linux => new LinuxUpstreamProxyResolver(ownPorts, null),
            UpstreamResolverPlatform.Environment => new EnvironmentUpstreamProxyResolver(ownPorts),
            _ => NullSystemUpstreamProxyResolver.Instance,
        };
    }

    /// <summary>
    ///     The resolver for the current platform, including the environment fallback on a platform with
    ///     no desktop configuration reader.
    /// </summary>
    /// <returns>The detected platform.</returns>
    public static UpstreamResolverPlatform Detect()
    {
        if (RunTime.IsWindows) return UpstreamResolverPlatform.Windows;
        if (RunTime.IsMac) return UpstreamResolverPlatform.MacOs;
        if (RunTime.IsLinux) return UpstreamResolverPlatform.Linux;
        return UpstreamResolverPlatform.Environment;
    }

    /// <summary>
    ///     Reads the environment variables only, with no platform probing. Useful for a container where
    ///     the deployment sets <c>HTTP_PROXY</c> and has no desktop configuration at all.
    /// </summary>
    /// <param name="ownPorts">Returns the ports this proxy listens on.</param>
    /// <returns>The environment resolver.</returns>
    public static ISystemUpstreamProxyResolver CreateFromEnvironment(Func<IReadOnlyList<int>> ownPorts) =>
        new EnvironmentUpstreamProxyResolver(ownPorts);

    /// <summary>OS platform a resolver targets.</summary>
    public enum UpstreamResolverPlatform
    {
        /// <summary>No resolver: every destination goes direct.</summary>
        None = 0,

        /// <summary>WinINet + machine-wide WinHTTP.</summary>
        Windows = 1,

        /// <summary><c>scutil --proxy</c>.</summary>
        MacOs = 2,

        /// <summary>GNOME, KDE, and the environment.</summary>
        Linux = 3,

        /// <summary>Environment variables only.</summary>
        Environment = 4,
    }
}
