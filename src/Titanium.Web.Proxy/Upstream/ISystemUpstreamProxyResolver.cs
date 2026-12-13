using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Discovers the upstream proxy an operating system is configured to use, and answers, per
///     destination, which ordered candidates this proxy should try.
/// </summary>
public interface ISystemUpstreamProxyResolver : IDisposable
{
    /// <summary>Where the current configuration came from, for diagnostics.</summary>
    SystemProxySource Source { get; }

    /// <summary>
    ///     True when the configuration names a proxy auto-configuration script or enables WPAD
    ///     discovery, so the answer depends on the destination rather than on a fixed proxy.
    /// </summary>
    bool UsesScript { get; }

    /// <summary>
    ///     The ordered candidates for one destination, best first. Always ends with
    ///     <see cref="SystemProxyCandidate.Direct" />.
    /// </summary>
    /// <param name="destination">The destination URL the proxy is about to fetch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The candidates; a single <see cref="SystemProxyCandidate.Direct" /> when nothing applies.</returns>
    ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveAsync(Uri destination,
        CancellationToken cancellationToken);
}

/// <summary>
///     Answers that no upstream proxy is configured. Used on platforms with no readable configuration
///     and as the fallback when a platform reader throws.
/// </summary>
public sealed class NullSystemUpstreamProxyResolver : ISystemUpstreamProxyResolver
{
    /// <summary>A shared instance; the type holds no state.</summary>
    public static NullSystemUpstreamProxyResolver Instance { get; } = new();

    /// <inheritdoc />
    public SystemProxySource Source => SystemProxySource.Unknown;

    /// <inheritdoc />
    public bool UsesScript => false;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveAsync(Uri destination,
        CancellationToken cancellationToken)
    {
        _ = destination;
        _ = cancellationToken;
        return new ValueTask<IReadOnlyList<SystemProxyCandidate>>(DirectOnly);
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private static readonly SystemProxyCandidate[] DirectOnly = [SystemProxyCandidate.Direct];
}
