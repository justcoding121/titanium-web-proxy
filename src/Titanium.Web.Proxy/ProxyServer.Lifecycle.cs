using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Helpers.WinHttp;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Pac;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy;

/// <inheritdoc />
/// <summary>
///     This class is the backbone of proxy. One can create as many instances as needed.
///     However care should be taken to avoid using the same listening ports across multiple instances.
/// </summary>
public partial class ProxyServer : IDisposable
{
    private volatile bool _stopAccepting;
    /// <summary>
    ///     Start this proxy server instance.
    ///     <para>
    ///         Transactional: if any endpoint fails to start, every listener this call already
    ///         started is stopped, the system-upstream-proxy resolver (if this call created one) is
    ///         disposed, and <see cref="ProxyRunning" /> is left <see langword="false" /> before the
    ///         exception propagates. A caller that catches the exception is left with an instance in
    ///         exactly the same state as before calling <see cref="Start" />, not a partially-bound
    ///         proxy with some endpoints silently listening.
    ///     </para>
    /// </summary>
    /// <param name="changeSystemProxySettings">
    ///     Whether or not clear any system proxy settings which is pointing to our own endpoint (causing a cycle).
    ///     E.g due to ungracious proxy shutdown before.
    /// </param>
    public void Start(bool changeSystemProxySettings = true) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        if (ProxyRunning) throw new InvalidOperationException("Proxy is already running.");

        // Freeze the active logging configuration for the duration of this run.
        ApplyLoggingConfiguration();
        EnsureManagedStackAllowedUnderFips();

        // The one-thread HTTP/3 loop owns receive, QUIC, origin and send. Raising the
        // pool floor to ThreadPoolWorkerThread leaves dozens of workers spinning at
        // one request. Switch off keeps the shipping floor.
        if (!Titanium.Quic.H3OneThreadGate.Enabled)
        {
            SetThreadPoolMinThread(ThreadPoolWorkerThread);
        }

        // Only create the root certificate when at least one endpoint will actually perform
        // TLS decryption and does not already have a custom GenericCertificate.  Endpoints
        // whose DecryptSsl is false never need to generate leaf certificates, so creating a
        // root PFX for them is unnecessary I/O and key-generation work.
        if (ProxyEndPoints.Any(x => x.DecryptSsl && x.GenericCertificate == null))
            CertificateManager.EnsureRootCertificate();

        if (changeSystemProxySettings && SystemProxySettingsManager != null)
        {
            try
            {
                // The fail-open helper holds the port after a crash so old browser hooks
                // still connect. It is not a live Inspector. Stop it before deciding
                // whether the port is taken, then clear hooks only when nothing real
                // is listening.
                foreach (var port in ProxyEndPoints.Select(x => x.Port))
                    LinuxProxyFailOpen.StopIfCoveringPort(port);

                // A port that still accepts connections belongs to a live Inspector. Clearing
                // it here is what a second launch did before its own bind failed.
                var ownedPorts = PortsEligibleForStaleProxyClear(ProxyEndPoints.Select(x => x.Port));
                var protocolToRemove = SystemProxySettingsManager.GetStaleLocalProxyProtocols(ownedPorts);
                if (protocolToRemove != ProxyProtocolType.None)
                    SystemProxySettingsManager.RemoveProxy(protocolToRemove, false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Clearing stale system proxy on Start failed (continuing)");
            }
        }

        var assignedSystemUpStreamResolver = false;
        if (ForwardToUpstreamGateway && GetCustomUpStreamProxyFunc == null)
        {
            // A caller-supplied PAC script wins over platform discovery: it is an explicit instruction,
            // and evaluating it in the sandboxed PAC engine keeps the behavior identical on every OS.
            systemProxyResolver = SystemUpstreamProxyResolver ??
                                  (UpstreamProxyConfigurationScript is { } script
                                      ? new ScriptUpstreamProxyResolver(script, GetOwnListeningPorts)
                                      : SystemUpstreamProxyResolverFactory.Create(GetOwnListeningPorts));

            GetCustomUpStreamProxyFunc = GetSystemUpStreamProxy;
            assignedSystemUpStreamResolver = true;
        }

        _stopAccepting = false;
        ProxyRunning = true;

        // Name only, per the plan's rollout section - never hosts, URLs or secrets.
        ProxyLog.EffectiveProfileAtStartup(logger, profile, policyModes);
        if (ResourceLimits.MaxDecompressionRatio is { } ratio &&
            DecompressionRatioDiffersFromDefault(ratio))
        {
            ProxyLog.ReservedLimit(logger, "server.limits.maxDecompressionRatio", ratio,
                "Body expansion is bounded by maxBufferedBodyBytes.");
        }

        if (ResourceLimits.MaxEncodedBodyBytes is { } encoded)
        {
            ProxyLog.ReservedLimit(logger, "server.limits.maxEncodedBodyBytes", encoded,
                "The enforced whole-body budget is maxBufferedBodyBytes.");
        }

        if (ResourceLimits.MaxDecodedBodyBytes is { } decoded)
        {
            ProxyLog.ReservedLimit(logger, "server.limits.maxDecodedBodyBytes", decoded,
                "The enforced whole-body budget is maxBufferedBodyBytes.");
        }

        ReportLiteEligibilityAtStartup();

        _ = CertificateManager.ClearIdleCertificates();

        var startedTcpEndPoints = new List<ProxyEndPoint>();
        var startedQuicEndPoints = new List<IQuicInboundEndPoint>();
        var createdQuicListenerCts = false;

        try
        {
            ValidateExplicitAltSvc();

            var hasUdpOnlyQuic = ProxyEndPoints.Any(IsUdpOnlyQuicEndPoint);
            var hasDualListenHttp3 = ProxyEndPoints.Any(WantsDualListenHttp3);
            var needsInboundHttp3 = EnableHttp3 && (hasUdpOnlyQuic || hasDualListenHttp3);

            if (needsInboundHttp3)
                quicListenerCts = new CancellationTokenSource();
            else if (EnableHttp3)
            {
                // TCP explicit/SOCKS/transparent endpoints still arm origin-side QUIC
                // (Alt-Svc / H2↔H3 bridge). That is the Inspector/CLI happy path — do not warn.
                // Warn only when nothing can use either inbound or origin H3.
                var hasTcpClientFacingEndpoint = ProxyEndPoints.Any(e =>
                    e is ExplicitProxyEndPoint or SocksProxyEndPoint or TransparentProxyEndPoint);
                if (!hasTcpClientFacingEndpoint)
                {
                    Logger.LogWarning(
                        "EnableHttp3 is true but no inbound HTTP/3 endpoint is registered. " +
                        "Add a TransparentQuicProxyEndPoint, an ExplicitQuicProxyEndPoint, " +
                        "or a transparent/explicit endpoint with EnableHttp3, before calling Start().");
                }
            }

            // UDP-only QUIC first (no TCP on that port): transparent interception and explicit HTTP/3.
            if (needsInboundHttp3 && hasUdpOnlyQuic)
            {
                createdQuicListenerCts = true;
                foreach (var quicEndPoint in ProxyEndPoints.OfType<IQuicInboundEndPoint>())
                {
                    if (!IsUdpOnlyQuicEndPoint(quicEndPoint.ProxyEndPoint))
                        continue;

                    ListenQuic(quicEndPoint);
                    startedQuicEndPoints.Add(quicEndPoint);
                }
            }

            // TCP endpoints. Dual-listen reverse H3: bind TCP first (assign ephemeral port), then UDP
            // on the same IP:port so HttpClient can discover H3 via Alt-Svc or RequestVersionExact.
            // Windows TCP and UDP port spaces are independent — ephemeral TCP can land on a UDP port
            // that is already taken or inside a UDP exclusion range (WSAEADDRINUSE). bind(0) reissues
            // the port just closed, so a failed attempt must step to the next port.
            foreach (var endPoint in ProxyEndPoints)
            {
                if (IsUdpOnlyQuicEndPoint(endPoint))
                    continue;

                if (endPoint is TransparentProxyEndPoint { EnableHttp3: true } dualListenGate)
                {
                    if (!EnableHttp3)
                        throw new InvalidOperationException(
                            "TransparentProxyEndPoint.EnableHttp3 requires ProxyServer.EnableHttp3 = true.");
                    if (!dualListenGate.DecryptSsl)
                        throw new InvalidOperationException(
                            "TransparentProxyEndPoint.EnableHttp3 requires DecryptSsl = true.");
                }

                if (WantsDualListenHttp3(endPoint) && !EnableHttp3)
                    throw new InvalidOperationException(
                        "ExplicitProxyEndPoint.EnableHttp3 requires ProxyServer.EnableHttp3 = true.");

                var wantDualQuic = EnableHttp3 && WantsDualListenHttp3(endPoint);
                var ephemeralDual = wantDualQuic && endPoint.Port == 0;
                var dualAttempts = 0;
                while (true)
                {
                    dualAttempts++;
                    try
                    {
                        Listen(endPoint);

                        if (!wantDualQuic)
                        {
                            startedTcpEndPoints.Add(endPoint);
                            break;
                        }

                        var dual = (IQuicInboundEndPoint)endPoint;
                        createdQuicListenerCts = true;
                        quicListenerCts ??= new CancellationTokenSource();
                        ListenQuic(dual);
                        startedTcpEndPoints.Add(endPoint);
                        startedQuicEndPoints.Add(dual);
                        break;
                    }
                    catch (Exception ex) when (ephemeralDual && dualAttempts < MaxEphemeralDualListenAttempts
                                               && IsAddressAlreadyInUse(ex))
                    {
                        var failedPort = endPoint.Port;
                        SafeRollback(() => QuitListenQuic((IQuicInboundEndPoint)endPoint));
                        SafeRollback(() => QuitListen(endPoint));
                        endPoint.Port = NextEphemeralDualListenPort(failedPort);
                    }
                }
            }

            // The local PAC endpoint advertises this proxy's first TCP listener, so it can only be bound
            // once those listeners own real ports.
            StartPacServerIfEnabled();
        }
        catch (Exception startEx)
        {
            // Roll back, in reverse dependency order, everything this call already started.
            // QuitListen/QuitListenQuic tolerate a listener that never started (no-op), so it is
            // safe to call them uniformly rather than re-deriving exactly how far each one got.
            ProxyDiagnostics.ReportCaught(logger,
                "ProxyServer.Start failed; rolling back and rethrowing", startEx);
            foreach (var quicEndPoint in startedQuicEndPoints) SafeRollback(() => QuitListenQuic(quicEndPoint));
            foreach (var endPoint in startedTcpEndPoints) SafeRollback(() => QuitListen(endPoint));
            SafeRollback(() => StopInlineReactor());

            if (createdQuicListenerCts)
            {
                SafeRollback(() => quicListenerCts?.Cancel());
                SafeRollback(() => quicListenerCts?.Dispose());
                quicListenerCts = null;
            }

            if (assignedSystemUpStreamResolver)
            {
                try
                {
                    systemProxyResolver?.Dispose();
                }
                catch (Exception ex)
                {
                    OnException(null, ex);
                }

                systemProxyResolver = null;
                GetCustomUpStreamProxyFunc = null;
            }

            SafeRollback(() => pacServer?.Dispose());
            pacServer = null;

            ProxyRunning = false;

            throw;
        }
    }

    /// <summary>
    ///     Binds the opt-in local PAC/WPAD endpoint, advertising this proxy's first TCP listener unless
    ///     <see cref="PacServerOptions.AdvertisingHost" />/<see cref="PacServerOptions.AdvertisingPort" />
    ///     overrides it.
    /// </summary>
    private void StartPacServerIfEnabled()
    {
        if (!EnablePacServer) return;

        var options = PacServerOptions;
        var defaultHost = FormatSystemProxyHostname(ProxyEndPoints
            .FirstOrDefault(x => !IsUdpOnlyQuicEndPoint(x))?.IpAddress ?? IPAddress.Loopback);
        var defaultPort = GetOwnListeningPorts().FirstOrDefault();

        pacServer = new LocalPacServer(options, logger);
        try
        {
            pacServer.Start(options.AdvertisingHost is null && defaultHost.Length > 0 ? defaultHost : null,
                options.AdvertisingPort ?? (defaultPort > 0 ? defaultPort : null));
        }
        catch (Exception ex)
        {
            pacServer.Dispose();
            pacServer = null;
            ProxyDiagnostics.ReportCaught(logger, "Local PAC server failed to start", ex);
            throw;
        }
    }

    /// <summary>
    ///     An explicit TCP endpoint may advertise <c>Alt-Svc</c> only when same-port HTTP/3 is on
    ///     or a backing UDP explicit port / linked <see cref="ExplicitQuicProxyEndPoint" /> is configured.
    ///     Advertising an unbacked port fails here instead of sending clients to a closed UDP port.
    /// </summary>
    private void ValidateExplicitAltSvc()
    {
        foreach (var endPoint in ProxyEndPoints)
        {
            if (endPoint is not ExplicitProxyEndPoint explicitEndPoint || endPoint is ExplicitQuicProxyEndPoint)
            {
                continue;
            }

            if (explicitEndPoint.AltSvc is not { Enabled: true })
            {
                continue;
            }

            if (explicitEndPoint.EnableHttp3 || explicitEndPoint.HasConfiguredAltSvcBacking)
            {
                continue;
            }

            if (explicitEndPoint.Http3AltSvcEndPoint is { } linked && ProxyEndPoints.Contains(linked))
            {
                continue;
            }

            throw new InvalidOperationException(
                "ExplicitProxyEndPoint.AltSvc is enabled, but no HTTP/3 listener backs the advertisement. " +
                "Set EnableHttp3 for same-port HTTP/3, set AltSvc.Port (and optional AltSvc.Host) to the " +
                "backing UDP explicit endpoint, or assign Http3AltSvcEndPoint to an ExplicitQuicProxyEndPoint " +
                "registered on this server.");
        }
    }

    /// <summary>
    ///     UDP-only HTTP/3 listeners. They do not bind TCP.
    /// </summary>
    private static bool IsUdpOnlyQuicEndPoint(ProxyEndPoint endPoint) =>
        endPoint is TransparentQuicProxyEndPoint or ExplicitQuicProxyEndPoint;

    /// <summary>
    ///     TCP listener that should also bind QUIC on the same IP:port.
    ///     Explicit HTTP/3 does not require <see cref="ProxyEndPoint.DecryptSsl" />.
    /// </summary>
    private static bool WantsDualListenHttp3(ProxyEndPoint endPoint) =>
        endPoint is TransparentProxyEndPoint { EnableHttp3: true }
        || endPoint is ExplicitProxyEndPoint { EnableHttp3: true } and not ExplicitQuicProxyEndPoint;

    /// <summary>
    ///     Runs a single <see cref="Start" /> rollback step, reporting rather than propagating a
    ///     failure so one misbehaving teardown step cannot mask the original failure or abandon the
    ///     rest of the rollback.
    /// </summary>
    private void SafeRollback(Action rollbackStep)
    {
        try
        {
            rollbackStep();
        }
        catch (Exception ex)
        {
            OnException(null, ex);
        }
    }

    /// <summary>
    ///     Stop this proxy server instance.
    ///     Endpoints remain registered so <see cref="Start" /> can re-listen on the same ports.
    ///     In-flight sessions are cancelled; pooled upstream connections are cleared. The connection
    ///     factory itself stays usable for a subsequent Start (it is only disposed with the proxy).
    /// </summary>
    /// <summary>
    ///     True while a TCP client handler or an HTTP/3 client connection is still running. TCP uses the
    ///     admission count, which drops when the handler returns. <see cref="ClientConnectionCount" />
    ///     lags by one second when <see cref="TcpTimeWaitSeconds" /> is set, which would add that second to every stop.
    /// </summary>
    /// <remarks>
    ///     Inline pairs are excluded. They hold an admission slot for the life of the connection, including while
    ///     idle between keep-alive requests, so counting them here made a drain wait out its entire timeout on
    ///     connections that owed nothing and then reset them. The inline reactor reports its own in-flight exchanges
    ///     instead, and <see cref="DrainAsync" /> waits on those.
    /// </remarks>
    private bool ClientHandlersRunning
    {
        get
        {
            var inline = InlineAdmittedConnectionCount;
            var sessionSide = AdmittedClientConnectionCount - inline;
            return sessionSide > 0 || Http3ClientConnectionCount > 0;
        }
    }

    /// <summary>
    ///     Stops admitting new TCP clients while in-flight handlers keep running.
    ///     The CLI calls this from the SIGTERM path when there is no pre-stop delay so new
    ///     connections are closed without a response before <see cref="DrainAsync" /> is scheduled.
    /// </summary>
    public void StopAcceptingNewConnections()
    {
        _stopAccepting = true;
        BeginInlineDrain();
    }

    /// <summary>Stops admitting clients, waits for in-flight work, then stops.</summary>
    /// <param name="timeout">How long the in-flight work may take before the server stops anyway.</param>
    public async Task DrainAsync(TimeSpan timeout)
    {
        _stopAccepting = true;

        // The inline shards own their own listening sockets, so they have to be told to close them or they would keep
        // serving new clients for the whole drain — and during a handover they would take connections the successor
        // process is already listening for.
        BeginInlineDrain();

        if (!ProxyRunning)
        {
            return;
        }

        var started = DateTime.UtcNow;
        var deadline = started + timeout;

        // The inline pairs are awaited first and on their own budget. They are the ones a drain can actually satisfy —
        // a response already being relayed has an origin behind it and a deadline of its own — whereas an idle
        // keep-alive connection owes nothing and must not be waited on. Waiting on the connection count instead spent
        // the whole timeout on those idle pairs and then reset them, which is exactly the failure the CLI drain test
        // observes as a broken connection after SIGTERM.
        await BeginInlineDrainAndAwaitQuiescence(deadline - DateTime.UtcNow).ConfigureAwait(false);

        while (ClientHandlersRunning && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
        }

        if (ProxyRunning)
        {
            await StopAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
    }

    public void Stop()
    {
        StopCore(cancelSessions: true, clearPools: true);
    }

    /// <summary>
    ///     Asynchronously stop this proxy server, cancel in-flight sessions, and wait briefly for
    ///     client connection count to drain before clearing the upstream pool.
    /// </summary>
    /// <param name="drainTimeout">
    ///     Maximum time to wait for active client handlers to exit after cancellation.
    ///     Defaults to 5 seconds.
    /// </param>
    public async Task StopAsync(TimeSpan? drainTimeout = null)
    {
        if (!ProxyRunning) throw new InvalidOperationException("Proxy is not running.");

        StopCore(cancelSessions: true, clearPools: false);

        var timeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        var deadline = DateTime.UtcNow + timeout;
        // Http3ClientConnectionCount tracks inbound QUIC clients separately from
        // ClientConnectionCount (TCP-based H1/H2); draining only the former would let this
        // return, and the pools below get cleared, while HTTP/3 streams are still in flight.
        while (ClientHandlersRunning && DateTime.UtcNow < deadline)
            // StopCore already cancelled quicListenerCts; drain polling must not share that token.
            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);

        TcpConnectionFactory.ClearPools();
        await QuicConnectionPool.DrainAsync();
        await Http2OriginConnectionPool.DrainAsync();
    }

    private void StopCore(bool cancelSessions, bool clearPools) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        if (!ProxyRunning) throw new InvalidOperationException("Proxy is not running.");

        if (SystemProxySettingsManager != null)
        {
            var systemProxyEndPoints = ProxyEndPoints.OfType<ExplicitProxyEndPoint>()
                .Where(x => x.IsSystemHttpProxy || x.IsSystemHttpsProxy)
                .ToList();

            if (systemProxyEndPoints.Count > 0)
            {
                SystemProxySettingsManager.RestoreOriginalSettings();
                ResetSystemProxyOverrideBaseline();
                foreach (var endPoint in systemProxyEndPoints)
                {
                    endPoint.IsSystemHttpProxy = false;
                    endPoint.IsSystemHttpsProxy = false;
                }
            }
        }

        // Prevent accept callbacks from scheduling another accept while listeners are stopping.
        ProxyRunning = false;

        if (cancelSessions) CancelActiveSessions();

        // Join the inline H1 shard threads before the endpoints go away so every descriptor it owns is closed
        // while the server is still coherent.
        StopInlineReactor();

        foreach (var endPoint in ProxyEndPoints)
        {
            if (IsUdpOnlyQuicEndPoint(endPoint))
                continue;
            QuitListen(endPoint);
        }

        // Cancel and wait for QUIC accept loops to exit (UDP-only + dual-listen).
        quicListenerCts?.Cancel();
        foreach (var quicEndPoint in ProxyEndPoints.OfType<IQuicInboundEndPoint>())
            QuitListenQuic(quicEndPoint);
        quicListenerCts?.Dispose();
        quicListenerCts = null;
        DisposeTransparentQuic();

        // Keep ProxyEndPoints so Start() can re-bind the same listeners (issue #799).

        CertificateManager?.StopClearIdleCertificates();

        if (clearPools) TcpConnectionFactory.ClearPools();
        if (clearPools) DrainPoolBlocking(QuicConnectionPool.DrainAsync());
        if (clearPools) DrainPoolBlocking(Http2OriginConnectionPool.DrainAsync());

        // Start() may have wired GetCustomUpStreamProxyFunc to GetSystemUpStreamProxy and created
        // systemProxyResolver to back it. Undo both together: leaving the callback in place while
        // disposing its resolver below would make a subsequent Start() see GetCustomUpStreamProxyFunc
        // != null and skip creating a fresh resolver, so the callback would call into a disposed
        // resolver on the first request after restart. Only clear the callback if it is still the
        // delegate we assigned - a caller who has since replaced it with their own must not have that
        // overwritten here.
        if (Equals(GetCustomUpStreamProxyFunc, (Func<SessionEventArgsBase, Task<IExternalProxy?>>)GetSystemUpStreamProxy))
            GetCustomUpStreamProxyFunc = null;

        if (OwnsSystemUpstreamProxyResolver) systemProxyResolver?.Dispose();
        systemProxyResolver = null;

        // The local PAC endpoint advertises a listener that is no longer accepting, so serving it after
        // Stop() would hand clients a script pointing at a closed port.
        pacServer?.Dispose();
        pacServer = null;
    }
    private bool disposed;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    [SuppressMessage("ApiDesign", "RS0016:Add public types and members to the declared API",
        Justification = "Protected Dispose(bool) is required by the standard IDisposable pattern but is not public API.")]
    protected virtual void Dispose(bool disposing)
    {
        if (disposed) return;

        if (disposing)
        {
            // No finalizer: Stop()/certificate/buffer disposal must only run on the explicit
            // Dispose path. Callers that omit Dispose leave OS sockets to safe-handle cleanup.
            StopIfRunning();

            // An instance disposed without ever being started still owns nothing, but an instance whose
            // Start() failed mid-way may hold the PAC listener; releasing it unconditionally is safe.
            pacServer?.Dispose();
            pacServer = null;

            DisposeConnectionResources();
            DisposeOwnedLoggerFactory();

            // Tickets a managed listener issued cannot validate once the proxy that issued them is
            // gone, so the protector's keys are released with it.
            Interlocked.Exchange(ref _serverSessionTickets, null)?.Dispose();
        }

        disposed = true;
    }

    private void StopIfRunning()
    {
        if (!ProxyRunning) return;

        try
        {
            Stop();
        }
        catch
        {
            // ignore
        }
    }

    private void DisposeConnectionResources()
    {
        try
        {
            TcpConnectionFactory.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            DrainPoolBlocking(QuicConnectionPool.DrainAsync());
        }
        catch
        {
            // ignore
        }

        try
        {
            DrainPoolBlocking(Http2OriginConnectionPool.DrainAsync());
        }
        catch
        {
            // ignore
        }

        try
        {
            Interlocked.Exchange(ref mirrorDispatcher, null)?.Dispose();
        }
        catch
        {
            // ignore
        }

        CertificateManager?.Dispose();
        BufferPool?.Dispose();
        _svcbDiscoveryCoordinator?.Dispose();

        // SystemProxyManager is [SupportedOSPlatform("windows")]; the platform analyzer cannot
        // prove that from a null-conditional access alone, so guard explicitly.
        SystemProxySettingsManager?.Dispose();
    }

    private void DisposeOwnedLoggerFactory()
    {
        if (!ownsActiveLoggerFactory) return;

        try
        {
            activeLoggerFactory.Dispose();
        }
        catch
        {
            // A misbehaving sink must never prevent proxy disposal from completing.
        }
    }

    private static bool DecompressionRatioDiffersFromDefault(double configured)
    {
        if (ProxyResourceLimits.Default.MaxDecompressionRatio is not double expected)
            return true;

        return Math.Abs(configured - expected) > 1e-6;
    }
}
