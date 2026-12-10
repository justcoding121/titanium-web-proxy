using System.Diagnostics;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
///     Forwards <c>--compare-managed-vs-platform</c> to <c>validate-managed-vs-platform.ps1</c>
///     so the pass floors live in one place. The script sits next to the probe sources and is
///     copied beside the built assembly.
/// </summary>
internal static class ManagedVsPlatformCompare
{
    public static int Run(
        string? managedCsv, string? platformCsv, string? nativeCsv, string? gateOs, string? linuxTransport)
    {
        if (string.IsNullOrWhiteSpace(managedCsv) || string.IsNullOrWhiteSpace(platformCsv))
        {
            ProbeLog.Error("--compare-managed-vs-platform requires --managed-csv and --platform-csv.");
            return 2;
        }

        var script = FindScript();
        if (script == null)
        {
            ProbeLog.Error("validate-managed-vs-platform.ps1 was not found beside the probe.");
            return 2;
        }

        var psi = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-ManagedCsv");
        psi.ArgumentList.Add(Path.GetFullPath(managedCsv));
        psi.ArgumentList.Add("-PlatformCsv");
        psi.ArgumentList.Add(Path.GetFullPath(platformCsv));
        if (!string.IsNullOrWhiteSpace(nativeCsv))
        {
            psi.ArgumentList.Add("-NativeCsv");
            psi.ArgumentList.Add(Path.GetFullPath(nativeCsv));
        }

        if (!string.IsNullOrWhiteSpace(gateOs))
        {
            psi.ArgumentList.Add("-Os");
            psi.ArgumentList.Add(gateOs);
        }

        if (!string.IsNullOrWhiteSpace(linuxTransport))
        {
            psi.ArgumentList.Add("-LinuxTransport");
            psi.ArgumentList.Add(linuxTransport);
        }

        var process = Process.Start(psi);
        if (process == null)
        {
            ProbeLog.Error("Failed to start pwsh for validate-managed-vs-platform.ps1.");
            return 2;
        }

        using (process)
        {
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    private static string? FindScript()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; dir != null && i < 8; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "validate-managed-vs-platform.ps1");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
