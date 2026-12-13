using System;
using System.Collections.Generic;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Per-request cursor over the ordered candidates a system or PAC resolver produced, so a connect
///     failure advances to the next candidate instead of failing the request.
/// </summary>
internal sealed class UpstreamFailoverState
{
    private readonly IReadOnlyList<SystemProxyCandidate> candidates;

    /// <summary>Creates the state over an ordered candidate list.</summary>
    /// <param name="candidates">The candidates in decision order.</param>
    public UpstreamFailoverState(IReadOnlyList<SystemProxyCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        this.candidates = candidates.Count == 0 ? [SystemProxyCandidate.Direct] : candidates;
    }

    /// <summary>The candidates, best first.</summary>
    public IReadOnlyList<SystemProxyCandidate> Candidates => candidates;

    /// <summary>How many candidates have already been attempted.</summary>
    public int Attempts { get; private set; }

    /// <summary>The candidate the current attempt should use.</summary>
    public SystemProxyCandidate Current => candidates[Math.Min(Attempts, candidates.Count - 1)];

    /// <summary>True when another candidate remains after the current one.</summary>
    public bool HasNext => Attempts + 1 < candidates.Count;

    /// <summary>The candidate to use next, or <see langword="null" /> when none remains.</summary>
    public SystemProxyCandidate? Next()
    {
        if (!HasNext) return null;
        Attempts++;
        return Current;
    }
}
