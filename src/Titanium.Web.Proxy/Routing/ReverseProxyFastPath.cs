using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Routing;

/// <summary>
/// Helpers for terminate-lite eligibility when a route table is ForwardHost-equivalent.
/// </summary>
public static class ReverseProxyFastPath
{
    /// <summary>
    /// True when routes/clusters describe a single sticky destination equal to the endpoint ForwardHost:port.
    /// </summary>
    public static bool IsForwardHostEquivalent(
        IReadOnlyList<RouteConfig>? routes,
        ImmutableClusterSnapshot? snapshot,
        string? forwardHost,
        int forwardPort) =>
        IsForwardHostEquivalent(routes, snapshot, forwardHost, forwardPort, checkOriginScheme: false, forwardCleartext: false);

    /// <summary>
    ///     When <paramref name="checkOriginScheme"/> is set, a cleartext forward requires a cleartext destination
    ///     and a TLS forward requires <c>UseHttps</c>. The public helper has no listener, so it skips this.
    /// </summary>
    private static bool IsForwardHostEquivalent(
        IReadOnlyList<RouteConfig>? routes,
        ImmutableClusterSnapshot? snapshot,
        string? forwardHost,
        int forwardPort,
        bool checkOriginScheme,
        bool forwardCleartext)
    {
        if (string.IsNullOrEmpty(forwardHost) || routes is null || routes.Count != 1 || snapshot is null)
        {
            return false;
        }

        var route = routes[0];
        if (RouteHasExtraBehavior(route) || !RouteMatcher.IsUnconstrained(route.Match))
        {
            return false;
        }

        if (!snapshot.Clusters.TryGetValue(route.ClusterId, out var cluster) || cluster.Destinations.Count != 1)
        {
            return false;
        }

        if (ClusterHasExtraBehavior(cluster))
        {
            return false;
        }

        var dest = cluster.Destinations[0];
        return !DestinationHasExtraBehavior(dest) &&
            DestinationAcceptsForward(dest, snapshot, forwardHost, forwardPort, checkOriginScheme, forwardCleartext);
    }

    private static bool DestinationAcceptsForward(
        DestinationConfig dest,
        ImmutableClusterSnapshot snapshot,
        string forwardHost,
        int forwardPort,
        bool checkOriginScheme,
        bool forwardCleartext)
    {
        if (snapshot.DestinationStates.TryGetValue(dest.Id, out var state) &&
            state is not DestinationState.Healthy)
        {
            return false;
        }

        var port = dest.Port;
        if (port == 0)
        {
            port = dest.UseHttps ? 443 : 80;
        }
        if (checkOriginScheme && dest.UseHttps == forwardCleartext)
        {
            // Cleartext forward with an https destination, or TLS forward with a cleartext destination.
            return false;
        }

        return string.Equals(dest.Address, forwardHost, StringComparison.OrdinalIgnoreCase) &&
               port == forwardPort;
    }

    /// <summary>
    /// Cached form of <see cref="IsForwardHostEquivalent"/>. The slot lives on the listener endpoint
    /// so two listeners with different forward targets do not thrash one shared cache.
    /// </summary>
    internal static bool IsForwardHostEquivalentCached(
        ProxyEndPoint endPoint,
        IReadOnlyList<RouteConfig>? routes,
        ImmutableClusterSnapshot? snapshot,
        string? forwardHost,
        int forwardPort)
    {
        var forwardCleartext = endPoint is TransparentBaseProxyEndPoint transparent && transparent.ForwardCleartext;
        var cache = endPoint.ForwardHostEquivalence;
        if (cache is not null &&
            ReferenceEquals(cache.Routes, routes) &&
            ReferenceEquals(cache.Snapshot, snapshot) &&
            cache.Port == forwardPort &&
            cache.ForwardCleartext == forwardCleartext &&
            string.Equals(cache.Host, forwardHost, StringComparison.Ordinal))
        {
            return cache.Result;
        }

        var result = IsForwardHostEquivalent(
            routes, snapshot, forwardHost, forwardPort, checkOriginScheme: true, forwardCleartext);
        endPoint.ForwardHostEquivalence = new ForwardHostEquivalenceCache
        {
            Routes = routes,
            Snapshot = snapshot,
            Host = forwardHost,
            Port = forwardPort,
            ForwardCleartext = forwardCleartext,
            Result = result,
        };
        return result;
    }

    internal static bool RequiresPerRequestDispatch(ReverseProxyOptions? options, ProxyEndPoint endPoint)
    {
        if (options?.Routes is not { Count: > 0 } routes)
        {
            return false;
        }

        // The session-less H3 path never evaluates route policies, so a policy forces per-request dispatch.
        if (options.Policies is { Count: > 0 } && RoutePolicies.AnyRouteUsesPolicies(options))
        {
            return true;
        }

        // Plugins also need the session, which that path does not have.
        if (options.HasRoutePlugins || options.HasScriptHooks)
        {
            return true;
        }

        if (endPoint is TransparentBaseProxyEndPoint { ForwardHost.Length: > 0 } transparent)
        {
            return !IsForwardHostEquivalentCached(
                endPoint,
                routes,
                options.ClusterManager?.Snapshot,
                transparent.ForwardHost,
                transparent.ForwardPort ?? 80);
        }

        return true;
    }

    private static bool RouteHasExtraBehavior(RouteConfig route) =>
        route.Transforms is { Count: > 0 } || route.Limits is not null || route.Retry is { Attempts: > 0 } ||
        route.Redirect is not null || route.DirectResponse is not null ||
        route.Clusters is { Count: > 0 } || route.Mirror is not null || route.ErrorPages is { Count: > 0 } ||
        route.GrpcWeb || route.Middleware is { Count: > 0 };

    private static bool ClusterHasExtraBehavior(ClusterConfig cluster) =>
        cluster.Retry is { Attempts: > 0 } || cluster.Queue is not null || cluster.SlowStartSeconds > 0 ||
        cluster.SessionAffinity is not null || cluster.HashKey is not null ||
        !string.IsNullOrEmpty(cluster.LoadBalancingPolicy) ||
        !string.IsNullOrEmpty(cluster.HttpClient?.ConnectionKey) ||
        cluster.HealthCheck?.Passive is { Enabled: true };

    private static bool DestinationHasExtraBehavior(DestinationConfig dest) =>
        dest.MaxConcurrentRequests is not null || dest.Priority != 0 || dest.Backup || dest.SlowStartSeconds > 0 ||
        dest.DnsRefreshSeconds > 0 || dest.UseDestinationHost;

    /// <summary>
    ///     True when one unconstrained route points at a cluster the session-less picker can serve.
    ///     Session affinity, retries, queues, and unsupported transforms stay on the full session path.
    /// </summary>
    internal static bool IsFlatDispatchable(ReverseProxyOptions? options) =>
        TryGetFlatCluster(options, out _, out _);

    internal static bool TryGetFlatCluster(
        ReverseProxyOptions? options,
        out RouteConfig route,
        out ClusterConfig cluster)
    {
        route = null!;
        cluster = null!;
        if (options?.Routes is not { Count: 1 } routes)
            return false;

        var candidate = routes[0];
        if (candidate.Match is null || !RouteMatcher.IsUnconstrained(candidate.Match) || !RouteAllowsFlat(candidate))
            return false;

        var snapshot = options.ClusterManager?.Snapshot;
        if (snapshot is null || !snapshot.Clusters.TryGetValue(candidate.ClusterId, out var found) || !ClusterAllowsFlat(found))
            return false;

        route = candidate;
        cluster = found;
        return true;
    }

    /// <summary>
    ///     Picks a healthy destination. A single eligible destination is returned without touching
    ///     <paramref name="roundRobin"/>. Null when every destination is ineligible or the algorithm is not session-less.
    /// </summary>
    internal static DestinationConfig? SelectFlatDestination(
        ClusterConfig cluster,
        ImmutableClusterSnapshot snapshot,
        Func<string, long>? activeRequests,
        ref int roundRobin) =>
        SelectFlatCore(cluster, snapshot, activeRequests, inFlight: null, ref roundRobin);

    /// <summary>
    ///     Least-requests lookup against a live map. Passing the dictionary avoids a capturing delegate
    ///     on the per-request pick.
    /// </summary>
    internal static DestinationConfig? SelectFlatInFlight(
        ClusterConfig cluster,
        ImmutableClusterSnapshot snapshot,
        ConcurrentDictionary<string, long> inFlight,
        ref int roundRobin) =>
        SelectFlatCore(cluster, snapshot, activeRequests: null, inFlight, ref roundRobin);

    private static DestinationConfig? SelectFlatCore(
        ClusterConfig cluster,
        ImmutableClusterSnapshot snapshot,
        Func<string, long>? activeRequests,
        ConcurrentDictionary<string, long>? inFlight,
        ref int roundRobin)
    {
        Span<int> eligible = stackalloc int[cluster.Destinations.Count];
        var count = 0;
        for (var i = 0; i < cluster.Destinations.Count; i++)
        {
            if (IsFlatEligible(cluster.Destinations[i], snapshot))
                eligible[count++] = i;
        }

        if (count == 0)
            return null;
        if (count == 1)
            return cluster.Destinations[eligible[0]];

        return cluster.Algorithm switch
        {
            LoadBalanceAlgorithm.Random => PickWeighted(cluster, eligible.Slice(0, count), Random.Shared.Next(WeightSum(cluster, eligible.Slice(0, count)))),
            LoadBalanceAlgorithm.LeastRequests => inFlight != null
                ? PickLeastRequests(cluster, eligible.Slice(0, count), inFlight)
                : PickLeastRequests(cluster, eligible.Slice(0, count), activeRequests),
            LoadBalanceAlgorithm.RoundRobin => PickWeighted(
                cluster,
                eligible.Slice(0, count),
                (int)((uint)Interlocked.Increment(ref roundRobin) % (uint)WeightSum(cluster, eligible.Slice(0, count)))),
            _ => null,
        };
    }

    private static bool RouteAllowsFlat(RouteConfig route) =>
        route.Limits is null && route.Retry is not { Attempts: > 0 } && route.Redirect is null &&
        route.DirectResponse is null && route.Clusters is not { Count: > 0 } && route.Mirror is null &&
        route.ErrorPages is not { Count: > 0 } && !route.GrpcWeb && route.Middleware is not { Count: > 0 } &&
        route.Policies is not { Count: > 0 } && route.Compression is null &&
        string.IsNullOrEmpty(route.SplitOverrideHeader) && string.IsNullOrEmpty(route.SplitOverrideCookie) &&
        FlatWirePlan.TransformsAreFlat(route.Transforms);

    private static bool ClusterAllowsFlat(ClusterConfig cluster)
    {
        if (cluster.Destinations.Count < 1)
            return false;
        if (cluster.Retry is { Attempts: > 0 } || cluster.Queue is not null || cluster.SlowStartSeconds > 0)
            return false;
        if (cluster.SessionAffinity is not null || cluster.HashKey is not null || cluster.ZoneAware is not null)
            return false;
        if (!string.IsNullOrEmpty(cluster.LoadBalancingPolicy) || !string.IsNullOrEmpty(cluster.HttpClient?.ConnectionKey))
            return false;
        if (cluster.HealthCheck?.Passive is { Enabled: true })
            return false;
        if (!string.IsNullOrEmpty(cluster.AffinityCookie) || !string.IsNullOrEmpty(cluster.AffinityHeader))
            return false;
        if (cluster.Algorithm is not (LoadBalanceAlgorithm.RoundRobin or LoadBalanceAlgorithm.Random or LoadBalanceAlgorithm.LeastRequests))
            return false;

        for (var i = 0; i < cluster.Destinations.Count; i++)
        {
            var dest = cluster.Destinations[i];
            if (dest.MaxConcurrentRequests is not null || dest.Priority != 0 || dest.Backup ||
                dest.SlowStartSeconds > 0 || dest.DnsRefreshSeconds > 0)
                return false;
        }

        return true;
    }

    private static bool IsFlatEligible(DestinationConfig dest, ImmutableClusterSnapshot snapshot)
    {
        if (!snapshot.DestinationStates.TryGetValue(dest.Id, out var state))
            return true;
        return state == DestinationState.Healthy;
    }

    private static int WeightSum(ClusterConfig cluster, ReadOnlySpan<int> eligible)
    {
        var total = 0;
        for (var i = 0; i < eligible.Length; i++)
            total += WeightOf(cluster.Destinations[eligible[i]]);
        return total;
    }

    private static DestinationConfig PickWeighted(ClusterConfig cluster, ReadOnlySpan<int> eligible, int slot)
    {
        var cursor = 0;
        for (var i = 0; i < eligible.Length; i++)
        {
            var dest = cluster.Destinations[eligible[i]];
            cursor += WeightOf(dest);
            if (slot < cursor)
                return dest;
        }

        return cluster.Destinations[eligible[0]];
    }

    private static DestinationConfig PickLeastRequests(
        ClusterConfig cluster,
        ReadOnlySpan<int> eligible,
        Func<string, long>? activeRequests)
    {
        var best = cluster.Destinations[eligible[0]];
        var bestCount = activeRequests?.Invoke(best.Id) ?? 0;
        var bestWeight = WeightOf(best);
        for (var i = 1; i < eligible.Length; i++)
        {
            var dest = cluster.Destinations[eligible[i]];
            var count = activeRequests?.Invoke(dest.Id) ?? 0;
            var weight = WeightOf(dest);
            if (count * bestWeight < bestCount * weight)
            {
                best = dest;
                bestCount = count;
                bestWeight = weight;
            }
        }

        return best;
    }

    private static DestinationConfig PickLeastRequests(
        ClusterConfig cluster,
        ReadOnlySpan<int> eligible,
        ConcurrentDictionary<string, long> inFlight)
    {
        var best = cluster.Destinations[eligible[0]];
        var bestCount = inFlight.TryGetValue(best.Id, out var first) ? first : 0L;
        var bestWeight = WeightOf(best);
        for (var i = 1; i < eligible.Length; i++)
        {
            var dest = cluster.Destinations[eligible[i]];
            var count = inFlight.TryGetValue(dest.Id, out var next) ? next : 0L;
            var weight = WeightOf(dest);
            if (count * bestWeight < bestCount * weight)
            {
                best = dest;
                bestCount = count;
                bestWeight = weight;
            }
        }

        return best;
    }

    private static int WeightOf(DestinationConfig dest) => dest.Weight < 1 ? 1 : dest.Weight;
}

internal sealed class ForwardHostEquivalenceCache
{
    public IReadOnlyList<RouteConfig>? Routes { get; init; }
    public ImmutableClusterSnapshot? Snapshot { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; }
    public bool ForwardCleartext { get; init; }
    public bool Result { get; init; }
}
