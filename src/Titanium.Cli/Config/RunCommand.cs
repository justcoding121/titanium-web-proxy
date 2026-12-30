using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Titanium.Cli.AccessLog;
using Titanium.Cli.Admin;
using Titanium.Cli.Compression;
using Titanium.Cli.Certificates;
using Titanium.Cli.Geo;
using Titanium.Cli.Xds;
using Titanium.Cli.Parsers;
using Titanium.Cli.StaticFiles;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Middleware;
using Titanium.Web.Proxy.Abstractions.Network;
using Titanium.Web.Proxy.Abstractions.Plugins;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Abstractions.Scripting;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Configuration;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Plugins;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Scripting;
using Titanium.Web.Proxy.Transforms;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Udp;

namespace Titanium.Cli.Config;

internal static class RunCommand
{
    private const string DefaultBindHost = "0.0.0.0";

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClusterManager, ProxyConfigHost> ConfigHosts = new();

    private static readonly string[] PlusRelativePathKeys =
    [
        "grpc.transcode.descriptorSet",
        "waf.rulesFile",
        "discovery.file",
        "audit.path",
        "controlPlane.tls.certificatePath",
        "controlPlane.tls.keyPath",
        "manager.tokenFile",
        "manager.stateDir",
        "manager.stateDirectory",
    ];

    public static async Task<int> ExecuteAsync(string[] args)
    {
        if (CliHelp.RequestsHelp(args.AsSpan(1)))
        {
            return PrintHelp();
        }

        var configPath = ParseConfigPath(args);
        var verbose = ParseVerbose(args);
        var serviceMode = ParseServiceMode(args);
        var watch = ParseWatch(args);
        var zoneOverride = ParseZone(args);
        var managedStackOverride = ParseManagedStack(args);
        var linuxTransportOverride = ParseLinuxTransport(args);
        var serviceName = ParseServiceName(args) ?? Service.ServiceDefaults.DefaultServiceName;

        if (serviceMode && OperatingSystem.IsWindows())
        {
            return await WindowsProxyServiceHost.RunAsync(configPath, verbose, serviceName)
                .ConfigureAwait(false);
        }

        return await ExecuteCoreAsync(configPath, verbose, serviceMode, CancellationToken.None, watch, zoneOverride, managedStackOverride, linuxTransportOverride)
            .ConfigureAwait(false);
    }

    /// <summary>Shared proxy lifecycle for foreground run and Windows Service hosted mode.</summary>
    internal static async Task<int> ExecuteCoreAsync( // NOSONAR S3776 -- CLI run lifecycle (load, apply, wait, reload) shares the hosted proxy instance.
        string configPath,
        bool verbose,
        bool serviceMode,
        CancellationToken stoppingToken,
        bool watch = false,
        string? zoneOverride = null,
        bool? managedStackOverride = null,
        LinuxTransportMode? linuxTransportOverride = null)
    {
        // Hashed before the load: if the file is replaced in between (a ConfigMap swap while the pod starts), the run
        // loads the newer content but reports the older hash, and the check after the watcher starts reloads it.
        var configHash = AdminHost.ComputeConfigHash(configPath);
        var loaded = ConfigLoader.Load(configPath);
        var errors = TwpConfigValidator.Validate(loaded.Config);
        if (errors.Count > 0)
        {
            foreach (var e in errors)
            {
                AsyncConsole.WriteError(e);
            }

            return 1;
        }

        WriteConfigWarnings(loaded);

        // When launched as a service, resolve relative paths against the config directory
        // (SCM / systemd / launchd cwd is typically System32 or /).
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath));
        if (!string.IsNullOrEmpty(configDir))
        {
            Directory.SetCurrentDirectory(configDir);
        }

        var overlayStore = new ConfigOverlayStore(ResolveOverlayPath(loaded.Config, configDir));
        var effectiveConfig = CliConfigEditor.ResolveEffectiveConfig(configPath, overlayStore, editor: null);
        if (!ReferenceEquals(effectiveConfig, loaded.Config))
        {
            loaded = new LoadedConfig
            {
                Config = effectiveConfig,
                Path = loaded.Path,
                Dialect = loaded.Dialect,
                UnknownKeys = loaded.UnknownKeys,
            };
        }

        // Relative *File paths resolve against the config directory (the working directory set above).
        var secretFiles = SecretResolver.SecretFiles(loaded.Config);
        var secretErrors = SecretResolver.Resolve(loaded.Config);
        if (secretErrors.Count > 0)
        {
            foreach (var e in secretErrors)
            {
                AsyncConsole.WriteError(e);
            }

            return 1;
        }

        var adminSetup = AdminHost.TryPrepare(loaded.Config.Server?.Admin);

        var requiresSessionPath = ConfigNeedsSessionPath(loaded.Config);
        // CLI is non-interactive: do not install the MITM root into the user trust store
        // (Windows can block on a security prompt and hang headless CI / services).
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ApplyLogging(proxy, loaded.Config.Logging, verbose);
        if (serviceMode)
        {
            ApplyServiceLoggingDefaults(proxy, loaded.Config.Logging);
        }

        // Fast leaf cold-start before server.certificateManager overlays (which may override engine/algo).
        proxy.CertificateManager.ApplyFastColdStartLeafSettings();
        ZstdCodecRegistration.RegisterIfConfigured(loaded.Config.Server?.ResponseCompression);
        ServerConfigApplier.Apply(proxy, loaded.Config.Server);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, loaded.Config);
        ApplyManagedStackOverride(proxy, managedStackOverride);
        ApplyLinuxTransportOverride(proxy, linuxTransportOverride);
        using var geoIpHost = new GeoIpResolverHost();
        var plusEnabled = loaded.Config.Plus?.Enabled == true;
        if (!string.IsNullOrWhiteSpace(loaded.Config.Server?.GeoIpDatabasePath) && !plusEnabled)
        {
            AsyncConsole.WriteError("server.geoIpDatabasePath requires plus.enabled: true.");
            return 1;
        }

        try
        {
            if (plusEnabled)
            {
                geoIpHost.Apply(loaded.Config.Server?.GeoIpDatabasePath, startup: true);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
        {
            AsyncConsole.WriteError(ex.Message);
            return 1;
        }

        ConfigureProxyFlags(proxy, loaded.Config, requiresSessionPath);

        // Spans and metrics leave through OTLP; the host is disposed after the drain so the last spans are flushed.
        using var telemetry = Telemetry.TelemetryHost.TryStart(
            proxy, loaded.Config.Server?.Telemetry, Environment.GetEnvironmentVariable, AsyncConsole.WriteError);
        if (telemetry is not null)
        {
            AsyncConsole.WriteLine(Telemetry.TelemetryHost.Describe(telemetry.Options));
        }

        var clusterManager = new ClusterManager
        {
            LocalZone = ResolveLocalZone(loaded.Config.Server, zoneOverride),
        };
        var readiness = new ReadinessState(
            TimeProvider.System,
            adminSetup?.RequireHealthyClusters ?? false,
            () => AdminHost.ClusterView(clusterManager));
        readiness.MarkConfigLoaded();
        if (loaded.Config.Clusters.Count > 0)
        {
            await clusterManager.ApplyAsync(loaded.Config.Clusters.ToList(), stoppingToken).ConfigureAwait(false);
        }

        // One collectible load context per plugin. A reload builds a new host, swaps it in, and retires this one. The
        // plugins load before the listeners are built, because a passthrough listener's stream filters are plugins.
        PluginHost pluginHost;
        try
        {
            pluginHost = PluginHost.Load(loaded.Config.Plugins, new LateBoundProxyLogger(proxy));
        }
        catch (InvalidOperationException ex)
        {
            AsyncConsole.WriteError(ex.Message);
            return 1;
        }

        try
        {
            ValidateScriptWiring(loaded.Config, pluginHost);
        }
        catch (InvalidOperationException ex)
        {
            pluginHost.Dispose();
            AsyncConsole.WriteError(ex.Message);
            return 1;
        }

        // A udp listener is a datagram relay that never touches the HTTP server, so it is started on its own below.
        var reusePort = loaded.Config.Server?.HotRestart?.Enabled == true;
        var runningListeners = new Dictionary<ListenerKey, (ListenerConfig Config, ProxyEndPoint Endpoint)>();
        var udpListeners = new List<ListenerConfig>();

        // server.hotRestart (Linux): the coordinator only touches the pid file. When a live previous process exists it
        // still owns the UDP ports, so quic, masque, udp listeners and the HTTP/3 side of decrypting listeners are
        // collected in deferredBinds and bound after it exits (see HotRestartDeferredBind).
        var hotRestartConfig = loaded.Config.Server?.HotRestart;
        IHotRestartPlatform? hotRestartPlatform = hotRestartConfig is { Enabled: true } && OperatingSystem.IsLinux()
            ? new LinuxHotRestartPlatform()
            : null;
        HotRestartCoordinator? hotRestart = hotRestartPlatform is not null && hotRestartConfig!.PidFile is { Length: > 0 } pidFile
            ? new HotRestartCoordinator(pidFile, hotRestartPlatform, Environment.ProcessId)
            : null;
        var previousProcess = hotRestart?.PeekLivePrevious();
        var deferredBinds = new List<Action>();
        foreach (var listener in loaded.Config.Listeners)
        {
            if (IsUdpListener(listener))
            {
                udpListeners.Add(listener);
                continue;
            }

            if (previousProcess is not null && ResolveListenerKind(listener) is "quic" or "transparent-quic" or "explicit-quic" or "masque")
            {
                var deferred = listener;
                deferredBinds.Add(() =>
                {
                    var bound = AddListener(proxy, deferred, () => pluginHost, reusePort);
                    lock (runningListeners)
                    {
                        runningListeners[ListenerKey.From(deferred)] = (CloneListener(deferred), bound);
                    }
                });
                continue;
            }

            var endPoint = AddListener(
                proxy, listener, () => pluginHost, reusePort, previousProcess is null ? null : deferredBinds.Add);
            runningListeners[ListenerKey.From(listener)] = (CloneListener(listener), endPoint);
        }

        ServerConfigApplier.ApplyIgnoreServerCertificateErrorsAfterListeners(proxy, loaded.Config.Server);

        if (loaded.Config.Listeners.Count == 0)
        {
            var fallback = new ExplicitProxyEndPoint(IPAddress.Loopback, 8000, false) { ReusePort = reusePort };
            proxy.AddEndPoint(fallback);
            var fallbackConfig = new ListenerConfig { Host = "127.0.0.1", Port = 8000 };
            runningListeners[ListenerKey.From(fallbackConfig)] = (fallbackConfig, fallback);
        }

        CertificateBootstrap.Apply(proxy, loaded.Config.Certificates);
        using var certificateWatch = CertificateBootstrap.WatchCertificateFiles(proxy, loaded.Config.Certificates, loaded.Config.Listeners);
        StaticFileHost.RegisterIfNeeded(proxy, loaded.Config.StaticFiles, requiresSessionPath);

        var loadBalancer = new LoadBalancer();
        var middleware = new List<IProxyMiddleware>();
        var policyHandlers = new List<IRoutePolicyHandler>();
        var routes = loaded.Config.Routes.ToList();
        var policies = loaded.Config.Policies?.ToList() ?? new List<RoutePolicyConfig>();
        var plusOptions = loaded.Config.Plus is not null
            ? BuildPlusOptions(loaded.Config.Plus)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ResolvePlusRelativePaths(plusOptions, configDir);

        var configEditGate = new SemaphoreSlim(1, 1);
        TwpConfig? lastAppliedConfig = loaded.Config;
        CliConfigEditor? configEditor = null;

        IGrpcJsonTranscoder? grpcJsonTranscoder = null;

        clusterManager.AttachHealthTracker(loadBalancer.Health);

        // Names of the scripts that run on every request. A reload swaps the list with the routes.
        var scriptPipeline = new List<string>(loaded.Config.ScriptPipeline ?? []);

        // No meter listener is attached until server.metrics is on or /metrics is first served.
        using var metricsExposition = new MetricsExposition();
        var hostStatus = new CliHostStatus(loaded.Config, configHash);
        PlusActivationContext? plusContext = null;
        void RefreshReverseProxy()
        {
            ApplyReverseProxy(
                proxy,
                new ReverseProxyWiring
                {
                    Routes = routes,
                    ClusterManager = clusterManager,
                    Middleware = middleware,
                    GrpcJsonTranscoder = grpcJsonTranscoder,
                    Policies = policies,
                    PolicyHandlers = policyHandlers,
                    RoutePlugins = pluginHost.Plugins,
                    ScriptPipeline = BuildScriptPipeline(pluginHost, scriptPipeline),
                    FleetRateStore = plusContext?.FleetRateStore,
                    GeoIpResolver = geoIpHost.Resolver,
                },
                loadBalancer);
        }

        AdminServer? adminServer = null;

        // One host for the whole run: no timer or thread exists until server.overload.enabled is true, and a
        // reload re-applies the section (start, swap thresholds, or stop).
        var overloadHost = new OverloadProtectionHost(proxy, AsyncConsole.WriteError);
        readiness.OverloadCriticalProbe = () => overloadHost.ReadyzShouldFail;

        async Task<PlusReloadResult> PerformReloadAsync(CancellationToken ct) // NOSONAR S3776 -- Reload callback keeps proxy wiring in one closure.
        {
            try
            {
                await ReloadConfigAsync(
                    configPath,
                    proxy,
                    clusterManager,
                    routes,
                    middleware,
                    loadBalancer,
                    plusOptions,
                    () => grpcJsonTranscoder,
                    t => grpcJsonTranscoder = t,
                    RefreshReverseProxy,
                    policies,
                    geoIpHost,
                    // A rotated Secret takes effect for /metrics and /version without a restart.
                    // Dropping the token needs a restart: the bind address is not re-applied here.
                    onApplied: applied =>
                    {
                        lastAppliedConfig = applied;
                        overloadHost.Apply(applied.Server?.Overload);
                        if (applied.Server?.Admin?.AuthToken is { Length: > 0 } rotated)
                        {
                            adminServer?.SetAuthToken(rotated);
                        }

                        hostStatus.MarkReloaded(applied, AdminHost.ComputeConfigHash(configPath));
                    },
                    overlayStore: overlayStore,
                    configEditor: configEditor,
                    configEditGate: configEditGate,
                    getPlugins: () => pluginHost,
                    setPlugins: next => pluginHost = next,
                    scriptPipeline: scriptPipeline,
                    runningListeners: runningListeners,
                    managedStackOverride: managedStackOverride,
                    linuxTransportOverride: linuxTransportOverride,
                    stoppingToken: ct,
                    zoneOverride: zoneOverride).ConfigureAwait(false);
                configHash = AdminHost.ComputeConfigHash(configPath);
                AsyncConsole.WriteLine("Config reloaded.");
                await AsyncConsole.FlushAsync().ConfigureAwait(false);
                return new PlusReloadResult { Ok = true, ConfigHash = configHash };
            }
            catch (Exception ex)
            {
                hostStatus.MarkReloadFailed(ex.Message);
                AsyncConsole.WriteError("Config reload failed: " + ex.Message);
                return new PlusReloadResult { Ok = false, Error = SecretRedactor.Redact(ex.Message) };
            }
        }

        // Manager agent (Plus): when manager.url is set, the CLI supplies an applier that writes YAML to
        // the active config path and reloads. Last-known-good lives under StateDirectory; if the manager
        // is unreachable on first poll, ManagerAgent applies LKG in managed mode
        // (ManagerAgent.TryReadLastKnownGood / state/last-known-good.yaml).
        var managerUrl = plusOptions.GetValueOrDefault("manager.url");
        var managerStateDir = plusOptions.GetValueOrDefault("manager.stateDir")
                              ?? plusOptions.GetValueOrDefault("manager.stateDirectory")
                              ?? (string.IsNullOrEmpty(configDir)
                                  ? Path.Combine(Environment.CurrentDirectory, "state")
                                  : Path.Combine(configDir, "state"));
        IConfigApplier? configApplier = !string.IsNullOrWhiteSpace(managerUrl)
            ? new CliManagedConfigApplier(configPath, PerformReloadAsync)
            : null;

        configEditor = new CliConfigEditor(
            configPath,
            overlayStore,
            configEditGate,
            () => lastAppliedConfig,
            applied => lastAppliedConfig = applied,
            (config, ct) => ApplyRoutesClustersLiveAsync(
                config, proxy, clusterManager, routes, RefreshReverseProxy, ct),
            (_, _) => { });

        plusContext = new PlusActivationContext
        {
            HostStatus = hostStatus,
            RequestReload = PerformReloadAsync,
            RegisterMetricsAppender = metricsExposition.AddAppender,
            ProxyServer = proxy,
            ClusterManager = clusterManager,
            Options = plusOptions,
            Middleware = middleware,
            PolicyHandlers = policyHandlers,
            Policies = policies,
            Routes = routes,
            RefreshReverseProxy = RefreshReverseProxy,
            LatencyRecorder = loadBalancer,
            Logger = proxy.Logger,
            ConfigApplier = configApplier,
            StateDirectory = managerStateDir,
            ConfigEditor = configEditor,
        };
        var plusActive = await TryActivatePlusAsync(loaded.Config, plusContext).ConfigureAwait(false);
        grpcJsonTranscoder = plusContext.GrpcJsonTranscoder;

        RefreshReverseProxy();

        JsonAccessLogWriter? accessLog = null;
        MetricsHttpEndpoint? metricsEndpoint = null;
        var udpRelays = new List<UdpRelayListener>();
        XdsHostHandle? xdsHost = null;
        if (loaded.Config.Xds?.Server is not null)
        {
            if (!plusActive)
            {
                AsyncConsole.WriteError(
                    "xds requires plus.enabled: true and a loaded Plus module (titanium update --plus).");
                return 1;
            }

            loaded.Config.Server ??= new ServerConfig();
            loaded.Config.Server.ReloadListeners = true;
            var xdsStateDir = Path.Combine(managerStateDir, "xds");
            Directory.CreateDirectory(xdsStateDir);
            xdsHost = XdsHostHandle.TryStart(
                loaded.Config.Xds,
                loaded.Config,
                xdsStateDir,
                cfg =>
                {
                    // The snapshot only carries xDS resources; process-level server settings stay as configured.
                    cfg.Server ??= new ServerConfig();
                    cfg.Server.HotRestart ??= loaded.Config.Server?.HotRestart;
                    _ = ApplyXdsConfigGuardedAsync(
                        new XdsApplyTarget(cfg, proxy, clusterManager, routes, RefreshReverseProxy, runningListeners, () => pluginHost),
                        configEditGate, stoppingToken);
                },
                stoppingToken);
        }

        using var handoverCts = new CancellationTokenSource();
        try
        {
            // The admin port opens before the proxy binds, so /healthz answers and /readyz says 503
            // (listeners_not_bound) while the process starts.
            adminServer = AdminHost.TryStart(
                adminSetup,
                readiness,
                metricsExposition,
                () => AdminHost.BuildVersionInfo(configHash, plusActive));
            // Attach the sink before accept. Flat relays and session completion both write it, and
            // neither path subscribes AfterResponse (that would disable the flat relay).
            accessLog = TryStartAccessLog(proxy, loaded.Config.Server);
            try
            {
                proxy.Start();
            }
            catch (ProxyListenException ex)
            {
                AsyncConsole.WriteError(ListenFailureHint.Format(ex, loaded.Config, configPath));
                return 1;
            }

            if (previousProcess is null)
            {
                StartOptionalHttp3Listeners(proxy, runningListeners.Values, loaded.Config);
            }

            // Opt-in OS registration runs after Start() so the listener's port is final. The backend keeps
            // its own snapshot, so the original configuration returns on Stop()/process exit even if this
            // process is killed with a signal it handles.
            var systemProxyResult = ServerConfigApplier.TryRegisterSystemProxy(proxy,
                loaded.Config.Server?.SystemProxy);
            if (systemProxyResult is { } registration)
            {
                if (!registration.Succeeded)
                {
                    AsyncConsole.WriteError($"System proxy registration failed: {registration.Message}");
                    return 1;
                }

                AsyncConsole.WriteLine(registration.Message);
            }

            WarnInspectionRootExpiry(proxy);

            overloadHost.Apply(loaded.Config.Server?.Overload);

            if (previousProcess is not null && udpListeners.Count > 0)
            {
                var deferredUdp = udpListeners.ToList();
                udpListeners.Clear();
                deferredBinds.Add(() => StartUdpRelays(deferredUdp, udpRelays, clusterManager, loadBalancer));
            }

            StartUdpRelays(udpListeners, udpRelays, clusterManager, loadBalancer);
            try
            {
                metricsEndpoint = TryStartMetrics(metricsExposition, loaded.Config.Server);
            }
            catch (Exception ex) when (ex is SocketException or HttpListenerException or InvalidOperationException)
            {
                var metrics = loaded.Config.Server?.Metrics;
                var metricsHost = metrics?.Host ?? MetricsHttpEndpoint.DefaultHost;
                var metricsPort = metrics?.Port ?? MetricsHttpEndpoint.DefaultPort;
                AsyncConsole.WriteError(
                    $"Failed to bind metrics endpoint {metricsHost}:{metricsPort}: {ex.Message}. Set server.metrics.port to a free port.");
                return 1;
            }

            foreach (var running in runningListeners.Select(pair => pair.Value))
            {
                if (running.Config.Port == 0)
                {
                    var bound = running.Endpoint;
                    AsyncConsole.WriteLine($"Listener {bound.IpAddress}:{bound.Port} resolved from port 0");
                }
            }

            readiness.MarkListenersBound();

            // Bound and ready: only now is the previous process asked to drain, so a start that fails earlier
            // never takes the old process out of service.
            if (hotRestart is not null)
            {
                TakeOverFromPreviousProcess(hotRestart, hotRestartConfig!);
                if (previousProcess is { } previousPid && deferredBinds.Count > 0)
                {
                    StartDeferredBinds(previousPid, hotRestartPlatform!, deferredBinds, hotRestartConfig!, stoppingToken);
                }
            }

            StartAcmeIfConfigured(proxy, loaded.Config, stoppingToken);

            if (serviceMode)
            {
                AsyncConsole.WriteLine("Titanium proxy running (service mode).");
            }
            else
            {
                AsyncConsole.WriteLine("Titanium proxy running. Press Ctrl+C to stop.");
            }

            await AsyncConsole.FlushAsync().ConfigureAwait(false);
            try
            {
                await WaitForShutdownOrReloadAsync(
                    stoppingToken,
                    configPath,
                    watch,
                    onReload: async () => { _ = await PerformReloadAsync(stoppingToken).ConfigureAwait(false); },
                    onStopRequested: () =>
                    {
                        readiness.BeginDrain();
                        foreach (var relay in SnapshotRelays(udpRelays))
                        {
                            relay.BeginDrain();
                        }

                        // With no pre-stop delay, stop admitting on the signal thread so a probe
                        // that races DrainAsync is closed without a response (not fully proxied).
                        if ((adminSetup?.PreStopDelaySeconds ?? 0) <= 0)
                        {
                            proxy.StopAcceptingNewConnections();
                        }
                    },
                    extraWatchPaths: secretFiles,
                    loadedConfigHash: configHash,
                    onHandoverSignal: hotRestart is null
                        ? null
                        : () =>
                        {
                            handoverCts.Cancel();
                            // The successor already listens: stop receiving new connections right away.
                            proxy.CloseTcpListeners();
                        },
                    hotRestartPidFile: hotRestartConfig?.PidFile).ConfigureAwait(false);
            }
            finally
            {
                ConfigReloadGate.TryDeletePidFile(configPath);
            }

            // /readyz is already 503 (flipped by the signal). Keep serving for the pre-stop delay so the
            // load balancer removes this instance before the proxy stops accepting.
            await readiness.BeginDrainAsync(
                handoverCts.IsCancellationRequested ? TimeSpan.Zero : TimeSpan.FromSeconds(adminSetup?.PreStopDelaySeconds ?? 0),
                CancellationToken.None).ConfigureAwait(false);
            // After a hot-restart handover the old process serves its accepted connections for up to
            // handoverTimeoutSeconds, then exits; otherwise the normal drain timeout applies.
            var drainTimeout = TimeSpan.FromSeconds(
                handoverCts.IsCancellationRequested
                    ? hotRestartConfig?.HandoverTimeoutSeconds ?? DefaultHandoverTimeoutSeconds
                    : ResolveDrainTimeoutSeconds(loaded.Config.Server));
            await proxy.DrainAsync(drainTimeout).ConfigureAwait(false);
            await Task.WhenAll(SnapshotRelays(udpRelays).Select(relay => relay.DrainAsync(drainTimeout))).ConfigureAwait(false);
            await clusterManager.DisposeAsync().ConfigureAwait(false);
            return 0;
        }
        finally
        {
            foreach (var relay in SnapshotRelays(udpRelays))
            {
                await relay.DisposeAsync().ConfigureAwait(false);
            }

            adminServer?.Dispose();
            metricsEndpoint?.Dispose();
            accessLog?.Dispose();
            await overloadHost.DisposeAsync().ConfigureAwait(false);
            hotRestart?.ReleasePidFile();

            pluginHost.Dispose();
            if (xdsHost is not null)
            {
                await xdsHost.DisposeAsync();
            }
        }
    }

    internal const int DefaultHandoverTimeoutSeconds = 60;

    /// <summary>A copy of the started relays: a hot-restart deferred bind may still be adding to the list.</summary>
    private static UdpRelayListener[] SnapshotRelays(List<UdpRelayListener> relays)
    {
        lock (relays)
        {
            return relays.ToArray();
        }
    }

    private static void StartDeferredBinds(
        int previousPid,
        IHotRestartPlatform platform,
        List<Action> binds,
        HotRestartConfig config,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(config.HandoverTimeoutSeconds ?? DefaultHandoverTimeoutSeconds);
        var pending = binds.ToArray();
        _ = Task.Run(async () =>
        {
            var ok = await HotRestartDeferredBind.RunAsync(
                previousPid, platform, pending, timeout, TimeSpan.FromMilliseconds(250), AsyncConsole.WriteError,
                cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                AsyncConsole.WriteLine($"Hot restart: process {previousPid} exited; UDP and HTTP/3 listeners are up.");
            }
        }, CancellationToken.None);
    }

    private static void TakeOverFromPreviousProcess(HotRestartCoordinator coordinator, HotRestartConfig config)
    {
        try
        {
            var outcome = coordinator.TakeOver(TimeSpan.FromSeconds(Math.Min(config.HandoverTimeoutSeconds ?? DefaultHandoverTimeoutSeconds, 10)));
            switch (outcome)
            {
                case HotRestartHandover.SignaledPrevious:
                    AsyncConsole.WriteLine(
                        $"Hot restart: asked process {coordinator.PreviousPid} to drain and exit; this process owns {config.PidFile}.");
                    break;
                case HotRestartHandover.StalePidFile:
                    AsyncConsole.WriteLine($"Hot restart: ignored a stale {config.PidFile}; no previous process to hand over from.");
                    break;
                case HotRestartHandover.SignalFailed:
                    AsyncConsole.WriteError(
                        $"Hot restart: the previous process is alive but SIGUSR2 could not be delivered; both processes are serving. {config.PidFile} now names this process.");
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The proxy is already serving; a pid file problem must not take it down.
            AsyncConsole.WriteError("Hot restart handover failed: " + ex.Message);
        }
    }

    private static MetricsHttpEndpoint? TryStartMetrics(MetricsExposition exposition, ServerConfig? server)
    {
        if (server?.Metrics is not { Enabled: true } cfg)
        {
            return null;
        }

        var endpoint = MetricsHttpEndpoint.Create(exposition, cfg.Host, cfg.Port);
        endpoint.Start();
        AsyncConsole.WriteLine($"Metrics: http://{cfg.Host ?? MetricsHttpEndpoint.DefaultHost}:{endpoint.Port}/metrics");
        return endpoint;
    }

    private static JsonAccessLogWriter? TryStartAccessLog(ProxyServer proxy, ServerConfig? server)
    {
        var cfg = server?.AccessLog;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Path))
        {
            return null;
        }

        var sample = cfg.SampleRate ?? 1.0;
        if (sample <= 0)
        {
            return null;
        }

        // Flat relays time the exchange with a timestamp. Full request-timing capture stays off
        // unless LeastTime load balancing asks for it.
        var writer = new JsonAccessLogWriter(cfg.Path, sample);
        proxy.LiteAccessLogSink = writer.Sink;
        AsyncConsole.WriteLine($"Access log: {cfg.Path} (sample={sample:0.###})");
        return writer;
    }

    /// <summary>
    /// Reloads routes/clusters (and server settings) from <paramref name="configPath"/>.
    /// Validation failures throw before mutating <paramref name="routes"/> or the cluster manager.
    /// </summary>
    internal static async Task ReloadConfigAsync( // NOSONAR S107 -- Reload keeps established config wiring without an options bag.
        string configPath,
        ProxyServer proxy,
        ClusterManager clusterManager,
        List<RouteConfig> routes,
        List<IProxyMiddleware> middleware,
        LoadBalancer loadBalancer,
        Dictionary<string, string> plusOptions,
        Func<IGrpcJsonTranscoder?> getGrpc,
        Action<IGrpcJsonTranscoder?> setGrpc,
        Action refreshReverseProxy,
        List<RoutePolicyConfig>? policies = null,
        GeoIpResolverHost? geoIpHost = null,
        Action<TwpConfig>? onApplied = null,
        Func<PluginHost?>? getPlugins = null,
        Action<PluginHost>? setPlugins = null,
        List<string>? scriptPipeline = null,
        ConfigOverlayStore? overlayStore = null,
        CliConfigEditor? configEditor = null,
        SemaphoreSlim? configEditGate = null,
        Dictionary<ListenerKey, (ListenerConfig Config, ProxyEndPoint Endpoint)>? runningListeners = null,
        bool? managedStackOverride = null,
        LinuxTransportMode? linuxTransportOverride = null,
        CancellationToken stoppingToken = default,
        string? zoneOverride = null)
    {
        if (configEditGate is not null)
        {
            await configEditGate.WaitAsync(stoppingToken).ConfigureAwait(false);
        }

        try
        {
        var loaded = ConfigLoader.Load(configPath);
        loaded = new LoadedConfig
        {
            Path = loaded.Path,
            Dialect = loaded.Dialect,
            UnknownKeys = loaded.UnknownKeys,
            Config = CliConfigEditor.ResolveEffectiveConfig(configPath, overlayStore, configEditor),
        };
        var errors = TwpConfigValidator.Validate(loaded.Config);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join("; ", errors));
        }

        // A secret reference that cannot be read fails the reload, so the running config stays in force.
        var secretErrors = SecretResolver.Resolve(loaded.Config);
        if (secretErrors.Count > 0)
        {
            throw new InvalidOperationException(string.Join("; ", secretErrors));
        }

        WriteConfigWarnings(loaded);

        var desiredHttpListeners = loaded.Config.Listeners.Where(l => !IsUdpListener(l)).ToList();
        if (runningListeners is not null && loaded.Config.Server?.ReloadListeners != true
            && ListenerReconciler.DetectListenerChangeWithoutReload(
                runningListeners.ToDictionary(static k => k.Key, static k => k.Value.Config), desiredHttpListeners))
        {
            AsyncConsole.WriteError(
                "Listener definitions changed but server.reloadListeners is false; restart the process to apply listener changes.");
        }

        ZstdCodecRegistration.RegisterIfConfigured(loaded.Config.Server?.ResponseCompression);
        ServerConfigApplier.Apply(proxy, loaded.Config.Server);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, loaded.Config);
        ApplyManagedStackOverride(proxy, managedStackOverride);
        ApplyLinuxTransportOverride(proxy, linuxTransportOverride);
        if (loaded.Config.Plus?.Enabled == true)
        {
            geoIpHost?.Apply(loaded.Config.Server?.GeoIpDatabasePath, startup: false, warn: AsyncConsole.WriteError);
        }
        else
        {
            geoIpHost?.Apply(null, startup: false, warn: AsyncConsole.WriteError);
        }
        clusterManager.LocalZone = ResolveLocalZone(loaded.Config.Server, zoneOverride);
        var host = ConfigHosts.GetValue(clusterManager, static _ => new ProxyConfigHost());
        host.RememberAppliedClusters(clusterManager.Snapshot.Clusters.Values.ToList());

        var snapshot = new Titanium.Web.Proxy.Abstractions.Configuration.ProxyConfigSnapshot
        {
            Routes = loaded.Config.Routes.ToList(),
            Clusters = loaded.Config.Clusters.ToList(),
        };

        // Plugins load before anything is swapped, so a plugin that fails to load fails the reload and the running
        // config (and its plugins) stays in force.
        var nextPlugins = setPlugins is null ? null : PluginHost.Load(loaded.Config.Plugins, new LateBoundProxyLogger(proxy));
        PluginHost? previousPlugins = null;
        List<string>? previousPipeline = null;
        var swapped = false;
        try
        {
            // Scripts named by scriptPipeline or a listener's streamFilters must exist in the new plugin set, so the
            // swap below never builds a pipeline around a plugin that is gone.
            if (nextPlugins is not null)
            {
                ValidateScriptWiring(loaded.Config, nextPlugins);
            }

            await host.ApplyAsync(snapshot, clusterManager, options =>
            {
                // Swap policies together with routes. A failed apply leaves both as they were, and no request
                // sees a route naming a policy that has already been replaced.
                if (policies is not null)
                {
                    policies.Clear();
                    if (loaded.Config.Policies is not null)
                    {
                        foreach (var policy in loaded.Config.Policies)
                        {
                            policies.Add(policy);
                        }
                    }
                }

                // Plugins swap with routes too, so no request sees a route naming a plugin of the other generation.
                previousPlugins = getPlugins?.Invoke();
                if (nextPlugins is not null)
                {
                    setPlugins!(nextPlugins);
                    swapped = true;
                }

                if (scriptPipeline is not null)
                {
                    previousPipeline = scriptPipeline.ToList();
                    scriptPipeline.Clear();
                    scriptPipeline.AddRange(loaded.Config.ScriptPipeline ?? []);
                }

                ReplaceRoutes(routes, options.Routes ?? []);
                refreshReverseProxy();
            }, stoppingToken).ConfigureAwait(false);
        }
        catch
        {
            if (swapped && previousPlugins is not null)
            {
                setPlugins!(previousPlugins);
            }

            if (previousPipeline is not null && scriptPipeline is not null)
            {
                scriptPipeline.Clear();
                scriptPipeline.AddRange(previousPipeline);
            }

            nextPlugins?.Dispose();
            throw;
        }

        // Calls in flight finish on the old plugins; the last one out disposes them and unloads their contexts.
        previousPlugins?.Retire();
        CertificateBootstrap.ApplySniItems(proxy, loaded.Config.Certificates);

        // Listeners last (clusters and routes first, listeners after): a new listener never receives traffic for a
        // route that is not installed yet. A failed bind is rolled back inside the reconciler and fails the reload.
        if (runningListeners is not null && loaded.Config.Server?.ReloadListeners == true)
        {
            ReconcileListeners(proxy, loaded.Config, desiredHttpListeners, runningListeners, getPlugins);
        }

        onApplied?.Invoke(loaded.Config);
        _ = middleware;
        _ = loadBalancer;
        _ = plusOptions;
        _ = getGrpc;
        _ = setGrpc;
        }
        finally
        {
            configEditGate?.Release();
        }
    }

    internal static async Task ApplyRoutesClustersLiveAsync(
        TwpConfig config,
        ProxyServer proxy,
        ClusterManager clusterManager,
        List<RouteConfig> routes,
        Action refreshReverseProxy,
        CancellationToken cancellationToken)
    {
        var host = ConfigHosts.GetValue(clusterManager, static _ => new ProxyConfigHost());
        var snapshot = new Titanium.Web.Proxy.Abstractions.Configuration.ProxyConfigSnapshot
        {
            Routes = config.Routes.ToList(),
            Clusters = config.Clusters.ToList(),
        };
        await host.ApplyAsync(snapshot, clusterManager, options =>
        {
            ReplaceRoutes(routes, options.Routes ?? []);
            refreshReverseProxy();
        }, cancellationToken).ConfigureAwait(false);
        _ = proxy;
    }

    /// <summary>
    ///     Makes the running listeners match <paramref name="desired" />. An empty desired list while listeners are
    ///     running is refused: it means "no listener data yet" (an xDS server that has not sent LDS, a half-edited file),
    ///     and acting on it would take the proxy off the network.
    /// </summary>
    private static void ReconcileListeners(
        ProxyServer proxy,
        TwpConfig config,
        List<ListenerConfig> desired,
        Dictionary<ListenerKey, (ListenerConfig Config, ProxyEndPoint Endpoint)> running,
        Func<PluginHost?>? getPlugins)
    {
        if (desired.Count == 0 && running.Count > 0)
        {
            AsyncConsole.WriteError(
                "Listener reconcile skipped: the new config has no listeners, keeping the running ones.");
            return;
        }

        var reusePort = config.Server?.HotRestart?.Enabled == true;
        ListenerReconciler.Apply(
            desired,
            running,
            listener => AddListener(proxy, listener, getPlugins, reusePort),
            proxy.RemoveEndPoint);
    }

    private readonly record struct XdsApplyTarget(
        TwpConfig Config,
        ProxyServer Proxy,
        ClusterManager ClusterManager,
        List<RouteConfig> Routes,
        Action RefreshReverseProxy,
        Dictionary<ListenerKey, (ListenerConfig Config, ProxyEndPoint Endpoint)> RunningListeners,
        Func<PluginHost?> GetPlugins);

    private static async Task ApplyAcceptedXdsAsync(XdsApplyTarget target, CancellationToken cancellationToken)
    {
        target.Config.Server ??= new ServerConfig();
        target.Config.Server.ReloadListeners = true;
        var desiredHttpListeners = target.Config.Listeners.Where(l => !IsUdpListener(l)).ToList();

        // Clusters and routes first, listeners last (xDS order CDS, EDS, RDS, then LDS).
        await ApplyRoutesClustersLiveAsync(
            target.Config, target.Proxy, target.ClusterManager, target.Routes, target.RefreshReverseProxy,
            cancellationToken).ConfigureAwait(false);
        ReconcileListeners(
            target.Proxy, target.Config, desiredHttpListeners, target.RunningListeners, target.GetPlugins);

        // SDS certificates (and the file's own SNI items) go onto the listeners that now exist.
        CertificateBootstrap.ApplySniItems(target.Proxy, target.Config.Certificates);
    }

    /// <summary>
    ///     Applies an xDS snapshot under the config edit gate, so it cannot interleave with a file reload or a dashboard
    ///     edit, and never lets an exception escape (the callback is fire-and-forget).
    /// </summary>
    private static async Task ApplyXdsConfigGuardedAsync(
        XdsApplyTarget target,
        SemaphoreSlim configEditGate,
        CancellationToken cancellationToken)
    {
        try
        {
            await configEditGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var errors = TwpConfigValidator.Validate(target.Config);
                if (errors.Count > 0)
                {
                    AsyncConsole.WriteError("xDS snapshot rejected: " + string.Join("; ", errors));
                    return;
                }

                await ApplyAcceptedXdsAsync(target, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                configEditGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            AsyncConsole.WriteError("xDS snapshot apply failed: " + ex.Message);
        }
    }

    private static readonly JsonSerializerOptions CloneListenerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static ListenerConfig CloneListener(ListenerConfig listener) =>
        JsonSerializer.Deserialize<ListenerConfig>(ListenerReconciler.CanonicalJson(listener), CloneListenerOptions)
        ?? new ListenerConfig { Host = listener.Host, Port = listener.Port, Type = listener.Type };

    private static string ResolveOverlayPath(TwpConfig config, string? configDir)
    {
        var explicitPath = config.Plus?.ControlPlane?.OverlayPath;
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.IsPathRooted(explicitPath)
                ? explicitPath
                : Path.Combine(configDir ?? Environment.CurrentDirectory, explicitPath);
        }

        var stateDir = config.Plus?.Options?.GetValueOrDefault("manager.stateDir")
                       ?? config.Plus?.Options?.GetValueOrDefault("manager.stateDirectory")
                       ?? Path.Combine(configDir ?? Environment.CurrentDirectory, "state");
        return Path.Combine(stateDir, "overlay.json");
    }

    internal static int ResolveDrainTimeoutSeconds(ServerConfig? server)
    {
        var drainSeconds = server?.DrainTimeoutSeconds ?? 10;
        return drainSeconds < 0 ? 0 : drainSeconds;
    }

    /// <summary>
    ///     Runtime state that decides whether reverse-proxy features are active. A plain <c>forwardHost</c>
    ///     listener has none of these, so <see cref="ProxyServer.ReverseProxy" /> stays null and the H3 flat
    ///     runner and terminate-lite fast paths stay eligible.
    /// </summary>
    internal sealed class ReverseProxyWiring
    {
        internal IReadOnlyCollection<RouteConfig> Routes { get; init; } = [];
        internal IClusterManager ClusterManager { get; init; } = new ClusterManager();
        internal IReadOnlyCollection<IProxyMiddleware> Middleware { get; init; } = [];
        internal IGrpcJsonTranscoder? GrpcJsonTranscoder { get; init; }
        internal IReadOnlyCollection<RoutePolicyConfig>? Policies { get; init; }
        internal IReadOnlyCollection<IRoutePolicyHandler>? PolicyHandlers { get; init; }
        internal IReadOnlyDictionary<string, IProxyMiddleware>? RoutePlugins { get; init; }
        internal IScriptPhaseHost? ScriptPipeline { get; init; }
        internal IFleetRateStore? FleetRateStore { get; init; }
        internal IGeoIpResolver? GeoIpResolver { get; init; }

        // Clusters can be added at runtime (Plus service discovery, control plane snapshot PUT, xDS, admin/dashboard
        // edits, manager agent), but every one of those paths re-invokes RefreshReverseProxy after applying the new
        // cluster set, so this point-in-time count is re-evaluated and the reverse-proxy options are wired then.
        internal bool IsActive =>
            Routes.Count > 0
            || ClusterManager.Snapshot.Clusters.Count > 0
            || Middleware.Count > 0
            || GrpcJsonTranscoder is not null
            || Policies is { Count: > 0 }
            || PolicyHandlers is { Count: > 0 }
            || RoutePlugins is { Count: > 0 }
            || ScriptPipeline is not null
            || FleetRateStore is not null
            || GeoIpResolver is not null;
    }

    /// <summary>
    ///     Assigns <see cref="ProxyServer.ReverseProxy" /> only when reverse-proxy features are active. A plain
    ///     <c>forwardHost</c> listener leaves it null so the H3 flat runner and terminate-lite fast paths stay eligible.
    /// </summary>
    internal static void ApplyReverseProxy(ProxyServer proxy, ReverseProxyWiring wiring, LoadBalancer loadBalancer)
    {
        proxy.ReverseProxy = wiring.IsActive
            ? BuildReverseProxyOptions(
                wiring.Routes, wiring.ClusterManager, loadBalancer, wiring.Middleware, wiring.GrpcJsonTranscoder,
                wiring.Policies, wiring.PolicyHandlers, wiring.RoutePlugins, wiring.ScriptPipeline,
                wiring.FleetRateStore, wiring.GeoIpResolver)
            : null;
    }

    internal static ReverseProxyOptions BuildReverseProxyOptions( // NOSONAR S107 -- Reverse-proxy wiring keeps dependencies explicit without an options bag.
        IReadOnlyCollection<RouteConfig> routes,
        IClusterManager clusterManager,
        LoadBalancer loadBalancer,
        IReadOnlyCollection<IProxyMiddleware> middleware,
        IGrpcJsonTranscoder? grpcJsonTranscoder,
        IReadOnlyCollection<RoutePolicyConfig>? policies = null,
        IReadOnlyCollection<IRoutePolicyHandler>? policyHandlers = null,
        IReadOnlyDictionary<string, IProxyMiddleware>? routePlugins = null,
        IScriptPhaseHost? scriptPipeline = null,
        IFleetRateStore? fleetRateStore = null,
        IGeoIpResolver? geoIpResolver = null)
    {
        var snapClusters = clusterManager.Snapshot.Clusters;
        return new ReverseProxyOptions
        {
            Routes = routes.Count > 0 ? routes.ToArray() : null,
            Policies = policies is { Count: > 0 } ? policies.ToArray() : null,
            Clusters = snapClusters.Count > 0 ? snapClusters.Values.ToList() : null,
            ClusterManager = clusterManager,
            RouteMatcher = new RouteMatcher(),
            LoadBalancer = loadBalancer,
            TransformEngine = new TransformEngine(),
            Middleware = middleware.Count > 0 ? middleware.ToArray() : null,
            LatencyRecorder = loadBalancer,
            GrpcJsonTranscoder = grpcJsonTranscoder,
            PolicyHandlers = policyHandlers is { Count: > 0 } ? policyHandlers.ToArray() : null,
            RoutePlugins = routePlugins is { Count: > 0 } ? routePlugins : null,
            ScriptPipeline = scriptPipeline,
            FleetRateStore = fleetRateStore,
            GeoIpResolver = geoIpResolver,
        };
    }

    /// <summary>
    /// The listener-wide script pipeline for the plugins <paramref name="names"/> lists, in order: null for none, the
    /// plugin itself for one, and a <see cref="ScriptPhaseHostChain"/> for several. The plugins stay in
    /// <c>RoutePlugins</c> too, so a route can still list one in <c>middleware</c>.
    /// </summary>
    internal static IScriptPhaseHost? BuildScriptPipeline(PluginHost plugins, IReadOnlyCollection<string>? names)
    {
        if (names is not { Count: > 0 })
        {
            return null;
        }

        var hosts = new List<IScriptPhaseHost>(names.Count);
        foreach (var name in names)
        {
            hosts.Add(plugins.GetScriptHost(name) ??
                      throw new InvalidOperationException($"scriptPipeline: plugin '{name}' is not a loaded script plugin."));
        }

        return hosts.Count == 1 ? hosts[0] : new ScriptPhaseHostChain(hosts);
    }

    /// <summary>
    /// Checks that every plugin <c>scriptPipeline</c> and every listener's <c>streamFilters</c> names is a loaded script
    /// plugin that can run there. Throws <see cref="InvalidOperationException"/> naming the first one that cannot.
    /// </summary>
    internal static void ValidateScriptWiring(TwpConfig config, PluginHost plugins)
    {
        _ = BuildScriptPipeline(plugins, config.ScriptPipeline?.ToList());
        foreach (var listener in config.Listeners)
        {
            var missingFilter = (listener.StreamFilters ?? []).FirstOrDefault(n => !plugins.CanFilterStreams(n));
            if (missingFilter is not null)
            {
                throw new InvalidOperationException(
                    $"Listener port {listener.Port}: streamFilters plugin '{missingFilter}' is not a loaded script plugin.");
            }
        }
    }

    /// <summary>In-place route list swap used by SIGHUP reload (and unit tests).</summary>
    internal static void ReplaceRoutes(List<RouteConfig> routes, IEnumerable<RouteConfig> next)
    {
        routes.Clear();
        foreach (var r in next)
        {
            routes.Add(r);
        }
    }

    internal static int PrintHelp()
    {
        AsyncConsole.WriteLine("""
            titanium run -c <config> [-v|--verbose] [--service] [--name <service-name>] [--watch]

              -c, --config   Path to twp.yaml / .json / .twp / .conf (required).
              -v, --verbose  Enable debug console logging.
              --service      Run as an OS service worker (used by `titanium service install`).
              --name         Windows SCM service name when --service is set (default: titanium).
              --watch        Debounced reload when the config file changes (off by default).
              --managed-stack [true|false]
                             Use Titanium's TLS and QUIC stacks. Also reads TITANIUM_MANAGED_STACK
                             (1, true, 0, or false). The flag wins, then the variable, then the config file,
                             then the library default, which is on. 0 or false selects the platform stacks.
                             Fingerprint shaping and terminating QUIC from raw datagrams need these stacks.
                             The platform APIs do not expose the ClientHello layout or those datagrams.
                             While FIPS mode is on, Start falls back to the platform stacks unless
                             TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1. A config file that explicitly turns
                             the stacks on under FIPS without that override is rejected at validation.
                             With the override the handshake uses the FIPS-approved algorithm set.
                             They are not a FIPS-validated module.
              --linux-transport <Auto|Epoll|IoUring|NetworkStream>
                             Linux socket transport. Applied after the config file.
                             Auto uses io_uring when TITANIUM_IO_URING=1, the socket stream when
                             TITANIUM_LINUX_EPOLL=0, and epoll otherwise.
                             Other operating systems keep the socket stream.

            Starts the proxy and blocks until Ctrl+C, SIGTERM, or the service manager stops it.
            With server.admin enabled, /readyz answers 503 as soon as a stop is requested, then the
            pre-stop delay runs before the drain.
            Reload routes/clusters without restart: `titanium reload -c <config>` (all OS),
            Unix SIGHUP, or systemd `systemctl reload` when installed as a service.
            """);
        CliHelp.WriteDocsFooter();
        return 0;
    }

    internal static string ParseConfigPath(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if ((args[i] is "-c" or "--config") && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        throw new ArgumentException("Missing required -c <config-path>.");
    }

    internal static bool ParseVerbose(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "-v" or "--verbose")
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ParseServiceMode(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--service")
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ParseWatch(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--watch")
            {
                return true;
            }
        }

        return false;
    }

    internal static string? ParseServiceName(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--name" && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary>
    /// When YAML has no file log, enable a default file sink on Windows (SCM has no console)
    /// and keep console on Linux/macOS so journald / launchd capture stdout.
    /// </summary>
    internal static void ApplyServiceLoggingDefaults(ProxyServer proxy, LoggingConfig? logging)
    {
        var hasFile = logging is { EnableFile: true } && !string.IsNullOrWhiteSpace(logging.FilePath);
        if (hasFile)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Titanium",
                "logs");
            Directory.CreateDirectory(dir);
            proxy.Logging.Enabled = true;
            proxy.Logging.EnableFile = true;
            proxy.Logging.FilePath = Path.Combine(dir, "titanium.log");
            if (proxy.Logging.MinimumLevel > Microsoft.Extensions.Logging.LogLevel.Information)
            {
                proxy.Logging.MinimumLevel = Microsoft.Extensions.Logging.LogLevel.Information;
            }

            proxy.ApplyLoggingConfiguration();
            return;
        }

        // Linux journald / macOS launchd StandardOutPath: ensure console is on.
        if (!proxy.Logging.Enabled || !proxy.Logging.EnableConsole)
        {
            proxy.Logging.Enabled = true;
            proxy.Logging.EnableConsole = true;
            if (proxy.Logging.MinimumLevel > Microsoft.Extensions.Logging.LogLevel.Information)
            {
                proxy.Logging.MinimumLevel = Microsoft.Extensions.Logging.LogLevel.Information;
            }

            proxy.ApplyLoggingConfiguration();
        }
    }

#pragma warning disable CA1068 // Token stays first so POSIX signal registration can observe the run CTS.
    private static async Task WaitForShutdownOrReloadAsync( // NOSONAR CA1068 -- Token stays first so POSIX signal registration can observe the run CTS.
        CancellationToken stoppingToken,
        string configPath,
        bool watch,
        Func<Task>? onReload,
        Action? onStopRequested = null,
        IReadOnlyList<string>? extraWatchPaths = null,
        string? loadedConfigHash = null,
        Action? onHandoverSignal = null,
        string? hotRestartPidFile = null)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void RequestStop()
        {
            // Flip readiness first and synchronously, so /readyz is 503 before any drain work starts.
            onStopRequested?.Invoke();
            tcs.TrySetResult();
        }

        ConsoleCancelEventHandler? cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            RequestStop();
        };
        Console.CancelKeyPress += cancelHandler;

        using var reg = stoppingToken.CanBeCanceled
            ? stoppingToken.Register(RequestStop)
            : default;

        PosixSignalRegistration? sigTerm = null;
        PosixSignalRegistration? sigInt = null;
        PosixSignalRegistration? sigHup = null;
        HotRestartHandoverWatch? handoverWatch = null;
        EventWaitHandle? winReload = null;
        RegisteredWaitHandle? winReloadWait = null;
        ContentWatcher? contentWatcher = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    RequestStop();
                });
                sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
                {
                    ctx.Cancel = true;
                    RequestStop();
                });
                if (onHandoverSignal is not null && OperatingSystem.IsLinux()
                    && !string.IsNullOrWhiteSpace(hotRestartPidFile))
                {
                    // PosixSignalRegistration cannot register SIGUSR2 (throws "Operation not supported").
                    // Watch the pid file: when a successor takes over it, stop accepting and drain.
                    handoverWatch = HotRestartHandoverWatch.Start(
                        hotRestartPidFile, Environment.ProcessId, new LinuxHotRestartPlatform(),
                        () =>
                        {
                            onHandoverSignal();
                            RequestStop();
                        });
                }
                if (onReload is not null)
                {
                    // Reset an inherited ignore (nohup) right before registration; see InheritedSighup.
                    InheritedSighup.ResetIgnore();
                    sigHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx =>
                    {
                        // Cancel default terminate-on-HUP so reload can complete.
                        ctx.Cancel = true;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await onReload().ConfigureAwait(false);
                            }
                            catch
                            {
                                // Reload errors are logged by caller.
                            }
                        }, stoppingToken);
                    });
                    Console.WriteLine("sighup-handler-registered");
                    // Pid file and the ready line follow the handler. A reload that reads the pid
                    // file before SIGHUP is registered hits the default terminate action.
                    ConfigReloadGate.WritePidFile(configPath, Environment.ProcessId);
                    Console.WriteLine("awaiting-shutdown-or-reload");
                    // Diagnostic flush must not use stoppingToken: cancel can already be requested
                    // (Register fired RequestStop) and FlushAsync would throw TaskCanceledException.
                    await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            else if (onReload is not null)
            {
                winReload = ConfigReloadGate.CreateWindowsReloadEvent(configPath, out _);
                winReloadWait = ThreadPool.RegisterWaitForSingleObject(
                    winReload,
                    (_, _) =>
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await onReload().ConfigureAwait(false);
                            }
                            catch
                            {
                                // Reload errors are logged by caller.
                            }
                        }, stoppingToken);
                    },
                    state: null,
                    millisecondsTimeOutInterval: -1,
                    executeOnlyOnce: false);
                Console.WriteLine("windows-reload-handler-registered");
                // Pid file and the ready line follow the named event so titanium reload cannot signal too early.
                ConfigReloadGate.WritePidFile(configPath, Environment.ProcessId);
                Console.WriteLine("awaiting-shutdown-or-reload");
                await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (watch && onReload is not null)
            {
                // Watches the config and any secret files by content, so a ConfigMap or Secret symlink swap
                // (..data) reloads once. A failed reload keeps the running config; the next change retries.
                var watched = new List<string> { configPath };
                if (extraWatchPaths is not null)
                {
                    watched.AddRange(extraWatchPaths);
                }

                contentWatcher = new ContentWatcher(
                    watched,
                    onReload,
                    onError: ex => AsyncConsole.WriteError("Config reload failed: " + ex.Message));
                Console.WriteLine("config-watch-enabled");
                await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);

                // The watcher takes its baseline when it starts. A change between the load and now would never
                // differ from that baseline, so the running config would stay stale until the next change.
                if (!string.IsNullOrEmpty(loadedConfigHash) &&
                    AdminHost.ComputeConfigHash(configPath) is { Length: > 0 } currentHash &&
                    !string.Equals(currentHash, loadedConfigHash, StringComparison.Ordinal))
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await onReload().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Reload errors are logged by caller.
                        }
                    }, stoppingToken);
                }
            }

            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            sigTerm?.Dispose();
            sigInt?.Dispose();
            sigHup?.Dispose();
            handoverWatch?.Dispose();
            winReloadWait?.Unregister(null);
            winReload?.Dispose();
            contentWatcher?.Dispose();
        }
    }
#pragma warning restore CA1068

    /// <summary>
    ///     Warns when the inspection (MITM) root is expired or within 30 days of expiry.
    ///     Served listener certificates are covered separately by <see cref="CertificateBootstrap"/>.
    /// </summary>
    internal static void WarnInspectionRootExpiry(ProxyServer proxy)
    {
        var root = proxy.CertificateManager.RootCertificate;
        if (root is null)
        {
            return;
        }

        var remaining = root.NotAfter - DateTime.Now;
        if (proxy.CertificateManager.RootCertificateWasReplacedDueToExpiry || remaining <= TimeSpan.Zero)
        {
            var message =
                "Inspection root CA expired and was replaced; trust the new root before decrypting HTTPS.";
            proxy.Logger.LogWarning("{Message}", message);
            AsyncConsole.WriteError(message);
            return;
        }

        if (remaining <= TimeSpan.FromDays(30))
        {
            var days = Math.Max(0, (int)Math.Ceiling(remaining.TotalDays));
            var message =
                $"Inspection root CA expires in {days} day(s); rotate the root before then.";
            proxy.Logger.LogWarning("{Message}", message);
            AsyncConsole.WriteLine(message);
        }
    }

    private static void StartAcmeIfConfigured(ProxyServer proxy, TwpConfig config,
        CancellationToken stoppingToken = default)
    {
        if (config.Certificates is not { AcmeEmail: not null, AcmeDomain: not null } certs)
        {
            return;
        }

        var envDirectory = Environment.GetEnvironmentVariable("TITANIUM_ACME_DIRECTORY");
        var directory = string.IsNullOrWhiteSpace(envDirectory) ? certs.AcmeDirectory : envDirectory;
        if (string.IsNullOrWhiteSpace(directory) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TITANIUM_ACME_CERT_PATH")))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await CertificateBootstrap.RunAcmeRenewalLoopAsync(proxy, certs, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host is shutting down.
            }
            catch (Exception ex)
            {
                AsyncConsole.WriteError($"ACME IssueOrRenew failed: {ex.Message}");
            }
        }, stoppingToken);
    }

    internal static void ConfigureProxyFlags(ProxyServer proxy, TwpConfig config, bool requiresSessionPath)
    {
        // Session-path features force interception (transforms / static files / ACME).
        if (requiresSessionPath)
        {
            proxy.EnableHttpInterception = true;
        }

        // LeastTime LB needs per-request timing for EWMA latency.
        if (ConfigNeedsRequestTimingCapture(config))
        {
            proxy.EnableRequestTimingCapture = true;
        }

        // HTTP/2: server.enableHttp2 is the base; any listener false still forces off.
        if (config.Listeners.Any(l => l.EnableHttp2 == false))
        {
            proxy.EnableHttp2 = false;
        }

        // HTTP/3: server.enableHttp3 false wins; otherwise enable when the managed QUIC stack or
        // MsQuic is available, unless a listener sets enableHttp3: false. server.enableHttp3 true
        // already applied TryEnable in applier.
        if (config.Server?.EnableHttp3 == false || !ShouldEnableHttp3(config))
        {
            proxy.SetHttp3Enabled(false);
        }
        else if (!proxy.EnableHttp3)
        {
            proxy.TryEnableHttp3IfSupported();
        }
    }

    /// <summary>Returns true when the Plus module loaded and applied.</summary>
    private static async Task<bool> TryActivatePlusAsync(TwpConfig config, PlusActivationContext context)
    {
        if (config.Plus?.Enabled != true)
        {
            return false;
        }

        var plus = PlusLoader.TryLoad(out var warning);
        if (warning is not null)
        {
            AsyncConsole.WriteError(warning);
        }

        if (plus is null)
        {
            return false;
        }

        try
        {
            plus.Apply(context);
        }
        catch (Exception ex)
        {
            // Surface plugin failures (missing gRPC descriptor, bad JWKS URL, …) instead of
            // continuing as a half-activated edge with silent Plus drop.
            AsyncConsole.WriteError("Plus activation failed: " + ex.Message);
            throw;
        }

        return true;
    }

    /// <summary>
    /// Resolves Plus file paths (e.g. gRPC descriptor sets) against the config directory so
    /// relative paths keep working after <see cref="Directory.SetCurrentDirectory"/>.
    /// </summary>
    internal static void ResolvePlusRelativePaths(
        Dictionary<string, string> plusOptions,
        string? configDir)
    {
        if (string.IsNullOrEmpty(configDir) || plusOptions.Count == 0)
        {
            return;
        }

        foreach (var key in PlusRelativePathKeys)
        {
            if (!plusOptions.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (Path.IsPathRooted(raw))
            {
                continue;
            }

            plusOptions[key] = Path.GetFullPath(Path.Combine(configDir, raw));
        }
    }

    internal static void ApplyLogging(ProxyServer proxy, LoggingConfig? logging, bool verbose)
    {
        if (logging is not null)
        {
            proxy.Logging.Enabled = logging.Enabled;
            if (Enum.TryParse<LogLevel>(logging.MinimumLevel, ignoreCase: true, out var level))
            {
                proxy.Logging.MinimumLevel = level;
            }

            proxy.Logging.EnableConsole = logging.EnableConsole;
            proxy.Logging.EnableConsoleColors = logging.EnableConsoleColors;
            proxy.Logging.EnableFile = logging.EnableFile;
            if (!string.IsNullOrWhiteSpace(logging.FilePath))
            {
                proxy.Logging.FilePath = logging.FilePath;
            }

            if (logging.MaxFileSizeBytes is long maxSize)
            {
                proxy.Logging.MaxFileSizeBytes = maxSize;
            }

            if (logging.MaxRolledFiles is int maxFiles)
            {
                proxy.Logging.MaxRolledFiles = maxFiles;
            }

            if (logging.QueueCapacity is int queueCapacity)
            {
                proxy.Logging.QueueCapacity = queueCapacity;
            }
        }
        else
        {
#if DEBUG
            // Debug builds: quiet Error+console so misconfig is visible while developing.
            proxy.Logging.Enabled = true;
            proxy.Logging.MinimumLevel = LogLevel.Error;
            proxy.Logging.EnableConsole = true;
#else
            // Release/published: zero overhead unless YAML logging: or --verbose opts in.
            proxy.Logging.Enabled = false;
#endif
        }

        if (verbose)
        {
            proxy.Logging.Enabled = true;
            proxy.Logging.MinimumLevel = LogLevel.Debug;
            proxy.Logging.EnableConsole = true;
        }

        proxy.ApplyLoggingConfiguration();
    }

    private static bool IsUdpListener(ListenerConfig listener) =>
        string.Equals(listener.Type?.Trim(), "udp", StringComparison.OrdinalIgnoreCase);

    private static void StartUdpRelays(
        List<ListenerConfig> configs, List<UdpRelayListener> started, ClusterManager clusterManager, LoadBalancer loadBalancer)
    {
        foreach (var listener in configs)
        {
            var options = BuildUdpOptions(listener);
            var relay = new UdpRelayListener(options, clusterManager, loadBalancer);
            lock (started)
            {
                started.Add(relay);
            }

            relay.Start();
            var target = string.IsNullOrWhiteSpace(options.ClusterId)
                ? $"{options.ForwardHost}:{options.ForwardPort}"
                : $"cluster {options.ClusterId}";
            AsyncConsole.WriteLine($"Listener {relay.LocalEndPoint} udp -> {target}");
        }
    }

    internal static UdpRelayOptions BuildUdpOptions(ListenerConfig listener)
    {
        var host = listener.Host ?? DefaultBindHost;
        var options = new UdpRelayOptions
        {
            BindAddress = host is DefaultBindHost or "*" ? IPAddress.Any : IPAddress.Parse(host),
            Port = listener.Port,
            ClusterId = listener.ClusterId,
            ForwardHost = listener.ForwardHost,
            ForwardPort = listener.ForwardPort ?? 0,
        };
        if (listener.IdleTimeoutSeconds is int idle)
        {
            options.IdleTimeout = TimeSpan.FromSeconds(idle);
        }

        if (listener.MaxSessions is int maxSessions)
        {
            options.MaxSessions = maxSessions;
        }

        if (listener.MaxSessionsPerClient is int perClient)
        {
            options.MaxSessionsPerClient = perClient;
        }

        if (listener.MaxDatagramBytes is int maxBytes)
        {
            options.MaxDatagramBytes = maxBytes;
        }

        if (listener.MaxDatagramsPerSecondPerClient is int rate)
        {
            options.MaxDatagramsPerSecondPerClient = rate;
        }

        return options;
    }

    private static ProxyEndPoint AddListener(
        ProxyServer proxy,
        ListenerConfig listener,
        Func<PluginHost?>? currentPlugins = null,
        bool reusePort = false,
        Action<Action>? deferHttp3 = null)
    {
        var host = listener.Host ?? DefaultBindHost;
        var ip = host is DefaultBindHost or "*"
            ? IPAddress.Any
            : IPAddress.Parse(host);

        var kind = ResolveListenerKind(listener);
        ProxyEndPoint endPoint = CreateEndPoint(kind, ip, listener, proxy);

        endPoint.ReusePort = reusePort;
        ApplyListenerOverrides(endPoint, listener);
        var autoHttp3 = ConfigureHttp3Activation(proxy, endPoint, listener, deferHttp3);

        ApplyStreamFilters(endPoint, listener, currentPlugins);
        proxy.AddEndPoint(endPoint);
        if (autoHttp3 && proxy.ProxyRunning && proxy.EnableHttp3)
        {
            StartOptionalHttp3(proxy, (TransparentProxyEndPoint)endPoint, listener);
        }

        if (endPoint is TransparentProxyEndPoint { ForwardHost: not null } transparent)
        {
            string mode;
            if (!listener.DecryptSsl)
            {
                mode = "transparent";
            }
            else if (transparent.ForwardCleartext)
            {
                mode = "TLS-terminate";
            }
            else
            {
                mode = "TLS-reencrypt";
            }

            AsyncConsole.WriteLine(
                $"Listener {host}:{listener.Port} {mode} ForwardHost={transparent.ForwardHost}:{transparent.ForwardPort ?? (transparent.ForwardCleartext ? 80 : 443)}");
        }
        else
        {
            AsyncConsole.WriteLine($"Listener {host}:{listener.Port} {kind} decryptSsl={listener.DecryptSsl}");
        }

        return endPoint;
    }

    private static ProxyEndPoint CreateEndPoint(string kind, IPAddress ip, ListenerConfig listener, ProxyServer proxy) =>
        kind switch
        {
            "socks" => CreateSocksEndPoint(ip, listener),
            "quic" or "transparent-quic" => CreateQuicEndPoint(ip, listener),
            "explicit-quic" => CreateExplicitQuicEndPoint(ip, listener),
            "transparent" => CreateTransparentEndPoint(ip, listener, proxy),
            "masque" => CreateMasqueEndPoint(ip, listener),
            "webtransport" => CreateWebTransportEndPoint(ip, listener),
            "explicit" => CreateExplicitEndPoint(ip, listener),
            _ when !string.IsNullOrEmpty(listener.ForwardHost) => CreateTransparentEndPoint(ip, listener, proxy),
            _ => CreateExplicitEndPoint(ip, listener),
        };

    private static bool ConfigureHttp3Activation(ProxyServer proxy, ProxyEndPoint endPoint,
        ListenerConfig listener, Action<Action>? deferHttp3)
    {
        var autoHttp3 = deferHttp3 is null
            && listener.EnableHttp3 is null
            && endPoint is TransparentProxyEndPoint { EnableHttp3: true };
        if (deferHttp3 is not null && endPoint is TransparentProxyEndPoint { EnableHttp3: true } withHttp3)
        {
            // Hot restart successor: the previous process still owns the UDP port. Bind TCP now and the QUIC side
            // once that process has exited (the caller runs the deferred action).
            withHttp3.EnableHttp3 = false;
            deferHttp3(() => proxy.StartHttp3Listener(withHttp3));
        }
        else if (autoHttp3)
        {
            // Auto-enabled HTTP/3 must not abort startup when the UDP port is busy. Bind TCP now and try QUIC
            // after the proxy starts (StartOptionalHttp3Listeners), keeping explicit enableHttp3: true fatal.
            ((TransparentProxyEndPoint)endPoint).EnableHttp3 = false;
        }

        return autoHttp3;
    }

    private static string ResolveListenerKind(ListenerConfig listener)
    {
        if (!string.IsNullOrWhiteSpace(listener.Type))
        {
            return listener.Type.Trim().ToLowerInvariant();
        }

        return string.IsNullOrEmpty(listener.ForwardHost) && !HasPassthroughClusterRouting(listener)
            ? "explicit"
            : "transparent";
    }

    private static bool HasPassthroughClusterRouting(ListenerConfig listener) =>
        listener.SniRoutes is { Count: > 0 } || !string.IsNullOrEmpty(listener.SniDefaultClusterId);

    private static void ApplyPassthroughSni(TransparentProxyEndPoint ep, ListenerConfig listener)
    {
        if (!listener.Passthrough)
        {
            return;
        }

        if (listener.SniRoutes is { Count: > 0 } sniRoutes)
        {
            ep.PassthroughRoutes = sniRoutes
                .Select(route => new PassthroughSniRoute(route.ServerName ?? string.Empty, route.ClusterId ?? string.Empty))
                .ToArray();
        }

        ep.PassthroughDefaultClusterId = listener.SniDefaultClusterId;
        if (listener.SniReadTimeoutSeconds is int sniRead)
        {
            ep.PassthroughSniReadTimeout = TimeSpan.FromSeconds(sniRead);
        }

        if (listener.IdleTimeoutSeconds is int idle)
        {
            ep.PassthroughIdleTimeout = TimeSpan.FromSeconds(idle);
        }

        if (string.Equals(listener.SendProxyProtocol, "v2", StringComparison.OrdinalIgnoreCase))
        {
            ep.PassthroughProxyProtocol = PassthroughProxyProtocolMode.V2;
        }
    }

    private static SocksProxyEndPoint CreateSocksEndPoint(IPAddress ip, ListenerConfig listener)
    {
        var ep = new SocksProxyEndPoint(ip, listener.Port, listener.DecryptSsl);
        if (!string.IsNullOrWhiteSpace(listener.GenericCertificateName))
        {
            ep.GenericCertificateName = listener.GenericCertificateName;
        }

        if (!string.IsNullOrEmpty(listener.ForwardHost))
        {
            ep.ForwardHost = listener.ForwardHost;
            ep.ForwardPort = listener.ForwardPort ?? 80;
        }

        ApplySocksAuth(ep, listener);
        ApplySocksProtocol(ep, listener);
        return ep;
    }

    /// <summary>
    ///     Wires <c>listeners[].auth</c> into the SOCKS greeting. The RFC 1929 validator and the RFC 1961
    ///     GSS-API opt-in are separate: a client may use either method the listener offers, and the presence
    ///     of a validator is what stops the unauthenticated method from being offered at all.
    /// </summary>
    private static void ApplySocksAuth(SocksProxyEndPoint ep, ListenerConfig listener)
    {
        var auth = listener.Auth;
        if (auth is null)
        {
            return;
        }

        var entries = new List<string>();
        if (auth.Users is { Count: > 0 }) entries.AddRange(auth.Users);
        if (!string.IsNullOrWhiteSpace(auth.UsersFile))
        {
            if (!File.Exists(auth.UsersFile))
            {
                throw new InvalidOperationException(
                    $"Listener port {listener.Port}: auth.usersFile '{auth.UsersFile}' was not found.");
            }

            entries.AddRange(File.ReadAllLines(auth.UsersFile));
        }

        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var separator = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                throw new InvalidOperationException(
                    $"Listener port {listener.Port}: each auth.users entry must be 'username:password'.");
            }

            table[trimmed[..separator]] = trimmed[(separator + 1)..];
        }

        ep.EnableGssapiAuthentication = auth.Gssapi || (auth.GssapiPackage is not null);
        if (!string.IsNullOrWhiteSpace(auth.GssapiPackage))
        {
            ep.GssapiPackage = auth.GssapiPackage;
        }

        if (table.Count == 0)
        {
            return;
        }

        ep.AuthenticateUserFunc = args =>
            Task.FromResult(table.TryGetValue(args.UserName, out var expected) &&
                             FixedTimeEquals(expected, args.Password));
    }

    /// <summary>Applies the <c>socks</c> protocol block, keeping the library defaults for null fields.</summary>
    private static void ApplySocksProtocol(SocksProxyEndPoint ep, ListenerConfig listener)
    {
        var socks = listener.Socks;
        if (socks is null)
        {
            return;
        }

        if (socks.HandshakeTimeoutSeconds is int handshake)
        {
            ep.HandshakeTimeout = TimeSpan.FromSeconds(handshake);
        }

        if (socks.BindTimeoutSeconds is int bind)
        {
            ep.BindTimeout = TimeSpan.FromSeconds(bind);
        }

        if (socks.BindRequiresExpectedAddress is bool requiresAddress)
        {
            ep.BindRequiresExpectedAddress = requiresAddress;
        }

        if (socks.VerifyConnectBeforeReply is bool verify)
        {
            ep.VerifyConnectBeforeReply = verify;
        }
    }

    /// <summary>Constant-time comparison so a rejected SOCKS credential reveals nothing about its length.</summary>
    private static bool FixedTimeEquals(string expected, string actual)
    {
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(actual);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static TransparentQuicProxyEndPoint CreateQuicEndPoint(IPAddress ip, ListenerConfig listener)
    {
        var ep = new TransparentQuicProxyEndPoint(ip, listener.Port);
        ApplyQuicKnobs(ep, listener);
        if (!string.IsNullOrWhiteSpace(listener.GenericCertificateName))
        {
            ep.GenericCertificateName = listener.GenericCertificateName;
        }

        if (!string.IsNullOrEmpty(listener.ForwardHost))
        {
            ep.ForwardHost = listener.ForwardHost;
            ep.ForwardPort = listener.ForwardPort ?? 443;
        }

        return ep;
    }

    private static ExplicitProxyEndPoint CreateExplicitEndPoint(IPAddress ip, ListenerConfig listener)
    {
        // Explicit HTTP/3 stays off unless the file asks. Alt-Svc stays off unless the file sets it.
        // Startup rejects an enabled advertisement that has neither same-port HTTP/3 nor a UDP port.
        var ep = new ExplicitProxyEndPoint(ip, listener.Port, listener.DecryptSsl)
        {
            EnableHttp3 = listener.EnableHttp3 ?? false,
            AltSvc = ToAltSvcOptions(listener.AltSvc),
        };
        ApplyExplicitIdentity(ep, listener);
        ApplyExplicitQuicKnobs(ep, listener);
        return ep;
    }

    private static ExplicitQuicProxyEndPoint CreateExplicitQuicEndPoint(IPAddress ip, ListenerConfig listener)
    {
        var ep = new ExplicitQuicProxyEndPoint(ip, listener.Port, listener.DecryptSsl);
        ApplyExplicitIdentity(ep, listener);
        ApplyExplicitQuicKnobs(ep, listener);
        return ep;
    }

    private static void ApplyExplicitIdentity(ExplicitProxyEndPoint ep, ListenerConfig listener)
    {
        if (!string.IsNullOrWhiteSpace(listener.GenericCertificateName))
        {
            ep.GenericCertificateName = listener.GenericCertificateName;
        }
    }

    /// <summary>
    ///     Whether a <c>forwardHost</c> listener sends the origin leg in cleartext.
    ///     <para>
    ///         The long-standing shape of a TLS-terminating listener is TLS-terminate → cleartext origin,
    ///         so that stays the default and no existing file changes meaning. <c>forwardHttps: true</c>
    ///         selects the re-encrypting shape instead (<c>ForwardCleartext = false</c>): the origin leg
    ///         then keeps its own TLS and its own ALPN, which is what an HTTPS origin — and therefore a
    ///         negotiable <c>h2</c> — requires. Without it a TLS listener pointed at an HTTPS origin
    ///         speaks HTTP/1 to it, and because the client ALPN and the origin leg can then disagree the
    ///         listener either answers an advertised <c>h2</c> with HTTP/1 bytes or refuses to offer
    ///         <c>h2</c> at all. A plain listener is cleartext on both legs either way.
    ///     </para>
    /// </summary>
    internal static bool ResolveForwardCleartext(ListenerConfig listener) =>
        !(listener.ForwardHttps == true && listener.DecryptSsl);

    private static TransparentProxyEndPoint CreateTransparentEndPoint(IPAddress ip, ListenerConfig listener, ProxyServer? proxy = null)
    {
        var forwardCleartext = ResolveForwardCleartext(listener);
        var ep = new TransparentProxyEndPoint(ip, listener.Port, listener.DecryptSsl)
        {
            EnableHttp3 = ResolveListenerHttp3(listener, listener.DecryptSsl, proxy),
            AltSvc = ToAltSvcOptions(listener.AltSvc),
        };

        if (!string.IsNullOrEmpty(listener.ForwardHost))
        {
            ep.ForwardHost = listener.ForwardHost;
            ep.ForwardPort = listener.ForwardPort ?? (forwardCleartext ? 80 : 443);
            ep.ForwardCleartext = forwardCleartext;
            if (forwardCleartext && !listener.Passthrough && ep.EnableHttp3)
            {
                // A cleartext forwardHost origin speaks HTTP/1.1. Pin the QUIC auth policy to Http11 so the
                // H3 flat request runner (which requires an explicit Http11 upstream) stays eligible, matching
                // the library host. The TCP side keeps Auto: a BeforeSslAuthenticate handler would set
                // HasBeforeSslAuthenticateHandlers and block the inline H1 relay.
                ep.BeforeQuicAuthenticate += (_, args) =>
                {
                    args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
                    return Task.CompletedTask;
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(listener.GenericCertificateName))
        {
            ep.GenericCertificateName = listener.GenericCertificateName;
        }

        ep.AcceptProxyProtocol = listener.AcceptProxyProtocol;
        if (listener.TrustedProxyProtocolSources is { Count: > 0 })
        {
            ep.TrustedProxyProtocolSources = listener.TrustedProxyProtocolSources.ToArray();
        }

        ep.Passthrough = listener.Passthrough;
        if (listener.TerminateTls)
        {
            ep.TerminateTls = true;
            ep.TlsHandshakeTimeout = TimeSpan.FromSeconds(listener.TlsHandshakeTimeoutSeconds ?? 10);
            ep.MaxConcurrentTlsHandshakes = listener.MaxConcurrentHandshakes ?? 256;
            if (listener.Alpn is { Count: > 0 })
            {
                ep.TerminateTlsAlpn = listener.Alpn.ToList();
            }
        }

        ApplyPassthroughSni(ep, listener);
        ep.ClientCertificateMode = listener.ClientCertificateMode?.ToLowerInvariant() switch
        {
            "require" => ClientCertificateMode.Require,
            "allow" => ClientCertificateMode.Allow,
            _ => ClientCertificateMode.None,
        };

        ApplyQuicKnobs(ep, listener);
        return ep;
    }

    private static MasqueProxyEndPoint CreateMasqueEndPoint(IPAddress ip, ListenerConfig listener)
    {
        var ep = new MasqueProxyEndPoint(ip, listener.Port);
        var masque = listener.Masque;
        if (masque is null)
        {
            return ep;
        }

        if (masque.RequireAuth is bool requireAuth)
        {
            ep.Options.RequireAuth = requireAuth;
        }

        if (masque.AllowHttp11Upgrade is bool allowHttp11)
        {
            ep.Options.AllowHttp11Upgrade = allowHttp11;
        }

        if (masque.AllowedPorts is { Length: > 0 } ports)
        {
            ep.Options.AllowedPorts = ports;
        }

        if (masque.BlockPrivateTargets is bool blockPrivate)
        {
            ep.Options.BlockPrivateTargets = blockPrivate;
        }

        ApplyMasqueLimits(ep, masque);

        if (masque.Credentials is { Count: > 0 } credentials)
        {
            var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var credential in credentials)
            {
                var password = Environment.GetEnvironmentVariable(credential.PasswordEnv ?? string.Empty);
                if (string.IsNullOrEmpty(password))
                {
                    throw new InvalidOperationException(
                        $"Listener port {listener.Port}: masque credential '{credential.Username}' passwordEnv '{credential.PasswordEnv}' is missing or empty.");
                }

                hashes[credential.Username ?? string.Empty] = System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(password));
            }

            var unknown = new byte[32];
            ep.Options.AuthenticateFunc = (user, password) =>
            {
                var supplied = System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(password));
                var known = hashes.TryGetValue(user, out var expected);
                var match = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    supplied, known ? expected! : unknown);
                return Task.FromResult(known && match);
            };
        }

        return ep;
    }

    private static WebTransportProxyEndPoint CreateWebTransportEndPoint(IPAddress ip, ListenerConfig listener)
    {
        var ep = new WebTransportProxyEndPoint(ip, listener.Port);
        var webTransport = listener.WebTransport;
        if (webTransport is null)
        {
            return ep;
        }

        if (webTransport.RequireAuth is bool requireAuth)
        {
            ep.Options.RequireAuth = requireAuth;
        }

        if (webTransport.AllowHttp11Upgrade is bool allowHttp11)
        {
            ep.Options.AllowHttp11Upgrade = allowHttp11;
        }

        if (!string.IsNullOrWhiteSpace(webTransport.OriginHost))
        {
            ep.Options.OriginHost = webTransport.OriginHost;
        }

        if (webTransport.OriginPort is int originPort)
        {
            ep.Options.OriginPort = originPort;
        }

        if (webTransport.OriginHttps is bool originHttps)
        {
            ep.Options.OriginHttps = originHttps;
        }

        if (webTransport.MaxSessions is int maxSessions)
        {
            ep.Options.MaxSessions = maxSessions;
        }

        if (webTransport.MaxSessionsPerClient is int perClient)
        {
            ep.Options.MaxSessionsPerClient = perClient;
        }

        if (webTransport.Credentials is { Count: > 0 } credentials)
        {
            ep.Options.AuthenticateFunc = BuildCredentialCheck(listener, credentials);
        }

        return ep;
    }

    private static Func<string, string, Task<bool>> BuildCredentialCheck(ListenerConfig listener,
        IList<MasqueCredentialConfig> credentials)
    {
        var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var credential in credentials)
        {
            var password = Environment.GetEnvironmentVariable(credential.PasswordEnv ?? string.Empty);
            if (string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException(
                    $"Listener port {listener.Port}: credential '{credential.Username}' passwordEnv '{credential.PasswordEnv}' is missing or empty.");
            }

            hashes[credential.Username ?? string.Empty] = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(password));
        }

        var unknown = new byte[32];
        return (user, password) =>
        {
            var supplied = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(password));
            var known = hashes.TryGetValue(user, out var expected);
            var match = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                supplied, known ? expected! : unknown);
            return Task.FromResult(known && match);
        };
    }

    private static void ApplyMasqueLimits(MasqueProxyEndPoint ep, MasqueListenerConfig masque)
    {
        if (masque.MaxTunnels is int maxTunnels)
        {
            ep.Options.MaxTunnels = maxTunnels;
        }

        if (masque.MaxTunnelsPerClient is int perClient)
        {
            ep.Options.MaxTunnelsPerClient = perClient;
        }

        if (masque.IdleTimeoutSeconds is int idle)
        {
            ep.Options.IdleTimeout = TimeSpan.FromSeconds(idle);
        }

        if (masque.MaxDatagramsPerSecond is int datagrams)
        {
            ep.Options.MaxDatagramsPerSecond = datagrams;
        }

        if (masque.MaxBytesPerSecond is int bytes)
        {
            ep.Options.MaxBytesPerSecond = bytes;
        }
    }

    private static AltSvcOptions? ToAltSvcOptions(AltSvcConfig? config)
    {
        if (config is null)
        {
            return null;
        }

        return new AltSvcOptions
        {
            Enabled = config.Enabled ?? true,
            MaxAgeSeconds = config.MaxAgeSeconds,
            Port = config.Port,
            Host = config.Host,
        };
    }

    private static void ApplyQuicKnobs(TransparentProxyEndPoint ep, ListenerConfig listener)
    {
        if (listener.MaxInboundBidirectionalStreams is int bidi)
        {
            ep.MaxInboundBidirectionalStreams = bidi;
        }

        if (listener.MaxInboundUnidirectionalStreams is int uni)
        {
            ep.MaxInboundUnidirectionalStreams = uni;
        }

        if (listener.HandshakeTimeoutSeconds is int handshake)
        {
            ep.HandshakeTimeout = TimeSpan.FromSeconds(handshake);
        }

        if (listener.IdleTimeoutSeconds is int idle)
        {
            ep.IdleTimeout = TimeSpan.FromSeconds(idle);
        }
    }

    private static void ApplyQuicKnobs(TransparentQuicProxyEndPoint ep, ListenerConfig listener)
    {
        if (listener.MaxInboundBidirectionalStreams is int bidi)
        {
            ep.MaxInboundBidirectionalStreams = bidi;
        }

        if (listener.MaxInboundUnidirectionalStreams is int uni)
        {
            ep.MaxInboundUnidirectionalStreams = uni;
        }

        if (listener.HandshakeTimeoutSeconds is int handshake)
        {
            ep.HandshakeTimeout = TimeSpan.FromSeconds(handshake);
        }

        if (listener.IdleTimeoutSeconds is int idle)
        {
            ep.IdleTimeout = TimeSpan.FromSeconds(idle);
        }
    }

    private static void ApplyExplicitQuicKnobs(ExplicitProxyEndPoint ep, ListenerConfig listener)
    {
        if (listener.MaxInboundBidirectionalStreams is int bidi)
        {
            ep.MaxInboundBidirectionalStreams = bidi;
        }

        if (listener.MaxInboundUnidirectionalStreams is int uni)
        {
            ep.MaxInboundUnidirectionalStreams = uni;
        }

        if (listener.HandshakeTimeoutSeconds is int handshake)
        {
            ep.HandshakeTimeout = TimeSpan.FromSeconds(handshake);
        }

        if (listener.IdleTimeoutSeconds is int idle)
        {
            ep.IdleTimeout = TimeSpan.FromSeconds(idle);
        }
    }

    /// <summary>
    /// Sets the L4 script filters of a passthrough listener. Each filter asks the plugin set in force for its script, so a
    /// reload swaps the scripts under a running listener; the list of names itself needs a restart.
    /// </summary>
    internal static void ApplyStreamFilters(ProxyEndPoint endPoint, ListenerConfig listener, Func<PluginHost?>? currentPlugins)
    {
        if (listener.StreamFilters is not { Count: > 0 } names || currentPlugins is null)
        {
            return;
        }

        if (endPoint is not TransparentBaseProxyEndPoint transparent)
        {
            throw new InvalidOperationException(
                $"Listener port {listener.Port}: streamFilters needs a passthrough (transparent or quic) listener.");
        }

        transparent.StreamFilters = names.Select(name => (IStreamScriptFilter)new ReloadableStreamFilter(name, currentPlugins)).ToArray();
    }

    private static void ApplyListenerOverrides(ProxyEndPoint endPoint, ListenerConfig listener)
    {
        if (listener.MaxCachedConnections is int maxCached)
        {
            endPoint.MaxCachedConnections = maxCached;
        }

        if (listener.MaxConcurrentClients is int maxClients)
        {
            endPoint.MaxConcurrentClients = maxClients;
        }

        if (listener.AcceptConnectTcp)
        {
            endPoint.AcceptConnectTcp = true;
        }

        if (listener.AcceptWebTransport)
        {
            endPoint.AcceptWebTransport = true;
        }

        if (listener.AcceptConnectUdp)
        {
            endPoint.AcceptConnectUdp = true;
            endPoint.ConnectUdpOptions = CreateMasqueEndPoint(IPAddress.Loopback, listener).Options;
        }

        if (!string.IsNullOrWhiteSpace(listener.ClientCertificateCaPath))
        {
            endPoint.ClientCertificateTrustedRoots = ClientCertificateAuthorityFiles.Load(listener.ClientCertificateCaPath);
        }
    }

    internal static bool ConfigNeedsRequestTimingCapture(TwpConfig config) =>
        config.Clusters.Any(c => c.Algorithm == LoadBalanceAlgorithm.LeastTime);

    internal static bool ShouldEnableHttp3(TwpConfig config) =>
        !config.Listeners.Any(l => l.EnableHttp3 == false);

    private static bool ResolveListenerHttp3(ListenerConfig listener, bool decryptSsl, ProxyServer? proxy = null)
    {
        if (listener.EnableHttp3 is bool configured)
        {
            return configured;
        }

        return decryptSsl && Http3InboundAvailable(proxy);
    }

    /// <summary>
    ///     Inbound HTTP/3 can use the managed QUIC stack or MsQuic. Either one is enough.
    /// </summary>
    private static bool Http3InboundAvailable(ProxyServer? proxy) =>
        proxy?.UseManagedQuicStack == true || System.Net.Quic.QuicListener.IsSupported;

    /// <summary>
    ///     Starts the auto-enabled HTTP/3 side of transparent listeners after their TCP side is serving.
    ///     <c>enableHttp3: true</c> still binds inside <see cref="ProxyServer.Start" /> and stays fatal;
    ///     the host default degrades to TCP with a warning when the UDP port cannot be bound.
    /// </summary>
    private static void StartOptionalHttp3Listeners(
        ProxyServer proxy,
        IEnumerable<(ListenerConfig Config, ProxyEndPoint Endpoint)> runningListeners,
        TwpConfig hostConfig)
    {
        if (hostConfig.Server?.EnableHttp3 == false || !ShouldEnableHttp3(hostConfig))
        {
            return;
        }

        foreach (var (config, endpoint) in runningListeners)
        {
            if (config.EnableHttp3 is null
                && endpoint is TransparentProxyEndPoint { DecryptSsl: true, EnableHttp3: false } transparent
                && Http3InboundAvailable(proxy))
            {
                StartOptionalHttp3(proxy, transparent, config);
            }
        }
    }

    private static void StartOptionalHttp3(ProxyServer proxy, TransparentProxyEndPoint endPoint, ListenerConfig listener)
    {
        if (!proxy.EnableHttp3 && !proxy.TryEnableHttp3IfSupported())
        {
            proxy.Logger.LogWarning(
                "HTTP/3 UDP {Address}:{Port} was skipped because ProxyServer.EnableHttp3 is off and no QUIC stack is available; listener {Host}:{ListenPort} serves TCP only.",
                endPoint.IpAddress, endPoint.Port, listener.Host, listener.Port);
            return;
        }

        try
        {
            proxy.StartHttp3Listener(endPoint);
        }
        catch (Exception ex) when (IsHttp3UdpBindFailure(ex))
        {
            var message =
                $"HTTP/3 UDP {endPoint.IpAddress}:{endPoint.Port} is unavailable ({ex.GetBaseException().Message}); " +
                $"listener {listener.Host}:{listener.Port} serves HTTP/1.1 and HTTP/2 over TCP only. " +
                "Set listeners[].enableHttp3: false to silence this warning or free the UDP port to enable HTTP/3.";
            proxy.Logger.LogWarning(ex, "{Message}", message);
            AsyncConsole.WriteError("warning: " + message);
        }
    }

    internal static bool IsHttp3UdpBindFailure(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket &&
                (socket.SocketErrorCode is SocketError.AddressAlreadyInUse
                     or SocketError.AddressNotAvailable
                     or SocketError.AccessDenied
                 || socket.NativeErrorCode is 10048 or 98 or 10049 or 99 or 10013 or 13))
            {
                return true;
            }
        }

        return false;
    }

    internal static Dictionary<string, string> BuildPlusOptions(PlusConfig plus) // NOSONAR S3776 -- Plus option flattening mirrors config surface area.
    {
        var options = plus.Options is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(plus.Options, StringComparer.OrdinalIgnoreCase);

        if (plus.ControlPlane is not null)
        {
            options["controlPlane.host"] = plus.ControlPlane.Host;
            options["controlPlane.port"] = plus.ControlPlane.Port.ToString();
            if (plus.ControlPlane.DashboardPort is > 0 and < 65536)
            {
                options["controlPlane.dashboardPort"] = plus.ControlPlane.DashboardPort.Value.ToString();
            }

            if (!string.IsNullOrEmpty(plus.ControlPlane.SharedSecret))
            {
                options["controlPlane.sharedSecret"] = plus.ControlPlane.SharedSecret;
            }

            if (!string.IsNullOrEmpty(plus.ControlPlane.DashboardViewerSecret))
            {
                options["controlPlane.dashboardViewerSecret"] = plus.ControlPlane.DashboardViewerSecret;
            }

            if (!string.IsNullOrEmpty(plus.ControlPlane.DashboardUsersFile))
            {
                options["controlPlane.dashboardUsersFile"] = plus.ControlPlane.DashboardUsersFile;
            }

            if (plus.ControlPlane.DashboardBreakGlass is { } breakGlass)
            {
                options["controlPlane.dashboardBreakGlass"] = breakGlass ? "true" : "false";
            }

            if (plus.ControlPlane.DashboardOidc is { } oidc)
            {
                PutOidcOption(options, "controlPlane.dashboardOidc.issuer", oidc.Issuer);
                PutOidcOption(options, "controlPlane.dashboardOidc.clientId", oidc.ClientId);
                PutOidcOption(options, "controlPlane.dashboardOidc.clientSecret", oidc.ClientSecret);
                PutOidcOption(options, "controlPlane.dashboardOidc.cookieSecret", oidc.CookieSecret);
                PutOidcOption(options, "controlPlane.dashboardOidc.redirectUri", oidc.RedirectUri);
                PutOidcOption(options, "controlPlane.dashboardOidc.groupsClaim", oidc.GroupsClaim);
                PutOidcList(options, "controlPlane.dashboardOidc.operatorGroups", oidc.OperatorGroups);
                PutOidcList(options, "controlPlane.dashboardOidc.viewerGroups", oidc.ViewerGroups);
                PutOidcList(options, "controlPlane.dashboardOidc.allowedEmails", oidc.AllowedEmails);
                PutOidcList(options, "controlPlane.dashboardOidc.allowedEmailDomains", oidc.AllowedEmailDomains);
            }

            if (plus.ControlPlane.AllowInsecureNonLoopback)
            {
                options["controlPlane.allowInsecureNonLoopback"] = "true";
            }

            if (plus.ControlPlane.SnapshotValidation is { } validation)
            {
                options["controlPlane.snapshotValidation"] = validation.ToString().ToLowerInvariant();
            }

            if (plus.ControlPlane.DashboardEditing is { } editing)
            {
                options["controlPlane.dashboardEditing"] = editing ? "true" : "false";
            }

            if (!string.IsNullOrWhiteSpace(plus.ControlPlane.OverlayPath))
            {
                options["controlPlane.overlayPath"] = plus.ControlPlane.OverlayPath;
            }

            if (plus.ControlPlane.Tls is { } tls)
            {
                if (!string.IsNullOrWhiteSpace(tls.CertificatePath))
                {
                    options["controlPlane.tls.certificatePath"] = tls.CertificatePath;
                }

                if (!string.IsNullOrWhiteSpace(tls.KeyPath))
                {
                    options["controlPlane.tls.keyPath"] = tls.KeyPath;
                }
            }
        }

        return options;
    }

    private static void PutOidcOption(Dictionary<string, string> options, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            options[key] = value;
        }
    }

    private static void PutOidcList(Dictionary<string, string> options, string key, IReadOnlyList<string>? values)
    {
        if (values is { Count: > 0 })
        {
            options[key] = string.Join(',', values.Where(static v => !string.IsNullOrWhiteSpace(v)).Select(static v => v.Trim()));
        }
    }

    private static bool TransformsNeedSession(IReadOnlyList<TransformConfig>? transforms)
    {
        if (transforms is not { Count: > 0 })
            return false;

        for (var i = 0; i < transforms.Count; i++)
        {
            if (!IsFlatTransform(transforms[i].Kind))
                return true;
        }

        return false;
    }

    private static bool IsFlatTransform(string? kind) => kind switch
    {
        TransformKinds.PathRemovePrefix or TransformKinds.PathPrefix or TransformKinds.PathSet
            or TransformKinds.PathPattern or TransformKinds.PathRegexReplace
            or TransformKinds.RequestHeaderSet or TransformKinds.RequestHeaderRemove
            or TransformKinds.RequestHeaderAppend
            or TransformKinds.ResponseHeaderSet or TransformKinds.ResponseHeaderRemove
            or TransformKinds.ResponseHeaderAppend
            or TransformKinds.QueryValueSet or TransformKinds.QueryValueAppend or TransformKinds.QueryRemove
            or TransformKinds.HttpMethodChange or TransformKinds.RequestHostUseDestination
            or TransformKinds.RequestHeaderOriginalHost or TransformKinds.ResponseCors => true,
        _ => false,
    };

    internal static bool ConfigNeedsSessionPath(TwpConfig config) // NOSONAR S3776 -- Session-path triggers are independent feature gates.
    {
        // Intentionally ignores server.accessLog: that sink stays on the flat path.
        if (config.StaticFiles is not null && !string.IsNullOrEmpty(config.StaticFiles.Root))
        {
            return true;
        }

        if (config.Certificates?.AcmeDomain is not null)
        {
            return true;
        }

        if (config.Plus is not null &&
            config.Plus.Options is not null &&
            config.Plus.Options.TryGetValue("grpc.transcode.enabled", out var grpcEnabled) &&
            (grpcEnabled.Equals("true", StringComparison.OrdinalIgnoreCase) ||
             grpcEnabled.Equals("1", StringComparison.OrdinalIgnoreCase) ||
             grpcEnabled.Equals("yes", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (config.Routes.Any(r => r.Limits is not null || TransformsNeedSession(r.Transforms)))
        {
            return true;
        }

        // Response compression buffers and rewrites the origin response.
        if (config.Server?.ResponseCompression is { Enabled: true })
        {
            return true;
        }

        // Request decompression reads and rewrites the request body, which terminate-lite never does.
        if (config.Server?.RequestDecompression is { Enabled: true })
        {
            return true;
        }

        // grpcWeb rewrites the request headers and the origin response.
        if (config.Routes.Any(r => r.GrpcWeb))
        {
            return true;
        }

        // A per-route plugin reads the session, which terminate-lite does not have.
        if (config.Routes.Any(r => r.Middleware is { Count: > 0 }))
        {
            return true;
        }

        // The script pipeline edits headers and bodies of every request.
        if (config.ScriptPipeline is { Count: > 0 })
        {
            return true;
        }

        // An extAuth policy awaits an authorization service, and an oidc policy awaits a login. Both edit the
        // upstream request, which terminate-lite cannot do.
        if (config.Policies is { Count: > 0 } policies)
        {
            var awaiting = policies
                .Where(p => string.Equals(p.Kind, "extAuth", StringComparison.Ordinal) ||
                            string.Equals(p.Kind, "oidc", StringComparison.Ordinal))
                .Select(p => p.Name)
                .ToHashSet(StringComparer.Ordinal);
            return awaiting.Count > 0 &&
                   config.Routes.Any(r => r.Policies is { Count: > 0 } names && names.Any(awaiting.Contains));
        }

        return false;
    }

    private static void WriteConfigWarnings(LoadedConfig loaded)
    {
        foreach (var warning in loaded.UnknownKeys)
            AsyncConsole.WriteError("warning: " + warning);
        foreach (var warning in TwpConfigValidator.CollectWarnings(loaded.Config))
            AsyncConsole.WriteError("warning: " + warning);
    }

    internal static string? ResolveLocalZone(ServerConfig? server, string? zoneOverride)
    {
        if (!string.IsNullOrWhiteSpace(zoneOverride))
        {
            return zoneOverride.Trim();
        }

        var env = Environment.GetEnvironmentVariable("TITANIUM_ZONE");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }

        return string.IsNullOrWhiteSpace(server?.LocalZone) ? null : server.LocalZone.Trim();
    }

    private static string? ParseZone(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--zone", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith("--zone=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i]["--zone=".Length..];
            }
        }

        return null;
    }

    internal static bool? ParseManagedStack(string[] args)
    {
        bool? value = null;
        var i = 0;
        while (i < args.Length)
        {
            if (args[i].Equals("--managed-stack", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && TryParseManagedStackValue(args[i + 1], out var next))
                {
                    value = next;
                    i += 2;
                }
                else
                {
                    value = true;
                    i++;
                }

                continue;
            }

            if (args[i].StartsWith("--managed-stack=", StringComparison.OrdinalIgnoreCase))
            {
                var text = args[i]["--managed-stack=".Length..];
                if (!TryParseManagedStackValue(text, out var parsed))
                {
                    throw new ArgumentException("--managed-stack expects true, false, 1, or 0.");
                }

                value = parsed;
            }

            i++;
        }

        return value;
    }

    internal static bool? ResolveManagedStack(bool? cliOverride)
    {
        if (cliOverride is bool fromCli)
        {
            return fromCli;
        }

        var env = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        if (string.IsNullOrWhiteSpace(env))
        {
            return null;
        }

        if (!TryParseManagedStackValue(env.Trim(), out var fromEnv))
        {
            throw new ArgumentException("TITANIUM_MANAGED_STACK expects true, false, 1, or 0.");
        }

        return fromEnv;
    }

    internal static void ApplyManagedStackOverride(ProxyServer proxy, bool? cliOverride)
    {
        if (ResolveManagedStack(cliOverride) is bool enabled)
        {
            proxy.UseManagedTlsStack = enabled;
            proxy.UseManagedQuicStack = enabled;
        }
    }

    internal static LinuxTransportMode? ParseLinuxTransport(string[] args)
    {
        LinuxTransportMode? value = null;
        var i = 0;
        while (i < args.Length)
        {
            if (args[i].Equals("--linux-transport", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !TryParseLinuxTransportValue(args[i + 1], out var next))
                {
                    throw new ArgumentException("--linux-transport expects Auto, Epoll, IoUring, or NetworkStream.");
                }

                value = next;
                i += 2;
                continue;
            }

            if (args[i].StartsWith("--linux-transport=", StringComparison.OrdinalIgnoreCase))
            {
                var text = args[i]["--linux-transport=".Length..];
                if (!TryParseLinuxTransportValue(text, out var parsed))
                {
                    throw new ArgumentException("--linux-transport expects Auto, Epoll, IoUring, or NetworkStream.");
                }

                value = parsed;
            }

            i++;
        }

        return value;
    }

    internal static void ApplyLinuxTransportOverride(ProxyServer proxy, LinuxTransportMode? cliOverride)
    {
        if (cliOverride is LinuxTransportMode mode)
        {
            proxy.LinuxTransport = mode;
        }
    }

    private static bool TryParseLinuxTransportValue(string text, out LinuxTransportMode value) =>
        Enum.TryParse(text.Trim(), ignoreCase: true, out value) && Enum.IsDefined(value);

    private static bool TryParseManagedStackValue(string text, out bool value)
    {
        if (text.Equals("1", StringComparison.OrdinalIgnoreCase) || text.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (text.Equals("0", StringComparison.OrdinalIgnoreCase) || text.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }
}
