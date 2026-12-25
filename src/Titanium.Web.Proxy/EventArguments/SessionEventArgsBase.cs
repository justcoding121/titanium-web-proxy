using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Threading;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace Titanium.Web.Proxy.EventArguments;

/// <summary>
///     Holds info related to a single proxy session (single request/response exchange).
///     Under HTTP/2 and HTTP/3, many sessions share one client connection (one stream each);
///     ending a session ends that request/response exchange, not necessarily the connection.
/// </summary>
public abstract class SessionEventArgsBase : ProxyEventArgsBase, IDisposable
{
    /// <summary>
    ///     Shared process-id stub when lookup is unsupported or unused (transparent reverse / RPS).
    ///     Avoids a <see cref="Lazy{T}"/> allocation per multiplexed H2/H3 stream.
    /// </summary>
    private static readonly Lazy<int> UnknownClientProcessId = new(() => 0);

    protected readonly IBufferPool BufferPool;

    internal readonly CancellationTokenSource CancellationTokenSource;

    /// <summary>
    ///     Optional per-request token (e.g. linked request-timeout deadline). When set, handlers should
    ///     prefer <see cref="CancellationToken" /> over <see cref="CancellationTokenSource" />.Token alone.
    /// </summary>
    internal CancellationToken? OperationCancellationToken { get; set; }

    /// <summary>
    ///     Effective cancellation token for the current request exchange.
    /// </summary>
    internal CancellationToken CancellationToken => OperationCancellationToken ?? CancellationTokenSource.Token;

    /// <summary>
    ///     The single registry every <see cref="Helpers.DeadlineRegistry.Deadline" /> composed for this
    ///     session's request/response exchange is started against, so a firing recorded deep in one
    ///     handler (e.g. an idle-write stall) is still attributable by a catch block in a different
    ///     handler several layers up with no <see cref="Helpers.DeadlineRegistry.Deadline" /> of its own
    ///     in between - see <see cref="Helpers.DeadlineRegistry" />'s remarks for why that matters.
    /// </summary>
    internal DeadlineRegistry Deadlines => deadlines ??= new();

    private DeadlineRegistry? deadlines;
    private bool disposed;
    private bool enableWinAuth;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SessionEventArgsBase" /> class.
    /// </summary>
    private protected SessionEventArgsBase(ProxyServer server, ProxyEndPoint endPoint,
        HttpClientStream clientStream, ConnectRequest? connectRequest, Request request,
        CancellationTokenSource cancellationTokenSource) : base(server, clientStream.Connection)
    {
        BufferPool = server.BufferPool;

        var sessionCreatedAt = DateTime.UtcNow;
        Timing = server.EnableRequestTimingCapture ? new HttpRequestTiming(sessionCreatedAt) : null;

        CancellationTokenSource = cancellationTokenSource;

        ClientStream = clientStream;
        HttpClient = new HttpWebClient(connectRequest, request,
            ClientProcessId.IsSupported && endPoint is not TransparentBaseProxyEndPoint
                ? new Lazy<int>(() => clientStream.Connection.GetProcessId(endPoint))
                : UnknownClientProcessId);
        ProxyEndPoint = endPoint;

        // Negotiation is cross-platform (SSPI / GSSAPI / GSS.framework), so the server-wide flag now
        // applies on every OS. A platform with no usable package fails the handshake with a reported
        // authentication error rather than silently ignoring the operator's intent.
        EnableWinAuth = server.EnableWinAuth;
        StampLiteAccess();
    }

    /// <summary>Stopwatch tick when this exchange started, or 0 when no access-log sink is attached.</summary>
    internal long LiteAccessStarted;

    internal void StampLiteAccess()
    {
        if (Server.LiteAccessLogSink != null)
            LiteAccessStarted = Stopwatch.GetTimestamp();
    }

    internal TcpServerConnection ServerConnection => HttpClient.Connection;

    /// <summary>
    ///     Holds a reference to client
    /// </summary>
    internal TcpClientConnection ClientConnection => ClientStream.Connection;

    internal HttpClientStream ClientStream { get; }

    /// <summary>
    ///     Identity of the inbound client transport connection. Multiplexed HTTP/2 and HTTP/3 streams
    ///     that share one client connection expose the same value. Values are process-wide monotonic
    ///     counters starting at 1 (wrapping back to 1 after <see cref="long.MaxValue" />).
    /// </summary>
    public long ClientConnectionId => ClientConnection.Id;

    /// <summary>
    ///     Identity of the upstream origin transport connection when one has been acquired for this
    ///     session; otherwise <c>0</c>. Multiplexed HTTP/2 and HTTP/3 sessions that share one origin
    ///     connection expose the same value. This does not imply per-session pool ownership of that
    ///     connection. Values are process-wide monotonic counters starting at 1 (wrapping back to 1
    ///     after <see cref="long.MaxValue" />).
    /// </summary>
    public long ServerConnectionId => HttpClient.UpstreamConnectionId ?? 0;

    /// <summary>
    ///     Structured timing for this session's request/response exchange, populated only when
    ///     <see cref="ProxyServer.EnableRequestTimingCapture" /> is enabled (otherwise <see langword="null" />
    ///     and no timing overhead is incurred anywhere in the proxy). See <see cref="HttpRequestTiming" />.
    /// </summary>
    public HttpRequestTiming? Timing { get; }

    /// <summary>
    ///     Structured timing for the upstream connection currently used by this session, populated only
    ///     when <see cref="ProxyServer.EnableRequestTimingCapture" /> is enabled, including multiplexed
    ///     HTTP/2 and HTTP/3 sessions that bind identity without transferring HTTP/1.1 TCP ownership
    ///     (those sharing one origin connection expose the same instance). <see langword="null" /> when
    ///     timing capture is disabled or no upstream connection has been acquired yet (e.g. the request
    ///     was answered synthetically). See <see cref="UpstreamConnectionTiming" />.
    /// </summary>
    public UpstreamConnectionTiming? UpstreamConnectionTiming => HttpClient.UpstreamConnectionTiming;

    /// <summary>
    ///     Returns a user data for this request/response session which is
    ///     same as the user data of HttpClient.
    /// </summary>
    public object? UserData
    {
        get => HttpClient.UserData;
        set => HttpClient.UserData = value;
    }

    /// <summary>Optional response header transforms staged during reverse-proxy request transforms.</summary>
    internal object? ResponseHeaderTransformPlan { get; set; }

    /// <summary>
    ///     Per-session override for <see cref="ProxyServer.ConnectTimeOutSeconds" />.
    ///     <see langword="null" /> uses the server default; <see cref="TimeSpan.Zero" /> or negative
    ///     disables the connect timeout. Set in <c>BeforeRequest</c> to speed up or slow down the
    ///     TCP connect race and the subsequent origin TLS handshake, upstream proxy TLS handshake,
    ///     and upstream proxy <c>CONNECT</c> answer for this individual request. A prefetched origin
    ///     connection opened before <c>BeforeRequest</c> uses the server default: if it times out under
    ///     that limit while this override is longer or unlimited, the request opens a new connection
    ///     with this limit instead of failing; with the same or a shorter limit the timeout stands.
    /// </summary>
    public TimeSpan? ConnectTimeout { get; set; }

    /// <summary>Per-cluster upstream client settings. Null when the cluster uses process defaults.</summary>
    internal ClusterHttpClientConfig? UpstreamHttpClient { get; set; }

    /// <summary>Address published by DNS refresh. Null leaves name resolution unchanged.</summary>
    internal IPAddress? UpstreamPinnedAddress { get; set; }

    /// <summary>Response trailers staged by a transform. Null unless one ran.</summary>
    internal Dictionary<string, string>? ResponseTrailerPlan { get; set; }

    /// <summary>
    ///     Media type the client sent when the request was translated from gRPC-Web, such as
    ///     <c>application/grpc-web+proto</c>. Null unless <c>grpcWeb</c> rewrote this request.
    /// </summary>
    internal string? GrpcWebClientContentType { get; set; }

    /// <summary>
    ///     Enable/disable NTLM/Negotiate/Kerberos authentication for the current session.
    ///     <para>
    ///         Negotiation runs on <see cref="System.Net.Security.NegotiateAuthentication" />, so it is
    ///         supported wherever the platform provides a package: SSPI on Windows, GSSAPI on Linux, and
    ///         GSS.framework on macOS. Enabling it on a host with no usable package or credential no
    ///         longer throws here — the handshake itself fails and the session is reported as an
    ///         authentication failure, which leaves the operator with a diagnosable error instead of an
    ///         exception thrown from a property setter.
    ///     </para>
    /// </summary>
    public bool EnableWinAuth
    {
        get => enableWinAuth;
        set => enableWinAuth = value;
    }

    /// <summary>
    ///     The identity the peer authenticated for this session, when one was negotiated
    ///     (<see cref="EnableWinAuth" /> on an origin 401, or the downstream
    ///     <c>Proxy-Authorization: Negotiate</c> acceptor). <see langword="null" /> until a handshake
    ///     completes, and on platforms whose provider reports no identity.
    ///     <para>
    ///         This is the identity Phase 3 constrained delegation needs: it names who the client is,
    ///         independently of the TLS client certificate.
    ///     </para>
    /// </summary>
    public IIdentity? RemoteIdentity => remoteIdentity;

    private IIdentity? remoteIdentity;

    /// <summary>
    ///     Records the identity produced by a completed negotiation. Only the transport/auth layers set
    ///     this; the first non-null value wins, so a later leg cannot rewrite an established identity
    ///     (a delegation decision must not be re-pointed by a second authenticator on the same session).
    /// </summary>
    internal void SetRemoteIdentity(IIdentity? identity)
    {
        if (identity != null && remoteIdentity == null) remoteIdentity = identity;
    }

    /// <summary>
    ///     True when this exchange looks like a channel-binding (extended protection) failure: the client
    ///     sent an <c>NTLM</c>/<c>Negotiate</c> token that is being relayed rather than terminated, and the
    ///     HTTPS origin answered with a fresh <c>401</c> challenge instead of authenticating.
    ///     <para>
    ///         The proxy cannot fix this on the client's behalf — the token was minted against a different TLS
    ///         endpoint — so it is surfaced as data (and through <see cref="ProxyServer.AuthDiagnostic" />)
    ///         for an operator or policy to act on.
    ///     </para>
    /// </summary>
    public bool SuspectedChannelBindingMismatch => HttpClient.SuspectedChannelBindingMismatch;

    /// <summary>
    ///     Does this session uses SSL?
    /// </summary>
    public bool IsHttps => HttpClient.Request.IsHttps;

    /// <summary>
    ///     Client Local End Point.
    /// </summary>
    public IPEndPoint ClientLocalEndPoint => (IPEndPoint)ClientConnection.LocalEndPoint;

    /// <summary>
    ///     Client Remote End Point.
    /// </summary>
    public IPEndPoint ClientRemoteEndPoint => (IPEndPoint)ClientConnection.RemoteEndPoint;

    [Obsolete("Use ClientRemoteEndPoint instead.")] // NOSONAR S1133 -- Binary-compatible public API.
    public IPEndPoint ClientEndPoint => ClientRemoteEndPoint;

    /// <summary>
    ///     Physical peer of the established upstream connection (no second DNS lookup).
    ///     Available after the server connection is established (for example in
    ///     <see cref="ProxyServer.BeforeResponse" />), including multiplexed HTTP/2 and HTTP/3
    ///     sessions that bind identity without transferring HTTP/1.1 TCP ownership. When an
    ///     upstream HTTP/SOCKS proxy is used, this is the proxy hop endpoint, not the origin
    ///     server. <see langword="null" /> when no upstream connection exists (for example a
    ///     synthetic local response).
    /// </summary>
    public IPEndPoint? ServerRemoteEndPoint => HttpClient.UpstreamRemoteEndPoint;

    /// <summary>
    ///     IP address of <see cref="ServerRemoteEndPoint" />.
    /// </summary>
    public IPAddress? ServerIpAddress => ServerRemoteEndPoint?.Address;

    /// <summary>
    ///     The PROXY protocol preamble this connection arrived with, including its TLVs (<c>ALPN</c>,
    ///     <c>AUTHORITY</c>, <c>SSL</c>, <c>NETNS</c>), or <see langword="null" /> when the listener did
    ///     not accept one, the client sent none, or it carried addresses only.
    ///     <para>
    ///         A frontend that terminates TLS and forwards over a cleartext hop reports the negotiated
    ///         protocol and the authority it observed here; reading them means a downstream hop does not
    ///         have to re-derive either from the encrypted bytes it never sees.
    ///     </para>
    /// </summary>
    public ProxyProtocolHeader? ClientProxyProtocolHeader => ClientConnection.ClientProxyProtocolHeader;

    /// <summary>
    ///     The <c>PP2_TYPE_AUTHORITY</c> value from the inbound PROXY protocol preamble, or
    ///     <see langword="null" />.
    /// </summary>
    public string? ClientProxyProtocolAuthority => ClientProxyProtocolHeader?.Authority;

    /// <summary>
    ///     The <c>PP2_TYPE_ALPN</c> value from the inbound PROXY protocol preamble, or
    ///     <see langword="null" />.
    /// </summary>
    public string? ClientProxyProtocolAlpn => ClientProxyProtocolHeader?.Alpn;

    /// <summary>
    ///     True when the inbound PROXY protocol preamble reports that the client hop used TLS.
    /// </summary>
    public bool ClientProxyProtocolUsedTls => ClientProxyProtocolHeader?.ClientUsedTls == true;

    /// <summary>
    ///     The web client used to communicate with server for this session.
    /// </summary>
    public HttpWebClient HttpClient { get; }

    [Obsolete("Use HttpClient instead.")] // NOSONAR S1133 -- Binary-compatible public API.
    public HttpWebClient WebSession => HttpClient;

    /// <summary>
    ///     Gets or sets the custom up stream proxy.
    /// </summary>
    /// <value>
    ///     The custom up stream proxy.
    /// </value>
    public IExternalProxy? CustomUpStreamProxy { get; set; }

    /// <summary>
    ///     Are we using a custom upstream HTTP(S) proxy?
    /// </summary>
    public IExternalProxy? CustomUpStreamProxyUsed { get; internal set; }

    /// <summary>
    ///     When set by reverse-proxy route dispatch, overrides transparent <c>ForwardHost</c>
    ///     for the TCP/QUIC connect target (SNI/Host header still follow the request authority).
    /// </summary>
    internal string? UpstreamConnectHost { get; set; }

    /// <summary>
    ///     Port paired with <see cref="UpstreamConnectHost"/>.
    /// </summary>
    internal int? UpstreamConnectPort { get; set; }

    /// <summary>
    ///     Selected cluster destination id when reverse-proxy routing applied this session;
    ///     otherwise <c>null</c>. Used by Plus circuit breaker / health bookkeeping.
    /// </summary>
    public string? UpstreamDestinationId { get; internal set; }

    /// <summary>Active-request lease for <see cref="Clusters.DestinationHealthTracker"/>.</summary>
    internal IDisposable? DestinationRequestLease { get; set; }

    /// <summary>Passive policy copied at dispatch. Null uses the default 502/503/504 failures.</summary>
    internal Abstractions.Clusters.PassiveHealthConfig? PassiveHealth { get; set; }

    /// <summary>Destination count of the matched cluster, for the ejection cap.</summary>
    internal int PassiveDestinationCount { get; set; }

    /// <summary>Allocated only when retry or a later feature needs per-request state.</summary>
    internal RoutingFeatureState? Extras { get; set; }

    /// <summary>Route chosen for this request. Null when the request was not routed.</summary>
    public Abstractions.Routing.RouteConfig? MatchedRoute { get; internal set; }

    /// <summary>
    ///     The route this request matches, found without selecting a destination or changing the session.
    ///     <see cref="MatchedRoute" /> is only set after routing runs, so a <c>BeforeRequest</c> hook or middleware
    ///     that needs the route's policies calls this instead. Null without routes or without a match.
    /// </summary>
    public Abstractions.Routing.RouteConfig? PeekRoute()
    {
        if (MatchedRoute is { } routed)
        {
            return routed;
        }

        var fallbackHost = ProxyEndPoint is TransparentBaseProxyEndPoint { ForwardHost.Length: > 0 } transparent
            ? transparent.ForwardHost
            : null;
        return Routing.DestinationResolver.MatchRoute(Server.ReverseProxy, HttpClient.Request, fallbackHost);
    }

    /// <summary>Request id assigned when <see cref="ProxyServer.RequestIdHeader"/> is set.</summary>
    public string? ProxyRequestId => Extras?.RequestId;

    /// <summary>W3C trace id when tracing is enabled for this request.</summary>
    public string? ProxyTraceId => Extras?.Activity?.TraceId.ToString();

    /// <summary>Appended to the upstream pool key only when a cluster sets HttpClient.</summary>
    internal string? ClusterConnectionKey { get; set; }

    /// <summary>Classification of how the request ended.</summary>
    public Abstractions.Diagnostics.ForwarderError ForwarderError { get; internal set; }

    /// <summary>
    ///     Local endpoint via which we make the request.
    /// </summary>
    public ProxyEndPoint ProxyEndPoint { get; }

    [Obsolete("Use ProxyEndPoint instead.")] // NOSONAR S1133 -- Binary-compatible public API.
    public ProxyEndPoint LocalEndPoint => ProxyEndPoint;

    /// <summary>
    ///     Is this a transparent endpoint (TCP or QUIC)?
    /// </summary>
    public bool IsTransparent => ProxyEndPoint is TransparentBaseProxyEndPoint;

    /// <summary>
    ///     Is this a SOCKS endpoint?
    /// </summary>
    public bool IsSocks => ProxyEndPoint is SocksProxyEndPoint;

    /// <summary>
    ///     The last exception that happened.
    /// </summary>
    public Exception? Exception { get; internal set; }

    /// <summary>
    ///     True once any HTTP response status/headers have been written to the client for this session.
    ///     Used to decide whether a timeout may still safely inject HTTP 504.
    /// </summary>
    internal bool IsClientResponseCommitted { get; set; }

    /// <summary>
    ///     The live logger for the <see cref="ProxyServer" /> that owns this session. Always reads the
    ///     server's current logger rather than a value snapshotted at session creation, so a logger
    ///     replaced via <see cref="ProxyServer.ApplyLoggingConfiguration" /> is picked up immediately.
    /// </summary>
    protected ILogger Logger => Server.Logger;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected void OnException(Exception exception)
    {
        ProxyDiagnostics.ReportException(Logger, "Unhandled exception in proxy session", exception);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposed) return;

        // No finalizer: session objects only own managed state. Explicit Dispose clears
        // handlers and finishes the HTTP client; omitting Dispose leaves no unmanaged leak.
        if (disposing)
        {
            CustomUpStreamProxyUsed = null;

            // Releases requests waiting behind this fetch and returns any staging buffer, on every exit path.
            ResponseCache?.Dispose();
            ResponseCache = null;

            // Release any in-flight NTLM/Negotiate context before the per-session data store is cleared;
            // otherwise an abandoned handshake would leave a platform security-context handle alive.
            Network.WinAuth.Security.WinAuthEndPoint.ResetAuthState(HttpClient.Data);

            HttpClient.FinishSession();

            DataSent = null;
            DataReceived = null;
            Exception = null;
        }

        disposed = true;
    }

    /// <summary>
    ///     Fired when data is sent within this session to server/client.
    /// </summary>
    public event EventHandler<DataEventArgs>? DataSent;

    /// <summary>
    ///     Fired when data is received within this session from client/server.
    /// </summary>
    public event EventHandler<DataEventArgs>? DataReceived;

    /// <summary>
    ///     True if a raw byte-level tap (<see cref="DataSent"/> or <see cref="DataReceived"/>) is
    ///     subscribed. Used by the WebSocket upgrade handler: a subscriber typically decodes the raw
    ///     bytes as WebSocket frames (e.g. via <c>WebSocketDecoder</c>), which - like frame-level
    ///     interception - cannot handle RSV-flagged frames produced by extensions such as
    ///     permessage-deflate.
    /// </summary>
    internal bool HasWebSocketDataTapHandler => DataSent != null || DataReceived != null;

    internal bool HasDataSentHandler => DataSent != null;

    internal bool HasDataReceivedHandler => DataReceived != null;

    internal void OnDataSent(byte[] buffer, int offset, int count)
    {
        var handler = DataSent;
        if (handler == null) return;

        try
        {
            // Snapshot so subscribers can retain Buffer across later I/O without seeing reuse.
            handler.Invoke(this, new DataEventArgs(CopyDataEventPayload(buffer, offset, count), 0, count));
        }
        catch (Exception ex)
        {
            OnException(new Exception("Exception thrown in user event", ex));
        }
    }

    /// <summary>
    ///     Response-cache state for this session. Null whenever the response cache is not in play, so a session
    ///     pays one reference and no work. While a streamed response is being cached, its body pieces are appended here.
    /// </summary>
    internal Caching.CacheSessionSlot? ResponseCache { get; set; }

    internal void OnDataReceived(byte[] buffer, int offset, int count)
    {
        ResponseCache?.Tee?.Append(buffer, offset, count);

        var handler = DataReceived;
        if (handler == null) return;

        try
        {
            handler.Invoke(this, new DataEventArgs(CopyDataEventPayload(buffer, offset, count), 0, count));
        }
        catch (Exception ex)
        {
            OnException(new Exception("Exception thrown in user event", ex));
        }
    }

    private static byte[] CopyDataEventPayload(byte[] buffer, int offset, int count)
    {
        if (count == 0) return Array.Empty<byte>();
        if (offset == 0 && count == buffer.Length) return (byte[])buffer.Clone();
        var copy = new byte[count];
        Buffer.BlockCopy(buffer, offset, copy, 0, count);
        return copy;
    }

    /// <summary>
    ///     Terminates the session abruptly by terminating client/server connections.
    /// </summary>
    public void TerminateSession()
    {
        CancellationTokenSource.Cancel();
    }
}