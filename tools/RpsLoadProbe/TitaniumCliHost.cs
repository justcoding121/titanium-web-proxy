using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Spawns the shipped <c>titanium run -c twp.yaml</c> daemon as an external process
/// (same shape as <see cref="NginxHost"/>) for product-defaults edition arms.
/// </summary>
internal sealed class TitaniumCliHost : IDisposable, IProxyChildProcess
{
    public const string ControlPlaneSharedSecret = "changeme";
    public const string JwtAuthorityHost = "http://127.0.0.1";

    internal const string Tls13CipherSuite = "TLS_AES_128_GCM_SHA256";
    internal const string Tls12CipherSuite = "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256";

    /// <summary>
    ///     <c>1</c> from <c>--managed-stack</c>, <c>0</c> from <c>--platform-stack</c>. Both hosts read it.
    ///     This one passes the product flag to <c>titanium run</c>, and <see cref="TwpProxyHost"/> sets
    ///     <c>UseManagedTlsStack</c> and <c>UseManagedQuicStack</c> before the library proxy starts.
    ///     Unset leaves the product default (managed stacks on).
    /// </summary>
    public const string ManagedStackEnvironmentVariable = "TWP_RPS_MANAGED_STACK";

    /// <summary>True when the probe was started with <c>--managed-stack</c>.</summary>
    public static bool ManagedStackRequested =>
        string.Equals(Environment.GetEnvironmentVariable(ManagedStackEnvironmentVariable), "1", StringComparison.Ordinal);

    /// <summary>True when the probe was started with <c>--platform-stack</c>.</summary>
    public static bool PlatformStackRequested =>
        string.Equals(Environment.GetEnvironmentVariable(ManagedStackEnvironmentVariable), "0", StringComparison.Ordinal);

    /// <summary>
    ///     <c>Auto</c>, <c>Epoll</c>, <c>IoUring</c>, or <c>NetworkStream</c> from <c>--linux-transport</c>.
    ///     Library arms assign <c>ProxyServer.LinuxTransport</c>. CLI arms pass <c>--linux-transport</c>.
    ///     Unset leaves <c>Auto</c>.
    /// </summary>
    public const string LinuxTransportEnvironmentVariable = "TWP_RPS_LINUX_TRANSPORT";

    /// <summary>
    ///     The probe's Linux transport override, or <see langword="null"/> when the product default applies.
    /// </summary>
    public static LinuxTransportMode? ResolveLinuxTransport()
    {
        var raw = Environment.GetEnvironmentVariable(LinuxTransportEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Enum.TryParse(raw.Trim(), ignoreCase: true, out LinuxTransportMode mode))
        {
            throw new InvalidOperationException(
                LinuxTransportEnvironmentVariable + " must be Auto, Epoll, IoUring, or NetworkStream.");
        }

        return mode;
    }

    /// <summary>Set to <c>1</c> by <c>--tls12</c>. The proxy and the load generator then use TLS 1.2.</summary>
    public const string Tls12EnvironmentVariable = "TWP_RPS_TLS12";

    /// <summary>True when the probe was started with <c>--tls12</c> or <c>TWP_RPS_TLS12=1</c>.</summary>
    public static bool Tls12Requested =>
        string.Equals(Environment.GetEnvironmentVariable(Tls12EnvironmentVariable), "1", StringComparison.Ordinal);

    /// <summary>
    ///     TLS 1.2 when requested. macOS Secure Transport cannot complete a TLS 1.3-only handshake for this
    ///     probe, so macOS offers TLS 1.2 and TLS 1.3. Linux and Windows stay on TLS 1.3.
    /// </summary>
    public static SslProtocols ProbeSslProtocol =>
        ProbeSslProtocolFor(Tls12Requested, OperatingSystem.IsMacOS());

    /// <summary>
    ///     Protocol set for a probe client leg. macOS Secure Transport cannot complete a TLS 1.3-only
    ///     handshake, so macOS offers TLS 1.2 and TLS 1.3; Linux and Windows stay on TLS 1.3.
    /// </summary>
    internal static SslProtocols ProbeSslProtocolFor(bool tls12, bool isMacOs) =>
        tls12
            ? SslProtocols.Tls12
            : isMacOs
                ? SslProtocols.Tls12 | SslProtocols.Tls13
                : SslProtocols.Tls13;

    /// <summary>
    ///     <c>DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK</c>: <c>1</c> selects the Network.framework
    ///     SslStream backend on macOS, <c>0</c> keeps Secure Transport. Windows and Linux ignore it.
    /// </summary>
    public const string NetworkFrameworkEnvironmentVariable = "DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK";

    /// <summary>
    ///     Protocol list the origin child serves on its TLS listener, shared by every proxy arm so a row
    ///     compares proxies against one origin configuration rather than one per family.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         On macOS this is TLS 1.2, because the origin runs on Secure Transport: Kestrel on
    ///         Network.framework cannot serve concurrent handshakes and can abort the process in
    ///         <c>SafeDeleteNwContext</c> on a TCP RST (dotnet/runtime#138774), which took every
    ///         <c>h2tls-h2tls</c> and <c>h2tls-h2tls-lossy</c> row on a Mac to 0 RPS at 100% errors for
    ///         Titanium, HAProxy, and YARP alike. Secure Transport has no TLS 1.3, so the listener pins the
    ///         one version that backend actually serves.
    ///     </para>
    ///     <para>
    ///         The client leg is a separate choice (<see cref="ProbeSslProtocol"/>), so those rows still
    ///         measure a TLS 1.3 handshake on the connection the load generator opens. The origin leg is the
    ///         one that collapsed.
    ///     </para>
    ///     <para>
    ///         Native peers raise their own upstream minimum to match through
    ///         <see cref="OriginIsTls12Only"/>: <see cref="HaproxyHost"/> and <see cref="EnvoyHost"/> write
    ///         it into <c>ssl-default-server-options</c> and <c>UpstreamTlsContext</c>, and nginx's
    ///         <c>proxy_ssl</c> defaults already accept 1.2.
    ///     </para>
    ///     <para>
    ///         <see cref="MacOsOriginNetworkFramework"/> is the single escape hatch: it puts the origin back
    ///         on Network.framework, so the listener has to offer TLS 1.3 again. That is how a .NET preview
    ///         claiming to fix the upstream issue gets re-tested.
    ///     </para>
    /// </remarks>
    public static SslProtocols OriginSslProtocol =>
        Tls12Requested
            ? SslProtocols.Tls12
            : !OperatingSystem.IsMacOS()
                ? SslProtocols.Tls13
                : MacOsOriginNetworkFramework
                    ? SslProtocols.Tls12 | SslProtocols.Tls13
                    : SslProtocols.Tls12;

    /// <summary>
    ///     <c>TWP_RPS_ALLOW_MACOS_TLS13=1</c>: keep the macOS TCP TLS rows in the arm list. It is arm
    ///     selection only; the origin backend is <see cref="MacOsOriginNetworkFramework"/>.
    /// </summary>
    public static bool MacOsTls13Allowed => IsEnvTrue("TWP_RPS_ALLOW_MACOS_TLS13");

    /// <summary>
    ///     <c>TWP_RPS_MACOS_ORIGIN_NETWORKFRAMEWORK=1</c>: let the macOS origin child keep the inherited
    ///     Network.framework SslStream backend instead of being forced onto Secure Transport.
    /// </summary>
    /// <remarks>
    ///     This is the escape hatch for re-testing a .NET preview that fixes
    ///     <see href="https://github.com/dotnet/runtime/issues/138774">dotnet/runtime#138774</see>, and it
    ///     only makes sense together with <see cref="MacOsTls13Allowed"/>. Until then the origin stays on
    ///     Secure Transport, because that backend is what sustains concurrent H2-TLS handshakes.
    /// </remarks>
    public static bool MacOsOriginNetworkFramework =>
        OperatingSystem.IsMacOS() && IsEnvTrue("TWP_RPS_MACOS_ORIGIN_NETWORKFRAMEWORK");

    private static bool IsEnvTrue(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value) && value.Trim() is "1" or "true" or "True";
    }

    /// <summary>
    ///     True when <see cref="OriginSslProtocol"/> cannot negotiate TLS 1.3, so an upstream TLS policy
    ///     written for the Linux and Windows origin would fail the handshake against this one.
    /// </summary>
    public static bool OriginIsTls12Only => (OriginSslProtocol & SslProtocols.Tls13) == 0;

    private readonly Process process;
    private readonly string workDir;
    private readonly StringBuilder stdout = new();
    private readonly StringBuilder stderr = new();
    private readonly object gate = new();
    private readonly HttpListener? jwksListener;
    private readonly CancellationTokenSource? jwksCts;
    private readonly IAsyncDisposable? secondOrigin;
    private readonly RSA? jwtRsa;
    private readonly ReadinessProbeKind probeKind;

    public int Port { get; }
    public string ListenUrl { get; }
    public int? ProcessId => process.HasExited ? null : process.Id;
    public int? ChildProxyProcessId => ProcessId;
    public string? ControlPlaneUrl { get; }
    public string? DashboardUrl { get; }
    public string? AuthorizationBearer { get; }
    public string? DiscoveryFilePath { get; }
    public int? SecondOriginHttpPort { get; }

    private TitaniumCliHost(
        Process process,
        string workDir,
        int port,
        string listenUrl,
        string? controlPlaneUrl,
        string? dashboardUrl,
        string? authorizationBearer,
        string? discoveryFilePath,
        HttpListener? jwksListener,
        CancellationTokenSource? jwksCts,
        RSA? jwtRsa,
        IAsyncDisposable? secondOrigin,
        int? secondOriginHttpPort,
        ReadinessProbeKind probeKind)
    {
        this.process = process;
        this.workDir = workDir;
        Port = port;
        ListenUrl = listenUrl;
        ControlPlaneUrl = controlPlaneUrl;
        DashboardUrl = dashboardUrl;
        AuthorizationBearer = authorizationBearer;
        DiscoveryFilePath = discoveryFilePath;
        this.jwksListener = jwksListener;
        this.jwksCts = jwksCts;
        this.jwtRsa = jwtRsa;
        this.secondOrigin = secondOrigin;
        SecondOriginHttpPort = secondOriginHttpPort;
        this.probeKind = probeKind;
    }

    /// <summary>How the probe decides the daemon bound its listener.</summary>
    public enum ReadinessProbeKind
    {
        /// <summary>An ordinary HTTP GET that must answer 2xx-4xx.</summary>
        Http,

        /// <summary>A completed TCP handshake; used by listeners with no plain HTTP surface.</summary>
        TcpConnect
    }

    public enum CliArmKind
    {
        ForwardHost,
        ForwardHostTls,
        SingleRoute,
        PlusBase,
        PlusCache,
        InterceptTransform,
        PlusWaf,
        /// <summary>Plus WAF screening on (<c>waf.mode=detect</c>), no denyPaths — session-path cost.</summary>
        PlusWafScreen,
        PlusCidr,
        PlusJwt,
        PlusRateLimit,
        PlusFleetRateLimit,
        /// <summary>Plus base + advisory manager agent pointing at an unreachable manager (loop cost only).</summary>
        PlusManagerAgent,
        PlusResilience,
        PlusDiscoveryFile,
        PlusMetricsScrape,
        PlusCacheHit,
        PlusCors,
        PlusCircuit,
        PlusRetry,
        StaticFiles,
        Logging,
        LbLeastTime,
        DialectTwp,
        Policies,
        Mirror,
        ClusterClient,
        StatusRetry,
        ConnCap,
        ExtAuth,

        /// <summary>Route middleware: a Lua plugin whose request-headers phase does nothing (the call cost alone).</summary>
        ScriptLuaNoop,

        /// <summary>Route middleware: a Lua plugin that sets one request header.</summary>
        ScriptLuaHeader,

        /// <summary>Route middleware: a proxy-wasm module that continues every request.</summary>
        ScriptWasmNoop,

        /// <summary>Baseline for <see cref="ScriptLuaSlowUpstream"/>: the slow origin, no script.</summary>
        SlowUpstream,

        /// <summary>A no-op Lua plugin in front of the slow origin; latency must stay flat (N6).</summary>
        ScriptLuaSlowUpstream,

        /// <summary>One route of fifty carries a Lua plugin; the load hits a plugin-free route (B3 cliff).</summary>
        ScriptOneInFifty,

        /// <summary>Route middleware: .NET <c>PassthroughPlugin</c> that only calls <c>next</c>.</summary>
        PluginDotNetNoop,

        /// <summary>TLS-terminating reverse with <c>enableHttp2</c> so the client leg negotiates H2.</summary>
        ForwardHostHttp2,

        /// <summary>TLS-terminating reverse with <c>enableHttp3</c> so the client leg can negotiate H3.</summary>
        ForwardHostHttp3,

        /// <summary>TLS-terminating reverse that requires a client certificate (mTLS).</summary>
        MutualTls,

        /// <summary>TLS-terminating reverse with Plus JWT authentication and an in-memory rate limit.</summary>
        PlusJwtRateLimit,

        /// <summary>TLS-terminating reverse that writes a JSON access-log line per request.</summary>
        AccessLogJson,

        /// <summary>Cleartext explicit listener: opaque HTTP/1.1 <c>CONNECT</c> tunnelling only.</summary>
        ConnectTunnel,

        /// <summary>Cleartext SOCKS5 listener: opaque <c>CONNECT</c> tunnelling only.</summary>
        Socks5Tunnel,

        /// <summary>MASQUE <c>CONNECT-UDP</c> listener (RFC 9298 capsules).</summary>
        MasqueConnectUdp,

        /// <summary>Cleartext reverse that dials the origin through a loopback explicit HTTP hop.</summary>
        UpstreamChainHttp1,

        /// <summary>
        /// TLS-terminating reverse with <c>server.enable100ContinueBehaviour</c> on, so the interim
        /// <c>100 Continue</c> is forwarded instead of the body being drained first.
        /// </summary>
        ForwardHostTlsStrict100
    }

    /// <summary>Per-request delay of the slow origin used by the slow-upstream arms.</summary>
    public const int SlowUpstreamDelayMs = 20;

    /// <summary>
    /// <c>1</c> makes the proxy satisfy <c>Expect: 100-continue</c> strictly: the interim response is
    /// forwarded instead of the body being drained first. The probe sets it for the
    /// <c>expect-100-continue</c> arm only, because that arm *is* the strict handshake — with the
    /// product default a client waits for a <c>100</c> the proxy will not send until the body
    /// arrives, so every sample pays the client's fallback timeout and the arm measures the timeout.
    /// </summary>
    public const string Strict100ContinueEnvironmentVariable = "TWP_RPS_STRICT_100_CONTINUE";

    /// <summary>Routes in the <see cref="CliArmKind.ScriptOneInFifty"/> table.</summary>
    internal const int OneInFiftyRouteCount = 50;

    public static bool IsScriptArm(CliArmKind kind) => kind is
        CliArmKind.ScriptLuaNoop or CliArmKind.ScriptLuaHeader or CliArmKind.ScriptWasmNoop
        or CliArmKind.ScriptLuaSlowUpstream or CliArmKind.ScriptOneInFifty;

    public static bool UsesSlowOrigin(CliArmKind kind) => kind is CliArmKind.SlowUpstream or CliArmKind.ScriptLuaSlowUpstream;

    public static bool NeedsPlusDll(CliArmKind kind) => kind is
        CliArmKind.PlusBase or CliArmKind.PlusCache or CliArmKind.PlusWaf or CliArmKind.PlusWafScreen
        or CliArmKind.PlusCidr
        or CliArmKind.PlusJwt or CliArmKind.PlusRateLimit or CliArmKind.PlusFleetRateLimit
        or CliArmKind.PlusJwtRateLimit
        or CliArmKind.PlusManagerAgent
        or CliArmKind.PlusResilience
        or CliArmKind.PlusDiscoveryFile or CliArmKind.PlusMetricsScrape or CliArmKind.PlusCacheHit
        or CliArmKind.PlusCors or CliArmKind.PlusCircuit or CliArmKind.PlusRetry;

    private static void SetCliDefault(ProcessStartInfo psi, string name, string value)
    {
        if (!psi.Environment.TryGetValue(name, out var existing) || string.IsNullOrEmpty(existing))
            psi.Environment[name] = value;
    }

    /// <summary>Adds <paramref name="directory"/> in front of a colon-separated dyld search path.</summary>
    internal static string PrependDyldFallback(string? existing, string directory)
    {
        var dir = directory.TrimEnd('/');
        if (string.IsNullOrEmpty(existing))
            return dir;
        var parts = existing.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(p => string.Equals(p.TrimEnd('/'), dir, StringComparison.Ordinal)))
            return existing;
        return dir + ":" + existing;
    }

    public static bool NeedsControlPlane(CliArmKind kind) => NeedsPlusDll(kind);

    public static bool NeedsJsonConfig(CliArmKind kind) => kind is
        CliArmKind.SingleRoute or CliArmKind.InterceptTransform or CliArmKind.PlusResilience
        or CliArmKind.PlusDiscoveryFile or CliArmKind.LbLeastTime
        or CliArmKind.Policies or CliArmKind.PlusFleetRateLimit or CliArmKind.Mirror or CliArmKind.ClusterClient
        or CliArmKind.StatusRetry or CliArmKind.ConnCap or CliArmKind.ExtAuth
        or CliArmKind.ScriptLuaNoop or CliArmKind.ScriptLuaHeader or CliArmKind.ScriptWasmNoop
        or CliArmKind.SlowUpstream or CliArmKind.ScriptLuaSlowUpstream or CliArmKind.ScriptOneInFifty
        or CliArmKind.PluginDotNetNoop;

    /// <summary>Arm kinds that terminate tunnel traffic and therefore need no HTTP origin.</summary>
    public static bool IsTunnelArm(CliArmKind kind) =>
        kind is CliArmKind.ConnectTunnel or CliArmKind.Socks5Tunnel or CliArmKind.MasqueConnectUdp;

    /// <summary>
    /// Arm kinds whose listener has no plain-HTTP readiness surface: opaque tunnel listeners, and the
    /// mTLS listener, whose handshake refuses the probe client (it presents no certificate).
    /// </summary>
    public static bool NeedsTcpReadinessProbe(CliArmKind kind) =>
        IsTunnelArm(kind) || kind is CliArmKind.MutualTls;

    /// <summary>Arm kinds that validate a bearer JWT against a probe-minted JWKS document.</summary>
    public static bool NeedsJwt(CliArmKind kind) =>
        kind is CliArmKind.PlusJwt or CliArmKind.PlusJwtRateLimit;

    /// <summary>
    ///     Arm kinds that re-encrypt to an HTTPS origin instead of terminating TLS onto a cleartext
    ///     one. Only HTTP/2 needs it: the shipped CLI offers <c>h2</c> to a client after it has seen an
    ///     <c>h2</c> ALPN answer from the origin, which an HTTP/1-only origin never gives.
    /// </summary>
    public static bool ForwardHttpsOrigin(CliArmKind kind) => kind is CliArmKind.ForwardHostHttp2;

    public static async Task<TitaniumCliHost> StartAsync(int originHttpPort, CliArmKind kind,
        CancellationToken cancellationToken = default, int? tunnelAllowedPort = null,
        int? originHttpsPort = null, int? upstreamHttpProxyPort = null)
    {
        var cliDir = LocateCliDirectory();
        var cliDll = Path.Combine(cliDir, "titanium.dll");
        if (!File.Exists(cliDll))
        {
            throw new FileNotFoundException(
                "titanium.dll not found. Build/publish Titanium.Cli (Release) before edition arms.",
                cliDll);
        }

        if (NeedsPlusDll(kind))
            EnsurePlusDllBesideCli(cliDir);

        var port = GetFreeTcpPort();
        var controlPlanePort = NeedsControlPlane(kind) ? GetFreeTcpPort() : 0;
        var dashboardPort = NeedsControlPlane(kind) ? GetFreeTcpPort() : 0;
        var workDir = Path.Combine(Path.GetTempPath(), "twp-rps-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        HttpListener? jwksListener = null;
        CancellationTokenSource? jwksCts = null;
        RSA? jwtRsa = null;
        string? bearer = null;
        string? discoveryFile = null;
        IAsyncDisposable? secondOrigin = null;
        int? secondOriginPort = null;

        if (NeedsJwt(kind))
        {
            jwtRsa = RSA.Create(2048);
            (jwksListener, var jwksPort) = StartJwksListenerOrRetry();
            var authority = $"{JwtAuthorityHost}:{jwksPort}";
            var jwksUrl = $"{authority}/jwks.json";
            var kid = "rps-editions";
            // Mint + JWKS JSON before ServeJwksLoopAsync — Windows BCrypt RSA is not safe for
            // concurrent SignData/ExportParameters (SafeBCryptKeyHandle disposed / bad signatures).
            bearer = MintRs256Jwt(jwtRsa, authority, kid);
            var jwksJson = BuildJwksJson(jwtRsa, kid);
            jwksCts = new CancellationTokenSource();
            _ = Task.Run(() => ServeJwksLoopAsync(jwksListener, jwksJson, jwksCts.Token), jwksCts.Token);
            await File.WriteAllTextAsync(
                Path.Combine(workDir, "jwt-meta.txt"),
                $"{authority}\n{jwksUrl}",
                cancellationToken);
        }

        if (kind == CliArmKind.LbLeastTime)
        {
            var origin2 = await OriginServer.StartAsync(new OriginListenOptions
            {
                EnableHttp = true,
                EnableHttps = false,
                ResponseBytes = WorkloadOptions.TinyJsonBytes
            }, cancellationToken);
            secondOrigin = origin2;
            secondOriginPort = origin2.HttpPort;
        }

        // The slow arms front their own origin so the shared origin stays fast for every other arm.
        var upstreamPort = originHttpPort;
        // A re-encrypting arm connects to the HTTPS origin; the cleartext port may not even exist
        // for its origin recipe (HttpsOnly starts no HTTP listener at all).
        if (ForwardHttpsOrigin(kind))
        {
            if (originHttpsPort is not > 0)
            {
                throw new ArgumentException(
                    $"{kind} re-encrypts to an HTTPS origin and needs its port (originHttpsPort).");
            }

            upstreamPort = originHttpsPort.Value;
        }
        if (UsesSlowOrigin(kind))
        {
            var slow = await OriginServer.StartAsync(new OriginListenOptions
            {
                EnableHttp = true,
                EnableHttps = false,
                ResponseBytes = WorkloadOptions.TinyJsonBytes,
                ResponseDelayMs = SlowUpstreamDelayMs
            }, cancellationToken);
            secondOrigin = slow;
            upstreamPort = slow.HttpPort;
        }

        string? scriptPath = null;
        if (IsScriptArm(kind))
            scriptPath = await WriteScriptFileAsync(workDir, kind, cancellationToken);

        string? pluginAssemblyPath = null;
        if (kind == CliArmKind.PluginDotNetNoop)
            pluginAssemblyPath = StageDotNetPluginAssembly(workDir);

        if (kind == CliArmKind.PlusDiscoveryFile)
        {
            discoveryFile = Path.Combine(workDir, "discovery-clusters.json");
            await File.WriteAllTextAsync(discoveryFile, BuildDiscoveryClustersJson(originHttpPort, "d1"),
                cancellationToken);
        }

        string configPath;
        if (kind == CliArmKind.DialectTwp)
        {
            configPath = Path.Combine(workDir, "sites.twp");
            await File.WriteAllTextAsync(configPath, BuildSiteFile(port, originHttpPort), Encoding.UTF8,
                cancellationToken);
        }
        else if (NeedsJsonConfig(kind))
        {
            configPath = Path.Combine(workDir, "twp.json");
            await File.WriteAllTextAsync(configPath,
                BuildJson(kind, port, upstreamPort, controlPlanePort, secondOriginPort, discoveryFile,
                    dashboardPort, scriptPath, pluginAssemblyPath),
                Encoding.UTF8, cancellationToken);
        }
        else
        {
            configPath = Path.Combine(workDir, "twp.yaml");
            string? jwtAuthority = null;
            string? jwksUrl = null;
            if (NeedsJwt(kind))
            {
                var meta = (await File.ReadAllTextAsync(Path.Combine(workDir, "jwt-meta.txt"), cancellationToken))
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                jwtAuthority = meta[0];
                jwksUrl = meta[1];
            }

            string? staticRoot = null;
            if (kind == CliArmKind.StaticFiles)
            {
                staticRoot = Path.Combine(workDir, "www");
                Directory.CreateDirectory(staticRoot);
                await File.WriteAllTextAsync(Path.Combine(staticRoot, "index.html"),
                    "<html><body>ok</body></html>", cancellationToken);
            }

            string? logFile = null;
            if (kind == CliArmKind.Logging)
            {
                logFile = Path.Combine(workDir, "twp-rps.log");
            }

            string? managerTokenFile = null;
            if (kind == CliArmKind.PlusManagerAgent)
            {
                managerTokenFile = Path.Combine(workDir, "manager-agent.token");
                await File.WriteAllTextAsync(managerTokenFile, "rps-agent-token", cancellationToken);
            }

            var accessLogPath = kind == CliArmKind.AccessLogJson ? AccessLogPath(workDir) : null;
            // A re-encrypting arm points at the HTTPS origin port; every other arm keeps the cleartext one.
            var forwardPortForConfig = ForwardHttpsOrigin(kind) ? originHttpsPort!.Value : originHttpPort;
            await File.WriteAllTextAsync(configPath,
                BuildYaml(kind, port, forwardPortForConfig, controlPlanePort, jwtAuthority, jwksUrl, staticRoot, logFile,
                    dashboardPort, managerTokenFile, tunnelAllowedPort, accessLogPath, ForwardHttpsOrigin(kind),
                    upstreamHttpProxyPort),
                Encoding.UTF8, cancellationToken);
        }

        // A tunnel listener publishes a raw port; https only for the TLS-terminating MASQUE family.
        var listenScheme = kind is CliArmKind.ForwardHostTls or CliArmKind.ForwardHostHttp2
            or CliArmKind.ForwardHostHttp3 or CliArmKind.MutualTls or CliArmKind.PlusJwtRateLimit
            or CliArmKind.MasqueConnectUdp or CliArmKind.ForwardHostTlsStrict100
            ? "https"
            : "http";
        var listenUrl = $"{listenScheme}://127.0.0.1:{port}/";
        var controlPlaneUrl = controlPlanePort > 0 ? $"http://127.0.0.1:{controlPlanePort}/" : null;
        var dashboardUrl = dashboardPort > 0 ? $"http://127.0.0.1:{dashboardPort}/" : null;

        // Prefer the apphost so the process name is `titanium` (soak RSS/FD sampler and operators
        // look for that). Fall back to `dotnet titanium.dll` when the apphost is missing.
        var apphost = Path.Combine(cliDir, OperatingSystem.IsWindows() ? "titanium.exe" : "titanium");
        var psi = new ProcessStartInfo
        {
            FileName = File.Exists(apphost) ? apphost : "dotnet",
            WorkingDirectory = cliDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        if (!File.Exists(apphost))
            psi.ArgumentList.Add(cliDll);
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(configPath);
        // An explicit probe choice wins over the file. Unset leaves the product default (managed on).
        var fipsMode = FipsModeOption.FromEnvironment();
        if (FipsModeOption.ForcesPlatformStack(fipsMode))
        {
            psi.ArgumentList.Add("--managed-stack=false");
        }
        else if (FipsModeOption.ForcesManagedStack(fipsMode))
        {
            psi.ArgumentList.Add("--managed-stack");
            psi.Environment["TITANIUM_MANAGED_STACK_FIPS_OVERRIDE"] = "1";
        }
        else if (PlatformStackRequested)
        {
            psi.ArgumentList.Add("--managed-stack=false");
        }
        else if (ManagedStackRequested)
        {
            psi.ArgumentList.Add("--managed-stack");
        }
        if (ResolveLinuxTransport() is { } linuxTransport)
        {
            psi.ArgumentList.Add("--linux-transport");
            psi.ArgumentList.Add(linuxTransport.ToString());
        }
        if (NeedsPlusDll(kind))
            psi.Environment["TITANIUM_PLUS_ALLOW_DEV_SECRET"] = "1";
        if (OperatingSystem.IsMacOS())
        {
            SetCliDefault(psi, "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS", "1");
            SetCliDefault(psi, "DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT", "1");
            SetCliDefault(psi, "DOTNET_ThreadPool_UnfairSemaphoreSpinLimit", "0");
            // Let dyld find the app-local libmsquic.dylib without the CLI re-launching itself
            // (Http3NativeBootstrap.EnsureAppLocalMsQuicVisible), which would leave a waiting
            // parent process in the measured tree.
            psi.Environment.TryGetValue("DYLD_FALLBACK_LIBRARY_PATH", out var existingDyldFallback);
            psi.Environment["DYLD_FALLBACK_LIBRARY_PATH"] = PrependDyldFallback(existingDyldFallback, cliDir);
        }

        var process = Process.Start(psi)
                      ?? throw new InvalidOperationException("Failed to start titanium CLI.");

        var host = new TitaniumCliHost(process, workDir, port, listenUrl, controlPlaneUrl, dashboardUrl, bearer,
            discoveryFile, jwksListener, jwksCts, jwtRsa, secondOrigin, secondOriginPort,
            NeedsTcpReadinessProbe(kind) ? ReadinessProbeKind.TcpConnect : ReadinessProbeKind.Http);
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (host.gate) host.stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (host.gate) host.stderr.AppendLine(e.Data);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await host.WaitForReadyAsync(TimeSpan.FromSeconds(45), cancellationToken);
        }
        catch
        {
            string boot;
            lock (host.gate) boot = host.stdout.ToString() + host.stderr.ToString();
            ProbeLog.Error($"  titanium CLI failed. output:\n{boot}");
            host.Dispose();
            throw;
        }

        return host;
    }

    /// <summary>Rewrite discovery file mid-ramp with an equivalent healthy destination (same origin).</summary>
    public static void RewriteDiscoveryFile(string path, int originHttpPort)
    {
        File.WriteAllText(path, BuildDiscoveryClustersJson(originHttpPort, "d1-rewrite"));
    }

    public static string BuildDiscoveryClustersJson(int originHttpPort, string destinationId) =>
        $$"""
        {"clusters":[{"id":"c1","algorithm":"RoundRobin","destinations":[{"id":"{{destinationId}}","address":"127.0.0.1","port":{{originHttpPort}}}]}]}
        """;

    private async Task WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        var sawRunning = false;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string outText;
            string errText;
            lock (gate)
            {
                outText = stdout.ToString();
                errText = stderr.ToString();
            }

            if (!sawRunning &&
                (outText.Contains("running", StringComparison.OrdinalIgnoreCase) ||
                 errText.Contains("running", StringComparison.OrdinalIgnoreCase)))
                sawRunning = true;

            if (sawRunning && await TryListenProbeAsync(cancellationToken))
            {
                // Short settle so Plus/dashboard JIT is not billed to the first measure step
                // (macos-15-intel editions were failing validate as "missing arm" when c=64 p99
                // missed the 50ms SLO after a cold start).
                await SettleListenAsync(cancellationToken);
                return;
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"titanium CLI exited early ({process.ExitCode}). stdout={outText} stderr={errText}");
            }

            await Task.Delay(100, cancellationToken);
        }

        string finalOut;
        string finalErr;
        lock (gate)
        {
            finalOut = stdout.ToString();
            finalErr = stderr.ToString();
        }

        throw new TimeoutException(
            $"Timed out waiting for titanium CLI ready. stdout={finalOut} stderr={finalErr}");
    }

    private async Task<bool> TryListenProbeAsync(CancellationToken cancellationToken)
    {
        if (probeKind == ReadinessProbeKind.TcpConnect)
            return await TryTcpProbeAsync(cancellationToken);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await client.GetAsync(ListenUrl, cts.Token);
            return (int)response.StatusCode is >= 200 and < 500;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Readiness for a listener with no HTTP surface (SOCKS5, or a MASQUE/`CONNECT` endpoint whose
    /// only accepted request is an extended CONNECT): a completed TCP handshake is the signal that
    /// the daemon bound its port.
    /// </summary>
    private async ValueTask<bool> TryTcpProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, Port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task SettleListenAsync(CancellationToken cancellationToken)
    {
        // A listener with no HTTP surface has nothing to warm; the TCP probe already succeeded.
        if (probeKind == ReadinessProbeKind.TcpConnect)
            return;
        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var response = await client.GetAsync(ListenUrl, cancellationToken);
                    _ = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                }
                catch
                {
                    // best-effort warm
                }

                await Task.Delay(50, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // settle is best-effort
        }
    }

    /// <summary>Lua source of the script arms. A function that returns nothing lets the request through.</summary>
    internal const string LuaNoopSource = "function on_request_headers(ctx) end\n";

    internal const string LuaHeaderSource =
        "function on_request_headers(ctx)\n  ctx.set_header(\"x-twp-rps-script\", \"1\")\nend\n";

    /// <summary>
    /// proxy-wasm 0.2.1 module with no imports that continues every request: the cost of entering a Wasmtime VM and
    /// leaving it, with no host call in between.
    /// </summary>
    internal const string WasmNoopSource = """
        (module
          (memory (export "memory") 2)
          (global $heap (mut i32) (i32.const 8192))
          (func (export "proxy_abi_version_0_2_1"))
          (func (export "proxy_on_memory_allocate") (param $size i32) (result i32)
            (local $p i32)
            (local.set $p (global.get $heap))
            (global.set $heap (i32.and (i32.add (i32.add (global.get $heap) (local.get $size)) (i32.const 7)) (i32.const -8)))
            (local.get $p))
          (func (export "proxy_on_context_create") (param i32 i32))
          (func (export "proxy_on_vm_start") (param i32 i32) (result i32) (i32.const 1))
          (func (export "proxy_on_configure") (param i32 i32) (result i32) (i32.const 1))
          (func (export "proxy_on_request_headers") (param i32 i32 i32) (result i32) (i32.const 0))
          (func (export "proxy_on_done") (param i32) (result i32) (i32.const 1))
          (func (export "proxy_on_delete") (param i32))
        )
        """;

    private static async Task<string> WriteScriptFileAsync(string workDir, CliArmKind kind,
        CancellationToken cancellationToken)
    {
        var (name, source) = kind switch
        {
            CliArmKind.ScriptLuaHeader => ("script.lua", LuaHeaderSource),
            CliArmKind.ScriptWasmNoop => ("script.wat", WasmNoopSource),
            _ => ("script.lua", LuaNoopSource)
        };
        var path = Path.Combine(workDir, name);
        // No BOM: Lua and the WAT parser both reject a leading U+FEFF.
        await File.WriteAllTextAsync(path, source, new UTF8Encoding(false), cancellationToken);
        return path;
    }

    private static string StageDotNetPluginAssembly(string workDir)
    {
        const string dllName = "Titanium.Web.Proxy.TestPlugins.dll";
        var src = Path.Combine(AppContext.BaseDirectory, dllName);
        if (!File.Exists(src))
        {
            throw new FileNotFoundException(
                $"{dllName} not found beside RpsLoadProbe. Build RpsLoadProbe (ProjectReference to TestPlugins) first.",
                src);
        }

        var dest = Path.Combine(workDir, dllName);
        File.Copy(src, dest, overwrite: true);
        return dest;
    }

    private static string PluginsJson(CliArmKind kind, string? scriptPath, string? pluginAssemblyPath)
    {
        if (kind == CliArmKind.PluginDotNetNoop)
        {
            if (pluginAssemblyPath is null)
                return "";
            var assembly = pluginAssemblyPath.Replace("\\", "/", StringComparison.Ordinal);
            return ", \"plugins\": [ { \"name\": \"noop\", \"kind\": \"dotnet\", \"assembly\": \"" + assembly +
                   "\", \"typeName\": \"Titanium.Web.Proxy.TestPlugins.PassthroughPlugin\", " +
                   "\"failMode\": \"closed\", \"timeoutMs\": 1000 } ]";
        }

        if (!IsScriptArm(kind) || scriptPath is null)
            return "";
        var engine = kind == CliArmKind.ScriptWasmNoop ? "wasm" : "lua";
        var file = scriptPath.Replace("\\", "/", StringComparison.Ordinal);
        return ", \"plugins\": [ { \"name\": \"script\", \"kind\": \"" + engine + "\", \"file\": \"" + file +
               "\", \"failMode\": \"closed\", \"timeoutMs\": 1000 } ]";
    }

    /// <summary>
    /// Route table of the one-in-fifty arm: route 1 carries the plugin on <c>/n/1</c>, routes 2..49 are plain prefixes,
    /// and the last route is the catch-all the load hits, so the plugin route is never the one that serves traffic.
    /// </summary>
    private static string OneInFiftyRoutes()
    {
        var sb = new StringBuilder();
        for (var i = 1; i < OneInFiftyRouteCount; i++)
        {
            if (sb.Length > 0) sb.Append(",\n");
            sb.Append($"{{ \"id\": \"n{i}\", \"clusterId\": \"c1\", \"order\": {i}, ");
            if (i == 1) sb.Append("\"middleware\": [ \"script\" ], ");
            sb.Append($"\"match\": {{ \"path\": \"/n/{i}\", \"pathKind\": \"Prefix\" }} }}");
        }

        sb.Append(",\n{ \"id\": \"r1\", \"clusterId\": \"c1\", \"order\": ").Append(OneInFiftyRouteCount)
            .Append(", \"match\": { \"path\": \"/\", \"pathKind\": \"Prefix\" } }");
        return sb.ToString();
    }

    internal static string BuildSiteFile(int listenPort, int originPort) =>
        // forward before listen so SiteFileReader applies pending ForwardHost on listen create.
        $"forward 127.0.0.1:{originPort}\nlisten 127.0.0.1:{listenPort}\n";

    internal static string BuildJson(CliArmKind kind, int listenPort, int originPort, int controlPlanePort = 0,
        int? secondOriginPort = null, string? discoveryFile = null, int dashboardPort = 0, string? scriptPath = null,
        string? pluginAssemblyPath = null)
    {
        var algorithm = kind == CliArmKind.LbLeastTime ? "LeastTime" : "RoundRobin";
        var destinations = kind == CliArmKind.LbLeastTime && secondOriginPort is int p2
            ? $$"""
                      { "id": "d1", "address": "127.0.0.1", "port": {{originPort}} },
                      { "id": "d2", "address": "127.0.0.1", "port": {{p2}} }
                """
            : $$"""
                      { "id": "d1", "address": "127.0.0.1", "port": {{originPort}} }
                """;

        var routeExtras = kind switch
        {
            CliArmKind.InterceptTransform =>
                "\"transforms\": [ { \"kind\": \"RequestHeaderSet\", \"parameters\": { \"name\": \"x-twp-rps-probe\", \"value\": \"1\" } } ],",
            CliArmKind.Policies or CliArmKind.PlusFleetRateLimit => "\"policies\": [ \"limit\" ],",
            CliArmKind.ExtAuth => "\"policies\": [ \"auth\" ],",
            CliArmKind.Mirror => "\"mirror\": { \"clusterId\": \"mirror\", \"samplePercent\": 100 },",
            CliArmKind.StatusRetry => "\"retry\": { \"attempts\": 1 },",
            CliArmKind.ScriptLuaNoop or CliArmKind.ScriptLuaHeader or CliArmKind.ScriptWasmNoop
                or CliArmKind.ScriptLuaSlowUpstream => "\"middleware\": [ \"script\" ],",
            CliArmKind.PluginDotNetNoop => "\"middleware\": [ \"noop\" ],",
            _ => "",
        };
        var routeBody =
            "\"id\": \"r1\",\n" +
            "\"clusterId\": \"c1\",\n" +
            "\"order\": 1,\n" +
            (routeExtras.Length == 0 ? "" : routeExtras + "\n") +
            "\"match\": { \"path\": \"/\", \"pathKind\": \"Prefix\" }";
        var routesJson = kind == CliArmKind.ScriptOneInFifty ? OneInFiftyRoutes() : "{\n" + routeBody + "\n}";
        var pluginsBlockJson = PluginsJson(kind, scriptPath, pluginAssemblyPath);
        var httpClient = kind switch
        {
            CliArmKind.ClusterClient =>
                "\"httpClient\": { \"maxConnectionsPerServer\": 64, \"connectTimeout\": \"00:00:02\" },",
            CliArmKind.ConnCap =>
                "\"httpClient\": { \"maxConnectionsPerServer\": 32 },",
            _ => "",
        };
        var mirrorCluster = kind == CliArmKind.Mirror
            ? ", { \"id\": \"mirror\", \"destinations\": [ { \"id\": \"m1\", \"address\": \"127.0.0.1\", \"port\": " + originPort + " } ] }"
            : "";
        // extAuth reuses the origin as the authorization service: every GET answers 200, so each request allows.
        var policiesBlock = kind switch
        {
            CliArmKind.Policies =>
                ", \"policies\": [ { \"name\": \"limit\", \"kind\": \"rateLimit\", \"limit\": 10000000, \"windowSeconds\": 60 } ]",
            // Fleet path with no Redis: fleetFailMode local measures lease-path overhead without a store.
            CliArmKind.PlusFleetRateLimit =>
                ", \"policies\": [ { \"name\": \"limit\", \"kind\": \"rateLimit\", \"limit\": 10000000, \"windowSeconds\": 60, \"scope\": \"fleet\", \"fleetFailMode\": \"local\", \"algorithm\": \"tokenBucket\", \"burst\": 10000000 } ]",
            CliArmKind.ExtAuth =>
                ", \"policies\": [ { \"name\": \"auth\", \"kind\": \"extAuth\", \"url\": \"http://127.0.0.1:" + originPort + "/auth\" } ]",
            _ => "",
        };

        var plusBlock = "";
        if (kind is CliArmKind.PlusResilience or CliArmKind.PlusDiscoveryFile or CliArmKind.PlusFleetRateLimit)
        {
            var options = kind switch
            {
                CliArmKind.PlusResilience => """
                      "resilience.activeHealth": "true",
                      "resilience.intervalMs": "500",
                      "resilience.path": "/",
                      "resilience.unhealthyThreshold": "10"
                    """,
                CliArmKind.PlusDiscoveryFile => $$"""
                      "discovery.mode": "file",
                      "discovery.file": "{{(discoveryFile ?? "").Replace("\\", "/", StringComparison.Ordinal)}}"
                    """,
                // No state.redis: fleet store stays off; Core applies local fail-mode at the high ceiling.
                _ => """
                      "state.mode": "memory",
                      "state.rateLimitPerMinute": "10000000"
                    """,
            };
            var dashJson = dashboardPort > 0
                ? $",\n                  \"dashboardPort\": {dashboardPort}"
                : "";
            plusBlock = $$"""
              ,
              "plus": {
                "enabled": true,
                "controlPlane": {
                  "host": "127.0.0.1",
                  "port": {{controlPlanePort}}{{dashJson}},
                  "sharedSecret": "{{ControlPlaneSharedSecret}}"
                },
                "options": {
            {{options}}
                }
              }
            """;
        }

        return $$"""
            {
              "schemaVersion": "7.0",
              "logging": { "enabled": false, "enableConsole": false },
              "listeners": [
                {
                  "host": "127.0.0.1",
                  "port": {{listenPort}},
                  "decryptSsl": false,
                  "enableHttp2": false,
                  "forwardHost": "127.0.0.1",
                  "forwardPort": {{originPort}}
                }
              ],
              "routes": [
            {{routesJson}}
              ],
              "clusters": [
                {
                  "id": "c1",
                  "algorithm": "{{algorithm}}",
            {{httpClient}}      "destinations": [
            {{destinations}}
                  ]
                }
            {{mirrorCluster}}
              ]
            {{policiesBlock}}
            {{pluginsBlockJson}}
            {{plusBlock}}
            }
            """;
    }

    internal static string BuildYaml(CliArmKind kind, int listenPort, int originPort, int controlPlanePort,
        string? jwtAuthority = null, string? jwksUrl = null, string? staticRoot = null, string? logFile = null,
        int dashboardPort = 0, string? managerTokenFile = null, int? tunnelAllowedPort = null,
        string? accessLogPath = null, bool forwardHttps = false, int? upstreamHttpProxyPort = null)
    {
        var sb = new StringBuilder();
        var serverOpened = false;
        void OpenServer()
        {
            if (serverOpened)
                return;
            sb.AppendLine("server:");
            serverOpened = true;
        }

        sb.AppendLine("schemaVersion: \"7.0\"");

        if (kind == CliArmKind.Logging)
        {
            sb.AppendLine("logging:");
            sb.AppendLine("  enabled: true");
            sb.AppendLine("  minimumLevel: Information");
            sb.AppendLine("  enableConsole: false");
            sb.AppendLine("  enableFile: true");
            sb.AppendLine($"  filePath: \"{(logFile ?? "twp.log").Replace("\\", "/", StringComparison.Ordinal)}\"");
        }
        else
        {
            sb.AppendLine("logging:");
            sb.AppendLine("  enabled: false");
            sb.AppendLine("  enableConsole: false");
        }

        switch (kind)
        {
            case CliArmKind.ForwardHost:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                break;
            case CliArmKind.ForwardHostTls:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: true);
                OpenServer();
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                break;
            case CliArmKind.ForwardHostTlsStrict100:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: true);
                // Forward the origin's interim 100 rather than draining the body first; the arm
                // exists to measure the strict handshake, not the drain-then-answer path.
                OpenServer();
                sb.AppendLine("  enable100ContinueBehaviour: true");
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                break;
            case CliArmKind.StaticFiles:
                // Transparent + ForwardHost (unused when static handles /) so the listen path
                // matches other reverse arms; session path is forced by staticFiles.root.
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                sb.AppendLine("staticFiles:");
                sb.AppendLine($"  root: \"{(staticRoot ?? ".").Replace("\\", "/", StringComparison.Ordinal)}\"");
                sb.AppendLine("  enableGzip: false");
                break;
            case CliArmKind.Logging:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                break;
            case CliArmKind.PlusBase:
            case CliArmKind.PlusMetricsScrape:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, null, dashboardPort);
                break;
            case CliArmKind.PlusManagerAgent:
                // Advisory agent against a closed port: LiveLoops runs, no apply, request path stays Plus-base.
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["manager.url"] = "http://127.0.0.1:1",
                    ["manager.mode"] = "advisory",
                    ["manager.tokenFile"] = (managerTokenFile ?? "manager-agent.token")
                        .Replace("\\", "/", StringComparison.Ordinal),
                    ["manager.fleet"] = "1",
                    ["manager.nodeId"] = "rps-node",
                    ["manager.applyDebounceMs"] = "250",
                }, dashboardPort);
                break;
            case CliArmKind.PlusCache:
            case CliArmKind.PlusCacheHit:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["cache.enable"] = "true"
                }, dashboardPort);
                break;
            case CliArmKind.PlusCors:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["cors.enabled"] = "true",
                    ["cors.allowOrigin"] = "*"
                }, dashboardPort);
                break;
            case CliArmKind.PlusCircuit:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["resilience.circuit.enabled"] = "true"
                }, dashboardPort);
                break;
            case CliArmKind.PlusRetry:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["resilience.retry.idempotentAttempts"] = "1"
                }, dashboardPort);
                break;
            case CliArmKind.PlusWaf:
                // Deny-list only: pin mode=off so product default detect does not force the session path.
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["waf.enabled"] = "true",
                    ["waf.mode"] = "off",
                    ["waf.denyPaths"] = "^/admin"
                }, dashboardPort);
                break;
            case CliArmKind.PlusWafScreen:
                // Screening on (detect): headers/cookies/small bodies → session path; no denyPaths.
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["waf.enabled"] = "true",
                    ["waf.mode"] = "detect"
                }, dashboardPort);
                break;
            case CliArmKind.PlusCidr:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["security.allowCidrs"] = "127.0.0.0/8"
                }, dashboardPort);
                break;
            case CliArmKind.PlusJwt:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["security.jwtAuthority"] = jwtAuthority ?? "http://127.0.0.1",
                    ["security.jwksUrl"] = jwksUrl ?? "http://127.0.0.1/jwks.json"
                }, dashboardPort);
                break;
            case CliArmKind.PlusRateLimit:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["state.mode"] = "memory",
                    ["state.rateLimitPerMinute"] = "10000000"
                }, dashboardPort);
                break;
            case CliArmKind.SingleRoute:
            case CliArmKind.InterceptTransform:
            case CliArmKind.PlusResilience:
            case CliArmKind.PlusDiscoveryFile:
            case CliArmKind.LbLeastTime:
            case CliArmKind.DialectTwp:
            case CliArmKind.ScriptLuaNoop:
            case CliArmKind.ScriptLuaHeader:
            case CliArmKind.ScriptWasmNoop:
            case CliArmKind.SlowUpstream:
            case CliArmKind.ScriptLuaSlowUpstream:
            case CliArmKind.ScriptOneInFifty:
                throw new InvalidOperationException($"{kind} must use BuildJson / BuildSiteFile, not BuildYaml.");
            case CliArmKind.ForwardHostHttp2:
                // Re-encrypt to the HTTPS origin: only then does the origin answer an h2 ALPN probe,
                // so only then can the listener offer h2 to the client.
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: true, enableHttp2: true,
                    forwardHttps: true);
                // The origin leg is the probe's own loopback CA, which the OS store does not trust.
                // This is the same trust the library hosts express through their certificate callback;
                // it is not a performance switch.
                OpenServer();
                sb.AppendLine("  ignoreServerCertificateErrors: true");
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                break;
            case CliArmKind.ForwardHostHttp3:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: true, enableHttp3: true);
                OpenServer();
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                break;
            case CliArmKind.MutualTls:
                // Client certificate required on the listener; the probe CA is the trust anchor.
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: true, extraListenerLines:
                [
                    "    clientCertificateMode: require",
                    $"    clientCertificateCaPath: \"{ClientCaPemPath().Replace("\\", "/", StringComparison.Ordinal)}\""
                ]);
                OpenServer();
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                break;
            case CliArmKind.PlusJwtRateLimit:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: true);
                OpenServer();
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                AppendPlus(sb, controlPlanePort, new Dictionary<string, string>
                {
                    ["security.allowCidrs"] = "127.0.0.0/8",
                    ["state.mode"] = "memory",
                    ["state.rateLimitPerMinute"] = "10000000"
                }, dashboardPort, jwtAuthority, jwksUrl);
                break;
            case CliArmKind.AccessLogJson:
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                OpenServer();
                sb.AppendLine("  accessLog:");
                sb.AppendLine($"    path: \"{(accessLogPath ?? "access.ndjson").Replace("\\", "/", StringComparison.Ordinal)}\"");
                break;
            case CliArmKind.ConnectTunnel:
                AppendForwardHostListener(sb, listenPort, originPort: null, decryptSsl: false, listenerType: "explicit");
                break;
            case CliArmKind.Socks5Tunnel:
                AppendForwardHostListener(sb, listenPort, originPort: null, decryptSsl: false, listenerType: "socks");
                break;
            case CliArmKind.UpstreamChainHttp1:
                if (upstreamHttpProxyPort is not > 0)
                    throw new ArgumentException("Upstream chain needs the loopback hop port.");
                AppendForwardHostListener(sb, listenPort, originPort, decryptSsl: false);
                OpenServer();
                sb.AppendLine("  upstream:");
                sb.AppendLine("    httpProxy:");
                sb.AppendLine("      hostName: \"127.0.0.1\"");
                sb.AppendLine($"      port: {upstreamHttpProxyPort.Value}");
                sb.AppendLine("      proxyType: Http");
                sb.AppendLine("      bypassLocalhost: false");
                break;
            case CliArmKind.MasqueConnectUdp:
                AppendForwardHostListener(sb, listenPort, originPort: null, decryptSsl: true, listenerType: "masque",
                    extraListenerLines:
                    [
                        "    masque:",
                        "      requireAuth: false",
                        "      blockPrivateTargets: false",
                        $"      allowedPorts: [{tunnelAllowedPort ?? 0}]",
                        "      maxDatagramsPerSecond: 1000000",
                        "      maxBytesPerSecond: 1000000000",
                        "      maxTunnels: 4096",
                        "      maxTunnelsPerClient: 4096"
                    ]);
                OpenServer();
                AppendListenerTlsPins(sb);
                AppendPeerLeafKeyAlgorithm(sb);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }

        return sb.ToString();
    }

    private static void AppendListenerOnly(StringBuilder sb, int listenPort, bool decryptSsl)
    {
        sb.AppendLine("listeners:");
        sb.AppendLine("  - host: \"127.0.0.1\"");
        sb.AppendLine($"    port: {listenPort}");
        sb.AppendLine($"    decryptSsl: {(decryptSsl ? "true" : "false")}");
        sb.AppendLine("    enableHttp2: false");
    }

    /// <summary>
    /// One listener block. <paramref name="originPort"/> null omits the classic ForwardHost reverse
    /// (tunnel listeners have no HTTP origin), and <paramref name="listenerType"/> selects the
    /// endpoint kind (<c>explicit</c>, <c>socks</c>, <c>masque</c>, or null for transparent).
    /// </summary>
    private static void AppendForwardHostListener(StringBuilder sb, int listenPort, int? originPort, bool decryptSsl,
        bool enableHttp2 = false, bool enableHttp3 = false, string? listenerType = null,
        IReadOnlyList<string>? extraListenerLines = null, bool forwardHttps = false)
    {
        sb.AppendLine("listeners:");
        sb.AppendLine("  - host: \"127.0.0.1\"");
        sb.AppendLine($"    port: {listenPort}");
        sb.AppendLine($"    decryptSsl: {(decryptSsl ? "true" : "false")}");
        if (listenerType != null)
            sb.AppendLine($"    type: {listenerType}");
        if (originPort is int forwardPort)
        {
            sb.AppendLine("    forwardHost: \"127.0.0.1\"");
            sb.AppendLine($"    forwardPort: {forwardPort}");
            // Re-encrypt to an HTTPS origin, so the origin leg keeps its own TLS and its own ALPN.
            // The default (absent) is the classic TLS-terminate -> cleartext origin shape.
            if (forwardHttps)
                sb.AppendLine("    forwardHttps: true");
        }

        sb.AppendLine($"    enableHttp2: {(enableHttp2 ? "true" : "false")}");
        if (enableHttp3)
            sb.AppendLine("    enableHttp3: true");
        if (extraListenerLines != null)
        {
            foreach (var line in extraListenerLines)
                sb.AppendLine(line);
        }
    }

    private static void AppendPlus(StringBuilder sb, int controlPlanePort, Dictionary<string, string>? options,
        int dashboardPort = 0, string? jwtAuthority = null, string? jwksUrl = null)
    {
        sb.AppendLine("plus:");
        sb.AppendLine("  enabled: true");
        sb.AppendLine("  controlPlane:");
        sb.AppendLine("    host: \"127.0.0.1\"");
        sb.AppendLine($"    port: {controlPlanePort}");
        if (dashboardPort > 0)
            sb.AppendLine($"    dashboardPort: {dashboardPort}");
        sb.AppendLine($"    sharedSecret: \"{ControlPlaneSharedSecret}\"");
        if (options is { Count: > 0 })
        {
            sb.AppendLine("  options:");
            foreach (var (key, value) in options)
                sb.AppendLine($"    {key}: \"{value}\"");
            // JWT needs a live JWKS document; the probe mints one per arm from its own RSA key.
            if (jwtAuthority != null)
                sb.AppendLine($"    security.jwtAuthority: \"{jwtAuthority}\"");
            if (jwksUrl != null)
                sb.AppendLine($"    security.jwksUrl: \"{jwksUrl}\"");
        }
    }

    /// <summary>
    /// The <c>certificateManager</c> subsection that pins the peer leaf key type, appended inside an
    /// already-emitted <c>server:</c> block.
    /// <para>
    /// YARP, the native peers and the library (<see cref="TwpProxyHost"/>) all terminate with the shared
    /// <see cref="LoopbackCertificateAuthority.ServerCertificate"/> leaf, which is RSA-2048: the proxy's
    /// <c>CertificateManager</c> default. The CLI would otherwise mint an ECDSA P-256 leaf from
    /// <c>ApplyFastColdStartLeafSettings</c>, which turns the daemon's row into a different key-type bake-off
    /// than every arm it is divided by. Pinning RSA-2048 here gives both TWP rows the peers' key type.
    /// </para>
    /// </summary>
    private static void AppendPeerLeafKeyAlgorithm(StringBuilder sb)
    {
        sb.AppendLine("  certificateManager:");
        sb.AppendLine("    leafCertificateKeyAlgorithm: Rsa2048");
    }

    /// <summary>
    /// The <c>tls</c> subsection that pins the listener handshake to the peers' AES-128-GCM suites
    /// inside an already-emitted <c>server:</c> block. <c>minVersion</c> is the lowest client-facing
    /// version, so <c>--tls12</c> opens the TLS 1.2 row while the default stays at TLS 1.3. The TLS 1.2
    /// suite is listed so that row has a common AES-128-GCM suite; on Windows the cipher list is
    /// ignored by .NET and the OS default applies, as on the other peers.
    /// </summary>
    private static void AppendListenerTlsPins(StringBuilder sb)
    {
        sb.AppendLine("  tls:");
        sb.AppendLine($"    minVersion: {(Tls12Requested ? "Tls12" : "Tls13")}");
        sb.AppendLine("    cipherSuites:");
        sb.AppendLine($"      - {Tls13CipherSuite}");
        sb.AppendLine($"      - {Tls12CipherSuite}");
    }

    /// <summary>PEM trust anchor for the mTLS listener, seeded beside the probe's shared certificates.</summary>
    internal static string ClientCaPemPath()
    {
        var dir = LoopbackCertificateAuthority.SeedDirectory();
        return Path.Combine(dir, LoopbackCertificateAuthority.RootPemFileName);
    }

    /// <summary>NDJSON access-log path inside the arm's own work directory (removed on dispose).</summary>
    internal static string AccessLogPath(string workDir) => Path.Combine(workDir, "access.ndjson");

    /// <summary>
    /// Bind JWKS <see cref="HttpListener"/> with retries against Windows TOCTOU / excluded-port races
    /// after <see cref="GetFreeTcpPort"/>.
    /// </summary>
    private static (HttpListener Listener, int Port) StartJwksListenerOrRetry(int maxAttempts = 8)
    {
        Exception? last = null;
        for (var i = 0; i < maxAttempts; i++)
        {
            var port = GetFreeTcpPort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return (listener, port);
            }
            catch (Exception ex) when (ex is HttpListenerException or SocketException)
            {
                last = ex;
                try
                {
                    listener.Close();
                }
                catch
                {
                    // ignore
                }
            }
        }

        throw new InvalidOperationException(
            $"Failed to bind JWKS HttpListener after {maxAttempts} attempts.", last);
    }

    private static async Task ServeJwksLoopAsync(HttpListener listener, string jwksJson,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(jwksJson);
        while (!cancellationToken.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(cancellationToken);
            }
            catch
            {
                return;
            }

            try
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, cancellationToken);
                ctx.Response.Close();
            }
            catch
            {
                // best-effort
            }
        }
    }

    internal static string BuildJwksJson(RSA rsa, string kid)
    {
        var parms = rsa.ExportParameters(includePrivateParameters: false);
        return JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    use = "sig",
                    alg = "RS256",
                    kid,
                    n = Base64Url(parms.Modulus!),
                    e = Base64Url(parms.Exponent!)
                }
            }
        });
    }

    internal static string MintRs256Jwt(RSA rsa, string issuer, string kid)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(Encoding.UTF8.GetBytes(
            $$"""{"alg":"RS256","typ":"JWT","kid":"{{kid}}"}"""));
        var payload = Base64Url(Encoding.UTF8.GetBytes(
            $$"""{"iss":"{{issuer}}","iat":{{now}},"nbf":{{now - 60}},"exp":{{now + 7200}}}"""));
        var signingInput = Encoding.ASCII.GetBytes(header + "." + payload);
        var sig = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + Base64Url(sig);
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string LocateCliDirectory()
    {
        var env = Environment.GetEnvironmentVariable("TWP_RPS_CLI_DIR");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "titanium.dll")))
            return Path.GetFullPath(env);

        var probeBase = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(probeBase, "..", "..", "..", "..", "Titanium.Cli", "bin", "Release", "net10.0")),
            Path.GetFullPath(Path.Combine(probeBase, "..", "..", "..", "..", "Titanium.Cli", "bin", "Debug", "net10.0")),
            Path.GetFullPath(Path.Combine(probeBase, "..", "..", "..", "..", "..", "src", "Titanium.Cli", "bin", "Release", "net10.0")),
            Path.GetFullPath(Path.Combine(probeBase, "..", "..", "..", "..", "..", "src", "Titanium.Cli", "bin", "Debug", "net10.0")),
        };

        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "titanium.dll")))
                return dir;
        }

        var dirInfo = new DirectoryInfo(probeBase);
        while (dirInfo != null)
        {
            var release = Path.Combine(dirInfo.FullName, "src", "Titanium.Cli", "bin", "Release", "net10.0");
            if (File.Exists(Path.Combine(release, "titanium.dll")))
                return release;
            var debug = Path.Combine(dirInfo.FullName, "src", "Titanium.Cli", "bin", "Debug", "net10.0");
            if (File.Exists(Path.Combine(debug, "titanium.dll")))
                return debug;
            dirInfo = dirInfo.Parent;
        }

        throw new FileNotFoundException(
            "Could not locate titanium.dll. Build src/Titanium.Cli or set TWP_RPS_CLI_DIR.");
    }

    private static void EnsurePlusDllBesideCli(string cliDir)
    {
        var dest = Path.Combine(cliDir, "Titanium.Plus.dll");
        // rps-ab.yml (and similar) may already stage Plus beside the published CLI. Do not require
        // the full satellite set for that short-circuit: pre-bundle baselines only need Plus.dll for
        // cache arms, and LocatePlus walks from the probe bin (not the product worktree).
        if (File.Exists(dest))
        {
            return;
        }

        var plusDir = LocatePlusOutputDirectory();
        var listed = new List<string>();
        foreach (var file in Directory.EnumerateFiles(plusDir, "*.dll"))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("Titanium.Web.Proxy", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("Titanium.Plus.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var target = Path.Combine(cliDir, name);
            var existed = File.Exists(target);
            var satellite = name.Equals("Titanium.Plus.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Titanium.Xds.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Titanium.Cli.GeoIp.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MaxMind.Db.dll", StringComparison.OrdinalIgnoreCase);
            if (existed && !satellite)
            {
                continue;
            }

            try
            {
                File.Copy(file, target, overwrite: true);
            }
            catch (IOException) when (File.Exists(target))
            {
                // Destination locked by a concurrent titanium host — keep existing copy.
            }

            if (!existed || satellite)
            {
                listed.Add(name);
            }
        }

        listed.Add("Titanium.Plus.files");
        listed.Sort(StringComparer.Ordinal);
        try
        {
            File.WriteAllLines(Path.Combine(cliDir, "Titanium.Plus.files"), listed);
        }
        catch (IOException)
        {
            // A concurrent host may hold the list. The copied assemblies are what the arm needs.
        }

        if (!File.Exists(dest))
        {
            throw new FileNotFoundException(
                "Titanium.Plus.dll not found beside CLI after copy. Build src/Titanium.Plus before Plus edition arms.",
                dest);
        }
    }

    private static string LocatePlusOutputDirectory()
    {
        var dirInfo = new DirectoryInfo(AppContext.BaseDirectory);
        while (dirInfo != null)
        {
            foreach (var config in new[] { "Release", "Debug" })
            {
                var plus = Path.Combine(dirInfo.FullName, "src", "Titanium.Plus", "bin", config, "net10.0",
                    "Titanium.Plus.dll");
                if (File.Exists(plus))
                    return Path.GetDirectoryName(plus)!;
            }

            dirInfo = dirInfo.Parent;
        }

        throw new FileNotFoundException(
            "Titanium.Plus.dll not found. Build src/Titanium.Plus before Plus edition arms.");
    }

    // Ports this process has already handed out. Probing with bind(0) and then closing returns the
    // socket to the ephemeral pool, so two calls made close together can return the SAME number.
    // Several arms start concurrently (and a Plus arm probes three ports at once), which is how
    // v8.0.12 hit "Failed to bind transparent listener 127.0.0.1:44311: address already in use"
    // and lost the twp-cli-plus-jwt-http1 arm, failing the edition gate for a harness reason.
    private static readonly HashSet<int> ReservedPorts = new();

    internal static int GetFreeTcpPort(Func<int, bool>? isLoopbackUdpPortFree = null)
    {
        var udpPortFree = isLoopbackUdpPortFree ?? IsLoopbackUdpPortFree;
        var rejected = new List<TcpListener>(64);
        try
        {
            for (var attempt = 0; attempt < 64; attempt++)
            {
                // Probe random ports in the ephemeral range instead of bind(0): the OS allocates
                // ephemeral ports sequentially, so a UDP exclusion range (up to 100 ports) can make
                // 64 consecutive bind(0) attempts all land on UDP-unavailable ports.
                var port = Random.Shared.Next(49152, 65536);
                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    listener.Start();
                }
                catch (SocketException)
                {
                    listener.Dispose();
                    continue;
                }

                if (!udpPortFree(port))
                {
                    // Keep the listener bound so another attempt in this loop cannot pick this port.
                    rejected.Add(listener);
                    continue;
                }

                bool added;
                lock (ReservedPorts)
                {
                    added = ReservedPorts.Add(port);
                }

                if (added)
                {
                    listener.Stop();
                    return port;
                }

                rejected.Add(listener);
            }
        }
        finally
        {
            foreach (var listener in rejected)
            {
                listener.Stop();
            }
        }

        throw new InvalidOperationException(
            "Could not obtain a unique loopback port after 64 attempts; another arm is holding them.");
    }

    /// <summary>
    ///     True when both loopback families a managed QUIC listener binds (127.0.0.1, and ::1 when IPv6 is
    ///     present) can bind <paramref name="port"/> over UDP right now. Windows TCP and UDP port spaces are
    ///     independent, so a TCP-free port can still sit on a busy UDP socket or UDP exclusion range.
    /// </summary>
    internal static bool IsLoopbackUdpPortFree(int port)
    {
        if (!CanBindLoopbackUdp(IPAddress.Loopback, port))
            return false;

        return !Socket.OSSupportsIPv6 || CanBindLoopbackUdp(IPAddress.IPv6Loopback, port);
    }

    private static bool CanBindLoopbackUdp(IPAddress address, int port)
    {
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(address, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        try
        {
            jwksCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            jwksListener?.Stop();
            jwksListener?.Close();
        }
        catch
        {
            // ignore
        }

        jwksCts?.Dispose();
        jwtRsa?.Dispose();

        try
        {
            secondOrigin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // ignore
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // best-effort teardown
        }

        try
        {
            process.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
        }
        catch
        {
            // temp cleanup best-effort
        }
    }
}
