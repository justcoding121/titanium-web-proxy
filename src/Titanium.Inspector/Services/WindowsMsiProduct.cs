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

        if (string.IsNullOrEmpty(processPath))
            return null;

        if (!OperatingSystem.IsWindows()
            && RelatedProductsForTests is null
            && IsPortableInstallFolderForTests is null)
        {
            return null;
        }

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

    /// <summary>
    ///     Test hook for <c>choco upgrade</c>. Returns the process exit code, or null when
    ///     Chocolatey did not start. When set, <c>choco.exe</c> is not started.
    /// </summary>
    internal static Func<string, int?>? RunChocolateyUpgradeForTests { get; set; }

    /// <summary>
    ///     Test hook: replaces <see cref="Process.Start(ProcessStartInfo)"/> for an upgrade that
    ///     must be waited on. Production still builds the elevated <c>choco</c> start info.
    /// </summary>
    internal static Func<ProcessStartInfo, Process?>? StartProcessForTests { get; set; }

    /// <summary>
    ///     Test hook: related products for this upgrade code. When set, Windows Installer is not queried.
    /// </summary>
    internal static Func<IReadOnlyList<RelatedProduct>>? RelatedProductsForTests { get; set; }

    /// <summary>
    ///     Test hook: whether <paramref name="processPath"/> is a portable folder rather than the
    ///     per-machine install. When null, a path outside Program Files is portable.
    /// </summary>
    internal static Func<string, bool>? IsPortableInstallFolderForTests { get; set; }

    /// <summary>
    ///     Test hook: a Chocolatey install that has been checked against this executable, beyond
    ///     a leftover lib folder. When null, a package file snapshot is read.
    /// </summary>
    internal static Func<string?, bool>? ChocolateyOwnsExeForTests { get; set; }

    /// <summary>One product returned by <c>MsiEnumRelatedProducts</c>.</summary>
    /// <param name="Code">Product code, including braces.</param>
    /// <param name="InstallLocation">InstallLocation property, or empty when the installer omitted it.</param>
    internal readonly record struct RelatedProduct(string Code, string? InstallLocation);

    /// <summary>Starts <c>choco uninstall titanium-inspector -y</c>. False when it did not launch.</summary>
    internal static bool StartChocolatey()
    {
        if (StartChocolateyForTests is { } injected)
            return injected();

        return StartChocolateyCommand("uninstall " + ChocolateyPackageId + " -y");
    }

    /// <summary>
    ///     Runs <c>choco upgrade titanium-inspector -y --version &lt;version&gt;</c> and waits.
    ///     <paramref name="prerelease"/> adds <c>--pre</c> only for a prerelease package.
    ///     Null when Chocolatey did not start; otherwise the process exit code.
    /// </summary>
    internal static int? RunChocolateyUpgrade(string version, bool prerelease)
    {
        var arguments = ChocolateyUpgradeArguments(version, prerelease);
        if (RunChocolateyUpgradeForTests is { } injected)
            return injected(arguments);

        return StartChocolateyAndWait(arguments);
    }

    /// <summary>Arguments passed to <c>choco.exe</c> for an in-app upgrade.</summary>
    internal static string ChocolateyUpgradeArguments(string version, bool prerelease)
    {
        var args = "upgrade " + ChocolateyPackageId + " -y --version " + version;
        if (prerelease)
            args += " --pre";
        return args;
    }

    /// <summary>
    ///     True when this executable is the Chocolatey-installed product. A stale
    ///     <c>lib/titanium-inspector</c> folder is not enough: the product code must be this
    ///     install, or a package file snapshot must name this executable.
    /// </summary>
    internal static bool ChocolateyOwnsProcess(string? processPath)
    {
        if (ChocolateyOwnsExeForTests is { } injected)
            return injected(processPath);

        if (string.IsNullOrEmpty(processPath) || !ChocolateyPackageIsRegistered())
            return false;

        if (!string.IsNullOrEmpty(ProductCodeForProcess(processPath)))
            return true;

        return ChocolateySnapshotMatchesExe(processPath);
    }

    /// <summary>
    ///     True when a Chocolatey <c>.files</c> snapshot lists <paramref name="exePath"/>.
    ///     Lines are <c>path</c> or <c>path|checksum</c>.
    /// </summary>
    internal static bool FilesSnapshotNamesExe(string? snapshot, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(snapshot) || string.IsNullOrWhiteSpace(exePath))
            return false;

        string full;
        try
        {
            full = Path.GetFullPath(exePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        foreach (var raw in snapshot.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var path = raw.Split('|')[0].Trim().Trim('"');
            if (path.Length == 0)
                continue;

            try
            {
                if (string.Equals(Path.GetFullPath(path), full, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // A snapshot line that is not a path cannot name this executable.
            }
        }

        return false;
    }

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

    /// <summary>
    ///     Starts Chocolatey elevated and waits for its exit code. Null when it did not start
    ///     or the exit code could not be read. Uninstall does not use this: it must leave
    ///     before Chocolatey deletes the running files.
    /// </summary>
    private static int? StartChocolateyAndWait(string arguments)
    {
        if (!OperatingSystem.IsWindows() && StartProcessForTests is null)
            return null;

        var exe = Path.Combine(ChocolateyInstallRoot(), "bin", "choco.exe");
        if (StartProcessForTests is null && !File.Exists(exe))
            return null;

        try
        {
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
            };
            using var process = StartProcessForTests is { } start ? start(info) : Process.Start(info);
            return ReadExitCode(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The process exit code, or null when the process did not start or has no code.</summary>
    internal static int? ReadExitCode(Process? process)
    {
        if (process is null)
            return null;

        try
        {
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static bool ChocolateySnapshotMatchesExe(string processPath)
    {
        var lib = Path.Combine(ChocolateyInstallRoot(), "lib", ChocolateyPackageId);
        if (!Directory.Exists(lib))
            return false;

        try
        {
            return Directory
                .EnumerateFiles(lib, "*.files", SearchOption.AllDirectories)
                .Any(file => FilesSnapshotNamesExe(File.ReadAllText(file), processPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

    private static string? FindProductCode(string processPath)
    {
        IReadOnlyList<RelatedProduct> products;
        if (RelatedProductsForTests is { } injected)
            products = injected();
        else if (OperatingSystem.IsWindows())
            products = EnumerateRelatedProducts();
        else
            products = [];

        var portable = IsPortableInstallFolderForTests?.Invoke(processPath) ?? !IsUnderProgramFiles(processPath);
        return SelectProductCode(processPath, products, portable);
    }

    /// <summary>
    ///     The product code to hand to <c>msiexec</c>. Path matching wins. When exactly one related
    ///     product recorded no install location (the 8.0.9 installer), that code is still this
    ///     machine install. Several products, and a portable folder, stay on path matching.
    /// </summary>
    internal static string? SelectProductCode(
        string? processPath,
        IReadOnlyList<RelatedProduct> products,
        bool portableFolder)
    {
        if (string.IsNullOrEmpty(processPath) || products.Count == 0)
            return null;

        var located = products.FirstOrDefault(product =>
            ProcessIsUnderInstallLocation(processPath, product.InstallLocation));
        if (located.Code is not null)
            return located.Code;

        if (!portableFolder
            && products.Count == 1
            && string.IsNullOrWhiteSpace(products[0].InstallLocation))
        {
            return products[0].Code;
        }

        return null;
    }

    /// <summary>
    ///     Reads related products until the installer reports there are no more.
    ///     <paramref name="read"/> returns null to stop, or a status, product code, and location.
    /// </summary>
    internal static List<RelatedProduct> CollectRelatedProducts(
        Func<uint, (uint Status, string Code, string? Location)?> read)
    {
        var products = new List<RelatedProduct>();
        for (uint index = 0; index < 16; index++)
        {
            var row = read(index);
            if (row is null)
                break;

            var (status, code, location) = row.Value;
            if (status == ErrorNoMoreItems || status != 0)
                break;
            if (code.Length == 0)
                continue;

            products.Add(new RelatedProduct(code, location));
        }

        return products;
    }

    [SupportedOSPlatform("windows")]
    private static List<RelatedProduct> EnumerateRelatedProducts() =>
        CollectRelatedProducts(ReadRelatedProduct);

    [SupportedOSPlatform("windows")]
    private static (uint Status, string Code, string? Location)? ReadRelatedProduct(uint index)
    {
        var product = new StringBuilder(39);
        var result = MsiEnumRelatedProducts(UpgradeCode, 0, index, product);
        if (result != 0)
            return (result, "", null);

        var code = product.ToString();
        if (code.Length == 0)
            return (0, "", null);

        return (0, code, ReadInstallLocation(code));
    }

    /// <summary>True when the path is under Program Files or Program Files (x86).</summary>
    internal static bool IsUnderProgramFiles(string? processPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(processPath))
            return false;

        string full;
        try
        {
            full = Path.GetFullPath(processPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrEmpty(root))
                continue;

            var normalized = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
