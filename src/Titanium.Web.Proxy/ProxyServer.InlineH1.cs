using System;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy;

/// <summary>
///     Inline H1 reactor wiring: admission, descriptor handoff, and lifetime.
///     <para>
///         The reactor only ever runs for a listener where the session path would do nothing but relay, so the
///         handoff is the same <see cref="HandleClient(Socket, ProxyEndPoint, Task{int})" /> entry the accept loop
///         uses. A handed-off descriptor has had nothing consumed from it.
///     </para>
/// </summary>
public partial class ProxyServer
{
    /// <summary>Inline pairs holding an admission slot, so a drain can exclude them from the handler wait.</summary>
    private int inlineAdmittedConnections;

    private readonly ConcurrentDictionary<ProxyEndPoint, Network.H1InlineReactor> inlineReactors = new();

    /// <summary>
    ///     The Darwin reactors, keyed by the listener each one serves. Kept separate from the Linux map because the two
    ///     own different kernel objects and only one can ever hold an entry on a given host.
    /// </summary>
    private readonly ConcurrentDictionary<ProxyEndPoint, Network.MacH1InlineReactor> macInlineReactors = new();

    /// <summary>
    ///     True when a feature the inline reactor cannot serve is configured, so the listener must keep the session
    ///     path. Checked once when a listener starts, never per request.
    /// </summary>
    internal bool HasInlineBlockingFeature =>
        BeforeRequest != null
        || BeforeResponse != null
        || AfterResponse != null
        || OnRequestBodyWrite != null
        || OnResponseBodyWrite != null
        || Enable100ContinueBehaviour
        || EnableWinAuth
        || GetCustomUpStreamProxyFunc != null
        || CompressionPolicy != null
        || RequestDecompressionPolicy != null
        || ResponseHeaderContributor != null
        || EnableHttpInterception
        || EnableDecryptFailureBypass
        || TracingEnabled
        || RequestIdHeader != null
        || ProxyAuthenticationRequired
        || UpStreamHttpProxy != null
        || UpStreamHttpsProxy != null
        // Per-request header/body deadlines have no timer sweep on the inline shard, and the shard cannot
        // reproduce the session path's cancel-after status handling, so any configured deadline keeps the
        // session path. The inline path enforces only the connect timeout (from ConnectTimeOutSeconds).
        || ClientHeaderTimeoutSeconds > 0
        || ResponseHeaderTimeoutSeconds > 0
        || IdleReadTimeoutSeconds > 0
        || IdleWriteTimeoutSeconds > 0
        || RequestTimeoutSeconds > 0
        // The inline pair owns one dedicated origin and never pools idle origins, so the pool eviction
        // window (ConnectionTimeOutSeconds) has no inline equivalent when configured away from its default.
        || ConnectionTimeOutSeconds != 60;

    /// <summary>
    ///     True when this listener's own configuration puts it outside the inline relay. These conditions live on the
    ///     endpoint rather than the server, and each can change after the listener starts, so <see cref="HasInlineBlockingFeature" />
    ///     is not enough to re-check one connection later.
    /// </summary>
    /// <param name="endPoint">The listener the inline reactor would serve.</param>
    internal bool InlineListenerBlocked(TransparentBaseProxyEndPoint endPoint) =>
        // A re-encrypting listener is admitted only when the origin leg runs on the managed TLS stack so the reactor
        // can detach and reuse its traffic keys, with no per-request authenticate callback.
        (!endPoint.ForwardCleartext && !IsOriginTlsInlineEligible(endPoint))
        // A per-request authenticate callback has no seam here, so a listener carrying one keeps the session path.
        || endPoint.HasBeforeSslAuthenticateHandlers
        || endPoint.HasBeforeHttpAuthenticateHandlers;

    /// <summary>
    ///     True when the negotiated application protocol can be served by the inline HTTP/1 relay: ALPN
    ///     <c>http/1.1</c>, or no ALPN negotiated (cleartext HTTP/1, or a TLS client that omitted the extension).
    ///     Any <c>h2</c> or unknown protocol returns false so the connection keeps the session path untouched.
    /// </summary>
    internal static bool InlineAdmitsProtocol(SslApplicationProtocol negotiated) =>
        negotiated == SslApplicationProtocol.Http11 || negotiated == default;

    /// <summary>
    ///     True when a re-encrypting listener can run an origin-TLS leg inline: the origin handshake runs on the
    ///     managed stack so the reactor can detach and reuse its traffic keys, and no per-request authenticate callback
    ///     is attached. The origin leg pins HTTP/1.1 ALPN for the inline dial, so a server-level HTTP/2 preference does
    ///     not change what this path negotiates. The client leg may be cleartext or TLS.
    /// </summary>
    internal bool IsOriginTlsInlineEligible(TransparentBaseProxyEndPoint endPoint) =>
        !endPoint.ForwardCleartext
        && UseManagedTlsStack
        && !endPoint.HasBeforeSslAuthenticateHandlers
        && !endPoint.HasBeforeHttpAuthenticateHandlers;

    /// <summary>Header-count gate shared with the async relay, so the inline path enforces the same limit.</summary>
    internal bool InlineHeaderCountExceeded(int headerCount)
    {
        var mode = PolicyModes[Options.PolicyFamily.HeaderLimits];
        var limit = ResourceLimits.MaxHeaderCount;
        return mode == Options.PolicyMode.Enforce && (uint)headerCount > (uint)limit;
    }

    internal bool TryAdmitInlineClient(ProxyEndPoint endPoint)
    {
        if (!TryAdmitClientConnection(endPoint))
        {
            return false;
        }

        // Counted separately so a drain can tell an inline pair from a session handler. Admission still goes through the
        // one global counter — the cap must be shared — but the drain wait must not treat an idle keep-alive pair as
        // work that has to finish before the server may stop.
        Interlocked.Increment(ref inlineAdmittedConnections);
        return true;
    }

    internal void ReleaseInlineClient(ProxyEndPoint endPoint)
    {
        Interlocked.Decrement(ref inlineAdmittedConnections);
        ReleaseClientConnection(endPoint);
    }

    /// <summary>
    ///     Inline pairs currently holding an admission slot. Subtracted from the global admission count by
    ///     <c>ClientHandlersRunning</c>, because an inline pair is drained by its own in-flight accounting instead.
    /// </summary>
    internal int InlineAdmittedConnectionCount => Volatile.Read(ref inlineAdmittedConnections);

    /// <summary>
    ///     Gives up the inline side of an admission slot while the session path takes over the connection. The global
    ///     count keeps the slot — the session handler now owns it and releases it when it returns — but the pair is no
    ///     longer an inline one, so a drain must not keep excluding it.
    /// </summary>
    internal static void TransferInlineAdmissionToSessionPath(ProxyServer server) =>
        Interlocked.Decrement(ref server.inlineAdmittedConnections);

    /// <summary>
    ///     Marks an already-admitted accepted socket as owned by the inline side. Used when the accept loop hands a
    ///     raw client descriptor straight to a shard for the server TLS handshake instead of dispatching a session handler.
    /// </summary>
    internal void AdoptInlineAdmission() => Interlocked.Increment(ref inlineAdmittedConnections);

    /// <summary>
    ///     True when a listener's client TLS handshake can run on an inline shard loop: managed stack, fixed
    ///     HTTP/1.1 certificate, no SNI/client-cert/authenticate callback, and an inline relay lane that still applies.
    /// </summary>
    internal bool CanRunShardClientHandshake(TransparentBaseProxyEndPoint endPoint)
    {
        if (!OperatingSystem.IsLinux()
            || !endPoint.DecryptSsl
            || !UseManagedTlsStack
            || EnableHttp2
            || endPoint.Passthrough
            || endPoint.AcceptProxyProtocol
            || endPoint.OriginalDestinationResolver is not null)
        {
            return false;
        }

        if (!endPoint.ForwardCleartext && !IsOriginTlsInlineEligible(endPoint))
        {
            return false;
        }

        if (endPoint.GenericCertificate is null && endPoint.CachedServerAuthOptions is null)
        {
            return false;
        }

        if (endPoint.SniCertificates is { Count: > 0 }
            || endPoint.ClientCertificateMode != ClientCertificateMode.None
            || endPoint.HasBeforeSslAuthenticateHandlers
            || endPoint.HasBeforeHttpAuthenticateHandlers
            || HasInlineBlockingFeature
            || InlineListenerBlocked(endPoint))
        {
            return false;
        }

        return true;
    }

    internal TlsServerHandshake CreateShardClientHandshake(TransparentBaseProxyEndPoint endPoint) =>
        new(ManagedTlsOptions() ?? new TlsStreamOptions(), GetOrBuildShardServerAuthOptions(endPoint));

    private SslServerAuthenticationOptions GetOrBuildShardServerAuthOptions(TransparentBaseProxyEndPoint endPoint)
    {
        var options = endPoint.CachedServerAuthOptions;
        if (options is not null)
        {
            return options;
        }

        var built = new SslServerAuthenticationOptions
        {
            CertificateRevocationCheckMode =
                System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            ApplicationProtocols = SslExtensions.Http11ProtocolAsList,
            AllowRenegotiation = false,
        };
        ApplyListenerTlsPolicy(built);
        CertificateManager.ConfigureServerCertificate(built, endPoint.GenericCertificate!);
        endPoint.CachedServerAuthOptions = built;
        return built;
    }

    /// <summary>
    ///     Offers an accepted socket to the endpoint's shard reactor so the server TLS handshake runs on the shard
    ///     loop. This is the single explicit enqueue from the accept path; it returns false when the session path must
    ///     keep the socket.
    /// </summary>
    internal bool TryEnqueueShardClientHandshake(Socket tcpClient, ProxyEndPoint endPoint)
    {
        if (endPoint is not TransparentBaseProxyEndPoint transparent
            || !CanRunShardClientHandshake(transparent)
            || !inlineReactors.TryGetValue(endPoint, out var reactor))
        {
            return false;
        }

        try
        {
            tcpClient.NoDelay = EffectiveClientNoDelay;
        }
        catch (Exception ex)
        {
            OnException(null, ex);
        }

        var descriptor = (int)tcpClient.Handle;
        if (!reactor.TryOfferClientHandshake(descriptor))
        {
            return false;
        }

        tcpClient.SafeHandle.SetHandleAsInvalid();
        return true;
    }


    /// <summary>
    ///     True once the server has been asked to stop accepting new connections, for an orderly drain or a stop. The
    ///     inline reactor owns its own listening sockets, so it has to consult this itself; without it a drain would
    ///     keep serving brand-new clients while the session path was refusing them.
    /// </summary>
    internal bool IsDrainingNewConnections => !ProxyRunning || _stopAccepting || ShouldOverloadStopAccepting;

    /// <summary>
    ///     Takes ownership of a descriptor the inline reactor declined. The connection is dispatched on the same
    ///     path an accept would use, and nothing was read from the socket, so the session relay sees every byte.
    /// </summary>
    internal void QueueInlineHandOff(ProxyEndPoint endPoint, int descriptor, H1InlineHandoffReason reason)
    {
        // Admission was already taken by the reactor, so hand straight to the client handler. The descriptor keeps
        // O_NONBLOCK: that is the socket's own flag, and .NET's stream waits on readiness rather than on the flag, so
        // forcing it back to blocking here only risks a read that blocks a pool thread inside the session path.
        var socket = new Socket(new SafeSocketHandle((IntPtr)descriptor, ownsHandle: true));
        // Deliberately unsignalled at dispatch: the handler rents its own per-connection cancellation, exactly like the
        // accept path's AcceptedClientWorkItem, so a server stop reaches it through that source rather than this call.
        _ = Task.Run(() => HandleAcceptedClientAsync(socket, endPoint, Task.FromResult(0)), CancellationToken.None);
    }

    /// <summary>Starts the inline reactor for one listener when it is eligible. Returns true when it owns the port.</summary>
    internal bool TryStartInlineReactor(ProxyEndPoint endPoint)
    {
        StopInlineReactorFor(endPoint);

        // Darwin has its own readiness primitive (kqueue) and its own listener shape, so the platform picks the
        // backend here and the shared relay below is the only thing the two have in common.
        if (OperatingSystem.IsMacOS())
        {
            return TryStartMacInlineReactor(endPoint);
        }

        if (!Network.H1InlineEndpoint.IsEligible(this, endPoint, out var host, out var port, out var lane,
                out _))
        {
            return false;
        }

        var endpoint = new Network.H1InlineEndpoint(
            this, (TransparentBaseProxyEndPoint)endPoint, System.Net.IPAddress.Parse(host), port, lane);
        if (endpoint.IsTls)
        {
            // The session path owns the listener and the TLS handshake; the reactor only receives
            // detached connections through its intake queue.
            var handoffReactor = Network.H1InlineReactor.TryStartHandoffOnly(this, endpoint,
                Network.H1InlineReactor.RecommendedShardCount());
            if (handoffReactor is not null)
            {
                StoreReactor(inlineReactors, endPoint, handoffReactor, static reactor => reactor.Stop());
            }

            return false;
        }

        var reactor = Network.H1InlineReactor.TryStart(this, endpoint,
            Network.H1InlineReactor.RecommendedShardCount());
        if (reactor is not null)
        {
            StoreReactor(inlineReactors, endPoint, reactor, static existing => existing.Stop());
        }

        return reactor is not null;
    }

    /// <summary>
    ///     Starts the <c>kqueue</c> reactor for an eligible Darwin listener. It shares the eligibility predicate with the
    ///     Linux path, so a listener macOS relays is one Linux would relay too.
    /// </summary>
    private bool TryStartMacInlineReactor(ProxyEndPoint endPoint)
    {
        if (!Network.H1InlineEndpoint.IsEligible(this, endPoint, out var host, out var port, out var lane,
                out _))
        {
            return false;
        }

        var endpoint = new Network.MacH1InlineEndpoint(
            this, (TransparentBaseProxyEndPoint)endPoint, System.Net.IPAddress.Parse(host), port, lane);
        if (endpoint.EndPoint.DecryptSsl)
        {
            var handoffReactor = Network.MacH1InlineReactor.TryStartHandoffOnly(this, endpoint,
                Network.MacH1InlineReactor.RecommendedShardCount());
            if (handoffReactor is not null)
            {
                StoreReactor(macInlineReactors, endPoint, handoffReactor, static reactor => reactor.Stop());
            }

            return false;
        }

        var reactor = Network.MacH1InlineReactor.TryStart(this, endpoint,
            Network.MacH1InlineReactor.RecommendedShardCount());
        if (reactor is not null)
        {
            StoreReactor(macInlineReactors, endPoint, reactor, static existing => existing.Stop());
        }

        return reactor is not null;
    }

    private static void StoreReactor<TReactor>(ConcurrentDictionary<ProxyEndPoint, TReactor> reactors,
        ProxyEndPoint endPoint, TReactor reactor, Action<TReactor> stop)
    {
        while (true)
        {
            if (reactors.TryAdd(endPoint, reactor))
            {
                return;
            }

            if (reactors.TryRemove(endPoint, out var existing))
            {
                stop(existing);
            }
        }
    }

    internal bool HasInlineReactorFor(ProxyEndPoint endPoint) =>
        inlineReactors.ContainsKey(endPoint) || macInlineReactors.ContainsKey(endPoint);

    internal int InlineReactorCount => inlineReactors.Count + macInlineReactors.Count;

    internal void StopInlineReactorFor(ProxyEndPoint endPoint)
    {
        if (inlineReactors.TryRemove(endPoint, out var reactor))
        {
            reactor.Stop();
        }

        if (macInlineReactors.TryRemove(endPoint, out var macReactor))
        {
            macReactor.Stop();
        }
    }

    /// <summary>
    ///     Closes the inline shards' listening sockets so a draining server takes no new connections on them, while
    ///     the connections already accepted keep running to completion.
    /// </summary>
    internal void BeginInlineDrain()
    {
        foreach (var reactor in inlineReactors.Values)
        {
            reactor.BeginDrain();
        }

        foreach (var macReactor in macInlineReactors.Values)
        {
            macReactor.BeginDrain();
        }
    }

    internal void BeginInlineDrainFor(ProxyEndPoint endPoint)
    {
        if (inlineReactors.TryGetValue(endPoint, out var reactor))
        {
            reactor.BeginDrain();
        }

        if (macInlineReactors.TryGetValue(endPoint, out var macReactor))
        {
            macReactor.BeginDrain();
        }
    }

    /// <summary>
    ///     True while an inline pair still owes a response. An idle keep-alive connection contributes nothing, so this
    ///     is what tells a drain whether there is real work left rather than merely connections left.
    /// </summary>
    internal static bool HasInFlightInlineExchange =>
        Volatile.Read(ref Network.H1InlineCounters.InFlightExchanges) > 0;

    /// <summary>
    ///     Waits for the inline pairs that owe a response to finish, then reports whether they did.
    ///     <para>
    ///         This is the drain's own accounting, and it exists because the connection count alone cannot tell a busy
    ///         pair from an idle keep-alive one. Waiting on the count made every idle client burn the whole timeout and
    ///         then be reset when the shard stopped; waiting on the in-flight count lets a drain finish as soon as the
    ///         responses it promised have been delivered, which is the only thing it is actually protecting.
    ///     </para>
    /// </summary>
    /// <param name="timeout">How long the responses already in flight may take.</param>
    /// <returns><see langword="true" /> when nothing is in flight any more, including when nothing ever was.</returns>
    internal static async Task<bool> BeginInlineDrainAndAwaitQuiescence(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (HasInFlightInlineExchange && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
        }

        return !HasInFlightInlineExchange;
    }

    internal void StopInlineReactor()
    {
        foreach (var key in inlineReactors.Keys)
        {
            if (inlineReactors.TryRemove(key, out var reactor))
            {
                reactor.Stop();
            }
        }

        foreach (var key in macInlineReactors.Keys)
        {
            if (macInlineReactors.TryRemove(key, out var macReactor))
            {
                macReactor.Stop();
            }
        }
    }
}
