using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Titanium.Web.Proxy.RpsLoadProbe;

internal static class MachineInfo
{
    public static string FormatReport(string? nginxVersion, string? haproxyVersion = null, string? envoyVersion = null,
        string? pingoraVersion = null)
    {
        var framework = RuntimeInformation.FrameworkDescription;
        var sb = new StringBuilder();
        sb.AppendLine("=== Machine info ===");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Arch: {RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"Framework: {framework}");
        sb.AppendLine($"Processors (logical): {Environment.ProcessorCount}");
        sb.AppendLine($"CPU: {TryGetCpuName()}");
        sb.AppendLine($"RAM: {TryGetRam()}");
        sb.AppendLine($".NET: {Environment.Version}");
        if (!string.IsNullOrWhiteSpace(nginxVersion))
            sb.AppendLine($"nginx: {nginxVersion}");
        else
            sb.AppendLine("nginx: (not detected)");
        if (!string.IsNullOrWhiteSpace(haproxyVersion))
            sb.AppendLine($"haproxy: {haproxyVersion}");
        else
            sb.AppendLine("haproxy: (not detected)");
        if (!string.IsNullOrWhiteSpace(envoyVersion))
            sb.AppendLine($"envoy: {envoyVersion}");
        else
            sb.AppendLine("envoy: (not detected)");
        if (!string.IsNullOrWhiteSpace(pingoraVersion))
            sb.AppendLine($"pingora: {pingoraVersion}");
        else
            sb.AppendLine("pingora: (not detected)");
        return sb.ToString();
    }

    /// <summary>
    /// When the probe was launched with <c>DOTNET_ROLL_FORWARD=LatestMajor</c> (wiki RPS host),
    /// require a stable .NET 11.0 shared framework. A silent fallback to 10 must not produce a pass.
    /// </summary>
    public static void EnsureWikiHostFramework()
    {
        var roll = Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD");
        if (!string.Equals(roll, "LatestMajor", StringComparison.OrdinalIgnoreCase))
            return;

        var framework = RuntimeInformation.FrameworkDescription;
        if (framework.Contains("Preview", StringComparison.OrdinalIgnoreCase)
            || framework.Contains("RC", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"RPS wiki host must be a stable .NET 11.0 runtime; got '{framework}'.");
        }

        // FrameworkDescription is typically ".NET 11.0.0" (or a later 11.0 patch).
        if (!framework.Contains(".NET 11.0", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"RPS wiki host must run on .NET 11.0 (net10.0 IL + LatestMajor); got '{framework}'.");
        }
    }

    private static string TryGetCpuName()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "unknown";
            }

            if (File.Exists("/proc/cpuinfo"))
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                    {
                        var idx = line.IndexOf(':');
                        if (idx >= 0)
                            return line[(idx + 1)..].Trim();
                    }
                }
            }
        }
        catch
        {
            // ignore
        }

        return "unknown";
    }

    private static string TryGetRam()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var gcInfo = GC.GetGCMemoryInfo();
                if (gcInfo.TotalAvailableMemoryBytes > 0)
                    return FormatBytes(gcInfo.TotalAvailableMemoryBytes);
            }

            if (File.Exists("/proc/meminfo"))
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
                            return FormatBytes(kb * 1024);
                    }
                }
            }

            var info = GC.GetGCMemoryInfo();
            if (info.TotalAvailableMemoryBytes > 0)
                return FormatBytes(info.TotalAvailableMemoryBytes);
        }
        catch
        {
            // ignore
        }

        return "unknown";
    }

    private static string FormatBytes(long bytes)
    {
        var gib = bytes / (1024.0 * 1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{gib:F1} GiB");
    }
}

internal static class CsvWriter
{
    /// <summary>
    /// One row per measure step.
    /// </summary>
    /// <remarks>
    /// <c>proxy_cpu_avg_pct</c> is normalised to <c>sample_cpu_count</c> logical CPUs (100 = the whole
    /// machine busy). The column is emitted next to it because a percentage without its denominator
    /// cannot be converted back to busy cores, and the analysis scripts previously assumed the
    /// measuring host had the same CPU count as the machine that produced the file.
    /// <para>
    /// <c>os</c> and <c>proxy_cpu_us</c> are appended last on purpose: every existing consumer selects
    /// columns by name (<c>Import-Csv</c>, <c>csv.DictReader</c>), so adding at the end keeps older
    /// CSVs and older scripts working unchanged. <c>os</c> is <c>linux</c>/<c>windows</c>/<c>macos</c>
    /// as measured, so a pasted table cannot be attributed to the wrong host. <c>proxy_cpu_us</c> is
    /// microseconds of proxy CPU per successful request
    /// (<c>proxy_cpu_avg_pct × sample_cpu_count / 100 / rps</c>), the same figure
    /// <c>rps-cpu-per-request.py</c> derives, recorded at write time so a chart no longer has to
    /// recompute it from two columns and a host CPU count.
    /// </para>
    /// <para>
    /// <c>proxy_only_rss_peak_bytes</c> and <c>proxy_memory_includes_host</c> are appended after
    /// <c>client_cpu_us</c>, for the same reason. <c>proxy_rss_peak_bytes</c> keeps its original
    /// meaning (the full tree rooted at the serve-proxy host) until the first full run with the new
    /// method is published. The new column is the proxy-only tree: for child-proxy arms (shipped CLI,
    /// native peers) the child proxy PID and its descendants with the host excluded
    /// (<c>proxy_memory_includes_host=0</c>); for library / bare / YARP / MITM arms the proxy runs
    /// inside the host and cannot be separated, so it repeats the host tree and is marked
    /// <c>proxy_memory_includes_host=1</c>. Blank on client-only handler arms.
    /// </para>
    /// </remarks>
    internal const string Header =
        "timestamp_utc,arm,generator,concurrency,duration_s,ok,errors,rps,error_rate_pct,p50_ms,p99_ms,max_ms,meets_slo,nginx_version,haproxy_version,envoy_version,pingora_version,yarp_version,http_versions,max_cached_connections,method,response_bytes,request_bytes,delay_ms,loss_percent,keepalive,proxy_rss_peak_bytes,proxy_cpu_avg_pct,sample_cpu_count,client_connections,os,proxy_cpu_us,net_lsass_cpu_us,proxy_plus_net_lsass_cpu_us,client_rss_peak_bytes,client_cpu_avg_pct,client_cpu_us,proxy_tree_unique_rss_peak_bytes,proxy_only_rss_peak_bytes,proxy_memory_includes_host";

    public static Task WriteHeaderAsync(StreamWriter writer) =>
        writer.WriteLineAsync(Header);

    public static Task WriteRowAsync(StreamWriter writer, string arm, LoadResult result, bool meetsSlo,
        string? nginxVersion, int? maxCachedConnections = null, WorkloadOptions? workload = null,
        string? yarpVersion = null, ProcessResourceSample? resources = null, string? haproxyVersion = null,
        string? envoyVersion = null, LsassCpuSample? lsass = null, ProcessResourceSample? clientResources = null,
        ProcessResourceSample? proxyOnlyResources = null, bool? proxyMemoryIncludesHost = null,
        string? pingoraVersion = null, long? proxyTreeUniqueRssPeakBytes = null)
    {
        workload ??= WorkloadOptions.TinyGet;
        var rss = resources is { } r ? r.PeakRssBytes.ToString(CultureInfo.InvariantCulture) : "";
        // Null CPU (no samples) stays blank. A real 0% is still written as 0.00.
        var cpu = resources?.AvgCpuPercent is { } pct
            ? pct.ToString("F2", CultureInfo.InvariantCulture)
            : "";
        var proxyCpuUs = CpuMicrosecondsPerRequest(resources, result.Rps);
        var netLsassUs = LsassMicrosecondsPerRequest(lsass, result.Rps);
        var sumUs = proxyCpuUs.Length > 0 && netLsassUs.Length > 0
            ? (double.Parse(proxyCpuUs, CultureInfo.InvariantCulture)
               + double.Parse(netLsassUs, CultureInfo.InvariantCulture)).ToString("F2", CultureInfo.InvariantCulture)
            : "";
        var clientRss = clientResources is { } cr ? cr.PeakRssBytes.ToString(CultureInfo.InvariantCulture) : "";
        var clientCpu = clientResources?.AvgCpuPercent is { } cpct
            ? cpct.ToString("F2", CultureInfo.InvariantCulture)
            : "";
        var proxyOnlyRss = proxyOnlyResources is { } por
            ? por.PeakRssBytes.ToString(CultureInfo.InvariantCulture)
            : "";
        var proxyIncludesHost = proxyMemoryIncludesHost is { } included ? (included ? "1" : "0") : "";
        var treeUniqueRss = proxyTreeUniqueRssPeakBytes is { } tur
            ? tur.ToString(CultureInfo.InvariantCulture)
            : "";
        return writer.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:O},{arm},{result.Generator},{result.Concurrency},{result.DurationSeconds:F3},{result.Ok},{result.Errors},{result.Rps:F1},{result.ErrorRatePercent:F4},{result.P50Ms:F2},{result.P99Ms:F2},{result.MaxMs:F2},{(meetsSlo ? 1 : 0)},{Escape(nginxVersion)},{Escape(haproxyVersion)},{Escape(envoyVersion)},{Escape(pingoraVersion)},{Escape(yarpVersion)},{Escape(result.NegotiatedVersionHint)},{(maxCachedConnections?.ToString(CultureInfo.InvariantCulture) ?? "")},{workload.Method},{workload.ResponseBytes},{workload.RequestBytes},{workload.DelayMs},{workload.LossPercent:F2},{(workload.KeepAlive ? 1 : 0)},{rss},{cpu},{Environment.ProcessorCount},{result.ClientConnections},{OsName},{proxyCpuUs},{netLsassUs},{sumUs},{clientRss},{clientCpu},{CpuMicrosecondsPerRequest(clientResources, result.Rps)},{treeUniqueRss},{proxyOnlyRss},{proxyIncludesHost}"));
    }

    private static string LsassMicrosecondsPerRequest(LsassCpuSample? lsass, double rps)
    {
        if (lsass?.NetBusyCores is not { } cores || rps <= 0)
            return string.Empty;
        var micros = cores / rps * 1_000_000.0;
        return micros.ToString("F2", CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Measurement host family, so a pasted row can never be attributed to the wrong OS. Spelled as
    ///     the wiki tables spell it (<c>linux</c>, <c>windows</c>, <c>macos</c>).
    /// </summary>
    public static string OsName =>
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsLinux() ? "linux"
        : "unknown";

    /// <summary>
    ///     Microseconds of proxy CPU per successful request: the busy-core fraction
    ///     (<c>proxy_cpu_avg_pct × sample_cpu_count / 100</c>) divided by throughput. Blank when the PID
    ///     could not be sampled or nothing succeeded, never a fabricated zero.
    /// </summary>
    private static string CpuMicrosecondsPerRequest(ProcessResourceSample? resources, double rps)
    {
        if (resources?.AvgCpuPercent is not { } pct || rps <= 0)
            return string.Empty;
        var busyCores = pct / 100.0 * Environment.ProcessorCount;
        var micros = busyCores / rps * 1_000_000.0;
        return micros.ToString("F2", CultureInfo.InvariantCulture);
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Contains(',') || value.Contains('"'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
