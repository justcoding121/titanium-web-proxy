using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Shared resolution pipeline for the platform backends: read a snapshot, decide between a PAC
///     script, WPAD, and the static entries, then drop any candidate that would loop back into one of
///     this proxy's own listeners.
///     <para>
///         The loop guard is the important part. A corporate configuration can legitimately point at the
///         very port this proxy listens on (the Inspector was configured as the system proxy, its own
///         upstream discovery then reads back its own entry, and every request would connect to itself
///         until the stack runs out). Instead of throwing from the connection factory - which turns a
///         misconfiguration into a hard failure for every request - the self-referential candidate is
///         skipped, so the next PAC candidate, or <c>DIRECT</c>, is used.
///     </para>
/// </summary>
internal abstract class SystemUpstreamProxyResolverBase : ISystemUpstreamProxyResolver
{
    private readonly Func<Uri, CancellationToken, ValueTask<SystemProxyConfiguration>> readSnapshot;
    private readonly Func<IReadOnlyList<int>> ownPortsRetriever;
    private readonly TimeSpan? scriptTimeout;
    private PacScriptEvaluator? evaluator;
    private Uri? evaluatorSource;
    private bool disposed;

    /// <summary>Creates the resolver.</summary>
    /// <param name="readSnapshot">Reads the platform configuration; called once per resolution unless cached.</param>
    /// <param name="ownPorts">Returns the TCP ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeoutOverride">Overrides the PAC download timeout.</param>
    protected SystemUpstreamProxyResolverBase(
        Func<Uri, CancellationToken, ValueTask<SystemProxyConfiguration>> readSnapshot,
        Func<IReadOnlyList<int>> ownPorts,
        TimeSpan? scriptTimeoutOverride = null)
    {
        ArgumentNullException.ThrowIfNull(readSnapshot);
        ArgumentNullException.ThrowIfNull(ownPorts);

        this.readSnapshot = readSnapshot;
        ownPortsRetriever = ownPorts;
        scriptTimeout = scriptTimeoutOverride;
    }

    /// <inheritdoc />
    public abstract SystemProxySource Source { get; }

    /// <inheritdoc />
    public bool UsesScript { get; protected set; }

    /// <summary>The last snapshot read, for diagnostics and tests.</summary>
    public SystemProxyConfiguration? LastSnapshot { get; private set; }

    /// <summary>
    ///     When <see langword="true" />, the first snapshot read is reused until
    ///     <see cref="InvalidateSnapshot" /> is called. Platform configuration changes rarely, and a
    ///     per-request registry or process launch is measurable.
    /// </summary>
    protected bool CacheSnapshot { get; set; }

    private SystemProxyConfiguration? cachedSnapshot;

    /// <summary>Drops a cached snapshot so the next resolution re-reads the platform configuration.</summary>
    protected void InvalidateSnapshot() => cachedSnapshot = null;

    /// <summary>
    ///     The sandboxed script evaluator in use, or <see langword="null" /> when the configuration is
    ///     static. Exposed so a caller can inspect the script that governs routing.
    /// </summary>
    public PacScriptEvaluator? ScriptEvaluator => evaluator;

    /// <summary>Reads the platform configuration once; subclasses call this from their resolver factory.</summary>
    /// <param name="destination">The destination URL.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The snapshot; never <see langword="null" />.</returns>
    protected async ValueTask<SystemProxyConfiguration> ReadSnapshotAsync(Uri destination,
        CancellationToken cancellationToken)
    {
        if (CacheSnapshot && cachedSnapshot is not null)
        {
            LastSnapshot = cachedSnapshot;
            return cachedSnapshot;
        }

        var snapshot = await readSnapshot(destination, cancellationToken).ConfigureAwait(false);
        LastSnapshot = snapshot;
        if (CacheSnapshot) cachedSnapshot = snapshot;
        return snapshot;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveAsync(Uri destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);

        SystemProxyConfiguration snapshot;
        try
        {
            snapshot = await ReadSnapshotAsync(destination, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Direct;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException
                                       or UnauthorizedAccessException or System.IO.IOException)
        {
            // Discovery is a convenience, not a precondition: an unreadable configuration means DIRECT.
            return Direct;
        }

        var candidates = await BuildCandidatesAsync(snapshot, destination, cancellationToken)
            .ConfigureAwait(false);

        return FilterSelfProxy(candidates);
    }

    /// <summary>
    ///     Turns one snapshot into ordered candidates. The default implementation handles the static
    ///     entries and the PAC/WPAD script; a subclass overrides it for extra platform behavior.
    /// </summary>
    /// <param name="snapshot">The platform configuration.</param>
    /// <param name="destination">The destination URL.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The candidates, best first; may be empty.</returns>
    protected virtual async ValueTask<IReadOnlyList<SystemProxyCandidate>> BuildCandidatesAsync(
        SystemProxyConfiguration snapshot, Uri destination, CancellationToken cancellationToken)
    {
        if (snapshot.AutoConfigUrl is not null)
        {
            var fromScript = await ResolveFromScriptAsync(snapshot.AutoConfigUrl, destination,
                snapshot.Bypass, cancellationToken).ConfigureAwait(false);
            UsesScript = true;
            if (fromScript.Count > 0) return fromScript;
        }

        if (snapshot.AutoDetect)
        {
            var fromWpad = await ResolveFromWpadAsync(destination, snapshot.Bypass, cancellationToken)
                .ConfigureAwait(false);
            UsesScript = true;
            if (fromWpad.Count > 0) return fromWpad;
        }

        return BuildStaticCandidates(snapshot, destination);
    }

    /// <summary>
    ///     Turns the static entries into candidates, honoring the bypass list and protocol.
    /// </summary>
    /// <param name="snapshot">The platform configuration.</param>
    /// <param name="destination">The destination URL.</param>
    /// <returns>The candidates; empty when the destination is bypassed or nothing is configured.</returns>
    protected virtual IReadOnlyList<SystemProxyCandidate> BuildStaticCandidates(SystemProxyConfiguration snapshot,
        Uri destination)
    {
        var isHttps = IsHttpsDestination(destination);
        var staticProxy = snapshot.FindStatic(isHttps);
        if (staticProxy is null) return Direct;

        var port = GetDestinationPort(destination, isHttps);
        if (snapshot.Bypass.IsBypassed(destination.Host, port)) return Direct;

        return [staticProxy];
    }

    private static bool IsHttpsDestination(Uri destination) =>
        destination.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static int GetDestinationPort(Uri destination, bool isHttps)
    {
        if (!destination.IsDefaultPort) return destination.Port;
        return isHttps ? 443 : 80;
    }

    /// <summary>
    ///     Evaluates the configured script for one destination, skipping it when the destination is
    ///     bypassed or the script cannot be loaded or evaluated.
    /// </summary>
    /// <param name="scriptUri">The script URI.</param>
    /// <param name="destination">The destination URL.</param>
    /// <param name="bypass">The bypass list that governs the script.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The candidates; empty when the script does not apply.</returns>
    protected async ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveFromScriptAsync(Uri scriptUri,
        Uri destination, SystemProxyBypass bypass, CancellationToken cancellationToken)
    {
        var port = GetDestinationPort(destination, IsHttpsDestination(destination));
        if (bypass.IsBypassed(destination.Host, port)) return [];

        var loaded = await EnsureEvaluatorAsync(scriptUri, cancellationToken).ConfigureAwait(false);
        if (loaded is null) return [];

        return EvaluateToCandidates(loaded, destination);
    }

    /// <summary>
    ///     Discovers a script through WPAD and evaluates it.
    /// </summary>
    /// <param name="destination">The destination URL.</param>
    /// <param name="bypass">The bypass list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The candidates; empty when discovery failed.</returns>
    protected async ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveFromWpadAsync(Uri destination,
        SystemProxyBypass bypass, CancellationToken cancellationToken)
    {
        var port = GetDestinationPort(destination, IsHttpsDestination(destination));
        if (bypass.IsBypassed(destination.Host, port)) return [];

        var client = new WpadDiscoveryClient(timeout: scriptTimeout ?? TimeSpan.FromSeconds(3));
        string? script;
        try
        {
            script = await client.DiscoverAsync(destination.Host, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(script)) return [];

        return EvaluateScriptText(script, destination);
    }

    /// <summary>Evaluates script text (already downloaded) into candidates, reporting nothing on fault.</summary>
    /// <param name="script">The script text.</param>
    /// <param name="destination">The destination URL.</param>
    /// <returns>The candidates, or an empty list when the script faults.</returns>
    protected static IReadOnlyList<SystemProxyCandidate> EvaluateScriptText(string script, Uri destination)
    {
        try
        {
            var evaluator = new PacScriptEvaluator(script);
            return EvaluateToCandidates(evaluator, destination);
        }
        catch (PacScriptException)
        {
            return [];
        }
    }

    private static IReadOnlyList<SystemProxyCandidate> EvaluateToCandidates(PacScriptEvaluator script,
        Uri destination)
    {
        try
        {
            var plan = script.EvaluatePlan(destination);
            return plan.Candidates;
        }
        catch (PacScriptException)
        {
            return [];
        }
    }

    private async ValueTask<PacScriptEvaluator?> EnsureEvaluatorAsync(Uri scriptUri,
        CancellationToken cancellationToken)
    {
        if (evaluator is not null && evaluatorSource == scriptUri) return evaluator;

        try
        {
            var loaded = await PacScriptEvaluator.LoadAsync(scriptUri, scriptTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            evaluator = loaded;
            evaluatorSource = scriptUri;
            return loaded;
        }
        catch (PacScriptException)
        {
            // A script that cannot be fetched or parsed must not fail the request: fall through to the
            // caller's next option (the static entries, then DIRECT).
            evaluator = null;
            evaluatorSource = null;
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Drops any candidate that names one of this proxy's own listening ports on a local address, and
    ///     appends <c>DIRECT</c> so the request still has a route.
    /// </summary>
    /// <param name="candidates">The candidates in decision order.</param>
    /// <returns>The candidates with self-references removed; always ends with <c>DIRECT</c>.</returns>
    protected IReadOnlyList<SystemProxyCandidate> FilterSelfProxy(IReadOnlyList<SystemProxyCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0) return Direct;

        var ownPorts = ownPortsRetriever();
        var filtered = new List<SystemProxyCandidate>(candidates.Count);
        var skipped = false;
        foreach (var candidate in candidates)
        {
            if (skipped && candidate.IsDirect)
            {
                // Avoid emitting two consecutive DIRECT entries after a skip.
                continue;
            }

            if (IsSelfProxy(candidate, ownPorts))
            {
                skipped = true;
                continue;
            }

            filtered.Add(candidate);
            skipped = false;
        }

        if (filtered.Count == 0 || !filtered[^1].IsDirect) filtered.Add(SystemProxyCandidate.Direct);

        return filtered;
    }

    /// <summary>
    ///     True when <paramref name="candidate" /> points at one of this proxy's own listeners.
    /// </summary>
    /// <param name="candidate">The candidate.</param>
    /// <param name="ownPorts">The ports this proxy listens on.</param>
    /// <returns><see langword="true" /> when using it would loop back into this proxy.</returns>
    public static bool IsSelfProxy(SystemProxyCandidate candidate, IReadOnlyList<int> ownPorts)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(ownPorts);
        if (candidate.IsDirect) return false;
        if (ownPorts.Count == 0) return false;

        var portMatches = false;
        foreach (var port in ownPorts)
        {
            if (port != candidate.Port) continue;
            portMatches = true;
            break;
        }

        return portMatches && IsLocalHost(candidate.HostName);
    }

    /// <summary>
    ///     True when a host name or address literal denotes this machine without a DNS lookup: loopback,
    ///     the wildcard addresses, <c>localhost</c>, or the machine's own name.
    /// </summary>
    /// <param name="host">The host.</param>
    /// <returns><see langword="true" /> for a local host.</returns>
    public static bool IsLocalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        var value = host.Trim().Trim('[', ']');
        if (value.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;

        if (IPAddress.TryParse(value, out var address))
        {
            if (IPAddress.IsLoopback(address)) return true;
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
            return Helpers.NetworkHelper.IsLocalIpAddress(address);
        }

        // Only a name that looks like a local machine name is considered, so a corporate "proxy" host
        // is never misclassified by a reverse-DNS round trip on this path.
        if (value.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return value.Equals(Environment.MachineName + "." + GetDomainSuffix(), StringComparison.OrdinalIgnoreCase);
    }

    private static string GetDomainSuffix()
    {
        try
        {
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>Releases a cached script evaluator.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases resources.</summary>
    /// <param name="disposing">True during a deterministic dispose.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposed) return;
        if (disposing)
        {
            evaluator = null;
            evaluatorSource = null;
        }

        disposed = true;
    }

    private static readonly SystemProxyCandidate[] Direct = [SystemProxyCandidate.Direct];
}
