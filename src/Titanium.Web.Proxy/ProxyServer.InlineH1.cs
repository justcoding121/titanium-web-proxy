using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly ConcurrentQueue<(H1InlineEndpoint EndPoint, int Descriptor, H1InlineHandoffReason Reason)>
        inlineHandOffs = new();

    private Network.H1InlineReactor? inlineReactor;

    /// <summary>
    ///     The Darwin reactor, when this host started one. Kept separate from the Linux field because the two own
    ///     different kernel objects and only one can ever be non-null on a given host.
    /// </summary>
    private Network.MacH1InlineReactor? macInlineReactor;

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
        || LiteAccessLogSink != null
        || UpStreamHttpProxy != null
        || UpStreamHttpsProxy != null;

    /// <summary>Header-count gate shared with the async relay, so the inline path enforces the same limit.</summary>
    internal bool InlineHeaderCountExceeded(int headerCount)
    {
        var mode = PolicyModes[Options.PolicyFamily.HeaderLimits];
        var limit = ResourceLimits.MaxHeaderCount;
        return mode == Options.PolicyMode.Enforce && (uint)headerCount > (uint)limit;
    }

    internal bool TryAdmitInlineClient(ProxyEndPoint endPoint) => TryAdmitClientConnection(endPoint);

    /// <summary>
    ///     True once the server has been asked to stop accepting new connections, for an orderly drain or a stop. The
    ///     inline reactor owns its own listening sockets, so it has to consult this itself; without it a drain would
    ///     keep serving brand-new clients while the session path was refusing them.
    /// </summary>
    internal bool IsDrainingNewConnections => !ProxyRunning || _stopAccepting || ShouldOverloadStopAccepting;

    internal void ReleaseInlineClient(ProxyEndPoint endPoint) => ReleaseClientConnection(endPoint);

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
        // Darwin has its own readiness primitive (kqueue) and its own listener shape, so the platform picks the
        // backend here and the shared relay below is the only thing the two have in common.
        if (OperatingSystem.IsMacOS())
        {
            return TryStartMacInlineReactor(endPoint);
        }

        if (!Network.H1InlineEndpoint.IsEligible(this, endPoint, out var host, out var port, out var lane))
        {
            return false;
        }

        var endpoint = new Network.H1InlineEndpoint(
            this, (TransparentBaseProxyEndPoint)endPoint, System.Net.IPAddress.Parse(host), port, lane);
        inlineReactor = Network.H1InlineReactor.TryStart(this, endpoint,
            Network.H1InlineReactor.RecommendedShardCount());
        return inlineReactor != null;
    }

    /// <summary>
    ///     Starts the <c>kqueue</c> reactor for an eligible Darwin listener. It shares the eligibility predicate with the
    ///     Linux path, so a listener macOS relays is one Linux would relay too.
    /// </summary>
    private bool TryStartMacInlineReactor(ProxyEndPoint endPoint)
    {
        if (!Network.H1InlineEndpoint.IsEligible(this, endPoint, out var host, out var port, out var lane))
        {
            return false;
        }

        var endpoint = new Network.MacH1InlineEndpoint(
            this, (TransparentBaseProxyEndPoint)endPoint, System.Net.IPAddress.Parse(host), port, lane);
        macInlineReactor = Network.MacH1InlineReactor.TryStart(this, endpoint,
            Network.MacH1InlineReactor.RecommendedShardCount());
        return macInlineReactor != null;
    }

    /// <summary>
    ///     Closes the inline shards' listening sockets so a draining server takes no new connections on them, while
    ///     the connections already accepted keep running to completion.
    /// </summary>
    internal void BeginInlineDrain()
    {
        inlineReactor?.BeginDrain();
        macInlineReactor?.BeginDrain();
    }

    internal void StopInlineReactor()
    {
        var reactor = Interlocked.Exchange(ref inlineReactor, null);
        reactor?.Stop();

        var macReactor = Interlocked.Exchange(ref macInlineReactor, null);
        macReactor?.Stop();
    }
}
