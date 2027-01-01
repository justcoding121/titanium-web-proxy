using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Helpers.WinHttp;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Network.WinAuth;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Pac;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy;

/// <inheritdoc />
/// <summary>
///     This class is the backbone of proxy. One can create as many instances as needed.
///     However care should be taken to avoid using the same listening ports across multiple instances.
/// </summary>
public partial class ProxyServer : IDisposable
{
    /// <summary>
    ///     HTTP &amp; HTTPS scheme shorthands.
    /// </summary>
    internal static readonly string UriSchemeHttp = Uri.UriSchemeHttp;

    internal static readonly string UriSchemeHttps = Uri.UriSchemeHttps;

    internal static readonly ByteString UriSchemeHttp8 = (ByteString)UriSchemeHttp;
    internal static readonly ByteString UriSchemeHttps8 = (ByteString)UriSchemeHttps;

    /// <summary>
    ///     Backing field for exposed public property.
    /// </summary>
    private int clientConnectionCount;

    /// <summary>
    ///     Backing field for <see cref="Http3ClientConnectionCount" />.
    /// </summary>
    private int http3ClientConnectionCount;

    /// <summary>
    ///     Global admission counter for the admission gate, incremented/decremented synchronously at
    ///     <see cref="HandleClient(Socket,ProxyEndPoint,Task{int})" /> entry/exit. Deliberately independent of
    ///     <see cref="clientConnectionCount" />: that counter is decremented from a fire-and-forget task
    ///     behind a hardcoded one-second TIME_WAIT delay in <see cref="TcpClientConnection.Dispose" />,
    ///     so gating admission on it would reject healthy traffic for a full second after every closed
    ///     connection.
    /// </summary>
    private int admittedClientConnectionCount;

    /// <summary>
    ///     Number of client connections rejected by the global admission gate (see
    ///     <see cref="MaxConcurrentClientConnections" />). A single bounded counter, not broken down by
    ///     endpoint, so it stays cardinality-safe regardless of how many endpoints a host application adds.
    /// </summary>
    private long globalAdmissionRejectionCount;

    /// <summary>
    ///     Number of client connections rejected by a per-endpoint admission gate (see
    ///     <see cref="ProxyEndPoint.MaxConcurrentClients" />), aggregated across all endpoints into one
    ///     counter for the same cardinality-safety reason as <see cref="globalAdmissionRejectionCount" />.
    ///     Per-endpoint rejection counts remain available, without adding label cardinality, via
    ///     <see cref="ProxyEndPoint.AdmittedClientCount" /> and <see cref="ProxyEndPoint.MaxConcurrentClients" />
    ///     on each of the caller's own, already-bounded <see cref="ProxyEndPoints" /> instances.
    /// </summary>
    private long endpointAdmissionRejectionCount;

    /// <summary>
    ///     Per-session cancellation tokens for in-flight client handlers. Cancelled on Stop/StopAsync
    ///     so active relays do not outlive the listener (issues #919 / #799 / #809).
    /// </summary>
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> activeSessionCancellations = new();
    private readonly ConcurrentBag<CancellationTokenSource> sessionCtsPool = new();
    private const int SessionCtsPoolCap = 256;
    private int sessionCtsReturnCount;

    internal int SessionCtsReturnCountForTest => Volatile.Read(ref sessionCtsReturnCount);

    private const string SystemProxyNotSupportedMessage =
        "Setting system proxy settings are not supported on this platform. Please manually configure your operating system to use this proxy's port and address.";

    /// <summary>
    ///     Backing field for exposed public property.
    /// </summary>
    private int serverConnectionCount;

    /// <summary>
    ///     Backing field for <see cref="Http3ServerConnectionCount" />.
    /// </summary>
    private int http3ServerConnectionCount;

    /// <summary>
    ///     Resolver for the operating system's upstream proxy configuration. Created by
    ///     <see cref="Start" /> when <see cref="ForwardToUpstreamGateway" /> is on and no
    ///     <see cref="GetCustomUpStreamProxyFunc" /> is set, unless the caller supplied one through
    ///     <see cref="SystemUpstreamProxyResolver" />.
    /// </summary>
    private ISystemUpstreamProxyResolver? systemProxyResolver;

    /// <summary>
    ///     Backing field for <see cref="Logging" />.
    /// </summary>
    private ProxyLoggingOptions loggingOptions = new();

    /// <summary>
    ///     The currently active logger factory, built from <see cref="loggingOptions" />. Owned (and
    ///     disposed) by this instance unless <see cref="ProxyLoggingOptions.LoggerFactory" /> was set, in
    ///     which case it is a live reference to the user-supplied factory and is never disposed here.
    /// </summary>
    private ILoggerFactory activeLoggerFactory = NullLoggerFactory.Instance;

    private bool ownsActiveLoggerFactory;

    /// <summary>
    ///     The shared logger used by every part of this proxy instance (all partial <c>ProxyServer</c>
    ///     handler files, and handed down live to <see cref="CertificateManager" />,
    ///     <see cref="TcpConnectionFactory" />, sessions, etc.). Rebuilt whenever <see cref="Logging" />
    ///     is replaced or <see cref="ApplyLoggingConfiguration" /> is called, so certificate operations
    ///     performed before <see cref="Start" /> are covered from the moment this instance is
    ///     constructed.
    /// </summary>
    private ILogger logger = NullLogger.Instance;


    /// <inheritdoc />
    /// <summary>
    ///     Initializes a new instance of ProxyServer class with provided parameters.
    /// </summary>
    /// <param name="userTrustRootCertificate">
    ///     When true (the default), <see cref="CertificateManager.EnsureRootCertificate()"/> installs the
    ///     MITM root into the current-user Personal and Trusted Root stores. Prefer user-only trust for
    ///     interactive apps; pass false when trust must be fully opt-in.
    /// </param>
    /// <param name="machineTrustRootCertificate">
    ///     When true, also trust in the local-machine stores (needs elevation). Defaults to false —
    ///     machine trust is opt-in for services/admin installs, not for normal desktop use.
    /// </param>
    /// <param name="trustRootCertificateAsAdmin">
    ///     When true, attempt elevated trust via UAC (Windows only). Defaults to false.
    /// </param>
    public ProxyServer(bool userTrustRootCertificate = true, bool machineTrustRootCertificate = false,
        bool trustRootCertificateAsAdmin = false) : this(null, null, userTrustRootCertificate,
        machineTrustRootCertificate, trustRootCertificateAsAdmin)
    {
    }

    /// <summary>
    ///     Initializes a new instance of ProxyServer class with provided parameters.
    /// </summary>
    /// <param name="rootCertificateName">Name of the root certificate.</param>
    /// <param name="rootCertificateIssuerName">Name of the root certificate issuer.</param>
    /// <param name="userTrustRootCertificate">
    ///     When true (the default), <see cref="CertificateManager.EnsureRootCertificate()"/> installs the
    ///     MITM root into the current-user Personal and Trusted Root stores. Prefer user-only trust for
    ///     interactive apps; pass false when trust must be fully opt-in.
    /// </param>
    /// <param name="machineTrustRootCertificate">
    ///     When true, also trust in the local-machine stores (needs elevation). Defaults to false —
    ///     machine trust is opt-in for services/admin installs, not for normal desktop use.
    /// </param>
    /// <param name="trustRootCertificateAsAdmin">
    ///     When true, attempt elevated trust via UAC (Windows only). Defaults to false.
    /// </param>
    public ProxyServer(string? rootCertificateName, string? rootCertificateIssuerName,
        bool userTrustRootCertificate = true, bool machineTrustRootCertificate = false,
        bool trustRootCertificateAsAdmin = false)
    {
        // Build the initial logger before creating CertificateManager/TcpConnectionFactory so that
        // certificate operations performed before Start() (e.g. EnsureRootCertificate) are covered.
        ApplyLoggingConfiguration();

        BufferPool = new DefaultBufferPool();
        ProxyEndPoints = new List<ProxyEndPoint>();
        TcpConnectionFactory = new TcpConnectionFactory(this);
        Http3WarmOrigins = new Http3.Http3WarmOriginRegistry();
        QuicConnectionPool = new Network.Quic.QuicConnectionPool(this);
        Http2OriginConnectionPool = new Http2.Http2OriginConnectionPool(this);
        SystemProxySettingsManager = SystemProxyBackendFactory.Create();

        CertificateManager = new CertificateManager(rootCertificateName, rootCertificateIssuerName,
            userTrustRootCertificate, machineTrustRootCertificate, trustRootCertificateAsAdmin, logger,
            () => ResourceLimits.MaxCertificateCacheEntries,
            () => ResourceLimits.MaxCertificateDiskCacheEntries);
        ApplyManagedStackSuiteSwitch();
        ApplyManagedStackKillSwitch();
    }

    /// <summary>
    ///     An factory that creates tcp connection to server.
    /// </summary>
    internal TcpConnectionFactory TcpConnectionFactory { get; }

    private Routing.MirrorDispatcher? mirrorDispatcher;

    /// <summary>
    ///     Mirror queue for this proxy. Created on first use so a process with no mirror route
    ///     does not start workers. Two proxies do not share a queue.
    /// </summary>
    internal Routing.MirrorDispatcher Mirror
    {
        get
        {
            var existing = Volatile.Read(ref mirrorDispatcher);
            if (existing is not null)
            {
                return existing;
            }

            var created = new Routing.MirrorDispatcher
            {
                ManagedTls = () => UseManagedTlsStack,
                ManagedTlsOptions = ManagedTlsOptions,
            };
            var raced = Interlocked.CompareExchange(ref mirrorDispatcher, created, null);
            if (raced is not null)
            {
                created.Dispose();
                return raced;
            }

            return created;
        }
    }

    /// <summary>
    ///     Pool of outbound QUIC connections to HTTP/3 origin servers.
    ///     Drained on proxy stop and disposed with the proxy.
    /// </summary>
    internal Network.Quic.QuicConnectionPool QuicConnectionPool { get; }

    /// <summary>
    ///     Shared fan-in pool of outbound HTTP/2 origin connections used by the H1→H2 and H3→H2
    ///     bridges. Drained on proxy stop and disposed with the proxy.
    /// </summary>
    internal Http2.Http2OriginConnectionPool Http2OriginConnectionPool { get; }

    /// <summary>
    ///     Origins that currently have an established QUIC connection, maintained by
    ///     <see cref="QuicConnectionPool" />. Used to skip redundant warm-up and to retire idle
    ///     sockets. Auto HTTP/3 routing uses <see cref="Http3OriginCapabilityCache" /> so a new
    ///     CONNECT after Alt-Svc still selects origin HTTP/3.
    /// </summary>
    internal Http3.Http3WarmOriginRegistry Http3WarmOrigins { get; }

    /// <summary>
    ///     Caches, per upstream host:port, whether the real origin negotiates HTTP/2 via TLS ALPN - so that
    ///     repeat CONNECT tunnels to the same host (very common with real browsers) do not each pay for their
    ///     own redundant probe TLS handshake. See <see cref="Http2OriginCapabilityCache" />.
    /// </summary>
    internal Http2OriginCapabilityCache Http2OriginCapabilityCache { get; } =
        new(TimeSpan.FromMinutes(30));

    /// <summary>
    ///     In-flight HTTP/2 capability probes keyed like <see cref="Http2OriginCapabilityCache" />.
    ///     Browsers open many parallel CONNECTs to the same host; without coalescing, each cold tunnel
    ///     blocked browser <c>AuthenticateAsServer</c> on its own origin probe and Chrome aborted with EOF.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task<(bool Supported, bool LearnableFailure,
            DecryptFailureBypassReason? LearnableReason)>>
        pendingHttp2CapabilityProbes = new();

    /// <summary>
    ///     Hosts learned to skip MITM decrypt after origin TLS handshake failures.
    ///     See <see cref="EnableDecryptFailureBypass" />.
    /// </summary>
    internal Network.DecryptBypassCache DecryptFailureBypassCache { get; } = new();

    /// <summary>
    ///     Caches, per upstream host:port, whether the real origin supports HTTP/3 (QUIC), as discovered via
    ///     <c>Alt-Svc</c> response headers or HTTPS/SVCB DNS records. See <see cref="Http3.Http3OriginCapabilityCache" />.
    /// </summary>
    internal Http3.Http3OriginCapabilityCache Http3OriginCapabilityCache { get; } = new();

    /// <summary>
    ///     Removes expired entries from both origin-capability caches and, if they have been created, the
    ///     HTTPS/SVCB resolver's negative-result cache and the discovery coordinator's own miss-suppression
    ///     cache. Called from the connection-pool cleanup loop every few seconds so stale origin records
    ///     do not accumulate indefinitely.
    /// </summary>
    internal void TrimOriginCapabilityCaches()
    {
        Http2OriginCapabilityCache.TrimExpired();
        Http3OriginCapabilityCache.TrimExpired();
        DecryptFailureBypassCache.TrimExpired();

        // Read the backing fields directly (not the HttpsSvcbResolver/SvcbDiscoveryCoordinator
        // properties) so this periodic sweep never itself instantiates either one when SVCB
        // discovery has never actually been used.
        _httpsSvcbResolver?.TrimExpired();
        _svcbDiscoveryCoordinator?.TrimExpired();
    }

    /// <summary>
    ///     Manage system proxy settings.
    /// </summary>
    private ISystemProxyBackend? SystemProxySettingsManager { get; }

    /// <summary>
    ///     Number of times to retry upon network failures when connection pool is enabled.
    /// </summary>
    public int NetworkFailureRetryAttempts { get; set; } = 1;

    /// <summary>
    ///     Is the proxy currently running?
    /// </summary>
    public bool ProxyRunning { get; private set; }

    /// <summary>
    ///     Gets or sets a value indicating whether requests will be chained to upstream gateway.
    ///     Defaults to false.
    ///     <para>
    ///         When <see langword="true" />, <see cref="Start" /> creates a platform resolver (WinINet +
    ///         WinHTTP on Windows, <c>scutil</c> on macOS, GNOME/KDE/environment on Linux) and uses it as
    ///         the upstream-proxy callback unless one is already set. Assign
    ///         <see cref="SystemUpstreamProxyResolver" /> first to supply your own.
    ///     </para>
    /// </summary>
    public bool ForwardToUpstreamGateway { get; set; }

    /// <summary>
    ///     An explicit upstream-proxy resolver, overriding the platform default. Assign before
    ///     <see cref="Start" />; the instance is owned by this proxy and disposed on stop unless
    ///     <see cref="OwnsSystemUpstreamProxyResolver" /> is cleared.
    /// </summary>
    public ISystemUpstreamProxyResolver? SystemUpstreamProxyResolver { get; set; }

    /// <summary>
    ///     Whether this proxy disposes <see cref="SystemUpstreamProxyResolver" /> when it stops. Default
    ///     <see langword="true" />; clear it when the resolver outlives this proxy instance.
    /// </summary>
    public bool OwnsSystemUpstreamProxyResolver { get; set; } = true;

    /// <summary>
    ///     When <see langword="true" />, <see cref="Start" /> also serves the generated proxy
    ///     auto-configuration script at <c>/proxy.pac</c> and <c>/wpad.dat</c> from
    ///     <see cref="PacServerOptions" />. Default <see langword="false" />.
    /// </summary>
    public bool EnablePacServer { get; set; }

    /// <summary>
    ///     Settings for the local PAC endpoint. Used only when <see cref="EnablePacServer" /> is on.
    ///     Assign a configured instance before <see cref="Start" />; <see cref="PacServerOptions.PacUrl" />
    ///     is filled in once the endpoint is bound.
    /// </summary>
    public PacServerOptions PacServerOptions
    {
        get => pacServerOptions ??= new PacServerOptions();
        set => pacServerOptions = value;
    }

    /// <summary>The running local PAC server, or <see langword="null" /> when not enabled.</summary>
    public Pac.LocalPacServer? PacServer => pacServer;

    private PacServerOptions? pacServerOptions;
    private Pac.LocalPacServer? pacServer;

    /// <summary>
    ///     If set, the upstream proxy will be detected by a script that will be loaded from the provided Uri
    /// </summary>
    public Uri? UpstreamProxyConfigurationScript { get; set; }

    /// <summary>
    ///     Enable disable Windows Authentication (NTLM/Kerberos).
    ///     By default SSPI uses the process identity. To authenticate as another user, set
    ///     <see cref="WinAuthCredentialsProvider" /> (issue #461). Defaults to false.
    /// </summary>
    public bool EnableWinAuth { get; set; }

    /// <summary>
    ///     Optional per-session credential provider for server 401 WinAuth (NTLM/Negotiate/Kerberos).
    ///     Return <see langword="null" /> to use the current process identity (legacy behavior).
    ///     Do not put plaintext passwords on <see cref="SessionEventArgs" /> — use this callback instead.
    ///     Windows SSPI only; ignored on non-Windows platforms.
    /// </summary>
    public Func<SessionEventArgs, Task<WinAuthCredentials?>>? WinAuthCredentialsProvider { get; set; }

    /// <summary>
    ///     When <see langword="true" /> (the default), an origin NTLM/Negotiate re-authentication over TLS is
    ///     bound to the origin's TLS endpoint with an RFC 5929 channel binding
    ///     (<c>tls-server-end-point</c>), which is what extended protection (EPA / CBT) requires.
    ///     <para>
    ///         Capturing the binding happens on the origin handshake in
    ///         <c>TcpConnectionFactory</c> and costs a platform handle per HTTPS origin connection, so an
    ///         operator who knows no origin enforces extended protection can turn it off. Leave it on
    ///         otherwise: an origin that enforces extended protection rejects any token without it.
    ///     </para>
    /// </summary>
    public bool EnableWinAuthChannelBinding { get; set; } = true;

    /// <summary>
    ///     Hosts that are known to require connection-bound authentication (NTLM/Negotiate/Kerberos), or
    ///     that reject client tokens which cannot be delegated. For these hosts the proxy offers only
    ///     <c>http/1.1</c> in ALPN, so a connection-bound handshake never has to fail on an HTTP/2 stream
    ///     and then be retried. Matching is case-insensitive on the request host, and a leading
    ///     <c>*.</c> matches any subdomain (<c>*.corp.example</c>).
    ///     <para>Empty by default.</para>
    /// </summary>
    public IReadOnlyCollection<string> WinAuthHosts
    {
        get => winAuthHosts.Hosts;
        set => winAuthHosts.Hosts = value ?? Array.Empty<string>();
    }

    /// <summary>Per-server host allow-list for connection-bound authentication.</summary>
    private readonly Network.WinAuth.WinAuthHostMatcher winAuthHosts = new();

    /// <summary>
    ///     True when <paramref name="host" /> is configured in <see cref="WinAuthHosts" />, so the origin TLS
    ///     handshake for it must offer only <c>http/1.1</c>.
    /// </summary>
    internal bool IsWinAuthHost(string? host) => winAuthHosts.IsMatch(host);

    /// <summary>
    ///     When <see langword="true" /> (the default), an HTTP/2 stream whose origin answers a
    ///     connection-bound <c>401</c>/<c>407</c> challenge (<c>NTLM</c>/<c>Negotiate</c>) is reset with
    ///     <c>RST_STREAM(HTTP_1_1_REQUIRED)</c>, which tells the client to retry over HTTP/1.1. HTTP/2 has
    ///     no way to carry such a handshake, so without the reset the stream would simply fail.
    /// </summary>
    public bool DowngradeHttp2OnConnectionBoundAuth { get; set; } = true;

    /// <summary>
    ///     Which Active Directory delegation the origin hop uses when the client authenticated at the proxy.
    ///     Defaults to <see cref="KerberosDelegationMode.None" /> (origin calls use the proxy's own
    ///     identity), which is the historical behavior.
    /// </summary>
    public KerberosDelegationMode KerberosDelegationMode { get; set; } = KerberosDelegationMode.None;

    /// <summary>
    ///     Provider that produces the origin token under the client's identity for
    ///     <see cref="KerberosDelegationMode" />. When <see langword="null" /> and a delegation mode other
    ///     than <see cref="KerberosDelegationMode.None" /> is selected, the built-in
    ///     <see cref="WindowsKerberosDelegationProvider" /> is used on Windows; on other hosts delegation is
    ///     reported unavailable so a custom provider can be plugged in instead.
    /// </summary>
    public IUpstreamImpersonationProvider? UpstreamImpersonationProvider { get; set; }

    /// <summary>
    ///     Resolves the client user principal name used for
    ///     <see cref="KerberosDelegationMode.ProtocolTransition" /> when the session itself carries no usable
    ///     name (mTLS certificate SAN, Basic user, or identity name). Return <see langword="null" /> when no
    ///     UPN can be determined, which makes the proxy report
    ///     <see cref="AuthDiagnosticKind.DelegationDenied" /> instead of attempting the handshake.
    /// </summary>
    public Func<SessionEventArgsBase, string?>? ClientUpnResolverFunc { get; set; }

    /// <summary>
    ///     Raised when an authentication condition needs operator attention and cannot be resolved by
    ///     retrying: an origin rejected a pass-through token that carried the wrong channel binding, the
    ///     directory refused to delegate the client identity, delegation is unavailable on this host, or an
    ///     HTTP/2 stream had to be downgraded because a connection-bound challenge arrived on it.
    ///     <para>Handlers must not block.</para>
    /// </summary>
    public event EventHandler<AuthDiagnosticEventArgs>? AuthDiagnostic;

    /// <summary>
    ///     Raises <see cref="AuthDiagnostic" />, swallowing (and reporting) a throwing subscriber so a
    ///     diagnostic never fails the session it describes.
    /// </summary>
    internal void RaiseAuthDiagnostic(AuthDiagnosticEventArgs args)
    {
        var handler = AuthDiagnostic;
        if (handler == null) return;

        try
        {
            handler.Invoke(this, args);
        }
        catch (Exception ex)
        {
            ProxyDiagnostics.ReportCaught(logger,
                "A ProxyServer.AuthDiagnostic subscriber threw", ex);
        }
    }

    /// <summary>
    ///     Resolves the delegation provider for this server: the configured one, or the built-in Windows
    ///     provider when a delegation mode is selected.
    /// </summary>
    internal IUpstreamImpersonationProvider? ResolveUpstreamImpersonationProvider()
    {
        if (KerberosDelegationMode == KerberosDelegationMode.None) return null;

        return UpstreamImpersonationProvider ?? BuiltInImpersonationProvider.Value;
    }

    /// <summary>
    ///     Created lazily so a server that never delegates never constructs the platform provider.
    /// </summary>
    private Lazy<IUpstreamImpersonationProvider> BuiltInImpersonationProvider =>
        builtInImpersonationProvider ??= new Lazy<IUpstreamImpersonationProvider>(
            () => CreateBuiltInImpersonationProvider());

    /// <summary>
    ///     Builds the built-in provider with a resolver that reads the server's current
    ///     <see cref="ClientUpnResolverFunc" />, so assigning the callback after the provider was created
    ///     still takes effect. Separated out so the public surface can be exercised without a live directory.
    /// </summary>
    internal IUpstreamImpersonationProvider CreateBuiltInImpersonationProvider() =>
        new Network.WinAuth.WindowsKerberosDelegationProvider(
            session => ClientUpnResolverFunc?.Invoke(session), logger);

    private Lazy<IUpstreamImpersonationProvider>? builtInImpersonationProvider;

    /// <summary>
    ///     Overrides origin 401 Windows-authentication token generation (the process-identity path).
    ///     Intended for internal testing; production uses the process identity through the platform provider.
    /// </summary>
    internal Func<SessionEventArgs, string, string?, InternalDataStore,
        System.Security.Authentication.ExtendedProtection.ChannelBinding?, string?>?
        OriginWinAuthTokenGenerator { get; set; }

    /// <summary>
    ///     Overrides upstream proxy Windows authentication token generation.
    ///     Intended for internal testing; production uses the current process identity through SSPI.
    /// </summary>
    internal Func<IExternalProxy, string, string?, InternalDataStore, string?>?
        UpstreamProxyWinAuthTokenGenerator { get; set; }

    internal string? GenerateUpstreamProxyWinAuthToken(IExternalProxy proxy, string scheme, string? challenge,
        InternalDataStore data, WinAuthCredentials? credentials = null)
    {
        if (UpstreamProxyWinAuthTokenGenerator != null)
            return UpstreamProxyWinAuthTokenGenerator(proxy, scheme, challenge, data);

        // Negotiate/Kerberos require the service principal name of the proxy, not the bare host:
        // "HTTP/proxy.example.com" is an SPN, "proxy.example.com" is not. An explicit TargetSpn
        // wins so an operator can point at a clustered service identity.
        var targetName = string.IsNullOrWhiteSpace(credentials?.TargetSpn)
            ? string.IsNullOrWhiteSpace(proxy.TargetSpn)
                ? "HTTP/" + proxy.HostName
                : proxy.TargetSpn
            : credentials.TargetSpn;

        return challenge == null
            ? WinAuthHandler.GetInitialProxyAuthToken(targetName, scheme, data, credentials)
            : WinAuthHandler.GetFinalProxyAuthToken(targetName, challenge, data);
    }

    /// <summary>
    ///     Enable disable HTTP/2 support.
    ///     Client-facing HTTP/2 is negotiated via TLS ALPN, or as prior-knowledge cleartext h2c on a
    ///     transparent reverse endpoint (<c>DecryptSsl: false</c>). No <c>Upgrade: h2c</c>.
    ///     Origin-facing HTTP/2 uses TLS ALPN <c>h2</c> by default; with
    ///     <see cref="Models.TransparentBaseProxyEndPoint.ForwardCleartext"/> and
    ///     <see cref="Models.UpstreamHttpProtocol.Http2"/>, the origin speaks cleartext HTTP/2
    ///     prior-knowledge (outbound h2c).
    ///     A client/server that does not support HTTP/2 transparently falls back to HTTP/1.1 when policy allows.
    ///     Request/response header and body modification in BeforeRequest/BeforeResponse, chunked trailers,
    ///     interim (1xx) responses, and the synthetic-response APIs (Ok/Respond/Redirect/GenericResponse/
    ///     RespondStreaming) are all supported over HTTP/2, the same as over HTTP/1.x.
    ///     Not supported: HTTP/2 server push (the wire frames are transcoded but there is no public API to
    ///     originate a push) and <c>Upgrade: h2c</c>. Explicit-proxy inbound h2c is not implemented.
    ///     See the protocol support matrix on the wiki for exact, up-to-date HTTP/1.x/HTTP/2 feature coverage.
    /// </summary>
    public bool EnableHttp2 { get; set; } = true;

    /// <summary>
    ///     When <see langword="true" />, the proxy learns hosts whose origin TLS handshake fails under
    ///     MITM (non-ALPN <see cref="System.Security.Authentication.AuthenticationException" />, typically
    ///     bot / TLS-fingerprint rejection) and tunnels subsequent CONNECTs without decrypt.
    ///     Default <see langword="false" /> so library and RPS baselines are unchanged. Inspector enables
    ///     this by default. Success-path cost when on is one dictionary lookup per CONNECT.
    /// </summary>
    public bool EnableDecryptFailureBypass { get; set; }

    /// <summary>
    ///     How long a learned decrypt-bypass entry remains valid. Default 30 minutes.
    /// </summary>
    public TimeSpan DecryptFailureBypassTtl
    {
        get => DecryptFailureBypassCache.Ttl;
        set => DecryptFailureBypassCache.Ttl = value;
    }

    /// <summary>
    ///     Maximum learned hosts retained (approximate LRU eviction). Default 256.
    /// </summary>
    public int DecryptFailureBypassMaxEntries
    {
        get => DecryptFailureBypassCache.MaxEntries;
        set => DecryptFailureBypassCache.MaxEntries = value;
    }

    /// <summary>
    ///     Origin TLS failure strikes required before a host is bypassed on later CONNECTs.
    ///     Same-CONNECT opaque fallback after an awaited H2 probe failure marks bypass immediately.
    ///     Default 2.
    /// </summary>
    public int DecryptFailureBypassThreshold
    {
        get => DecryptFailureBypassCache.StrikeThreshold;
        set => DecryptFailureBypassCache.StrikeThreshold = value;
    }

    /// <summary>
    ///     Learns from clients that keep rejecting the MITM certificate: consecutive aborted client TLS
    ///     handshakes for one host (no successful handshake in between) before the host is bypassed on
    ///     later CONNECTs. Typical cause: certificate pinning, or a client that does not trust the proxy
    ///     root. Only active while <see cref="EnableDecryptFailureBypass" /> is on. 0 disables. Default 5.
    /// </summary>
    public int ClientHandshakeRejectThreshold
    {
        get => ClientHandshakeRejects.Threshold;
        set => ClientHandshakeRejects.Threshold = value;
    }

    /// <summary>
    ///     Window in which <see cref="ClientHandshakeRejectThreshold" /> failures must occur. Default 2 minutes.
    /// </summary>
    public TimeSpan ClientHandshakeRejectWindow
    {
        get => ClientHandshakeRejects.Window;
        set => ClientHandshakeRejects.Window = value;
    }

    internal Network.ClientHandshakeRejectTracker ClientHandshakeRejects { get; } = new();

    /// <summary>
    ///     Called after a client completed the MITM TLS handshake: proves the client trusts the proxy
    ///     certificate, so earlier aborted handshakes for the host no longer count.
    /// </summary>
    internal void RecordClientHandshakeSuccess(string? host)
    {
        if (EnableDecryptFailureBypass)
            ClientHandshakeRejects.RecordSuccess(host);
    }

    /// <summary>
    ///     Called when the client aborted the MITM TLS handshake. When the host has now been rejected
    ///     <see cref="ClientHandshakeRejectThreshold" /> times in a row, activates decrypt bypass so the
    ///     client's retries stop hitting a handshake that can never succeed.
    /// </summary>
    internal bool TryRecordClientHandshakeReject(string? host, Exception error)
    {
        if (!EnableDecryptFailureBypass || string.IsNullOrWhiteSpace(host))
            return false;

        if (!Network.Tcp.DecryptFailureLearning.IsClientHandshakeRejection(error))
            return false;

        if (!ClientHandshakeRejects.RecordFailure(host, DateTime.UtcNow))
            return false;

        // Mark under the cache write gate. MarkBypassed protects its own key from the eviction it
        // performs, so this call cannot drop the entry it just wrote.
        var becameActive = DecryptFailureBypassCache.MarkBypassed(host,
            DecryptFailureBypassReason.CertificateRejected, out _);

        if (becameActive)
        {
            ProxyLog.ClientRejectedCertificateBypassLearned(logger, host, ClientHandshakeRejects.Threshold);
            RaiseDecryptFailureBypassChanged(host);
        }

        return DecryptFailureBypassCache.IsBypassActive(host);
    }

    /// <summary>
    ///     Raised when a host becomes actively bypassed (threshold reached or same-CONNECT mark).
    ///     Handlers must not block; Inspector marshals to the UI thread.
    /// </summary>
    public event EventHandler<DecryptFailureBypassEntry>? DecryptFailureBypassChanged;

    /// <summary>Snapshot of current learned decrypt-bypass entries (may include non-active strikes).</summary>
    public IReadOnlyList<DecryptFailureBypassEntry> GetDecryptFailureBypassEntries() =>
        DecryptFailureBypassCache.Snapshot();

    /// <summary>Clears all learned decrypt-bypass entries.</summary>
    public void ClearDecryptFailureBypass() => DecryptFailureBypassCache.Clear();

    /// <summary>Removes one host from the learned decrypt-bypass cache.</summary>
    public bool RemoveDecryptFailureBypass(string host) => DecryptFailureBypassCache.Remove(host);

    /// <summary>
    ///     Marks <paramref name="host"/> as actively bypassed (same as a forced learn after origin TLS failure).
    ///     Raises <see cref="DecryptFailureBypassChanged"/> when bypass newly becomes active.
    /// </summary>
    public bool ForceDecryptFailureBypass(string host) =>
        TryRecordDecryptFailure(host, error: null, forceBypass: true);

    /// <summary>
    ///     When <see cref="EnableDecryptFailureBypass" /> is on and <paramref name="host" /> is actively
    ///     bypassed, returns <see langword="true" /> (decrypt should be skipped).
    /// </summary>
    public bool ShouldBypassDecryptForLearnedHost(string? host) =>
        EnableDecryptFailureBypass && DecryptFailureBypassCache.ShouldBypass(host);

    /// <summary>
    ///     Records a learnable origin TLS failure when the feature is enabled. Returns whether bypass is active.
    /// </summary>
    internal bool TryRecordDecryptFailure(string? host, Exception? error, bool forceBypass = false) =>
        TryRecordDecryptFailure(host, error, forceBypass, reason: null);

    /// <summary>
    ///     Records a learnable origin TLS failure when the feature is enabled, recording
    ///     <paramref name="reason" /> on the entry (or the classified reason from <paramref name="error" />).
    ///     A local non-certificate alert sent by the managed TLS stack classifies as unlearnable, so a bug in
    ///     the local engine does not silently become a permanent host bypass.
    /// </summary>
    /// <returns>Whether bypass is active after this call.</returns>
    internal bool TryRecordDecryptFailure(string? host, Exception? error, bool forceBypass,
        DecryptFailureBypassReason? reason)
    {
        if (!EnableDecryptFailureBypass || string.IsNullOrWhiteSpace(host))
            return false;

        DecryptFailureBypassReason effectiveReason;
        if (reason is { } explicitReason)
        {
            // Caller already classified the failure (for example a probe result), so a forced
            // learn keeps the specific reason instead of the generic one.
            effectiveReason = explicitReason;
        }
        else if (!forceBypass)
        {
            var classified = Network.Tcp.DecryptFailureLearning.ClassifyOriginTlsFailure(error);
            if (classified is null)
                return false;
            effectiveReason = classified.Value;
        }
        else
        {
            // Forced learn with no reason: classify when an error came along, so a local
            // non-certificate alert still refuses to become a permanent bypass. A bare forced
            // learn (test/tooling) has no error and records Unknown.
            effectiveReason = DecryptFailureBypassReason.Unknown;
            if (error is not null)
            {
                var classified = Network.Tcp.DecryptFailureLearning.ClassifyOriginTlsFailure(error);
                if (classified is null)
                    return false;
                effectiveReason = classified.Value;
            }
        }

        bool isActive;
        bool becameActive;
        if (forceBypass)
        {
            becameActive = DecryptFailureBypassCache.MarkBypassed(host, effectiveReason, out _);
            isActive = true;
        }
        else
        {
            isActive = DecryptFailureBypassCache.RecordFailure(host, effectiveReason, out becameActive);
        }

        if (becameActive)
        {
            ProxyLog.DecryptFailureBypassLearned(logger, host,
                forceBypass
                    ? "forced after a failed MITM handshake"
                    : DescribeReason(effectiveReason));
            RaiseDecryptFailureBypassChanged(host);
        }

        return isActive;
    }

    private static string DescribeReason(DecryptFailureBypassReason reason) => reason switch
    {
        DecryptFailureBypassReason.CertificateRejected => "certificate rejected",
        DecryptFailureBypassReason.Http403Block => "HTTP 403 block",
        DecryptFailureBypassReason.Http429Block => "HTTP 429 block",
        _ => "origin TLS failure"
    };

    /// <summary>
    ///     Records a same-CONNECT forced learn for an HTTP/2 capability probe that failed with a learnable
    ///     origin TLS error, keeping the probe's classified reason on the learned entry.
    /// </summary>
    /// <returns>True when bypass is active for <paramref name="host"/> after this call.</returns>
    internal bool TryRecordLearnedProbeFailure(string? host, Http2NegotiationResult negotiation)
    {
        if (!EnableDecryptFailureBypass || !negotiation.LearnableOriginTlsFailure)
            return false;

        return TryRecordDecryptFailure(host, error: null, forceBypass: true,
            reason: negotiation.LearnableOriginTlsFailureReason);
    }

    /// <summary>
    ///     Learns from MITM HTTPS 403/429 (bot/WAF after TLS succeeds).
    ///     Document navigations activate bypass immediately; other requests use the shared strike threshold.
    ///     Does not convert the current MITM CONNECT — a seamless meta-refresh (documents) or a later
    ///     CONNECT tunnels with the browser fingerprint.
    /// </summary>
    /// <returns>Whether bypass is active after this call.</returns>
    internal bool TryRecordDecryptFailureFromHttpStatus(string? host, int statusCode,
        bool isSynthetic = false, bool forceImmediate = false)
    {
        if (!EnableDecryptFailureBypass || string.IsNullOrWhiteSpace(host) || isSynthetic)
            return false;

        if (statusCode is not (403 or 429))
            return false;

        var reason = statusCode == 403
            ? DecryptFailureBypassReason.Http403Block
            : DecryptFailureBypassReason.Http429Block;

        bool isActive;
        bool becameActive;
        if (forceImmediate)
        {
            becameActive = DecryptFailureBypassCache.MarkBypassed(host, reason, out _);
            isActive = true;
        }
        else
        {
            isActive = DecryptFailureBypassCache.RecordFailure(host, reason, out becameActive);
        }

        if (becameActive)
        {
            ProxyLog.DecryptFailureBypassLearned(logger, host, $"HTTP {statusCode} block");
            RaiseDecryptFailureBypassChanged(host);
        }

        return isActive;
    }

    private void RaiseDecryptFailureBypassChanged(string host)
    {
        var snap = DecryptFailureBypassCache.Snapshot()
            .FirstOrDefault(e => string.Equals(e.Host, Network.DecryptBypassCache.Normalize(host),
                StringComparison.OrdinalIgnoreCase));
        if (snap != null)
            DecryptFailureBypassChanged?.Invoke(this, snap);
    }

    /// <summary>
    ///     When <see langword="true"/>, the proxy enables RFC 8441 WebSocket-over-HTTP/2 and RFC 9220
    ///     WebSocket-over-HTTP/3 (HTTP/1.1, HTTP/2, and HTTP/3 origins for HTTP/3 clients):
    ///     <list type="bullet">
    ///       <item>
    ///         <description>
    ///           Accepts extended CONNECT (<c>:protocol = websocket</c>) from h2 and h3 clients and
    ///           advertises <c>SETTINGS_ENABLE_CONNECT_PROTOCOL=1</c> to them. Per origin: if the
    ///           origin is HTTP/2 or HTTP/3 and advertises CONNECT-protocol support, DATA frames are
    ///           relayed directly; if an h2 client reaches an HTTP/2 origin that does not, the stream
    ///           is reset with <c>REFUSED_STREAM</c>; if an h3 client reaches an HTTP/2 or HTTP/3
    ///           origin that does not, the proxy falls back to an HTTP/1.1 WebSocket upgrade; if the
    ///           origin is HTTP/1.1, the h2→h1 or h3→h1 WebSocket upgrade bridge is used.
    ///         </description>
    ///       </item>
    ///       <item>
    ///         <description>
    ///           On the HTTP/1.1-client-to-h2-origin translation bridge, translates
    ///           <c>Upgrade: websocket</c> into extended CONNECT when the origin advertises the
    ///           setting; otherwise falls back to a dedicated HTTP/1.1 origin connection for that
    ///           WebSocket. When this property is <see langword="false"/>, that bridge still returns
    ///           synthetic <c>501 Not Implemented</c> for WebSocket upgrades (historical default).
    ///         </description>
    ///       </item>
    ///     </list>
    ///     Default: <see langword="false"/> (must opt-in).
    /// </summary>
    public bool EnableRfc8441 { get; set; } = false;

    /// <summary>
    ///     When <see langword="true"/>, explicit listeners accept
    ///     <c>:protocol = connect-tcp</c> and advertise <c>SETTINGS_ENABLE_CONNECT_PROTOCOL</c>
    ///     on those connections only. Reverse and SOCKS listeners stay unchanged unless
    ///     <see cref="ProxyEndPoint.AcceptConnectTcp"/> is set on that listener.
    ///     Default: <see langword="false"/>.
    /// </summary>
    public bool EnableConnectTcp { get; set; } = false;

    /// <summary>
    ///     True when this listener should advertise and accept connect-tcp.
    ///     The process flag applies to explicit listeners only, so a reverse tiny-GET listener
    ///     does not lose compressed-relay topology.
    /// </summary>
    internal bool AdvertisesConnectTcp(ProxyEndPoint endPoint) =>
        endPoint.AcceptConnectTcp || (EnableConnectTcp && endPoint is ExplicitProxyEndPoint);

    /// <summary>
    ///     HTTP/3 SETTINGS_ENABLE_CONNECT_PROTOCOL for this listener. Includes connect-tcp so an
    ///     explicit HTTP/3 client can open <c>:protocol = connect-tcp</c> when that token is accepted.
    /// </summary>
    internal bool AdvertisesHttp3ConnectProtocol(ProxyEndPoint endPoint) =>
        ExtendedConnectProtocols.AdvertisesHttp3ConnectProtocol(EnableRfc8441, endPoint.AcceptConnectUdp)
        || AdvertisesConnectTcp(endPoint);

    /// <summary>Token allow-list for one connection on <paramref name="endPoint"/>.</summary>
    internal ExtendedConnectSupport ConnectSupportFor(ProxyEndPoint endPoint) =>
        new(webSocket: EnableRfc8441, webTransport: AdvertisesWebTransport(endPoint),
            connectTcp: AdvertisesConnectTcp(endPoint), connectUdp: endPoint.AcceptConnectUdp);

    /// <summary>
    ///     When <see langword="true"/>, explicit listeners accept <c>:protocol=webtransport</c>
    ///     on HTTP/1.1 and HTTP/2. Reverse listeners stay off unless
    ///     <see cref="ProxyEndPoint.AcceptWebTransport"/> is set. HTTP/3 stays 501.
    ///     Default: <see langword="false"/>.
    /// </summary>
    public bool EnableWebTransport { get; set; }

    /// <summary>True when this listener accepts capsule WebTransport on HTTP/1.1 and HTTP/2.</summary>
    internal bool AdvertisesWebTransport(ProxyEndPoint endPoint) =>
        endPoint.AcceptWebTransport || (EnableWebTransport && endPoint is ExplicitProxyEndPoint);

    /// <summary>
    ///     Extended CONNECT advertisement for connect-tcp or WebTransport.
    ///     Does not include <see cref="EnableRfc8441"/>; that flag is passed separately.
    /// </summary>
    internal bool AdvertisesExtendedConnect(ProxyEndPoint endPoint) =>
        AdvertisesConnectTcp(endPoint) || AdvertisesWebTransport(endPoint) || endPoint.AcceptConnectUdp;

    /// <summary>
    ///     Enable HTTP/3 (QUIC) support. When <see langword="true" />:
    ///     <list type="bullet">
    ///       <item>
    ///         <description>
    ///           Any <c>TransparentQuicProxyEndPoint</c> or <c>ExplicitQuicProxyEndPoint</c> is started
    ///           as a UDP-only QUIC listener.
    ///         </description>
    ///       </item>
    ///       <item>
    ///         <description>
    ///           Any <c>TransparentProxyEndPoint</c> or <c>ExplicitProxyEndPoint</c> with <c>EnableHttp3</c>
    ///           also listens for HTTP/3 on the same IP:port (TCP + UDP). Transparent listeners require
    ///           decryption and inject <c>Alt-Svc</c> by default. Explicit listeners present the proxy
    ///           identity certificate even when <c>DecryptSsl</c> is false, and inject <c>Alt-Svc</c> only
    ///           when <c>AltSvc.Enabled</c> is true and a UDP listener (same-port HTTP/3 or a backing
    ///           explicit UDP port) is configured.
    ///         </description>
    ///       </item>
    ///       <item>
    ///         <description>
    ///           With <see cref="UpstreamHttpProtocol.Auto" /> (default), a cached Alt-Svc / HTTPS/SVCB
    ///           capability selects outbound HTTP/3 on the next CONNECT or new HTTP/1.1 request.
    ///           Background QUIC warm-up starts when the cache is filled so that handshake is often
    ///           already done. An already-open H2↔H2 MITM session is not upgraded mid-connection.
    ///           Forced <see cref="UpstreamHttpProtocol.Http3" /> fails closed with no TCP fallback.
    ///         </description>
    ///       </item>
    ///     </list>
    ///     Requires the managed QUIC stack (<see cref="UseManagedQuicStack" />) or MsQuic
    ///     (<see cref="System.Net.Quic.QuicListener.IsSupported" />). Setting to <see langword="true" /> with
    ///     no inbound HTTP/3 endpoint is fine when an explicit/SOCKS/transparent TCP endpoint is
    ///     present (origin-side QUIC only). A warning is emitted only when EnableHttp3 is set with
    ///     no client-facing endpoints at all.
    ///     Default: <see langword="false" /> (opt-in).
    ///     <para>
    ///         <b>Experimental:</b> HTTP/3 support has not yet completed the full interop/soak/fuzz gate
    ///         process. Suppress <c>TWP001</c> to opt in; the attribute is removed when the feature
    ///         graduates to stable.
    ///     </para>
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("TWP001")]
    public bool EnableHttp3 { get; set; } = false;

    /// <summary>
    ///     Turns on <see cref="EnableHttp3" /> when the managed QUIC stack is on
    ///     (<see cref="UseManagedQuicStack" />) or MsQuic is available
    ///     (<see cref="System.Net.Quic.QuicListener.IsSupported" />). Hosts (CLI, Inspector, examples)
    ///     should call this instead of setting <see cref="EnableHttp3" /> blindly. Returns
    ///     <see langword="true" /> when HTTP/3 was enabled.
    /// </summary>
    public bool TryEnableHttp3IfSupported()
    {
#pragma warning disable TWP001
        if (!UseManagedQuicStack && !System.Net.Quic.QuicListener.IsSupported)
            return false;

        EnableHttp3 = true;
        return true;
#pragma warning restore TWP001
    }

    /// <summary>
    ///     Enables or disables <see cref="EnableHttp3" />. Enabling requires the managed QUIC stack
    ///     or MsQuic (<see cref="TryEnableHttp3IfSupported" />); disabling is always applied.
    ///     Safe to call while the proxy is running — new origin connections pick up the change.
    ///     Existing sessions keep the protocol they already negotiated.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> when HTTP/3 is enabled after the call.
    /// </returns>
    public bool SetHttp3Enabled(bool enabled)
    {
#pragma warning disable TWP001
        if (!enabled)
        {
            EnableHttp3 = false;
            return false;
        }

        return TryEnableHttp3IfSupported();
#pragma warning restore TWP001
    }

    private bool? _enableHttpsSvcbDnsDiscovery;

    /// <summary>
    ///     When <see langword="true" />, the proxy queues a background HTTPS/SVCB RR (DNS type 65) lookup
    ///     after an Auto-mode capability-cache miss. A positive result (ALPN <c>h3</c> found) warms
    ///     <see cref="Http3.Http3OriginCapabilityCache" /> for subsequent connections; the CONNECT /
    ///     request path itself never awaits DNS. Negative results are cached for 1 minute; transient
    ///     failures use a short backoff.
    ///     <para>
    ///         Defaults to <see langword="true" /> whenever <see cref="EnableHttp3" /> is
    ///         <see langword="true" />. Set explicitly to <see langword="false" /> to disable discovery
    ///         even when HTTP/3 is enabled — for example, when the configured DNS server is untrusted
    ///         or unreachable. First-connection HTTP/3 adoption then comes from <c>Alt-Svc</c>.
    ///     </para>
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("TWP001")]
    public bool EnableHttpsSvcbDnsDiscovery
    {
        // When the caller has not explicitly set this flag, inherit EnableHttp3 so SVCB discovery
        // is automatically active for every proxy that opts into HTTP/3.
        get => _enableHttpsSvcbDnsDiscovery ?? EnableHttp3;
        set => _enableHttpsSvcbDnsDiscovery = value;
    }

    /// <summary>
    ///     When <see langword="true" />, enables RFC 9204 QPACK dynamic table encoding and decoding for
    ///     inbound HTTP/3 connections. Each connection gets its own <see cref="Http3.Qpack.QpackContext" />
    ///     with two independent 4096-byte tables (one inbound, one outbound). Inbound Required Insert
    ///     Count decoding and encoder-stream Set Capacity instructions are capped at that advertised
    ///     4096. Defaults to <see langword="false" /> (static-table-only); existing deployments are
    ///     unaffected.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("TWP001")]
    public bool EnableQpackDynamicTable { get; set; } = false;

    private IPEndPoint? _dnsServerEndPoint;
    private static readonly IPEndPoint UnavailableDnsServerEndPoint = new(IPAddress.None, 0);

    /// <summary>
    ///     DNS server endpoint used by <see cref="Http3.Dns.UdpSvcbDnsResolver" /> for HTTPS/SVCB
    ///     queries. Defaults to the first usable OS-configured plain-UDP DNS server discovered via
    ///     <see cref="System.Net.NetworkInformation.NetworkInterface" />. This is a best-effort
    ///     default and does <b>not</b> honor Windows NRPT, DoH, or VPN split-DNS policy.
    ///     <para>
    ///         When no OS-configured DNS server can be discovered, the property reports
    ///         <c>0.0.0.0:0</c> and proactive SVCB discovery is skipped (never falls back to a public
    ///         third-party resolver). Assign an explicit endpoint to override discovery.
    ///     </para>
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("TWP001")]
    public IPEndPoint DnsServerEndPoint
    {
        get
        {
            if (_dnsServerEndPoint != null) return _dnsServerEndPoint;

            _dnsServerEndPoint = Http3.Dns.OsConfiguredDnsServer.TryGetPrimaryDnsServer()
                                 ?? UnavailableDnsServerEndPoint;
            return _dnsServerEndPoint;
        }
        set => _dnsServerEndPoint = value ?? throw new ArgumentNullException(nameof(value));
    }

    private Http3.Dns.IHttpsSvcbResolver? _httpsSvcbResolver;
    private Http3.Dns.Http3SvcbDiscoveryCoordinator? _svcbDiscoveryCoordinator;

    /// <summary>
    ///     Lifecycle-owned Auto-mode SVCB discovery coordinator. Created lazily so proxies that never
    ///     enable HTTP/3 pay nothing.
    /// </summary>
    internal Http3.Dns.Http3SvcbDiscoveryCoordinator SvcbDiscoveryCoordinator =>
        _svcbDiscoveryCoordinator ??= new Http3.Dns.Http3SvcbDiscoveryCoordinator(this);

    /// <summary>
    ///     <see langword="true" /> when a caller replaced the default UDP resolver (tests / custom DoH).
    /// </summary>
    internal bool HasCustomHttpsSvcbResolver => _httpsSvcbResolver != null;

    /// <summary>
    ///     Resolver used to perform HTTPS/SVCB DNS lookups when <see cref="EnableHttpsSvcbDnsDiscovery" />
    ///     is enabled. Defaults to <see cref="Http3.Dns.UdpSvcbDnsResolver" /> using
    ///     <see cref="DnsServerEndPoint" /> when that endpoint is usable, or to a resolver that always
    ///     reports "no H3 capability found" when it is not — reading this property never throws.
    ///     Replace with a mock in tests.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("TWP001")]
    internal Http3.Dns.IHttpsSvcbResolver HttpsSvcbResolver
    {
        get
        {
            if (_httpsSvcbResolver != null) return _httpsSvcbResolver;

            var endpoint = DnsServerEndPoint;
            if (!Http3.Dns.Http3SvcbDiscoveryCoordinator.IsUsableDnsServer(endpoint))
                // Deliberately not cached: DnsServerEndPoint may still be assigned explicitly after
                // this first (failed) read, at which point a real resolver should be built instead.
                return Http3.Dns.NoOpHttpsSvcbResolver.Instance;

            _httpsSvcbResolver = new Http3.Dns.UdpSvcbDnsResolver(endpoint);
            return _httpsSvcbResolver;
        }
        set => _httpsSvcbResolver = value;
    }

    /// <summary>
    ///     Should we check for certificate revocation during SSL authentication to servers
    ///     Note: If enabled can reduce performance. Defaults to false.
    /// </summary>
    public X509RevocationMode CheckCertificateRevocation { get; set; }

    /// <summary>
    ///     When <see langword="true"/>, origin TLS certificates that fail OS chain validation are
    ///     still accepted (MITM of loopback/self-signed/private CAs). Inspector's
    ///     "Ignore server certificate errors" maps here. Default <see langword="false"/>.
    ///     A subscribed <see cref="ServerCertificateValidationCallback"/> still wins.
    /// </summary>
    public bool IgnoreServerCertificateErrors { get; set; }

    /// <summary>
    ///     Does this proxy uses the HTTP protocol 100 continue behaviour strictly?
    ///     Broken 100 continue implementations on server/client may cause problems if enabled.
    ///     Defaults to false.
    /// </summary>
    public bool Enable100ContinueBehaviour { get; set; }

    /// <summary>
    ///     When <see langword="true" />, the proxy immediately responds with a synthetic
    ///     <c>100 Continue</c> to any client request carrying <c>Expect: 100-continue</c>,
    ///     before forwarding the headers to the origin and without waiting for the origin
    ///     to respond. This breaks the strict handshake (client → proxy 100 → client body
    ///     → origin body) but prevents the deadlock that occurs with strict clients when
    ///     <see cref="Enable100ContinueBehaviour" /> is <see langword="false" /> (the default).
    ///     Has no effect when <see cref="Enable100ContinueBehaviour" /> is <see langword="true" />.
    ///     Default: <see langword="false" />.
    /// </summary>
    public bool CompatibilityMode100Continue { get; set; } = false;

    /// <summary>
    ///     Maximum decoded HTTP/2 header list size in bytes, using RFC 7541 accounting
    ///     (name.Length + value.Length + 32 per field). Requests or responses with a decoded
    ///     header list exceeding this limit will be refused with RST_STREAM(ENHANCE_YOUR_CALM)
    ///     (code 0xb). Set to 0 to disable the limit (not recommended).
    ///     Default: 65,536 (64 KiB). Advertised via SETTINGS_MAX_HEADER_LIST_SIZE.
    /// </summary>
    public int MaxDecodedHeaderListBytes { get; set; } = 64 * 1024;

    /// <summary>
    ///     The shared, immutable resource-bound snapshot (concurrent-stream cap, CONTINUATION
    ///     frame-count/wall-clock bounds, peer-initiated incomplete-stream-reset budget, and the
    ///     other limits described in <see cref="ProxyResourceLimits" />) consulted by the HTTP/2
    ///     relay so a single proxy-owned value governs both what is enforced and what is advertised
    ///     to each peer, rather than admitting purely against whatever the origin advertised.
    ///     Assign a new <see cref="ProxyResourceLimits" /> (constructed via
    ///     <see cref="ProxyResourceLimits.Create" />) to override the <see cref="ProxyResourceLimits.Default" />
    ///     snapshot. There is no artificial upper clamp: high-CPU/RAM hosts may pass larger
    ///     <c>maxCachedConnectionsPerHost</c>, <c>maxConcurrentStreamsPerConnection</c>, etc. as needed.
    ///     The live TCP pool depth knob <see cref="MaxCachedConnections" /> remains independently settable
    ///     and should usually be kept in sync with <see cref="ProxyResourceLimits.MaxCachedConnectionsPerHost" />.
    /// </summary>
    public ProxyResourceLimits ResourceLimits { get; set; } = ProxyResourceLimits.Default;

    /// <summary>
    ///     Maximum bytes the proxy will buffer for a single request or response body when
    ///     whole-body buffering is required (<c>GetRequestBody</c> / <c>GetResponseBody</c>,
    ///     authentication retry, and other paths that materialize the body). Bodies larger than
    ///     this limit are rejected with 413 (upstream request) or connection teardown (upstream
    ///     response). Streaming relays (H1, H2, and H3, including bridges) are not counted against
    ///     this budget: they are bounded by protocol flow control. Set to 0 to disable the limit
    ///     (not recommended). Default: 4,194,304 (4 MiB).
    /// </summary>
    public int MaxBufferedBodyBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    ///     Maximum WebSocket frame payload size in bytes that the proxy will accept during
    ///     frame-level interception (i.e. when <c>BeforeWebSocketFrame</c> has at least one
    ///     subscriber). Frames whose decoded payload exceeds this limit are handled by
    ///     <see cref="Options.PolicyFamily.WebSocketFrameBudget"/>. <see cref="Options.PolicyMode.Enforce"/>
    ///     (the default) closes the connection with Close code 1009 (Message Too Big) before the
    ///     payload is buffered. <see cref="Options.PolicyMode.Observe"/> relays the frame unbuffered
    ///     and raises <c>WebSocketFrameElided</c> instead of invoking <c>BeforeWebSocketFrame</c>.
    ///     Raw-relay sessions (no <c>BeforeWebSocketFrame</c> subscriber) bypass this check
    ///     entirely and pass all frames through unvalidated.
    ///     Default: 16,777,216 (16 MiB).
    /// </summary>
    public int MaxWebSocketFramePayloadBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    ///     Default Via header pseudonym (RFC 9110 §7.6.3). Used by <see cref="ViaHeaderPseudonym"/>
    ///     and by Inspector when Add Via header is enabled.
    /// </summary>
    public const string DefaultViaHeaderPseudonym = "titanium-web-proxy";

    /// <summary>
    ///     Pseudonym used in Via header fields appended to forwarded requests and responses
    ///     (RFC 9110 §7.6.3). Defaults to <see cref="DefaultViaHeaderPseudonym"/>. Set to an empty string
    ///     to disable Via header injection entirely. Loop detection uses this value: a request
    ///     arriving with this pseudonym already present in Via is refused with 508 Loop Detected.
    /// </summary>
    public string ViaHeaderPseudonym { get; set; } = DefaultViaHeaderPseudonym;

    /// <summary>
    ///     Controls which HTTP version is declared to the origin server on the request line, independently of
    ///     the version the client declared to the proxy. Defaults to
    ///     <see cref="Models.OriginHttpVersionPolicy.PreserveClientVersion" />, which matches the proxy's
    ///     historical pass-through behavior exactly. Set to
    ///     <see cref="Models.OriginHttpVersionPolicy.NormalizeToHttp11" /> to let HTTP/1.0 clients share pooled,
    ///     persistent origin connections the same way HTTP/1.1 clients already do. This only changes the wire
    ///     version written to the origin request line - it never changes the client-facing
    ///     <c>Request.HttpVersion</c> that event handlers observe, nor the version/persistence used
    ///     to write the response back to the client.
    /// </summary>
    public OriginHttpVersionPolicy OriginHttpVersionPolicy { get; set; } = OriginHttpVersionPolicy.PreserveClientVersion;

    /// <summary>
    ///     Should we enable the server connection pool. Defaults to true.
    ///     When connection pooling is enabled, instead of creating a new TCP connection to the server for each client TCP
    ///     connection, we check if an idle server connection is available in our cached pool. If a compatible connection
    ///     (same destination, scheme, upstream proxy, credentials and negotiated protocol) created from an earlier request
    ///     is available, we reuse it. Only connections that are safe to reuse under the HTTP protocol are pooled:
    ///     the response body must be fully received and the connection must be persistent (HTTP/1.1 keep-alive, or an
    ///     HTTP/1.0 connection that explicitly opted in via "Connection: keep-alive"). Connections whose response asked to
    ///     close, that failed, or that carry connection-oriented authentication state (WinAuth NTLM/Negotiate) or a
    ///     per-session client certificate are never returned to the shared pool.
    ///     The ConnectionTimeOutSeconds parameter determines the eviction time for inactive server connections.
    ///     This reduces TCP (and TLS) connection establishment cost, both in wall clock time and CPU cycles.
    ///     Set to false to force a fresh server connection for every client connection.
    /// </summary>
    public bool EnableConnectionPool { get; set; } = true;

    /// <summary>
    ///     Should we enable tcp server connection prefetching?
    ///     When enabled, as soon as we receive a client connection we concurrently initiate
    ///     corresponding server connection process using CONNECT hostname or SNI hostname on a separate task so that after
    ///     parsing client request
    ///     we will have the server connection immediately ready or in the process of getting ready.
    ///     If a server connection is available in cache then this prefetch task will immediately return with the available
    ///     connection from cache.
    ///     Defaults to true.
    /// </summary>
    public bool EnableTcpServerConnectionPrefetch { get; set; } = true;

    /// <summary>
    ///     When true (default), after one IPv6 connect failure with
    ///     <see cref="System.Net.Sockets.SocketError.NetworkUnreachable" /> (or equivalent), temporarily
    ///     omit IPv6 addresses from the Happy Eyeballs race for 30 seconds. Reduces first-chance
    ///     <see cref="System.Net.Sockets.SocketException" /> noise on dual-stack hosts with a broken IPv6
    ///     path. Disable if operators require strict IPv6 preference even when the path is unreachable.
    /// </summary>
    public bool EnableIpv6UnreachableSoftSkip { get; set; } = true;

    /// <summary>
    ///     Gets or sets a Boolean value that specifies whether server and client stream Sockets are using the Nagle algorithm.
    ///     Defaults to true, no nagle algorithm is used.
    /// </summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>
    ///     Overrides <see cref="NoDelay" /> for sockets accepted from clients (the client-facing role).
    ///     <see langword="null" /> (the default) uses <see cref="NoDelay" />. Set to <see langword="false" /> to let
    ///     the kernel coalesce back-to-back small writes toward a client; set to <see langword="true" /> to keep
    ///     a latency-sensitive client leg unbuffered when <see cref="NoDelay" /> is false.
    /// </summary>
    public bool? ClientNoDelay { get; set; }

    /// <summary>
    ///     Overrides <see cref="NoDelay" /> for sockets this proxy opens to origins or upstream proxies (the
    ///     origin-facing role). <see langword="null" /> (the default) uses <see cref="NoDelay" />.
    /// </summary>
    public bool? OriginNoDelay { get; set; }

    internal bool EffectiveClientNoDelay => ClientNoDelay ?? NoDelay;

    internal bool EffectiveOriginNoDelay => OriginNoDelay ?? NoDelay;

    /// <summary>
    ///     Seconds client/server connection are to be kept alive when waiting for read/write to complete.
    ///     This will also determine the pool eviction time when connection pool is enabled.
    ///     Default value is 60 seconds.
    /// </summary>
    public int ConnectionTimeOutSeconds { get; set; } = 60;

    /// <summary>
    ///     Seconds a server connection may wait to be established. Each phase after the TCP socket is
    ///     connected gets its own budget of this many seconds: an origin TLS handshake (managed or
    ///     platform stack), a TLS handshake with an HTTPS upstream proxy, and an upstream proxy's
    ///     <c>CONNECT</c> answer. Time spent in a user certificate validation or client certificate
    ///     selection callback does not count against the handshake budget. On expiry the socket is
    ///     closed and the connection fails like a TCP connect timeout. Zero or negative disables the
    ///     connect timeout.
    ///     Default value is 20 seconds.
    /// </summary>
    public int ConnectTimeOutSeconds { get; set; } = 20;

    /// <summary>
    ///     Seconds to wait for a client to finish sending the request line and headers, from the moment
    ///     this proxy starts reading a new request on the connection. Enforced with a linked
    ///     <see cref="System.Threading.CancellationTokenSource" /> around the request-line and header
    ///     read, not <c>Socket.ReceiveTimeout</c>: that property only bounds a single blocking
    ///     <c>Receive</c> call, not the asynchronous reads this proxy actually issues, so without this
    ///     deadline a client that opens a connection and trickles bytes arbitrarily slowly (or stops
    ///     sending entirely) after the first byte ties up a read loop indefinitely.
    ///     Default is 0 (disabled), matching every other deadline in this class - no per-session
    ///     override exists because there is no <see cref="EventArguments.SessionEventArgs" /> for this
    ///     request yet at the point this deadline applies.
    /// </summary>
    public int ClientHeaderTimeoutSeconds { get; set; }

    /// <summary>
    ///     Seconds to wait for the origin to send the response status line and headers after the
    ///     request has been sent. Enforced with a linked <see cref="System.Threading.CancellationTokenSource" />
    ///     (not Socket receive timeout alone). When the deadline elapses a
    ///     <see cref="Exceptions.ProxyTimeoutException" /> with
    ///     <see cref="Exceptions.ProxyTimeoutKind.ResponseHeader" /> is raised (and may be converted to
    ///     HTTP 504 before any response bytes have been committed to the client).
    ///     Default is 0 (disabled). WebSocket upgrades, Server-Sent Events, raw tunnels, and sessions
    ///     that already wrote a response status to the client are exempt; those waits use
    ///     <see cref="IdleReadTimeoutSeconds" /> when configured.
    ///     Per-session override: <see cref="EventArguments.SessionEventArgs.ResponseHeaderTimeout" />.
    /// </summary>
    public int ResponseHeaderTimeoutSeconds { get; set; }

    /// <summary>
    ///     Seconds of idle time allowed while reading from the origin (stalled header/body waits).
    ///     Applied via <c>CancelAfter</c> on the active read operation. Default is 0 (disabled).
    ///     Per-session override: <see cref="EventArguments.SessionEventArgs.IdleReadTimeout" />.
    /// </summary>
    public int IdleReadTimeoutSeconds { get; set; }

    /// <summary>
    ///     Seconds of idle time allowed while writing to the origin (stalled header/body waits).
    ///     Applied via <c>CancelAfter</c> on the active write operation. Default is 0 (disabled).
    ///     Per-session override: <see cref="EventArguments.SessionEventArgs.IdleWriteTimeout" />.
    /// </summary>
    public int IdleWriteTimeoutSeconds { get; set; }

    /// <summary>
    ///     Total seconds allowed for a single request/response exchange after
    ///     <see cref="BeforeRequest" /> returns (connect, send, wait for headers, and body copy).
    ///     Default is 0 (disabled). Per-session override:
    ///     <see cref="EventArguments.SessionEventArgs.RequestTimeout" />.
    /// </summary>
    public int RequestTimeoutSeconds { get; set; }

    /// <summary>
    ///     Maximum number of concurrent connections per remote host in cache.
    ///     Only meaningful when <see cref="EnableConnectionPool" /> is <see langword="true" />; to
    ///     disable pooling, set <see cref="EnableConnectionPool" /> to <see langword="false" /> rather
    ///     than setting this to 0 - the pool eviction loop treats a value below 1 as "evict without
    ///     limit while holding the pool-wide lock", which spins indefinitely once the cache for that
    ///     host is empty and would stall every other connection acquire/release in the process.
    ///     Rejected outright at assignment so that state cannot be reached.
    ///     Default value is 128.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than 1.</exception>
    public int MaxCachedConnections
    {
        get => maxCachedConnections;
        set
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    "MaxCachedConnections must be at least 1. To disable connection pooling, set " +
                    nameof(EnableConnectionPool) + " to false instead.");

            maxCachedConnections = value;
        }
    }

    private int maxCachedConnections = 128;

    /// <summary>
    ///     Caps concurrent <em>new</em> HTTPS origin TCP/TLS opens on the H2→H1 bridge only
    ///     (MITM / re-encrypt). Pool hits (warm keep-alive) are uncapped. Cleartext H1 origins
    ///     are not gated. Default is <c>Clamp(ProcessorCount, 4, 32)</c>. Set before the first
    ///     H2→H1 HTTPS origin open (typically before <see cref="Start" />); changing the value
    ///     after the create gate has been used has no effect on the live semaphore.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is less than 1.</exception>
    public int MaxConcurrentHttp11HttpsOriginCreates
    {
        get => maxConcurrentHttp11HttpsOriginCreates;
        set
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    "MaxConcurrentHttp11HttpsOriginCreates must be at least 1.");

            maxConcurrentHttp11HttpsOriginCreates = value;
        }
    }

    private int maxConcurrentHttp11HttpsOriginCreates = Math.Clamp(Environment.ProcessorCount, 4, 32);

    private SemaphoreSlim? http2ToHttp11HttpsOriginCreateGate;
    private readonly System.Threading.Lock http2ToHttp11HttpsOriginCreateGateLock = new();

    /// <summary>
    ///     Instance create SoftCap for H2→H1 HTTPS origin opens. Sized from
    ///     <see cref="MaxConcurrentHttp11HttpsOriginCreates" /> on first use.
    /// </summary>
    internal SemaphoreSlim Http2ToHttp11HttpsOriginCreateGate
    {
        get
        {
            var existing = http2ToHttp11HttpsOriginCreateGate;
            if (existing != null)
                return existing;

            lock (http2ToHttp11HttpsOriginCreateGateLock)
            {
                return http2ToHttp11HttpsOriginCreateGate ??= new SemaphoreSlim(
                    maxConcurrentHttp11HttpsOriginCreates, maxConcurrentHttp11HttpsOriginCreates);
            }
        }
    }

    /// <summary>
    ///     SO_LINGER timeout in seconds applied to client and upstream sockets via
    ///     <see cref="LingerOption" /> (enabled with this timeout).
    ///     This is <b>not</b> the kernel TCP TIME_WAIT duration — TIME_WAIT is controlled by the OS.
    ///     A positive value means <c>Close</c> may block up to that many seconds flushing send buffers;
    ///     use 0 for an abortive close (RST). Default is 0 so high-churn proxies avoid TIME_WAIT
    ///     accumulation; the 1-second connection disposal delay already prefers peer-first close.
    /// </summary>
    public int TcpTimeWaitSeconds { get; set; } = 0;

    /// <summary>
    ///     Enable TCP KeepAlive on client and server sockets so NAT/firewall mappings for
    ///     long-lived CONNECT tunnels are refreshed. Default: true.
    /// </summary>
    public bool EnableTcpKeepAlive { get; set; } = true;

    /// <summary>
    ///     TCP listener accept backlog. Default: 1024 for burst connection handling.
    /// </summary>
    public int ListenerBackLog { get; set; } = 1024;

    /// <summary>
    ///     When true (default), SO_REUSEADDR is requested on outbound sockets, and on non-Windows
    ///     listeners, where <see cref="Helpers.RunTime.IsSocketReuseAvailable" /> reports support.
    ///     Windows listeners omit it so a second process cannot bind the same port.
    /// </summary>
    public bool ReuseSocket { get; set; } = true;

    /// <summary>
    ///     Total number of active TCP client connections.
    ///     Does not include inbound HTTP/3 (QUIC) clients; see <see cref="Http3ClientConnectionCount" />.
    /// </summary>
    public int ClientConnectionCount => clientConnectionCount;

    /// <summary>
    ///     Total number of active server connections (TCP plus upstream QUIC).
    ///     For HTTP/3-only upstreams see <see cref="Http3ServerConnectionCount" />.
    /// </summary>
    public int ServerConnectionCount => serverConnectionCount;

    /// <summary>
    ///     Total number of active inbound HTTP/3 (QUIC) client connections.
    /// </summary>
    public int Http3ClientConnectionCount => http3ClientConnectionCount;

    /// <summary>
    ///     Total number of active upstream HTTP/3 (QUIC) server connections.
    ///     These are also included in <see cref="ServerConnectionCount" />.
    /// </summary>
    public int Http3ServerConnectionCount => http3ServerConnectionCount;

    /// <summary>
    ///     Maximum number of client connections admitted across all TCP-based endpoints at once.
    ///     <see langword="null" /> (the default) disables the global admission gate, preserving today's
    ///     unbounded behavior. When set, a connection beyond this limit is rejected and disposed
    ///     immediately after accept, before a handler task is even started.
    ///     <para>
    ///         Enforced independently of <see cref="ClientConnectionCount" />: see
    ///         <see cref="admittedClientConnectionCount" /> for why. See also
    ///         <see cref="ProxyEndPoint.MaxConcurrentClients" /> for a per-endpoint cap layered on top of
    ///         this global one.
    ///     </para>
    /// </summary>
    public int? MaxConcurrentClientConnections { get; set; }

    /// <summary>
    ///     Number of client connections currently admitted (accepted and past the admission gate, not
    ///     yet finished being handled), across all TCP-based endpoints. Unlike
    ///     <see cref="ClientConnectionCount" />, this drops to zero as soon as the handler returns,
    ///     without the trailing TIME_WAIT delay.
    /// </summary>
    public int AdmittedClientConnectionCount => Volatile.Read(ref admittedClientConnectionCount);

    /// <summary>
    ///     Total number of client connections rejected by <see cref="MaxConcurrentClientConnections" />
    ///     since this instance was created.
    /// </summary>
    public long GlobalAdmissionRejectionCount => Interlocked.Read(ref globalAdmissionRejectionCount);

    /// <summary>
    ///     Total number of client connections rejected by any endpoint's
    ///     <see cref="ProxyEndPoint.MaxConcurrentClients" /> since this instance was created.
    /// </summary>
    public long EndpointAdmissionRejectionCount => Interlocked.Read(ref endpointAdmissionRejectionCount);

    /// <summary>
    ///     Realm used during Proxy Basic Authentication.
    /// </summary>
    public string ProxyAuthenticationRealm { get; set; } = "TitaniumProxy";

    /// <summary>
    ///     List of supported Ssl versions.
    ///     <para>
    ///         Defaults to TLS 1.2/1.3 only as of 5.0 - a breaking change from 4.x, which also enabled
    ///         SSL 3.0/TLS 1.0/1.1. Those legacy, broken-by-design protocols require an explicit opt-in
    ///         by assigning this property directly (e.g. <c>SslProtocols.Tls | SslProtocols.Tls11 |
    ///         SslProtocols.Tls12 | SslProtocols.Tls13</c>) if a legacy client/server genuinely requires
    ///         them.
    ///     </para>
    /// </summary>
    public SslProtocols SupportedSslProtocols { get; set; } = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>
    ///     Ssl versions offered on <b>outbound</b> HTTPS connections to origins (and upstream proxies).
    ///     <para>
    ///         Default <see cref="SslProtocols.None"/> means “use <see cref="SupportedSslProtocols"/>”
    ///         (typically TLS 1.2 and 1.3). Set an explicit mask to restrict or expand outbound-only
    ///         independently of inbound client TLS.
    ///     </para>
    ///     <para>
    ///         Older docs described <see cref="SslProtocols.None"/> as “same as the proxy client.”
    ///         That coupling is incorrect across protocol translations (e.g. inbound QUIC is always
    ///         TLS 1.3 while outbound TCP SslStream on macOS SecureTransport cannot offer TLS 1.3).
    ///     </para>
    /// </summary>
    public SslProtocols SupportedServerSslProtocols { get; set; } = SslProtocols.None;

    /// <summary>
    ///     Outbound destination policy hook: when <see langword="true" />, every resolved destination
    ///     IP address is checked against loopback, private (RFC 1918/4193), link-local (which subsumes
    ///     the 169.254.169.254 cloud metadata endpoint), and other non-globally-routable ranges before
    ///     connecting, and the connection attempt is rejected with an
    ///     <see cref="Exceptions.OutboundDestinationBlockedException" /> if it matches.
    ///     <para>
    ///         Off by default: blocking private destinations would break this library's most common
    ///         configurations, including upstream-proxy chaining to <c>localhost</c> and interception of
    ///         local development servers. Only enable this when the proxy accepts requests from
    ///         untrusted clients (an SSRF-relevant deployment), where those same destinations become an
    ///         attacker-reachable pivot into the host's private network instead of an operator's own
    ///         intentional configuration.
    ///     </para>
    ///     <para>
    ///         An explicitly configured upstream proxy address (<see cref="UpStreamHttpProxy" />,
    ///         <see cref="UpStreamHttpsProxy" />, or a per-session external proxy) is always exempt -
    ///         that address is operator intent, not attacker-controlled. Checked against the resolved
    ///         address actually used to connect (no re-resolution afterward, which would make the check
    ///         a TOCTOU no-op against DNS rebinding). Not currently enforced for a SOCKS upstream with
    ///         <c>ProxyDnsRequests</c> enabled, since the proxy never resolves the origin itself in that
    ///         mode and has no address of its own to validate.
    ///     </para>
    /// </summary>
    public bool BlockPrivateNetworkDestinations { get; set; }

    /// <summary>
    ///     Outbound destination policy hook: when <see langword="true" />, every resolved destination
    ///     IP address is checked for loopback (<c>127.0.0.0/8</c>, <c>::1</c>, including IPv4-mapped
    ///     forms such as <c>::ffff:127.0.0.1</c>) before connecting, and the connection attempt is
    ///     rejected with an <see cref="Exceptions.OutboundDestinationBlockedException" /> if it matches.
    ///     Private (RFC 1918), link-local, and cloud metadata addresses (including
    ///     <c>169.254.169.254</c>) remain reachable under this flag alone.
    ///     <para>
    ///         Off by default. Use when the proxy must allow intranet destinations (for example
    ///         <c>10.*</c>) but must still stop clients from pivoting to the proxy host's own loopback.
    ///         <see cref="BlockPrivateNetworkDestinations" /> already covers loopback as part of its
    ///         broader set; when that flag is enabled, this property is not consulted for the reject.
    ///         Assigning <see cref="Profile" /> does not read or clear this property.
    ///     </para>
    ///     <para>
    ///         Enforced on TCP outbound connects only (the same call sites as
    ///         <see cref="BlockPrivateNetworkDestinations" />). Origin HTTP/3 (QUIC) dials a hostname
    ///         and is not covered. An explicitly configured upstream proxy address is always exempt.
    ///         Not currently enforced for a SOCKS upstream with <c>ProxyDnsRequests</c> enabled.
    ///     </para>
    /// </summary>
    public bool BlockLoopbackDestinations { get; set; }

    /// <summary>
    ///     Which resource-bound <see cref="PolicyFamily" /> is enforced, observed, or disabled, per
    ///     the plan's rollout section. Read live by each family's enforcement call site - not baked
    ///     into a per-request snapshot at connection accept time - so assigning a new value here (a
    ///     whole-object replacement, never a mutation of the previous instance) takes effect for the
    ///     next check any in-flight or new request makes, without restarting the proxy. This is the
    ///     "runtime switch to drop to Observe without redeploying" the plan requires; see
    ///     <see cref="ProxyPolicyModes.WithAllObservedExceptDisabled" /> for the one-call way to do that.
    ///     <para>
    ///         Defaults to <see cref="ProxyProfile.Balanced" />'s modes (resource families enforced,
    ///         <see cref="PolicyFamily.Http2RelayValidation" /> disabled so compressed H2 relay stays
    ///         the verbatim-HPACK fast path). <see cref="ProxyPolicyModes.AllEnforce" /> additionally
    ///         enforces relay validation and is what <see cref="ProxyProfile.PublicFacing" /> applies.
    ///         Assigning <see cref="Profile" /> also replaces this value with that profile's bundle;
    ///         assign <see cref="PolicyModes" /> afterward to deviate from the selected profile's modes
    ///         without changing anything else the profile set.
    ///     </para>
    /// </summary>
    public ProxyPolicyModes PolicyModes
    {
        get => policyModes;
        set => policyModes = value ?? throw new ArgumentNullException(nameof(value));
    }

    private ProxyPolicyModes policyModes = ProxyProfileSettings.Balanced.PolicyModes;

    /// <summary>
    ///     The last profile applied via this property's setter, defaulting to
    ///     <see cref="ProxyProfile.Balanced" /> - the profile every field on this instance already
    ///     starts at, so a fresh <c>new ProxyServer()</c> reports <see cref="ProxyProfile.Balanced" />
    ///     without needing its setter to run once at construction time.
    ///     <para>
    ///         Assigning this property applies its entire <see cref="ProxyProfileSettings" /> bundle -
    ///         <see cref="ResourceLimits" />, <see cref="PolicyModes" />, <see cref="SupportedSslProtocols" />,
    ///         <see cref="BlockPrivateNetworkDestinations" />, <see cref="MaxConcurrentClientConnections" />
    ///         and the deadline-seconds properties - as a single atomic assignment, so a reader can
    ///         never observe a half-applied profile. Assigning any of those properties individually
    ///         afterward overrides just that one, without reverting the rest of the profile's bundle.
    ///     </para>
    ///     <para>
    ///         Logged once per <see cref="Start" /> call, by name only - never with hosts, URLs or
    ///         secrets, per the plan's rollout section.
    ///     </para>
    /// </summary>
    public ProxyProfile Profile
    {
        get => profile;
        set
        {
            var settings = ProxyProfileSettings.For(value);
            ResourceLimits = settings.ResourceLimits;
            policyModes = settings.PolicyModes;
            SupportedSslProtocols = settings.SupportedSslProtocols;
            BlockPrivateNetworkDestinations = settings.BlockPrivateNetworkDestinations;
            MaxConcurrentClientConnections = settings.MaxConcurrentClientConnections;
            ClientHeaderTimeoutSeconds = settings.ClientHeaderTimeoutSeconds;
            ResponseHeaderTimeoutSeconds = settings.ResponseHeaderTimeoutSeconds;
            IdleReadTimeoutSeconds = settings.IdleReadTimeoutSeconds;
            IdleWriteTimeoutSeconds = settings.IdleWriteTimeoutSeconds;
            RequestTimeoutSeconds = settings.RequestTimeoutSeconds;
            profile = value;
        }
    }

    private ProxyProfile profile = ProxyProfile.Balanced;

    /// <summary>
    ///     The buffer pool used throughout this proxy instance.
    ///     Set custom implementations by implementing this interface.
    ///     By default this uses DefaultBufferPool implementation available in StreamExtended library package.
    ///     Buffer size should be at least 10 bytes.
    /// </summary>
    public IBufferPool BufferPool { get; set; }

    /// <summary>
    ///     Manages certificates used by this proxy.
    /// </summary>
    public CertificateManager CertificateManager { get; }

    /// <summary>
    ///     External proxy used for Http requests.
    /// </summary>
    public IExternalProxy? UpStreamHttpProxy { get; set; }

    /// <summary>
    ///     External proxy used for Https requests.
    /// </summary>
    public IExternalProxy? UpStreamHttpsProxy { get; set; }

    /// <summary>
    ///     Local adapter/NIC endpoint where proxy makes request via.
    ///     Defaults via any IP addresses of this machine.
    ///     When the resolved destination address family does not match this endpoint, it is
    ///     ignored so dual-stack destinations can still connect (see
    ///     <see cref="UpStreamEndPointIPv4" /> / <see cref="UpStreamEndPointIPv6" />).
    /// </summary>
    public IPEndPoint? UpStreamEndPoint { get; set; }

    /// <summary>
    ///     Local bind endpoint used when the resolved upstream destination is IPv4.
    ///     Takes precedence over <see cref="UpStreamEndPoint" /> for IPv4 destinations.
    /// </summary>
    public IPEndPoint? UpStreamEndPointIPv4 { get; set; }

    /// <summary>
    ///     Local bind endpoint used when the resolved upstream destination is IPv6.
    ///     Takes precedence over <see cref="UpStreamEndPoint" /> for IPv6 destinations.
    /// </summary>
    public IPEndPoint? UpStreamEndPointIPv6 { get; set; }

    /// <summary>
    ///     A list of IpAddress and port this proxy is listening to.
    /// </summary>
    public List<ProxyEndPoint> ProxyEndPoints { get; set; }

    /// <summary>
    ///     A callback to provide authentication credentials for up stream proxy this proxy is using for HTTP(S) requests.
    ///     User should return the ExternalProxy object with valid credentials.
    /// </summary>
    public Func<SessionEventArgsBase, Task<IExternalProxy?>>? GetCustomUpStreamProxyFunc { get; set; }

    /// <summary>
    ///     A callback to provide a chance for an upstream proxy failure to be handled by a new upstream proxy.
    ///     User should return the ExternalProxy object with valid credentials or null.
    /// </summary>
    public Func<SessionEventArgsBase, Task<IExternalProxy?>>? CustomUpStreamProxyFailureFunc { get; set; }

    /// <summary>
    ///     Configuration for this proxy instance's built-in diagnostic logging - the replacement for the
    ///     removed <c>ExceptionFunc</c> callback. Every exception the proxy catches (even when handled
    ///     internally and never surfaced to user code) is reported through this logger at an appropriate
    ///     severity; see <see cref="ProxyLoggingOptions" /> for the console/file sinks, enable/disable
    ///     switch, and minimum level.
    ///     Mutate the returned instance (or assign a new one) at any point; each assignment/mutation you
    ///     want to take effect must be followed by <see cref="ApplyLoggingConfiguration" /> (which
    ///     <see cref="Start" /> also calls automatically, so the configuration active at the moment the
    ///     proxy starts running is picked up for the run even if you never call it yourself). Calling it
    ///     again later - including while the proxy is already running - immediately swaps in the new
    ///     configuration; this is safe because logging never blocks or otherwise affects proxy traffic.
    /// </summary>
    public ProxyLoggingOptions Logging
    {
        get => loggingOptions;
        set => loggingOptions = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    ///     The live, shared logger used throughout this proxy instance. Reflects the most recent call to
    ///     <see cref="ApplyLoggingConfiguration" />.
    /// </summary>
    public ILogger Logger => logger;

    /// <summary>
    ///     Rebuilds the active logger/logger factory from the current <see cref="Logging" />
    ///     configuration, disposing any previously owned built-in providers. Called automatically from
    ///     the constructor (with the default configuration) and from <see cref="Start" />. Call this
    ///     explicitly any time after changing <see cref="Logging" /> and you want the change to take
    ///     effect immediately - whether the proxy is stopped (e.g. before using
    ///     <see cref="CertificateManager" /> directly) or already running.
    /// </summary>
    public void ApplyLoggingConfiguration()
    {
        var options = loggingOptions;

        var previousFactory = activeLoggerFactory;
        var previousFactoryOwned = ownsActiveLoggerFactory;

        if (!options.Enabled)
        {
            activeLoggerFactory = NullLoggerFactory.Instance;
            ownsActiveLoggerFactory = false;
        }
        else if (options.LoggerFactory != null)
        {
            activeLoggerFactory = options.LoggerFactory;
            ownsActiveLoggerFactory = false;
        }
        else
        {
            var factory = new global::Titanium.Web.Proxy.Logging.ProxyLoggerFactory(options.MinimumLevel);
            if (options.EnableConsole) factory.AddProvider(new ConsoleLoggerProvider(options));
            if (options.EnableFile) factory.AddProvider(new RollingFileLoggerProvider(options));
            AddHostLoggerProviders(factory, options.AdditionalLoggerProviders);
            activeLoggerFactory = factory;
            ownsActiveLoggerFactory = true;
        }

        logger = activeLoggerFactory.CreateLogger("Titanium.Web.Proxy");
        ProxyDiagnostics.Logger = logger;

        // CertificateManager may not exist yet on the very first call from the constructor.
        if (CertificateManager != null) CertificateManager.Logger = logger;

        if (previousFactoryOwned && previousFactory != activeLoggerFactory)
            try
            {
                previousFactory.Dispose();
            }
            catch
            {
                // A misbehaving sink must never prevent the logger from being replaced.
            }
    }

    private static void AddHostLoggerProviders(ProxyLoggerFactory factory, IList<ILoggerProvider>? extras)
    {
        if (extras is null || extras.Count == 0)
            return;

        for (var i = 0; i < extras.Count; i++)
        {
            var provider = extras[i];
            if (provider != null)
                factory.AddHostProvider(provider);
        }
    }

    /// <summary>
    ///     Enables structured request/connection timing capture. When <see langword="false" /> (the
    ///     default) no timing objects are allocated and no <see cref="DateTime.UtcNow" /> calls are made
    ///     for timing purposes anywhere in the proxy, so there is zero overhead on the hot path.
    ///     <para>
    ///         When enabled, every <see cref="SessionEventArgsBase" /> exposes a populated
    ///         <see cref="SessionEventArgsBase.Timing" /> (per-request phases: client header read,
    ///         connection wait, request send, time-to-first-byte, response delivery, total), every
    ///         upstream connection exposes a populated <c>UpstreamConnectionTiming</c> (reachable from a
    ///         session via <see cref="SessionEventArgsBase.UpstreamConnectionTiming" />, describing DNS,
    ///         TCP connect, optional upstream-proxy CONNECT, and TLS handshake durations), and a decrypted
    ///         <see cref="EventArguments.TunnelConnectSessionEventArgs" /> exposes the client-facing TLS
    ///         handshake duration via <see cref="EventArguments.TunnelConnectSessionEventArgs.ClientTlsTiming" />.
    ///     </para>
    ///     <para>
    ///         Can be toggled at any time; it only affects sessions/connections created after the change,
    ///         never mutating timing objects already handed out. Defaults to <see langword="false" />.
    ///     </para>
    /// </summary>
    public bool EnableRequestTimingCapture { get; set; }

    /// <summary>
    ///     A callback to authenticate proxy clients via basic authentication.
    ///     Parameters are username and password as provided by client.
    ///     Should return true for successful authentication.
    /// </summary>
    public Func<SessionEventArgsBase?, string, string, Task<bool>>? ProxyBasicAuthenticateFunc { get; set; }

    /// <summary>
    ///     A pluggable callback to authenticate clients by scheme instead of requiring basic authentication through
    ///     ProxyBasicAuthenticateFunc.
    ///     Parameters are current working session, schemeType, and token as provided by a calling client.
    ///     Should return success for successful authentication, continuation if the package requests, or failure.
    /// </summary>
    public Func<SessionEventArgsBase, string, string, Task<ProxyAuthenticationContext>>? ProxySchemeAuthenticateFunc
    {
        get;
        set;
    }

    /// <summary>
    ///     A collection of scheme types, e.g. basic, NTLM, Kerberos, Negotiate, to return if scheme authentication is
    ///     required.
    ///     Works in relation with ProxySchemeAuthenticateFunc.
    /// </summary>
    public IEnumerable<string> ProxyAuthenticationSchemes { get; set; } = Array.Empty<string>();

    /// <summary>
    ///     A callback to authenticate proxy clients via RFC 7616 HTTP Digest.
    ///     Parameters are the current session, the username the client claims, and the authorization the
    ///     client sent.
    ///     Return the credentials that let the proxy verify the response (<see cref="ProxyDigestCredentials.Password" />
    ///     or a precomputed <see cref="ProxyDigestCredentials.Ha1" />), or <see langword="null" /> to reject.
    ///     Setting this enables the Digest challenge: a 407 then advertises
    ///     <c>Proxy-Authenticate: Digest</c> next to any Basic or scheme challenge already configured.
    /// </summary>
    public Func<SessionEventArgsBase?, string, ProxyDigestAuthorization, Task<ProxyDigestCredentials?>>?
        ProxyDigestAuthenticateFunc { get; set; }

    /// <summary>
    ///     Realm, algorithm, and nonce lifetime for <see cref="ProxyDigestAuthenticateFunc" />. Optional; the
    ///     defaults are the proxy authentication realm, MD5, and a five-minute nonce lifetime.
    /// </summary>
    public ProxyDigestAuthenticationOptions ProxyDigestAuthentication { get; set; } = new();

    /// <summary>
    ///     A callback to authenticate proxy clients from a <c>Proxy-Authorization: Bearer &lt;token&gt;</c> header.
    ///     Parameters are the current session and the token exactly as the client sent it (no prefix decoding).
    ///     Should return <see langword="true" /> for a valid token.
    /// </summary>
    public Func<SessionEventArgsBase?, string, Task<bool>>? ProxyBearerAuthenticateFunc { get; set; }

    /// <summary>
    ///     A callback that authorizes the identity a downstream <c>Proxy-Authorization: Negotiate</c>
    ///     (or <c>NTLM</c> / <c>Kerberos</c>) handshake produced. Setting it enables the built-in
    ///     cross-platform acceptor: the proxy runs the token exchange itself and asks this callback only
    ///     whether the authenticated identity may use the proxy.
    ///     Parameters are the session and the authenticated identity. Should return <see langword="true" />
    ///     to allow the client.
    /// </summary>
    public Func<SessionEventArgsBase, IIdentity, Task<bool>>? ProxyNegotiateAuthenticateFunc { get; set; }

    /// <summary>
    ///     Package, required impersonation level, and round cap for the built-in downstream
    ///     <see cref="ProxyNegotiateAuthenticateFunc" /> acceptor. Optional.
    /// </summary>
    public ProxyNegotiateAuthenticationOptions ProxyNegotiateAuthentication { get; set; } = new();

    /// <summary>
    ///     Event occurs when client connection count changed.
    /// </summary>
    public event EventHandler? ClientConnectionCountChanged;

    /// <summary>
    ///     Event occurs when server connection count changed.
    /// </summary>
    public event EventHandler? ServerConnectionCountChanged;

    /// <summary>
    ///     Event occurs when inbound HTTP/3 client connection count changed.
    /// </summary>
    public event EventHandler? Http3ClientConnectionCountChanged;

    /// <summary>
    ///     Event occurs when upstream HTTP/3 server connection count changed.
    /// </summary>
    public event EventHandler? Http3ServerConnectionCountChanged;

    /// <summary>
    ///     Event to override the default verification logic of remote SSL certificate received during authentication.
    /// </summary>
    public event AsyncEventHandler<CertificateValidationEventArgs>? ServerCertificateValidationCallback; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    /// <summary>
    ///     Event to override client certificate selection during mutual SSL authentication.
    /// </summary>
    public event AsyncEventHandler<CertificateSelectionEventArgs>? ClientCertificateSelectionCallback; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    internal bool HasServerCertificateValidationCallback => ServerCertificateValidationCallback != null;

    internal bool HasClientCertificateSelectionCallback => ClientCertificateSelectionCallback != null;

    /// <summary>
    ///     Intercept request event to server.
    /// </summary>
    public event AsyncEventHandler<SessionEventArgs>? BeforeRequest; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    internal bool HasBeforeRequestSubscriber => BeforeRequest != null;

    /// <summary>
    ///     Intercept request body send event to server.
    ///     Subscribe to inspect or modify the request body chunk-by-chunk as it streams to the server,
    ///     without buffering the whole body. Do not combine with SessionEventArgs.GetRequestBody (which buffers).
    /// </summary>
    public event AsyncEventHandler<BeforeBodyWriteEventArgs>? OnRequestBodyWrite; // NOSONAR S3264 -- Raised by OnBeforeRequestBodyWrite through InvokeAsync.

    /// <summary>
    ///     Intercept response event from server.
    /// </summary>
    public event AsyncEventHandler<SessionEventArgs>? BeforeResponse; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    internal bool HasBeforeResponseSubscriber => BeforeResponse != null;

    /// <summary>
    ///     Intercept response body send event to client.
    ///     Subscribe to inspect or modify the response body chunk-by-chunk as it streams to the client,
    ///     without buffering the whole body. Do not combine with SessionEventArgs.GetResponseBody (which buffers).
    /// </summary>
    public event AsyncEventHandler<BeforeBodyWriteEventArgs>? OnResponseBodyWrite; // NOSONAR S3264 -- Raised by OnBeforeResponseBodyWrite through InvokeAsync.

    internal bool HasOnRequestBodyWriteSubscribers => OnRequestBodyWrite != null;
    internal bool HasOnResponseBodyWriteSubscribers => OnResponseBodyWrite != null;

    /// <summary>
    ///     Intercept after response event from server.
    /// </summary>
    public event AsyncEventHandler<SessionEventArgs>? AfterResponse; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    /// <summary>
    ///     Customize TcpClient used for client connection upon create.
    /// </summary>
    public event AsyncEventHandler<Socket>? OnClientConnectionCreate; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    /// <summary>
    ///     Customize TcpClient used for server connection upon create.
    /// </summary>
    public event AsyncEventHandler<Socket>? OnServerConnectionCreate; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    /// <summary>
    ///     Intercept connect request sent to upstream proxy.
    /// </summary>
    public event AsyncEventHandler<ConnectRequest>? BeforeUpStreamConnectRequest; // NOSONAR S3264 -- Public extension event invoked through internal delegate plumbing.

    /// <summary>
    /// Optional reverse-proxy route/cluster configuration. When <see langword="null"/> (default),
    /// Core keeps 6.x <c>ForwardHost</c> behavior with zero added cost on the hot path.
    /// </summary>
    public ReverseProxyOptions? ReverseProxy { get; set; }

    /// <summary>
    /// Forces the full interception path (SessionEventArgs, BeforeRequest, etc.) even when
    /// no event handlers are subscribed. Set this when consuming SessionEventArgs for timing
    /// or metrics without subscribing to any event. Default: <see langword="false"/>.
    /// </summary>
    public bool EnableHttpInterception { get; set; }

    /// <summary>
    /// Optional per-request/stream predicate consulted only when the global interception gate
    /// is active. Return <see langword="true"/> to use the full SessionEventArgs path;
    /// return <see langword="false"/> to use the fast-forward path.
    /// <see langword="null"/> (the default) intercepts every request — preserving today's behavior.
    /// </summary>
    public Func<HttpInterceptionContext, bool>? ShouldInterceptHttp { get; set; }

    /// <summary>
    /// Fills the GET/HEAD response cache from a session that is already on the interception path.
    /// Does not subscribe <see cref="BeforeResponse"/> or <see cref="AfterResponse"/>, so it does
    /// not turn <see cref="NeedsHttpInterception"/> on.
    /// </summary>
    public Action<SessionEventArgs>? HttpResponseCacheFiller { get; set; }

    /// <summary>
    /// Adds response headers on the way to the client without subscribing <see cref="BeforeResponse"/>.
    /// Plus CORS uses this so a listener can stay on H1 terminate-lite.
    /// </summary>
    public Action<Response>? ResponseHeaderContributor { get; set; }

    /// <summary>When set, generate or reuse this request id header. Null leaves the header untouched.</summary>
    public string? RequestIdHeader { get; set; }

    /// <summary>When true, start a server span for each intercepted request.</summary>
    public bool TracingEnabled { get; set; }

    /// <summary>When true with <see cref="TracingEnabled"/>, copy the span context onto the upstream request.</summary>
    public bool PropagateTraceContext { get; set; }

    /// <summary>
    /// Request header names recorded as <c>http.request.header.*</c> span attributes. Null or empty records none.
    /// Cookies, credentials and similar secret-bearing headers are never recorded, even when listed.
    /// </summary>
    public IReadOnlyList<string>? TracingHeaderAllowList { get; set; }

    /// <summary>Null leaves forwarded headers untouched and keeps terminate-lite eligible.</summary>
    public Abstractions.Routing.ForwardedHeadersConfig? ForwardedHeaders { get; set; }

    /// <summary>
    ///     Access log for flat relays and for session completion. Null (the default) records nothing
    ///     and adds no per-request work. Subscribing <see cref="AfterResponse"/> is not required and
    ///     would turn <see cref="NeedsHttpInterception"/> on.
    /// </summary>
    public Network.ILiteAccessLogSink? LiteAccessLogSink { get; set; }

    /// <summary>Session-less H2→H1 round trips completed on this server. Tests use it to tell the fast path from fallback.</summary>
    internal long SessionlessH2H1Requests;

    private Abstractions.Routing.ResponseCompressionConfig? responseCompression;

    /// <summary>
    /// Buffered gzip / Brotli compression of small known-length responses, applied on HTTP/1.1 and
    /// HTTP/2-to-HTTP/1.1 sessions only. Null or <c>Enabled = false</c> (the default) is off: one null
    /// check per response and terminate-lite stays eligible.
    /// </summary>
    public Abstractions.Routing.ResponseCompressionConfig? ResponseCompression
    {
        get => responseCompression;
        set
        {
            responseCompression = value;
            CompressionPolicy = Compression.ResponseCompressionPolicy.Create(value);
        }
    }

    internal Compression.ResponseCompressionPolicy? CompressionPolicy { get; private set; }

    private Abstractions.Routing.RequestDecompressionConfig? requestDecompression;

    /// <summary>
    /// Bounded decompression of gzip and Brotli HTTP/1.x request bodies before they reach the origin, with a
    /// decompressed-size limit and a ratio limit. A body over either limit is answered with 413. Null or
    /// <c>Enabled = false</c> (the default) is off: one null check per request.
    /// </summary>
    public Abstractions.Routing.RequestDecompressionConfig? RequestDecompression
    {
        get => requestDecompression;
        set
        {
            requestDecompression = value;
            RequestDecompressionPolicy = Compression.RequestDecompressionPolicy.Create(value);
        }
    }

    internal Compression.RequestDecompressionPolicy? RequestDecompressionPolicy { get; private set; }

    /// <summary>
    /// Returns <see langword="true"/> when the global interception gate is active for the given
    /// endpoint: any session event handler is subscribed, <see cref="EnableHttpInterception"/> is
    /// set on the server, the endpoint's own <see cref="ProxyEndPoint.EnableHttpInterception"/>
    /// override is set, or <see cref="EnableDecryptFailureBypass"/> is on (seamless document
    /// meta-refresh requires <see cref="OnBeforeResponse"/>).
    /// </summary>
    internal bool NeedsHttpInterception(ProxyEndPoint? endPoint = null) =>
        (endPoint?.EnableHttpInterception ?? EnableHttpInterception)
        || BeforeRequest != null
        || BeforeResponse != null
        || AfterResponse != null
        || OnRequestBodyWrite != null
        || OnResponseBodyWrite != null
        || EnableDecryptFailureBypass
        || TracingEnabled
        || RequestIdHeader is not null
        || CompressionPolicy is not null
        || ReverseProxy is { HasGrpcWebRoutes: true }
        || ReverseProxy is { HasHandledPolicies: true }
        || ReverseProxy is { HasRoutePlugins: true }
        || ReverseProxy is { HasScriptHooks: true };

    /// <summary>
    ///     True when a configured upstream proxy may answer 407 with a challenge this proxy has to
    ///     answer itself (credentials or a Negotiate identity are configured for that hop).
    ///     <para>
    ///         The relay fast paths hand the origin/proxy response straight to the client without running
    ///         <c>Handle407ProxyAuthorization</c>. With an authenticating upstream hop that would forward
    ///         the hop's own 407 — and its <c>Proxy-Authenticate</c> challenge — to the client, which then
    ///         tries to authenticate against the wrong proxy. Those paths must therefore stand down.
    ///     </para>
    /// </summary>
    internal bool UpstreamProxyAuthenticationConfigured =>
        UpstreamHopNeedsAuth(UpStreamHttpProxy) || UpstreamHopNeedsAuth(UpStreamHttpsProxy)
        || GetCustomUpStreamProxyFunc is not null;

    /// <summary>
    ///     True when this single hop carries credentials or a Negotiate identity, so it can answer 407
    ///     and expects this proxy to run the challenge-response rather than relay the challenge onward.
    /// </summary>
    internal static bool UpstreamHopNeedsAuth(IExternalProxy? proxy)
    {
        if (proxy == null) return false;

        // Any credential material, or a Negotiate identity, means this hop can challenge us.
        return proxy.UseDefaultCredentials
               || !string.IsNullOrEmpty(proxy.UserName)
               || proxy.Password != null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when this specific request/stream should go through the
    /// full interception path. If the gate is off the result is always <see langword="false"/>.
    /// If the gate is on and <see cref="ShouldInterceptHttp"/> is <see langword="null"/> the
    /// result is always <see langword="true"/> (intercept-all, default behavior).
    /// </summary>
    internal bool ShouldIntercept(HttpInterceptionContext ctx, ProxyEndPoint? endPoint = null)
    {
        if (!NeedsHttpInterception(endPoint)) return false;
        return ShouldInterceptHttp?.Invoke(ctx) ?? true;
    }

    /// <summary>
    ///     Customize the minimum ThreadPool size (increase it on a server).
    ///     Defaults to <c>max(ProcessorCount * 2, 16)</c> so short loopback/proxy workloads are not
    ///     starved while the pool is still ramping workers.
    /// </summary>
    public int ThreadPoolWorkerThread { get; set; } = Math.Max(Environment.ProcessorCount * 8, 64);




    /// <summary>
    ///     When false, session <see cref="CancellationTokenSource"/> instances are not tracked for
    ///     <see cref="Stop"/> cancellation. Saturation probes set this false to avoid per-NC
    ///     <see cref="ConcurrentDictionary{TKey,TValue}"/> churn under parallel handshakes.
    /// </summary>
    internal bool TrackSessionCancellations { get; set; } = true;

    /// <summary>
    ///     Rent a session CTS (Kestrel <c>CancellationTokenSourcePool</c> analogue). New-connection
    ///     TLS terminate allocates one CTS per accept; pooling cuts GC under parallel handshakes.
    /// </summary>
    internal CancellationTokenSource RentSessionCancellation()
    {
        while (sessionCtsPool.TryTake(out var cts))
        {
            if (cts.TryReset())
                return cts;
            cts.Dispose();
        }

        return new CancellationTokenSource();
    }

    /// <summary>
    ///     Return a session CTS after Cancel. Prefer <see cref="CancellationTokenSource.TryReset"/> over dispose.
    /// </summary>
    internal void ReturnSessionCancellation(CancellationTokenSource cancellationTokenSource)
    {
        Interlocked.Increment(ref sessionCtsReturnCount);
        UnregisterSessionCancellation(cancellationTokenSource);

        if (!cancellationTokenSource.TryReset())
        {
            cancellationTokenSource.Dispose();
            return;
        }

        if (sessionCtsPool.Count < SessionCtsPoolCap)
            sessionCtsPool.Add(cancellationTokenSource);
        else
            cancellationTokenSource.Dispose();
    }

    internal void RegisterSessionCancellation(CancellationTokenSource cancellationTokenSource)
    {
        if (!TrackSessionCancellations)
            return;

        activeSessionCancellations.TryAdd(cancellationTokenSource, 0);
    }

    internal void UnregisterSessionCancellation(CancellationTokenSource cancellationTokenSource)
    {
        if (!TrackSessionCancellations)
            return;

        activeSessionCancellations.TryRemove(cancellationTokenSource, out _);
    }

    private void CancelActiveSessions()
    {
        foreach (var cts in activeSessionCancellations.Keys)
            try
            {
                if (!cts.IsCancellationRequested) cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Session already tore down its CTS.
            }
    }

    /// <summary>
    ///     Listen on given end point of local machine.
    /// </summary>
    /// <param name="endPoint">The end point to listen.</param>
    private void Listen(ProxyEndPoint endPoint)
    {
        // The inline reactor owns the port outright when the listener is a simple cleartext reverse relay:
        // it binds the same address with one SO_REUSEPORT listener per shard and relays keep-alive exchanges
        // on the shard thread. When it cannot start, the asynchronous listener below keeps the port unchanged.
        if (TryStartInlineReactor(endPoint))
        {
            return;
        }

        endPoint.Listener = new TcpListener(endPoint.IpAddress, endPoint.Port);

        try
        {
            // Windows: do not set SO_REUSEADDR. With it, a second process can bind the same
            // address. SO_EXCLUSIVEADDRUSE would also block that, but it breaks overlapped
            // AcceptAsync, so connections never complete. Leaving reuse off is enough for
            // two listeners that both omit it, and the same process can bind the port again
            // after Stop. Non-Windows keeps SO_REUSEADDR so a restart can bind through TIME_WAIT.
            if (!OperatingSystem.IsWindows() && ReuseSocket && RunTime.IsSocketReuseAvailable())
            {
                endPoint.Listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }

            // SO_REUSEPORT = 15. SetRawSocketOption talks to the kernel directly: SetSocketOption(ReusePort)
            // throws SocketException "Operation not supported" on some Linux hosts (the option is outside the try
            // that wraps Start, so the process used to exit before it was ready).
            if (endPoint.ReusePort && OperatingSystem.IsLinux())
            {
                // Linux SOL_SOCKET is 1. Casting SocketOptionLevel.Socket yields the Windows value 65535
                // and the kernel rejects it; SetSocketOption maps levels, SetRawSocketOption does not.
                endPoint.Listener.Server.SetRawSocketOption(1, 15, BitConverter.GetBytes(1));
            }

            endPoint.Listener.Start(ListenerBackLog);

            endPoint.Port = ((IPEndPoint)endPoint.Listener.LocalEndpoint).Port;

            // Kestrel-style AcceptAsync loop (not TcpListener.BeginAcceptSocket / TaskToAsyncResult).
            // BeginAccept is a Task wrapper around AcceptAsync on modern .NET — an extra hop before
            // every new-connection TLS handshake on Windows.
            endPoint.AcceptLoopCts?.Dispose();
            endPoint.AcceptLoopCts = new CancellationTokenSource();
            _ = AcceptLoopAsync(endPoint, endPoint.AcceptLoopCts.Token);
        }
        catch (SocketException ex)
        {
            try
            {
                endPoint.Listener?.Server.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already released.
            }

            endPoint.Listener = null;
            throw new ProxyListenException(DescribeEndPointKind(endPoint), endPoint.IpAddress, endPoint.Port, ex);
        }
    }

    private static string DescribeEndPointKind(ProxyEndPoint endPoint) => endPoint switch
    {
        ExplicitProxyEndPoint => "explicit",
        TransparentProxyEndPoint => "transparent",
        SocksProxyEndPoint => "socks",
        MasqueProxyEndPoint => "masque",
        WebTransportProxyEndPoint => "webtransport",
        _ => endPoint.GetType().Name,
    };

    /// <summary>
    ///     Verify if its safe to set this end point as system proxy.
    /// </summary>
    /// <param name="endPoint">The end point to validate.</param>
    private void ValidateEndPointAsSystemProxy(ExplicitProxyEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);

        if (!ProxyEndPoints.Contains(endPoint))
            throw new InvalidOperationException("Cannot set endPoints not added to proxy as system proxy");

        if (!ProxyRunning) throw new InvalidOperationException("Cannot set system proxy settings before proxy has been started.");
    }

    /// <summary>
    ///     Hostname written into OS system-proxy settings for <paramref name="address"/>.
    ///     IPv4 loopback uses <c>127.0.0.1</c> (not <c>localhost</c>) so clients that prefer
    ///     IPv6 <c>::1</c> still reach an IPv4-only listener.
    /// </summary>
    internal static string FormatSystemProxyHostname(IPAddress address)
    {
        if (Equals(address, IPAddress.IPv6Any) || Equals(address, IPAddress.IPv6Loopback))
            return "::1";

        if (Equals(address, IPAddress.Any) || Equals(address, IPAddress.Loopback))
            return "127.0.0.1";

        return address.ToString();
    }

    /// <summary>
    ///     The TCP ports this proxy listens on, used to skip a resolved upstream that would loop back
    ///     into this process.
    /// </summary>
    /// <returns>The listening ports; empty before the listeners are bound.</returns>
    public IReadOnlyList<int> GetOwnListeningPorts()
    {
        var ports = new List<int>();
        foreach (var endPoint in ProxyEndPoints)
        {
            if (endPoint.Port <= 0) continue;
            if (!ports.Contains(endPoint.Port)) ports.Add(endPoint.Port);
        }

        return ports;
    }

    /// <summary>
    ///     Resolves the upstream proxy for one session from the configured system resolver, and records
    ///     the ordered failover plan so a connect failure can advance to the next candidate.
    /// </summary>
    /// <param name="sessionEventArgs">The session.</param>
    /// <returns>The external proxy for the first candidate, or <see langword="null" /> for <c>DIRECT</c>.</returns>
    private async Task<IExternalProxy?> GetSystemUpStreamProxy(SessionEventArgsBase sessionEventArgs)
    {
        var resolver = systemProxyResolver;
        if (resolver is null) return null;

        var destination = sessionEventArgs.HttpClient.Request.RequestUri;
        IReadOnlyList<SystemProxyCandidate> candidates;
        try
        {
            candidates = await resolver
                .ResolveAsync(destination, sessionEventArgs.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (candidates.Count == 0) return null;

        // The plan is kept on the session so the connect path can advance past a candidate that fails
        // to connect, ending with DIRECT, instead of letting the first unreachable proxy fail the request.
        var state = new UpstreamFailoverState(candidates);
        sessionEventArgs.Extras ??= new RoutingFeatureState();
        sessionEventArgs.Extras.UpstreamFailover = state;

        return state.Current.ToExternalProxy();
    }

    /// <summary>
    ///     Accept loop mirroring Kestrel <c>SocketConnectionListener</c>: await
    ///     <see cref="Socket.AcceptAsync(CancellationToken)" />, then
    ///     <see cref="ThreadPool.UnsafeQueueUserWorkItem(IThreadPoolWorkItem, bool)" />.
    /// </summary>
    private async Task AcceptLoopAsync(ProxyEndPoint endPoint, CancellationToken cancellationToken) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var listener = endPoint.Listener;
        if (listener == null) return;

        var listenSocket = listener.Server;

        while (!cancellationToken.IsCancellationRequested && ProxyRunning)
        {
            Socket tcpClient;
            try
            {
                tcpClient = await listenSocket.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted
                                                 or SocketError.Interrupted)
            {
                break;
            }
            catch (SocketException)
            {
                // Connection reset while in the backlog — retry like Kestrel.
                continue;
            }
            catch (Exception ex)
            {
                OnException(null, ex);
                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (!ProxyRunning || _stopAccepting || ShouldOverloadStopAccepting)
            {
                if (ProxyRunning && !_stopAccepting)
                {
                    Diagnostics.ProxyMetrics.RecordOverloadAction("stop_accepting");
                }

                // Unread bytes make Linux answer close() with RST. Drain them so the client sees a FIN.
                CloseAcceptedSocketWithoutResponse(tcpClient);
                if (!ProxyRunning)
                {
                    break;
                }

                continue;
            }

            if (endPoint is TransparentBaseProxyEndPoint { HasPassthroughTarget: true } passthrough)
            {
                if (!TryAdmitClientConnection(endPoint))
                {
                    tcpClient.Dispose();
                    continue;
                }

                // The relay runs for the life of the connection. Awaiting it here would hold the accept
                // loop and serialize every passthrough client behind the one before it.
                var passthroughClient = tcpClient;
                ThreadPool.UnsafeQueueUserWorkItem(
                    new DeferredWorkItem(() => HandlePassthroughClientAsync(
                        passthroughClient, passthrough, cancellationToken)),
                    preferLocal: false);
                continue;
            }

            if (!TryAdmitClientConnection(endPoint))
            {
                tcpClient.Dispose();
                continue;
            }

            if (endPoint.AcceptProxyProtocol &&
                endPoint.IsTrustedProxyProtocolPeer((tcpClient.RemoteEndPoint as System.Net.IPEndPoint)?.Address))
            {
                // The preamble read waits on the peer. Reading it here would let one stalled sender
                // hold the accept loop and delay every other client of this listener.
                var preambleClient = tcpClient;
                ThreadPool.UnsafeQueueUserWorkItem(
                    new DeferredWorkItem(() => HandleProxyProtocolClientAsync(
                        preambleClient, endPoint, cancellationToken)),
                    preferLocal: false);
                continue;
            }

            if (TryEnqueueShardClientHandshake(tcpClient, endPoint))
            {
                continue;
            }

            if (!TryArmAcceptedClient(tcpClient, endPoint, cancellationToken, out var clientHelloWait))
            {
                continue;
            }

            ThreadPool.UnsafeQueueUserWorkItem(
                new AcceptedClientWorkItem(this, tcpClient, endPoint, clientHelloWait), preferLocal: false);
        }
    }

    /// <summary>How long a trusted peer may take to send its PROXY protocol preamble.</summary>
    private static readonly TimeSpan ProxyProtocolReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Applies <see cref="EffectiveClientNoDelay" /> and arms the zero-byte read. Returns false after disposing the
    ///     socket and releasing the admission slot when the socket is already unusable.
    /// </summary>
    private bool TryArmAcceptedClient(Socket tcpClient, ProxyEndPoint endPoint, CancellationToken cancellationToken,
        out Task<int> clientHelloWait)
    {
        try
        {
            tcpClient.NoDelay = EffectiveClientNoDelay;
        }
        catch (Exception ex)
        {
            OnException(null, ex);
        }

        // Kestrel SocketConnection.Start(): arm a zero-byte WaitForData on the accept thread
        // before the ThreadPool hop so ClientHello can arrive during queue/setup. Await it
        // before new SslStream (overlapping receives on the same socket are unsafe).
        // A listener that can hand the descriptor to the inline reactor must not use the
        // runtime socket engine: its epoll registration outlives the handoff.
        if (IsLinuxInlineHandoffListener(endPoint))
        {
            clientHelloWait = ArmEpollClientHelloWait(tcpClient, cancellationToken);
            return true;
        }

        try
        {
            clientHelloWait = tcpClient.ReceiveAsync(Memory<byte>.Empty, SocketFlags.None, cancellationToken).AsTask();
            return true;
        }
        catch (Exception ex)
        {
            OnException(null, ex);
            try
            {
                tcpClient.Dispose();
            }
            catch
            {
                // Already disposed / reset.
            }

            ReleaseClientConnection(endPoint);
            clientHelloWait = Task.FromResult(0);
            return false;
        }
    }

    /// <summary>
    ///     True when this accepted client belongs to a Linux listener the inline reactors can serve.
    ///     Such a descriptor is waited on with the process epoll engine instead of a runtime socket
    ///     receive, because a runtime epoll registration survives the inline handoff.
    /// </summary>
    internal bool IsLinuxInlineHandoffListener(ProxyEndPoint endPoint) =>
        OperatingSystem.IsLinux()
        && endPoint is TransparentBaseProxyEndPoint
        && H1InlineEndpoint.IsEligible(this, endPoint, out _, out _, out _, out _,
            allowH2OriginTlsAuthenticate: IsH2OriginTlsListenerCandidate(endPoint));

    /// <summary>
    ///     Arms the first-client-bytes wait on the process epoll engine. A failed registration falls
    ///     back to an already-completed wait, never to a runtime socket operation, so the handoff
    ///     descriptor stays free of the runtime engine.
    /// </summary>
    private Task<int> ArmEpollClientHelloWait(Socket tcpClient, CancellationToken cancellationToken)
    {
        try
        {
            if (!LinuxEpollEngine.TryRegister(tcpClient, out LinuxEpollEngine.Registration? registration)
                || registration is null)
            {
                return Task.FromResult(0);
            }

            return WaitForReadableAndReleaseAsync(registration, cancellationToken);
        }
        catch (Exception ex)
        {
            OnException(null, ex);
            return Task.FromResult(0);
        }
    }

    private static async Task<int> WaitForReadableAndReleaseAsync(LinuxEpollEngine.Registration registration,
        CancellationToken cancellationToken)
    {
        try
        {
            await registration.WaitReadableAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            registration.Dispose();
        }
    }

    /// <summary>
    ///     Reads the PROXY protocol preamble off the accept loop, then hands the socket to the normal
    ///     client path with the zero-byte read armed only after the preamble is consumed.
    /// </summary>
    private async Task HandleProxyProtocolClientAsync(Socket client, ProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        var accepted = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProxyProtocolReadTimeout);
            accepted = await Network.ProxyProtocolReader.TryReadAsync(client, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping, or the peer never sent a preamble. Either way the connection is dropped below.
        }
        catch (Exception ex)
        {
            OnException(null, ex);
        }

        if (!accepted)
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // A failed dispose means the socket is already closed.
            }

            ReleaseClientConnection(endPoint);
            return;
        }

        if (!TryArmAcceptedClient(client, endPoint, cancellationToken, out var clientHelloWait))
        {
            return;
        }

        await HandleAcceptedClientAsync(client, endPoint, clientHelloWait).ConfigureAwait(false);
    }

    /// <summary>Runs an async body from the thread pool without a <see cref="Task.Run(Action)" /> wrapper.</summary>
    private sealed class DeferredWorkItem(Func<Task> work) : IThreadPoolWorkItem
    {
        public void Execute() => _ = work();
    }

    /// <summary>
    ///     Accept-path dispatch work item — mirrors Kestrel's <c>KestrelConnection</c> queuing.
    /// </summary>
    private sealed class AcceptedClientWorkItem : IThreadPoolWorkItem
    {
        private readonly ProxyServer server;
        private readonly Socket socket;
        private readonly ProxyEndPoint endPoint;
        private readonly Task<int> clientHelloWait;

        public AcceptedClientWorkItem(ProxyServer server, Socket socket, ProxyEndPoint endPoint,
            Task<int> clientHelloWait)
        {
            this.server = server;
            this.socket = socket;
            this.endPoint = endPoint;
            this.clientHelloWait = clientHelloWait;
        }

        public void Execute()
        {
            _ = server.HandleAcceptedClientAsync(socket, endPoint, clientHelloWait);
        }
    }

    private async Task HandleAcceptedClientAsync(Socket acceptedClient, ProxyEndPoint endPoint,
        Task<int> clientHelloWait)
    {
        try
        {
            await HandleClient(acceptedClient, endPoint, clientHelloWait);
        }
        catch (Exception ex)
        {
            ProxyDiagnostics.ReportException(logger,
                "Unhandled exception while handling a client connection", ex);
        }
        finally
        {
            // Synchronous, unconditional release: never tied to the TIME_WAIT-delayed
            // decrement in TcpClientConnection.Dispose, so a burst of short-lived
            // connections cannot starve admission for a following burst.
            ReleaseClientConnection(endPoint);
        }
    }

    /// <summary>
    ///     Admission gate evaluated synchronously before an accepted socket is dispatched to a handler
    ///     task. Checks the global cap first, then the endpoint-specific one; a rejection anywhere
    ///     rolls back only what this call itself admitted; released via
    ///     <see cref="ReleaseClientConnection" /> once the corresponding handler completes.
    /// </summary>
    private bool TryAdmitClientConnection(ProxyEndPoint endPoint)
    {
        // Kestrel only installs ConnectionLimitMiddleware when a limit is configured. Skip the
        // PolicyModes dictionary lookup when both caps are unlimited (probe / typical reverse).
        var mode = MaxConcurrentClientConnections is null && endPoint.MaxConcurrentClients is null
            ? PolicyMode.Disabled
            : policyModes[PolicyFamily.AdmissionControl];

        if (!TryAdmitGlobal(mode))
        {
            Interlocked.Increment(ref globalAdmissionRejectionCount);
            ProxyMetrics.ConnectionRejected("global limit");
            ProxyLog.ClientConnectionAdmissionRejected(logger, endPoint, "global limit");
            return false;
        }

        if (!endPoint.TryAdmitClient(mode))
        {
            ReleaseGlobal();
            Interlocked.Increment(ref endpointAdmissionRejectionCount);
            ProxyMetrics.ConnectionRejected("endpoint limit");
            ProxyLog.ClientConnectionAdmissionRejected(logger, endPoint, "endpoint limit");
            return false;
        }

        ProxyMetrics.ConnectionAdmitted();
        return true;
    }

    /// <summary>
    ///     Releases the admission slot acquired by a prior successful <see cref="TryAdmitClientConnection" />
    ///     call for the same endpoint. Must be called exactly once per admitted connection, regardless of
    ///     whether its handler completed normally or threw.
    /// </summary>
    private void ReleaseClientConnection(ProxyEndPoint endPoint)
    {
        ProxyMetrics.ConnectionReleased();
        ReleaseGlobal();
        endPoint.ReleaseClient();
    }

    /// <summary>
    ///     Enforces <see cref="MaxConcurrentClientConnections" /> per <paramref name="mode" />: under
    ///     <see cref="PolicyMode.Enforce" />, a breach returns <see langword="false" /> without
    ///     admitting; under <see cref="PolicyMode.Observe" />, the breach is recorded but the
    ///     connection is still admitted; under <see cref="PolicyMode.Disabled" />, the limit is not
    ///     consulted at all.
    /// </summary>
    private bool TryAdmitGlobal(PolicyMode mode)
    {
        while (true)
        {
            var current = Volatile.Read(ref admittedClientConnectionCount);
            if (mode != PolicyMode.Disabled && MaxConcurrentClientConnections is { } limit && current >= limit)
            {
                ProxyMetrics.PolicyBreach(PolicyFamily.AdmissionControl, mode);
                if (mode == PolicyMode.Enforce) return false;
            }

            if (Interlocked.CompareExchange(ref admittedClientConnectionCount, current + 1, current) == current)
                return true;
        }
    }

    private void ReleaseGlobal()
    {
        Interlocked.Decrement(ref admittedClientConnectionCount);
    }

    /// <summary>
    ///     Change the ThreadPool.WorkerThread minThread
    /// </summary>
    /// <param name="workerThreads">minimum Threads allocated in the ThreadPool</param>
    private static void SetThreadPoolMinThread(int workerThreads)
    {
        ThreadPool.GetMinThreads(out var minWorkerThreads, out var minCompletionPortThreads);
        ThreadPool.GetMaxThreads(out var maxWorkerThreads, out var maxCompletionPortThreads);

        minWorkerThreads = Math.Min(maxWorkerThreads, Math.Max(workerThreads, Environment.ProcessorCount));
        // Mirror worker floor onto IOCP: H2 FrameWriter + SocketAsyncEventArgs compete on the
        // completion-port pool; leaving IOCP at ProcessorCount starved reverse h2c throughput.
        minCompletionPortThreads = Math.Min(maxCompletionPortThreads,
            Math.Max(minCompletionPortThreads, minWorkerThreads));

        ThreadPool.SetMinThreads(minWorkerThreads, minCompletionPortThreads);
    }


    /// <summary>
    ///     Handle the client.
    /// </summary>
    /// <param name="tcpClientSocket">The client socket.</param>
    /// <param name="endPoint">The proxy endpoint.</param>
    /// <param name="clientHelloWait">
    ///     Zero-byte <c>Socket.ReceiveAsync</c> armed on the accept
    ///     thread; completes when the first ClientHello (or FIN) is readable without consuming it.
    /// </param>
    /// <returns>The task.</returns>
    private async Task HandleClient(Socket tcpClientSocket, ProxyEndPoint endPoint, Task<int> clientHelloWait)
    {
        // SO_LINGER abortive RST is applied on close (TcpClientConnection.Dispose), not here —
        // keeps setsockopt off the handshake critical path (Kestrel never sets linger on accept).

        if (EnableTcpKeepAlive)
            tcpClientSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

        if (OnClientConnectionCreate != null)
            await InvokeClientConnectionCreateEvent(tcpClientSocket);

        using (var clientConnection = new TcpClientConnection(this, tcpClientSocket))
        {
            // Defer WaitForData await until just before the first socket read so TcpClientConnection /
            // NetworkStream / SslStream construction can overlap ClientHello arrival (Kestrel shape).
            clientConnection.PendingClientHelloWait = clientHelloWait;

            if (endPoint is ExplicitProxyEndPoint eep)
                await HandleClient(eep, clientConnection);
            else if (endPoint is TransparentProxyEndPoint tep)
                await HandleClient(tep, clientConnection);
            else if (endPoint is SocksProxyEndPoint sep) await HandleClient(sep, clientConnection);
            else if (endPoint is MasqueProxyEndPoint masque) await HandleMasqueClient(masque, clientConnection);
            else if (endPoint is WebTransportProxyEndPoint webTransport)
                await HandleWebTransportClient(webTransport, clientConnection);
        }
    }

    /// <summary>
    ///     Completes the accept-thread zero-byte WaitForData. Safe to call more than once.
    /// </summary>
    private static async ValueTask AwaitPendingClientHelloAsync(TcpClientConnection clientConnection)
    {
        var wait = clientConnection.PendingClientHelloWait;
        if (wait == null) return;

        clientConnection.PendingClientHelloWait = null;
        await wait.ConfigureAwait(false);
    }

    /// <summary>
    ///     Handle exception.
    /// </summary>
    /// <param name="clientStream">The client stream.</param>
    /// <param name="exception">The exception.</param>
    private void OnException(HttpClientStream? clientStream, Exception exception)
    {
        _ = clientStream; // Reserved for attaching connection context to future diagnostics.
        if (exception is Exceptions.ProxyConnectException { ClientHandshakeHost: { } handshakeHost } handshakeAbort
            && handshakeAbort.InnerException != null
            && Network.Tcp.DecryptFailureLearning.IsClientHandshakeRejection(handshakeAbort.InnerException))
        {
            ProxyLog.ClientHandshakeAborted(logger, handshakeHost, handshakeAbort.InnerException);
            return;
        }

        ProxyDiagnostics.ReportException(logger, "Unhandled exception in proxy", exception);
    }

    /// <summary>
    ///     Bound wait for pool drain so UI-thread Stop/Dispose cannot hang indefinitely
    ///     (GetResult on an unbounded drain deadlocks Avalonia/WPF close).
    /// </summary>
    private static void DrainPoolBlocking(ValueTask drain)
    {
        try
        {
            drain.AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // ignore — sockets are released on process exit
        }
    }

    /// <summary>
    ///     Drops a socket accepted after stop without writing a response. Pending client bytes are
    ///     discarded first so the close is a FIN rather than a reset.
    /// </summary>
    private static void CloseAcceptedSocketWithoutResponse(Socket socket)
    {
        try
        {
            socket.ReceiveTimeout = 200;
            Span<byte> buffer = stackalloc byte[256];
            while (true)
            {
                int read;
                try
                {
                    read = socket.Receive(buffer);
                }
                catch (SocketException)
                {
                    break;
                }

                if (read <= 0 || socket.Available == 0)
                {
                    break;
                }
            }

            socket.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
            // The client is already gone.
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }
        finally
        {
            socket.Dispose();
        }
    }

    /// <summary>
    ///     Quit listening on the given end point.
    /// </summary>
    private void QuitListen(ProxyEndPoint endPoint)
    {
        StopInlineReactorFor(endPoint);

        try
        {
            endPoint.AcceptLoopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed during a prior stop.
        }

        var listener = endPoint.Listener;
        if (listener == null)
        {
            endPoint.AcceptLoopCts?.Dispose();
            endPoint.AcceptLoopCts = null;
            return;
        }

        listener.Stop();
        listener.Server.Dispose();
        endPoint.Listener = null;

        endPoint.AcceptLoopCts?.Dispose();
        endPoint.AcceptLoopCts = null;
    }

    /// <summary>
    ///     How many times an ephemeral TCP+QUIC dual-listen may rebind. Windows UDP exclusion
    ///     ranges are often wider than 100 ports. Each failed attempt steps one port forward
    ///     (<see cref="NextEphemeralDualListenPort"/>). Asking for port 0 again reissues the
    ///     port just closed, so the UDP bind hits the same address until the cap is spent.
    /// </summary>
    private const int MaxEphemeralDualListenAttempts = 512;

    /// <summary>
    ///     The next TCP port to try after dual-listen QUIC failed with address-in-use.
    ///     A port of 0 (or 65535) jumps to the start of the IANA dynamic range so the walk
    ///     does not enter the privileged ports.
    /// </summary>
    internal static int NextEphemeralDualListenPort(int failedPort) =>
        failedPort is > 0 and < 65535 ? failedPort + 1 : 49152;

    /// <summary>
    ///     True when <paramref name="ex"/> (or an inner exception) is a bind failure that an ephemeral
    ///     TCP+QUIC dual-listen can walk past. Windows reports a busy UDP port as WSAEADDRINUSE (10048)
    ///     and a UDP exclusion range as WSAEACCES (10013). Linux uses EADDRINUSE (98) and EACCES (13).
    /// </summary>
    private static bool IsAddressAlreadyInUse(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SocketException se &&
                (se.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                 || se.NativeErrorCode is 10048 or 98 or 10013 or 13))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Ports whose system-proxy entry may be cleared on startup. A port that already accepts
    ///     connections is left alone so a second Inspector cannot drop the first one's proxy.
    /// </summary>
    internal static HashSet<int> PortsEligibleForStaleProxyClear(IEnumerable<int> ports) =>
        ports.Where(static port => !IsLoopbackPortAccepting(port)).ToHashSet();

    /// <summary>
    ///     True when something on this machine is already accepting TCP on <paramref name="port"/>.
    /// </summary>
    internal static bool IsLoopbackPortAccepting(int port)
    {
        if (port is <= 0 or > 65535)
            return false;

        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(IPAddress.Loopback, port);
            if (!connect.Wait(TimeSpan.FromMilliseconds(250)))
                return false;
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }


    /// <summary>
    ///     Connection retry policy that respects the per-session
    ///     <see cref="SessionEventArgs.NetworkFailureRetryAttempts" /> override when set.
    /// </summary>
    private RetryPolicy<T> RetryPolicy<T>(SessionEventArgs? sessionOverride) where T : Exception
    {
        var attempts = sessionOverride?.NetworkFailureRetryAttempts ?? NetworkFailureRetryAttempts;
        if (sessionOverride?.Extras?.Retry is { Attempts: > 0 } retry)
        {
            attempts = Math.Max(attempts, retry.Attempts);
        }

        var policy = new RetryPolicy<T>(attempts, TcpConnectionFactory);
        if (sessionOverride?.Extras?.Retry is { Attempts: > 0 })
        {
            var session = sessionOverride;
            policy.BeforeRetry = () => ReverseProxySessionDispatch.TrySelectAlternate(this, session);
        }

        return policy;
    }

}
