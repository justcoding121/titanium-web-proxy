using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Http;

/// <summary>
///     Used to communicate with the server over HTTP(S)
/// </summary>
public class HttpWebClient
{
    private TcpServerConnection? connection;

    /// <summary>
    ///     Upstream transport connection identity for multiplexed H2/H3 (and any path that binds an id
    ///     without transferring HTTP/1.1 TCP ownership via <see cref="SetConnection" />).
    /// </summary>
    private long? upstreamConnectionId;

    /// <summary>
    ///     Upstream peer endpoint paired with <see cref="upstreamConnectionId" /> for Bind-only
    ///     multiplexed sessions (H2/H3), so <c>ServerRemoteEndPoint</c> works without
    ///     <see cref="HasConnection" />.
    /// </summary>
    private IPEndPoint? upstreamRemoteEndPoint;

    /// <summary>
    ///     Establishment timing of the connection paired with <see cref="upstreamConnectionId" /> for
    ///     Bind-only multiplexed sessions (H2/H3), so <c>UpstreamConnectionTiming</c> works without
    ///     <see cref="HasConnection" />. Only populated when timing capture is enabled.
    /// </summary>
    private UpstreamConnectionTiming? upstreamConnectionTiming;

    internal HttpWebClient(ConnectRequest? connectRequest, Request request, Lazy<int> processIdFunc)
    {
        ConnectRequest = connectRequest;
        Request = request;
        ProcessId = processIdFunc;
    }

    /// <summary>
    ///     Connection to server
    /// </summary>
    internal TcpServerConnection Connection
    {
        get
        {
            if (connection == null) throw new InvalidOperationException("Connection is null");

            return connection;
        }
    }

    internal bool HasConnection => connection != null;

    /// <summary>
    ///     Unbinds the origin connection without touching the socket. The caller keeps ownership and
    ///     is responsible for releasing or disposing it - used when the origin socket is known to be
    ///     unusable (e.g. an upstream proxy answered 407 with <c>Connection: close</c>) and the retry
    ///     must open a fresh connection instead of writing into the closed one.
    /// </summary>
    internal void ClearConnection()
    {
        connection = null;
        upstreamConnectionId = null;
        upstreamRemoteEndPoint = null;
        upstreamConnectionTiming = null;
    }

    /// <summary>
    ///     Upstream connection identity when bound via <see cref="BindUpstreamConnection(TcpServerConnection)" />
    ///     or <see cref="SetConnection" />; otherwise <see langword="null" />.
    /// </summary>
    internal long? UpstreamConnectionId => upstreamConnectionId ?? connection?.Id;

    /// <summary>
    ///     Upstream peer endpoint when bound via <see cref="BindUpstreamConnection(TcpServerConnection)" />
    ///     or <see cref="SetConnection" />; otherwise <see langword="null" />.
    /// </summary>
    internal IPEndPoint? UpstreamRemoteEndPoint => upstreamRemoteEndPoint ?? connection?.RemoteEndPoint;

    /// <summary>
    ///     Establishment timing of the upstream connection when bound via
    ///     <see cref="BindUpstreamConnection(TcpServerConnection)" /> or <see cref="SetConnection" />;
    ///     <see langword="null" /> when timing capture is disabled or nothing is bound yet.
    /// </summary>
    internal UpstreamConnectionTiming? UpstreamConnectionTiming =>
        upstreamConnectionTiming ?? connection?.Timing;

    /// <summary>
    ///     Should we close the server connection at the end of this HTTP request/response session.
    /// </summary>
    internal bool CloseServerConnection { get; set; }

    /// <summary>
    ///     Set when an authentication challenge (407) arrived on a socket the peer declared it is
    ///     closing (<c>Connection: close</c> / <c>Proxy-Connection: close</c>). That socket cannot
    ///     carry the next handshake leg, so the re-request must not reuse or drain it.
    /// </summary>
    internal bool OriginSocketUnusableAfterAuthChallenge { get; set; }

    /// <summary>
    ///     Set when a client-supplied NTLM/Negotiate token was rejected by an HTTPS origin with a fresh
    ///     challenge while the proxy was relaying the handshake rather than terminating it. The usual cause
    ///     is extended protection (EPA/CBT): the origin bound its challenge to its own TLS endpoint and the
    ///     client's token carried a different binding, so no retry of the same token can succeed.
    ///     <para>Exposed as <see cref="EventArguments.SessionEventArgsBase.SuspectedChannelBindingMismatch" />.</para>
    /// </summary>
    internal bool SuspectedChannelBindingMismatch { get; set; }

    /// <summary>
    ///     Stores internal data for the session (lazy — most H2/H3 Lite streams never touch it).
    /// </summary>
    internal InternalDataStore Data => data ??= new();

    private InternalDataStore? data;

    /// <summary>
    ///     Gets or sets the user data.
    /// </summary>
    public object? UserData { get; set; }

    /// <summary>
    ///     Override UpStreamEndPoint for this request; Local NIC via request is made.
    ///     Ignored for a destination whose address family does not match; prefer
    ///     <see cref="UpStreamEndPointIPv4" /> / <see cref="UpStreamEndPointIPv6" /> for dual-stack.
    /// </summary>
    public IPEndPoint? UpStreamEndPoint { get; set; }

    /// <summary>
    ///     Per-request local bind for IPv4 upstream destinations (overrides server
    ///     <c>UpStreamEndPointIPv4</c>).
    /// </summary>
    public IPEndPoint? UpStreamEndPointIPv4 { get; set; }

    /// <summary>
    ///     Per-request local bind for IPv6 upstream destinations (overrides server
    ///     <c>UpStreamEndPointIPv6</c>).
    /// </summary>
    public IPEndPoint? UpStreamEndPointIPv6 { get; set; }

    /// <summary>
    ///     Headers passed with Connect.
    /// </summary>
    public ConnectRequest? ConnectRequest { get; }

    /// <summary>
    ///     Web Request.
    /// </summary>
    public Request Request { get; private set; }

    /// <summary>
    ///     Web Response. Created on first access so H2/H3 MITM Lite request-only work
    ///     does not allocate a Response + HeaderCollection graph per stream up front.
    ///     CompareExchange: H2 request/response legs can race the first access.
    /// </summary>
    public Response Response
    {
        get
        {
            var existing = response;
            if (existing != null)
                return existing;
            var created = new Response();
            return Interlocked.CompareExchange(ref response, created, null) ?? created;
        }
        internal set => response = value;
    }

    /// <summary>True when a response object has already been materialized for this exchange.</summary>
    internal bool HasResponse => response != null;

    private Response? response;

    // The legs are stored as one byte each (major * 10 + minor, 0 = not recorded) rather than as Version
    // references: only 1.0 / 1.1 / 2.0 / 3.0 are ever recorded, so this adds no pointer for the GC to scan and
    // packs into existing field padding. Native exchanges never write either field.

    /// <summary>
    ///     Client-facing leg recorded by a translation bridge that rewrites <see cref="Request" />'s version for
    ///     the origin wire. Zero on every native exchange.
    /// </summary>
    private byte clientLegHttpVersion;

    /// <summary>
    ///     Origin-facing leg recorded by a translation bridge that stamps the response with the client's version
    ///     so the client-side status line is valid. Zero on every native exchange.
    /// </summary>
    private byte originLegHttpVersion;

    /// <summary>
    ///     HTTP version of the client-facing leg: what the client negotiated with the proxy.
    ///     Equals <c>Request.HttpVersion</c> except while a translation bridge has rewritten the request's
    ///     version for the origin wire (an HTTP/2 client bridged onto an HTTP/1.1 origin reports
    ///     <c>2.0</c> here for the whole exchange). Use this, not <c>Request.HttpVersion</c>, to label or
    ///     branch on the client protocol. <c>0.0</c> when unknown.
    /// </summary>
    public Version ClientHttpVersion =>
        clientLegHttpVersion == 0 ? Request.HttpVersion : DecodeLegVersion(clientLegHttpVersion);

    /// <summary>
    ///     HTTP version of the origin-facing leg: what the proxy actually spoke to the origin.
    ///     Equals <c>Response.HttpVersion</c> except where a bridge stamps the response with the client's
    ///     version for the client-side status line (an HTTP/1.1 client bridged onto an HTTP/2 or HTTP/3 origin
    ///     reports <c>2.0</c> or <c>3.0</c> here). Reading it never materializes a response. <c>0.0</c> when
    ///     no response has been received yet.
    /// </summary>
    public Version OriginHttpVersion =>
        originLegHttpVersion != 0
            ? DecodeLegVersion(originLegHttpVersion)
            : response?.HttpVersion ?? HttpHeader.VersionUnknown;

    /// <summary>Record the client leg before a bridge rewrites the request version for the origin wire.</summary>
    internal void RecordClientHttpVersion(Version version) => clientLegHttpVersion = EncodeLegVersion(version);

    /// <summary>Record the origin leg where a bridge stamps the response with the client's version.</summary>
    internal void RecordOriginHttpVersion(Version version) => originLegHttpVersion = EncodeLegVersion(version);

    /// <summary>True when a bridge already recorded the origin leg for this exchange.</summary>
    internal bool HasRecordedOriginHttpVersion => originLegHttpVersion != 0;

    /// <summary>
    ///     <c>major * 10 + minor</c> for a version this proxy speaks; zero (not recorded) for anything else, so a
    ///     version that cannot be represented falls back to the raw <c>Request</c>/<c>Response</c> value.
    /// </summary>
    private static byte EncodeLegVersion(Version version) =>
        version.Major is >= 1 and <= 3 && version.Minor is 0 or 1 && version.Build < 0
            ? (byte)(version.Major * 10 + version.Minor)
            : (byte)0;

    private static Version DecodeLegVersion(byte code) => code switch
    {
        10 => HttpHeader.Version10,
        11 => HttpHeader.Version11,
        20 => HttpHeader.Version20,
        30 => HttpHeader.Version30,
        _ => new Version(code / 10, code % 10)
    };

    /// <summary>
    ///     PID of the local client process for this session (Windows, Linux, and macOS).
    ///     Remote clients, unsupported platforms, and unresolved sockets yield a non-positive value.
    ///     See <see cref="ClientProcessId.IsSupported"/>.
    /// </summary>
    public Lazy<int> ProcessId { get; internal set; }

    /// <summary>
    ///     Is Https?
    /// </summary>
    public bool IsHttps => Request.IsHttps;

    /// <summary>
    ///     Set the tcp connection to server used by this webclient
    /// </summary>
    /// <param name="serverConnection">Instance of <see cref="TcpServerConnection" /></param>
    internal void SetConnection(TcpServerConnection serverConnection)
    {
        serverConnection.LastAccess = DateTime.UtcNow;
        serverConnection.LastAccessTick64 = Environment.TickCount64;
        connection = serverConnection;
        // Overwrite any previously bound multiplexed (e.g. QUIC) metadata so TCP fallback is accurate.
        BindUpstreamConnection(serverConnection);
    }

    /// <summary>
    ///     Bind the metadata of a multiplexed HTTP/2 origin connection without transferring HTTP/1.1 TCP
    ///     stream ownership, so <c>ServerConnectionId</c>, <c>ServerRemoteEndPoint</c> and
    ///     <c>UpstreamConnectionTiming</c> are visible while <see cref="HasConnection" /> stays false
    ///     (H1 syphon/drain must not touch the shared socket).
    /// </summary>
    internal void BindUpstreamConnection(TcpServerConnection serverConnection)
    {
        BindUpstreamConnection(serverConnection.Id, serverConnection.RemoteEndPoint, serverConnection.Timing);
    }

    /// <summary>
    ///     Bind the metadata of a multiplexed QUIC (HTTP/3) origin connection. A later
    ///     <see cref="SetConnection" /> overwrites it, keeping TCP fallback accurate.
    /// </summary>
    internal void BindUpstreamConnection(QuicServerConnection quicConnection)
    {
        BindUpstreamConnection(quicConnection.Id, quicConnection.RemoteEndPoint, quicConnection.Timing);
    }

    /// <summary>
    ///     Snapshots upstream connection metadata by value. Read eagerly rather than through the
    ///     connection object because the socket/QUIC handle may be torn down before a consumer reads
    ///     <c>ServerRemoteEndPoint</c> in a later event.
    /// </summary>
    internal void BindUpstreamConnection(long id, IPEndPoint? remoteEndPoint,
        UpstreamConnectionTiming? timing)
    {
        upstreamConnectionId = id;
        upstreamRemoteEndPoint = remoteEndPoint;
        upstreamConnectionTiming = timing;
    }

    /// <summary>
    ///     Resolves the HTTP version that will actually be declared to the origin on the request line, per
    ///     <paramref name="originHttpVersionPolicy" />. Exposed so a caller that needs to know the outcome
    ///     <em>before</em> <see cref="SendRequest" /> writes headers - e.g. to decide whether
    ///     <c>Transfer-Encoding: chunked</c> must first be downgraded to buffered <c>Content-Length</c>
    ///     framing, since HTTP/1.0 has no chunked transfer-coding at all - does not have to re-derive this
    ///     logic and risk it drifting out of sync with what <see cref="SendRequest" /> actually sends.
    /// </summary>
    internal static Version ResolveOriginHttpVersion(Version requestHttpVersion,
        OriginHttpVersionPolicy originHttpVersionPolicy)
    {
        if (originHttpVersionPolicy == OriginHttpVersionPolicy.NormalizeToHttp11 &&
            requestHttpVersion == HttpHeader.Version10)
            return HttpHeader.Version11;

        return requestHttpVersion;
    }

    /// <summary>
    ///     Prepare and send the http(s) request
    /// </summary>
    /// <returns></returns>
    internal ValueTask SendRequest(bool enable100ContinueBehaviour, bool isTransparent,
        OriginHttpVersionPolicy originHttpVersionPolicy, CancellationToken cancellationToken)
    {
        return SendRequest(enable100ContinueBehaviour, isTransparent, originHttpVersionPolicy,
            deferHeadersForBody: false, cancellationToken);
    }

    /// <summary>
    ///     Prepare and send the http(s) request. With <paramref name="deferHeadersForBody" /> the header block is
    ///     held (see <see cref="HttpStream.TryDeferHeaders" />) and leaves in the same write as the first request
    ///     body bytes, which the caller must copy next without waiting for anything else. Never held for an
    ///     <c>Expect: 100-continue</c> exchange, whose headers must reach the origin first.
    /// </summary>
    internal ValueTask SendRequest(bool enable100ContinueBehaviour, bool isTransparent, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        OriginHttpVersionPolicy originHttpVersionPolicy, bool deferHeadersForBody,
        CancellationToken cancellationToken)
    {
        RequestSentOnReusedConnection = Connection.MarkExchangeStarted();

        var upstreamProxy = Connection.UpStreamProxy;

        var useUpstreamProxy = upstreamProxy != null &&
                               TcpConnectionFactory.IsHttpUpstreamHop(upstreamProxy.ProxyType) &&
                               !Connection.IsHttps;

        var serverStream = Connection.Stream;

        string? upstreamProxyUserName = null;
        string? upstreamProxyPassword = null;

        string? url = null;
        if (useUpstreamProxy)
        {
            // Upstream HTTP proxies require absolute-form targets and may need Proxy-Authorization.
            // This applies to both explicit and transparent client-facing endpoints (#964): previously
            // the transparent branch skipped credential injection, so Basic-auth upstream proxies
            // returned 407 for plain HTTP even when UserName/Password were configured.
            //
            // Preserve the original request target verbatim rather than serialising through
            // System.Uri, which may normalise percent-encoding or drop non-ASCII characters.
            // Request.Url builds the absolute-form URL directly from the raw RequestUriString8
            // bytes (decoded/re-encoded via ISO-8859-1), so the upstream proxy receives exactly
            // what the client sent (or what a BeforeRequest handler wrote).
            url = Request.Url;

            if (!upstreamProxy!.UseDefaultCredentials &&
                !string.IsNullOrEmpty(upstreamProxy.UserName) && upstreamProxy.Password != null)
            {
                // A scheme-driven handshake (Digest, Negotiate/NTLM, ...) already put its own value on the
                // request. Adding Basic here as well would send two Proxy-Authorization headers, and the
                // upstream proxy would read the Basic one first - silently discarding the handshake this
                // proxy just completed.
                if (Request.Headers.GetFirstHeader(KnownHeaders.ProxyAuthorization) == null)
                {
                    upstreamProxyUserName = upstreamProxy.UserName;
                    upstreamProxyPassword = upstreamProxy.Password;
                }
            }
        }
        else if (!isTransparent)
        {
            if (UriExtensions.GetScheme(Request.RequestUriString8).Length == 0)
                url = Request.RequestUriString;
            else
                url = Request.RequestUri.GetOriginalPathAndQuery();
        }

        if (url == string.Empty) url = "/";

        // The origin-bound wire version defaults to whatever the client itself declared (pass-through); it is
        // never written back onto Request.HttpVersion itself, which stays the client-facing version that event
        // handlers observe (see OriginHttpVersionPolicy).
        var originHttpVersion = ResolveOriginHttpVersion(Request.HttpVersion, originHttpVersionPolicy);
        if (originHttpVersion == HttpHeader.Version11 && Request.HttpVersion == HttpHeader.Version10)
        {
            // Some origins that are only conditionally HTTP/1.1-compliant still mirror the persistence implied
            // by whatever version/headers they were sent rather than trusting HTTP/1.1's persistent-by-default
            // rule; explicitly asking for "keep-alive" maximizes compatibility with that class of origin. An
            // explicit client "Connection: close" is still honored verbatim - normalizing the origin-facing
            // version never overrides an explicit request to close.
            var connectionHeader = Request.Headers.GetHeaderValueOrNull(KnownHeaders.Connection);
            if (connectionHeader == null ||
                connectionHeader.EqualsIgnoreCase(KnownHeaders.ConnectionKeepAlive.String))
                Request.Headers.SetOrAddHeaderValue(KnownHeaders.Connection,
                    KnownHeaders.ConnectionKeepAlive.String);
        }

        // prepare the request & headers
        var headerBuilder = HeaderBuilder.Rent();
        ValueTask writeVt;
        try
        {
            if (url != null)
                headerBuilder.WriteRequestLine(Request.Method, url, originHttpVersion);
            else
                headerBuilder.WriteRequestLine(Request.Method, Request.RequestUriString8, originHttpVersion);
            // Transparent reverse: strip hop-by-hop Connection: close so NC clients do not force
            // the origin to close (keeps the upstream pool warm). HTTP/1.0 Connection: keep-alive
            // is left intact — 1.0 is non-persistent unless the origin sees that opt-in.
            if (isTransparent)
                Request.StripHopByHopConnectionForTransparentOrigin();
            headerBuilder.WriteHeaders(Request.Headers, !isTransparent, upstreamProxyUserName,
                upstreamProxyPassword, Request.UpstreamCleartextHostOverride);

            if (deferHeadersForBody && serverStream.IsNetworkStream && !Request.ExpectContinue
                && serverStream.TryDeferHeaders(headerBuilder))
                writeVt = default;
            else
                writeVt = serverStream.WriteHeadersAsync(headerBuilder, cancellationToken);
        }
        catch
        {
            HeaderBuilder.Return(headerBuilder);
            throw;
        }

        if (writeVt.IsCompletedSuccessfully)
        {
            HeaderBuilder.Return(headerBuilder);
            if (enable100ContinueBehaviour && Request.ExpectContinue)
                return SendRequestExpectContinueAsync(cancellationToken);

            return default;
        }

        return SendRequestAwaitWriteAsync(writeVt, headerBuilder, enable100ContinueBehaviour,
            cancellationToken);
    }

    private async ValueTask SendRequestAwaitWriteAsync(ValueTask writeVt, HeaderBuilder headerBuilder,
        bool enable100ContinueBehaviour, CancellationToken cancellationToken)
    {
        try
        {
            await writeVt;
        }
        finally
        {
            HeaderBuilder.Return(headerBuilder);
        }

        if (enable100ContinueBehaviour && Request.ExpectContinue)
            await SendRequestExpectContinueAsync(cancellationToken);
    }

    private async ValueTask SendRequestExpectContinueAsync(CancellationToken cancellationToken)
    {
        await ReceiveResponse(cancellationToken);

        if (Response.StatusCode == (int)HttpStatusCode.Continue)
            Request.ExpectationSucceeded = true;
        else
            Request.ExpectationFailed = true;
    }

    /// <summary>
    ///     Receive and parse the http response from server
    /// </summary>
    /// <returns></returns>
    internal ValueTask ReceiveResponse(CancellationToken cancellationToken)
    {
        // return if this is already read
        if (Response.StatusCode != 0) return default;

        Response.RequestMethod = Request.Method;
        if (HasConnection)
            Connection.Stream.PrepareResponseCapture(Response);

        ValueTask<ResponseStatusInfo?> statusVt;
        try
        {
            statusVt = Connection.Stream.ReadResponseStatus(cancellationToken);
        }
        catch (FormatException ex) when (CanRetryMalformedStatusLine())
        {
            throw MalformedStatusLine(ex);
        }

        if (!statusVt.IsCompletedSuccessfully)
            return ReceiveResponseSlowAsync(statusVt, cancellationToken);

        return ReceiveResponseAfterStatus(statusVt.Result, cancellationToken);
    }

    private ValueTask ReceiveResponseAfterStatus(ResponseStatusInfo? httpStatus,
        CancellationToken cancellationToken)
    {
        if (httpStatus == null)
        {
            if (HasConnection)
                Connection.Stream.EndHeaderCapture();
            // EOF before any response bytes: typically a stale pooled keep-alive connection.
            // Only replay-safe for idempotent methods with a replayable body (same gate as
            // malformed status). A POST that already reached the origin must not be replayed.
            if (CanRetryEofBeforeResponse())
                throw new RetryableServerConnectionException(
                    "Server connection was closed before any response was received.");

            throw new IOException(
                $"Server closed the connection before sending a response ({Request.Method} {Request.Host}, " +
                $"{(RequestSentOnReusedConnection ? "reused" : "fresh")} connection).");
        }

        Response.HttpVersion = httpStatus.Value.Version;
        Response.StatusCode = httpStatus.Value.StatusCode;
        Response.StatusDescription = httpStatus.Value.Description;

        var headersVt = HeaderParser.TryReadHeadersAsync(Connection.Stream, Response.Headers, cancellationToken,
            Connection.Stream.HeaderBudget(isRequest: false));
        if (headersVt.IsCompletedSuccessfully)
        {
            Connection.Stream.EndHeaderCapture();
            if (!headersVt.Result)
                cancellationToken.ThrowIfCancellationRequested();
            return default;
        }

        return ReceiveResponseAwaitHeadersAsync(headersVt, Connection.Stream, cancellationToken);
    }

    private async ValueTask ReceiveResponseSlowAsync(ValueTask<ResponseStatusInfo?> statusVt,
        CancellationToken cancellationToken)
    {
        ResponseStatusInfo? httpStatus;
        try
        {
            httpStatus = await statusVt;
        }
        catch (FormatException ex) when (CanRetryMalformedStatusLine())
        {
            throw MalformedStatusLine(ex);
        }

        await ReceiveResponseAfterStatus(httpStatus, cancellationToken);
    }

    /// <summary>
    ///     A status-line <see cref="FormatException"/> happens before any response bytes are committed
    ///     to the client, so a replay is possible when the request is replayable (no body, or buffered).
    ///     Unlike EOF-before-response, the origin did answer (with leftover bytes of a desynced
    ///     keep-alive) and has very likely processed the request, so only idempotent GET/HEAD are
    ///     replayed: a POST/PATCH replay could be applied twice.
    /// </summary>
    private bool CanRetryMalformedStatusLine() =>
        (!Request.HasBody || Request.IsBodyRead)
        && Routing.StreamDestinationDispatch.IsIdempotentMethod(Request.Method);

    /// <summary>
    ///     EOF before a single response byte on a keep-alive connection that already carried a request means the
    ///     origin idle-closed it while it sat in the pool: it never read this request. Browsers replay any method
    ///     in that case (Chrome and Firefox resend a POST on a reused socket that closes with no response), and
    ///     the proxy must, because the pooled socket is invisible to the browser and a 502 is not retried.
    ///     The request must still be replayable (no body, or a buffered one); a fresh connection that closes
    ///     without answering may have processed the request, so only idempotent methods are replayed there.
    /// </summary>
    private bool CanRetryEofBeforeResponse() =>
        (!Request.HasBody || Request.IsBodyRead)
        && (Routing.StreamDestinationDispatch.IsIdempotentMethod(Request.Method)
            || (RequestSentOnReusedConnection && Connection.SinceLastExchangeStarted <= StaleSocketReplayWindow));

    /// <summary>
    ///     A socket the origin idle-closed fails the moment the request is written: the FIN is already in flight.
    ///     An EOF that arrives long after the write means the origin accepted the request and then died, so a
    ///     non-idempotent request must not be sent again.
    /// </summary>
    private static readonly TimeSpan StaleSocketReplayWindow = TimeSpan.FromSeconds(5);

    /// <summary>True when the last <see cref="SendRequest" /> was written on a keep-alive connection that had served a request.</summary>
    internal bool RequestSentOnReusedConnection { get; private set; }

    private static RetryableServerConnectionException MalformedStatusLine(FormatException ex) =>
        new("Server returned a response that did not start with an HTTP status line.", ex);

    private static async ValueTask ReceiveResponseAwaitHeadersAsync(ValueTask<bool> headersVt,
        Helpers.HttpStream stream, CancellationToken cancellationToken)
    {
        try
        {
            if (!await headersVt)
                cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            stream.EndHeaderCapture();
        }
    }

    /// <summary>
    ///     Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    internal void FinishSession()
    {
        connection = null;
        upstreamConnectionId = null;
        upstreamRemoteEndPoint = null;
        upstreamConnectionTiming = null;
        OriginSocketUnusableAfterAuthChallenge = false;
        SuspectedChannelBindingMismatch = false;

        ConnectRequest?.FinishSession();
        Request?.FinishSession();
        Response?.FinishSession();

        Data.Clear();
        UserData = null;
    }

    /// <summary>
    ///     Unbinds the origin socket and resets request/response in place for the next keep-alive GET.
    /// </summary>
    internal void ResetForKeepAlive()
    {
        connection = null;
        upstreamConnectionId = null;
        upstreamRemoteEndPoint = null;
        upstreamConnectionTiming = null;
        clientLegHttpVersion = 0;
        originLegHttpVersion = 0;
        CloseServerConnection = false;
        OriginSocketUnusableAfterAuthChallenge = false;
        SuspectedChannelBindingMismatch = false;
        Request.ResetForKeepAlive();
        response?.ResetForKeepAlive();
        data?.Clear();
        UserData = null;
    }

    /// <summary>
    ///     Rebind a pooled lite client onto a new request without allocating a new
    ///     <see cref="HttpWebClient"/> / response shell (H1 terminate-lite hot path).
    /// </summary>
    internal void RebindForTerminateLite(Request request)
    {
        connection = null;
        upstreamConnectionId = null;
        upstreamRemoteEndPoint = null;
        upstreamConnectionTiming = null;
        clientLegHttpVersion = 0;
        originLegHttpVersion = 0;
        CloseServerConnection = false;
        OriginSocketUnusableAfterAuthChallenge = false;
        SuspectedChannelBindingMismatch = false;
        Request = request;
        if (response is not null)
            response.ResetForKeepAlive();
        else
            response = new Response();
        data?.Clear();
        UserData = null;
        UpStreamEndPoint = null;
        UpStreamEndPointIPv4 = null;
        UpStreamEndPointIPv6 = null;
    }

}