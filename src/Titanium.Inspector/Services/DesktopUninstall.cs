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
/// </remarks>
internal static class DesktopUninstall
{
    /// <summary>Runs the platform uninstall. Never throws; every step is best-effort.</summary>
    /// <param name="options">What to remove.</param>
    /// <param name="write">Receives one line per action; defaults to stdout.</param>
    /// <returns>0 when it finished, 1 when nothing could be removed.</returns>
    public static int Run(DesktopUninstallOptions? options = null, Action<string>? write = null)
    {
        options ??= new DesktopUninstallOptions();
        var log = write ?? Console.WriteLine;

        if (OperatingSystem.IsWindows())
            return RunWindows(options, log);

        if (OperatingSystem.IsMacOS())
            return RunMac(options, log);

        // Linux has its own uninstaller; callers should route there instead.
        log("This uninstaller runs on Windows and macOS. On Linux use the package manager.");
        return 1;
    }

    [SupportedOSPlatform("windows")]
    private static int RunWindows(DesktopUninstallOptions options, Action<string> log)
    {
        var removed = false;

        if (options.IsSandboxed)
            log("Skipped the system proxy (sandboxed home).");
        else
            removed |= ClearSystemProxy(log);

        removed |= RemoveWindowsRootCertificate(options, log);

        if (options.PurgeData)
            RemoveUserData(options, log);
        else
            log("Kept settings and captured sessions. Pass --purge-data to remove them.");

        // An MSI install cannot delete its own files: msiexec needs the product code and elevation.
        log("To finish removing Titanium Inspector, open Settings > Apps > Installed apps and " +
            "uninstall it, or run: winget uninstall TitaniumInspector");
        return removed ? 0 : 1;
    }

    [SupportedOSPlatform("macos")]
    private static int RunMac(DesktopUninstallOptions options, Action<string> log)
    {
        var removed = false;

        if (options.IsSandboxed)
            log("Skipped the system proxy (sandboxed home).");
        else
            removed |= ClearSystemProxy(log);

        removed |= RemoveMacRootCertificate(options, log);

        if (options.PurgeData)
            RemoveUserData(options, log);
        else
            log("Kept settings and captured sessions. Pass --purge-data to remove them.");

        removed |= TryTrashBundle(log);
        return removed ? 0 : 1;
    }

    /// <summary>Clear the loopback system proxy. Returns true when it ran.</summary>
    private static bool ClearSystemProxy(Action<string> log)
    {
        try
        {
            InstalledProxyCleanup.ForceClear();
            log("Cleared the system proxy.");
            return true;
        }
        catch (Exception ex)
        {
            log("Could not clear the system proxy: " + ex.Message);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool RemoveWindowsRootCertificate(DesktopUninstallOptions options, Action<string> log)
    {
        // Never touch a real store from a sandboxed run.
        if (options.IsSandboxed)
        {
            log("Skipped the root CA (sandboxed home).");
            return false;
        }

        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var matches = store.Certificates
                .Find(X509FindType.FindBySubjectName, options.FriendlyName, validOnly: false)
                .Cast<X509Certificate2>()
                .ToList();
            foreach (var certificate in matches)
                store.Remove(certificate);

            log(matches.Count > 0
                ? "Removed the root CA from the current-user certificate store."
                : "No Titanium root CA was found in the current-user store.");
            return matches.Count > 0;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            log("Could not remove the root CA: " + ex.Message);
            return false;
        }
    }

    [SupportedOSPlatform("macos")]
    private static bool RemoveMacRootCertificate(DesktopUninstallOptions options, Action<string> log)
    {
        if (options.IsSandboxed)
        {
            log("Skipped the root CA (sandboxed home).");
            return false;
        }

        try
        {
            // The login Keychain is per-user, so no elevation is needed for this one.
            var loginKeychain = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Keychains", "login.keychain-db");
            var removed = RunQuiet("/usr/bin/security",
                ["delete-certificate", "-c", options.FriendlyName, loginKeychain]);
            log(removed
                ? "Removed the root CA from the login keychain."
                : "No Titanium root CA was found in the login keychain.");
            return removed;
        }
        catch (Exception ex)
        {
            log("Could not remove the root CA: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Ask Finder to move the running bundle to the Trash. A process cannot delete the bundle it is
    /// executing from, so this is the only way an in-app uninstall can finish the job.
    /// </summary>
    [SupportedOSPlatform("macos")]
    private static bool TryTrashBundle(Action<string> log)
    {
        var bundle = Environment.ProcessPath;
        if (string.IsNullOrEmpty(bundle))
            return false;

        // Resolve .../Titanium Inspector.app/Contents/MacOS/TitaniumInspector up to the bundle.
        var dir = new DirectoryInfo(Path.GetDirectoryName(bundle)!);
        while (dir is not null && !dir.Name.EndsWith(".app", StringComparison.Ordinal))
            dir = dir.Parent;
        if (dir is null)
        {
            log("Could not locate the app bundle; drag Titanium Inspector to the Trash to finish.");
            return false;
        }

        var script = $"tell application \"Finder\" to delete POSIX file \"{dir.FullName}\"";
        var trashed = RunQuiet("/usr/bin/osascript", ["-e", script]);
        log(trashed
            ? "Moved the app bundle to the Trash."
            : "Could not move the app bundle to the Trash; drag Titanium Inspector there to finish.");
        return trashed;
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
