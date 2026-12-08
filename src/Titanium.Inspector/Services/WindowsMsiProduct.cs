using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Titanium.Inspector.Services;

/// <summary>
///     The per-machine Inspector MSI. Help → Uninstall clears the proxy and the root CA itself,
///     then hands the program files to <c>msiexec</c>, which is the only process that can remove them.
/// </summary>
internal static class WindowsMsiProduct
{
    /// <summary>
    ///     Stable across builds. Each build gets a new product code; this is how the running exe
    ///     finds the product that installed it.
    /// </summary>
    internal const string UpgradeCode = "{A7C3E91B-4F2D-4A8E-9B1C-6D5E8F0A2B3C}";

    private const uint ErrorNoMoreItems = 259;
    private const uint ErrorMoreData = 234;

    /// <summary>What <see cref="HandOff"/> did with the running process.</summary>
    internal enum Handoff
    {
        /// <summary>This process is not the installed MSI. Leave file removal to the caller.</summary>
        NotInstalledHere,

        /// <summary><c>msiexec /x</c> was started.</summary>
        Started,

        /// <summary>The product was found, but <c>msiexec</c> did not start.</summary>
        FailedToStart,
    }

    /// <summary>
    ///     Test hook: product code for a process path, or null when that path is not the MSI.
    ///     When set, the Windows Installer lookup is not called.
    /// </summary>
    internal static Func<string?, string?>? ProductCodeForTests { get; set; }

    /// <summary>
    ///     Test hook: starts removal and reports whether it launched. When set, <c>msiexec</c> is not started.
    /// </summary>
    internal static Func<string, bool>? StartRemovalForTests { get; set; }

    /// <summary>
    ///     Starts <c>msiexec /x</c> when <paramref name="processPath"/> is the per-machine install.
    ///     A portable copy returns <see cref="Handoff.NotInstalledHere"/> and starts nothing.
    /// </summary>
    internal static Handoff HandOff(string? processPath)
    {
        var code = ProductCodeForProcess(processPath);
        if (string.IsNullOrEmpty(code))
            return Handoff.NotInstalledHere;

        return TryStartRemoval(code) ? Handoff.Started : Handoff.FailedToStart;
    }

    /// <summary>Product code whose install directory contains this executable, or null.</summary>
    internal static string? ProductCodeForProcess(string? processPath)
    {
        if (ProductCodeForTests is { } injected)
            return injected(processPath);

        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(processPath))
            return null;

        return FindProductCode(processPath);
    }

    /// <summary>
    ///     True when <paramref name="processPath"/> is the installed exe or a file under that
    ///     install directory. A sibling folder with a longer name does not match.
    /// </summary>
    internal static bool ProcessIsUnderInstallLocation(string? processPath, string? installLocation)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(installLocation))
            return false;

        string exeDir;
        string root;
        try
        {
            var exe = Path.GetFullPath(processPath);
            var dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir))
                return false;

            exeDir = Path.GetFullPath(dir);
            root = Path.GetFullPath(installLocation);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (root.Length == 0)
            return false;

        return exeDir.Equals(root, StringComparison.OrdinalIgnoreCase)
            || exeDir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryStartRemoval(string productCode)
    {
        if (StartRemovalForTests is { } injected)
            return injected(productCode);

        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(productCode))
            return false;

        return StartMsiexec(productCode);
    }

    [SupportedOSPlatform("windows")]
    private static string? FindProductCode(string processPath)
    {
        // One product is normal. The cap only stops a broken installer enumeration from spinning.
        for (uint index = 0; index < 16; index++)
        {
            var product = new StringBuilder(39);
            var result = MsiEnumRelatedProducts(UpgradeCode, 0, index, product);
            if (result == ErrorNoMoreItems)
                return null;
            if (result != 0)
                return null;

            var code = product.ToString();
            if (code.Length == 0)
                continue;

            if (ProcessIsUnderInstallLocation(processPath, ReadInstallLocation(code)))
                return code;
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadInstallLocation(string productCode)
    {
        var capacity = 512u;
        var buffer = new StringBuilder((int)capacity);
        var result = MsiGetProductInfo(productCode, "InstallLocation", buffer, ref capacity);
        if (result == ErrorMoreData)
        {
            capacity += 1;
            buffer = new StringBuilder((int)capacity);
            result = MsiGetProductInfo(productCode, "InstallLocation", buffer, ref capacity);
        }

        return result == 0 ? buffer.ToString() : null;
    }

    [SupportedOSPlatform("windows")]
    private static bool StartMsiexec(string productCode)
    {
        try
        {
            // Passive still shows progress and a consent prompt when removal needs elevation.
            // The product code already includes braces; quoting it would make msiexec reject it.
            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                Arguments = "/x " + productCode + " /passive /norestart",
                UseShellExecute = true,
            };
            return Process.Start(info) is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumRelatedProducts(
        string lpUpgradeCode,
        uint dwReserved,
        uint iProductIndex,
        StringBuilder lpProductBuf);

    [SupportedOSPlatform("windows")]
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfo(
        string szProduct,
        string szAttribute,
        StringBuilder lpValueBuf,
        ref uint pcchValueBuf);
}
