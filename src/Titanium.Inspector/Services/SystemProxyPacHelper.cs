using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Titanium.Inspector.Services;

/// <summary>Detects PAC / WPAD scripts before Inspector replaces system proxy settings.</summary>
public static class SystemProxyPacHelper
{
    private const string RegKeyInternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string RegKeyConnections = RegKeyInternetSettings + @"\Connections";
    private const string RegConnectionSettings = "DefaultConnectionSettings";
    private const string RegAutoConfigUrl = "AutoConfigURL";

    public static bool HasActivePacScript()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return HasWindowsPac();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return HasMacPac();

        return false;
    }

    /// <summary>
    ///     True when Windows is configured for "Automatically detect settings" (WPAD) and nothing else:
    ///     no manual proxy and no explicit PAC URL.
    ///     <para>
    ///         Such a machine follows whatever the network advertises, so writing a manual proxy
    ///         underneath it is not enough - WinINet runs discovery first and the client may still route
    ///         through an advertised script. Inspector clears the discovery bit while it is the system
    ///         proxy and restores it on disable, and this check is what lets the UI warn the operator
    ///         that a network-provided script exists at all.
    ///     </para>
    /// </summary>
    public static bool IsWpadOnlyConfiguration()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;

        try
        {
            using var internetSettings = Registry.CurrentUser.OpenSubKey(RegKeyInternetSettings, false);
            if (internetSettings?.GetValue(RegAutoConfigUrl) is string url && !string.IsNullOrWhiteSpace(url))
                return false;

            using var connections = Registry.CurrentUser.OpenSubKey(RegKeyConnections, false);
            if (connections?.GetValue(RegConnectionSettings) is not byte[] blob || blob.Length <= FlagsOffset)
                return false;

            var flags = blob[FlagsOffset];
            return (flags & AutoDetectFlag) != 0 &&
                   (flags & ManualProxyFlag) == 0 &&
                   (flags & AutoConfigFlag) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Byte offset of the flags field in <c>DefaultConnectionSettings</c>.
    /// </summary>
    private const int FlagsOffset = 8;

    /// <summary>A manual proxy is configured.</summary>
    private const byte ManualProxyFlag = 0x01;

    /// <summary>An auto-configuration script is configured.</summary>
    private const byte AutoConfigFlag = 0x04;

    /// <summary>"Automatically detect settings" (WPAD) is enabled.</summary>
    private const byte AutoDetectFlag = 0x08;

    /// <summary>
    ///     A one-line explanation for the UI when Inspector replaces a WPAD-only configuration, or
    ///     <see langword="null" /> when there is nothing to warn about.
    /// </summary>
    /// <returns>The warning message, or <see langword="null" />.</returns>
    public static string? DescribeWpadWarning() => IsWpadOnlyConfiguration()
        ? "This machine is set to detect proxy settings automatically (WPAD). Titanium Inspector turns " +
          "that off while it is the system proxy and restores it when you disable it."
        : null;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasWindowsPac()
    {
        try
        {
            using var reg = Registry.CurrentUser.OpenSubKey(RegKeyInternetSettings, false);
            var url = reg?.GetValue(RegAutoConfigUrl) as string;
            return !string.IsNullOrWhiteSpace(url);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasMacPac()
    {
        try
        {
            var scutil = File.Exists("/usr/sbin/scutil") ? "/usr/sbin/scutil" : null;
            if (scutil is null)
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = scutil,
                Arguments = "--proxy",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return false;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return ScutilIndicatesPacOrWpad(output);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when <c>scutil --proxy</c> shows PAC or WPAD enabled (Firefox would ignore manual HTTP proxy).</summary>
    internal static bool ScutilIndicatesPacOrWpad(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return false;

        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            var sep = line.IndexOf(':');
            if (sep < 0) continue;
            var key = line[..sep].Trim();
            var value = line[(sep + 1)..].Trim();
            if (!key.Equals("ProxyAutoConfigEnable", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("ProxyAutoDiscoveryEnable", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
