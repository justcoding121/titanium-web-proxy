using System.Diagnostics;
using System.Globalization;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Prints the RSS of an idle empty .NET process and of an idle shipped CLI listening on loopback.
/// The first is the runtime floor; the second shows the proxy footprint without benchmark load.
/// Loopback only: the CLI config binds 127.0.0.1 and no wildcard address is opened.
/// </summary>
internal static class MemoryProbe
{
    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        Environment.SetEnvironmentVariable("TITANIUM_NO_ELEVATE", "1");
        Environment.SetEnvironmentVariable("TITANIUM_SKIP_ROOT_STORE_UI", "1");

        var exe = Environment.ProcessPath
                  ?? throw new InvalidOperationException("Cannot locate current process path.");
        using var idleDotNet = StartIdleDotNetProcess(exe);
        try
        {
            await Task.Delay(500, cancellationToken);
            var emptySample = ProcessResourceSampler.Capture(idleDotNet.Id, includeDescendants: false);
            if (emptySample is null)
            {
                ProbeLog.Error("memory probe: could not sample the idle .NET process");
                return 1;
            }

            ProbeLog.Info(Format("empty_dotnet", idleDotNet.Id, emptySample.RssBytes,
                ProcessResourceSampler.CaptureTreeUniqueRss(idleDotNet.Id, includeDescendants: false)));

            var originPort = TitaniumCliHost.GetFreeTcpPort();
            using var cli = await TitaniumCliHost.StartAsync(originPort,
                TitaniumCliHost.CliArmKind.StaticFiles, cancellationToken);
            if (cli.ChildProxyProcessId is not int cliPid)
            {
                ProbeLog.Error("memory probe: idle CLI exited before it could be sampled");
                return 1;
            }

            await Task.Delay(500, cancellationToken);
            var cliSample = ProcessResourceSampler.Capture(cliPid, includeDescendants: true);
            if (cliSample is null)
            {
                ProbeLog.Error("memory probe: could not sample the idle CLI process");
                return 1;
            }

            ProbeLog.Info(Format("idle_cli", cliPid, cliSample.RssBytes,
                ProcessResourceSampler.CaptureTreeUniqueRss(cliPid, includeDescendants: true)));
            return 0;
        }
        finally
        {
            if (!idleDotNet.HasExited)
            {
                try
                {
                    idleDotNet.Kill();
                }
                catch
                {
                    // The child may already have exited; best-effort cleanup only.
                }
            }
        }
    }

    /// <summary>
    /// Print the tree unique set size and the summed per-process VmRSS for the tree rooted at
    /// <paramref name="pid"/>, for checking that shared pages across a multi-worker peer are counted once.
    /// </summary>
    public static int RunTreeUniqueProbe(int pid)
    {
        var pids = ProcessResourceSampler.GetTreePids(pid, includeDescendants: true);
        var unique = ProcessResourceSampler.CaptureTreeUniqueRss(pid, includeDescendants: true);
        long rssSum = 0;
        foreach (var childPid in pids)
            rssSum += TryReadVmRssBytes(childPid) ?? 0;

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"tree_probe root_pid={pid} pids={pids.Count} tree_unique_bytes={unique?.ToString(CultureInfo.InvariantCulture) ?? "null"} tree_rss_sum_bytes={rssSum}"));
        return unique is null ? 1 : 0;
    }

    private static long? TryReadVmRssBytes(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (!line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                    return kb * 1024;
                return null;
            }
        }
        catch
        {
            // process exited
        }

        return null;
    }

    private static Process StartIdleDotNetProcess(string exe)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--idle-child");
        return Process.Start(psi)
               ?? throw new InvalidOperationException("Failed to start the idle .NET child.");
    }

    private static string Format(string label, int pid, long rssBytes, long? treeUniqueBytes) => string.Create(
        CultureInfo.InvariantCulture,
        $"{label} pid={pid} rss_bytes={rssBytes} rss_mib={rssBytes / (1024.0 * 1024.0):F1} tree_unique_bytes={treeUniqueBytes?.ToString(CultureInfo.InvariantCulture) ?? "null"}");
}
