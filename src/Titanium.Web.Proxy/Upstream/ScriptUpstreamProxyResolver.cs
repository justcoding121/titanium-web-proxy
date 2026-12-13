using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Resolves upstream proxies from a proxy auto-configuration script the caller supplied through
///     <see cref="ProxyServer.UpstreamProxyConfigurationScript" />, or from a discovered WPAD script.
///     <para>
///         The script is evaluated in the sandboxed <see cref="PacScriptEvaluator" />, so a faulty script
///         degrades to <c>DIRECT</c> instead of failing the request.
///     </para>
/// </summary>
internal sealed class ScriptUpstreamProxyResolver : ISystemUpstreamProxyResolver
{
    private readonly Uri? scriptUri;
    private readonly Func<IReadOnlyList<string>>? discoveredScripts;
    private readonly TimeSpan? scriptTimeout;
    private PacScriptEvaluator? evaluator;
    private bool disposed;

    /// <summary>Creates a resolver over a fixed script URI.</summary>
    /// <param name="scriptUri">The script URI.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    /// <param name="scriptTimeout">Overrides the download timeout.</param>
    public ScriptUpstreamProxyResolver(Uri scriptUri, Func<IReadOnlyList<int>> ownPorts,
        TimeSpan? scriptTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(scriptUri);
        ArgumentNullException.ThrowIfNull(ownPorts);
        this.scriptUri = scriptUri;
        this.scriptTimeout = scriptTimeout;
        OwnPorts = ownPorts;
    }

    /// <summary>Creates a resolver over a fixed script URI with no loop-avoidance ports.</summary>
    /// <param name="scriptUri">The script URI.</param>
    public ScriptUpstreamProxyResolver(Uri scriptUri)
    {
        ArgumentNullException.ThrowIfNull(scriptUri);
        this.scriptUri = scriptUri;
        OwnPorts = () => Array.Empty<int>();
    }

    /// <summary>Creates a resolver over already-discovered script text (WPAD).</summary>
    /// <param name="scriptText">The script text.</param>
    /// <param name="ownPorts">Returns the ports this proxy listens on, for loop avoidance.</param>
    public ScriptUpstreamProxyResolver(string scriptText, Func<IReadOnlyList<int>> ownPorts)
    {
        ArgumentNullException.ThrowIfNull(scriptText);
        ArgumentNullException.ThrowIfNull(ownPorts);
        discoveredScripts = () => [scriptText];
        OwnPorts = ownPorts;
    }

    /// <summary>Creates a resolver over already-discovered script text (WPAD) with no loop-avoidance ports.</summary>
    /// <param name="scriptText">The script text.</param>
    public ScriptUpstreamProxyResolver(string scriptText)
    {
        ArgumentNullException.ThrowIfNull(scriptText);
        discoveredScripts = () => [scriptText];
        OwnPorts = () => Array.Empty<int>();
    }

    /// <inheritdoc />
    public SystemProxySource Source => scriptUri is null ? SystemProxySource.Wpad : SystemProxySource.PacScript;

    /// <inheritdoc />
    public bool UsesScript => true;

    /// <summary>The script URI, or <see langword="null" /> when the script came from discovery.</summary>
    public Uri? ScriptUri => scriptUri;

    /// <summary>The ports this proxy listens on, for loop avoidance.</summary>
    public Func<IReadOnlyList<int>> OwnPorts { get; }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveAsync(Uri destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var evaluatorInstance = await EnsureEvaluatorAsync(cancellationToken).ConfigureAwait(false);
        if (evaluatorInstance is null) return [SystemProxyCandidate.Direct];

        IReadOnlyList<SystemProxyCandidate> candidates;
        try
        {
            candidates = evaluatorInstance.EvaluatePlan(destination).Candidates;
        }
        catch (PacScriptException)
        {
            return [SystemProxyCandidate.Direct];
        }

        return FilterSelf(candidates, OwnPorts());
    }

    /// <summary>
    ///     Drops any candidate that names one of this proxy's own listening ports, so a script that
    ///     accidentally names the Inspector cannot make it connect to itself.
    /// </summary>
    /// <param name="candidates">The candidates in decision order.</param>
    /// <param name="ownPorts">The ports this proxy listens on.</param>
    /// <returns>The filtered candidates, always ending with <c>DIRECT</c>.</returns>
    public static IReadOnlyList<SystemProxyCandidate> FilterSelf(IReadOnlyList<SystemProxyCandidate> candidates,
        IReadOnlyList<int> ownPorts)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(ownPorts);

        var result = new List<SystemProxyCandidate>(candidates.Count + 1);
        foreach (var candidate in candidates)
        {
            if (SystemUpstreamProxyResolverBase.IsSelfProxy(candidate, ownPorts)) continue;
            if (candidate.IsDirect && result.Count > 0 && result[^1].IsDirect) continue;
            result.Add(candidate);
        }

        if (result.Count == 0 || !result[^1].IsDirect) result.Add(SystemProxyCandidate.Direct);
        return result;
    }

    private async ValueTask<PacScriptEvaluator?> EnsureEvaluatorAsync(CancellationToken cancellationToken)
    {
        // A disposed resolver never reloads: the caller sees DIRECT rather than a resurrected script.
        if (disposed) return null;

        // A loaded evaluator is cached for the resolver's lifetime, so the script is fetched once.
        if (evaluator is not null) return evaluator;

        if (discoveredScripts is not null)
        {
            var scripts = discoveredScripts();
            if (scripts.Count == 0) return null;
            evaluator = new PacScriptEvaluator(scripts[0]);
            return evaluator;
        }

        if (scriptUri is null) return null;

        try
        {
            evaluator = await PacScriptEvaluator.LoadAsync(scriptUri, scriptTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return evaluator;
        }
        catch (PacScriptException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed) return;
        evaluator = null;
        disposed = true;
    }
}
