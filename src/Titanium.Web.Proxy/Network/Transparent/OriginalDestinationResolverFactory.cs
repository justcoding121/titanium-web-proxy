using System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Network.Transparent;

/// <summary>
///     Chooses the transparent-redirect resolver for the current platform.
///     <para>
///         Linux reads the connection's NAT state (<c>SO_ORIGINAL_DST</c>), macOS asks the packet filter
///         (<c>DIOCNATLOOK</c>), and Windows has no equivalent kernel contract here - a Windows deployment
///         supplies its own <see cref="IOriginalDestinationResolver" /> from its redirect driver, so this
///         factory returns <see langword="null" /> there rather than pretending to guess.
///     </para>
/// </summary>
public static class OriginalDestinationResolverFactory
{
    /// <summary>The platform a resolver targets.</summary>
    public enum ResolverPlatform
    {
        /// <summary>Windows: no built-in resolver; the operator supplies one.</summary>
        Windows = 0,

        /// <summary>Linux: NAT state via <c>SO_ORIGINAL_DST</c>.</summary>
        Linux = 1,

        /// <summary>macOS: packet filter NAT lookup.</summary>
        MacOs = 2,
    }

    /// <summary>Creates the resolver for the current platform, or <see langword="null" /> on Windows.</summary>
    /// <param name="platformOverride">Forces one platform, for tests.</param>
    /// <returns>The resolver, or <see langword="null" /> when the platform has none.</returns>
    public static IOriginalDestinationResolver? Create(ResolverPlatform? platformOverride = null)
    {
        var platform = platformOverride ?? Detect();
        return platform switch
        {
            ResolverPlatform.Linux => new LinuxOriginalDestinationResolver(),
            ResolverPlatform.MacOs => new MacOsPfOriginalDestinationResolver(),
            _ => null,
        };
    }

    /// <summary>Detects the platform of the running process.</summary>
    /// <returns>The detected platform.</returns>
    public static ResolverPlatform Detect()
    {
        if (OperatingSystem.IsMacOS()) return ResolverPlatform.MacOs;
        if (OperatingSystem.IsLinux()) return ResolverPlatform.Linux;
        return ResolverPlatform.Windows;
    }

    /// <summary>
    ///     True when this process can use the platform's resolver without extra privilege. On Linux,
    ///     reading a redirected TCP socket needs none; on macOS the packet filter device needs root.
    /// </summary>
    /// <param name="logger">Optional logger that explains a false result once.</param>
    /// <param name="platformOverride">Forces one platform, for tests.</param>
    /// <returns><see langword="true" /> when a resolver exists and is usable.</returns>
    public static bool IsAvailable(ILogger? logger = null, ResolverPlatform? platformOverride = null)
    {
        var platform = platformOverride ?? Detect();
        switch (platform)
        {
            case ResolverPlatform.Linux:
                return true;
            case ResolverPlatform.MacOs:
            {
                var available = MacOsPfOriginalDestinationResolver.HasNatLookPrivilege();
                if (!available)
                {
                    (logger ?? NullLogger.Instance).LogInformation(
                        "macOS transparent interception needs root to read /dev/pf; a TCP listener that " +
                        "requires the original destination will fall back to ForwardHost/ForwardPort.");
                }

                return available;
            }

            default:
                return false;
        }
    }

    /// <summary>
    ///     Wires the platform resolver onto a transparent endpoint when it is available, leaving an
    ///     explicitly assigned resolver untouched.
    /// </summary>
    /// <param name="endPoint">The endpoint to configure.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="platformOverride">Forces one platform, for tests.</param>
    /// <returns><see langword="true" /> when a resolver was assigned.</returns>
    public static bool TryAssign(Models.TransparentBaseProxyEndPoint endPoint, ILogger? logger = null,
        ResolverPlatform? platformOverride = null)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        if (endPoint.OriginalDestinationResolver is not null) return false;

        var resolver = Create(platformOverride);
        if (resolver is null) return false;

        endPoint.OriginalDestinationResolver = resolver;
        return true;
    }
}
