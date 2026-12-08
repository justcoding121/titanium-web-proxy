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
    ///     Test hook: whether the Chocolatey package is registered. When set, the lib folder is not read.
    /// </summary>
    internal static Func<bool>? ChocolateyRegisteredForTests { get; set; }

    /// <summary>
    ///     Test hook: starts <c>choco uninstall</c> and reports whether it launched. When set, <c>choco.exe</c> is not started.
    /// </summary>
    internal static Func<bool>? StartChocolateyForTests { get; set; }

    /// <summary>Chocolatey package id. It installs the same MSI and must be removed with it.</summary>
    internal const string ChocolateyPackageId = "titanium-inspector";

    /// <summary>Who was asked to remove the program files.</summary>
    internal enum PackageOwner
    {
        /// <summary>Nothing was asked. This process is not the installed MSI.</summary>
        None,

        /// <summary>Windows Installer. A winget install is this same product.</summary>
        WindowsInstaller,

        /// <summary>Chocolatey, which removes its registration and then the MSI.</summary>
        Chocolatey,
    }

    /// <summary>Result of <see cref="HandOff"/>.</summary>
    /// <param name="Outcome">Whether removal was started.</param>
    /// <param name="Owner">Which manager was asked.</param>
    internal readonly record struct HandoffResult(Handoff Outcome, PackageOwner Owner)
    {
        /// <summary>This process is not the per-machine install.</summary>
        internal static HandoffResult NotInstalled { get; } = new(Handoff.NotInstalledHere, PackageOwner.None);
    }

    /// <summary>
    ///     Starts removal when <paramref name="processPath"/> is the per-machine install.
    ///     Chocolatey is used when that package is registered, because <c>msiexec</c> alone leaves
    ///     <c>choco list</c> showing the app and the next upgrade puts it back.
    ///     A portable copy returns <see cref="Handoff.NotInstalledHere"/> and starts nothing.
    /// </summary>
    internal static HandoffResult HandOff(string? processPath)
    {
        var code = ProductCodeForProcess(processPath);
        if (string.IsNullOrEmpty(code))
            return HandoffResult.NotInstalled;

        if (ChocolateyPackageIsRegistered())
        {
            return new HandoffResult(
                StartChocolatey() ? Handoff.Started : Handoff.FailedToStart,
                PackageOwner.Chocolatey);
        }

        return new HandoffResult(
            TryStartRemoval(code) ? Handoff.Started : Handoff.FailedToStart,
            PackageOwner.WindowsInstaller);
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

    /// <summary>
    ///     True when Chocolatey still has <c>titanium-inspector</c> in its lib folder.
    ///     That folder is the registration <c>msiexec</c> does not remove.
    /// </summary>
    internal static bool ChocolateyPackageIsRegistered()
    {
        if (ChocolateyRegisteredForTests is { } injected)
            return injected();

        if (!OperatingSystem.IsWindows())
            return false;

        var lib = Path.Combine(ChocolateyInstallRoot(), "lib", ChocolateyPackageId);
        return Directory.Exists(lib);
    }

    /// <summary>
    ///     Test hook: starts a Chocolatey command and reports whether it launched.
    ///     The argument is the full <c>choco</c> argument string.
    /// </summary>
    internal static Func<string, bool>? StartChocolateyCommandForTests { get; set; }

    /// <summary>Starts <c>choco uninstall titanium-inspector -y</c>. False when it did not launch.</summary>
    internal static bool StartChocolatey()
    {
        if (StartChocolateyForTests is { } injected)
            return injected();

        return StartChocolateyCommand("uninstall " + ChocolateyPackageId + " -y");
    }

    /// <summary>
    ///     Starts <c>choco upgrade titanium-inspector</c>. <paramref name="prerelease"/> adds
    ///     <c>--pre</c> so a Beta channel can see a prerelease package.
    /// </summary>
    internal static bool StartChocolateyUpgrade(bool prerelease) =>
        StartChocolateyCommand(ChocolateyUpgradeArguments(prerelease));

    /// <summary>Arguments passed to <c>choco.exe</c> for an in-app upgrade.</summary>
    internal static string ChocolateyUpgradeArguments(bool prerelease) =>
        "upgrade " + ChocolateyPackageId + " -y" + (prerelease ? " --pre" : "");

    private static bool StartChocolateyCommand(string arguments)
    {
        if (StartChocolateyCommandForTests is { } injected)
            return injected(arguments);

        if (!OperatingSystem.IsWindows())
            return false;

        var exe = Path.Combine(ChocolateyInstallRoot(), "bin", "choco.exe");
        if (!File.Exists(exe))
            return false;

        try
        {
            // runas shows the consent prompt. Chocolatey's own script then runs msiexec.
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
            };
            return Process.Start(info) is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static string ChocolateyInstallRoot()
    {
        var root = Environment.GetEnvironmentVariable("ChocolateyInstall");
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "chocolatey");
        }

        return root;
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

    // msi.dll exports the Unicode and ANSI names only. ExactSpelling stops the runtime
    // from appending W, so the unsuffixed name fails with EntryPointNotFoundException.
    [SupportedOSPlatform("windows")]
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "MsiEnumRelatedProductsW")]
    private static extern uint MsiEnumRelatedProducts(
        string lpUpgradeCode,
        uint dwReserved,
        uint iProductIndex,
        StringBuilder lpProductBuf);

    [SupportedOSPlatform("windows")]
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "MsiGetProductInfoW")]
    private static extern uint MsiGetProductInfo(
        string szProduct,
        string szAttribute,
        StringBuilder lpValueBuf,
        ref uint pcchValueBuf);
}
