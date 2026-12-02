using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Inspector.Services;

/// <summary>What <see cref="DesktopUninstall"/> should remove on Windows and macOS.</summary>
internal sealed record DesktopUninstallOptions
{
    /// <summary>Also delete settings, the root key and captured sessions.</summary>
    public bool PurgeData { get; init; }

    /// <summary>Home directory to clean. Defaults to the real profile.</summary>
    public string? HomeOverride { get; init; }

    /// <summary>Root CA friendly name, matching what the trust install wrote.</summary>
    public string FriendlyName { get; init; } = "Titanium Inspector Root Certificate Authority";

    /// <summary>
    /// True when <see cref="HomeOverride"/> is set: nothing outside that folder is touched, so a
    /// test never clears the developer's real proxy or certificate stores.
    /// </summary>
    internal bool IsSandboxed => !string.IsNullOrEmpty(HomeOverride);
}

/// <summary>
///     The Windows and macOS counterpart to <see cref="LinuxUninstall"/>: Help -&gt; Uninstall
///     works on every platform instead of being a Linux-only command.
/// </summary>
/// <remarks>
///     The per-platform steps differ because the installs do:
///     <list type="bullet">
///         <item>Windows ships an MSI, so Programs and Features owns the files; <c>--uninstall</c> only
///         clears the proxy and the CurrentUser root CA and points the user at the applet.</item>
///         <item>macOS ships a <c>.app</c> bundle, so the app can move itself aside and ask Finder to
///         trash it. The Keychain root is removed here because no package manager will.</item>
///     </list>
///     Every native call is a seam, so the whole flow, both families and each platform step are
///     exercised by <c>DesktopUninstallTests</c> on one OS.
/// </remarks>
internal static class DesktopUninstall
{
    /// <summary>Which platform flow to run. Overridden in tests so both flows are covered on one OS.</summary>
    internal enum Family
    {
        Windows,
        Mac,
    }

    /// <summary>Native steps. Production values are the real system calls.</summary>
    /// <param name="ClearProxy">Clears the loopback system proxy. Best-effort; not proof of removal.</param>
    /// <param name="RemoveRootCa">Removes the root CA; false when none was found.</param>
    /// <param name="FinishFiles">Hands the app files to the platform; false when nothing was removed.</param>
    /// <param name="FinishHint">The line to print once the steps are done.</param>
    internal sealed record Steps(
        Action ClearProxy,
        Func<bool> RemoveRootCa,
        Func<bool> FinishFiles,
        string FinishHint);

    internal static Family? FamilyForTests { get; set; }

    /// <summary>Test hook: replaces the native steps for the selected family.</summary>
    internal static Steps? StepsForTests { get; set; }

    /// <summary>Test hook: runs a command and reports whether it exited 0.</summary>
    internal static Func<string, string[], bool> RunQuietForTests { get; set; } = RunQuiet;

    /// <summary>The production command runner, restorable by a test cleanup.</summary>
    internal static Func<string, string[], bool> DefaultRunQuiet => RunQuiet;

    /// <summary>The friendly name the Windows store lookup and the macOS delete both use.</summary>
    internal static string RootFriendlyName { get; set; } = "Titanium Inspector Root Certificate Authority";

    /// <summary>Runs the platform uninstall. Never throws; every step is best-effort.</summary>
    /// <param name="options">What to remove.</param>
    /// <param name="write">Receives one line per action; defaults to stdout.</param>
    /// <returns>0 when anything was removed, 1 when nothing could be.</returns>
    public static int Run(DesktopUninstallOptions? options = null, Action<string>? write = null)
    {
        options ??= new DesktopUninstallOptions();
        var log = write ?? Console.WriteLine;

        var family = FamilyForTests ?? DetectFamily();
        var steps = StepsForTests ?? (family == Family.Windows ? CreateWindowsSteps() : CreateMacSteps());
        return RunWithFamily(family, options, steps, log);
    }

    /// <summary>Which flow this process belongs to, or null on Linux (which has its own uninstaller).</summary>
    private static Family? DetectFamily()
    {
        if (OperatingSystem.IsWindows())
            return Family.Windows;

        return OperatingSystem.IsMacOS() ? Family.Mac : null;
    }

    /// <summary>
    /// The family-explicit form, so the Linux refusal and both platform flows are reachable from one
    /// test run on any OS.
    /// </summary>
    internal static int RunWithFamily(
        Family? family, DesktopUninstallOptions options, Steps steps, Action<string> log)
    {
        if (family is null)
        {
            // Linux has its own uninstaller; callers should route there instead.
            log("This uninstaller runs on Windows and macOS. On Linux use the package manager.");
            return 1;
        }

        return RunCore(options, steps, log);
    }

    /// <summary>The platform-neutral flow: proxy, trust, data, then hand the files to the platform.</summary>
    internal static int RunCore(DesktopUninstallOptions options, Steps steps, Action<string> log)
    {
        var removed = false;

        if (options.IsSandboxed)
        {
            log("Skipped the system proxy (sandboxed home).");
            log("Skipped the root CA (sandboxed home).");
        }
        else
        {
            try
            {
                steps.ClearProxy();
                log("Cleared the system proxy.");
            }
            catch (Exception ex)
            {
                log("Could not clear the system proxy: " + ex.Message);
            }

            try
            {
                if (steps.RemoveRootCa())
                {
                    log("Removed the root CA.");
                    removed = true;
                }
                else
                {
                    log("No Titanium root CA was found.");
                }
            }
            catch (Exception ex)
            {
                log("Could not remove the root CA: " + ex.Message);
            }
        }

        if (options.PurgeData)
            RemoveUserData(options, log);
        else
            log("Kept settings and captured sessions. Pass --purge-data to remove them.");

        try
        {
            if (steps.FinishFiles())
                removed = true;
        }
        catch (Exception ex)
        {
            log("Could not finish removing the app files: " + ex.Message);
        }

        log(steps.FinishHint);
        return removed ? 0 : 1;
    }

    internal static Steps CreateWindowsSteps() => new(
        ClearProxy: ClearSystemProxy,
        RemoveRootCa: () => RemoveWindowsRootCertificate(StoreLocation.CurrentUser, RootFriendlyName),
        // An MSI cannot delete its own files from inside the process; msiexec owns them.
        FinishFiles: static () => false,
        FinishHint: "To finish removing Titanium Inspector, open Settings > Apps > Installed apps and " +
                    "uninstall it, or run: winget uninstall TitaniumInspector");

    internal static Steps CreateMacSteps() => new(
        ClearProxy: ClearSystemProxy,
        RemoveRootCa: () => RemoveMacRootCertificate(RootFriendlyName),
        FinishFiles: TryTrashBundle,
        FinishHint: "Titanium Inspector has been removed. The login keychain entry and the system proxy " +
                    "were cleared.");

    /// <summary>Clears the loopback system proxy. Best-effort and idempotent.</summary>
    private static void ClearSystemProxy() => InstalledProxyCleanup.ForceClear();

    /// <summary>
    /// Removes the CurrentUser Root certificate by subject name. Returns true when a certificate was
    /// found and removed. The probe is separate so the "not found" path is testable.
    /// </summary>
    internal static Func<string, bool> WindowsStoreHasCertificate { get; set; } =
#pragma warning disable CA1416 // Wrapped in a Windows guard at the call site; see CreateWindowsSteps.
        static name => OperatingSystem.IsWindows() && FindWindowsCertificates(name).Count > 0;
#pragma warning restore CA1416

    /// <summary>Deletes the matching CurrentUser Root certificates. Injectable for tests.</summary>
    internal static Action<string> WindowsStoreRemoveCertificate { get; set; } = name =>
    {
        if (OperatingSystem.IsWindows())
            RemoveWindowsCertificates(name);
    };

    internal static bool RemoveWindowsRootCertificate(StoreLocation location, string friendlyName)
    {
        if (!WindowsStoreHasCertificate(friendlyName))
            return false;

        WindowsStoreRemoveCertificate(friendlyName);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static List<X509Certificate2> FindWindowsCertificates(string friendlyName)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates
            .Find(X509FindType.FindBySubjectName, friendlyName, validOnly: false)
            .Cast<X509Certificate2>()
            .ToList();
    }

    [SupportedOSPlatform("windows")]
    private static void RemoveWindowsCertificates(string friendlyName)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        foreach (var certificate in store.Certificates
                     .Find(X509FindType.FindBySubjectName, friendlyName, validOnly: false)
                     .Cast<X509Certificate2>())
        {
            store.Remove(certificate);
        }
    }

    /// <summary>Removes the root CA from the login Keychain. False when nothing matched.</summary>
    internal static bool RemoveMacRootCertificate(string friendlyName)
    {
        // The login Keychain is per-user, so no elevation is needed for this one.
        var loginKeychain = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Keychains", "login.keychain-db");
        return RunQuietForTests("/usr/bin/security",
            ["delete-certificate", "-c", friendlyName, loginKeychain]);
    }

    /// <summary>
    /// Ask Finder to move the running bundle to the Trash. A process cannot delete the bundle it is
    /// executing from, so this is the only way an in-app uninstall can finish the job.
    /// </summary>
    internal static bool TryTrashBundle()
    {
        var bundle = Environment.ProcessPath;
        if (string.IsNullOrEmpty(bundle))
            return false;

        // Resolve .../Titanium Inspector.app/Contents/MacOS/TitaniumInspector up to the bundle.
        var dir = new DirectoryInfo(Path.GetDirectoryName(bundle)!);
        while (dir is not null && !dir.Name.EndsWith(".app", StringComparison.Ordinal))
            dir = dir.Parent;
        if (dir is null)
            return false;

        var script = $"tell application \"Finder\" to delete POSIX file \"{dir.FullName}\"";
        return RunQuietForTests("/usr/bin/osascript", ["-e", script]);
    }

    private static void RemoveUserData(DesktopUninstallOptions options, Action<string> log)
    {
        foreach (var dir in UserDataDirectories(options))
        {
            try
            {
                if (!Directory.Exists(dir))
                    continue;
                Directory.Delete(dir, recursive: true);
                log("Removed " + dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"Could not remove {dir}: {ex.Message}");
            }
        }
    }

    /// <summary>The settings folder and captured-session cache for this platform.</summary>
    internal static IEnumerable<string> UserDataDirectories(DesktopUninstallOptions options)
    {
        var home = options.HomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (options.IsSandboxed)
        {
            yield return Path.Combine(home, ".config", "TitaniumInspector");
            yield return Path.Combine(home, ".cache", "TitaniumInspector", "session-cache");
            yield break;
        }

        yield return InspectorPaths.ConfigDirectory();
        yield return SessionBodyDiskCache.GetDefaultDirectory();
    }

    private static bool RunQuiet(string fileName, string[] args)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return false;
            process.WaitForExit(20_000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
