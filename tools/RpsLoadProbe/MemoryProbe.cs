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

            ProbeLog.Info(Format("empty_dotnet", idleDotNet.Id, emptySample.RssBytes));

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

            ProbeLog.Info(Format("idle_cli", cliPid, cliSample.RssBytes));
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

    private static string Format(string label, int pid, long rssBytes) => string.Create(
        CultureInfo.InvariantCulture,
        $"{label} pid={pid} rss_bytes={rssBytes} rss_mib={rssBytes / (1024.0 * 1024.0):F1}");
}
