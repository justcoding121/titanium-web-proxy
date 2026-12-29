using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Shared session-less decisions for H3→origin reverse: flat load-balancing, static header
///     edits, forwarded headers, small-body eligibility, and access-log records.
/// </summary>
internal static class H3SessionlessDispatch
{
    internal const int MaxSmallBodyBytes = 16384;

    internal static long Exchanges;
    internal static long SmallBodies;

    internal sealed class OriginWriteMark
    {
        public bool Written;
    }

    /// <summary>
    ///     A non-idempotent request is replayed only when the origin write has not started.
    /// </summary>
    internal static bool ReplayAfterOriginWrite(string method, bool written) =>
        !written || method is "GET" or "HEAD" or "DELETE" or "OPTIONS";

    internal static bool AllowsSessionless(ProxyServer server, ProxyEndPoint endPoint)
    {
        var reverse = server.ReverseProxy;
        if (reverse != null && ReverseProxyFastPath.IsFlatDispatchable(reverse))
            return true;
        return !ReverseProxyFastPath.RequiresPerRequestDispatch(reverse, endPoint);
    }

    internal static bool TrySmallContentLength(List<(string Name, string Value)> headers, out int length)
    {
        length = -1;
        var found = false;
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (found || !int.TryParse(value, out var parsed) || parsed < 0 || parsed > MaxSmallBodyBytes)
            {
                length = -1;
                return false;
            }

            found = true;
            length = parsed;
        }

        return found;
    }

    /// <summary>
    ///     Picks a flat destination and applies static request edits. Returns false when every
    ///     destination is ineligible (the caller answers 503).
    /// </summary>
    internal static bool TryPrepare(
        ProxyServer server,
        ProxyEndPoint endPoint,
        Request request,
        IPAddress? client,
        H3H2FastForward fwd)
    {
        var reverse = server.ReverseProxy;
        if (reverse == null || !ReverseProxyFastPath.TryGetFlatCluster(reverse, out var route, out var cluster))
            return true;

        var snapshot = reverse.ClusterManager?.Snapshot;
        if (snapshot == null)
            return false;

        Func<string, long>? active = reverse.LoadBalancer is LoadBalancer balancer
            ? balancer.Health.GetActiveRequests
            : null;
        var picked = ReverseProxyFastPath.SelectFlatDestination(cluster, snapshot, active, ref endPoint.FlatRoundRobin);
        if (picked == null)
            return false;

        fwd.RouteId = route.Id;
        fwd.ClusterId = cluster.Id;
        fwd.DestinationId = picked.Id;
        if (reverse.LoadBalancer is LoadBalancer tracker)
            fwd.ActiveRequest = tracker.Health.TrackRequest(picked.Id);

        var https = endPoint is not TransparentBaseProxyEndPoint { ForwardCleartext: true };
        var defaultPort = https ? 443 : 80;
        var port = picked.Port > 0 ? picked.Port : defaultPort;
        var singleMatch = cluster.Destinations.Count == 1
                          && ForwardMatches(endPoint, picked, port)
                          && route.Transforms is not { Count: > 0 }
                          && !FlatWirePlan.ForwardedIsActive(server.ForwardedHeaders)
                          && !picked.UseDestinationHost;
        if (singleMatch)
            return true;

        fwd.FlatConnectHost = picked.Address;
        fwd.FlatConnectPort = port;
        var destHost = HttpHostHeader.Format(picked.Address, port, defaultPort);
        ApplyFlatPatches(request, route.Transforms, server.ForwardedHeaders, destHost, picked.UseDestinationHost, client, fwd);
        return true;
    }

    private static void ApplyFlatPatches(
        Request request,
        IReadOnlyList<TransformConfig>? transforms,
        ForwardedHeadersConfig? forwarded,
        string destHost,
        bool useDestinationHost,
        IPAddress? client,
        H3H2FastForward fwd)
    {
        var builder = HeaderBuilder.Rent();
        try
        {
            builder.WriteRequestLine(request.Method, request.RequestUriString8, HttpHeader.Version11);
            var host = request.Authority.Length > 0
                ? request.Authority.GetString()
                : request.Host ?? "localhost";
            builder.WriteRaw(Encoding.ASCII.GetBytes("Host: " + host + "\r\n"));
            foreach (var header in request.Headers)
            {
                if (IsHop(header.Name))
                    continue;
                builder.WriteHeader(header);
            }

            builder.WriteLine();
            var message = builder.GetBuffer().AsSpan();
            var head = H1FlatWireRelay.TryScanRequestHead(message);
            if (head.Kind != H1FlatHeadKind.Ready)
                return;

            var requestPatch = default(HeaderWirePatch);
            var responsePatch = default(HeaderWirePatch);
            FlatWirePlan.Build(
                transforms, forwarded, message, head, destHost, useDestinationHost, client, request.IsHttps,
                ref requestPatch, ref responsePatch);
            ApplyRequestPatch(request, requestPatch);
            fwd.ResponsePatch = responsePatch;
        }
        finally
        {
            HeaderBuilder.Return(builder);
        }
    }

    /// <summary>
    ///     Cached <c>:status</c>-only QPACK blocks. A gateway answer and an empty-body response need nothing but a status,
    ///     and encoding that block per request rented a buffer, encoded two bytes, and copied the result. These two are
    ///     shared read-only arrays: every consumer either writes them into a frame or hands them to a preencoded write, and
    ///     nothing mutates a QPACK block in place.
    /// </summary>
    private const string StatusHeaderName = ":status";

    private static readonly byte[] StatusOkBlock = QpackEncoder.Encode([(StatusHeaderName, "200")]);

    private static readonly byte[] StatusUnavailableBlock = QpackEncoder.Encode([(StatusHeaderName, "503")]);

    internal static byte[] StatusBlock(int status) => status switch
    {
        200 => StatusOkBlock,
        503 => StatusUnavailableBlock,
        _ => QpackEncoder.Encode([(StatusHeaderName, status.ToString(System.Globalization.CultureInfo.InvariantCulture))]),
    };

    internal static int ReadStatus(ReadOnlySpan<byte> qpack)
    {
        foreach (var (name, value) in QpackDecoder.Decode(qpack))
        {
            if (name == StatusHeaderName && int.TryParse(value, out var code))
                return code;
        }

        return 0;
    }

    internal static byte[] PatchQpack(ReadOnlyMemory<byte> block, HeaderWirePatch patch)
    {
        if (patch.IsEmpty)
            return block.ToArray();

        var used = patch.Count > 0 ? new bool[patch.Count] : null;
        var decoded = QpackDecoder.Decode(block.Span);
        var output = new List<(string Name, string Value)>(decoded.Count + patch.Count);
        AppendDecoded(decoded, patch, used, output);
        if (used != null)
            AppendUnseenPatchOps(patch, used, output);
        return QpackEncoder.Encode(output);
    }

    private static void AppendDecoded(
        List<(string Name, string Value)> decoded,
        HeaderWirePatch patch,
        bool[]? used,
        List<(string Name, string Value)> output)
    {
        foreach (var (name, value) in decoded)
        {
            if (name.Length > 0 && name[0] != ':' && HasUpper(name))
                continue;
            if (H3H2QpackCapture.IsForbidden(Encoding.ASCII.GetBytes(name)))
                continue;
            if (used != null && TryPatchName(name, value, patch, used, output))
                continue;
            output.Add((name, value));
        }
    }

    private static void AppendUnseenPatchOps(
        HeaderWirePatch patch,
        bool[] used,
        List<(string Name, string Value)> output)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            if (used[i])
                continue;
            var op = patch.OpAt(i);
            if (op.Kind == HeaderWireOpKind.Remove || string.IsNullOrEmpty(op.Value))
                continue;
            if (op.Kind is HeaderWireOpKind.Set or HeaderWireOpKind.Append)
                output.Add((Lower(op.Name), op.Value));
        }
    }

    internal static void NoteAccess(
        ILiteAccessLogSink sink,
        Request request,
        H3H2FastForward fwd,
        IPAddress? client,
        long started,
        int status,
        string? error)
    {
        var elapsed = started == 0 ? 0 : System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytesIn = fwd.SmallBody?.LongLength ?? 0;
        var bytesOut = fwd.PreencodedBodyLength > 0
            ? fwd.PreencodedBodyLength
            : fwd.PreencodedBody?.LongLength ?? 0;
        sink.Record(new LiteAccessLogRecord(
            DateTimeOffset.UtcNow,
            request.Method,
            request.RequestUriString8.Length > 0 ? request.RequestUriString8.GetString() : "/",
            "h3",
            status,
            elapsed,
            bytesIn,
            bytesOut,
            client?.ToString(),
            fwd.RouteId,
            fwd.ClusterId,
            fwd.DestinationId,
            error,
            null,
            null));
    }

    private static bool ForwardMatches(ProxyEndPoint endPoint, DestinationConfig dest, int port)
    {
        if (endPoint is not TransparentBaseProxyEndPoint { ForwardHost.Length: > 0 } transparent)
            return false;
        var forwardPort = transparent.ForwardPort ?? (transparent.ForwardCleartext ? 80 : 443);
        return string.Equals(dest.Address, transparent.ForwardHost, StringComparison.OrdinalIgnoreCase)
               && port == forwardPort;
    }

    private static void ApplyRequestPatch(Request request, HeaderWirePatch patch)
    {
        if (patch.IsEmpty)
            return;
        if (patch.MethodOverride != null)
            request.Method = patch.MethodOverride;
        if (patch.TargetOverride != null)
            request.RequestUriString = patch.TargetOverride;

        for (var i = 0; i < patch.Count; i++)
            ApplyRequestHeaderOp(request, patch.OpAt(i));
    }

    private static void ApplyRequestHeaderOp(Request request, in HeaderWireOp op)
    {
        if (op.Name.Equals("Host", StringComparison.OrdinalIgnoreCase))
        {
            if (op.Kind == HeaderWireOpKind.Set && op.Value != null)
            {
                request.Host = op.Value;
                request.Authority = op.Value.GetByteString();
            }

            return;
        }

        if (op.Kind == HeaderWireOpKind.Remove)
        {
            request.Headers.RemoveHeader(op.Name);
            return;
        }

        if (op.Value == null)
            return;
        if (op.Kind == HeaderWireOpKind.Set)
            request.Headers.RemoveHeader(op.Name);
        request.Headers.AddHeader(op.Name, op.Value);
    }

    private static bool TryPatchName(
        string name,
        string value,
        HeaderWirePatch patch,
        bool[] used,
        List<(string Name, string Value)> output)
    {
        for (var i = 0; i < patch.Count && i < used.Length; i++)
        {
            var op = patch.OpAt(i);
            if (used[i] || !op.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            used[i] = true;
            if (op.Kind == HeaderWireOpKind.Remove)
                return true;
            if (op.Kind == HeaderWireOpKind.Set)
            {
                if (!string.IsNullOrEmpty(op.Value))
                    output.Add((Lower(name), op.Value));
                return true;
            }

            output.Add((name, value));
            if (op.Kind == HeaderWireOpKind.Append && !string.IsNullOrEmpty(op.Value))
                output.Add((Lower(name), op.Value));
            return true;
        }

        return false;
    }

    private static bool IsHop(string name) =>
        name.Equals("connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("keep-alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("host", StringComparison.OrdinalIgnoreCase);

    private static bool HasUpper(string name)
    {
        foreach (var c in name)
        {
            if (c is >= 'A' and <= 'Z')
                return true;
        }

        return false;
    }

    private static string Lower(string name)
    {
        foreach (var c in name)
        {
            if (c is >= 'A' and <= 'Z')
                return name.ToLowerInvariant();
        }

        return name;
    }
}
