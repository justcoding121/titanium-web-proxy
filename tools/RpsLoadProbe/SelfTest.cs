using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Titanium.Net.Http;
using Titanium.Tls;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Executable self-test for the harness fixes that a ramp can only observe indirectly.
/// </summary>
/// <remarks>
/// <para>
/// The probe is a console tool, not a test project, and its regressions surface as a published table
/// reading <c>0 RPS / 100% errors</c> or as a CPU column that silently measures the wrong window. Both
/// are expensive to discover on a lab host, so the decisions behind them are pinned here and run from
/// CI in seconds: <c>dotnet run --project tools/RpsLoadProbe -c Release -- --self-test</c>.
/// </para>
/// <para>
/// Each case asserts an observable contract, not an implementation detail. A case that would still pass
/// after the behaviour it guards was deleted is not worth having, so the lossy-teardown case drives real
/// loopback sockets end to end.
/// </para>
/// </remarks>
internal static class SelfTest
{
    public static int Run()
    {
        var failures = new List<string>();

        try
        {
            CheckTlsResumptionFollowsTheWorkload(failures);
            CheckOriginTlsVersionIsServable(failures);
            CheckPeerUpstreamMinimumFollowsTheOrigin(failures);
            CheckWindowCpuDelta(failures);
            CheckLossyTeardownKeepsTheResponse(failures);
            CheckFipsModeParsingAndPolicy(failures);
            CheckPeerTlsPinAndLsassFields(failures);
            CheckPeerTls12PinAndProtocolDefaults(failures);
            CheckMacOsPeerTlsFallback(failures);
            CheckPingoraListenerTlsPin(failures);
            CheckPingoraUpstreamScheme(failures);
            CheckCompareHandlerHonorsClientTls(failures);
            CheckOriginAndPeerTls13Aes128Pin(failures);
            CheckPeerFairnessPins(failures);
        }
        catch (Exception ex)
        {
            failures.Add($"self-test threw: {ex.GetType().Name}: {ex.Message}");
        }

        if (failures.Count == 0)
        {
            Console.WriteLine("rps-probe self-test ok");
            return 0;
        }

        foreach (var failure in failures)
            Console.Error.WriteLine("self-test FAILED: " + failure);
        return 1;
    }

    private static void Check(string name, bool ok, List<string> failures)
    {
        if (!ok)
            failures.Add(name);
    }

    /// <summary>
    /// <c>nc-tiny</c> must measure a full handshake and <c>nc-resume</c> a resumed one. Both rows ran
    /// with resumption forced on, so the pair measured the same thing and the "resumption is free"
    /// conclusion was unfounded.
    /// </summary>
    private static void CheckTlsResumptionFollowsTheWorkload(List<string> failures)
    {
        Check("nc-tiny must not offer a resumption PSK",
            !EmbeddedLoadGenerator.ResolveAllowTlsResume(WorkloadOptions.ForTlsNewConnection()), failures);
        Check("nc-resume must offer a resumption PSK",
            EmbeddedLoadGenerator.ResolveAllowTlsResume(WorkloadOptions.ForTlsResume()), failures);
        Check("keep-alive arms keep resumption on",
            EmbeddedLoadGenerator.ResolveAllowTlsResume(WorkloadOptions.ForTlsKeepAlive(64)), failures);

        // The two compare-tls-cost rows must actually differ, or the pair is a duplicate measurement.
        Check("nc-tiny and nc-resume must differ in resumption",
            EmbeddedLoadGenerator.ResolveAllowTlsResume(WorkloadOptions.ForTlsNewConnection())
            != EmbeddedLoadGenerator.ResolveAllowTlsResume(WorkloadOptions.ForTlsResume()), failures);

        CheckHandlerTlsResumption(failures, managed: false);
        CheckHandlerTlsResumption(failures, managed: true);
    }

    private static void CheckHandlerTlsResumption(List<string> failures, bool managed)
    {
        string? previous = Environment.GetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable,
                managed ? "managed" : null);
            WorkloadOptions tiny = WorkloadOptions.ForTlsNewConnection();
            WorkloadOptions resume = WorkloadOptions.ForTlsResume();
            using HttpMessageHandler tinyHandler = EmbeddedLoadGenerator.CreateHandler(
                explicitProxyUrl: null, keepAlive: tiny.KeepAlive, workload: tiny);
            using HttpMessageHandler resumeHandler = EmbeddedLoadGenerator.CreateHandler(
                explicitProxyUrl: null, keepAlive: resume.KeepAlive, workload: resume);

            string stack = managed ? "managed" : "sockets";
            if (managed)
            {
                var tinyManaged = (TitaniumHttpHandler)tinyHandler;
                var resumeManaged = (TitaniumHttpHandler)resumeHandler;
                Check($"managed nc-tiny handler disables TLS resumption",
                    !tinyManaged.AllowTlsResume && tinyManaged.SslOptions?.AllowTlsResume == false, failures);
                Check($"managed nc-resume handler enables TLS resumption",
                    resumeManaged.AllowTlsResume && resumeManaged.SslOptions?.AllowTlsResume == true, failures);
            }
            else
            {
                var tinySockets = (SocketsHttpHandler)tinyHandler;
                var resumeSockets = (SocketsHttpHandler)resumeHandler;
                Check($"{stack} nc-tiny handler disables TLS resumption",
                    tinySockets.SslOptions.AllowTlsResume == false, failures);
                Check($"{stack} nc-resume handler enables TLS resumption",
                    resumeSockets.SslOptions.AllowTlsResume == true, failures);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, previous);
        }
    }

    /// <summary>
    /// The origin listener must offer a version its TLS backend can serve. On macOS the origin child runs
    /// on Secure Transport, so a TLS 1.3-only Kestrel listener there cannot complete a handshake at all.
    /// </summary>
    private static void CheckOriginTlsVersionIsServable(List<string> failures)
    {
        var origin = TitaniumCliHost.OriginSslProtocol;
        Check($"origin listener offers exactly one TLS version ({origin})",
            origin is SslProtocols.Tls12 or SslProtocols.Tls13, failures);
        Check("OriginIsTls12Only agrees with the origin protocol list",
            TitaniumCliHost.OriginIsTls12Only == (origin == SslProtocols.Tls12), failures);

        if (OperatingSystem.IsMacOS())
        {
            // Unless the operator deliberately puts the origin back on Network.framework, the macOS origin
            // must be the TLS 1.2 Secure Transport listener; that is the whole macOS fix.
            Check("macOS origin stays on Secure Transport TLS 1.2 " +
                  "(unless TWP_RPS_MACOS_ORIGIN_NETWORKFRAMEWORK=1)",
                TitaniumCliHost.MacOsOriginNetworkFramework || origin == SslProtocols.Tls12, failures);
            Check("macOS origin offers TLS 1.3 under the Network.framework escape hatch",
                !TitaniumCliHost.MacOsOriginNetworkFramework
                || (origin & SslProtocols.Tls13) != 0, failures);
        }
        else if (!TitaniumCliHost.Tls12Requested)
        {
            Check("Linux and Windows origins stay on TLS 1.3", origin == SslProtocols.Tls13, failures);
        }

        // The origin choice must never leak into the client leg, which is a separate listener/connection.
        var client = TitaniumCliHost.ProbeSslProtocol;
        Check("the client leg stays at TLS 1.3 unless --tls12",
            TitaniumCliHost.Tls12Requested || (client & SslProtocols.Tls13) != 0, failures);
    }

    /// <summary>
    /// A peer's upstream TLS minimum has to follow the origin. Hard-coded TLS 1.3 made every
    /// <c>h2tls-h2tls</c> row fail the upstream handshake on a Mac and blamed the peer.
    /// </summary>
    private static void CheckPeerUpstreamMinimumFollowsTheOrigin(List<string> failures)
    {
        var haproxy = HaproxyHost.UpstreamTlsMinimumVersion;
        var envoy = EnvoyHost.UpstreamTlsMinimumVersion;

        Check("HAProxy upstream minimum matches the origin listener",
            haproxy == (TitaniumCliHost.OriginIsTls12Only ? "TLSv1.2" : "TLSv1.3"), failures);
        Check("Envoy upstream minimum matches the origin listener",
            envoy == (TitaniumCliHost.OriginIsTls12Only ? "TLSv1_2" : "TLSv1_3"), failures);
        Check("peer upstream minimums agree on the version",
            haproxy.Replace("TLSv1.", string.Empty) == envoy.Replace("TLSv1_", string.Empty), failures);
    }

    /// <summary>
    /// A handshake arm's CPU must be the delta across the measure window, and its RSS the end reading.
    /// Sampling CPU for a second after the window charges teardown and the next step's setup to the arm.
    /// </summary>
    private static void CheckWindowCpuDelta(List<string> failures)
    {
        var window = TimeSpan.FromSeconds(8);
        var before = new ProcessTreeCounters(40 * 1024 * 1024, TimeSpan.FromSeconds(30));
        // One second of extra CPU over an eight-second window is an eighth of a core — below one core on
        // any host, so the guard in FromWindow never rejects it on a small CI runner.
        var after = new ProcessTreeCounters(52 * 1024 * 1024, TimeSpan.FromSeconds(31));

        var sample = ProcessResourceSampler.FromWindow(before, after, window);
        Check("a window with a CPU delta produces a sample", sample is not null, failures);
        if (sample is { } measured)
        {
            // The published figure is per logical CPU, so one busy 8th of a core is 12.5 / ProcessorCount.
            var expected = 0.125 / Math.Max(1, Environment.ProcessorCount) * 100.0;
            Check($"handshake CPU is the window delta ({measured.AvgCpuPercent:0.####}% vs {expected:0.####}%)",
                measured.AvgCpuPercent is { } pct && Math.Abs(pct - expected) < 0.0001, failures);
            Check("handshake RSS is the reading taken at the end of the window",
                measured.PeakRssBytes == after.RssBytes, failures);
        }

        // The old code sampled for a second after the window ended. A delta measured over a two-second
        // window must therefore read higher than the same delta over eight seconds.
        var twoSecond = ProcessResourceSampler.FromWindow(before, after, TimeSpan.FromSeconds(2));
        Check("a shorter window reports the higher per-second cost",
            twoSecond?.AvgCpuPercent is { } fast && sample?.AvgCpuPercent is { } slow && fast > slow,
            failures);

        // A process that never ran must leave the column blank, not publish a fabricated 0%.
        var idle = ProcessResourceSampler.FromWindow(before, before, window);
        Check("no CPU delta leaves the percentage blank rather than zero",
            idle is null || idle.AvgCpuPercent is null, failures);

        Check("a zero-length window produces no sample",
            ProcessResourceSampler.FromWindow(before, after, TimeSpan.Zero) is null, failures);
    }

    /// <summary>
    /// <c>--fips-mode</c> must parse case-insensitively, reject unknown values, and map to the
    /// shipping policy and stack choices: off leaves everything unchanged, fips keeps the managed
    /// stacks on FIPS-approved algorithms, and strict-fips selects the platform stacks.
    /// </summary>
    private static void CheckFipsModeParsingAndPolicy(List<string> failures)
    {
        Check("--fips-mode off parses", FipsModeOption.TryParse("off", out var off) && off == FipsMode.Off, failures);
        Check("--fips-mode fips parses case-insensitively",
            FipsModeOption.TryParse("FIPS", out var fips) && fips == FipsMode.Fips, failures);
        Check("--fips-mode strict-fips parses case-insensitively",
            FipsModeOption.TryParse("Strict-FIPS", out var strict) && strict == FipsMode.StrictFips, failures);
        Check("--fips-mode rejects invalid values",
            !FipsModeOption.TryParse("strict", out _)
            && !FipsModeOption.TryParse("auto", out _)
            && !FipsModeOption.TryParse("on", out _)
            && !FipsModeOption.TryParse("fips-strict", out _)
            && !FipsModeOption.TryParse("", out _)
            && !FipsModeOption.TryParse(null, out _), failures);
        Check("--fips-mode arguments round-trip",
            FipsModeOption.TryParse(FipsModeOption.ToArgument(FipsMode.Off), out var roundOff)
            && roundOff == FipsMode.Off
            && FipsModeOption.TryParse(FipsModeOption.ToArgument(FipsMode.Fips), out var roundFips)
            && roundFips == FipsMode.Fips
            && FipsModeOption.TryParse(FipsModeOption.ToArgument(FipsMode.StrictFips), out var roundStrict)
            && roundStrict == FipsMode.StrictFips, failures);

        Check("off keeps the ordinary algorithm policy",
            FipsModeOption.AlgorithmPolicyFor(FipsMode.Off) == TlsAlgorithmPolicy.Default, failures);
        Check("fips maps to FipsApprovedOnly",
            FipsModeOption.AlgorithmPolicyFor(FipsMode.Fips) == TlsAlgorithmPolicy.FipsApprovedOnly, failures);
        Check("strict-fips maps to FipsApprovedOnly",
            FipsModeOption.AlgorithmPolicyFor(FipsMode.StrictFips) == TlsAlgorithmPolicy.FipsApprovedOnly, failures);
        Check("off is not a FIPS mode", !FipsModeOption.IsFips(FipsMode.Off), failures);
        Check("fips and strict-fips are FIPS modes",
            FipsModeOption.IsFips(FipsMode.Fips) && FipsModeOption.IsFips(FipsMode.StrictFips), failures);
        Check("fips forces the managed stacks", FipsModeOption.ForcesManagedStack(FipsMode.Fips), failures);
        Check("strict-fips forces the platform stacks", FipsModeOption.ForcesPlatformStack(FipsMode.StrictFips), failures);
        Check("off forces neither stack",
            !FipsModeOption.ForcesManagedStack(FipsMode.Off) && !FipsModeOption.ForcesPlatformStack(FipsMode.Off),
            failures);
        Check("fips and strict-fips never force the same stack",
            !(FipsModeOption.ForcesManagedStack(FipsMode.Fips) && FipsModeOption.ForcesPlatformStack(FipsMode.Fips))
            && !(FipsModeOption.ForcesManagedStack(FipsMode.StrictFips) && FipsModeOption.ForcesPlatformStack(FipsMode.StrictFips)),
            failures);
    }

    /// <summary>
    /// Peers must pin TLS 1.3 to <c>TLS_AES_128_GCM_SHA256</c> like Titanium, and the CSV must carry
    /// the Windows net lsass CPU fields (proxy CPU, net lsass CPU, and their sum) on every run.
    /// </summary>
    private static void CheckPeerTlsPinAndLsassFields(List<string> failures)
    {
        Check("HAProxy defaults pin TLS 1.3 AES-128-GCM on bind and server",
            HaproxyHost.GlobalDefaults().Contains("ssl-default-bind-ciphersuites TLS_AES_128_GCM_SHA256")
            && HaproxyHost.GlobalDefaults().Contains("ssl-default-server-ciphersuites TLS_AES_128_GCM_SHA256"),
            failures);
        Check("HAProxy defaults pin TLS 1.2 AES-128-GCM on bind and server",
            HaproxyHost.Tls12CipherSuite == "ECDHE-RSA-AES128-GCM-SHA256"
            && HaproxyHost.GlobalDefaults().Contains("ssl-default-bind-ciphers ECDHE-RSA-AES128-GCM-SHA256")
            && HaproxyHost.GlobalDefaults().Contains("ssl-default-server-ciphers ECDHE-RSA-AES128-GCM-SHA256"),
            failures);
        Check("Envoy TLS params pin AES-128-GCM for TLS 1.3 and TLS 1.2",
            EnvoyHost.Tls13CipherSuite == "TLS_AES_128_GCM_SHA256"
            && EnvoyHost.Tls13CipherList.Contains("TLS_AES_128_GCM_SHA256")
            && EnvoyHost.Tls12CipherSuite == "ECDHE-RSA-AES128-GCM-SHA256"
            && EnvoyHost.Tls13CipherList.Contains("ECDHE-RSA-AES128-GCM-SHA256"), failures);
        Check("nginx TLS pin directives name AES-128-GCM for TLS 1.3 and TLS 1.2",
            NginxHost.Tls13CipherSuite == "TLS_AES_128_GCM_SHA256"
            && NginxHost.Tls12CipherSuite == "ECDHE-RSA-AES128-GCM-SHA256"
            && NginxHost.TlsPins.Contains("Ciphersuites TLS_AES_128_GCM_SHA256")
            && NginxHost.TlsPins.Contains("ssl_ciphers ECDHE-RSA-AES128-GCM-SHA256")
            && NginxHost.TlsPins.Contains("proxy_ssl_ciphers ECDHE-RSA-AES128-GCM-SHA256"), failures);
        Check("managed .NET peer pins TLS 1.2 AES-128-GCM and the TLS 1.2 client offers it",
            YarpProxyHost.Tls12CipherSuite == TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256
            && YarpProxyHost.PinnedCipherSuites(tls12: true).SequenceEqual([TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256])
            && EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTls12NewConnection())
                ?.SequenceEqual([(ushort)TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]) == true,
            failures);

        Check("CSV header carries proxy, net lsass and sum CPU columns",
            CsvWriter.Header.Contains("proxy_cpu_us")
            && CsvWriter.Header.Contains("net_lsass_cpu_us")
            && CsvWriter.Header.Contains("proxy_plus_net_lsass_cpu_us")
            && CsvWriter.Header.Contains("proxy_tree_unique_rss_peak_bytes")
            && CsvWriter.Header.Contains("proxy_only_rss_peak_bytes")
            && CsvWriter.Header.Contains("proxy_memory_includes_host"), failures);

        var childPlan = ProxyMemorySampling.Plan(proxyHostPid: 100, proxyChildPid: 200, originDirectPid: null);
        Check("proxy-only memory samples the child proxy PID, not the serve-proxy host",
            childPlan.Pid == 200 && !childPlan.IncludesServeProxyHost, failures);
        var hostPlan = ProxyMemorySampling.Plan(proxyHostPid: 100, proxyChildPid: null, originDirectPid: null);
        Check("in-host proxies keep the host tree and are flagged host-included",
            hostPlan.Pid == 100 && hostPlan.IncludesServeProxyHost, failures);

        var before = new LsassRawSample(CpuTime100ns: 10_000_000, Timestamp100ns: 1_000_000_000);
        var after = new LsassRawSample(CpuTime100ns: 2_010_000_000, Timestamp100ns: 3_000_000_000);
        var net = LsassCpuSampler.FromWindow(before, after, baselineBusyCores: 0.1);
        Check("net lsass CPU subtracts the idle baseline",
            net is { } sample && Math.Abs(sample.NetBusyCores - 0.9) < 0.0001, failures);
        Check("net lsass CPU clamps at zero when below baseline",
            LsassCpuSampler.FromWindow(before, after, baselineBusyCores: 2.0) is { } clamped
            && clamped.NetBusyCores == 0, failures);
        Check("lsass sampler is Windows-only",
            (LsassCpuSampler.TryCreate() is null) != OperatingSystem.IsWindows(), failures);
        Check("peer comparison mode detection covers native peer wires",
            RampOrchestrator.IsPeerComparisonMode(ProbeMode.CompareProduct)
            && RampOrchestrator.IsPeerComparisonMode(ProbeMode.HaproxyReverseHttp1Tls)
            && !RampOrchestrator.IsPeerComparisonMode(ProbeMode.ReverseHttp1), failures);
    }

    /// <summary>
    /// Every peer host must pin both TLS versions to AES-128-GCM, keep TLS 1.3 by default, and switch
    /// to TLS 1.2 everywhere (server and client offer) only when the run asks for it.
    /// </summary>
    private static void CheckPeerTls12PinAndProtocolDefaults(List<string> failures)
    {
        const string tls12 = "ECDHE-RSA-AES128-GCM-SHA256";

        Check("HAProxy bind and server options pin both TLS versions to AES-128-GCM",
            HaproxyHost.Tls13CipherSuite == "TLS_AES_128_GCM_SHA256"
            && HaproxyHost.Tls12CipherSuite == tls12
            && HaproxyHost.GlobalDefaults().Contains("ssl-default-bind-ciphersuites TLS_AES_128_GCM_SHA256")
            && HaproxyHost.GlobalDefaults().Contains("ssl-default-server-ciphersuites TLS_AES_128_GCM_SHA256")
            && HaproxyHost.GlobalDefaults().Contains($"ssl-default-bind-ciphers {tls12}")
            && HaproxyHost.GlobalDefaults().Contains($"ssl-default-server-ciphers {tls12}"), failures);
        Check("backend and frontend TLS pin directives cover both AES-128-GCM suites",
            NginxHost.Tls13CipherSuite == "TLS_AES_128_GCM_SHA256"
            && NginxHost.Tls12CipherSuite == tls12
            && NginxHost.TlsPins.Contains("ssl_conf_command Ciphersuites TLS_AES_128_GCM_SHA256")
            && NginxHost.TlsPins.Contains("proxy_ssl_conf_command Ciphersuites TLS_AES_128_GCM_SHA256")
            && NginxHost.TlsPins.Contains($"ssl_ciphers {tls12}")
            && NginxHost.TlsPins.Contains($"proxy_ssl_ciphers {tls12}"), failures);
        Check("envoy TLS params pin both AES-128-GCM suites",
            EnvoyHost.Tls13CipherSuite == "TLS_AES_128_GCM_SHA256"
            && EnvoyHost.Tls12CipherSuite == tls12
            && EnvoyHost.Tls13CipherList.Contains("TLS_AES_128_GCM_SHA256")
            && EnvoyHost.Tls13CipherList.Contains(tls12), failures);
        Check("managed .NET peer pins both versions and pins only where the platform allows",
            YarpProxyHost.Tls13CipherSuite == TlsCipherSuite.TLS_AES_128_GCM_SHA256
            && YarpProxyHost.Tls12CipherSuite == TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256
            && YarpProxyHost.PinnedCipherSuites(tls12: true).SequenceEqual(
                [TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256])
            && YarpProxyHost.PinnedCipherSuites(tls12: false).SequenceEqual(
                [TlsCipherSuite.TLS_AES_128_GCM_SHA256])
            && YarpProxyHost.PinsCipherSuitesOnServer == !OperatingSystem.IsWindows(), failures);
        Check("TLS 1.2 client offer is pinned for new and keep-alive connections only",
            EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTls12NewConnection())
                ?.SequenceEqual([(ushort)TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]) == true
            && EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTls12KeepAlive())
                ?.SequenceEqual([(ushort)TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]) == true
            && EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTlsNewConnection()) is null,
            failures);

        string? previous = Environment.GetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, "1");
            Check("TLS 1.2 requested pins every native peer host and the client offer",
                NginxHost.ServerTlsProtocols == "TLSv1.2"
                && HaproxyHost.BindTlsOptions.Contains("ssl-min-ver TLSv1.2")
                && HaproxyHost.BindTlsOptions.Contains("ssl-max-ver TLSv1.2")
                && EnvoyHost.DownstreamTlsVersion == "TLSv1_2"
                && YarpProxyHost.PinnedCipherSuites(tls12: TitaniumCliHost.Tls12Requested).SequenceEqual(
                    [TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256])
                && EmbeddedLoadGenerator.UsesTls12(WorkloadOptions.TinyGet), failures);

            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, null);
            Check("default run keeps TLS 1.3 on every native peer host and the client offer",
                NginxHost.ServerTlsProtocols == "TLSv1.3"
                && HaproxyHost.BindTlsOptions == "ssl-min-ver TLSv1.3"
                && EnvoyHost.DownstreamTlsVersion == "TLSv1_3"
                && EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.TinyGet) is null, failures);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, previous);
        }
    }

    /// <summary>
    /// macOS has no TLS 1.3 server backend in .NET, so the managed peer listener and the parity probe
    /// must offer TLS 1.2 there while Linux and Windows keep the TLS 1.3 pin.
    /// </summary>
    private static void CheckMacOsPeerTlsFallback(List<string> failures)
    {
        Check("managed .NET peer server offers TLS 1.2 and 1.3 on macOS only",
            YarpProxyHost.ServerSslProtocols(tls12: false, isMacOs: true)
                == (SslProtocols.Tls12 | SslProtocols.Tls13)
            && YarpProxyHost.ServerSslProtocols(tls12: false, isMacOs: false) == SslProtocols.Tls13
            && YarpProxyHost.ServerSslProtocols(tls12: true, isMacOs: true) == SslProtocols.Tls12
            && YarpProxyHost.ServerSslProtocols(tls12: true, isMacOs: false) == SslProtocols.Tls12, failures);
        Check("managed .NET peer server cipher pin covers both suites when both protocols are offered",
            YarpProxyHost.ServerPinnedCipherSuites(SslProtocols.Tls12 | SslProtocols.Tls13).SequenceEqual(
                [TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256])
            && YarpProxyHost.ServerPinnedCipherSuites(SslProtocols.Tls13).SequenceEqual(
                [TlsCipherSuite.TLS_AES_128_GCM_SHA256]), failures);
        Check("TLS parity probe accepts the same protocol set as the load generator client",
            TlsParityProbe.ResolveClientProtocols(tls12: false, isMacOs: true)
                == (SslProtocols.Tls12 | SslProtocols.Tls13)
            && TlsParityProbe.ResolveClientProtocols(tls12: false, isMacOs: false) == SslProtocols.Tls13
            && TlsParityProbe.ResolveClientProtocols(tls12: true, isMacOs: true) == SslProtocols.Tls12, failures);
        Check("gRPC and H2 WebSocket clients accept TLS 1.2 and 1.3 on macOS only",
            GrpcLoadGenerator.ClientSslProtocolsFor(isMacOs: true) == (SslProtocols.Tls12 | SslProtocols.Tls13)
            && GrpcLoadGenerator.ClientSslProtocolsFor(isMacOs: false) == SslProtocols.Tls13
            && Http2WebSocketLoadGenerator.ClientSslProtocolsFor(isMacOs: true)
                == (SslProtocols.Tls12 | SslProtocols.Tls13)
            && Http2WebSocketLoadGenerator.ClientSslProtocolsFor(isMacOs: false) == SslProtocols.Tls13, failures);
    }

    /// <summary>
    /// The native reverse peer wrapper must align the upstream HTTP/2 <c>:scheme</c> with the origin
    /// transport, because the proxy only rewrites it when the downstream request carries a Host header.
    /// </summary>
    private static void CheckPingoraUpstreamScheme(List<string> failures)
    {
        using var stream = typeof(SelfTest).Assembly.GetManifestResourceStream(
            "Titanium.Web.Proxy.RpsLoadProbe.peers.pingora.main.rs");
        if (stream is null)
        {
            failures.Add("native reverse peer wrapper source is not embedded in the probe");
            return;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var source = reader.ReadToEnd();
        Check("native reverse peer wrapper aligns the upstream scheme for HTTP/2 origins",
            source.Contains("if self.origin_h2 && session.is_http2() {", StringComparison.Ordinal)
            && source.Contains("set_upstream_scheme(session, self.origin_tls);", StringComparison.Ordinal)
            && source.Contains("fn set_upstream_scheme(session: &mut Session, origin_tls: bool)",
                StringComparison.Ordinal)
            && source.Contains("let scheme = if origin_tls { \"https\" } else { \"http\" };",
                StringComparison.Ordinal)
            && source.Contains("set_uri(uri)", StringComparison.Ordinal), failures);
    }

    /// <summary>
    /// The native reverse peer wrapper must pin its TLS listener to TLS 1.3 minimum and AES-128-GCM so a
    /// peer comparison does not compare a different protocol version or cipher family.
    /// </summary>
    private static void CheckPingoraListenerTlsPin(List<string> failures)
    {
        using var stream = typeof(SelfTest).Assembly.GetManifestResourceStream(
            "Titanium.Web.Proxy.RpsLoadProbe.peers.pingora.main.rs");
        if (stream is null)
        {
            failures.Add("native reverse peer wrapper source is not embedded in the probe");
            return;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var source = reader.ReadToEnd();

        Check("native reverse peer wrapper pins TLS 1.3 minimum",
            source.Contains($"set_min_proto_version(Some(SslVersion::{PingoraHost.MinimumTlsVersion}))",
                StringComparison.Ordinal), failures);
        Check("native reverse peer wrapper pins TLS 1.3 AES-128-GCM",
            source.Contains($"const TLS13_CIPHER_SUITE: &str = \"{PingoraHost.Tls13CipherSuite}\";",
                StringComparison.Ordinal)
            && source.Contains("set_ciphersuites(TLS13_CIPHER_SUITE)", StringComparison.Ordinal), failures);
        Check("native reverse peer wrapper pins TLS 1.2 AES-128-GCM",
            source.Contains($"const TLS12_CIPHER_SUITE: &str = \"{PingoraHost.Tls12CipherSuite}\";",
                StringComparison.Ordinal)
            && source.Contains("set_cipher_list(TLS12_CIPHER_SUITE)", StringComparison.Ordinal), failures);
        Check("native reverse peer wrapper pins TLS 1.3 AES-128-GCM through the BoringSSL shim",
            source.Contains("trait Tls13CipherPin", StringComparison.Ordinal)
            && source.Contains("impl Tls13CipherPin for TlsSettings", StringComparison.Ordinal)
            && source.Contains("SSL_CTX_set1_tls13_ciphers", StringComparison.Ordinal)
            && source.Contains($"\"{PingoraHost.Tls13CipherSuite}\" => 0x1301,", StringComparison.Ordinal)
            && source.Contains("self.as_ptr()", StringComparison.Ordinal), failures);

        using var cargoStream = typeof(SelfTest).Assembly.GetManifestResourceStream(
            "Titanium.Web.Proxy.RpsLoadProbe.peers.pingora.Cargo.toml");
        if (cargoStream is null)
        {
            failures.Add("native reverse peer manifest is not embedded in the probe");
            return;
        }

        using var cargoReader = new StreamReader(cargoStream, Encoding.UTF8);
        var cargo = cargoReader.ReadToEnd();
        Check("native reverse peer manifest selects the BoringSSL TLS feature",
            cargo.Contains("pingora-proxy = { version = \"=0.9.1\", features = [\"boringssl\"] }",
                StringComparison.Ordinal)
            && !cargo.Contains("features = [\"openssl\"]", StringComparison.Ordinal), failures);
    }

    /// <summary>
    /// <c>compare-handler</c> is the one compare mode that selects its client stack with
    /// <c>--client-tls</c>, so the Windows peer-proxy force must leave it alone while still covering the
    /// peer comparison modes that need the managed client to keep lsass CPU near zero.
    /// </summary>
    private static void CheckCompareHandlerHonorsClientTls(List<string> failures)
    {
        Check("Windows peer comparisons still force managed client TLS",
            RampOrchestrator.ForcesManagedClientTls(isWindows: true, ProbeMode.CompareProduct)
            && RampOrchestrator.ForcesManagedClientTls(isWindows: true, ProbeMode.HaproxyReverseHttp1Tls),
            failures);
        Check("CompareHandler never forces managed client TLS on Windows",
            !RampOrchestrator.ForcesManagedClientTls(isWindows: true, ProbeMode.CompareHandler)
            && !RampOrchestrator.IsPeerComparisonMode(ProbeMode.CompareHandler), failures);
        Check("the managed client TLS force is Windows-only",
            !RampOrchestrator.ForcesManagedClientTls(isWindows: false, ProbeMode.CompareProduct), failures);

        Check("a CSV generator that differs from the requested --client-tls fails the run",
            RampOrchestrator.ClientGeneratorMismatch(true,
                EmbeddedLoadGenerator.ManagedGeneratorName, EmbeddedLoadGenerator.ManagedGeneratorName) is null
            && RampOrchestrator.ClientGeneratorMismatch(false,
                EmbeddedLoadGenerator.DotNetGeneratorName, EmbeddedLoadGenerator.DotNetGeneratorName) is null
            && RampOrchestrator.ClientGeneratorMismatch(false,
                EmbeddedLoadGenerator.ManagedGeneratorName, EmbeddedLoadGenerator.ManagedGeneratorName) is not null
            && RampOrchestrator.ClientGeneratorMismatch(true,
                EmbeddedLoadGenerator.DotNetGeneratorName, EmbeddedLoadGenerator.DotNetGeneratorName) is not null
            && RampOrchestrator.ClientGeneratorMismatch(false,
                EmbeddedLoadGenerator.DotNetGeneratorName, "quic-http3") is null, failures);
    }

    /// <summary>
    /// The origin listener and the peer client offer must pin AES-128-GCM on non-Windows so a Handler
    /// H2 measurement does not compare a managed AES-128 handshake against a peer AES-256 handshake.
    /// </summary>
    private static void CheckOriginAndPeerTls13Aes128Pin(List<string> failures)
    {
        var originProtocols = OriginServer.OriginSslProtocols;
        var originSuites = OriginServer.PinnedCipherSuites;
        Check("origin listener pins AES-128-GCM for every enabled TLS version",
            ((originProtocols & SslProtocols.Tls13) == 0
             || originSuites.Contains(TlsCipherSuite.TLS_AES_128_GCM_SHA256))
            && ((originProtocols & SslProtocols.Tls12) == 0
                || originSuites.Contains(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256)),
            failures);
        Check("origin listener cipher pin follows the non-Windows peer-proxy path",
            OriginServer.PinsCipherSuitesOnServer == YarpProxyHost.PinsCipherSuitesOnServer, failures);

        var https = new HttpsConnectionAdapterOptions();
        OriginServer.ApplyCipherPolicy(https);
        if (OperatingSystem.IsWindows())
        {
            Check("origin listener leaves cipher policy to Schannel on Windows",
                https.OnAuthenticate is null, failures);
        }
        else
        {
            var ssl = new SslServerAuthenticationOptions();
            https.OnAuthenticate?.Invoke(null!, ssl);
            Check("origin listener carries the AES-128-GCM cipher policy on non-Windows",
                ssl.CipherSuitesPolicy is { } originPolicy
                && originPolicy.AllowedCipherSuites.SequenceEqual(originSuites), failures);
        }

        Check("TLS 1.3 peer client offer pins TLS_AES_128_GCM_SHA256",
            EmbeddedLoadGenerator.ClientPinnedCipherSuites(SslProtocols.Tls13)
                .SequenceEqual([TlsCipherSuite.TLS_AES_128_GCM_SHA256]), failures);
        Check("TLS 1.2 peer client offer pins ECDHE-RSA-AES128-GCM-SHA256",
            EmbeddedLoadGenerator.ClientPinnedCipherSuites(SslProtocols.Tls12)
                .SequenceEqual([TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]), failures);

        string? previous = Environment.GetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, null);
            using var tls13Handler = (SocketsHttpHandler)EmbeddedLoadGenerator.CreateHandler(
                explicitProxyUrl: null, keepAlive: true, workload: WorkloadOptions.TinyGet);
            var expected = EmbeddedLoadGenerator.ClientPinnedCipherSuites(WorkloadOptions.TinyGet);
            if (OperatingSystem.IsWindows())
            {
                Check("dotnet-httpclient TLS 1.3 cipher policy stays platform-gated on Windows",
                    tls13Handler.SslOptions.CipherSuitesPolicy is null, failures);
            }
            else
            {
                Check("dotnet-httpclient TLS 1.3 handler pins TLS_AES_128_GCM_SHA256",
                    expected.Contains(TlsCipherSuite.TLS_AES_128_GCM_SHA256)
                    && tls13Handler.SslOptions.CipherSuitesPolicy is { } policy
                    && policy.AllowedCipherSuites.SequenceEqual(expected), failures);
                var parityProtocols = TlsParityProbe.ResolveClientProtocols(tls12: false);
                var parity = TlsParityProbe.PinnedClientCipherSuites(parityProtocols);
                Check("TLS parity probe uses the same client TLS protocol set and AES-128-GCM pin",
                    parity is not null
                    && parity.AllowedCipherSuites.SequenceEqual(
                        EmbeddedLoadGenerator.ClientPinnedCipherSuites(parityProtocols)), failures);
            }

            using var tls12Handler = (SocketsHttpHandler)EmbeddedLoadGenerator.CreateHandler(
                explicitProxyUrl: null, keepAlive: true, workload: WorkloadOptions.ForTls12KeepAlive());
            if (OperatingSystem.IsWindows())
            {
                Check("dotnet-httpclient TLS 1.2 cipher policy stays platform-gated on Windows",
                    tls12Handler.SslOptions.CipherSuitesPolicy is null, failures);
            }
            else
            {
                Check("dotnet-httpclient TLS 1.2 handler still pins ECDHE-RSA-AES128-GCM-SHA256",
                    tls12Handler.SslOptions.CipherSuitesPolicy is { } tls12Policy
                    && tls12Policy.AllowedCipherSuites.SequenceEqual(
                        [TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]), failures);
                var parity12Protocols = TlsParityProbe.ResolveClientProtocols(tls12: true);
                var parity12 = TlsParityProbe.PinnedClientCipherSuites(parity12Protocols);
                Check("TLS parity probe keeps the TLS 1.2 AES-128-GCM pin",
                    parity12 is not null
                    && parity12.AllowedCipherSuites.SequenceEqual(
                        [TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]), failures);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, previous);
        }
    }

    /// <summary>
    /// Pins the peer-comparison fairness contract for every proxy surface: one leaf key type, one
    /// cipher family, matching origin pool depth, and the same TLS version semantics.
    /// <para>Fairness table for the reverse-proxy TLS rows (default run; <c>--tls12</c> opens the TLS 1.2 row):</para>
    /// <list type="table">
    /// <item><term>nginx</term><description>RSA-2048 shared leaf; TLS 1.3 (1.2 with <c>--tls12</c>); AES-128-GCM both versions; resumption via nginx defaults (tickets on, no shared cache pin); <c>worker_processes auto</c> (1 on Darwin hosts with 3 or fewer logical CPUs); <c>h2tls-h1c</c> origin is cleartext HTTP/1.1, no H2 upstream.</description></item>
    /// <item><term>HAProxy</term><description>RSA-2048 shared leaf; TLS 1.3 (1.2 with <c>--tls12</c>, upstream minimum follows origin); AES-128-GCM both versions; resumption via OpenSSL/HAProxy defaults (tickets on); <c>nbthread</c> = logical CPUs; <c>h2tls-h1c</c> origin cleartext HTTP/1.1, <c>h2tls-h2tls</c> TLS H2 via <c>proto h2</c>.</description></item>
    /// <item><term>Envoy</term><description>RSA-2048 shared leaf; TLS 1.3 (1.2 with <c>--tls12</c>, upstream minimum follows origin); AES-128-GCM both versions; resumption via Envoy defaults (auto session tickets); <c>--concurrency</c> = logical CPUs; <c>h2tls-h1c</c> origin cleartext HTTP/1.1, <c>h2tls-h2tls</c> TLS H2 ALPN.</description></item>
    /// <item><term>YARP</term><description>RSA-2048 shared leaf; TLS 1.3 (1.2 with <c>--tls12</c>); AES-128-GCM pinned non-Windows (Schannel/OS default on Windows); resumption via .NET/Kestrel defaults; ASP.NET Kestrel and .NET thread-pool defaults; <c>h2tls-h1c</c> origin HTTP/1.1, <c>h2tls-h2tls</c> HTTP/2 TLS exact version.</description></item>
    /// <item><term>Titanium CLI</term><description>RSA-2048 pinned (<c>server.certificateManager.leafCertificateKeyAlgorithm</c>); TLS 1.3 default, 1.2 with <c>--tls12</c> (<c>server.tls.minVersion</c>); AES-128-GCM both versions (<c>server.tls.cipherSuites</c>, ignored on Windows); .NET SslStream resumption defaults; <c>ThreadPoolWorkerThread</c> product default = max(logical CPUs * 8, 64); origin pool product default 128 (no <c>server.pooling.maxCachedConnections</c> pin); <c>h2tls-h2tls</c> wire re-encrypts to HTTPS with ALPN h2.</description></item>
    /// <item><term>Titanium library</term><description>RSA-2048 shared leaf (warm certificate and CA leaf algorithm); TLS 1.3 (1.2 with <c>--tls12</c>); AES-128-GCM preferred by the managed stack (OS default on the platform stack); .NET SslStream resumption defaults; <c>ThreadPoolWorkerThread</c> = max(logical CPUs * 8, 64), TCP keep-alive and session cancellation tracking at product defaults, and origin pool product default 128; <c>h2tls-h1c</c> origin cleartext HTTP/1.1, <c>h2tls-h2tls</c> HTTPS H2 ALPN.</description></item>
    /// </list>
    /// </summary>
    private static void CheckPeerFairnessPins(List<string> failures)
    {
        Check("loopback server leaf is RSA-2048",
            LoopbackCertificateAuthority.ServerCertificate.GetRSAPublicKey() is { KeySize: 2048 }, failures);

        using (var proxy = new ProxyServer(false, false, false))
        {
            TwpProxyHost.ConfigureSharedTestCa(proxy);
            Check("library harness test CA pins RSA-2048 leaves",
                proxy.CertificateManager.LeafCertificateKeyAlgorithm == CertificateKeyAlgorithm.Rsa2048, failures);
            Check("product default origin pool is 128",
                proxy.MaxCachedConnections == 128, failures);
        }

        using (var proxy = TwpProxyHost.CreateBaseProxy(enableHttp2: false, enableHttp3: false))
        {
            Check("library harness default origin pool is 128, not 256",
                proxy.MaxCachedConnections == 128, failures);
            Check("library harness keeps the product default TCP keep-alive",
                proxy.EnableTcpKeepAlive, failures);
        }

        using (var proxy = TwpProxyHost.CreateBaseProxy(enableHttp2: false, enableHttp3: false,
                   maxCachedConnections: 256))
        {
            Check("--max-cached-connections override still reaches the library proxy",
                proxy.MaxCachedConnections == 256, failures);
        }

        Check("headline lossy arms keep the product default HTTP/2 stream limit",
            TwpProxyHost.LossyH2MaxConcurrentStreams(WorkloadOptions.ForLossy(64 * 1024, 5, 1.0)) is null,
            failures);
        Check("extra -lossy-streamcap8 arm opts into the 8-stream cap",
            TwpProxyHost.LossyH2MaxConcurrentStreams(WorkloadOptions.ForLossy(64 * 1024, 5, 1.0, streamCap8: true))
            == 8, failures);

        TitaniumCliHost.CliArmKind[] tlsArms =
        [
            TitaniumCliHost.CliArmKind.ForwardHostTls,
            TitaniumCliHost.CliArmKind.ForwardHostTlsStrict100,
            TitaniumCliHost.CliArmKind.ForwardHostHttp2,
            TitaniumCliHost.CliArmKind.ForwardHostHttp3,
            TitaniumCliHost.CliArmKind.MutualTls,
            TitaniumCliHost.CliArmKind.PlusJwtRateLimit,
            TitaniumCliHost.CliArmKind.MasqueConnectUdp
        ];

        string? previous = Environment.GetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, null);
            foreach (var kind in tlsArms)
            {
                var yaml = TitaniumCliHost.BuildYaml(kind, listenPort: 8080, originPort: 8081,
                    controlPlanePort: 8082, tunnelAllowedPort: 8083).Replace("\r\n", "\n");
                Check($"{kind} YAML pins the RSA-2048 leaf",
                    yaml.Contains("  certificateManager:\n    leafCertificateKeyAlgorithm: Rsa2048",
                        StringComparison.Ordinal), failures);
                Check($"{kind} YAML pins TLS 1.3 with AES-128-GCM",
                    yaml.Contains("    minVersion: Tls13", StringComparison.Ordinal)
                    && yaml.Contains($"      - {TitaniumCliHost.Tls13CipherSuite}", StringComparison.Ordinal)
                    && yaml.Contains($"      - {TitaniumCliHost.Tls12CipherSuite}", StringComparison.Ordinal),
                    failures);
                Check($"{kind} YAML leaves the origin pool at the product default",
                    !yaml.Contains("maxCachedConnections", StringComparison.Ordinal), failures);
            }

            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, "1");
            var tls12Yaml = TitaniumCliHost.BuildYaml(TitaniumCliHost.CliArmKind.ForwardHostTls,
                listenPort: 8080, originPort: 8081, controlPlanePort: 8082);
            Check("--tls12 CLI YAML lowers the listener minimum to TLS 1.2",
                tls12Yaml.Contains("    minVersion: Tls12", StringComparison.Ordinal)
                && !tls12Yaml.Contains("    minVersion: Tls13", StringComparison.Ordinal), failures);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, previous);
        }

        var json = TitaniumCliHost.BuildJson(TitaniumCliHost.CliArmKind.SingleRoute,
            listenPort: 8080, originPort: 8081, controlPlanePort: 8082);
        Check("JSON CLI arms leave the origin pool at the product default",
            !json.Contains("maxCachedConnections", StringComparison.Ordinal), failures);
    }

    /// <summary>
    /// The lossy shim must deliver the whole response when the client closes its send half first, which is
    /// what a <c>Connection: close</c> request looks like. Disposing both sockets as soon as one pump ended
    /// sent an abortive RST and charged the measured proxy for an error the shim created.
    /// </summary>
    /// <remarks>
    /// Loopback listening sockets are skipped on Windows on purpose: a freshly built binary opening a
    /// listener from a new path can raise a Defender Firewall / UAC prompt, which an unattended run cannot
    /// answer. Linux and macOS cover the case, and the macOS lossy smoke covers it on the lab host too.
    /// </remarks>
    private static void CheckLossyTeardownKeepsTheResponse(List<string> failures)
    {
        if (OperatingSystem.IsWindows())
            return;

        var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        var backendPort = ((IPEndPoint)backend.LocalEndpoint).Port;
        var payload = Encoding.ASCII.GetBytes(new string('r', 48 * 1024));

        // Stand-in origin: read one request, then answer after a pause. The pause is what makes this case
        // deterministic — the client's FIN arrives first, so a shim that disposes both sockets as soon as
        // the client-to-origin pump ends drops the response entirely. That is the live bug this guards:
        // a Connection: close reply (or any response behind the 150 ms stall) was cut off at teardown.
        var originTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await backend.AcceptTcpClientAsync();
                var stream = accepted.GetStream();
                var request = new byte[1024];
                await stream.ReadAtLeastAsync(request, 1, throwOnEndOfStream: false);
                await Task.Delay(200);
                await stream.WriteAsync(payload, CancellationToken.None);
                await stream.FlushAsync(CancellationToken.None);
                accepted.Client.Shutdown(SocketShutdown.Send);
                // Keep the accepted socket open briefly so the FIN (not an RST) is what the shim sees.
                await Task.Delay(100);
            }
            finally
            {
                backend.Stop();
            }
        });

        var link = LossyTcpLink.Start(new Uri($"http://127.0.0.1:{backendPort}/"), delayMs: 0, lossPercent: 100);

        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(IPAddress.Loopback, link.Port);
            if (!connect.Wait(TimeSpan.FromSeconds(5)))
            {
                failures.Add("lossy shim did not accept a connection");
                return;
            }

            var clientStream = client.GetStream();
            clientStream.Write(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"));
            clientStream.Flush();
            // Half-close immediately: this is what the request-then-FIN shape does.
            client.Client.Shutdown(SocketShutdown.Send);

            var received = new MemoryStream();
            var readBuffer = new byte[8 * 1024];
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var completed = Task.Run(async () =>
            {
                try
                {
                    int read;
                    while ((read = await clientStream.ReadAsync(readBuffer, readCts.Token)) > 0)
                        received.Write(readBuffer, 0, read);
                    return true;
                }
                catch (IOException)
                {
                    // A reset is the regression this case exists to catch; report it as a short read.
                    return false;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            });

            var closedCleanly = completed.Wait(TimeSpan.FromSeconds(12)) && completed.Result;
            Check($"lossy teardown delivered the whole {payload.Length}-byte response " +
                  $"(got {received.Length})", received.Length == payload.Length, failures);
            Check("lossy teardown closed with FIN, not an RST", closedCleanly, failures);
        }
        finally
        {
            link.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            originTask.Wait(TimeSpan.FromSeconds(5));
        }
    }
}
