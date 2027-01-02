using System.Diagnostics;
using System.Globalization;
using System.Text;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Spawns origin and proxy as separate OS processes so the load generator (parent)
/// does not steal CPU from the proxy under test.
/// </summary>
internal sealed class ChildProcessStack : IAsyncDisposable
{
    private readonly Process? originProcess;
    private readonly Process? proxyProcess;
    private readonly StreamReader originStdout;
    private readonly StreamReader? proxyStdout;

    public Uri TargetUri { get; }
    public string TargetUrl => TargetUri.ToString();
    public IReadOnlyList<Uri> TargetUris { get; }
    public string? ExplicitProxyUrl { get; }
    public string? NginxVersion { get; }
    public string? HaproxyVersion { get; }
    public string? EnvoyVersion { get; }
    public string? PingoraVersion { get; }
    public string? YarpVersion { get; }
    public Version RequestHttpVersion { get; }
    public HttpVersionPolicy VersionPolicy { get; }
    public string? LoadGenerator { get; }
    public int? QuicPort { get; }
    public int? OriginQuicPort { get; }
    public string? ControlPlaneUrl { get; }
    public string? ControlPlaneSecret { get; }
    public string? DashboardUrl { get; }
    public string? AuthorizationBearer { get; }
    public string? DiscoveryFilePath { get; }
    public int? OriginHttpPort { get; }

    /// <summary>Loopback echo port an opaque tunnel arm connects to through the proxy.</summary>
    public int? TunnelTargetPort { get; }

    /// <summary>
    ///     PID of the proxy child. Null for origin-direct arms. Use for <c>dotnet-dump</c> / <c>dotnet-trace</c>.
    /// </summary>
    public int? ProxyProcessId { get; }

    /// <summary>
    ///     PID of a proxy that runs as its own process below the <c>serve-proxy</c> host (shipped CLI,
    ///     native peers). Null when the proxy runs inside the host (library, bare, YARP, MITM) or for
    ///     origin-direct arms.
    /// </summary>
    public int? ProxyChildProcessId { get; }

    /// <summary>PID of the origin child. Ramp always process-splits; never null after <see cref="StartAsync"/>.</summary>
    public int? OriginProcessId { get; }

    /// <summary>True when origin and proxy share one OS process (leftover combined <c>--serve</c> only).</summary>
    public bool IsCombinedServe { get; }

    /// <summary>True when the arm hits the origin child with no proxy process.</summary>
    public bool IsOriginDirect => proxyProcess is null && originProcess is not null;

    private ChildProcessStack(Process? originProcess, StreamReader originStdout, Process? proxyProcess,
        StreamReader? proxyStdout, Uri targetUri, IReadOnlyList<Uri> targetUris, string? explicitProxyUrl,
        string? nginxVersion, Version requestHttpVersion, HttpVersionPolicy versionPolicy,
        string? loadGenerator = null, int? quicPort = null, int? originQuicPort = null,
        string? yarpVersion = null, string? controlPlaneUrl = null, string? controlPlaneSecret = null,
        string? dashboardUrl = null, string? authorizationBearer = null, string? discoveryFilePath = null,
        int? originHttpPort = null, string? haproxyVersion = null, string? envoyVersion = null,
        int? tunnelTargetPort = null, string? pingoraVersion = null, int? proxyChildProcessId = null)
    {
        this.originProcess = originProcess;
        this.originStdout = originStdout;
        this.proxyProcess = proxyProcess;
        this.proxyStdout = proxyStdout;
        TargetUri = targetUri;
        TargetUris = targetUris;
        ExplicitProxyUrl = explicitProxyUrl;
        NginxVersion = nginxVersion;
        HaproxyVersion = haproxyVersion;
        EnvoyVersion = envoyVersion;
        PingoraVersion = pingoraVersion;
        YarpVersion = yarpVersion;
        RequestHttpVersion = requestHttpVersion;
        VersionPolicy = versionPolicy;
        LoadGenerator = loadGenerator;
        QuicPort = quicPort;
        OriginQuicPort = originQuicPort;
        ControlPlaneUrl = controlPlaneUrl;
        ControlPlaneSecret = controlPlaneSecret;
        DashboardUrl = dashboardUrl;
        AuthorizationBearer = authorizationBearer;
        DiscoveryFilePath = discoveryFilePath;
        OriginHttpPort = originHttpPort;
        TunnelTargetPort = tunnelTargetPort;
        ProxyProcessId = proxyProcess?.Id;
        ProxyChildProcessId = proxyChildProcessId;
        IsCombinedServe = originProcess == null ||
                          (proxyProcess != null && ReferenceEquals(originProcess, proxyProcess));
        OriginProcessId = IsCombinedServe ? null : originProcess?.Id;
    }

    public static async Task<ChildProcessStack> StartAsync(ProbeMode mode, string? nginxPath,
        string? haproxyPath, string? envoyPath, int? maxCachedConnections, CancellationToken cancellationToken,
        WorkloadOptions? workload = null, bool enableHttpInterception = false,
        bool mutateHttpInterception = false)
    {
        workload ??= WorkloadOptions.TinyGet;
        var exe = Environment.ProcessPath
                  ?? throw new InvalidOperationException("Cannot locate current process path for child spawn.");
        var certDir = LoopbackCertificateAuthority.SeedDirectory();
        var childEnv = BuildChildEnv(workload, certDir, enableHttpInterception, mutateHttpInterception, mode);

        var origin = StartChild(exe, FormatOriginSpawnArgs(mode, workload), OriginChildEnv(childEnv));
        Dictionary<string, string> originLines;
        try
        {
            originLines = await ReadUntilReadyAsync(origin, cancellationToken);
        }
        catch
        {
            TryKill(origin);
            throw;
        }

        if (mode is ProbeMode.OriginDirect or ProbeMode.OriginDirectH1Tls
            or ProbeMode.OriginDirectH2Tls or ProbeMode.OriginDirectH3)
        {
            string targetUrl;
            Version directHttpVersion;
            HttpVersionPolicy directVersionPolicy;
            int? directQuicPort;
            if (mode == ProbeMode.OriginDirect)
            {
                targetUrl = Require(originLines, "origin_http");
                directHttpVersion = System.Net.HttpVersion.Version11;
                directVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                directQuicPort = TryParseInt(originLines, "origin_quic_port");
            }
            else if (mode == ProbeMode.OriginDirectH3)
            {
                var port = Require(originLines, "origin_quic_port");
                targetUrl = $"https://127.0.0.1:{port}/";
                directHttpVersion = System.Net.HttpVersion.Version30;
                directVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                directQuicPort = int.Parse(port, CultureInfo.InvariantCulture);
            }
            else
            {
                targetUrl = Require(originLines, "origin_https");
                directHttpVersion = mode == ProbeMode.OriginDirectH2Tls
                    ? System.Net.HttpVersion.Version20
                    : System.Net.HttpVersion.Version11;
                directVersionPolicy = mode == ProbeMode.OriginDirectH2Tls
                    ? HttpVersionPolicy.RequestVersionExact
                    : HttpVersionPolicy.RequestVersionOrLower;
                directQuicPort = TryParseInt(originLines, "origin_quic_port");
            }

            var originOnlyTarget = new Uri(targetUrl);
            var originOnly = new ChildProcessStack(origin, origin.StandardOutput, proxyProcess: null,
                proxyStdout: null, originOnlyTarget, [originOnlyTarget], explicitProxyUrl: null,
                nginxVersion: null, directHttpVersion, directVersionPolicy,
                originQuicPort: directQuicPort);
            if (originOnly.OriginProcessId is null)
                throw new InvalidOperationException("Origin-direct requires an origin child.");
            return originOnly;
        }

        var originHttpPort = TryParseUrlPort(originLines, "origin_http");
        var originHttpsPort = TryParseUrlPort(originLines, "origin_https");
        var originQuicPort = TryParseInt(originLines, "origin_quic_port");
        var extraHttpsPorts = originLines
            .Where(kv => kv.Key.StartsWith("origin_https_extra", StringComparison.OrdinalIgnoreCase))
            .Select(kv => new Uri(kv.Value).Port)
            .Where(p => p > 0)
            .ToList();

        var modeName = ServeProxyHost.ModeName(mode);
        var proxyArgs = new StringBuilder().Append(CultureInfo.InvariantCulture, $"--serve-proxy --mode {modeName}");
        if (originHttpPort is > 0)
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --origin-http-port {originHttpPort}");
        if (originHttpsPort is > 0)
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --origin-https-port {originHttpsPort}");
        if (originQuicPort is > 0)
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --origin-quic-port {originQuicPort}");
        foreach (var extraPort in extraHttpsPorts)
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --origin-https-extra-port {extraPort}");
        if (!string.IsNullOrWhiteSpace(nginxPath))
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --nginx-path \"{nginxPath}\"");
        if (!string.IsNullOrWhiteSpace(haproxyPath))
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --haproxy-path \"{haproxyPath}\"");
        if (!string.IsNullOrWhiteSpace(envoyPath))
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --envoy-path \"{envoyPath}\"");
        if (maxCachedConnections is { } m)
            proxyArgs.Append(CultureInfo.InvariantCulture, $" --max-cached-connections {m}");
        proxyArgs.Append(FormatOriginWorkloadArgs(workload));

        var proxy = StartChild(exe, proxyArgs.ToString(), ProxyChildEnv(childEnv));
        Dictionary<string, string> proxyLines;
        try
        {
            proxyLines = await ReadUntilReadyAsync(proxy, cancellationToken);
        }
        catch
        {
            TryKill(proxy);
            TryKill(origin);
            throw;
        }

        var target = Require(proxyLines, "target_for_client");
        proxyLines.TryGetValue("explicit_proxy", out var explicitProxy);
        proxyLines.TryGetValue("nginx", out var nginxVersion);
        proxyLines.TryGetValue("haproxy", out var haproxyVersion);
        proxyLines.TryGetValue("envoy", out var envoyVersion);
        proxyLines.TryGetValue("pingora", out var pingoraVersion);
        proxyLines.TryGetValue("yarp", out var yarpVersion);
        proxyLines.TryGetValue("http_version", out var httpVersionText);
        proxyLines.TryGetValue("load_generator", out var loadGenerator);
        var (httpVersion, policy) = ParseHttpVersion(httpVersionText);
        int? quicPort = TryParseInt(proxyLines, "quic_port");
        originQuicPort ??= TryParseInt(proxyLines, "origin_quic_port");

        var targets = new List<Uri> { new(target) };
        foreach (var kv in proxyLines)
        {
            if (kv.Key.StartsWith("target_for_client_extra", StringComparison.OrdinalIgnoreCase))
                targets.Add(new Uri(kv.Value));
        }

        var stack = new ChildProcessStack(origin, origin.StandardOutput, proxy, proxy.StandardOutput,
            new Uri(target), targets,
            string.IsNullOrWhiteSpace(explicitProxy) ? null : explicitProxy, nginxVersion,
            httpVersion, policy, loadGenerator, quicPort, originQuicPort, yarpVersion,
            controlPlaneUrl: TryGet(proxyLines, "control_plane_url"),
            controlPlaneSecret: TryGet(proxyLines, "control_plane_secret"),
            dashboardUrl: TryGet(proxyLines, "dashboard_url"),
            authorizationBearer: TryGet(proxyLines, "authorization_bearer"),
            discoveryFilePath: TryGet(proxyLines, "discovery_file"),
            originHttpPort: originHttpPort,
            haproxyVersion: haproxyVersion,
            envoyVersion: envoyVersion,
            tunnelTargetPort: TryParseInt(proxyLines, "tunnel_target_port"),
            pingoraVersion: pingoraVersion,
            proxyChildProcessId: TryParseInt(proxyLines, "proxy_child_pid"));
        if (stack.OriginProcessId is null)
            throw new InvalidOperationException("Ramp requires a split origin child; combined --serve is not used.");
        return stack;
    }

    private static string? TryGet(Dictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string FormatOriginSpawnArgs(ProbeMode mode, WorkloadOptions workload)
    {
        var extra = FormatOriginWorkloadArgs(workload);
        return OriginRecipeFor(mode) switch
        {
            OriginRecipe.H2c => $"--serve-origin --h2c{extra}",
            OriginRecipe.Https => $"--serve-origin --https{extra}",
            OriginRecipe.HttpsOnly => $"--serve-origin --https --https-only{extra}",
            OriginRecipe.HttpsHttp1Only => $"--serve-origin --https --https-only --https-protocols http1{extra}",
            OriginRecipe.HttpsMulti => $"--serve-origin --https --https-only --extra-https-origins 15{extra}",
            OriginRecipe.QuicManaged => $"--serve-origin --quic --managed-quic{extra}",
            OriginRecipe.Quic => $"--serve-origin --quic{extra}",
            _ => $"--serve-origin{extra}"
        };
    }

    private static OriginRecipe OriginRecipeFor(ProbeMode mode)
    {
        if (PeerWire.TryGet(mode, out var wire))
        {
            return wire.Origin switch
            {
                PeerOriginProto.H2c => OriginRecipe.H2c,
                PeerOriginProto.H1Tls => OriginRecipe.HttpsHttp1Only,
                PeerOriginProto.H2Tls => OriginRecipe.HttpsOnly,
                PeerOriginProto.H3 => OriginRecipe.Quic,
                _ => OriginRecipe.CleartextH1
            };
        }

        return mode switch
        {
        ProbeMode.OriginDirectH1Tls => OriginRecipe.HttpsHttp1Only,
        ProbeMode.OriginDirectH2Tls => OriginRecipe.HttpsOnly,
        ProbeMode.OriginDirectH3 => OriginRecipe.QuicManaged,
        // The shipped CLI's Auto mode offers h2 to a client only after it has probed the origin and
        // seen an h2 ALPN answer over TLS. A cleartext H1 origin therefore makes it advertise
        // http/1.1 only, and a client h2 request dies with "no application protocol". The arm
        // consequently needs an HTTPS h2 origin, which is exactly the library `reverse-http2` wire.
        ProbeMode.TwpCliReverseHttp2 => OriginRecipe.HttpsOnly,
        // The shipped CLI H3 arm is a dual-listen H3 terminate onto a cleartext H1 origin.
        ProbeMode.TwpCliReverseHttp3Cleartext => OriginRecipe.CleartextH1,
        ProbeMode.ReverseHttp2ToH2c or ProbeMode.ReverseH2cToH2c
            or ProbeMode.YarpReverseHttp2ToH2c or ProbeMode.YarpReverseH2cToH2c
            or ProbeMode.ReverseHttp3ToH2c or ProbeMode.YarpReverseHttp3ToH2c
            or ProbeMode.ReverseHttp1ToH2c or ProbeMode.YarpReverseHttp1ToH2c
            or ProbeMode.ReverseHttp1PlainToH2c or ProbeMode.YarpReverseHttp1PlainToH2c => OriginRecipe.H2c,
        ProbeMode.HttpsMitm or ProbeMode.ReverseHttp1Mitm
            or ProbeMode.ReverseHttp1ToHttps or ProbeMode.YarpReverseHttp1ToHttps
            or ProbeMode.YarpReverseHttp1TlsToHttps
            or ProbeMode.NginxReverseHttp1ToHttps or ProbeMode.NginxReverseHttp1TlsToHttps
            or ProbeMode.HaproxyReverseHttp1ToHttps or ProbeMode.HaproxyReverseHttp1TlsToHttps
            or ProbeMode.EnvoyReverseHttp1ToHttps or ProbeMode.EnvoyReverseHttp1TlsToHttps => OriginRecipe.Https,
        ProbeMode.MitmHttp2ToHttp1 or ProbeMode.MitmHttp3ToHttp1
            or ProbeMode.ReverseH2cToHttps or ProbeMode.YarpReverseH2cToHttps
            or ProbeMode.YarpReverseHttp2ToHttpsHttp1 or ProbeMode.YarpReverseHttp3ToHttpsHttp1
            or ProbeMode.NginxReverseHttp2ToHttpsHttp1 or ProbeMode.NginxReverseHttp3ToHttpsHttp1
            or ProbeMode.HaproxyReverseHttp2ToHttpsHttp1 or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
            or ProbeMode.EnvoyReverseHttp2ToHttpsHttp1 or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1 =>
            OriginRecipe.HttpsHttp1Only,
        ProbeMode.ExplicitHttp1Multi or ProbeMode.ExplicitHttp2Multi => OriginRecipe.HttpsMulti,
        ProbeMode.ForwardHttps or ProbeMode.TwpCliForwardHttps => OriginRecipe.HttpsHttp1Only,
        ProbeMode.ReverseHttp2 or ProbeMode.ReverseH2c or ProbeMode.YarpReverseH2c
            or ProbeMode.ReverseHttp11ToHttp2 or ProbeMode.YarpReverseHttp11ToHttp2
            or ProbeMode.ReverseHttp1PlainToHttp2 or ProbeMode.YarpReverseHttp1PlainToHttp2
            or ProbeMode.ReverseHttp3ToHttp2 or ProbeMode.YarpReverseHttp3ToHttp2
            or ProbeMode.YarpReverseHttp2ToHttps or ProbeMode.NginxReverseGrpc => OriginRecipe.HttpsOnly,
        ProbeMode.ReverseHttp3 or ProbeMode.ReverseHttp1ToHttp3 or ProbeMode.YarpReverseHttp1ToHttp3
            or ProbeMode.ReverseHttp1PlainToHttp3 or ProbeMode.YarpReverseHttp1PlainToHttp3
            or ProbeMode.ReverseHttp2ToHttp3 or ProbeMode.YarpReverseHttp2ToHttp3
            or ProbeMode.ReverseH2cToH3 or ProbeMode.YarpReverseH2cToH3
            or ProbeMode.YarpReverseHttp3ToHttp3 => OriginRecipe.Quic,
        _ => OriginRecipe.CleartextH1
        };
    }

    private enum OriginRecipe
    {
        CleartextH1,
        H2c,
        Https,
        HttpsOnly,
        HttpsHttp1Only,
        HttpsMulti,
        Quic,
        QuicManaged
    }

    private static Dictionary<string, string> BuildChildEnv(WorkloadOptions workload, string certDir,
        bool enableHttpInterception = false, bool mutateHttpInterception = false, ProbeMode? mode = null)
    {
        var env = new Dictionary<string, string>
        {
            [LoopbackCertificateAuthority.CertDirEnvironmentVariable] = certDir
        };
        // The probe is a test host: it must never add or remove a root through Windows CryptUI, and
        // suppressing the interactive root-store mutations is also what enables
        // CertificateManager's post-run scrub of CurrentUser\My and \CA. Without this every proxy
        // child leaves a `CN=Titanium RPS LoadProbe Root CA` copy behind; after enough runs the
        // store holds dozens of same-subject roots and X509Chain.Build starts throwing
        // "An unknown chain building error", which fails every TLS arm for the measured proxy and
        // its peer alike. CI and GITHUB_ACTIONS already imply this; a local run does not.
        env["TITANIUM_SKIP_ROOT_STORE_UI"] = "1";
        env["TITANIUM_NO_ELEVATE"] = "1";
        // SKIP is what QuicListenPolicy treats as "developer test host" on Windows, and a
        // proxy child has no BeforeListen callback, so it would skip the QUIC listen and
        // leave every local H3 arm at 100% "unreachable host" while YARP (Kestrel) still
        // listens. CI sets both variables. ALLOW keeps the listen; the probe is started as
        // `dotnet RpsLoadProbe.dll` so the existing dotnet.exe UDP firewall rule covers it.
        env["TITANIUM_ALLOW_WILDCARD_BIND_TESTS"] = "1";
        if (enableHttpInterception || mutateHttpInterception
            || string.Equals(Environment.GetEnvironmentVariable("TWP_RPS_HTTP_INTERCEPTION"), "1",
                StringComparison.Ordinal))
            env["TWP_RPS_HTTP_INTERCEPTION"] = "1";
        if (mutateHttpInterception
            || string.Equals(Environment.GetEnvironmentVariable("TWP_RPS_HTTP_INTERCEPTION_MUTATE"), "1",
                StringComparison.Ordinal))
            env["TWP_RPS_HTTP_INTERCEPTION_MUTATE"] = "1";
        if (workload.CaptureTlsTiming)
            env["TWP_RPS_CAPTURE_TLS"] = "1";
        if (workload.IsHttp2WebSocket)
            env["TWP_RPS_ENABLE_RFC8441"] = "1";
        // A TLS 1.2 arm must pin the proxy child's listener to 1.2 as well, or the client's
        // 1.2-only handshake has nothing to negotiate with.
        if (workload.IsTls12)
            env[TitaniumCliHost.Tls12EnvironmentVariable] = "1";
        // The strict Expect: 100-continue arm needs the proxy to forward the interim response;
        // the product default drains the body first, so the client would only see its fallback.
        if (workload.IsExpectContinue)
            env[TitaniumCliHost.Strict100ContinueEnvironmentVariable] = "1";
        if (mode is ProbeMode.TwpCliPlusCacheHitHttp1)
            env["TWP_RPS_ORIGIN_CACHE_CONTROL"] = "public, max-age=60";
        // Forward Mac parity pool-pick digs into the proxy child (ProcessStartInfo env is a copy;
        // explicit forward avoids surprises when the parent only exported the vars briefly).
        foreach (var key in new[] { "TWP_DIAG_POOL_PICK", "TWP_DIAG_POOL_PICK_OUT", "TWP_RPS_STAGE_TIMING", "TWP_H3_ERROR_LOG" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(value))
                env[key] = value;
        }

        if (OperatingSystem.IsMacOS())
        {
            // Proven macOS socket defaults. Applied only when the operator has not already set them,
            // and only for children, so Linux and Windows runs keep their runtime defaults.
            SetChildDefault(env, "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS", "1");
            SetChildDefault(env, "DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT", "1");
            SetChildDefault(env, "DOTNET_ThreadPool_UnfairSemaphoreSpinLimit", "0");
        }

        return env;
    }

    private static void SetChildDefault(Dictionary<string, string> env, string name, string value)
    {
        if (!env.ContainsKey(name) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
            env[name] = value;
    }

    private static int? TryParseUrlPort(Dictionary<string, string> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            return null;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Port > 0 ? uri.Port : null;
    }

    private static int? TryParseInt(Dictionary<string, string> map, string key)
    {
        if (!map.TryGetValue(key, out var text) ||
            !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value <= 0)
            return null;
        return value;
    }

    private static string FormatOriginWorkloadArgs(WorkloadOptions workload)
    {
        var sb = new StringBuilder().Append(CultureInfo.InvariantCulture,
            $" --response-bytes {workload.ResponseBytes}");
        if (workload.EarlyResponseAfterBytes > 0)
            sb.Append(CultureInfo.InvariantCulture, $" --early-response-after {workload.EarlyResponseAfterBytes}");
        if (workload.IsWebSocket)
            sb.Append(" --websocket");
        if (workload.IsGrpc)
            sb.Append(" --grpc");
        // The child re-derives the workload from these args, so a flag missing here makes the child
        // run a different shape than the parent measured.
        if (workload.IsExpectContinue)
            sb.Append(" --expect-100-continue");
        // Lossy serve children need the lossy shape so the H2 hosts match the client workload.
        if (workload.DelayMs > 0)
            sb.Append(CultureInfo.InvariantCulture, $" --delay-ms {workload.DelayMs}");
        if (workload.LossPercent > 0)
            sb.Append(CultureInfo.InvariantCulture,
                $" --loss-percent {workload.LossPercent.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (workload.LossyH2StreamCap8)
            sb.Append(" --lossy-streamcap8");
        return sb.ToString();
    }

    private static (Version Version, HttpVersionPolicy Policy) ParseHttpVersion(string? text) => text switch
    {
        "2.0" => (System.Net.HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact),
        "3.0" => (System.Net.HttpVersion.Version30, HttpVersionPolicy.RequestVersionExact),
        _ => (System.Net.HttpVersion.Version11, HttpVersionPolicy.RequestVersionOrLower)
    };

    public async ValueTask DisposeAsync()
    {
        TryKill(proxyProcess);
        if (originProcess != null && !ReferenceEquals(originProcess, proxyProcess))
            TryKill(originProcess);
        await Task.CompletedTask;
        if (proxyStdout == null || !ReferenceEquals(originStdout, proxyStdout))
            originStdout.Dispose();
        proxyStdout?.Dispose();
        proxyProcess?.Dispose();
        if (originProcess != null && !ReferenceEquals(originProcess, proxyProcess))
            originProcess.Dispose();
    }

    /// <summary>
    /// Child environment for the proxy process, which must run the garbage collector the shipped binary runs.
    /// </summary>
    /// <remarks>
    /// Every child here is this probe's own executable, so it inherits the probe's runtime configuration. The probe hosts a
    /// load generator over many concurrent connections and asks for Server GC on that basis, while the shipped
    /// <c>titanium</c> binary keeps the desktop default of Workstation GC. Measuring a proxy child under Server GC therefore
    /// measures a collector the product never runs: eight heaps commit against a small live set, so resident memory follows
    /// the committed heap instead of the data. The same 256 KiB body cell that reported about 994 MiB of resident memory for
    /// the proxy child reported about 205 MiB with Workstation GC, and the measured rate did not move. The collector is set on
    /// the proxy child explicitly so an arm matches what an operator gets from the shipped binary, and the load generator
    /// keeps Server GC. This is not a benchmark-only shortcut: it removes a harness-only difference rather than adding one.
    /// </remarks>
    private static Dictionary<string, string> ProxyChildEnv(Dictionary<string, string> childEnv)
    {
        var env = new Dictionary<string, string>(childEnv, StringComparer.Ordinal)
        {
            ["DOTNET_gcServer"] = "0"
        };
        return env;
    }

    /// <summary>
    /// Origin-child environment. On macOS it forces the Secure Transport SslStream backend even when the
    /// probe itself (and therefore the inherited environment) selected Network.framework.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The probe sets <c>DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK=1</c> so the load generator can
    /// negotiate TLS 1.3 on a Mac, and every child inherits it. That is correct for the proxy children,
    /// which serve one handshake per client connection, and wrong for the origin child: Network.framework
    /// collapses under concurrent server-side handshakes (about one or two per process) and can abort the
    /// process in <c>SafeDeleteNwContext</c> when the peer resets a connection
    /// (<see href="https://github.com/dotnet/runtime/issues/138774">dotnet/runtime#138774</see>). With the
    /// variable inherited, every <c>h2tls-h2tls</c> and <c>h2tls-h2tls-lossy</c> row on a Mac measured
    /// <b>0 RPS at 100% errors</b> for Titanium, HAProxy, and YARP alike — the origin died, not the proxy.
    /// </para>
    /// <para>
    /// Forcing <c>0</c> keeps Kestrel on Secure Transport, which serves the concurrency but has no TLS
    /// 1.3. <see cref="OriginServer"/> therefore pins its listener to TLS 1.2 on macOS
    /// (<see cref="TitaniumCliHost.OriginSslProtocol"/>), and the native peers raise their upstream
    /// TLS minimum to match, so every arm still compares the same origin configuration.
    /// <c>TWP_RPS_MACOS_ORIGIN_NETWORKFRAMEWORK=1</c> keeps the inherited backend instead, which is what
    /// re-testing a .NET preview that fixes the upstream issue needs.
    /// </para>
    /// </remarks>
    private static Dictionary<string, string> OriginChildEnv(Dictionary<string, string> childEnv)
    {
        if (!OperatingSystem.IsMacOS() || TitaniumCliHost.MacOsOriginNetworkFramework)
            return childEnv;

        return new Dictionary<string, string>(childEnv, StringComparer.Ordinal)
        {
            [TitaniumCliHost.NetworkFrameworkEnvironmentVariable] = "0"
        };
    }

    private static Process StartChild(string exe, string args, IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };

        // When the parent is launched as `dotnet RpsLoadProbe.dll`, ProcessPath is the host
        // (`dotnet`) and children need the same DLL path prepended or they fail with
        // "specified command or file was not found" (Linux Docker mem-profile path).
        if (NeedsDotnetEntryAssemblyPrefix(exe))
        {
            var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location
                        ?? Path.Combine(AppContext.BaseDirectory, "RpsLoadProbe.dll");
            psi.ArgumentList.Add(entry);
        }

        foreach (var part in SplitArgs(args))
            psi.ArgumentList.Add(part);
        psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        if (extraEnv != null)
        {
            foreach (var kv in extraEnv)
                psi.Environment[kv.Key] = kv.Value;
        }

        var process = Process.Start(psi)
                      ?? throw new InvalidOperationException($"Failed to start child: {exe} {args}");
        return process;
    }

    private static bool NeedsDotnetEntryAssemblyPrefix(string exe)
    {
        var name = Path.GetFileNameWithoutExtension(exe);
        return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
               || name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SplitArgs(string args)
    {
        var list = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in args)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
            list.Add(current.ToString());
        return list;
    }

    private static async Task<Dictionary<string, string>> ReadUntilReadyAsync(Process process,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var deadline = DateTime.UtcNow.AddSeconds(45);
        var extraIndex = 0;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                var err = await process.StandardError.ReadToEndAsync(cancellationToken);
                var leftover = string.Join('\n', map.Select(kv => $"{kv.Key}={kv.Value}"));
                throw new InvalidOperationException(
                    $"Child exited early (code {process.ExitCode}). stderr: {err} stdout-keys: {leftover}");
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            var line = await process.StandardOutput.ReadLineAsync(cancellationToken)
                .AsTask().WaitAsync(remaining, cancellationToken);
            if (line == null)
            {
                await Task.Delay(20, cancellationToken);
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (key.Equals("target_for_client_extra", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("origin_https_extra", StringComparison.OrdinalIgnoreCase))
                {
                    map[$"{key}_{extraIndex++}"] = value;
                }
                else
                {
                    map[key] = value;
                }
            }

            if (line.Equals("READY", StringComparison.Ordinal))
                return map;
        }

        TryKill(process);
        ProbeLog.Error("Timed out waiting for child READY marker.");
        throw new TimeoutException("Timed out waiting for child READY marker.");
    }

    private static string Require(Dictionary<string, string> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Child did not report {key}=...");
        return value;
    }

    private static void TryKill(Process? process)
    {
        if (process == null) return;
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
            // best effort
        }
    }
}
