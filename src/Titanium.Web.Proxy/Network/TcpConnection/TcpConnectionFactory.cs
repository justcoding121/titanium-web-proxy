using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Upstream;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.Network.Socks;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.ProxySocket;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
///     A class that manages Tcp Connection to server used by this proxy server.
/// </summary>
internal partial class TcpConnectionFactory : IDisposable
{

    /// <summary>
    ///     Maximum number of upstream CONNECT rejection body bytes retained for diagnostics.
    /// </summary>
    private const int UpstreamProxyRejectionBodyPreviewLimit = 4096;

    /// <summary>
    ///     RFC 8305 "Happy Eyeballs" stagger: how long a connection attempt to one resolved address is
    ///     given to succeed before a concurrent attempt to the next resolved address is also raced
    ///     alongside it. 250ms matches the upper end of RFC 8305's recommended 150-250ms range - long
    ///     enough that a healthy address almost always wins outright, short enough that a broken address
    ///     family (the case this exists for) does not visibly delay the connection.
    /// </summary>
    private const int HappyEyeballsAttemptDelayMs = 250;

    private static readonly string[] UpstreamProxyAuthenticationSchemes = { "Negotiate", "NTLM", "Kerberos" };

    // Tcp server connection pool. Hot rent and release touch only the per-key bucket.
    private readonly ConcurrentDictionary<string, ConnectionBucket> cache = new();

    // Present only for pool keys whose cluster set MaxConnectionsPerServer.
    private readonly ConcurrentDictionary<string, ConnectionBudget> budgets = new();

    internal int BudgetCountForTests => budgets.Count;

    internal int BudgetOpenForTests()
    {
        var total = 0;
        foreach (var budget in budgets.Values)
        {
            total += budget.Open;
        }

        return total;
    }

    internal int BudgetWaitersForTests()
    {
        var total = 0;
        foreach (var budget in budgets.Values)
        {
            total += budget.Waiters;
        }

        return total;
    }

    // Tcp connections waiting to be disposed by cleanup task
    private readonly ConcurrentBag<TcpServerConnection> disposalBag = new();

    /// <summary>
    ///     Guards bucket creation and removal. Hot rent and release do not take it.
    ///     <see cref="ClearPools" /> and <see cref="Dispose(bool)" /> take the write side, mark every
    ///     bucket removed, and drain it. A release that loses that race sees
    ///     <see cref="ConnectionBucket.IsRemoved" /> after the push and pulls the socket back out.
    /// </summary>
    private readonly ReaderWriterLockSlim poolLock = new(LockRecursionPolicy.NoRecursion);

    private volatile bool _shuttingDown;

    private volatile bool disposed;

    private volatile bool runCleanUpTask = true;

    /// <summary>
    ///     Cancels the <see cref="Task.Delay" /> inside <see cref="ClearOutdatedConnections" /> so the
    ///     background cleanup task can exit promptly when the factory is disposed, rather than sleeping
    ///     for the full 3-second interval before checking <see cref="runCleanUpTask" />.
    /// </summary>
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Task _cleanupTask;

    internal TcpConnectionFactory(ProxyServer server)
    {
        Server = server ?? throw new ArgumentNullException(nameof(server));
        // Run on the thread pool so the first cleanup iteration (which may complete
        // WaitAsync synchronously) cannot block ProxyServer's constructor.
        _cleanupTask = Task.Run(ClearOutdatedConnections, _cleanupCts.Token);
    }

    internal ProxyServer Server { get; }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Drains the connection pool and disposal bag without shutting down the factory.
    ///     Used by <see cref="ProxyServer.Stop" /> / <see cref="ProxyServer.StopAsync" /> so the same
    ///     <see cref="ProxyServer" /> instance can be started again afterwards.
    /// </summary>
    internal void ClearPools()
    {
        if (disposed) return;

        try
        {
            poolLock.EnterWriteLock();
            DrainAndClearBuckets();
        }
        finally
        {
            poolLock.ExitWriteLock();
        }

        DrainDisposalBag();
    }

    internal static string GetConnectionCacheKey(string remoteHostName, int remotePort, // NOSONAR S107 -- Parameters define the connection identity and are kept explicit to avoid risky call-site churn.
        bool isHttps, List<SslApplicationProtocol>? applicationProtocols,
        IPEndPoint? upStreamEndPoint, IExternalProxy? externalProxy,
        string? connectHost = null, int? connectPort = null,
        IPEndPoint? upStreamEndPointIPv4 = null, IPEndPoint? upStreamEndPointIPv6 = null,
        string? clusterKey = null)
    {
        // http version is ignored since its an application level decision b/w HTTP 1.0/1.1
        // also when doing connect request MS Edge browser sends http 1.0 but uses 1.1 after server sends 1.1 its response.
        // That can create cache miss for same server connection unnecessarily especially when prefetching with Connect.
        // http version 2 is separated using applicationProtocols below.
        var cacheKeyBuilder = new StringBuilder();
        cacheKeyBuilder.Append(remoteHostName);
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(remotePort);
        cacheKeyBuilder.Append('-');

        // a fixed forward target changes the actual connection destination while keeping
        // remoteHostName for TLS/identity, so it must be part of the cache key.
        if (!string.IsNullOrEmpty(connectHost))
        {
            cacheKeyBuilder.Append(connectHost);
            cacheKeyBuilder.Append('-');
            cacheKeyBuilder.Append(connectPort ?? remotePort);
            cacheKeyBuilder.Append('-');
        }

        // when creating Tcp client isConnect won't matter
        cacheKeyBuilder.Append(isHttps);

        AppendApplicationProtocolsToCacheKey(cacheKeyBuilder, applicationProtocols);

        // Include generic + family-specific bind endpoints so dual-stack adapter selection
        // never shares pool buckets across different local NICs (issue #951).
        UpStreamEndPointSelector.AppendToCacheKey(cacheKeyBuilder, upStreamEndPoint,
            upStreamEndPointIPv4, upStreamEndPointIPv6);

        if (externalProxy != null)
        {
            AppendExternalProxyToCacheKey(cacheKeyBuilder, externalProxy);
            // Ordered chain: next hop identity must separate pool buckets (issue #909).
            if (externalProxy.NextHop != null)
            {
                cacheKeyBuilder.Append("-next-");
                AppendExternalProxyToCacheKey(cacheKeyBuilder, externalProxy.NextHop);
            }
        }

        if (!string.IsNullOrEmpty(clusterKey))
        {
            cacheKeyBuilder.Append("-cluster-");
            cacheKeyBuilder.Append(clusterKey);
        }

        return cacheKeyBuilder.ToString();
    }

    /// <summary>
    ///     Appends ALPN protocols in a deterministic order without LINQ <c>OrderBy</c> allocations.
    /// </summary>
    private static void AppendApplicationProtocolsToCacheKey(StringBuilder cacheKeyBuilder,
        List<SslApplicationProtocol>? applicationProtocols)
    {
        if (applicationProtocols == null || applicationProtocols.Count == 0) return;

        if (applicationProtocols.Count == 1)
        {
            cacheKeyBuilder.Append('-');
            cacheKeyBuilder.Append(applicationProtocols[0]);
            return;
        }

        var sorted = new SslApplicationProtocol[applicationProtocols.Count];
        applicationProtocols.CopyTo(sorted);
        Array.Sort(sorted, static (a, b) =>
            string.CompareOrdinal(a.ToString(), b.ToString()));

        foreach (var protocol in sorted)
        {
            cacheKeyBuilder.Append('-');
            cacheKeyBuilder.Append(protocol);
        }
    }

    /// <summary>
    ///     Produces a short, stable fingerprint of proxy credentials so that connections with
    ///     different credentials do not collide in the pool, without keeping the plaintext
    ///     password inside the long-lived cache key string.
    /// </summary>
    internal static string GetCredentialFingerprint(string? userName, string? password)
    {
        if (string.IsNullOrEmpty(userName) && string.IsNullOrEmpty(password)) return string.Empty;

        // NUL separator cannot appear in the individual parts, avoiding ambiguity between
        // e.g. ("ab", "c") and ("a", "bc").
        var material = (userName ?? string.Empty) + "\0" + (password ?? string.Empty);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToBase64String(hash);
    }

    private static void AppendExternalProxyToCacheKey(StringBuilder cacheKeyBuilder, IExternalProxy externalProxy)
    {
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(externalProxy.HostName);
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(externalProxy.Port);
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(externalProxy.ProxyType);
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(externalProxy.ProxyDnsRequests);
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(externalProxy.UseDefaultCredentials);
        cacheKeyBuilder.Append('-');
        cacheKeyBuilder.Append(GetCredentialFingerprint(externalProxy.UserName, externalProxy.Password));
    }

    /// <summary>
    ///     Resolves the upstream proxy actually used for a destination, applying the same
    ///     bypass rules as connection creation (proxy == destination, or BypassLocalhost for
    ///     local addresses). Returns null when the connection is made directly.
    ///     Keeping this in sync with connection creation ensures the cache key reflects the real route.
    /// </summary>
    internal static IExternalProxy? GetEffectiveUpstreamProxy(IExternalProxy? externalProxy, string remoteHostName,
        int remotePort)
    {
        if (externalProxy == null) return null;

        if (externalProxy.HostName == remoteHostName && externalProxy.Port == remotePort) return null;

        if (externalProxy.BypassLocalhost &&
            NetworkHelper.IsLocalIpAddress(remoteHostName, externalProxy.ProxyDnsRequests))
            return null;

        return externalProxy;
    }

    /// <summary>
    ///     True when this failed attempt used the failover plan's current candidate and another candidate
    ///     remains. Guards against advancing the plan for an attempt that was already a retry of a later
    ///     candidate, which would otherwise skip entries.
    /// </summary>
    /// <param name="failover">The plan recorded by system upstream discovery.</param>
    /// <param name="attempted">The upstream this attempt used, or <see langword="null" /> for DIRECT.</param>
    /// <returns><see langword="true" /> when the caller should retry with the next candidate.</returns>
    internal static bool HasRemainingFailoverCandidate(UpstreamFailoverState failover, IExternalProxy? attempted)
    {
        ArgumentNullException.ThrowIfNull(failover);
        if (!failover.HasNext) return false;

        var current = failover.Current;
        if (current.IsDirect) return attempted is null;
        return attempted is not null &&
               current.Port == attempted.Port &&
               string.Equals(current.HostName, attempted.HostName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Checks that a pooled connection's negotiated ALPN protocol is acceptable for a request
    ///     that asked for the given protocols. Prevents e.g. reusing an HTTP/1.1-negotiated connection
    ///     (that was created while requesting HTTP/2) for a request that requires HTTP/2.
    /// </summary>
    private static bool IsNegotiatedProtocolCompatible(TcpServerConnection connection,
        List<SslApplicationProtocol>? requestedProtocols)
    {
        return IsNegotiatedProtocolCompatible(connection.NegotiatedApplicationProtocol, requestedProtocols);
    }

    internal static bool IsNegotiatedProtocolCompatible(SslApplicationProtocol negotiated,
        List<SslApplicationProtocol>? requestedProtocols)
    {
        if (requestedProtocols == null || requestedProtocols.Count == 0) return true;

        // default => not a TLS/ALPN connection (plain HTTP) or unknown; nothing to verify.
        if (negotiated == default) return true;

        return requestedProtocols.Contains(negotiated);
    }

    /// <summary>
    ///     Gets the connection cache key.
    /// </summary>
    /// <param name="server">The server.</param>
    /// <param name="session">The session event arguments.</param>
    /// <param name="applicationProtocol">The application protocol.</param>
    /// <returns></returns>
    internal static async Task<string> GetConnectionCacheKey(ProxyServer server, SessionEventArgsBase session,
        SslApplicationProtocol applicationProtocol)
    {
        List<SslApplicationProtocol>? applicationProtocols = null;
        if (applicationProtocol != default)
        {
            if (applicationProtocol == SslApplicationProtocol.Http11)
                applicationProtocols = SslExtensions.Http11ProtocolAsList;
            else if (applicationProtocol == SslApplicationProtocol.Http2)
                applicationProtocols = SslExtensions.Http2ProtocolAsList;
            else
                applicationProtocols = new List<SslApplicationProtocol> { applicationProtocol };
        }

        var customUpStreamProxy = session.CustomUpStreamProxy;

        var isHttps = session.IsHttps;
        if (customUpStreamProxy == null && server.GetCustomUpStreamProxyFunc != null)
            customUpStreamProxy = await server.GetCustomUpStreamProxyFunc(session);

        session.CustomUpStreamProxyUsed = customUpStreamProxy;

        var (originHost, originPort) = session.HttpClient.Request.GetOriginHostPort(isHttps ? 443 : 80);
        var (upStreamEndPoint, upStreamEndPointIPv4, upStreamEndPointIPv6) =
            ResolveConfiguredUpStreamEndPoints(session, server);
        var upStreamProxy = customUpStreamProxy ?? (isHttps ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy);

        // resolve the effective proxy (post-bypass) so the key matches the connection's actual route
        upStreamProxy = GetEffectiveUpstreamProxy(upStreamProxy, originHost, originPort);

        // Mirror the connectHost/connectPort logic from GetServerConnection so that the key
        // computed here is identical to the key stored on connections created by that method.
        var (connectHost, connectPort) = ResolveConnectTarget(session);

        return GetConnectionCacheKey(originHost, originPort, isHttps, applicationProtocols, upStreamEndPoint,
            upStreamProxy, connectHost, connectPort, upStreamEndPointIPv4, upStreamEndPointIPv6,
            session.ClusterConnectionKey);
    }

    private static (IPEndPoint? Generic, IPEndPoint? IPv4, IPEndPoint? IPv6) ResolveConfiguredUpStreamEndPoints(
        SessionEventArgsBase session, ProxyServer server)
    {
        return (
            session.HttpClient.UpStreamEndPoint ?? server.UpStreamEndPoint,
            session.HttpClient.UpStreamEndPointIPv4 ?? server.UpStreamEndPointIPv4,
            session.HttpClient.UpStreamEndPointIPv6 ?? server.UpStreamEndPointIPv6);
    }

    /// <summary>
    ///     Prefer per-session route dispatch override; else transparent ForwardHost.
    /// </summary>
    private static (string? Host, int? Port) ResolveConnectTarget(SessionEventArgsBase session)
    {
        if (session.UpstreamConnectHost is { Length: > 0 } routedHost)
            return (routedHost, session.UpstreamConnectPort);

        // A NAT-redirected listener's original destination names the real origin, so it outranks a static
        // forward target (which exists only as the fallback for a listener that has no resolver).
        if (session.ClientConnection.OriginalDestination is { } original)
            return (original.HostName, original.Port);

        if (session.ProxyEndPoint is TransparentBaseProxyEndPoint transparentEndPoint
            && !string.IsNullOrEmpty(transparentEndPoint.ForwardHost))
            return (transparentEndPoint.ForwardHost, transparentEndPoint.ForwardPort);

        return (null, null);
    }


    /// <summary>
    ///     Create a server connection.
    /// </summary>
    /// <param name="proxyServer">The proxy server.</param>
    /// <param name="session">The session event arguments.</param>
    /// <param name="isConnect">Is this a CONNECT request.</param>
    /// <param name="applicationProtocol"></param>
    /// <param name="noCache">if set to <c>true</c> [no cache].</param>
    /// <param name="cancellationToken">The cancellation token for this async task.</param>
    /// <returns></returns>
    internal Task<TcpServerConnection> GetServerConnection(ProxyServer proxyServer, SessionEventArgsBase session,
        bool isConnect,
        SslApplicationProtocol applicationProtocol, bool noCache, CancellationToken cancellationToken)
    {
        List<SslApplicationProtocol>? applicationProtocols = null;
        if (applicationProtocol != default)
        {
            // Reuse static singleton lists for the common ALPN values — avoids a List<> alloc on
            // every new-connection TLS terminate (and every pooled origin get).
            if (applicationProtocol == SslApplicationProtocol.Http11)
                applicationProtocols = SslExtensions.Http11ProtocolAsList;
            else if (applicationProtocol == SslApplicationProtocol.Http2)
                applicationProtocols = SslExtensions.Http2ProtocolAsList;
            else
                applicationProtocols = new List<SslApplicationProtocol> { applicationProtocol };
        }

        return GetServerConnection(proxyServer, session, isConnect, applicationProtocols, noCache, false,
            cancellationToken)!;
    }

    /// <summary>
    ///     Create a server connection.
    /// </summary>
    /// <param name="proxyServer">The proxy server.</param>
    /// <param name="session">The session event arguments.</param>
    /// <param name="isConnect">Is this a CONNECT request.</param>
    /// <param name="applicationProtocols"></param>
    /// <param name="noCache">if set to <c>true</c> [no cache].</param>
    /// <param name="prefetch">if set to <c>true</c> [prefetch].</param>
    /// <param name="cancellationToken">The cancellation token for this async task.</param>
    /// <returns></returns>
    internal async Task<TcpServerConnection?> GetServerConnection(ProxyServer proxyServer, SessionEventArgsBase session,
        bool isConnect,
        List<SslApplicationProtocol>? applicationProtocols, bool noCache, bool prefetch,
        CancellationToken cancellationToken)
    {
        var customUpStreamProxy = session.CustomUpStreamProxy;

        var isHttps = session.IsHttps;
        if (customUpStreamProxy == null && proxyServer.GetCustomUpStreamProxyFunc != null)
            customUpStreamProxy = await proxyServer.GetCustomUpStreamProxyFunc(session);

        session.CustomUpStreamProxyUsed = customUpStreamProxy;

        var request = session.HttpClient.Request;
        // H2/H3 :authority is typically hostname-only for the default port.
        // Defaulting to 80 here made HTTPS TCP fallbacks (e.g. H2→H3 bridge after
        // QUIC failure) attempt TLS against port 80, which surfaces as
        // AuthenticationException: "Cannot determine the frame size or a corrupted frame".
        var (host, port) = request.GetOriginHostPort(isHttps ? 443 : 80);

        var (upStreamEndPoint, upStreamEndPointIPv4, upStreamEndPointIPv6) =
            ResolveConfiguredUpStreamEndPoints(session, proxyServer);
        var upStreamProxy = customUpStreamProxy ??
                            (isHttps ? proxyServer.UpStreamHttpsProxy : proxyServer.UpStreamHttpProxy);

        // Route dispatch may override connect target; else transparent ForwardHost.
        // host/port stay the request authority for TLS SNI and Host header.
        var (connectHost, connectPort) = ResolveConnectTarget(session);

        return await GetServerConnection(proxyServer, host, port, session.HttpClient.Request.HttpVersion, isHttps,
            applicationProtocols, isConnect, session, upStreamEndPoint, upStreamProxy, noCache, prefetch,
            cancellationToken, connectHost, connectPort, upStreamEndPointIPv4, upStreamEndPointIPv6);
    }

    /// <summary>
    ///     Gets a TCP connection to server from connection pool.
    /// </summary>
    /// <param name="proxyServer">The current ProxyServer instance.</param>
    /// <param name="remoteHostName">The remote hostname.</param>
    /// <param name="remotePort">The remote port.</param>
    /// <param name="httpVersion">The http version to use.</param>
    /// <param name="isHttps">Is this a HTTPS request.</param>
    /// <param name="applicationProtocols">The list of HTTPS application level protocol to negotiate if needed.</param>
    /// <param name="isConnect">Is this a CONNECT request.</param>
    /// <param name="sessionArgs">The session event arguments.</param>
    /// <param name="upStreamEndPoint">The local upstream endpoint to make request via.</param>
    /// <param name="externalProxy">The external proxy to make request via.</param>
    /// <param name="noCache">Not from cache/create new connection.</param>
    /// <param name="prefetch">if set to <c>true</c> [prefetch].</param>
    /// <param name="cancellationToken">The cancellation token for this async task.</param>
    /// <param name="createGate">
    ///     When set, acquired only around <see cref="CreateServerConnection" /> after a pool miss
    ///     (and released before return). Pool hits never wait. Used by H2→H1 HTTPS SoftCap.
    /// </param>
    /// <returns></returns>
    internal async Task<TcpServerConnection?> GetServerConnection(ProxyServer proxyServer, string remoteHostName, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        int remotePort,
        Version httpVersion, bool isHttps, List<SslApplicationProtocol>? applicationProtocols, bool isConnect,
        SessionEventArgsBase sessionArgs, IPEndPoint? upStreamEndPoint, IExternalProxy? externalProxy,
        bool noCache, bool prefetch, CancellationToken cancellationToken,
        string? connectHost = null, int? connectPort = null,
        IPEndPoint? upStreamEndPointIPv4 = null, IPEndPoint? upStreamEndPointIPv6 = null,
        SemaphoreSlim? createGate = null,
        string? precomputedCacheKey = null,
        int pinnedShardIndex = -1)
    {
        // Outbound TLS version is product policy — never copy inbound ClientConnection.SslProtocol.
        // QUIC inbound is always Tls13; mirroring it made H3→HTTPS-TCP offer TLS 1.3-only and
        // fail on macOS SecureTransport (no TLS 1.3 client). Inbound/outbound are independent
        // handshakes (H3→H1, H2→H1, etc.). CreateServerConnection resolves the mask below.
        var sslProtocol = SslProtocols.None;

        // A host known to authenticate with NTLM/Negotiate cannot complete a connection-bound handshake on
        // an HTTP/2 stream (RFC 7540 §9.1.2), so offer only http/1.1 up front instead of letting every
        // request fail on an h2 stream first. Forcing the ALPN also invalidates a precomputed pool key,
        // which was built from the unforced protocol list.
        if (TryForceHttp11ForWinAuthHost(proxyServer, remoteHostName, isHttps))
        {
            applicationProtocols = SslExtensions.Http11ProtocolAsList;
            precomputedCacheKey = null;
        }

        IPEndPoint? resolvedV4 = upStreamEndPointIPv4;
        IPEndPoint? resolvedV6 = upStreamEndPointIPv6;
        string cacheKey;
        if (precomputedCacheKey != null)
        {
            // Transparent reverse fast path: endpoint already cached the pool key — skip
            // GetConnectionCacheKey StringBuilder + bind-endpoint resolve + proxy bypass.
            cacheKey = precomputedCacheKey;
        }
        else
        {
            // Prefer explicitly passed family endpoints; otherwise take session/server configuration.
            var configured = ResolveConfiguredUpStreamEndPoints(sessionArgs, proxyServer);
            upStreamEndPoint ??= configured.Generic;
            resolvedV4 ??= configured.IPv4;
            resolvedV6 ??= configured.IPv6;

            // resolve the effective proxy (post-bypass) so that direct and proxied connections to the
            // same destination don't collide in the pool, and so the connection's stored key matches.
            externalProxy = GetEffectiveUpstreamProxy(externalProxy, remoteHostName, remotePort);

            cacheKey = GetConnectionCacheKey(remoteHostName, remotePort,
                isHttps, applicationProtocols, upStreamEndPoint, externalProxy, connectHost, connectPort,
                resolvedV4, resolvedV6, sessionArgs.ClusterConnectionKey);
        }

        upStreamEndPointIPv4 = resolvedV4;
        upStreamEndPointIPv6 = resolvedV6;

        if (TryRentFromPool(proxyServer, cacheKey, noCache, applicationProtocols, pinnedShardIndex, out var pooled))
            return pooled;

        if (sessionArgs.UpstreamHttpClient?.MaxConnectionsPerServer is int maxConnections && maxConnections > 0)
        {
            var connect = new TcpConnectOptions
            {
                RemoteHostName = remoteHostName,
                RemotePort = remotePort,
                HttpVersion = httpVersion,
                IsHttps = isHttps,
                SslProtocol = sslProtocol,
                ApplicationProtocols = applicationProtocols,
                IsConnect = isConnect,
                ProxyServer = proxyServer,
                SessionArgs = sessionArgs,
                UpStreamEndPoint = upStreamEndPoint,
                ExternalProxy = externalProxy,
                CacheKey = cacheKey,
                Prefetch = prefetch,
                CancellationToken = cancellationToken,
                ConnectHost = connectHost,
                ConnectPort = connectPort,
                UpStreamEndPointIPv4 = upStreamEndPointIPv4,
                UpStreamEndPointIPv6 = upStreamEndPointIPv6,
                PinnedShardIndex = pinnedShardIndex,
            };
            return await CreateWithinBudget(connect, createGate, maxConnections, noCache);
        }

        if (createGate != null)
        {
            await createGate.WaitAsync(cancellationToken);
            try
            {
                // Another waiter may have filled the pool while we queued.
                if (TryRentFromPool(proxyServer, cacheKey, noCache, applicationProtocols, pinnedShardIndex,
                        out pooled))
                    return pooled;

                return await CreateServerConnection(remoteHostName, remotePort, httpVersion, isHttps, sslProtocol,
                    applicationProtocols, isConnect, proxyServer, sessionArgs, upStreamEndPoint, externalProxy, cacheKey,
                    prefetch, cancellationToken, connectHost, connectPort, upStreamEndPointIPv4, upStreamEndPointIPv6,
                    pinnedShardIndex);
            }
            finally
            {
                createGate.Release();
            }
        }

        return await CreateServerConnection(remoteHostName, remotePort, httpVersion, isHttps, sslProtocol,
            applicationProtocols, isConnect, proxyServer, sessionArgs, upStreamEndPoint, externalProxy, cacheKey,
            prefetch, cancellationToken, connectHost, connectPort, upStreamEndPointIPv4, upStreamEndPointIPv6,
            pinnedShardIndex);
    }

    /// <summary>
    ///     Opens a connection only while the pool key is under its concurrent cap. Pool hits never wait.
    ///     A timeout throws <see cref="UpstreamCapacityException" /> and is not a destination failure.
    /// </summary>
    private readonly struct TcpConnectOptions
    {
        internal required string RemoteHostName { get; init; }
        internal required int RemotePort { get; init; }
        internal required Version HttpVersion { get; init; }
        internal required bool IsHttps { get; init; }
        internal required SslProtocols SslProtocol { get; init; }
        internal List<SslApplicationProtocol>? ApplicationProtocols { get; init; }
        internal required bool IsConnect { get; init; }
        internal required ProxyServer ProxyServer { get; init; }
        internal required SessionEventArgsBase SessionArgs { get; init; }
        internal IPEndPoint? UpStreamEndPoint { get; init; }
        internal IExternalProxy? ExternalProxy { get; init; }
        internal required string CacheKey { get; init; }
        internal required bool Prefetch { get; init; }
        internal required CancellationToken CancellationToken { get; init; }
        internal string? ConnectHost { get; init; }
        internal int? ConnectPort { get; init; }
        internal IPEndPoint? UpStreamEndPointIPv4 { get; init; }
        internal IPEndPoint? UpStreamEndPointIPv6 { get; init; }
        internal int PinnedShardIndex { get; init; }
    }

    private async Task<TcpServerConnection?> CreateWithinBudget(TcpConnectOptions connect,
        SemaphoreSlim? createGate, int maxConnections, bool noCache)
    {
        var sessionArgs = connect.SessionArgs;
        var cacheKey = connect.CacheKey;
        var cancellationToken = connect.CancellationToken;
        var budget = budgets.GetOrAdd(cacheKey, static (_, max) => new ConnectionBudget(max), maxConnections);
        budget.SetMax(maxConnections);
        var deadline = sessionArgs.ConnectTimeout
                       ?? sessionArgs.UpstreamHttpClient?.ConnectTimeout
                       ?? TimeSpan.FromSeconds(5);
        var until = DateTime.UtcNow + deadline;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var claim = await ClaimOrEvictAsync(connect, createGate, budget, noCache, cacheKey, until);
            if (claim.Opened is not null)
            {
                return claim.Opened;
            }

            if (claim.Retry)
            {
                continue;
            }

            budget.EnterWait();
            try
            {
                claim = await ClaimOrEvictAsync(connect, createGate, budget, noCache, cacheKey, until);
                if (claim.Opened is not null)
                {
                    return claim.Opened;
                }

                if (claim.Retry)
                {
                    continue;
                }

                var remaining = until - DateTime.UtcNow;
                var woke = await budget.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
                if (!woke && DateTime.UtcNow >= until)
                {
                    throw new UpstreamCapacityException(cacheKey, budget.Max);
                }
            }
            finally
            {
                budget.ExitWait();
            }
        }
    }

    private readonly struct BudgetClaim
    {
        public TcpServerConnection? Opened { get; init; }
        public bool Retry { get; init; }
    }

    /// <summary>Rents or opens a slot, or asks the caller to try again after an idle eviction.</summary>
    private async Task<BudgetClaim> ClaimOrEvictAsync(TcpConnectOptions connect, SemaphoreSlim? createGate,
        ConnectionBudget budget, bool noCache, string cacheKey, DateTime until)
    {
        var opened = await ClaimBudgetSlotAsync(connect, createGate, budget, noCache);
        if (opened is not null)
        {
            return new BudgetClaim { Opened = opened };
        }

        if (noCache && TryEvictOneIdle(cacheKey))
        {
            return new BudgetClaim { Retry = true };
        }

        if (until <= DateTime.UtcNow)
        {
            throw new UpstreamCapacityException(cacheKey, budget.Max);
        }

        return default;
    }

    /// <summary>
    ///     The slot is released unless <paramref name="attached"/> was set. The check lives outside
    ///     the caller so a successful return is not treated as the only path into the catch.
    /// </summary>
    private static void ReleaseReservedSlot(ConnectionBudget budget, bool attached)
    {
        if (!attached)
        {
            budget.ReleaseSlot();
        }
    }

    private async Task<TcpServerConnection?> ClaimBudgetSlotAsync(
        TcpConnectOptions connect, SemaphoreSlim? createGate, ConnectionBudget budget, bool noCache)
    {
        if (TryRentFromPool(connect.ProxyServer, connect.CacheKey, noCache, connect.ApplicationProtocols,
                connect.PinnedShardIndex, out var pooled))
        {
            return pooled;
        }

        if (budget.TryReserve())
        {
            return await CreateReservedConnection(connect, createGate, budget, noCache);
        }

        return null;
    }

    private async Task<TcpServerConnection?> CreateReservedConnection(TcpConnectOptions connect,
        SemaphoreSlim? createGate, ConnectionBudget budget, bool noCache)
    {
        var remoteHostName = connect.RemoteHostName;
        var remotePort = connect.RemotePort;
        var httpVersion = connect.HttpVersion;
        var isHttps = connect.IsHttps;
        var sslProtocol = connect.SslProtocol;
        var applicationProtocols = connect.ApplicationProtocols;
        var isConnect = connect.IsConnect;
        var proxyServer = connect.ProxyServer;
        var sessionArgs = connect.SessionArgs;
        var upStreamEndPoint = connect.UpStreamEndPoint;
        var externalProxy = connect.ExternalProxy;
        var cacheKey = connect.CacheKey;
        var prefetch = connect.Prefetch;
        var cancellationToken = connect.CancellationToken;
        var connectHost = connect.ConnectHost;
        var connectPort = connect.ConnectPort;
        var upStreamEndPointIPv4 = connect.UpStreamEndPointIPv4;
        var upStreamEndPointIPv6 = connect.UpStreamEndPointIPv6;
        var pinnedShardIndex = connect.PinnedShardIndex;
        var attached = false;
        try
        {
            if (createGate != null)
            {
                await createGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (TryRentFromPool(proxyServer, cacheKey, noCache, applicationProtocols, pinnedShardIndex,
                        out var pooled))
                {
                    budget.ReleaseSlot();
                    return pooled;
                }

                var created = await CreateServerConnection(remoteHostName, remotePort, httpVersion, isHttps, sslProtocol,
                    applicationProtocols, isConnect, proxyServer, sessionArgs, upStreamEndPoint, externalProxy, cacheKey,
                    prefetch, cancellationToken, connectHost, connectPort, upStreamEndPointIPv4, upStreamEndPointIPv6,
                    pinnedShardIndex);
                if (created is null)
                {
                    budget.ReleaseSlot();
                    return null;
                }

                created.AttachBudget(budget);
                attached = true;
                return created;
            }
            finally
            {
                createGate?.Release();
            }
        }
        catch
        {
            ReleaseReservedSlot(budget, attached);
            throw;
        }
    }

    /// <summary>
    ///     Drops one idle pooled socket so a no-cache request (WebSocket, replay) can take its slot.
    ///     The pooled socket still counts as open, so without this the request waits out the connect timeout.
    /// </summary>
    private bool TryEvictOneIdle(string cacheKey)
    {
        if (!cache.TryGetValue(cacheKey, out var bucket) || bucket.IsRemoved)
        {
            return false;
        }

        if (!bucket.TryPop(out var idle) || idle == null)
        {
            return false;
        }

        ScheduleDisposal(idle);
        return true;
    }

    /// <summary>
    ///     Pool hit without a <see cref="SessionEventArgs" /> (H3→H1 session-lite warm path).
    /// </summary>
    internal bool TryRentPooled(ProxyServer proxyServer, string cacheKey,
        List<SslApplicationProtocol>? applicationProtocols, out TcpServerConnection? connection)
        => TryRentFromPool(proxyServer, cacheKey, noCache: false, applicationProtocols, pinnedShardIndex: -1,
            out connection);

    /// <summary>
    ///     Shard-affine pool hit: only returns origins pinned to <paramref name="pinnedShardIndex" />, or the
    ///     shared unpinned bucket when the index is negative.
    /// </summary>
    internal bool TryRentPooled(ProxyServer proxyServer, string cacheKey,
        List<SslApplicationProtocol>? applicationProtocols, int pinnedShardIndex,
        out TcpServerConnection? connection)
        => TryRentFromPool(proxyServer, cacheKey, noCache: false, applicationProtocols, pinnedShardIndex,
            out connection);

    internal static string GetShardPoolKey(string cacheKey, int pinnedShardIndex) =>
        pinnedShardIndex < 0
            ? cacheKey
            : cacheKey + "-shard-" + pinnedShardIndex.ToString(CultureInfo.InvariantCulture);

    private bool TryRentFromPool(ProxyServer proxyServer, string cacheKey, bool noCache,
        List<SslApplicationProtocol>? applicationProtocols, int pinnedShardIndex,
        out TcpServerConnection? connection)
    {
        connection = null;
        if (!proxyServer.EnableConnectionPool || noCache ||
            !cache.TryGetValue(GetShardPoolKey(cacheKey, pinnedShardIndex), out var bucket) || bucket.IsRemoved)
        {
            return false;
        }

        return TryRentFromBucket(proxyServer, bucket, applicationProtocols, out connection);
    }

    /// <summary>Pops one usable socket from a bucket the caller already resolved.</summary>
    internal bool TryRentFromBucket(ProxyServer proxyServer, ConnectionBucket bucket,
        List<SslApplicationProtocol>? applicationProtocols, out TcpServerConnection? connection)
    {
        connection = null;
        if (!proxyServer.EnableConnectionPool || bucket.IsRemoved)
        {
            return false;
        }

        long now = Environment.TickCount64;
        while (bucket.TryPop(out var recentConnection) && recentConnection != null)
        {
            if (!AcceptPooled(proxyServer, recentConnection, applicationProtocols, now))
            {
                continue;
            }

            RememberBucket(recentConnection, bucket);
            ProxyMetrics.PoolReused();
            connection = recentConnection;
            return true;
        }

        return false;
    }

    private static ConnectionBucket RememberBucket(TcpServerConnection connection, ConnectionBucket bucket)
    {
        var current = connection.PoolBucket;
        if (current == null || current.IsRemoved)
        {
            connection.PoolBucket = bucket;
        }

        return bucket;
    }

    /// <summary>
    ///     Opens an origin socket without a <see cref="SessionEventArgs" />.
    ///     A cached key skips the cache-key builder. Pool hits return before any connect.
    /// </summary>
    internal async Task<TcpServerConnection?> GetServerConnection(
        ProxyServer proxyServer,
        string remoteHostName,
        int remotePort,
        bool isHttps,
        List<SslApplicationProtocol>? applicationProtocols,
        IPEndPoint? upStreamEndPoint,
        IExternalProxy? externalProxy,
        CancellationToken cancellationToken,
        string? connectHost,
        int? connectPort,
        string? precomputedCacheKey)
    {
        string cacheKey;
        IExternalProxy? effective = externalProxy;
        if (precomputedCacheKey != null)
        {
            cacheKey = precomputedCacheKey;
        }
        else
        {
            effective = GetEffectiveUpstreamProxy(externalProxy, remoteHostName, remotePort);
            cacheKey = GetConnectionCacheKey(remoteHostName, remotePort, isHttps, applicationProtocols,
                upStreamEndPoint, effective, connectHost, connectPort,
                proxyServer.UpStreamEndPointIPv4, proxyServer.UpStreamEndPointIPv6);
        }

        if (TryRentFromPool(proxyServer, cacheKey, noCache: false, applicationProtocols, pinnedShardIndex: -1,
                out var pooled))
        {
            return pooled;
        }

        return await CreateServerConnection(remoteHostName, remotePort, HttpHeader.Version11, isHttps, SslProtocols.None,
            applicationProtocols, false, proxyServer, null, upStreamEndPoint, effective, cacheKey,
            false, cancellationToken, connectHost, connectPort,
            proxyServer.UpStreamEndPointIPv4, proxyServer.UpStreamEndPointIPv6);
    }

    /// <summary>
    ///     Opens a fresh origin TLS connection for the inline origin-TLS relay. The managed stack is mandatory
    ///     because the inline reactor detaches the traffic keys, and the connection is never rented from the pool
    ///     because it becomes dedicated to the inline pair. The handshake runs off the shard thread.
    /// </summary>
    internal async Task<TcpServerConnection?> GetServerConnectionForInlineOriginTls(
        ProxyServer proxyServer,
        string remoteHostName,
        int remotePort,
        ProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        var applicationProtocols = SslExtensions.Http11ProtocolAsList;
        var effective = GetEffectiveUpstreamProxy(null, remoteHostName, remotePort);
        var cacheKey = GetConnectionCacheKey(remoteHostName, remotePort, true, applicationProtocols,
            proxyServer.UpStreamEndPoint, effective, null, null,
            proxyServer.UpStreamEndPointIPv4, proxyServer.UpStreamEndPointIPv6);

        // A null session skips ServerCertificateValidationCallback, so an untrusted origin would fail the
        // handshake. Build a lightweight session stub when a callback is registered so the same validation
        // policy the session path applies runs for the inline origin-TLS dial.
        if (proxyServer.HasServerCertificateValidationCallback || proxyServer.HasClientCertificateSelectionCallback)
        {
            var stub = new CancellationTokenSource();
            var clientConnection = new InlineOriginSessionClientConnection(proxyServer);
            var placeholder = new HttpClientStream(proxyServer, clientConnection, Stream.Null, proxyServer.BufferPool,
                CancellationToken.None, rentReadBuffer: false);
            var session = new SessionEventArgs(proxyServer, endPoint, placeholder, null, stub) { IsFastPath = true };
            try
            {
                return await CreateServerConnection(remoteHostName, remotePort, HttpHeader.Version11, true,
                    SslProtocols.None, applicationProtocols, false, proxyServer, session,
                    proxyServer.UpStreamEndPoint, effective, cacheKey, false, cancellationToken, null, null,
                    proxyServer.UpStreamEndPointIPv4, proxyServer.UpStreamEndPointIPv6).ConfigureAwait(false);
            }
            finally
            {
                session.Dispose();
                stub.Dispose();
                await placeholder.DisposeAsync().ConfigureAwait(false);
                clientConnection.Dispose();
            }
        }

        return await CreateServerConnection(remoteHostName, remotePort, HttpHeader.Version11, true, SslProtocols.None,
            applicationProtocols, false, proxyServer, null, proxyServer.UpStreamEndPoint, effective, cacheKey,
            false, cancellationToken, null, null,
            proxyServer.UpStreamEndPointIPv4, proxyServer.UpStreamEndPointIPv6).ConfigureAwait(false);
    }

    /// <summary>
    ///     Socket-less client connection used only to carry a session stub through origin certificate validation for
    ///     the inline origin-TLS dial. It is not counted in the TCP client connection total.
    /// </summary>
    private sealed class InlineOriginSessionClientConnection : TcpClientConnection
    {
        internal InlineOriginSessionClientConnection(ProxyServer proxyServer)
            : base(proxyServer, new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 0),
                trackClientConnectionCount: false)
        {
        }
    }

    /// <summary>
    /// Hot keep-alive sockets returned within 2s skip the non-blocking poll.
    /// A failed lease means another renter already owns the socket; do not dispose it.
    /// </summary>
    private bool AcceptPooled(ProxyServer proxyServer, TcpServerConnection recentConnection,
        List<SslApplicationProtocol>? applicationProtocols, long now)
    {
        if (recentConnection.IsDisposalScheduled)
        {
            return false;
        }

        long freshAfter = now - ((proxyServer.ConnectionTimeOutSeconds - 3L) * 1000L);
        bool recentlyUsed = recentConnection.LastAccessTick64 > now - 2000L;
        bool usable = recentConnection.LastAccessTick64 > freshAfter
            && (recentlyUsed || recentConnection.TcpSocket.IsGoodConnection())
            && IsNegotiatedProtocolCompatible(recentConnection, applicationProtocols);
        if (!usable)
        {
            ScheduleDisposal(recentConnection);
            return false;
        }

        return recentConnection.TryEnterLease();
    }

    /// <summary>
    ///     Creates a TCP connection to server
    /// </summary>
    /// <param name="remoteHostName">The remote hostname.</param>
    /// <param name="remotePort">The remote port.</param>
    /// <param name="httpVersion">The http version to use.</param>
    /// <param name="isHttps">Is this a HTTPS request.</param>
    /// <param name="sslProtocol">The SSL protocol.</param>
    /// <param name="applicationProtocols">The list of HTTPS application level protocol to negotiate if needed.</param>
    /// <param name="isConnect">Is this a CONNECT request.</param>
    /// <param name="proxyServer">The current ProxyServer instance.</param>
    /// <param name="sessionArgs">The http session.</param>
    /// <param name="upStreamEndPoint">The local upstream endpoint to make request via.</param>
    /// <param name="externalProxy">The external proxy to make request via.</param>
    /// <param name="cacheKey">The connection cache key</param>
    /// <param name="prefetch">if set to <c>true</c> [prefetch].</param>
    /// <param name="cancellationToken">The cancellation token for this async task.</param>
    /// <returns></returns>
    private async Task<TcpServerConnection?> CreateServerConnection(string remoteHostName, int remotePort, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        Version httpVersion, bool isHttps, SslProtocols sslProtocol, List<SslApplicationProtocol>? applicationProtocols,
        bool isConnect,
        ProxyServer proxyServer, SessionEventArgsBase? sessionArgs, IPEndPoint? upStreamEndPoint,
        IExternalProxy? externalProxy, string cacheKey,
        bool prefetch, CancellationToken cancellationToken,
        string? connectHost = null, int? connectPort = null,
        IPEndPoint? upStreamEndPointIPv4 = null, IPEndPoint? upStreamEndPointIPv6 = null,
        int pinnedShardIndex = -1)
    {
        // The actual destination we open the TCP connection to. When a fixed forward target
        // is configured, this differs from remoteHostName/remotePort which are kept for
        // TLS SNI/certificate validation, the HTTP Host header and connection identity.
        var connectHostName = string.IsNullOrEmpty(connectHost) ? remoteHostName : connectHost;
        var connectPortNumber = connectPort ?? remotePort;

        // Deny TCP origin connects that would loop into one of our TCP listeners.
        // UDP-only QUIC endpoints (Listener == null) share a port number with a distinct transport —
        // matching them here falsely blocks H3→TCP origin when Kestrel reuses that port.
        if (Server.ProxyEndPoints.Any(x => x.Port == connectPortNumber && x.Listener != null)
            && NetworkHelper.IsLocalIpAddress(connectHostName))
            throw new InvalidOperationException(
                $"A client is making HTTP request to one of the listening ports of this proxy {connectHostName}:{connectPortNumber}");

        if (externalProxy != null &&
            Server.ProxyEndPoints.Any(x => x.Port == externalProxy.Port && x.Listener != null) &&
            NetworkHelper.IsLocalIpAddress(externalProxy.HostName))
        {
            // A system/PAC-resolved upstream can legitimately name this very listener (the Inspector is
            // the system proxy, so discovery reads back its own entry). That is a configuration loop,
            // not a client mistake: fall back to DIRECT - the failover plan's terminal candidate -
            // instead of throwing on every request.
            if (sessionArgs?.Extras?.UpstreamFailover is not null)
            {
                ProxyDiagnostics.ReportTrace(proxyServer.Logger,
                    $"Skipping self-referential upstream proxy {externalProxy.HostName}:{externalProxy.Port} " +
                    "resolved from system proxy discovery; falling back to a direct connection.");
                externalProxy = null;
            }
            else
            {
                throw new InvalidOperationException(
                    $"A client is making HTTP request via external proxy to one of the listening ports of this proxy {remoteHostName}:{remotePort}");
            }
        }

        // Prefer an explicit outbound override; otherwise SupportedSslProtocols (default Tls12|Tls13).
        // Do not mirror the inbound client handshake — see GetServerConnection.
        if (proxyServer.SupportedServerSslProtocols != SslProtocols.None)
            sslProtocol = proxyServer.SupportedServerSslProtocols;
        else if (isHttps)
            sslProtocol = proxyServer.SupportedSslProtocols;

        // Fail closed: a configured client certificate or CA file that cannot be used must never fall back to the machine
        // store or an anonymous handshake. The reverse-proxy path answers this as 502 (AuthenticationException).
        if (isHttps && sessionArgs != null && UpstreamTlsMaterial.For(sessionArgs.UpstreamHttpClient) is { Error: not null } faultedTls)
        {
            if (faultedTls.TryClaimErrorLog())
                ProxyLog.UpstreamTlsMaterialFaulted(proxyServer.Logger, faultedTls.Error);
            faultedTls.ThrowIfFaulted();
        }

        var useUpstreamProxy1 = false;

        // check if external proxy is set for HTTP/HTTPS
        if (externalProxy != null && !(externalProxy.HostName == remoteHostName && externalProxy.Port == remotePort))
        {
            useUpstreamProxy1 = true;

            // check if we need to ByPass
            if (externalProxy.BypassLocalhost &&
                NetworkHelper.IsLocalIpAddress(remoteHostName, externalProxy.ProxyDnsRequests))
                useUpstreamProxy1 = false;
        }

        if (!useUpstreamProxy1) externalProxy = null;

        Socket? tcpServerSocket = null;
        HttpServerStream? stream = null;

        SslApplicationProtocol negotiatedApplicationProtocol = default;
        var upstreamProxyWinAuthenticated = false;
        var usedClientCertificate = false;

        // Extended protection (EPA/CBT) needs the origin TLS endpoint binding. The handshake is remembered
        // here and read once the connection is fully established, so a failed or retried attempt never
        // holds a platform handle it would have to release on every exit path.
        SslStream? originSslStream = null;

        var retry = true;
        var legacyCipherFallback = false;
        var enabledSslProtocols = sslProtocol;

        // Populated once (if enabled) and shared across a TLS-downgrade retry, which re-runs DNS and
        // TCP connect from scratch: every Mark* call just overwrites with the current instant, so the
        // final values always reflect the attempt that actually succeeded.
        var timing = proxyServer.EnableRequestTimingCapture ? new UpstreamConnectionTiming(DateTime.UtcNow) : null;
        IPEndPoint? boundEndPoint = null;

        // Captured before the retry loop: nullable flow analysis treats sessionArgs as maybe-null
        // across a restarted attempt combined with later sessionArgs?. / sessionArgs != null checks.
        var sessionHttpClient = sessionArgs?.HttpClient;

        while (true)
        {
        try
        {
            var socks = externalProxy != null && !IsHttpUpstreamHop(externalProxy.ProxyType);
            var hostname = connectHostName;
            var port = connectPortNumber;

            if (externalProxy != null)
            {
                hostname = externalProxy.HostName;
                port = externalProxy.Port;
            }

            // Only a configured destination may name a socket path. A host taken from the client's own
            // request target must never reach a local unix socket.
            if (!string.IsNullOrEmpty(connectHost) &&
                hostname.StartsWith("unix:", StringComparison.Ordinal) && externalProxy == null)
            {
                return await ConnectUnixDestinationAsync(new UnixDestinationConnect
                {
                    ProxyServer = proxyServer,
                    Hostname = hostname,
                    RemoteHostName = remoteHostName,
                    RemotePort = remotePort,
                    HttpVersion = httpVersion,
                    CacheKey = cacheKey,
                    SessionArgs = sessionArgs,
                    CancellationToken = cancellationToken,
                    PinnedShardIndex = pinnedShardIndex,
                }).ConfigureAwait(false);
            }

            IPAddress[] ipAddresses;
            if (sessionArgs?.UpstreamPinnedAddress is { } pinned && externalProxy == null)
            {
                ipAddresses = [pinned];
                timing?.MarkDnsResolved();
            }
            else
            {
                ipAddresses = await Dns.GetHostAddressesAsync(hostname, cancellationToken);
            }

            if (ipAddresses == null || ipAddresses.Length == 0)
            {
                if (prefetch) return null;

                throw new IOException($"Could not resolve the hostname {hostname}");
            }

            timing?.MarkDnsResolved();

            // RFC 8305 §4 address-family interleaving: without this, racing the addresses in resolver
            // order (which groups every address of one family before the other, e.g. all A records then
            // all AAAA) means a fully broken family with several addresses eats one stagger delay per
            // address in that family before the race ever reaches a healthy address in the other family.
            // Interleaving bounds that to a single stagger delay by alternating families at each
            // position. Relative order *within* each family (the resolver's own preference, e.g. RFC 6724
            // destination-address ordering) is preserved; only the interleaving across families is added.
            ipAddresses = InterleaveByAddressFamily(ipAddresses);
            ipAddresses = Ipv6UnreachableSoftSkip.FilterIfSkipping(ipAddresses,
                proxyServer.EnableIpv6UnreachableSoftSkip);

            // Resolved once up front rather than inside the per-address race below: this is the SOCKS
            // *origin* address embedded in the ATYP payload, which does not depend on which of the
            // SOCKS *proxy's* addresses (the ones being raced) ends up winning, so re-resolving it once
            // per racing attempt would be redundant and (since a proxy config's outcome for this address
            // is deterministic) would only ever fail or succeed the same way every time.
            // Known limitation: when multiple resolved origin addresses are returned we still only
            // attempt the first. Per-remote-address failover would require plumbing SOCKS ATYP selection
            // into the same address race below and is left as a future improvement.
            IPAddress[]? socksRemoteIpAddresses = null;
            if (socks && !externalProxy!.ProxyDnsRequests)
            {
                socksRemoteIpAddresses = await Dns.GetHostAddressesAsync(connectHostName, cancellationToken);
                if (socksRemoteIpAddresses == null || socksRemoteIpAddresses.Length == 0)
                    throw new IOException($"Could not resolve the SOCKS remote hostname {connectHostName}");

                // Prefer IPv4 when both families are returned so SOCKS ATYP selection is
                // predictable on dual-stack hosts (e.g. localhost → 127.0.0.1 before ::1).
                Array.Sort(socksRemoteIpAddresses, (x, y) => x.AddressFamily.CompareTo(y.AddressFamily));

                // Unlike ProxyDnsRequests=true (where the SOCKS proxy itself resolves the origin and
                // this proxy never learns an address to validate - a case the hardening plan explicitly
                // leaves for a future design spike), this branch resolves the real origin locally, so it
                // is exactly the case outbound destination policy is meant to cover. Checked against
                // the exact address about to be used below, not re-resolved afterward.
                var socksOriginBlock = EvaluateOutboundDestinationPolicy(proxyServer,
                    socksRemoteIpAddresses[0], connectHostName, exemptAsUpstreamProxy: false);
                if (socksOriginBlock != null) throw socksOriginBlock;
            }

            var (connectTimeout, effectiveTimeoutSecs) =
                ConnectHandshakeBudget.ResolveTimeout(proxyServer, sessionArgs);

            // Attempts one resolved address end to end (socket creation through connect). Returns a
            // non-faulting result so Happy Eyeballs can observe address failures without a second
            // throw via GetResult() on a faulted Task (NetworkUnreachable on dead IPv6 is the hot path).
            // Cancelling attemptToken (caller cancel, or the race abandoning this attempt because another
            // address already won) aborts the in-flight connect; that surfaces as Ok=false with OCE.
            async Task<(bool Ok, Socket? Socket, IPEndPoint? Bound, Exception? Error, IPAddress Address)>
                ConnectToAddressAsync(IPAddress ipAddress, CancellationToken attemptToken)
            {
                // externalProxy != null means this attempt's target is an operator-configured upstream
                // proxy address, which is always exempt (see BlockPrivateNetworkDestinations /
                // BlockLoopbackDestinations). Checked against this exact resolved address, immediately
                // before it is used to connect below - never re-resolving the hostname afterward - so
                // the check cannot be defeated by a DNS answer that changes between validation and use
                // (rebinding).
                var destinationBlock = EvaluateOutboundDestinationPolicy(proxyServer, ipAddress, hostname,
                    exemptAsUpstreamProxy: externalProxy != null);
                if (destinationBlock != null)
                    return (false, null, null, destinationBlock, ipAddress);

                // Select local bind after destination resolution so IPv4/IPv6 adapters can coexist (#951).
                var resolvedBind = UpStreamEndPointSelector.Resolve(ipAddress.AddressFamily,
                    sessionHttpClient?.UpStreamEndPoint, sessionHttpClient?.UpStreamEndPointIPv4,
                    sessionHttpClient?.UpStreamEndPointIPv6,
                    proxyServer.UpStreamEndPoint, proxyServer.UpStreamEndPointIPv4,
                    proxyServer.UpStreamEndPointIPv6);
                // Prefer selector result; fall back to the legacy single endpoint only when families match.
                if (resolvedBind == null && upStreamEndPoint != null &&
                    upStreamEndPoint.AddressFamily == ipAddress.AddressFamily)
                    resolvedBind = upStreamEndPoint;
                if (resolvedBind == null && upStreamEndPointIPv4 != null &&
                    ipAddress.AddressFamily == AddressFamily.InterNetwork)
                    resolvedBind = upStreamEndPointIPv4;
                if (resolvedBind == null && upStreamEndPointIPv6 != null &&
                    ipAddress.AddressFamily == AddressFamily.InterNetworkV6)
                    resolvedBind = upStreamEndPointIPv6;

                var addressFamily = resolvedBind?.AddressFamily ?? ipAddress.AddressFamily;

                Socket attemptSocket;
                if (socks)
                {
                    var proxySocket =
                        new ProxySocket.ProxySocket(addressFamily, SocketType.Stream, ProtocolType.Tcp);
                    proxySocket.ProxyType = externalProxy!.ProxyType == ExternalProxyType.Socks4
                        ? ProxyTypes.Socks4
                        : ProxyTypes.Socks5;

                    proxySocket.ProxyEndPoint = new IPEndPoint(ipAddress, port);
                    var proxyUser = externalProxy.UserName;
                    var proxyPassword = externalProxy.Password;

                    // SOCKS4 authenticates with a username only (no password), so do not require a
                    // non-null password to set the user. SOCKS5 user/password auth uses both.
                    if (proxyUser != null && proxyUser.Length > 0)
                    {
                        proxySocket.ProxyUser = proxyUser;
                        if (proxyPassword != null) proxySocket.ProxyPass = proxyPassword;
                    }

                    // SOCKS5 with default credentials means RFC 1961 GSS-API: the platform provider
                    // authenticates with the process identity, the SOCKS equivalent of Negotiate.
                    if (externalProxy.ProxyType == ExternalProxyType.Socks5 && externalProxy.UseDefaultCredentials)
                    {
                        proxySocket.GssapiPackage = "Negotiate";
                        proxySocket.GssapiTargetName = externalProxy.TargetSpn;
                    }

                    attemptSocket = proxySocket;
                }
                else
                {
                    attemptSocket = new Socket(addressFamily, SocketType.Stream, ProtocolType.Tcp);
                }

                try
                {
                    if (resolvedBind != null) attemptSocket.Bind(resolvedBind);

                    attemptSocket.NoDelay = proxyServer.EffectiveOriginNoDelay;
                    attemptSocket.ReceiveTimeout = proxyServer.ConnectionTimeOutSeconds * 1000;
                    attemptSocket.SendTimeout = proxyServer.ConnectionTimeOutSeconds * 1000;
                    attemptSocket.LingerState = new LingerOption(true, proxyServer.TcpTimeWaitSeconds);

                    if (proxyServer.ReuseSocket && RunTime.IsSocketReuseAvailable())
                        attemptSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

                    if (proxyServer.EnableTcpKeepAlive)
                        attemptSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

                    if (socks)
                    {
                        // An ordered chain whose first hop is SOCKS tunnels the next hop: hop 1 is asked
                        // to reach the next proxy, and the origin request is negotiated through that
                        // tunnel below (see the NextHop stages after the stream is created). A chained
                        // hop is always named, never pre-resolved here, so the proxy resolves it itself.
                        var nextHop = externalProxy!.NextHop;
                        var socksTargetHost = nextHop?.HostName ?? connectHostName;
                        var socksTargetPort = nextHop?.Port ?? connectPortNumber;

                        Task connectTask = externalProxy.ProxyDnsRequests || nextHop != null
                            ? ProxySocketConnectionTaskFactory.CreateTask((ProxySocket.ProxySocket)attemptSocket,
                                socksTargetHost, socksTargetPort)
                            : ProxySocketConnectionTaskFactory.CreateTask((ProxySocket.ProxySocket)attemptSocket,
                                socksRemoteIpAddresses![0], socksTargetPort);

                        using var attemptBudget = new ConnectHandshakeBudget(attemptToken, connectTimeout);
                        var connected = await Task.WhenAny(connectTask,
                            Task.Delay(Timeout.Infinite, attemptBudget.Token)).ConfigureAwait(false);

                        if (connected != connectTask || !attemptSocket.Connected)
                        {
                            // Cancelling the APM connect is not possible, but closing its socket is: the
                            // pending Begin/EndConnect then completes with ObjectDisposedException instead of
                            // being abandoned for the OS connect timeout with its callback still armed.
                            attemptSocket.Dispose();
                            try
                            {
                                await connectTask.ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                // The observed failure is reported below as a timeout or cancellation.
                            }

                            if (attemptToken.IsCancellationRequested)
                            {
                                return (false, null, null, new OperationCanceledException(attemptToken),
                                    ipAddress);
                            }

                            var timeout = connectTimeout ?? TimeSpan.Zero;
                            throw new ProxyTimeoutException(
                                $"Timed out connecting to {hostname}:{port} after {effectiveTimeoutSecs}.",
                                ProxyTimeoutKind.Connect)
                            {
                                ConfiguredTimeout = timeout,
                                ObservedElapsed = timeout
                            };
                        }
                    }
                    else
                    {
                        // ConnectAsync + a cancellation timer cancels the in-flight connect on timeout,
                        // avoiding ephemeral-port leaks from orphaned BeginConnect operations.
                        using var attemptBudget = new ConnectHandshakeBudget(attemptToken, connectTimeout);
                        try
                        {
                            var remote = new IPEndPoint(ipAddress, port);
                            if (LinuxOriginConnect.ShouldUse(socks, proxyServer.LinuxTransport))
                            {
                                await LinuxOriginConnect.ConnectAsync(attemptSocket, remote, attemptBudget.Token)
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await attemptSocket.ConnectAsync(remote, attemptBudget.Token);
                            }
                        }
                        catch (OperationCanceledException) when (!attemptToken.IsCancellationRequested)
                        {
                            var timeout = connectTimeout ?? TimeSpan.Zero;
                            throw new ProxyTimeoutException(
                                $"Timed out connecting to {hostname}:{port} after {effectiveTimeoutSecs}.",
                                ProxyTimeoutKind.Connect)
                            {
                                ConfiguredTimeout = timeout,
                                ObservedElapsed = timeout
                            };
                        }
                        catch (OperationCanceledException oce)
                        {
                            attemptSocket.Dispose();
                            return (false, null, null, oce, ipAddress);
                        }
                    }

                    return (true, attemptSocket, resolvedBind, null, ipAddress);
                }
                catch (Exception connectAttemptEx)
                {
                    attemptSocket.Dispose();
                    return (false, null, null, connectAttemptEx, ipAddress);
                }
            }

            // RFC 8305 "Happy Eyeballs": race the resolved addresses instead of trying them fully
            // sequentially. Without this, one broken address family (a very common dual-stack failure
            // mode - e.g. IPv6 blackholed by network policy) forces every request to pay the *full*
            // per-address connect timeout before falling back, once per address. Staggering attempts
            // this way means a healthy address usually wins within one delay interval of a broken one,
            // and a fast failure (e.g. immediate ECONNREFUSED) advances to the next address immediately
            // rather than waiting out the rest of the stagger delay.
            Exception? lastException = null;
            var winner = false;
            using (var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var inFlight =
                    new List<Task<(bool Ok, Socket? Socket, IPEndPoint? Bound, Exception? Error, IPAddress Address)>>(
                        ipAddresses.Length);

                for (var i = 0; i < ipAddresses.Length; i++)
                {
                    inFlight.Add(ConnectToAddressAsync(ipAddresses[i], raceCts.Token));

                    var stagger = i == ipAddresses.Length - 1
                        ? null // nothing left to race the last address against
                        : Task.Delay(HappyEyeballsAttemptDelayMs, raceCts.Token);

                    while (inFlight.Count > 0)
                    {
                        var pending = Task.WhenAny(inFlight);
                        Task<(bool Ok, Socket? Socket, IPEndPoint? Bound, Exception? Error, IPAddress Address)>
                            doneTask;
                        if (stagger == null)
                        {
                            doneTask = await pending;
                        }
                        else
                        {
                            var firstDone = await Task.WhenAny(pending, stagger);
                            if (firstDone == stagger) break; // stagger elapsed; race in the next address
                            doneTask = await pending; // already complete
                        }

                        inFlight.Remove(doneTask);

                        if (!doneTask.IsCompletedSuccessfully)
                        {
                            // Unexpected fault (should be rare now that ConnectToAddressAsync returns
                            // failures as Ok=false). Observe once for lastException / metrics.
                            try
                            {
                                doneTask.GetAwaiter().GetResult();
                            }
                            catch (Exception attemptEx)
                            {
                                ProxyDiagnostics.ReportExpected(proxyServer.Logger,
                                    "TcpConnectionFactory Happy Eyeballs address attempt failed", attemptEx);
                                lastException = attemptEx;
                            }

                            if (timing != null) timing.FailedAddressAttempts++;
                            continue;
                        }

                        var attempt = doneTask.Result;
                        if (attempt.Ok && attempt.Socket != null)
                        {
                            Ipv6UnreachableSoftSkip.RecordAttemptSuccess(attempt.Address,
                                proxyServer.EnableIpv6UnreachableSoftSkip);
                            tcpServerSocket = attempt.Socket;
                            boundEndPoint = attempt.Bound;
                            await raceCts.CancelAsync();
                            AbandonLosingAttempts(inFlight);
                            winner = true;
                            break;
                        }

                        if (attempt.Error != null)
                        {
                            Ipv6UnreachableSoftSkip.RecordAttemptFailure(attempt.Address, attempt.Error,
                                proxyServer.EnableIpv6UnreachableSoftSkip);
                            ProxyDiagnostics.ReportExpected(proxyServer.Logger,
                                "TcpConnectionFactory Happy Eyeballs address attempt failed", attempt.Error);
                            lastException = attempt.Error;
                        }

                        if (timing != null) timing.FailedAddressAttempts++;
                    }

                    if (winner)
                    {
                        break;
                    }
                }

                if (!winner)
                {
                    await raceCts.CancelAsync();
                }
            }

            if (tcpServerSocket == null)
            {
                // Ordered failover for a system/PAC-resolved upstream list: a candidate that cannot be
                // reached advances to the next one, ending with DIRECT. Without this the first unreachable
                // corporate proxy would fail the request even though the PAC answer named a working one.
                if (sessionArgs is not null &&
                    sessionArgs.Extras?.UpstreamFailover is { } failover &&
                    HasRemainingFailoverCandidate(failover, externalProxy))
                {
                    var nextCandidate = failover.Next();
                    if (nextCandidate is not null)
                    {
                        var nextProxy = nextCandidate.IsDirect ? null : nextCandidate.ToExternalProxy();
                        sessionArgs.CustomUpStreamProxyUsed = nextProxy;

                        var retryProxy = nextProxy is null
                            ? null
                            : GetEffectiveUpstreamProxy(nextProxy, remoteHostName, remotePort);
                        var retryCacheKey = GetConnectionCacheKey(remoteHostName, remotePort, isHttps,
                            applicationProtocols, upStreamEndPoint, retryProxy, connectHost, connectPort,
                            upStreamEndPointIPv4, upStreamEndPointIPv6);

                        ProxyDiagnostics.ReportTrace(proxyServer.Logger,
                            $"Upstream candidate {externalProxy?.ToString() ?? "DIRECT"} did not connect to " +
                            $"{remoteHostName}:{remotePort}; trying {nextCandidate}.");

                        return await CreateServerConnection(remoteHostName, remotePort, httpVersion, isHttps,
                            sslProtocol, applicationProtocols, isConnect, proxyServer, sessionArgs, upStreamEndPoint,
                            retryProxy, retryCacheKey, prefetch, cancellationToken, connectHost, connectPort,
                            upStreamEndPointIPv4, upStreamEndPointIPv6, pinnedShardIndex).ConfigureAwait(false);
                    }
                }

                if (sessionArgs != null && proxyServer.CustomUpStreamProxyFailureFunc != null)
                {
                    var newUpstreamProxy = await proxyServer.CustomUpStreamProxyFailureFunc(sessionArgs);
                    if (newUpstreamProxy != null)
                    {
                        sessionArgs.CustomUpStreamProxyUsed = newUpstreamProxy;

                        // retry with the NEW proxy: resolve its effective form (bypass rules) and
                        // recompute the cache key so the retried connection is created via, and cached
                        // under, the new proxy rather than the one that just failed.
                        var retryProxy = GetEffectiveUpstreamProxy(newUpstreamProxy, remoteHostName, remotePort);
                        var retryCacheKey = GetConnectionCacheKey(remoteHostName, remotePort, isHttps,
                            applicationProtocols, upStreamEndPoint, retryProxy, connectHost, connectPort,
                            upStreamEndPointIPv4, upStreamEndPointIPv6);

                        return await CreateServerConnection(remoteHostName, remotePort, httpVersion, isHttps,
                            sslProtocol, applicationProtocols, isConnect, proxyServer, sessionArgs, upStreamEndPoint,
                            retryProxy, retryCacheKey, prefetch, cancellationToken, connectHost, connectPort,
                            upStreamEndPointIPv4, upStreamEndPointIPv6, pinnedShardIndex);
                    }
                }

                if (prefetch) return null;

                if (lastException is ProxyTimeoutException timeoutException)
                    throw timeoutException;

                // Rethrown unwrapped (not just as InnerException below) so a caller can specifically
                // catch OutboundDestinationBlockedException rather than only ever seeing the generic
                // wrapper exception.
                if (lastException is OutboundDestinationBlockedException blockedException)
                    throw blockedException;

                throw new IOException($"Could not establish connection to {hostname}", lastException);
            }

            timing?.MarkTcpConnected();

            await proxyServer.InvokeServerConnectionCreateEvent(tcpServerSocket);

            var networkStream = TcpTransportFactory.CreateTcpTransport(
                tcpServerSocket, ownsSocket: true, proxyServer.LinuxTransport, proxyServer.EffectiveIoUringShards(),
                proxyServer.EffectiveIoUringBuffers(), pinnedShardIndex);

            // When the upstream hop itself is TLS, the handshake completes here — before any
            // Proxy-Authorization, CONNECT, or plain HTTP request is written — so proxy credentials and
            // the request never travel in the clear. Every later layer (CONNECT handling, request
            // writing, origin TLS inside the tunnel) then stacks on top of this stream unchanged.
            Stream transportStream = networkStream;
            if (externalProxy != null && externalProxy.ProxyType == ExternalProxyType.Https)
                transportStream = await EstablishUpstreamProxyTlsAsync(proxyServer, networkStream, externalProxy,
                    sessionArgs, cancellationToken);

            // Ordered chain whose first hop is SOCKS: the tunnel above already terminates at the next hop,
            // so the origin hop is negotiated through it. A SOCKS next hop speaks RFC 1928 inside the first
            // tunnel; an HTTP/HTTPS next hop speaks CONNECT. Either way the origin request then rides the
            // resulting stream exactly as it would after a single hop.
            var chainedHop = externalProxy != null && !IsHttpUpstreamHop(externalProxy.ProxyType)
                ? externalProxy.NextHop
                : null;
            if (chainedHop != null)
            {
                // The first tunnel is a bare socket stream here, so give SOCKS/HTTP framing one buffered
                // layer and keep it as the stream the origin TLS then stacks on.
                stream = new HttpServerStream(proxyServer, transportStream, proxyServer.BufferPool,
                    cancellationToken);
                if (IsHttpUpstreamHop(chainedHop.ProxyType))
                {
                    if (chainedHop.ProxyType == ExternalProxyType.Https)
                    {
                        var nextHopTls = await EstablishUpstreamProxyTlsAsync(proxyServer, stream, chainedHop,
                            sessionArgs, cancellationToken);
                        stream = new HttpServerStream(proxyServer, nextHopTls, proxyServer.BufferPool,
                            cancellationToken);
                    }

                    upstreamProxyWinAuthenticated = await EstablishHttpUpstreamConnectAsync(proxyServer, stream,
                        chainedHop, $"{connectHostName}:{connectPortNumber}", isHttps, httpVersion,
                        sessionArgs, cancellationToken);
                }
                else
                {
                    using var socksBudget = new ConnectHandshakeBudget(cancellationToken,
                        connectTimeout);
                    _ = await ConnectHandshakeBudget.AwaitHandshakeAsync(
                        SocksUpstreamClient.ConnectAsync(stream, chainedHop, connectHostName, connectPortNumber,
                            socksBudget.Token),
                        socksBudget, () => CloseHandshakeTransport(tcpServerSocket, stream),
                        chainedHop.HostName, chainedHop.Port, connectTimeout,
                        effectiveTimeoutSecs);
                }

                timing?.MarkUpstreamProxyConnected();
            }

            // Direct HTTPS (no HTTP CONNECT hop): SslStream must wrap NetworkStream, not an
            // intermediate HttpServerStream. Nesting HttpServerStream→SslStream→HttpServerStream
            // (previous layout) forced 8 KiB inner reads that split TLS records and added a copy
            // on every MITM origin write — cleartext only has one HttpServerStream layer.
            if (externalProxy != null && IsHttpUpstreamHop(externalProxy.ProxyType) && (isConnect || isHttps))
            {
                stream = new HttpServerStream(proxyServer, transportStream, proxyServer.BufferPool,
                    cancellationToken);

                // Ordered two-hop chain (issue #909): CONNECT to NextHop through the first proxy, then
                // negotiate the origin through that tunnel. The second hop speaks either HTTP CONNECT or
                // RFC 1928, so a SOCKS second hop no longer has to be rejected.
                if (externalProxy.NextHop != null)
                {
                    var nextHop = externalProxy.NextHop;
                    var nextAuthority = $"{nextHop.HostName}:{nextHop.Port}";
                    var hop1WinAuth = await EstablishHttpUpstreamConnectAsync(proxyServer, stream, externalProxy,
                        nextAuthority, isHttps, httpVersion, sessionArgs, cancellationToken);
                    upstreamProxyWinAuthenticated = hop1WinAuth;

                    if (IsHttpUpstreamHop(nextHop.ProxyType))
                    {
                        if (nextHop.ProxyType == ExternalProxyType.Https)
                        {
                            var nextHopTls = await EstablishUpstreamProxyTlsAsync(proxyServer, stream, nextHop,
                                sessionArgs, cancellationToken);
                            stream = new HttpServerStream(proxyServer, nextHopTls, proxyServer.BufferPool,
                                cancellationToken);
                        }

                        var originAuthority = $"{connectHostName}:{connectPortNumber}";
                        var hop2WinAuth = await EstablishHttpUpstreamConnectAsync(proxyServer, stream, nextHop,
                            originAuthority, isHttps, httpVersion, sessionArgs, cancellationToken);
                        upstreamProxyWinAuthenticated = hop1WinAuth || hop2WinAuth;
                    }
                    else
                    {
                        // The tunnel to the second hop is now open; RFC 1928 runs inside it, and the stream
                        // it returns carries origin bytes exactly like a single SOCKS hop would.
                        using var socksBudget = new ConnectHandshakeBudget(cancellationToken,
                            connectTimeout);
                        _ = await ConnectHandshakeBudget.AwaitHandshakeAsync(
                            SocksUpstreamClient.ConnectAsync(stream, nextHop, connectHostName, connectPortNumber,
                                socksBudget.Token),
                            socksBudget, () => CloseHandshakeTransport(tcpServerSocket, stream),
                            nextHop.HostName, nextHop.Port, connectTimeout,
                            effectiveTimeoutSecs);
                    }
                }
                else
                {
                    var authority = $"{connectHostName}:{connectPortNumber}";
                    upstreamProxyWinAuthenticated = await EstablishHttpUpstreamConnectAsync(proxyServer, stream,
                        externalProxy, authority, isHttps, httpVersion, sessionArgs, cancellationToken);
                }

                timing?.MarkUpstreamProxyConnected();

                if (isHttps)
                {
                    proxyServer.RejectUpstreamFingerprint(sessionArgs?.UpstreamHttpClient);
                    // CONNECT tunnel: wrap TLS on the existing HttpServerStream (may hold buffered
                    // bytes from the CONNECT response). leaveInnerOpen:false — disposing the outer
                    // HttpServerStream tears down the chain.
                    if (UseManagedOriginTls(proxyServer, remoteHostName, legacyCipherFallback))
                    {
                        try
                        {
                            using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken,
                                connectTimeout);
                            var managed = proxyServer.CreateManagedTlsStream(stream, leaveInnerStreamOpen: false);
                            stream = new HttpServerStream(proxyServer, managed, proxyServer.BufferPool, cancellationToken);
                            var managedAuthTask = AuthenticateManagedClientAsync(
                                proxyServer, managed, sessionArgs, new ManagedClientHello
                                {
                                    RemoteHostName = remoteHostName,
                                    RemotePort = remotePort,
                                    ApplicationProtocols = applicationProtocols,
                                    EnabledSslProtocols = enabledSslProtocols,
                                    Timing = timing,
                                },
                                handshakeBudget);
                            (negotiatedApplicationProtocol, bool usedManagedCertificate) =
                                await ConnectHandshakeBudget.AwaitHandshakeAsync(managedAuthTask, handshakeBudget,
                                    () => CloseHandshakeTransport(tcpServerSocket, stream),
                                    remoteHostName, remotePort, connectTimeout,
                                    effectiveTimeoutSecs);
                            usedClientCertificate |= usedManagedCertificate;
                        }
                        catch (Exception ex) when (IsLegacyCipherFailure(ex))
                        {
                            RememberLegacyCipherHost(remoteHostName);
                            if (stream != null) await stream.DisposeAsync();
                            tcpServerSocket?.Close();
                            stream = null;
                            tcpServerSocket = null;
                            legacyCipherFallback = true;
                            continue;
                        }
                    }
                    else
                    {
                    using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken,
                        connectTimeout);
                    var sslStream = new SslStream(stream, leaveInnerStreamOpen: false,
                        (sender, certificate, chain, sslPolicyErrors) =>
                            handshakeBudget.RunCallback(() =>
                                proxyServer.ValidateServerCertificate(sender, sessionArgs, certificate, chain,
                                    sslPolicyErrors)),
                        (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) =>
                            handshakeBudget.RunCallback(() =>
                            {
                                var clientCertificate = proxyServer.SelectClientCertificate(sender, sessionArgs,
                                    targetHost, localCertificates, remoteCertificate, acceptableIssuers);
                                if (clientCertificate != null) usedClientCertificate = true;
                                return clientCertificate!;
                            }));
                    stream = new HttpServerStream(proxyServer, sslStream, proxyServer.BufferPool, cancellationToken);

                    var options = new SslClientAuthenticationOptions
                    {
                        ApplicationProtocols = applicationProtocols,
                        TargetHost = ClusterTargetHost(sessionArgs, remoteHostName),
                        ClientCertificates = null,
                        EnabledSslProtocols = ClusterSslProtocols(sessionArgs, enabledSslProtocols),
                        CertificateRevocationCheckMode = proxyServer.CheckCertificateRevocation
                    };

                    ProxyLog.OriginHandshakeStarting(proxyServer.Logger, remoteHostName, remotePort,
                        applicationProtocols);
                    await ConnectHandshakeBudget.AwaitHandshakeAsync(
                        sslStream.AuthenticateAsClientAsync(options, handshakeBudget.Token),
                        handshakeBudget, () => CloseHandshakeTransport(tcpServerSocket, stream),
                        remoteHostName, remotePort, connectTimeout,
                        effectiveTimeoutSecs);
                    negotiatedApplicationProtocol = sslStream.NegotiatedApplicationProtocol;
                    ProxyLog.OriginHandshakeSucceeded(proxyServer.Logger, remoteHostName, remotePort,
                        negotiatedApplicationProtocol);
                    timing?.MarkTlsHandshakeCompleted();
                    originSslStream = sslStream;
                    }
                }
            }
            else if (isHttps)
            {
                proxyServer.RejectUpstreamFingerprint(sessionArgs?.UpstreamHttpClient);

                // A chained hop already produced a tunnelled stream to the origin; origin TLS stacks on it
                // exactly as it would on the direct socket stream.
                var originTransport = stream as Stream ?? networkStream;
                if (UseManagedOriginTls(proxyServer, remoteHostName, legacyCipherFallback))
                {
                    try
                    {
                        using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken,
                            connectTimeout);
                        var managed = proxyServer.CreateManagedTlsStream(originTransport, leaveInnerStreamOpen: false);
                        stream = new HttpServerStream(proxyServer, managed, proxyServer.BufferPool, cancellationToken);
                        var managedAuthTask = AuthenticateManagedClientAsync(
                            proxyServer, managed, sessionArgs,
                            new ManagedClientHello
                            {
                                RemoteHostName = remoteHostName,
                                RemotePort = remotePort,
                                ApplicationProtocols = applicationProtocols,
                                EnabledSslProtocols = enabledSslProtocols,
                                Timing = timing,
                            },
                            handshakeBudget);
                        (negotiatedApplicationProtocol, bool usedManagedCertificate) =
                            await ConnectHandshakeBudget.AwaitHandshakeAsync(managedAuthTask, handshakeBudget,
                                () => CloseHandshakeTransport(tcpServerSocket, stream),
                                remoteHostName, remotePort, connectTimeout,
                                effectiveTimeoutSecs);
                        usedClientCertificate |= usedManagedCertificate;
                    }
                    catch (Exception ex) when (IsLegacyCipherFailure(ex))
                    {
                        RememberLegacyCipherHost(remoteHostName);
                        if (stream != null) await stream.DisposeAsync();
                        tcpServerSocket?.Close();
                        stream = null;
                        tcpServerSocket = null;
                        legacyCipherFallback = true;
                        continue;
                    }
                }
                else
                {
                using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken,
                    connectTimeout);
                var sslStream = new SslStream(originTransport, leaveInnerStreamOpen: false,
                    (sender, certificate, chain, sslPolicyErrors) =>
                        handshakeBudget.RunCallback(() =>
                            proxyServer.ValidateServerCertificate(sender, sessionArgs, certificate, chain,
                                sslPolicyErrors)),
                    (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) =>
                        handshakeBudget.RunCallback(() =>
                        {
                            var clientCertificate = proxyServer.SelectClientCertificate(sender, sessionArgs, targetHost,
                                localCertificates, remoteCertificate, acceptableIssuers);
                            if (clientCertificate != null) usedClientCertificate = true;
                            return clientCertificate!;
                        }));
                stream = new HttpServerStream(proxyServer, sslStream, proxyServer.BufferPool, cancellationToken);

                var options = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = applicationProtocols,
                    TargetHost = ClusterTargetHost(sessionArgs, remoteHostName),
                    ClientCertificates = null,
                    EnabledSslProtocols = ClusterSslProtocols(sessionArgs, enabledSslProtocols),
                    CertificateRevocationCheckMode = proxyServer.CheckCertificateRevocation
                };

                ProxyLog.OriginHandshakeStarting(proxyServer.Logger, remoteHostName, remotePort, applicationProtocols);
                await ConnectHandshakeBudget.AwaitHandshakeAsync(
                    sslStream.AuthenticateAsClientAsync(options, handshakeBudget.Token),
                    handshakeBudget, () => CloseHandshakeTransport(tcpServerSocket, stream),
                    remoteHostName, remotePort, connectTimeout,
                    effectiveTimeoutSecs);
                negotiatedApplicationProtocol = sslStream.NegotiatedApplicationProtocol;
                ProxyLog.OriginHandshakeSucceeded(proxyServer.Logger, remoteHostName, remotePort,
                    negotiatedApplicationProtocol);
                timing?.MarkTlsHandshakeCompleted();
                originSslStream = sslStream;
                }
            }
            else
            {
                // A chained hop already wrapped the tunnelled stream; wrapping again would insert a
                // second buffered layer over the same tunnel.
                stream ??= new HttpServerStream(proxyServer, transportStream, proxyServer.BufferPool, cancellationToken);
            }
        }
#pragma warning disable SYSLIB0039 // TLS 1.0/1.1 are intentionally retained for legacy upstream compatibility fallback.
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80131620) && retry &&
                                     enabledSslProtocols >= SslProtocols.Tls11) // NOSONAR S4423 - legacy fallback gate
        {
            if (stream != null) await stream.DisposeAsync();
            tcpServerSocket?.Close();

            // Specifying Tls11 and/or Tls12 will disable the usage of Ssl3, even if it has been included.
            // https://docs.microsoft.com/en-us/dotnet/api/system.servicemodel.tcptransportsecurity.sslprotocols?view=dotnet-plat-ext-3.1
            enabledSslProtocols = proxyServer.SupportedSslProtocols & (SslProtocols)0xff;

            if (enabledSslProtocols == SslProtocols.None)
            {
                ProxyDiagnostics.ReportCaught(proxyServer.Logger,
                    "TcpConnectionFactory TLS downgrade exhausted after IOException; rethrowing", ex);
                if (isHttps)
                    proxyServer.TryRecordDecryptFailure(remoteHostName, ex);
                throw;
            }

            retry = false;
            ProxyMetrics.PoolDowngraded();
            continue;
        }
        catch (AuthenticationException ex) when (ex.HResult == unchecked((int)0x80131501) && retry &&
                                                 enabledSslProtocols >= SslProtocols.Tls11 && // NOSONAR S4423 - legacy fallback gate
                                                 AlpnNegotiation.ShouldAttemptTlsVersionDowngrade(ex))
        {
            if (stream != null) await stream.DisposeAsync();
            tcpServerSocket?.Close();

            // Specifying Tls11 and/or Tls12 will disable the usage of Ssl3, even if it has been included.
            // https://docs.microsoft.com/en-us/dotnet/api/system.servicemodel.tcptransportsecurity.sslprotocols?view=dotnet-plat-ext-3.1
            enabledSslProtocols = proxyServer.SupportedSslProtocols & (SslProtocols)0xff;

            if (enabledSslProtocols == SslProtocols.None)
            {
                ProxyDiagnostics.ReportCaught(proxyServer.Logger,
                    "TcpConnectionFactory TLS downgrade exhausted after AuthenticationException; rethrowing", ex);
                if (isHttps)
                    proxyServer.TryRecordDecryptFailure(remoteHostName, ex);
                throw;
            }
            retry = false;
            ProxyMetrics.PoolDowngraded();
            continue;
        }
        catch (AuthenticationException ex) when (AlpnNegotiation.IsAlpnNegotiationFailure(ex))
        {
            // h2-only (or other ALPN) mismatch is not a TLS-version problem — fail fast so
            // NegotiateHttp2Async can treat the probe as "no HTTP/2" without multi-second thrash.
            if (stream != null) await stream.DisposeAsync();
            tcpServerSocket?.Close();
            ProxyDiagnostics.ReportBenign(proxyServer.Logger,
                "TcpConnectionFactory ALPN negotiation rejected by origin; rethrowing without TLS downgrade", ex);
            throw;
        }
#pragma warning restore SYSLIB0039
        catch (Exception ex)
        {
            if (stream != null) await stream.DisposeAsync();
            tcpServerSocket?.Close();
            ProxyLog.OriginConnectionFailed(proxyServer.Logger, remoteHostName, remotePort, ex);
            // Post-MITM (or other) origin TLS failure: learn for subsequent CONNECTs when enabled.
            // Do not learn ALPN (handled above) or TCP-only failures (IsLearnable filters those).
            if (isHttps)
                proxyServer.TryRecordDecryptFailure(remoteHostName, ex);
            throw;
        }

            break;
        }

        timing?.MarkEstablished();

        // Capture the endpoint binding once the socket is fully established: a failed or retried attempt
        // never reached here, so nothing has to be released on those paths.
        var originChannelBinding = originSslStream == null
            ? null
            : TryCaptureOriginChannelBinding(originSslStream, proxyServer);

        return new TcpServerConnection(proxyServer, tcpServerSocket, stream, remoteHostName, remotePort, isHttps,
            negotiatedApplicationProtocol, httpVersion, externalProxy, boundEndPoint ?? upStreamEndPoint, cacheKey)
        {
            IsWinAuthenticated = upstreamProxyWinAuthenticated,
            UsedClientCertificate = usedClientCertificate,
            OriginChannelBinding = originChannelBinding,
            Timing = timing,
            PinnedShardIndex = pinnedShardIndex,
            PoolSizeLimit = sessionArgs?.UpstreamHttpClient?.MaxConnectionsPerServer
                            ?? sessionArgs?.ProxyEndPoint?.MaxCachedConnections
        };
    }

    /// <summary>
    ///     Shared outbound destination policy for both the SOCKS-origin check and each Happy Eyeballs
    ///     address attempt. Upstream proxy hops are exempt; when
    ///     <see cref="ProxyServer.BlockPrivateNetworkDestinations" /> is on, only
    ///     <see cref="PrivateNetworkGuard.IsBlocked" /> is used (loopback included); otherwise
    ///     <see cref="ProxyServer.BlockLoopbackDestinations" /> uses
    ///     <see cref="PrivateNetworkGuard.IsLoopback" /> alone.
    /// </summary>
    private static OutboundDestinationBlockedException? EvaluateOutboundDestinationPolicy(
        ProxyServer proxyServer, IPAddress address, string hostname, bool exemptAsUpstreamProxy)
    {
        if (exemptAsUpstreamProxy) return null;

        if (proxyServer.BlockPrivateNetworkDestinations && PrivateNetworkGuard.IsBlocked(address))
            return new OutboundDestinationBlockedException(hostname, address.ToString());

        if (proxyServer.BlockLoopbackDestinations && PrivateNetworkGuard.IsLoopback(address))
            return new OutboundDestinationBlockedException(hostname, address.ToString(),
                OutboundDestinationBlockedException.LoopbackDestinationBlockTag.Instance);

        return null;
    }

    /// <summary>
    ///     Attaches a fire-and-forget continuation to each still-in-flight Happy Eyeballs attempt after
    ///     a race has already been decided by a different, faster address, so that a straggler which
    ///     later connects anyway has its socket disposed instead of leaking. Failed attempts
    ///     (<c>Ok=false</c>) already disposed their sockets inside <c>ConnectToAddressAsync</c>.
    /// </summary>
    private static void AbandonLosingAttempts(
        IReadOnlyCollection<Task<(bool Ok, Socket? Socket, IPEndPoint? Bound, Exception? Error, IPAddress Address)>>
            losingAttempts)
    {
        foreach (var attempt in losingAttempts)
            _ = attempt.ContinueWith(
                static completed =>
                {
                    if (!completed.IsCompletedSuccessfully) return;
                    var result = completed.Result;
                    if (result.Ok && result.Socket != null) result.Socket.Dispose();
                },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    ///     Reorders resolved addresses per RFC 8305 §4 so the Happy Eyeballs race above alternates
    ///     between address families instead of exhausting one family before trying the other. IPv6 goes
    ///     first at every interleave position when both families are present, matching real browser/OS
    ///     dual-stack behavior (RFC 6724 destination-address ordering ranks IPv6 higher by default, and
    ///     browsers connect over IPv6 whenever it is available and healthy) rather than depending on
    ///     whichever order the platform resolver happens to return, which is not guaranteed consistent
    ///     across environments. A client behind this proxy should end up reaching the origin over the
    ///     same address family a direct (non-proxied) connection from the same machine would have used;
    ///     otherwise the origin can legitimately treat the two connections differently (e.g. CDN/WAF
    ///     bot-management and IP-reputation scoring are commonly far stricter for shared/NAT'd IPv4
    ///     ranges than for unique-per-device IPv6 addresses). Relative order within each family (the
    ///     resolver's own preference, e.g. RFC 6724 destination-address ordering) is preserved unchanged;
    ///     only the interleaving across families is added.
    /// </summary>
    /// <remarks>Internal (rather than private) so it can be unit tested directly.</remarks>
    internal static IPAddress[] InterleaveByAddressFamily(IPAddress[] addresses)
    {
        if (addresses.Length <= 1) return addresses;

        var firstFamily = addresses.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6)
            ? AddressFamily.InterNetworkV6
            : addresses[0].AddressFamily;
        var primary = new List<IPAddress>(addresses.Length);
        var secondary = new List<IPAddress>(addresses.Length);
        foreach (var address in addresses)
            if (address.AddressFamily == firstFamily)
                primary.Add(address);
            else
                secondary.Add(address);

        // Every address shared the same family - nothing to interleave.
        if (secondary.Count == 0) return addresses;

        var result = new IPAddress[addresses.Length];
        var i = 0;
        var p = 0;
        var s = 0;
        while (p < primary.Count || s < secondary.Count)
        {
            if (p < primary.Count) result[i++] = primary[p++];
            if (s < secondary.Count) result[i++] = secondary[s++];
        }

        return result;
    }

    /// <summary>
    ///     True for upstream proxy types Titanium speaks HTTP to (plaintext or TLS-wrapped), as opposed to
    ///     SOCKS.
    /// </summary>
    internal static bool IsHttpUpstreamHop(ExternalProxyType proxyType)
    {
        return proxyType is ExternalProxyType.Http or ExternalProxyType.Https;
    }

    /// <summary>
    ///     Completes the TLS handshake with an HTTPS upstream proxy, so every byte after it — the
    ///     <c>Proxy-Authorization</c> credentials, the <c>CONNECT</c>, the plain HTTP request — is
    ///     confidential. Certificate validation goes through the same origin callback as any other
    ///     upstream TLS hop, so pinning, custom CAs, and <c>IgnoreServerCertificateErrors</c> behave
    ///     identically.
    /// </summary>
    private static async Task<Stream> EstablishUpstreamProxyTlsAsync(ProxyServer proxyServer, Stream networkStream,
        IExternalProxy proxy, SessionEventArgsBase? sessionArgs, CancellationToken cancellationToken)
    {
        var (configuredTimeout, effectiveTimeoutSecs) =
            ConnectHandshakeBudget.ResolveTimeout(proxyServer, sessionArgs);
        using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken, configuredTimeout);
        var sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false,
            (sender, certificate, chain, sslPolicyErrors) =>
                handshakeBudget.RunCallback(() =>
                    proxyServer.ValidateServerCertificate(sender, sessionArgs, certificate, chain, sslPolicyErrors)));

        var options = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = null,
            TargetHost = proxy.HostName,
            ClientCertificates = null,
            EnabledSslProtocols = proxyServer.SupportedSslProtocols,
            CertificateRevocationCheckMode = proxyServer.CheckCertificateRevocation
        };

        try
        {
            await ConnectHandshakeBudget.AwaitHandshakeAsync(
                sslStream.AuthenticateAsClientAsync(options, handshakeBudget.Token),
                handshakeBudget,
                () =>
                {
                    try { sslStream.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                    try { networkStream.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                },
                proxy.HostName, proxy.Port, configuredTimeout, effectiveTimeoutSecs);
            return sslStream;
        }
        catch
        {
            await sslStream.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    ///     Sends an HTTP CONNECT for <paramref name="authority" /> through an already-open stream to
    ///     <paramref name="proxy" />, handling Basic and WinAuth 407 challenges. Returns whether WinAuth
    ///     was used successfully.
    /// </summary>
    private static async Task<bool> EstablishHttpUpstreamConnectAsync(ProxyServer proxyServer, HttpServerStream stream,
        IExternalProxy proxy, string authority, bool isHttps, Version httpVersion,
        SessionEventArgsBase? sessionArgs, CancellationToken cancellationToken)
    {
        var (configuredTimeout, effectiveTimeoutSecs) =
            ConnectHandshakeBudget.ResolveTimeout(proxyServer, sessionArgs);
        using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken, configuredTimeout);
        return await ConnectHandshakeBudget.AwaitHandshakeAsync(
            ExchangeHttpUpstreamConnectAsync(proxyServer, stream, proxy, authority, isHttps, httpVersion,
                handshakeBudget.Token),
            handshakeBudget,
            () =>
            {
                try { stream.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
            },
            proxy.HostName, proxy.Port, configuredTimeout, effectiveTimeoutSecs);
    }

    private static async Task<bool> ExchangeHttpUpstreamConnectAsync(ProxyServer proxyServer,
        HttpServerStream stream, IExternalProxy proxy, string authority, bool isHttps, Version httpVersion,
        CancellationToken cancellationToken)
    {
        var authorityBytes = authority.GetByteString();
        var connectRequest = new ConnectRequest(authorityBytes)
        {
            IsHttps = isHttps,
            RequestUriString8 = authorityBytes,
            HttpVersion = httpVersion
        };

        connectRequest.Headers.AddHeader(KnownHeaders.Connection, KnownHeaders.ConnectionKeepAlive);
        connectRequest.Headers.AddHeader(KnownHeaders.Host, authority);

        if (!proxy.UseDefaultCredentials &&
            !string.IsNullOrEmpty(proxy.UserName) && proxy.Password != null)
        {
            connectRequest.Headers.AddHeader(HttpHeader.ProxyConnectionKeepAlive);
            connectRequest.Headers.AddHeader(
                HttpHeader.GetProxyAuthorizationHeader(proxy.UserName, proxy.Password));
        }

        var authenticationData = new InternalDataStore();
        var authenticationAttempts = 0;
        var maxAuthAttempts = proxyServer.ResourceLimits.MaxUpstreamProxyAuthenticationAttempts;

        while (true)
        {
            await proxyServer.OnBeforeUpStreamConnectRequest(connectRequest);
            await stream.WriteRequestAsync(connectRequest, cancellationToken);

            var httpStatus = await stream.ReadResponseStatus(cancellationToken)
                             ?? throw new IOException(
                                 "Upstream proxy closed the connection before sending a CONNECT response.");
            var headers = new HeaderCollection();
            await HeaderParser.ReadHeaders(stream, headers, cancellationToken, stream.HeaderBudget(isRequest: false));

            if (httpStatus.StatusCode == (int)HttpStatusCode.OK ||
                httpStatus.Description.EqualsIgnoreCase("Connection Established"))
                return authenticationAttempts > 0;

            var bodyPreview = await DrainUpstreamProxyResponseBody(stream, headers, cancellationToken);

            NoteUpstreamAuthCap(proxyServer, authenticationAttempts, maxAuthAttempts);

            if (httpStatus.StatusCode != (int)HttpStatusCode.ProxyAuthenticationRequired ||
                authenticationAttempts >= maxAuthAttempts)
                throw CreateUpstreamProxyConnectException(httpStatus, headers, bodyPreview);

            // RFC 7616 Digest is answered from configured user name/password credentials. It carries no
            // per-socket context, so it is tried before the connection-oriented schemes below.
            if (!proxy.UseDefaultCredentials &&
                TryGetUpstreamProxyDigestChallenge(headers, out var digestParameters) &&
                UpstreamDigestClient.TryCreateAuthorization(proxy, digestParameters!, "CONNECT", authority,
                    authenticationData))
            {
                connectRequest.Headers.SetOrAddHeaderValue(KnownHeaders.ProxyAuthorization,
                    "Digest " + UpstreamDigestClient.CurrentHeaderValue(authenticationData));
                connectRequest.Headers.SetOrAddHeaderValue(KnownHeaders.ProxyConnection,
                    KnownHeaders.ConnectionKeepAlive.String);
                authenticationAttempts++;
                continue;
            }

            if (!proxy.UseDefaultCredentials ||
                !TryGetUpstreamProxyAuthenticationChallenge(headers, out var scheme, out var challenge))
            {
                throw CreateUpstreamProxyConnectException(httpStatus, headers, bodyPreview);
            }

            if (headers.GetHeaderValueOrNull(KnownHeaders.Connection)
                    ?.EqualsIgnoreCase(KnownHeaders.ConnectionClose.String) == true ||
                headers.GetHeaderValueOrNull(KnownHeaders.ProxyConnection)
                    ?.EqualsIgnoreCase(KnownHeaders.ProxyConnectionClose.String) == true)
            {
                throw CreateUpstreamProxyConnectException(httpStatus, headers, bodyPreview,
                    "Upstream proxy closed the connection during authentication");
            }

            var token = proxyServer.GenerateUpstreamProxyWinAuthToken(proxy, scheme!, challenge,
                authenticationData);
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("Failed to generate an upstream proxy authentication token");

            connectRequest.Headers.SetOrAddHeaderValue(KnownHeaders.ProxyAuthorization,
                string.Concat(scheme, token));
            connectRequest.Headers.SetOrAddHeaderValue(KnownHeaders.ProxyConnection,
                KnownHeaders.ConnectionKeepAlive.String);
            authenticationAttempts++;
        }
    }

    /// <summary>
    ///     Finds a <c>Proxy-Authenticate: Digest</c> challenge and returns its parameters (the value
    ///     with the scheme token removed).
    /// </summary>
    private static bool TryGetUpstreamProxyDigestChallenge(HeaderCollection headers,
        out string? challengeParameters)
    {
        challengeParameters = null;

        var authenticationHeaders = headers.GetHeaders(KnownHeaders.ProxyAuthenticate.String);
        if (authenticationHeaders == null) return false;

        const string scheme = "Digest";
        foreach (var header in authenticationHeaders)
        {
            var value = header.Value.AsSpan().TrimStart();
            if (!value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) continue;

            // Reject a longer token that merely begins with the scheme name ("Digestish").
            if (value.Length > scheme.Length && !char.IsWhiteSpace(value[scheme.Length])) continue;

            challengeParameters = value.Length == scheme.Length
                ? string.Empty
                : value[scheme.Length..].Trim().ToString();
            return true;
        }

        return false;
    }

    private static void NoteUpstreamAuthCap(ProxyServer proxyServer, int authenticationAttempts, int maxAuthAttempts)
    {
        if (authenticationAttempts >= maxAuthAttempts)
            ProxyLog.LimitExceeded(proxyServer.Logger, LimitId.UpstreamProxyAuthAttempts, PolicyMode.Enforce,
                authenticationAttempts, maxAuthAttempts, "407");
    }

    private static bool TryGetUpstreamProxyAuthenticationChallenge(HeaderCollection headers, out string? scheme,
        out string? challenge)
    {
        scheme = null;
        challenge = null;
        var authenticationHeaders = headers.GetHeaders(KnownHeaders.ProxyAuthenticate.String);
        if (authenticationHeaders == null) return false;

        foreach (var supportedScheme in UpstreamProxyAuthenticationSchemes)
            foreach (var header in authenticationHeaders)
            {
                var value = header.Value.Trim();
                if (!value.StartsWith(supportedScheme, StringComparison.OrdinalIgnoreCase) ||
                    value.Length > supportedScheme.Length && !char.IsWhiteSpace(value[supportedScheme.Length]))
                    continue;

                scheme = supportedScheme;
                challenge = value.Length == supportedScheme.Length
                    ? null
                    : value.Substring(supportedScheme.Length).Trim();
                return true;
            }

        return false;
    }

    private static UpstreamProxyConnectException CreateUpstreamProxyConnectException(
        ResponseStatusInfo httpStatus, HeaderCollection headers, string? bodyPreview, string? message = null)
    {
        var headerSnapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers.Where(header => !headerSnapshot.ContainsKey(header.Name)))
        {
            headerSnapshot[header.Name] = header.Value;
        }

        var effectiveMessage = message ??
                               $"Upstream proxy failed to create a secure tunnel (HTTP {httpStatus.StatusCode} {httpStatus.Description}).";

        return new UpstreamProxyConnectException(effectiveMessage, httpStatus.StatusCode, httpStatus.Description,
            headerSnapshot, bodyPreview);
    }

    private static async Task<string?> DrainUpstreamProxyResponseBody(HttpServerStream stream,
        HeaderCollection headers, CancellationToken cancellationToken)
    {
        using var preview = new MemoryStream();

        var transferEncoding = headers.GetHeaderValueOrNull(KnownHeaders.TransferEncoding);
        if (transferEncoding != null && transferEncoding.ContainsIgnoreCase(KnownHeaders.TransferEncodingChunked.String))
        {
            await DrainChunkedBody(stream, preview, cancellationToken);
            return PreviewToString(preview);
        }

        var contentLengthValue = headers.GetHeaderValueOrNull(KnownHeaders.ContentLength);
        if (!long.TryParse(contentLengthValue, out var remaining) || remaining <= 0) return null;

        await DrainBytes(stream, remaining, preview, cancellationToken);
        return PreviewToString(preview);
    }

    private static string? PreviewToString(MemoryStream preview)
    {
        if (preview.Length == 0) return null;
        return Encoding.UTF8.GetString(preview.GetBuffer(), 0, (int)preview.Length);
    }

    private static async Task DrainChunkedBody(HttpServerStream stream, MemoryStream preview,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var chunkHead = await stream.ReadLineAsync(cancellationToken);
            if (chunkHead == null)
                throw new IOException("Upstream proxy closed the connection while sending a chunked response body");

            var idx = chunkHead.IndexOf(';');
            if (idx >= 0) chunkHead = chunkHead.Substring(0, idx);

            if (!int.TryParse(chunkHead, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var chunkSize))
                throw new IOException("Upstream proxy sent an invalid chunk header during authentication");

            if (chunkSize == 0)
            {
                // consume the optional trailer headers until the terminating blank line
                while (!string.IsNullOrEmpty(await stream.ReadLineAsync(cancellationToken)))
                {
                    // Trailer fields are intentionally discarded after authentication.
                }

                return;
            }

            // chunk data followed by its trailing CRLF
            await DrainBytes(stream, chunkSize, preview, cancellationToken);
            await DrainBytes(stream, 2, null, cancellationToken);
        }
    }

    private static async Task DrainBytes(HttpServerStream stream, long count, MemoryStream? preview,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (count > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken);
                if (read <= 0)
                    throw new IOException("Upstream proxy closed the connection while sending a response body");

                if (preview != null && preview.Length < UpstreamProxyRejectionBodyPreviewLimit)
                {
                    var toCopy = Math.Min(read, UpstreamProxyRejectionBodyPreviewLimit - (int)preview.Length);
                    await preview.WriteAsync(buffer.AsMemory(0, toCopy), cancellationToken);
                }

                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }


    /// <summary>
    ///     Release connection back to cache.
    /// </summary>
    /// <param name="connection">The Tcp server connection to return.</param>
    /// <param name="close">Should we just close the connection instead of reusing?</param>
    internal Task Release(TcpServerConnection? connection, bool close = false, bool immediateClose = false)
    {
        if (connection == null) return Task.CompletedTask;

        // already scheduled for disposal: never pool it again.
        if (connection.IsDisposalScheduled) return Task.CompletedTask;

        // Drop exclusive lease before pooling or disposing so the next Get can TryEnterLease.
        connection.ExitLease();

        if (close || _shuttingDown || !CanReturnToPool(connection))
        {
            if (immediateClose)
                DisposeImmediately(connection);
            else
                ScheduleDisposal(connection);
            return Task.CompletedTask;
        }

        connection.MarkPoolAccess();
        PoolReleased(connection);
        return Task.CompletedTask;
    }

    private bool CanReturnToPool(TcpServerConnection connection)
    {
        // An ALPN=h2 or h2c-intent socket whose HTTP/2 connection preface was never written (a capability
        // probe or an unadopted prefetch) is not a usable h2 session: the origin applies a preface timeout
        // and tears it down. Pooling one lets it be adopted many seconds later.
        bool unstartedHttp2 =
            (connection.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2 || connection.Http2Cleartext) &&
            !connection.Http2SessionStarted;
        // Shard-pinned origins stay poolable, but only under their shard-qualified bucket key so another
        // shard can never rent (or return) a socket bound to a different reactor thread.
        return Server.EnableConnectionPool
            && !connection.IsWinAuthenticated
            && !connection.IsAuthenticationPinned
            && !connection.UsedClientCertificate
            && !connection.IsClosed
            && !unstartedHttp2;
    }

    private static int ResolvePinnedShard(TcpServerConnection connection)
    {
        if (connection.PinnedShardIndex >= 0)
            return connection.PinnedShardIndex;
        return connection.Stream.TransportStream switch
        {
            LinuxEpollStream { IsShardPinned: true } epoll => epoll.PinnedShardIndex,
            H2H1LoopOriginStream { IsShardPinnedOrigin: true } loop => loop.PinnedShardIndex,
            _ => -1,
        };
    }

    private static string PoolBucketKey(TcpServerConnection connection) =>
        GetShardPoolKey(connection.CacheKey, ResolvePinnedShard(connection));

    internal async Task Release(Task<TcpServerConnection?>? connectionCreateTask, bool closeServerConnection)
    {
        if (connectionCreateTask == null) return;

        TcpServerConnection? connection = null;
        try
        {
            connection = await connectionCreateTask;
        }
        catch
        {
            // ignore
        }
        finally
        {
            if (connection != null) await Release(connection, closeServerConnection);
        }
    }

    private async Task ClearOutdatedConnections()
    {
        while (runCleanUpTask)
        {
            try
            {
                EvictStalePooledConnections();
                Server.TrimOriginCapabilityCaches();
            }
            catch (Exception e)
            {
                ProxyDiagnostics.ReportException(Server.Logger, "An error occurred when disposing server connections",
                    e);
            }

            // cleanup every 3 seconds by default; exit promptly when disposed.
            try
            {
                await Task.Delay(1000 * 3, _cleanupCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass of the 3-second pool sweep. Safe to call beside rent and release.</summary>
    internal void EvictStalePooledConnections()
    {
        long now = Environment.TickCount64;
        long staleBefore = now - (Server.ConnectionTimeOutSeconds * 1000L);
        foreach (var item in cache)
        {
            SweepBucket(item.Key, item.Value, staleBefore);
        }

        DrainDisposalBag();
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposed) return;

        _shuttingDown = true;
        runCleanUpTask = false;
        _cleanupCts.Cancel();

        if (disposing)
        {
            try
            {
                poolLock.EnterWriteLock();
                DrainAndClearBuckets();
            }
            finally
            {
                poolLock.ExitWriteLock();
            }

            DrainDisposalBag();

            // Join the cleanup loop before disposing its CTS so Token access cannot race Dispose.
            try { _cleanupTask.Wait(TimeSpan.FromSeconds(5), _cleanupCts.Token); }
            catch { /* best effort / already cancelled */ }
            _cleanupCts.Dispose();
            // poolLock is left for GC: disposing it while a late reader enters can throw.
        }

        disposed = true;
    }

    private void PoolReleased(TcpServerConnection connection)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (connection.IsDisposalScheduled)
            {
                ScheduleDisposal(connection);
                return;
            }

            var cached = connection.PoolBucket;
            PoolPut result;
            if (cached != null && !cached.IsRemoved)
            {
                result = PushAndConfirm(cached, connection);
            }
            else if (cache.TryGetValue(PoolBucketKey(connection), out var hot) && hot != null && !hot.IsRemoved)
            {
                result = PushAndConfirm(RememberBucket(connection, hot), connection);
            }
            else
            {
                result = PushCold(connection);
            }
            if (result == PoolPut.Retry)
            {
                continue;
            }

            if (result == PoolPut.Stored)
            {
                connection.Budget?.Pulse(); return;
            }

            if (result == PoolPut.Drop)
            {
                ScheduleDisposal(connection);
            }

            return;
        }

        ScheduleDisposal(connection);
    }

    private PoolPut PushCold(TcpServerConnection connection)
    {
        poolLock.EnterReadLock();
        try
        {
            if (_shuttingDown)
            {
                return PoolPut.Drop;
            }

            var bucket = cache.GetOrAdd(PoolBucketKey(connection), static _ => new ConnectionBucket());
            if (bucket.IsRemoved)
            {
                return PoolPut.Retry;
            }

            RememberBucket(connection, bucket);
            return PushAndConfirm(bucket, connection);
        }
        finally
        {
            poolLock.ExitReadLock();
        }
    }

    private PoolPut PushAndConfirm(ConnectionBucket bucket, TcpServerConnection connection)
    {
        var limit = connection.PoolSizeLimit ?? Server.MaxCachedConnections;
        bucket.PushBounded(connection, limit, disposalBag);
        if (!bucket.IsRemoved && !_shuttingDown)
        {
            return PoolPut.Stored;
        }

        if (!TryDetach(bucket, connection))
        {
            return PoolPut.Done;
        }

        return _shuttingDown ? PoolPut.Drop : PoolPut.Retry;
    }

    private bool TryDetach(ConnectionBucket bucket, TcpServerConnection target)
    {
        var held = new List<TcpServerConnection>();
        var found = false;
        while (bucket.TryPop(out var item) && item != null)
        {
            if (ReferenceEquals(item, target))
            {
                found = true;
                break;
            }

            held.Add(item);
        }

        RestoreHeld(bucket, held);
        return found;
    }

    private void RestoreHeld(ConnectionBucket bucket, List<TcpServerConnection> held)
    {
        foreach (var item in held)
        {
            if (bucket.IsRemoved || item.IsDisposalScheduled || _shuttingDown)
            {
                if (item.TryEnterLease())
                {
                    ScheduleDisposal(item);
                }

                continue;
            }

            bucket.Push(item);
        }
    }

    private void SweepBucket(string key, ConnectionBucket bucket, long staleBefore)
    {
        var keep = new List<TcpServerConnection>();
        while (bucket.TryPop(out var connection) && connection != null)
        {
            if (!Server.EnableConnectionPool || connection.LastAccessTick64 < staleBefore)
            {
                // Lease exclusivity: a renter that already owns the socket must not be disposed.
                if (connection.TryEnterLease())
                {
                    ScheduleDisposal(connection);
                }
            }
            else
            {
                keep.Add(connection);
            }
        }

        foreach (var connection in keep)
        {
            if (bucket.IsRemoved || connection.IsDisposalScheduled)
            {
                if (connection.TryEnterLease())
                {
                    ScheduleDisposal(connection);
                }

                continue;
            }

            bucket.Push(connection);
            if (bucket.IsRemoved || _shuttingDown)
            {
                DrainRemoved(bucket);
            }
        }

        if (!bucket.IsEmpty)
        {
            return;
        }

        RemoveBucketIfEmpty(key, bucket);
    }

    private void DrainRemoved(ConnectionBucket bucket)
    {
        while (bucket.TryPop(out var item) && item != null)
        {
            if (item.TryEnterLease())
            {
                ScheduleDisposal(item);
            }
        }
    }

    private void RemoveBucketIfEmpty(string key, ConnectionBucket bucket)
    {
        poolLock.EnterWriteLock();
        try
        {
            if (bucket.IsRemoved || !bucket.IsEmpty)
            {
                return;
            }

            bucket.MarkRemoved();
            DrainRemoved(bucket);
            cache.TryRemove(new KeyValuePair<string, ConnectionBucket>(key, bucket));
        }
        finally
        {
            poolLock.ExitWriteLock();
        }
    }

    private void DrainAndClearBuckets()
    {
        foreach (var bucket in cache.Values)
        {
            bucket.MarkRemoved();
            while (bucket.TryPop(out var connection) && connection != null)
            {
                ScheduleDisposal(connection);
            }
        }

        cache.Clear();
    }

    private void ScheduleDisposal(TcpServerConnection connection)
    {
        if (!connection.TryScheduleDisposal())
        {
            return;
        }

        if (disposed)
        {
            // The cleanup loop has already stopped and the bag will never be drained again, so a late
            // release after Dispose must dispose the socket here instead of leaking it.
            connection.Dispose();
            return;
        }

        disposalBag.Add(connection);
    }

    private static void DisposeImmediately(TcpServerConnection connection)
    {
        if (!connection.TryScheduleDisposal())
        {
            return;
        }

        // The caller is already finished with this origin connection (dead, reset, or aborted), so
        // there is no graceful FIN to wait for: close the socket and return the parse buffer now
        // instead of retaining it in the three-second disposal bag.
        connection.DisposeImmediate();
    }

    private void DrainDisposalBag()
    {
        while (disposalBag.TryTake(out var connection))
        {
            connection?.Dispose();
        }
    }

    private enum PoolPut
    {
        Stored,
        Retry,
        Done,
        Drop,
    }

    /// <summary>
    /// Array-backed LIFO of idle sockets for one cache key. <see cref="_removed" /> is set before the
    /// bucket leaves <see cref="cache" />. A push that observes it afterwards drains the socket back out.
    /// The stack grows under <see cref="_gate" /> and nulls a slot when it is popped.
    /// </summary>
    internal sealed class ConnectionBucket
    {
        private readonly Lock _gate = new();

        private TcpServerConnection?[] _slots = new TcpServerConnection?[8];

        private int _count;

        private volatile bool _removed;

        internal bool IsRemoved => _removed;

        internal bool IsEmpty
        {
            get
            {
                lock (_gate)
                    return _count == 0;
            }
        }

        internal void MarkRemoved() => _removed = true;

        internal void Push(TcpServerConnection connection)
        {
            lock (_gate)
                PushLocked(connection);
        }

        internal bool TryPop(out TcpServerConnection? connection)
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    connection = null;
                    return false;
                }

                var index = --_count;
                connection = _slots[index];
                _slots[index] = null;
                return connection != null;
            }
        }

        internal void PushBounded(TcpServerConnection connection, int limit, ConcurrentBag<TcpServerConnection> disposal)
        {
            lock (_gate)
            {
                while (_count >= limit)
                {
                    if (_count == 0)
                        break;

                    var index = --_count;
                    var stale = _slots[index];
                    _slots[index] = null;
                    if (stale != null && stale.TryScheduleDisposal())
                        disposal.Add(stale);
                }

                PushLocked(connection);
            }
        }

        private void PushLocked(TcpServerConnection connection)
        {
            if (_count == _slots.Length)
            {
                var grown = new TcpServerConnection[_slots.Length * 2];
                Array.Copy(_slots, grown, _count);
                _slots = grown;
            }

            _slots[_count++] = connection;
        }
    }

    /// <summary>
    ///     The stream goes first: on Linux it holds a reference to the socket handle, and closing a socket waits until every
    ///     reference is released.
    /// </summary>
    private static void CloseHandshakeTransport(Socket? socket, IDisposable? stream)
    {
        try
        {
            stream?.Dispose();
        }
        finally
        {
            socket?.Close();
        }
    }

    /// <summary>TLS SNI and the name checked against the origin certificate. A cluster's serverName replaces the origin host.</summary>
    private static string ClusterTargetHost(SessionEventArgsBase? session, string remoteHostName) =>
        UpstreamTlsMaterial.For(session?.UpstreamHttpClient)?.ServerName ?? remoteHostName;

    private static SslProtocols ClusterSslProtocols(SessionEventArgsBase? session, SslProtocols fallback)
    {
        var text = session?.UpstreamHttpClient?.SslProtocols;
        if (string.IsNullOrEmpty(text) || !Enum.TryParse(text, out SslProtocols parsed) || parsed == SslProtocols.None)
        {
            return fallback;
        }

        return parsed;
    }

    private readonly struct UnixDestinationConnect
    {
        internal required ProxyServer ProxyServer { get; init; }
        internal required string Hostname { get; init; }
        internal required string RemoteHostName { get; init; }
        internal required int RemotePort { get; init; }
        internal required Version HttpVersion { get; init; }
        internal required string CacheKey { get; init; }
        internal SessionEventArgsBase? SessionArgs { get; init; }
        internal required CancellationToken CancellationToken { get; init; }
        internal int PinnedShardIndex { get; init; }
    }

    private static async Task<TcpServerConnection?> ConnectUnixDestinationAsync(UnixDestinationConnect connect)
    {
        var proxyServer = connect.ProxyServer;
        var hostname = connect.Hostname;
        var remoteHostName = connect.RemoteHostName;
        var remotePort = connect.RemotePort;
        var httpVersion = connect.HttpVersion;
        var cacheKey = connect.CacheKey;
        var sessionArgs = connect.SessionArgs;
        var cancellationToken = connect.CancellationToken;
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Unix domain destinations are not supported on Windows.");
        }

        var path = hostname[5..];
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken).ConfigureAwait(false);
            var stream = new HttpServerStream(
                proxyServer, TcpTransportFactory.CreateTcpTransport(
                    socket, ownsSocket: true, proxyServer.LinuxTransport, proxyServer.EffectiveIoUringShards(), proxyServer.EffectiveIoUringBuffers()), proxyServer.BufferPool, cancellationToken);
            return new TcpServerConnection(
                proxyServer, socket, stream, remoteHostName, remotePort, false, default, httpVersion, null, null, cacheKey)
            {
                PinnedShardIndex = connect.PinnedShardIndex,
                PoolSizeLimit = sessionArgs?.UpstreamHttpClient?.MaxConnectionsPerServer
                                ?? sessionArgs?.ProxyEndPoint?.MaxCachedConnections,
            };
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static class ProxySocketConnectionTaskFactory
    {
        private static IAsyncResult BeginConnect(IPAddress address, int port, AsyncCallback? requestCallback,
            object? state)
        {
            var socket = state as ProxySocket.ProxySocket
                         ?? throw new InvalidOperationException("Proxy socket APM state is missing.");
            return socket.BeginConnect(address, port, requestCallback, state);
        }

        private static IAsyncResult BeginConnect(string hostName, int port, AsyncCallback? requestCallback,
            object? state)
        {
            var socket = state as ProxySocket.ProxySocket
                         ?? throw new InvalidOperationException("Proxy socket APM state is missing.");
            return socket.BeginConnect(hostName, port, requestCallback, state);
        }

        private static void EndConnect(IAsyncResult asyncResult)
        {
            var socket = asyncResult.AsyncState as ProxySocket.ProxySocket
                         ?? throw new InvalidOperationException("Proxy socket APM state is missing.");
            socket.EndConnect(asyncResult);
        }

        public static Task CreateTask(ProxySocket.ProxySocket socket, IPAddress ipAddress, int port)
        {
            return Task.Factory.FromAsync(BeginConnect, EndConnect, ipAddress, port, socket);
        }

        public static Task CreateTask(ProxySocket.ProxySocket socket, string hostName, int port)
        {
            return Task.Factory.FromAsync(BeginConnect, EndConnect, hostName, port, socket);
        }
    }
}
