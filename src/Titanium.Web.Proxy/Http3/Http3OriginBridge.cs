#pragma warning disable CA1416
using System;
using System.Net.Quic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Handles forwarding an already-decoded inbound HTTP/3 request to the origin server, implementing
///     all necessary protocol bridges:
///     <list type="bullet">
///       <item><description>H3→H3: QUIC origin via <see cref="QuicConnectionPool" />.</description></item>
///       <item><description>H3→H2: TCP origin via <c>Http2OriginConnection</c>.</description></item>
///       <item><description>H3→H1.1: TCP origin via the normal HTTP/1.1 server pipeline.</description></item>
///     </list>
///     Protocol selection is delegated entirely to <see cref="ProxyServer.ResolveHttp3Origin" />;
///     callers that have a pre-resolved <see cref="Http3OriginRoute" /> should use the route-based
///     overload to avoid redundant cache/DNS lookups.
/// </summary>
internal static partial class Http3OriginBridge
{
    // ────────────────────────────────────────────────────────────────────────────────────────
    // Public API
    // ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     Forwards the request using a pre-resolved <paramref name="route" /> produced by
    ///     <see cref="ProxyServer.ResolveHttp3Origin" />.  This overload skips internal
    ///     protocol-selection and uses the effective QUIC port (and optional connect host) from the
    ///     route, which may differ from the URI port/host when Alt-Svc or SVCB advertises an
    ///     alternative service.
    /// </summary>
    /// <param name="onInterimResponse">
    ///     Optional callback invoked for each 1xx interim response received from the origin before the
    ///     final response.
    /// </param>
    internal static async Task ForwardAsync(
        SessionEventArgs sessionArgs,
        ProxyServer server,
        Http3OriginRoute route,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<Response, CancellationToken, Task>? onInterimResponse = null,
        Func<Http3QuicStream, CancellationToken, Task>? copyRequestBody = null)
    {
        var request = sessionArgs.HttpClient.Request;
        var sniHost = request.GetOriginHostPort(request.IsHttps ? 443 : 80).Host;

        if (route.UseH3)
        {
            var connectHost = route.QuicHost ?? sniHost;
            var quicPort = route.QuicPort;
            // Transparent reverse / SOCKS fixed-forward: Forced-H3 routes are keyed by the
            // *client* request authority (often 127.0.0.1:<listen>), which is not the QUIC origin.
            // Prefer ForwardHost/ForwardPort when set — same rule as ForwardOverTcpAsync.
            if (sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint
                {
                    ForwardHost: { Length: > 0 } forwardHost,
                    ForwardPort: { } forwardPort
                })
            {
                connectHost = forwardHost;
                quicPort = forwardPort;
            }

            try
            {
                await ForwardQuicWithStatusRetryAsync(
                    sessionArgs, server,
                    new QuicRetryTarget(connectHost, sniHost, quicPort, route.ForcedH3),
                    logger, cancellationToken, onInterimResponse, copyRequestBody);
            }
            finally
            {
                Routing.ReverseProxySessionDispatch.EndGatewayRetry(sessionArgs);
            }

            return;
        }

        // Route resolved to non-H3 (forced Http2/Http11, broken QUIC, or no capability known).
        // An HTTP/2 client stays on HTTP/2. Dropping it to HTTP/1.1 is what left Google on a
        // one-request-per-connection fallback after the airplane blackholed UDP.
        await FallbackToTcpOriginAsync(sessionArgs, server, logger, cancellationToken, onInterimResponse);
    }

    /// <summary>
    ///     Forwards the request to the origin after resolving the H3 route via
    ///     <see cref="ProxyServer.ResolveHttp3Origin" />.  Use this overload when no pre-resolved
    ///     route is available (e.g. from the inbound H3 request path).
    /// </summary>
    /// <param name="onInterimResponse">
    ///     Optional callback invoked for each 1xx interim response.
    /// </param>
    /// <param name="copyRequestBody">
    ///     Native HTTP/3 only: when the request body was not buffered during BeforeRequest, copies
    ///     remaining client DATA frames onto the origin request stream. Owned by
    ///     <c>Http3RequestStream</c>; not used by H1→H3 / H2→H3 bridges.
    /// </param>
    internal static async Task ForwardAsync(
        SessionEventArgs sessionArgs,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<Response, CancellationToken, Task>? onInterimResponse = null,
        Func<Http3QuicStream, CancellationToken, Task>? copyRequestBody = null)
    {
        var request = sessionArgs.HttpClient.Request;
        var (host, port) = request.GetOriginHostPort(443);

        // Delegate route resolution to the centralised authority; background SVCB warming is safe
        // here since we are not inside an H2 frame-reading loop.
        var route = server.ResolveHttp3Origin(
            host, port, sessionArgs.UpstreamHttpProtocol, allowDnsProbe: true);

        await ForwardAsync(sessionArgs, server, route, logger, cancellationToken, onInterimResponse,
            copyRequestBody);
    }

    private readonly record struct QuicRetryTarget(string Host, string SniHost, int Port, bool Forced);

    private static async Task ForwardQuicWithStatusRetryAsync(
        SessionEventArgs sessionArgs,
        ProxyServer server,
        QuicRetryTarget target,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<Response, CancellationToken, Task>? onInterimResponse,
        Func<Http3QuicStream, CancellationToken, Task>? copyRequestBody)
    {
        var host = target.Host;
        var destinationPort = target.Port;
        while (true)
        {
            if (sessionArgs.UpstreamConnectHost is { Length: > 0 } routedHost)
            {
                host = routedHost;
                if (sessionArgs.UpstreamConnectPort is int routedPort && routedPort > 0)
                    destinationPort = routedPort;
            }

            var retry = await ForwardOverQuicAsync(
                sessionArgs, server,
                host, target.SniHost, destinationPort, target.Forced,
                logger, cancellationToken, onInterimResponse, copyRequestBody);
            if (!retry)
                break;

            await Routing.ReverseProxySessionDispatch.WaitBeforeRetryAsync(
                server, sessionArgs, cancellationToken);
            await sessionArgs.ClearResponse(cancellationToken);
        }
    }

    /// <summary>
    ///     True when the TCP leg for this request is HTTP/2 to the origin: an explicit HTTP/2 policy, or an
    ///     HTTP/2 client without an explicit HTTP/1.1 policy.
    /// </summary>
    private static bool PrefersHttp2Origin(SessionEventArgs sessionArgs)
    {
        var protocol = sessionArgs.UpstreamHttpProtocol;
        return protocol == UpstreamHttpProtocol.Http2
               || (protocol != UpstreamHttpProtocol.Http11
                   && sessionArgs.HttpClient.Request.HttpVersion == HttpHeader.Version20);
    }

    /// <summary>
    ///     Origin TCP after HTTP/3 was not selected or QUIC failed before the request was sent.
    ///     HTTP/2 clients (and an explicit HTTP/2 policy) use the HTTP/2 origin pool. When the origin
    ///     simply does not negotiate h2 (nothing sent yet), an H2 client's request is retried as
    ///     HTTP/1.1. Any other HTTP/2 failure propagates: the request may already be on the wire and
    ///     a silent replay could double-submit. Explicit HTTP/2 policy never downgrades, and
    ///     explicit HTTP/1.1 policy never attempts HTTP/2.
    /// </summary>
    private static async Task FallbackToTcpOriginAsync(
        SessionEventArgs sessionArgs,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<Response, CancellationToken, Task>? onInterimResponse)
    {
        var protocol = sessionArgs.UpstreamHttpProtocol;
        var clientVersion = sessionArgs.HttpClient.Request.HttpVersion;

        if (PrefersHttp2Origin(sessionArgs))
        {
            if (protocol == UpstreamHttpProtocol.Http2)
            {
                // Explicit policy: no silent downgrade.
                await ForwardOverHttp2Async(sessionArgs, server, logger, cancellationToken, onInterimResponse,
                    presentResponseAsHttp3: clientVersion.Major >= 3);
                return;
            }

            try
            {
                await ForwardOverHttp2Async(sessionArgs, server, logger, cancellationToken, onInterimResponse,
                    presentResponseAsHttp3: clientVersion.Major >= 3);
                return;
            }
            catch (Http2OriginNotNegotiatedException ex)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(ex, "Origin does not negotiate HTTP/2; trying HTTP/1.1.");
            }
        }

        // Each pass that stages a replay is followed by another, bounded by the retry policy's attempts.
        try
        {
            while (await ForwardOverTcpAsync(sessionArgs, server, cancellationToken, onInterimResponse))
            {
                await Routing.ReverseProxySessionDispatch.WaitBeforeRetryAsync(server, sessionArgs, cancellationToken);
                await sessionArgs.ClearResponse(cancellationToken);
            }
        }
        finally
        {
            Routing.ReverseProxySessionDispatch.EndGatewayRetry(sessionArgs);
        }
    }

    // ────────────────────────────────────────────────────────────────────────────────────────
}
#pragma warning restore CA1416
