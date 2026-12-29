using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Routing;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Read-only, precomputed snapshot of a listener's reverse-proxy routes for the inline H1 reactor.
///     <para>
///         Only a route whose match is a simple host/path constraint and whose behaviour is a single static
///         destination equal to the listener's forward target is admitted. Anything else — transforms,
///         policies, retries, limits, mirrored or multi-destination clusters, or a matcher shape the shard
///         cannot evaluate without allocating — is default-denied to the session path. A request on a routed
///         inline connection that matches no eligible route hands off untouched, so the session path produces
///         the same 404 or rewrite it would have produced.
///     </para>
/// </summary>
internal sealed class InlineRouteTable
{
    private readonly Entry[] _entries;

    private InlineRouteTable(Entry[] entries, bool hasEligible, bool hasUnmatchable)
    {
        _entries = entries;
        HasEligibleRoute = hasEligible;
        HasUnmatchableRoute = hasUnmatchable;
    }

    /// <summary>True when at least one configured route can be relayed inline.</summary>
    internal bool HasEligibleRoute { get; }

    /// <summary>
    ///     True when a configured route uses a matcher the inline reactor cannot evaluate without resolving strings
    ///     or headers (regex, template, method, header or query constraint). Such a table is denied as a whole.
    /// </summary>
    internal bool HasUnmatchableRoute { get; }

    private sealed class CacheHolder
    {
        public readonly object Gate = new();
        public IReadOnlyList<RouteConfig>? Routes;
        public ImmutableClusterSnapshot? Snapshot;
        public string Host = string.Empty;
        public int Port;
        public bool Cleartext;
        public bool Forwarded;
        public InlineRouteTable? Table;
    }

    private static readonly ConditionalWeakTable<ReverseProxyOptions, CacheHolder> Cache = new();

    /// <summary>
    ///     Returns the cached table for the listener's current routes/cluster snapshot, or <see langword="null" />
    ///     when the server has no reverse-proxy routes (a plain forward listener keeps its existing unrestricted lane).
    ///     The same instance is returned while the configuration is unchanged, so a per-connection check is a reference
    ///     comparison with no allocation.
    /// </summary>
    internal static InlineRouteTable? For(ProxyServer server, TransparentBaseProxyEndPoint endPoint)
    {
        var options = server.ReverseProxy;
        if (options?.Routes is not { Count: > 0 } routes)
        {
            return null;
        }

        var host = endPoint.ForwardHost ?? string.Empty;
        var port = endPoint.ForwardPort ?? (!endPoint.ForwardCleartext ? 443 : 80);
        var snapshot = options.ClusterManager?.Snapshot;
        var forwarded = FlatWirePlan.ForwardedIsActive(server.ForwardedHeaders);
        var holder = Cache.GetOrCreateValue(options);
        lock (holder.Gate)
        {
            if (ReferenceEquals(holder.Routes, routes)
                && ReferenceEquals(holder.Snapshot, snapshot)
                && holder.Port == port
                && holder.Cleartext == endPoint.ForwardCleartext
                && holder.Forwarded == forwarded
                && string.Equals(holder.Host, host, StringComparison.Ordinal))
            {
                return holder.Table;
            }

            var table = Build(routes, snapshot, host, port, endPoint.ForwardCleartext, forwarded);
            holder.Routes = routes;
            holder.Snapshot = snapshot;
            holder.Host = host;
            holder.Port = port;
            holder.Cleartext = endPoint.ForwardCleartext;
            holder.Forwarded = forwarded;
            holder.Table = table;
            return table;
        }
    }

    /// <summary>
    ///     True when the peeked request head matches an inline-eligible route. A head that matches no route, or matches
    ///     a route that requires the session path, returns false so the caller hands the untouched client over.
    /// </summary>
    internal bool AllowsRequest(in H1FlatRequestHead head, ReadOnlySpan<byte> message)
    {
        if (HasUnmatchableRoute
            || head.TargetLength <= 0
            || head.TargetOffset < 0
            || head.TargetOffset + head.TargetLength > message.Length)
        {
            return false;
        }

        var target = message.Slice(head.TargetOffset, head.TargetLength);
        if (target[0] != (byte)'/')
        {
            return false;
        }

        var pathEnd = target.IndexOf((byte)'?');
        var path = pathEnd < 0 ? target : target.Slice(0, pathEnd);
        return MatchesEligibleRoute(ReadHost(head, message), path);
    }

    private static ReadOnlySpan<byte> ReadHost(in H1FlatRequestHead head, ReadOnlySpan<byte> message)
    {
        if (head.HostValueOffset < 0 || head.HostValueLength <= 0
            || head.HostValueOffset + head.HostValueLength > message.Length)
        {
            return default;
        }

        return TrimHostPort(message.Slice(head.HostValueOffset, head.HostValueLength));
    }

    private bool MatchesEligibleRoute(ReadOnlySpan<byte> host, ReadOnlySpan<byte> path)
    {
        var best = -1;
        var bestOrder = int.MaxValue;
        for (var i = 0; i < _entries.Length; i++)
        {
            var entry = _entries[i];
            if (!entry.Evaluable)
            {
                continue;
            }

            if (best >= 0 && entry.Order > bestOrder)
            {
                continue;
            }

            if (!Matches(entry, host, path))
            {
                continue;
            }

            if (best >= 0 && entry.Order == bestOrder && CompareSpecificity(entry, _entries[best]) <= 0)
            {
                continue;
            }

            best = i;
            bestOrder = entry.Order;
        }

        return best >= 0 && _entries[best].Eligible;
    }

    private static InlineRouteTable Build(
        IReadOnlyList<RouteConfig> routes,
        ImmutableClusterSnapshot? snapshot,
        string forwardHost,
        int forwardPort,
        bool forwardCleartext,
        bool forwarded)
    {
        var entries = new Entry[routes.Count];
        var hasEligible = false;
        var hasUnmatchable = false;
        for (var i = 0; i < routes.Count; i++)
        {
            var route = routes[i];
            if (!IsSimpleMatch(route.Match))
            {
                hasUnmatchable = true;
                entries[i] = Entry.Create(route, eligible: false, evaluable: false);
                continue;
            }

            var eligible = IsEligibleRoute(route, snapshot, forwardHost, forwardPort, forwardCleartext, forwarded);
            hasEligible |= eligible;
            entries[i] = Entry.Create(route, eligible, evaluable: true);
        }

        return new InlineRouteTable(entries, hasEligible, hasUnmatchable);
    }

    private static bool IsSimpleMatch(RouteMatch match)
    {
        if (!match.PathCaseSensitive || !string.IsNullOrEmpty(match.Method) || match.Methods is { Count: > 0 })
        {
            return false;
        }

        if (match.Headers is { Count: > 0 } || match.Query is { Count: > 0 }
            || match.QueryParameters is { Count: > 0 } || match.HeaderMatches is { Count: > 0 })
        {
            return false;
        }

        return string.IsNullOrEmpty(match.Path)
               || match.PathKind is PathMatchKind.Exact or PathMatchKind.Prefix or PathMatchKind.SegmentPrefix;
    }

    private static bool IsEligibleRoute(
        RouteConfig route,
        ImmutableClusterSnapshot? snapshot,
        string forwardHost,
        int forwardPort,
        bool forwardCleartext,
        bool forwarded)
    {
        if (forwarded || RouteHasExtraBehavior(route))
        {
            return false;
        }

        if (snapshot is null || !snapshot.Clusters.TryGetValue(route.ClusterId, out var cluster))
        {
            return false;
        }

        if (cluster.Destinations.Count != 1 || ClusterHasExtraBehavior(cluster))
        {
            return false;
        }

        var dest = cluster.Destinations[0];
        if (DestinationHasExtraBehavior(dest))
        {
            return false;
        }

        if (snapshot.DestinationStates.TryGetValue(dest.Id, out var state) && state != DestinationState.Healthy)
        {
            return false;
        }

        var https = dest.UseHttps && !forwardCleartext;
        var port = dest.Port;
        if (port == 0)
        {
            port = https ? 443 : 80;
        }
        if (https == forwardCleartext)
        {
            return false;
        }

        return string.Equals(dest.Address, forwardHost, StringComparison.OrdinalIgnoreCase) && port == forwardPort;
    }

    private static bool RouteHasExtraBehavior(RouteConfig route) =>
        route.Transforms is { Count: > 0 } || route.Limits is not null || route.Retry is { Attempts: > 0 } ||
        route.Redirect is not null || route.DirectResponse is not null || route.Policies is { Count: > 0 } ||
        route.Clusters is { Count: > 0 } || route.Mirror is not null || route.ErrorPages is { Count: > 0 } ||
        route.GrpcWeb || route.Middleware is { Count: > 0 } || route.Compression is not null ||
        !string.IsNullOrEmpty(route.SplitOverrideHeader) || !string.IsNullOrEmpty(route.SplitOverrideCookie);

    private static bool ClusterHasExtraBehavior(ClusterConfig cluster) =>
        cluster.Retry is { Attempts: > 0 } || cluster.Queue is not null || cluster.SlowStartSeconds > 0 ||
        cluster.SessionAffinity is not null || cluster.HashKey is not null || cluster.ZoneAware is not null ||
        !string.IsNullOrEmpty(cluster.LoadBalancingPolicy) ||
        !string.IsNullOrEmpty(cluster.HttpClient?.ConnectionKey) ||
        cluster.HealthCheck?.Passive is { Enabled: true } ||
        !string.IsNullOrEmpty(cluster.AffinityCookie) || !string.IsNullOrEmpty(cluster.AffinityHeader) ||
        cluster.Algorithm is not (LoadBalanceAlgorithm.RoundRobin or LoadBalanceAlgorithm.Random or
            LoadBalanceAlgorithm.LeastRequests);

    private static bool DestinationHasExtraBehavior(DestinationConfig dest) =>
        dest.MaxConcurrentRequests is not null || dest.Priority != 0 || dest.Backup || dest.SlowStartSeconds > 0 ||
        dest.DnsRefreshSeconds > 0 || dest.UseDestinationHost;

    private static bool Matches(in Entry entry, ReadOnlySpan<byte> host, ReadOnlySpan<byte> path)
    {
        if (!HostMatches(entry, host))
        {
            return false;
        }

        if (entry.Path is null || entry.Path.Length == 0)
        {
            return true;
        }

        return entry.PathKind switch
        {
            PathMatchKind.Exact => path.SequenceEqual(entry.PathBytes),
            PathMatchKind.SegmentPrefix => SegmentPrefix(entry.PathBytes, path),
            _ => path.StartsWith(entry.PathBytes),
        };
    }

    private static bool HostMatches(in Entry entry, ReadOnlySpan<byte> host)
    {
        if (!entry.HostConstrained)
        {
            return true;
        }

        if (entry.Hosts is { Count: > 0 } hosts)
        {
            for (var i = 0; i < hosts.Count; i++)
            {
                if (HostTokenMatches(hosts[i], host))
                {
                    return true;
                }
            }

            return false;
        }

        return HostTokenMatches(entry.Host, host);
    }

    private static bool HostTokenMatches(string? expected, ReadOnlySpan<byte> actual)
    {
        if (string.IsNullOrEmpty(expected) || expected == "*")
        {
            return true;
        }

        if (expected.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = expected.AsSpan(1);
            return actual.Length >= suffix.Length && AsciiEndsWithIgnoreCase(actual, suffix);
        }

        return AsciiEqualsIgnoreCase(actual, expected);
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> actual, ReadOnlySpan<char> expected)
    {
        if (actual.Length != expected.Length)
        {
            return false;
        }

        for (var i = 0; i < actual.Length; i++)
        {
            if (AsciiLower(actual[i]) != AsciiLower((byte)expected[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AsciiEndsWithIgnoreCase(ReadOnlySpan<byte> actual, ReadOnlySpan<char> suffix)
    {
        var start = actual.Length - suffix.Length;
        for (var i = 0; i < suffix.Length; i++)
        {
            if (AsciiLower(actual[start + i]) != AsciiLower((byte)suffix[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static byte AsciiLower(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    private static bool SegmentPrefix(ReadOnlySpan<byte> matchPath, ReadOnlySpan<byte> path)
    {
        if (!path.StartsWith(matchPath))
        {
            return false;
        }

        return path.Length == matchPath.Length || path[matchPath.Length] == (byte)'/';
    }

    private static ReadOnlySpan<byte> TrimHostPort(ReadOnlySpan<byte> host)
    {
        if (host.Length > 0 && host[0] == (byte)'[')
        {
            var close = host.IndexOf((byte)']');
            return close > 1 ? host.Slice(1, close - 1) : host;
        }

        var colon = host.LastIndexOf((byte)':');
        if (colon > 0 && host.Slice(0, colon).IndexOf((byte)':') < 0)
        {
            var suffix = host.Slice(colon + 1);
            if (IsAsciiDigits(suffix))
            {
                return host.Slice(0, colon);
            }
        }

        return host;
    }

    private static bool IsAsciiDigits(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        return true;
    }

    private static int CompareSpecificity(in Entry candidate, in Entry current)
    {
        var rank = candidate.PathRank - current.PathRank;
        if (rank != 0)
        {
            return rank;
        }

        var length = candidate.PathLength - current.PathLength;
        if (length != 0)
        {
            return length;
        }

        var host = (candidate.HasHost ? 1 : 0) - (current.HasHost ? 1 : 0);
        if (host != 0)
        {
            return host;
        }

        var method = (candidate.HasMethod ? 1 : 0) - (current.HasMethod ? 1 : 0);
        if (method != 0)
        {
            return method;
        }

        return candidate.ConstraintCount - current.ConstraintCount;
    }

    private readonly struct Entry
    {
        internal bool Eligible { get; init; }
        internal bool Evaluable { get; init; }
        internal bool HostConstrained { get; init; }
        internal bool HasHost { get; init; }
        internal string? Host { get; init; }
        internal IReadOnlyList<string>? Hosts { get; init; }
        internal string? Path { get; init; }
        internal byte[]? PathBytes { get; init; }
        internal PathMatchKind PathKind { get; init; }
        internal bool HasMethod { get; init; }
        internal int Order { get; init; }
        internal int PathRank { get; init; }
        internal int PathLength { get; init; }
        internal int ConstraintCount { get; init; }

        internal static Entry Create(RouteConfig route, bool eligible, bool evaluable)
        {
            var match = route.Match;
            var hosts = match.Hosts is { Count: > 0 } list ? list : null;
            var host = string.IsNullOrEmpty(match.Host) ? null : match.Host;
            var path = string.IsNullOrEmpty(match.Path) ? null : match.Path;
            return new Entry
            {
                Eligible = eligible,
                Evaluable = evaluable,
                HostConstrained = hosts is not null || (host is not null && host != "*"),
                HasHost = !string.IsNullOrEmpty(match.Host),
                Host = host,
                Hosts = hosts,
                Path = path,
                PathBytes = path is null ? null : System.Text.Encoding.ASCII.GetBytes(path),
                PathKind = match.PathKind,
                HasMethod = !string.IsNullOrEmpty(match.Method),
                Order = route.Order,
                PathRank = PathRankOf(match),
                PathLength = path?.Length ?? 0,
                ConstraintCount = ConstraintCountOf(match),
            };
        }

        private static int PathRankOf(RouteMatch match)
        {
            if (string.IsNullOrEmpty(match.Path))
            {
                return 0;
            }

            return match.PathKind switch
            {
                PathMatchKind.Exact => 4,
                PathMatchKind.SegmentPrefix => 3,
                PathMatchKind.Template => 1,
                _ => 2,
            };
        }

        private static int ConstraintCountOf(RouteMatch match) =>
            (match.Headers?.Count ?? 0) + (match.HeaderMatches?.Count ?? 0) +
            (match.Query?.Count ?? 0) + (match.QueryParameters?.Count ?? 0);
    }
}
