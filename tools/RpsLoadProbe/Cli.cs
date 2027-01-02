using System.Globalization;

namespace Titanium.Web.Proxy.RpsLoadProbe;

internal static class Cli
{
    public static int Run(string[] args)
    {
        // Harness self-check, run from CI in seconds. Before argument parsing: it starts its own origin
        // stand-in and must not inherit a ramp mode or an arm filter from the same command line.
        if (args.Contains("--self-test"))
            return SelfTest.Run();

        // Idle process used as the empty .NET baseline for --memory-probe.
        if (args.Contains("--idle-child"))
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        // Prints the tree unique set size and summed VmRSS for a live process tree.
        if (args.Contains("--tree-unique-probe"))
        {
            var probeIndex = Array.IndexOf(args, "--tree-unique-probe");
            if (probeIndex + 1 >= args.Length
                || !int.TryParse(args[probeIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var treeProbePid))
                return 2;
            return MemoryProbe.RunTreeUniqueProbe(treeProbePid);
        }

        // Prints RSS of an empty .NET process and of an idle CLI on loopback (no wildcard bind).
        if (args.Contains("--memory-probe"))
        {
            using var probeCts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                probeCts.Cancel();
            };
            try
            {
                return MemoryProbe.RunAsync(probeCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return 130;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                ProbeLog.Error(ex.ToString());
                return 1;
            }
        }

        if (args.Length == 0 || args.Contains("-h") || args.Contains("--help"))
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }

        string? command = null;
        string? modeText = null;
        string? nginxPath = null;
        string? haproxyPath = null;
        string? envoyPath = null;
        string? resultsDir = null;
        var concurrency = new List<int>();
        var warmupSec = 5;
        var durationSec = 20;
        var enableHttps = false;
        var enableH2c = false;
        var enableQuic = false;
        var managedQuic = false;
        var httpsOnly = false;
        var httpsProtocols = "http1and2";
        var extraHttpsOrigins = 0;
        var originHttpPort = 0;
        var originHttpsPort = 0;
        var originQuicPort = 0;
        var originHttpsExtraPorts = new List<int>();
        int? maxCachedConnections = null;
        var repeats = 1;
        var method = "GET";
        var responseBytes = WorkloadOptions.TinyJsonBytes;
        var requestBytes = 0;
        var keepAlive = true;
        var delayMs = 0;
        var lossPercent = 0.0;
        var lossyStreamCap8 = false;
        var earlyResponseAfter = 0;
        var expectContinue = false;
        var enableWebSocket = false;
        var enableGrpc = false;
        var clientReadChunkBytes = 0;
        var clientReadSleepMs = 0;
        var stopOnSloFail = true;
        bool? managedStack = null;
        var tls12 = string.Equals(Environment.GetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable), "1", StringComparison.Ordinal);
        var fipsMode = FipsMode.Off;
        var fipsModeEnv = Environment.GetEnvironmentVariable(FipsModeOption.EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fipsModeEnv)
            && !FipsModeOption.TryParse(fipsModeEnv, out fipsMode))
        {
            return Fail($"TWP_RPS_FIPS_MODE must be off, fips or strict-fips (got '{fipsModeEnv}')");
        }

        int? armTimeoutMin = null;
        (int Index, int Count)? armShard = null;
        string? armNameContains = null;
        string? armNameExcludes = null;
        var printArms = false;
        var printGroups = false;
        var excludeMacOsTls13 = false;
        string? forOs = null;
        var tier = ComparisonGroup.TierAll;
        string? armGroupKey = null;
        var compareManagedVsPlatform = false;
        string? managedCsv = null;
        string? platformCsv = null;
        string? nativeCsv = null;
        string? gateOs = null;
        string? linuxTransport = Environment.GetEnvironmentVariable(TitaniumCliHost.LinuxTransportEnvironmentVariable);

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--serve":
                    command = "serve";
                    break;
                case "--serve-origin":
                    command = "serve-origin";
                    break;
                case "--serve-proxy":
                    command = "serve-proxy";
                    break;
                case "--ramp":
                    command = "ramp";
                    break;
                case "--mode":
                    modeText = RequireValue(args, ref i, "--mode");
                    break;
                case "--https":
                    enableHttps = true;
                    break;
                case "--https-only":
                    httpsOnly = true;
                    break;
                case "--https-protocols":
                    httpsProtocols = RequireValue(args, ref i, "--https-protocols");
                    break;
                case "--h2c":
                    enableH2c = true;
                    break;
                case "--quic":
                    enableQuic = true;
                    break;
                case "--managed-quic":
                    managedQuic = true;
                    break;
                case "--extra-https-origins":
                    extraHttpsOrigins = int.Parse(RequireValue(args, ref i, "--extra-https-origins"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--origin-http-port":
                    originHttpPort = int.Parse(RequireValue(args, ref i, "--origin-http-port"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--origin-https-port":
                    originHttpsPort = int.Parse(RequireValue(args, ref i, "--origin-https-port"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--origin-quic-port":
                    originQuicPort = int.Parse(RequireValue(args, ref i, "--origin-quic-port"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--origin-https-extra-port":
                    originHttpsExtraPorts.Add(int.Parse(RequireValue(args, ref i, "--origin-https-extra-port"),
                        CultureInfo.InvariantCulture));
                    break;
                case "--nginx-path":
                    nginxPath = RequireValue(args, ref i, "--nginx-path");
                    break;
                case "--haproxy-path":
                    haproxyPath = RequireValue(args, ref i, "--haproxy-path");
                    break;
                case "--envoy-path":
                    envoyPath = RequireValue(args, ref i, "--envoy-path");
                    break;
                case "--pingora-path":
                    Environment.SetEnvironmentVariable("TWP_PINGORA_PATH",
                        RequireValue(args, ref i, "--pingora-path"));
                    break;
                case "--pingora-work-stealing":
                {
                    var value = RequireValue(args, ref i, "--pingora-work-stealing");
                    string? resolved;
                    try
                    {
                        resolved = PingoraHost.ResolveWorkStealingOption(value);
                    }
                    catch (InvalidOperationException)
                    {
                        return Fail("--pingora-work-stealing must be on or off");
                    }

                    Environment.SetEnvironmentVariable(
                        PingoraHost.WorkStealingEnvironmentVariable, resolved);
                    break;
                }
                case "--results-dir":
                    resultsDir = RequireValue(args, ref i, "--results-dir");
                    break;
                case "--max-cached-connections":
                    maxCachedConnections = int.Parse(RequireValue(args, ref i, "--max-cached-connections"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--concurrency":
                    foreach (var part in RequireValue(args, ref i, "--concurrency")
                                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        concurrency.Add(int.Parse(part, CultureInfo.InvariantCulture));
                    }

                    break;
                case "--warmup-sec":
                    warmupSec = int.Parse(RequireValue(args, ref i, "--warmup-sec"), CultureInfo.InvariantCulture);
                    break;
                case "--duration-sec":
                    durationSec = int.Parse(RequireValue(args, ref i, "--duration-sec"), CultureInfo.InvariantCulture);
                    break;
                case "--repeats":
                    repeats = int.Parse(RequireValue(args, ref i, "--repeats"), CultureInfo.InvariantCulture);
                    break;
                case "--arm-shard":
                {
                    var shardText = RequireValue(args, ref i, "--arm-shard").Trim();
                    if (shardText.Length > 0 && !shardText.Contains('/')
                        && !string.Equals(shardText, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        // Group key (wiki row), e.g. h1c-h1c or h3-h3-body64k. List with --print-groups.
                        if (!shardText.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                            return Fail("--arm-shard group key may only contain letters, digits and '-'");
                        armGroupKey = shardText;
                    }
                    else if (!string.Equals(shardText, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = shardText.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length != 2
                            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
                            || count < 1 || idx < 1 || idx > count)
                        {
                            return Fail("--arm-shard must be 'all', i/n (1-based i, n >= 1) or a group key");
                        }

                        armShard = (idx, count);
                    }

                    break;
                }
                case "--arm-contains":
                    armNameContains = RequireValue(args, ref i, "--arm-contains").Trim();
                    if (armNameContains.Length == 0)
                        return Fail("--arm-contains must be a non-empty substring");
                    break;
                case "--arm-excludes":
                    armNameExcludes = RequireValue(args, ref i, "--arm-excludes").Trim();
                    if (armNameExcludes.Length == 0)
                        return Fail("--arm-excludes must be a non-empty substring");
                    break;
                case "--method":
                    method = RequireValue(args, ref i, "--method").ToUpperInvariant();
                    if (method is not ("GET" or "POST"))
                        return Fail("--method must be GET or POST");
                    break;
                case "--response-bytes":
                    responseBytes = int.Parse(RequireValue(args, ref i, "--response-bytes"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--request-bytes":
                    requestBytes = int.Parse(RequireValue(args, ref i, "--request-bytes"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--no-keepalive":
                    keepAlive = false;
                    break;
                case "--delay-ms":
                    delayMs = int.Parse(RequireValue(args, ref i, "--delay-ms"), CultureInfo.InvariantCulture);
                    break;
                case "--loss-percent":
                    lossPercent = double.Parse(RequireValue(args, ref i, "--loss-percent"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--lossy-streamcap8":
                    lossyStreamCap8 = true;
                    break;
                case "--early-response-after":
                    earlyResponseAfter = int.Parse(RequireValue(args, ref i, "--early-response-after"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--expect-100-continue":
                    expectContinue = true;
                    break;
                case "--websocket":
                    enableWebSocket = true;
                    break;
                case "--grpc":
                    enableGrpc = true;
                    break;
                case "--client-read-chunk":
                    clientReadChunkBytes = int.Parse(RequireValue(args, ref i, "--client-read-chunk"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--client-read-sleep-ms":
                    clientReadSleepMs = int.Parse(RequireValue(args, ref i, "--client-read-sleep-ms"),
                        CultureInfo.InvariantCulture);
                    break;
                case "--arm-timeout-min":
                    armTimeoutMin = int.Parse(RequireValue(args, ref i, "--arm-timeout-min"), CultureInfo.InvariantCulture);
                    break;
                case "--stop-on-slo-fail":
                    stopOnSloFail = true;
                    break;
                case "--no-stop-on-slo-fail":
                    stopOnSloFail = false;
                    break;
                case "--managed-stack":
                    managedStack = true;
                    break;
                case "--platform-stack":
                    managedStack = false;
                    break;
                case "--fips-mode":
                {
                    var value = RequireValue(args, ref i, "--fips-mode");
                    if (!FipsModeOption.TryParse(value, out fipsMode))
                        return Fail($"--fips-mode must be off, fips or strict-fips (got '{value}')");
                    break;
                }
                case "--linux-transport":
                    linuxTransport = RequireValue(args, ref i, "--linux-transport");
                    break;
                case "--client-tls":
                    if (!TryApplyClientTls(RequireValue(args, ref i, "--client-tls")))
                        return Fail("--client-tls must be managed or dotnet");
                    break;
                case "--compare-managed-vs-platform":
                    compareManagedVsPlatform = true;
                    break;
                case "--managed-csv":
                    managedCsv = RequireValue(args, ref i, "--managed-csv");
                    break;
                case "--platform-csv":
                    platformCsv = RequireValue(args, ref i, "--platform-csv");
                    break;
                case "--native-csv":
                    nativeCsv = RequireValue(args, ref i, "--native-csv");
                    break;
                case "--gate-os":
                    gateOs = RequireValue(args, ref i, "--gate-os");
                    break;
                case "--tls12":
                    tls12 = true;
                    break;
                case "--print-arms":
                    printArms = true;
                    if (command == null)
                        command = "ramp";
                    break;
                case "--print-groups":
                    printGroups = true;
                    if (command == null)
                        command = "ramp";
                    break;
                case "--exclude-macos-tls13":
                    // Shorthand for --for-os macos; --print-groups keeps its 2-column output.
                    excludeMacOsTls13 = true;
                    break;
                case "--for-os":
                    forOs = RequireValue(args, ref i, "--for-os").Trim();
                    if (forOs.Length == 0)
                        return Fail("--for-os must name an OS (windows, macos, or linux)");
                    if (!IsKnownForOs(forOs))
                        return Fail($"--for-os supports only 'windows', 'macos' or 'linux' (got '{forOs}')");
                    break;
                case "--tier":
                    tier = RequireValue(args, ref i, "--tier").Trim();
                    if (!ComparisonGroup.TryNormalizeTier(tier, out tier))
                        return Fail($"--tier must be core, exotic or all (got '{tier}')");
                    break;
                default:
                    if (args[i].StartsWith("--linux-transport=", StringComparison.Ordinal))
                    {
                        linuxTransport = args[i]["--linux-transport=".Length..];
                        break;
                    }

                    if (args[i].StartsWith("--client-tls=", StringComparison.Ordinal))
                    {
                        if (!TryApplyClientTls(args[i]["--client-tls=".Length..]))
                            return Fail("--client-tls must be managed or dotnet");
                        break;
                    }

                    if (args[i].StartsWith("--fips-mode=", StringComparison.Ordinal))
                    {
                        var value = args[i]["--fips-mode=".Length..];
                        if (!FipsModeOption.TryParse(value, out fipsMode))
                            return Fail($"--fips-mode must be off, fips or strict-fips (got '{value}')");
                        break;
                    }

                    if (args[i].StartsWith("--tier=", StringComparison.Ordinal))
                    {
                        tier = args[i]["--tier=".Length..].Trim();
                        if (!ComparisonGroup.TryNormalizeTier(tier, out tier))
                            return Fail($"--tier must be core, exotic or all (got '{tier}')");
                        break;
                    }

                    if (args[i].StartsWith("--for-os=", StringComparison.Ordinal))
                    {
                        forOs = args[i]["--for-os=".Length..].Trim();
                        if (forOs.Length == 0 || !IsKnownForOs(forOs))
                            return Fail($"--for-os supports only 'windows', 'macos' or 'linux' (got '{forOs}')");
                        break;
                    }

                    ProbeLog.Error($"Unknown argument: {args[i]}");
                    PrintHelp();
                    return 2;
            }
        }

        // The stack choice reaches the proxy children through the environment: both the library
        // host and the CLI host read the same variable, and child processes inherit it.
        // Unset leaves the product default (managed stacks on).
        if (managedStack is true)
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.ManagedStackEnvironmentVariable, "1");
        }
        else if (managedStack is false)
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.ManagedStackEnvironmentVariable, "0");
        }

        if (tls12)
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, "1");
        }

        // Off clears any inherited value so the default run keeps the shipping stacks and algorithms.
        Environment.SetEnvironmentVariable(FipsModeOption.EnvironmentVariable,
            fipsMode == FipsMode.Off ? null : FipsModeOption.ToArgument(fipsMode));

        LinuxTransportMode? linuxTransportMode = null;
        if (!string.IsNullOrWhiteSpace(linuxTransport))
        {
            if (!Enum.TryParse(linuxTransport.Trim(), ignoreCase: true, out LinuxTransportMode parsed))
                return Fail("--linux-transport must be Auto, Epoll, IoUring, or NetworkStream");
            linuxTransportMode = parsed;
            Environment.SetEnvironmentVariable(
                TitaniumCliHost.LinuxTransportEnvironmentVariable, parsed.ToString());
        }

        if (compareManagedVsPlatform)
        {
            return ManagedVsPlatformCompare.Run(
                managedCsv, platformCsv, nativeCsv, gateOs, linuxTransportMode?.ToString());
        }

        var workload = new WorkloadOptions
        {
            Method = method,
            ResponseBytes = Math.Max(1, responseBytes),
            RequestBytes = Math.Max(0, requestBytes),
            KeepAlive = keepAlive,
            DelayMs = Math.Max(0, delayMs),
            LossPercent = Math.Clamp(lossPercent, 0, 100),
            LossyH2StreamCap8 = lossyStreamCap8,
            EarlyResponseAfterBytes = Math.Max(0, earlyResponseAfter),
            IsWebSocket = enableWebSocket,
            IsGrpc = enableGrpc,
            IsExpectContinue = expectContinue,
            ClientReadChunkBytes = Math.Max(0, clientReadChunkBytes),
            ClientReadSleepMs = Math.Max(0, clientReadSleepMs)
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            return command switch
            {
                "serve-origin" => ServeOriginHost.RunAsync(new ServeOriginFlags
                    {
                        EnableHttps = enableHttps,
                        EnableH2c = enableH2c,
                        EnableQuic = enableQuic,
                        ManagedQuic = managedQuic,
                        HttpsOnly = httpsOnly,
                        HttpsProtocols = httpsProtocols,
                        ExtraHttpsOrigins = extraHttpsOrigins
                    }, cts.Token, workload).GetAwaiter().GetResult(),
                "serve-proxy" => RunServeProxy(modeText, originHttpPort, originHttpsPort, originQuicPort,
                    originHttpsExtraPorts, nginxPath, haproxyPath, envoyPath, maxCachedConnections, cts.Token, workload),
                "serve" => RunServe(modeText, nginxPath, haproxyPath, envoyPath, maxCachedConnections, cts.Token, workload),
                "ramp" => RunRamp(modeText, nginxPath, haproxyPath, envoyPath, resultsDir, concurrency, warmupSec, durationSec,
                    maxCachedConnections, repeats, workload, stopOnSloFail, armShard, armGroupKey, armNameContains, armNameExcludes, printArms, printGroups, excludeMacOsTls13, forOs, tier, armTimeoutMin, managedStack != false, cts.Token),
                _ => Fail("Required: --serve | --serve-origin | --serve-proxy | --ramp")
            };
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception ex)
        {
            // ChildProcessStack only reads stderr on early exit; ProbeLog is stdout.
            Console.Error.WriteLine(ex.ToString());
            ProbeLog.Error(ex.ToString());
            return 1;
        }
    }

    private static int RunServe(string? modeText, string? nginxPath, string? haproxyPath, string? envoyPath,
        int? maxCachedConnections, CancellationToken ct, WorkloadOptions workload)
    {
        if (modeText == null || !TryParseMode(modeText, out var mode))
            return Fail("Required: --serve --mode <see --help>");
        return ServeHost.RunAsync(mode, nginxPath, haproxyPath, envoyPath, maxCachedConnections, ct, workload)
            .GetAwaiter().GetResult();
    }

    private static int RunServeProxy(string? modeText, int originHttpPort, int originHttpsPort, int originQuicPort,
        IReadOnlyList<int> extraHttpsPorts, string? nginxPath, string? haproxyPath, string? envoyPath,
        int? maxCachedConnections, CancellationToken ct, WorkloadOptions workload)
    {
        if (modeText == null || !TryParseMode(modeText, out var mode) || IsMultiArmMode(mode))
            return Fail("Required: --serve-proxy --mode <single arm>");
        return ServeProxyHost.RunAsync(mode, originHttpPort, originHttpsPort, originQuicPort, extraHttpsPorts,
                nginxPath, haproxyPath, envoyPath, maxCachedConnections, ct, workload)
            .GetAwaiter().GetResult();
    }

    private static bool IsMultiArmMode(ProbeMode mode) => mode is ProbeMode.Compare or ProbeMode.CompareHttp2
        or ProbeMode.CompareTls or ProbeMode.CompareTerminate or ProbeMode.CompareSame or ProbeMode.CompareBridges
        or ProbeMode.CompareHttp3Cleartext or ProbeMode.CompareNginxHttps or ProbeMode.CompareHaproxySmoke
        or ProbeMode.CompareEnvoySmoke
        or ProbeMode.ComparePingoraSmoke
        or ProbeMode.CompareMitm or ProbeMode.CompareMatrix or ProbeMode.CompareProduct
        or ProbeMode.CompareProductSmoke or ProbeMode.CompareSpot or ProbeMode.CompareCeiling
        or ProbeMode.CompareBodies
        or ProbeMode.ComparePost
        or ProbeMode.CompareLossy or ProbeMode.CompareTlsCost or ProbeMode.CompareArch
        or ProbeMode.CompareGrpc or ProbeMode.CompareWsH1Tls or ProbeMode.CompareWsH2
        or ProbeMode.CompareSaturation
        or ProbeMode.CompareEditions
        or ProbeMode.CompareHandler
        or ProbeMode.CompareManagedVsPlatform
        or ProbeMode.CompareCli
        or ProbeMode.ExplicitPoolSweep;

    private static int RunRamp(string? modeText, string? nginxPath, string? haproxyPath, string? envoyPath,
        string? resultsDir, List<int> concurrency, int warmupSec, int durationSec, int? maxCachedConnections,
        int repeats, WorkloadOptions workload, bool stopOnSloFail, (int Index, int Count)? armShard,
        string? armGroupKey, string? armNameContains, string? armNameExcludes, bool printArms, bool printGroups,
        bool excludeMacOsTls13, string? forOs, string tier, int? armTimeoutMin, bool useManagedStack,
        CancellationToken ct)
    {
        if (modeText == null || !TryParseMode(modeText, out var mode))
            return Fail("Required: --ramp --mode <see --help>");

        var options = new RampOptions
        {
            Mode = mode,
            NginxPath = nginxPath,
            HaproxyPath = haproxyPath,
            EnvoyPath = envoyPath,
            ResultsDir = resultsDir ?? Path.Combine(AppContext.BaseDirectory, "results"),
            Warmup = TimeSpan.FromSeconds(warmupSec),
            StepDuration = TimeSpan.FromSeconds(durationSec),
            MaxCachedConnections = maxCachedConnections,
            Repeats = Math.Max(1, repeats),
            StopOnSloFail = stopOnSloFail,
            ArmTimeout = armTimeoutMin is > 0 ? TimeSpan.FromMinutes(armTimeoutMin.Value) : null,
            ArmShard = armShard,
            ArmGroupKey = armGroupKey,
            ArmNameContains = armNameContains,
            ArmNameExcludes = armNameExcludes,
            ConcurrencySteps = concurrency.Count > 0
                ? concurrency.ToArray()
                : [8, 16, 24, 32, 48, 64, 128, 256, 512],
            Workload = workload,
            UseManagedStack = useManagedStack,
            Tier = tier,
            ForOs = forOs
        };
        if (printGroups)
        {
            // Tab-separated: <group-key>\t<arm-count>. Stdout only; ProbeLog lines start with '['.
            // --for-os macos (or --exclude-macos-tls13) drops the rows that need macOS TCP TLS 1.3
            // (dotnet/runtime#138774) so the suite reuses ComparisonGroup.KeyUsesTcpTls instead of
            // duplicating wire regexes in PowerShell. --for-os windows / macos on compare-editions
            // restricts the list to the cross-OS CLI rows the workflow actually dispatches.
            var excludeMacTcpTls = (excludeMacOsTls13
                || string.Equals(forOs, "macos", StringComparison.OrdinalIgnoreCase)
                || string.Equals(forOs, "mac", StringComparison.OrdinalIgnoreCase))
                && !EmbeddedLoadGenerator.UseManagedClientTls;
            foreach (var (key, armCount) in RampOrchestrator.ListArmGroups(options, excludeMacTcpTls))
                Console.WriteLine($"{key}\t{armCount}");
            return 0;
        }

        if (printArms)
        {
            foreach (var name in RampOrchestrator.ListArmNames(options))
                Console.WriteLine(name);
            return 0;
        }

        return RampOrchestrator.RunAsync(options, ct).GetAwaiter().GetResult();
    }

    /// <summary>
    /// <c>--for-os</c> values understood by the probe. <c>macos</c> additionally implies the
    /// TCP TLS 1.3 exclusion for <c>--print-groups</c> (dotnet/runtime#138774).
    /// </summary>
    private static bool IsKnownForOs(string value) =>
        value.Equals("windows", StringComparison.OrdinalIgnoreCase)
        || value.Equals("win", StringComparison.OrdinalIgnoreCase)
        || value.Equals("macos", StringComparison.OrdinalIgnoreCase)
        || value.Equals("mac", StringComparison.OrdinalIgnoreCase)
        || value.Equals("linux", StringComparison.OrdinalIgnoreCase);

    private static bool TryApplyClientTls(string value)
    {
        if (value.Equals("managed", StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, "managed");
            return true;
        }

        if (value.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || value.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, null);
            return true;
        }

        return false;
    }

    private static int Fail(string message)
    {
        ProbeLog.Error(message);
        PrintHelp();
        return 2;
    }

    private static string RequireValue(string[] args, ref int i, string name)
    {
        if (i + 1 >= args.Length)
            throw new ArgumentException($"Missing value for {name}");
        return args[++i];
    }

    private static bool TryParseMode(string text, out ProbeMode mode)
    {
        var key = text.Trim();
        if (PeerWire.TryParseName(key, out mode))
            return true;

        switch (key.ToLowerInvariant())
        {
            case "reverse-http1":
                mode = ProbeMode.ReverseHttp1;
                return true;
            case "bare-reverse-http1":
                mode = ProbeMode.BareReverseHttp1;
                return true;
            case "nginx-reverse-http1":
                mode = ProbeMode.NginxReverseHttp1;
                return true;
            case "haproxy-reverse-http1":
                mode = ProbeMode.HaproxyReverseHttp1;
                return true;
            case "yarp-reverse-http1":
                mode = ProbeMode.YarpReverseHttp1;
                return true;
            case "https-mitm":
                mode = ProbeMode.HttpsMitm;
                return true;
            case "http-mitm":
                mode = ProbeMode.HttpMitm;
                return true;
            case "reverse-http1-mitm":
                mode = ProbeMode.ReverseHttp1Mitm;
                return true;
            case "reverse-http1-tls":
                mode = ProbeMode.ReverseHttp1Tls;
                return true;
            case "reverse-http1-to-https":
                mode = ProbeMode.ReverseHttp1ToHttps;
                return true;
            case "bare-reverse-http1-tls":
                mode = ProbeMode.BareReverseHttp1Tls;
                return true;
            case "nginx-reverse-http1-tls":
                mode = ProbeMode.NginxReverseHttp1Tls;
                return true;
            case "nginx-reverse-http1-to-https":
                mode = ProbeMode.NginxReverseHttp1ToHttps;
                return true;
            case "nginx-reverse-http1-tls-to-https":
                mode = ProbeMode.NginxReverseHttp1TlsToHttps;
                return true;
            case "haproxy-reverse-http1-tls":
                mode = ProbeMode.HaproxyReverseHttp1Tls;
                return true;
            case "haproxy-reverse-http1-to-https":
                mode = ProbeMode.HaproxyReverseHttp1ToHttps;
                return true;
            case "haproxy-reverse-http1-tls-to-https":
                mode = ProbeMode.HaproxyReverseHttp1TlsToHttps;
                return true;
            case "yarp-reverse-http1-tls":
                mode = ProbeMode.YarpReverseHttp1Tls;
                return true;
            case "yarp-reverse-http1-to-https":
                mode = ProbeMode.YarpReverseHttp1ToHttps;
                return true;
            case "reverse-http2":
                mode = ProbeMode.ReverseHttp2;
                return true;
            case "reverse-http2-cleartext":
                mode = ProbeMode.ReverseHttp2Cleartext;
                return true;
            case "reverse-http2-to-h2c":
                mode = ProbeMode.ReverseHttp2ToH2c;
                return true;
            case "yarp-reverse-http2-to-h2c":
                mode = ProbeMode.YarpReverseHttp2ToH2c;
                return true;
            case "reverse-h2c":
                mode = ProbeMode.ReverseH2c;
                return true;
            case "yarp-reverse-h2c":
                mode = ProbeMode.YarpReverseH2c;
                return true;
            case "reverse-h2c-to-h2c":
                mode = ProbeMode.ReverseH2cToH2c;
                return true;
            case "yarp-reverse-h2c-to-h2c":
                mode = ProbeMode.YarpReverseH2cToH2c;
                return true;
            case "reverse-h2c-to-h1":
                mode = ProbeMode.ReverseH2cToH1;
                return true;
            case "yarp-reverse-h2c-to-h1":
                mode = ProbeMode.YarpReverseH2cToH1;
                return true;
            case "reverse-h2c-to-h3":
                mode = ProbeMode.ReverseH2cToH3;
                return true;
            case "yarp-reverse-h2c-to-h3":
                mode = ProbeMode.YarpReverseH2cToH3;
                return true;
            case "nginx-reverse-http2":
                mode = ProbeMode.NginxReverseHttp2;
                return true;
            case "nginx-grpc-http2":
            case "nginx-reverse-grpc":
                mode = ProbeMode.NginxReverseGrpc;
                return true;
            case "nginx-reverse-http2-to-https-http1":
                mode = ProbeMode.NginxReverseHttp2ToHttpsHttp1;
                return true;
            case "nginx-reverse-http3-cleartext":
                mode = ProbeMode.NginxReverseHttp3Cleartext;
                return true;
            case "nginx-reverse-http3-to-https-http1":
                mode = ProbeMode.NginxReverseHttp3ToHttpsHttp1;
                return true;
            case "haproxy-reverse-http2":
                mode = ProbeMode.HaproxyReverseHttp2;
                return true;
            case "haproxy-reverse-http2-to-https-http1":
                mode = ProbeMode.HaproxyReverseHttp2ToHttpsHttp1;
                return true;
            case "haproxy-reverse-http3-cleartext":
                mode = ProbeMode.HaproxyReverseHttp3Cleartext;
                return true;
            case "haproxy-reverse-http3-to-https-http1":
                mode = ProbeMode.HaproxyReverseHttp3ToHttpsHttp1;
                return true;
            case "compare-nginx-https":
                mode = ProbeMode.CompareNginxHttps;
                return true;
            case "compare-haproxy-smoke":
                mode = ProbeMode.CompareHaproxySmoke;
                return true;
            case "envoy-reverse-http1":
                mode = ProbeMode.EnvoyReverseHttp1;
                return true;
            case "envoy-reverse-http1-tls":
                mode = ProbeMode.EnvoyReverseHttp1Tls;
                return true;
            case "envoy-reverse-http1-to-https":
                mode = ProbeMode.EnvoyReverseHttp1ToHttps;
                return true;
            case "envoy-reverse-http1-tls-to-https":
                mode = ProbeMode.EnvoyReverseHttp1TlsToHttps;
                return true;
            case "envoy-reverse-http2":
                mode = ProbeMode.EnvoyReverseHttp2;
                return true;
            case "envoy-reverse-http2-to-https-http1":
                mode = ProbeMode.EnvoyReverseHttp2ToHttpsHttp1;
                return true;
            case "envoy-reverse-http3-cleartext":
                mode = ProbeMode.EnvoyReverseHttp3Cleartext;
                return true;
            case "envoy-reverse-http3-to-https-http1":
                mode = ProbeMode.EnvoyReverseHttp3ToHttpsHttp1;
                return true;
            case "compare-envoy-smoke":
                mode = ProbeMode.CompareEnvoySmoke;
                return true;
            case "compare-pingora-smoke":
                mode = ProbeMode.ComparePingoraSmoke;
                return true;
            case "yarp-reverse-http2":
                mode = ProbeMode.YarpReverseHttp2;
                return true;
            case "reverse-http3":
                mode = ProbeMode.ReverseHttp3;
                return true;
            case "reverse-http3-cleartext":
                mode = ProbeMode.ReverseHttp3Cleartext;
                return true;
            case "yarp-reverse-http3-cleartext":
                mode = ProbeMode.YarpReverseHttp3Cleartext;
                return true;
            case "reverse-http11-to-http2":
                mode = ProbeMode.ReverseHttp11ToHttp2;
                return true;
            case "yarp-reverse-http11-to-http2":
                mode = ProbeMode.YarpReverseHttp11ToHttp2;
                return true;
            case "reverse-http1-to-http3":
                mode = ProbeMode.ReverseHttp1ToHttp3;
                return true;
            case "yarp-reverse-http1-to-http3":
                mode = ProbeMode.YarpReverseHttp1ToHttp3;
                return true;
            case "reverse-http2-to-http3":
                mode = ProbeMode.ReverseHttp2ToHttp3;
                return true;
            case "yarp-reverse-http2-to-http3":
                mode = ProbeMode.YarpReverseHttp2ToHttp3;
                return true;
            case "reverse-http3-to-http2":
                mode = ProbeMode.ReverseHttp3ToHttp2;
                return true;
            case "yarp-reverse-http3-to-http2":
                mode = ProbeMode.YarpReverseHttp3ToHttp2;
                return true;
            case "reverse-http3-to-h2c":
                mode = ProbeMode.ReverseHttp3ToH2c;
                return true;
            case "yarp-reverse-http3-to-h2c":
                mode = ProbeMode.YarpReverseHttp3ToH2c;
                return true;
            case "reverse-http1-to-h2c":
                mode = ProbeMode.ReverseHttp1ToH2c;
                return true;
            case "yarp-reverse-http1-to-h2c":
                mode = ProbeMode.YarpReverseHttp1ToH2c;
                return true;
            case "reverse-http1-plain-to-h2c":
                mode = ProbeMode.ReverseHttp1PlainToH2c;
                return true;
            case "yarp-reverse-http1-plain-to-h2c":
                mode = ProbeMode.YarpReverseHttp1PlainToH2c;
                return true;
            case "reverse-http1-plain-to-http2":
                mode = ProbeMode.ReverseHttp1PlainToHttp2;
                return true;
            case "yarp-reverse-http1-plain-to-http2":
                mode = ProbeMode.YarpReverseHttp1PlainToHttp2;
                return true;
            case "reverse-http1-plain-to-http3":
                mode = ProbeMode.ReverseHttp1PlainToHttp3;
                return true;
            case "yarp-reverse-http1-plain-to-http3":
                mode = ProbeMode.YarpReverseHttp1PlainToHttp3;
                return true;
            case "reverse-h2c-to-https":
                mode = ProbeMode.ReverseH2cToHttps;
                return true;
            case "yarp-reverse-h2c-to-https":
                mode = ProbeMode.YarpReverseH2cToHttps;
                return true;
            case "yarp-reverse-http1-tls-to-https":
                mode = ProbeMode.YarpReverseHttp1TlsToHttps;
                return true;
            case "yarp-reverse-http2-to-https-http1":
                mode = ProbeMode.YarpReverseHttp2ToHttpsHttp1;
                return true;
            case "yarp-reverse-http3-to-https-http1":
                mode = ProbeMode.YarpReverseHttp3ToHttpsHttp1;
                return true;
            case "yarp-reverse-http3-to-http3":
                mode = ProbeMode.YarpReverseHttp3ToHttp3;
                return true;
            case "explicit-http1-multi":
                mode = ProbeMode.ExplicitHttp1Multi;
                return true;
            case "explicit-http2-multi":
                mode = ProbeMode.ExplicitHttp2Multi;
                return true;
            case "compare":
                mode = ProbeMode.Compare;
                return true;
            case "compare-http2":
                mode = ProbeMode.CompareHttp2;
                return true;
            case "compare-tls":
                mode = ProbeMode.CompareTls;
                return true;
            case "compare-terminate":
                mode = ProbeMode.CompareTerminate;
                return true;
            case "compare-same":
                mode = ProbeMode.CompareSame;
                return true;
            case "compare-bridges":
                mode = ProbeMode.CompareBridges;
                return true;
            case "compare-http3-cleartext":
                mode = ProbeMode.CompareHttp3Cleartext;
                return true;
            case "compare-mitm":
                mode = ProbeMode.CompareMitm;
                return true;
            case "compare-matrix":
                mode = ProbeMode.CompareMatrix;
                return true;
            case "compare-product":
                mode = ProbeMode.CompareProduct;
                return true;
            case "compare-product-smoke":
                mode = ProbeMode.CompareProductSmoke;
                return true;
            case "compare-spot":
                mode = ProbeMode.CompareSpot;
                return true;
            case "compare-ceiling":
                mode = ProbeMode.CompareCeiling;
                return true;
            case "compare-bodies":
                mode = ProbeMode.CompareBodies;
                return true;
            case "compare-post":
                mode = ProbeMode.ComparePost;
                return true;
            case "compare-lossy":
                mode = ProbeMode.CompareLossy;
                return true;
            case "compare-tls-cost":
                mode = ProbeMode.CompareTlsCost;
                return true;
            case "compare-arch":
                mode = ProbeMode.CompareArch;
                return true;
            case "compare-grpc":
                mode = ProbeMode.CompareGrpc;
                return true;
            case "compare-ws-h1tls":
                mode = ProbeMode.CompareWsH1Tls;
                return true;
            case "compare-ws-h2":
                mode = ProbeMode.CompareWsH2;
                return true;
            case "compare-saturation":
                mode = ProbeMode.CompareSaturation;
                return true;
            case "compare-editions":
                mode = ProbeMode.CompareEditions;
                return true;
            case "compare-bulk":
                mode = ProbeMode.CompareBulk;
                return true;
            case "compare-sse":
                mode = ProbeMode.CompareSse;
                return true;
            case "compare-headers":
                mode = ProbeMode.CompareHeaders;
                return true;
            case "compare-tunnels":
                mode = ProbeMode.CompareTunnels;
                return true;
            case "compare-scale":
                mode = ProbeMode.CompareScale;
                return true;
            case "compare-managed-vs-platform":
                mode = ProbeMode.CompareManagedVsPlatform;
                return true;
            case "compare-cli":
                mode = ProbeMode.CompareCli;
                return true;
            case "twp-cli-reverse-http1":
                mode = ProbeMode.TwpCliReverseHttp1;
                return true;
            case "twp-cli-reverse-http1-tls":
                mode = ProbeMode.TwpCliReverseHttp1Tls;
                return true;
            case "twp-cli-reverse-http1-route":
                mode = ProbeMode.TwpCliReverseHttp1Route;
                return true;
            case "twp-cli-plus-base-http1":
                mode = ProbeMode.TwpCliPlusBaseHttp1;
                return true;
            case "twp-cli-plus-cache-http1":
                mode = ProbeMode.TwpCliPlusCacheHttp1;
                return true;
            case "twp-cli-intercept-http1":
                mode = ProbeMode.TwpCliInterceptHttp1;
                return true;
            case "twp-cli-plus-waf-http1":
                mode = ProbeMode.TwpCliPlusWafHttp1;
                return true;
            case "twp-cli-plus-waf-screen-http1":
                mode = ProbeMode.TwpCliPlusWafScreenHttp1;
                return true;
            case "twp-cli-plus-cidr-http1":
                mode = ProbeMode.TwpCliPlusCidrHttp1;
                return true;
            case "twp-cli-plus-jwt-http1":
                mode = ProbeMode.TwpCliPlusJwtHttp1;
                return true;
            case "twp-cli-plus-ratelimit-http1":
                mode = ProbeMode.TwpCliPlusRateLimitHttp1;
                return true;
            case "twp-cli-plus-fleet-ratelimit-http1":
                mode = ProbeMode.TwpCliPlusFleetRateLimitHttp1;
                return true;
            case "twp-cli-plus-manager-agent-http1":
                mode = ProbeMode.TwpCliPlusManagerAgentHttp1;
                return true;
            case "twp-cli-plus-resilience-http1":
                mode = ProbeMode.TwpCliPlusResilienceHttp1;
                return true;
            case "twp-cli-plus-discovery-file-http1":
                mode = ProbeMode.TwpCliPlusDiscoveryFileHttp1;
                return true;
            case "twp-cli-plus-metrics-scrape-http1":
                mode = ProbeMode.TwpCliPlusMetricsScrapeHttp1;
                return true;
            case "twp-cli-plus-cache-hit-http1":
                mode = ProbeMode.TwpCliPlusCacheHitHttp1;
                return true;
            case "twp-cli-plus-cors-http1":
                mode = ProbeMode.TwpCliPlusCorsHttp1;
                return true;
            case "twp-cli-plus-circuit-http1":
                mode = ProbeMode.TwpCliPlusCircuitHttp1;
                return true;
            case "twp-cli-plus-retry-http1":
                mode = ProbeMode.TwpCliPlusRetryHttp1;
                return true;
            case "twp-cli-static-http1":
                mode = ProbeMode.TwpCliStaticHttp1;
                return true;
            case "twp-cli-logging-http1":
                mode = ProbeMode.TwpCliLoggingHttp1;
                return true;
            case "twp-cli-lb-leasttime-http1":
                mode = ProbeMode.TwpCliLbLeastTimeHttp1;
                return true;
            case "twp-cli-dialect-twp-http1":
                mode = ProbeMode.TwpCliDialectTwpHttp1;
                return true;
            case "twp-cli-policies-http1":
                mode = ProbeMode.TwpCliPoliciesHttp1;
                return true;
            case "twp-cli-mirror-http1":
                mode = ProbeMode.TwpCliMirrorHttp1;
                return true;
            case "twp-cli-cluster-client-http1":
                mode = ProbeMode.TwpCliClusterClientHttp1;
                return true;
            case "twp-cli-retry-http1":
                mode = ProbeMode.TwpCliRetryHttp1;
                return true;
            case "twp-cli-conncap-http1":
                mode = ProbeMode.TwpCliConnCapHttp1;
                return true;
            case "twp-cli-extauth-http1":
                mode = ProbeMode.TwpCliExtAuthHttp1;
                return true;
            case "twp-cli-script-lua-noop-http1":
                mode = ProbeMode.TwpCliScriptLuaNoopHttp1;
                return true;
            case "twp-cli-script-lua-header-http1":
                mode = ProbeMode.TwpCliScriptLuaHeaderHttp1;
                return true;
            case "twp-cli-script-wasm-noop-http1":
                mode = ProbeMode.TwpCliScriptWasmNoopHttp1;
                return true;
            case "twp-cli-slow-upstream-http1":
                mode = ProbeMode.TwpCliSlowUpstreamHttp1;
                return true;
            case "twp-cli-script-lua-slow-upstream-http1":
                mode = ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1;
                return true;
            case "twp-cli-script-1in50-http1":
                mode = ProbeMode.TwpCliScript1In50Http1;
                return true;
            case "twp-cli-plugin-dotnet-noop-http1":
                mode = ProbeMode.TwpCliPluginDotNetNoopHttp1;
                return true;
            case "twp-cli-geo-http1":
                mode = ProbeMode.TwpCliGeoHttp1;
                return true;
            case "twp-cli-compress-h2-h2":
                mode = ProbeMode.TwpCliCompressH2H2;
                return true;
            case "twp-cli-compress-h3":
                mode = ProbeMode.TwpCliCompressH3;
                return true;
            case "twp-cli-health-grpc-http1":
                mode = ProbeMode.TwpCliHealthGrpcHttp1;
                return true;
            case "twp-cli-zoneaware-http1":
                mode = ProbeMode.TwpCliZoneAwareHttp1;
                return true;
            case "twp-cli-tcp-tlsterm":
                mode = ProbeMode.TwpCliTcpTlsTerm;
                return true;
            case "twp-ws-h3":
                mode = ProbeMode.TwpWsH3;
                return true;
            case "twp-cli-compress-zstd-http1":
                mode = ProbeMode.TwpCliCompressZstdHttp1;
                return true;
            case "twp-cli-overload-http1":
                mode = ProbeMode.TwpCliOverloadHttp1;
                return true;
            case "twp-cli-hotrestart-http1":
                mode = ProbeMode.TwpCliHotRestartHttp1;
                return true;
            case "twp-cli-reverse-http2":
                mode = ProbeMode.TwpCliReverseHttp2;
                return true;
            case "twp-cli-reverse-http3-cleartext":
                mode = ProbeMode.TwpCliReverseHttp3Cleartext;
                return true;
            case "twp-cli-mtls-http1":
                mode = ProbeMode.TwpCliMutualTlsHttp1;
                return true;
            case "twp-cli-jwt-ratelimit-http1":
                mode = ProbeMode.TwpCliPlusJwtRateLimitHttp1;
                return true;
            case "twp-cli-accesslog-json-http1":
                mode = ProbeMode.TwpCliAccessLogJson;
                return true;
            case "connect-tunnel":
                mode = ProbeMode.ConnectTunnel;
                return true;
            case "socks5-tunnel":
                mode = ProbeMode.Socks5Tunnel;
                return true;
            case "masque-connect-udp":
                mode = ProbeMode.MasqueConnectUdp;
                return true;
            case "twp-cli-connect-tunnel":
                mode = ProbeMode.TwpCliConnectTunnel;
                return true;
            case "twp-cli-socks5-tunnel":
                mode = ProbeMode.TwpCliSocks5Tunnel;
                return true;
            case "twp-cli-masque-connect-udp":
                mode = ProbeMode.TwpCliMasqueConnectUdp;
                return true;
            case "socks4-tunnel":
                mode = ProbeMode.Socks4Tunnel;
                return true;
            case "twp-cli-socks4-tunnel":
                mode = ProbeMode.TwpCliSocks4Tunnel;
                return true;
            case "forward-http1":
                mode = ProbeMode.ForwardHttp1;
                return true;
            case "twp-cli-forward-http1":
                mode = ProbeMode.TwpCliForwardHttp1;
                return true;
            case "forward-https":
                mode = ProbeMode.ForwardHttps;
                return true;
            case "twp-cli-forward-https":
                mode = ProbeMode.TwpCliForwardHttps;
                return true;
            case "upstream-chain-http1":
                mode = ProbeMode.UpstreamChainHttp1;
                return true;
            case "twp-cli-upstream-chain-http1":
                mode = ProbeMode.TwpCliUpstreamChainHttp1;
                return true;
            case "origin-direct":
                mode = ProbeMode.OriginDirect;
                return true;
            case "origin-direct-h1tls":
                mode = ProbeMode.OriginDirectH1Tls;
                return true;
            case "origin-direct-h2tls":
                mode = ProbeMode.OriginDirectH2Tls;
                return true;
            case "origin-direct-h3":
                mode = ProbeMode.OriginDirectH3;
                return true;
            case "compare-handler":
                mode = ProbeMode.CompareHandler;
                return true;
            case "yarp-reverse-http2-to-https":
                mode = ProbeMode.YarpReverseHttp2ToHttps;
                return true;
            case "mitm-http2-to-http1":
                mode = ProbeMode.MitmHttp2ToHttp1;
                return true;
            case "mitm-http3-to-http1":
                mode = ProbeMode.MitmHttp3ToHttp1;
                return true;
            case "explicit-pool-sweep":
                mode = ProbeMode.ExplicitPoolSweep;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private static void PrintHelp()
    {
        ProbeLog.Info(
            """
            RpsLoadProbe — saturation RPS harness for Titanium.Web.Proxy.
            Published comparisons: wiki/Performance.md

            Usage:
              RpsLoadProbe --serve --mode <mode> [--nginx-path PATH] [--haproxy-path PATH] [--envoy-path PATH] [--max-cached-connections N] [--response-bytes N]
              RpsLoadProbe --serve-origin [--https [--https-only] [--https-protocols http1|http1and2] [--extra-https-origins N] | --h2c | --quic [--managed-quic]]
              RpsLoadProbe --serve-proxy --mode <arm> [--origin-http-port N] [--origin-https-port N] [--origin-quic-port N]
              RpsLoadProbe --ramp  --mode <mode> [options]
              RpsLoadProbe --self-test
              RpsLoadProbe --memory-probe
              --ramp always uses three processes (load gen + origin child + proxy child). --serve is debug-only.
              --memory-probe prints RSS of an idle .NET process and an idle CLI on loopback.

            Modes:
              reverse-http1           TWP TransparentProxyEndPoint -> Kestrel HTTP/1
              bare-reverse-http1      Thin C# HTTP/1 reverse (runtime-ceiling control)
              nginx-reverse-http1     Control arm: native reverse -> same Kestrel HTTP/1 origin
              haproxy-reverse-http1   Control arm: HAProxy reverse -> same Kestrel HTTP/1 origin
              yarp-reverse-http1      Control arm: managed reverse -> same Kestrel HTTP/1 origin
              reverse-http1-tls       TWP TLS terminate -> cleartext HTTP/1 origin
              reverse-http1-to-https  TWP cleartext HTTP/1 -> HTTPS HTTP/1 origin
              bare-reverse-http1-tls  Thin C# TLS-terminate HTTP/1 reverse
              nginx-reverse-http1-tls Control arm: TLS reverse -> cleartext HTTP/1 origin
              haproxy-reverse-http1-tls Control arm: HAProxy TLS reverse -> cleartext HTTP/1 origin
              yarp-reverse-http1-tls  Control arm: TLS terminate -> cleartext HTTP/1 origin
              yarp-reverse-http1-to-https Control arm: cleartext HTTP/1 -> HTTPS HTTP/1
              https-mitm              TWP Explicit CONNECT MITM -> Kestrel HTTPS
              http-mitm               TWP Explicit intercepting proxy -> cleartext HTTP/1 origin
              reverse-http1-mitm      TWP transparent dual-TLS H1 MITM -> Kestrel HTTPS
              mitm-http2-to-http1     TWP H2 TLS MITM -> H2→H1 bridge -> Kestrel HTTPS/h1
              mitm-http3-to-http1     TWP H3 MITM -> bridge -> Kestrel HTTPS/h1
              reverse-http2           TWP Transparent TLS+h2 MITM -> Kestrel HTTPS (h2)
              reverse-http2-cleartext TWP TLS+h2 terminate -> H2→H1 bridge -> Kestrel HTTP/1
              reverse-http2-to-h2c     TWP TLS+h2 terminate -> prior-knowledge h2c -> Kestrel HTTP/2 cleartext
              yarp-reverse-http2-to-h2c Control arm: TLS+h2 -> prior-knowledge h2c
              reverse-h2c             TWP cleartext h2c reverse -> Kestrel HTTPS/h2
              yarp-reverse-h2c        Control arm: cleartext h2c -> HTTPS/h2
              reverse-h2c-to-h2c      TWP cleartext h2c reverse -> Kestrel HTTP/2 cleartext
              yarp-reverse-h2c-to-h2c Control arm: cleartext h2c -> h2c
              reverse-h2c-to-h1       TWP cleartext h2c reverse -> H2→H1 bridge -> Kestrel HTTP/1
              yarp-reverse-h2c-to-h1  Control arm: cleartext h2c -> HTTP/1
              reverse-h2c-to-h3       TWP cleartext h2c reverse -> H2→H3 bridge -> Quic/h3 origin
              yarp-reverse-h2c-to-h3  Control arm: cleartext h2c -> HTTP/3 origin
              nginx-reverse-http2     Control arm: ssl+http2 -> cleartext HTTP/1 origin
              nginx-reverse-http2-to-https-http1 Control arm: ssl+http2 -> HTTPS HTTP/1 (proxy_ssl)
              nginx-reverse-http3-cleartext Control arm: QUIC/h3 -> cleartext HTTP/1 (needs http_v3_module)
              nginx-reverse-http3-to-https-http1 Control arm: QUIC/h3 -> HTTPS HTTP/1 (proxy_ssl)
              nginx-reverse-h2c-to-h1 / -to-https  Control: prior-knowledge h2c (nginx 1.25.1+ http2 on)
              haproxy-/envoy- 5×5 remainder       h2c inbound and H2/H3 origin (see product-arm-matrix.py)
              nginx-reverse-http1-to-https Control arm: cleartext HTTP/1 -> HTTPS HTTP/1 (proxy_ssl)
              nginx-reverse-http1-tls-to-https Control arm: TLS HTTP/1 -> HTTPS HTTP/1 (dual TLS)
              haproxy-reverse-http2   Control arm: HAProxy ssl+alpn h2 -> cleartext HTTP/1 origin
              haproxy-reverse-http2-to-https-http1 Control arm: HAProxy ssl+h2 -> HTTPS HTTP/1
              haproxy-reverse-http3-cleartext Control arm: QUIC/h3 -> cleartext HTTP/1 (needs USE_QUIC)
              haproxy-reverse-http3-to-https-http1 Control arm: QUIC/h3 -> HTTPS HTTP/1 (needs USE_QUIC)
              haproxy-reverse-http1-to-https Control arm: cleartext HTTP/1 -> HTTPS HTTP/1
              haproxy-reverse-http1-tls-to-https Control arm: TLS HTTP/1 -> HTTPS HTTP/1 (dual TLS)
              compare-nginx-https     Smoke: TWP+YARP+nginx on HTTPS-origin terminate wires
              compare-haproxy-smoke   Smoke: TWP+YARP+HAProxy reverse peers
              envoy-reverse-http1     Control arm: Envoy reverse -> same Kestrel HTTP/1 origin
              envoy-reverse-http1-tls Control arm: Envoy TLS reverse -> cleartext HTTP/1 origin
              envoy-reverse-http2     Control arm: Envoy ssl+alpn h2 -> cleartext HTTP/1 origin
              envoy-reverse-http2-to-https-http1 Control arm: Envoy ssl+h2 -> HTTPS HTTP/1
              envoy-reverse-http3-cleartext Control arm: QUIC/h3 -> cleartext HTTP/1 (needs HTTP/3)
              envoy-reverse-http3-to-https-http1 Control arm: QUIC/h3 -> HTTPS HTTP/1
              envoy-reverse-http1-to-https Control arm: cleartext HTTP/1 -> HTTPS HTTP/1
              envoy-reverse-http1-tls-to-https Control arm: TLS HTTP/1 -> HTTPS HTTP/1 (dual TLS)
              compare-envoy-smoke     Smoke: TWP+YARP+Envoy reverse peers
              pingora-reverse-http1   Control arm: Pingora reverse -> same Kestrel HTTP/1 origin
              pingora-reverse-http1-tls Control arm: Pingora TLS reverse -> cleartext HTTP/1 origin
              pingora-reverse-http1-to-https Control arm: cleartext HTTP/1 -> HTTPS HTTP/1
              pingora-reverse-http1-tls-to-https Control arm: TLS HTTP/1 -> HTTPS HTTP/1
              pingora-reverse-http2   Control arm: Pingora TLS+h2 -> cleartext HTTP/1 origin
              pingora-reverse-http2-to-https-http1 Control arm: Pingora TLS+h2 -> HTTPS HTTP/1
              compare-pingora-smoke   Smoke: TWP+YARP+Pingora reverse peers (no HTTP/3)
              yarp-reverse-http2      Control arm: TLS+h2 -> cleartext HTTP/1 origin
              reverse-http3           TWP TransparentQuic (h3) -> Quic HTTPS/h3 origin
              reverse-http3-cleartext TWP QUIC/h3 terminate -> cleartext HTTP/1 origin
              yarp-reverse-http3-cleartext Control arm: HTTP/3 terminate -> cleartext HTTP/1
              reverse-http11-to-http2 TWP H1 TLS -> H1→H2 bridge -> Kestrel HTTPS/h2
              yarp-reverse-http11-to-http2 Control arm: H1 TLS -> HTTPS/h2
              reverse-http1-to-http3  TWP H1 TLS -> H1→H3 bridge -> Quic/h3 origin
              yarp-reverse-http1-to-http3 Control arm: H1 TLS -> HTTP/3 origin
              reverse-http2-to-http3  TWP H2 TLS -> H2→H3 bridge -> Quic/h3 origin
              yarp-reverse-http2-to-http3 Control arm: H2 TLS -> HTTP/3 origin
              reverse-http3-to-http2  TWP H3 -> H3→H2 bridge -> Kestrel HTTPS/h2
              yarp-reverse-http3-to-http2 Control arm: H3 -> HTTPS/h2
              reverse-http3-to-h2c    TWP H3 -> H3→H2 bridge -> prior-knowledge h2c
              yarp-reverse-http3-to-h2c Control arm: H3 -> h2c
              reverse-http1-to-h2c    TWP H1 TLS -> H1→H2 bridge -> prior-knowledge h2c
              yarp-reverse-http1-to-h2c Control arm: H1 TLS -> h2c
              reverse-http1-plain-to-h2c TWP H1 plain -> H1→H2 bridge -> prior-knowledge h2c
              yarp-reverse-http1-plain-to-h2c Control arm: H1 plain -> h2c
              reverse-http1-plain-to-http2 TWP H1 plain -> H1→H2 bridge -> Kestrel HTTPS/h2
              yarp-reverse-http1-plain-to-http2 Control arm: H1 plain -> HTTPS/h2
              reverse-http1-plain-to-http3 TWP H1 plain -> H1→H3 bridge -> Quic/h3 origin
              yarp-reverse-http1-plain-to-http3 Control arm: H1 plain -> HTTP/3 origin
              reverse-h2c-to-https    TWP cleartext h2c -> H2→H1 bridge -> Kestrel HTTPS/h1
              yarp-reverse-h2c-to-https Control arm: cleartext h2c -> HTTPS/h1
              yarp-reverse-http1-tls-to-https Control arm: H1 TLS -> HTTPS/h1 (dual-crypto)
              yarp-reverse-http2-to-https-http1 Control arm: H2 TLS -> HTTPS/h1
              yarp-reverse-http3-to-https-http1 Control arm: H3 -> HTTPS/h1
              yarp-reverse-http3-to-http3 Control arm: H3 -> HTTP/3 origin
              explicit-http1-multi    Explicit MITM across 16 HTTPS origins (fan-out)
              explicit-http2-multi    Same fan-out forcing HTTP/2
              compare                 Sequential HTTP/1 compare (+ MITM)
              compare-http2           Sequential: TWP h2 MITM, control H2 terminate, TWP h3
              compare-tls             Sequential: H1 TLS terminate, TWP h2 MITM, H2 terminate, TWP h3
              compare-terminate       Fair terminate: H1 TLS, H2→H1, H3→H1 (+ control arms)
              compare-same            Same-protocol: H1 cleartext, H1 TLS, H1 MITM, H2 MITM, H3 MITM (+ control arms)
              compare-bridges         Cross-version bridges (H1↔H2↔H3; TWP + control arms)
              compare-http3-cleartext H3→H1 cleartext only (TWP + YARP + nginx when available)
              compare-mitm            True MITM 5×5 lite + full-session mutate twins + CONNECT
              compare-matrix          Full 5×5 reverse matrix: all TWP + YARP (+ nginx terminate peers)
              compare-product         Same-job: compare-matrix reverse peers + compare-mitm TWP
              compare-product-smoke   Gate-arm subset + validate-compare-product-gates (Mac quick check)
              compare-ceiling         TWP vs bare C# vs control arms on H1 / H1 TLS / H2→H1 reverse
              compare-bodies          Heavier reverse GET (64 KiB + 256 KiB) vs control arms
              compare-bulk            4 MiB download and 4 MiB upload (H1 TLS / H2 / H3) vs control arms
              compare-sse             Server-sent events: 8 flushed small events vs control arms
              compare-headers         Realistic 4 KiB request + response header blocks vs control arms
              compare-tunnels         CONNECT, SOCKS4/5, MASQUE CONNECT-UDP, explicit forward, upstream hop
              compare-scale           Tier-3 nightly scale/chaos: 2,048-connection mass, abort storm,
                                      Expect: 100-continue
              compare-managed-vs-platform
                                      The three headline reverse wires (H1 TLS, H2 TLS, H3) with no
                                      peers: run twice, once per stack, and score the pair with
                                      validate-managed-vs-platform.ps1
              compare-cli             Standalone reverse wires, library arm beside its `titanium run`
                                      twin (h1c-h1c, h1tls-h1c, h2tls-h2tls, h3-h1c)
              compare-post            POST 64 KiB request+response reverse vs control arms
              compare-lossy           64 KiB GET under userspace delay/loss vs control arms
              compare-tls-cost        H1 TLS terminate: keep-alive tiny / new-conn tiny / keep-alive 256 KiB
              compare-arch            Slow consumer, early response, H2 duplex, WebSocket H1 Upgrade vs control arms
              compare-grpc            Unary gRPC RPC/s: H2 TLS→H2 TLS + H2 TLS→h2c (TWP / YARP / nginx / HAProxy / Envoy)
              compare-ws-h1tls        WebSocket echo on H1 TLS→H1 TLS (dual-TLS / proxy_ssl)
              compare-ws-h2           WebSocket RFC 8441 extended CONNECT H2 TLS→H1 plain (TWP / YARP / HAProxy / Envoy)
              compare-saturation      Calibration: origin-direct (+ bombardier) + H1 plain peers;
                                      then H2 TLS→H1 and H3→H1 peers; CSV proxy_rss/cpu columns
                                      (proxy child + descendants; origin PID on origin-direct)
              origin-direct           Load generator → origin child only (no proxy)
              compare-handler         No-proxy client-handler pair: H1 TLS, H2 TLS, H3 origin-direct arms
                                      (use --client-tls managed|dotnet to pick the client stack)
              origin-direct-h1tls     No-proxy H1 TLS origin-direct arm
              origin-direct-h2tls     No-proxy H2 TLS origin-direct arm
              origin-direct-h3        No-proxy H3 origin-direct arm (managed loopback QUIC origin)
              yarp-reverse-http2-to-https Control arm: TLS+h2 -> HTTPS/h2
              explicit-pool-sweep     Fan-out with MaxCachedConnections 4 / 32 / 128

            Options:
              --nginx-path PATH
              --haproxy-path PATH
              --envoy-path PATH
              --results-dir DIR
              --https / --https-only / --https-protocols http1|http1and2 / --extra-https-origins N
              --h2c / --quic         Origin listen shape for --serve-origin
              --origin-http-port N / --origin-https-port N / --origin-quic-port N
              --origin-https-extra-port N   Repeatable; explicit-multi extras
              --concurrency LIST      Default: 8,16,24,32,48,64,128,256,512
              --warmup-sec N
              --duration-sec N
              --arm-timeout-min N     Per-arm budget in minutes. Default: derived from the ramp, capped at 25.
                                      A soak must set it above its measure window.
              --repeats N             Full arm sequence N times; print median peaks (default 1)
              --arm-shard i/n|all|KEY Exclusive comparison-group (wiki-row) partition; all = no split;
                                      KEY (e.g. h1c-h1c, h3-h3-body64k) runs exactly one wiki row
              --arm-contains TEXT     Keep only arms whose name contains TEXT (surgical re-run);
              --arm-excludes TEXT     Drop arms whose name matches TEXT (same comma/$ syntax);
                                      comma-separated alternatives, trailing $ = name ends with
              --max-cached-connections N   Override ProxyServer.MaxCachedConnections for TWP arms
              --method GET|POST       Default GET (compare-post sets POST per arm)
              --response-bytes N      Origin response size (default ~64 B tiny JSON)
              --request-bytes N       POST body size (default 0)
              --no-keepalive          New TCP/TLS connection per request (handshake cost)
              --delay-ms N            Userspace one-way delay via TCP lossy shim (0 = off; ignored on H3/UDP)
              --loss-percent P        TCP connection stall % or UDP datagram drop % (0 = off)
              --lossy-streamcap8      Extra lossy arm only: cap advertised HTTP/2 streams at 8
              --early-response-after N  Origin starts response after N request bytes (0 = drain-then-write)
              --websocket             Origin /ws echo; client uses ClientWebSocket
              --grpc                  Origin MapGrpcService Echo; client uses Grpc.Net.Client unary
              --stop-on-slo-fail / --no-stop-on-slo-fail   Default: stop an arm after the first SLO fail
              --managed-stack         Run on the managed TLS and QUIC stacks (the product default). Library arms set
                                      both flags before Start; CLI arms pass --managed-stack to `titanium run`.
              --platform-stack        Spotcheck the platform stacks (SslStream and MsQuic) with the same pool
                                      caps. Library arms set both flags false before Start; CLI arms pass
                                      --managed-stack=false. Charts stay on the managed default; publish this
                                      arm as a Platform/Managed ratio.
              --fips-mode off|fips|strict-fips
                                      FIPS sanity mode (default off leaves everything unchanged). fips keeps the
                                      managed TLS/QUIC stacks, sets the managed client to
                                      TlsAlgorithmPolicy.FipsApprovedOnly, and allows the managed stack under OS
                                      FIPS via the shipping override. strict-fips selects the platform stacks
                                      (SslStream/MsQuic) and applies the same approved policy to a managed client.
              --client-tls managed|dotnet
                                      Load-generator TLS. managed uses TitaniumHttpHandler and labels
                                      the CSV titanium-httpclient, so a macOS peer run can skip the
                                      platform HTTP stack. Default is dotnet-httpclient.
                                      TWP_PROBE_CLIENT_TLS=managed selects the same client.
              --linux-transport MODE  Auto, Epoll, IoUring, or NetworkStream (TWP_RPS_LINUX_TRANSPORT).
                                      Library arms set ProxyServer.LinuxTransport. CLI arms pass
                                      --linux-transport. Other operating systems keep the socket stream.
              --compare-managed-vs-platform
                                      Score Managed÷Platform CSV ratios (validate-managed-vs-platform.ps1).
                                      Requires --managed-csv and --platform-csv. Optional --gate-os
                                      linux|windows|macos, --native-csv for the macOS peer check, and
                                      --linux-transport to pick the Linux H1 floor (Epoll 1.05, IoUring 1.10).
              --managed-csv PATH      Default-stack CSV for --compare-managed-vs-platform
              --platform-csv PATH     --platform-stack CSV for --compare-managed-vs-platform
              --native-csv PATH       Optional native-peer CSV (macOS quality gates)
              --gate-os linux|windows|macos
                                      Operating system whose pass floors to apply. Default: this host.
              --tls12                 Use TLS 1.2 for the proxy listener and the load generator (TWP_RPS_TLS12=1).
              --pingora-work-stealing on|off
                                      Pass --work-stealing to the native reverse peer (TWP_PINGORA_WORK_STEALING).
                                      Unset leaves the peer's crate default.
              --print-arms            Resolve arm list (+ optional --arm-shard) and exit (no ramp)
              --print-groups          Print "<group-key>\t<arm-count>" per wiki row for the mode and exit
              --tier core|exotic|all  Which comparison-group tier to run (default all). core is the
                                      headline wiki rows; exotic is the exact complement, so
                                      core ∪ exotic == all and core ∩ exotic == ∅ for every mode.
                                      Applied before --arm-shard, so i/n batching always matches
                                      --print-groups for the same tier.
              --for-os windows|macos|linux
                                      Build the cross-OS matrix list for that OS. macos omits rows
                                      that need macOS TCP TLS 1.3 (dotnet/runtime#138774); windows
                                      and macos on compare-editions keep only the cross-OS CLI rows
                                      (edition-cli-h1, edition-cli-tls, edition-route).
              --exclude-macos-tls13   Alias of --for-os macos for --print-groups
              --self-test             Assert the harness's own decisions (origin TLS version, per-arm TLS
                                      resumption, window CPU delta, lossy teardown) and exit. Runs in
                                      seconds from CI; no ramp, no origin, no proxy.
            """);
    }
}
