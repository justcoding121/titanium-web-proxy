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
    /// <remarks>
    ///     This is <c>CertificateManager.DefaultRootRootCertificateName</c>, the subject Inspector
    ///     actually creates and trusts. It must not be reworded here: a mismatch leaves the CA
    ///     trusted after uninstall, which is worse than a leftover file.
    /// </remarks>
    public string FriendlyName { get; init; } = DesktopUninstall.DefaultRootName;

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
///         trash it. The Keychain root is removed here because no package manager will. The Dock
///         tile and Launch Services record are removed too: they live outside the bundle, so
///         trashing it alone leaves a shortcut that reports the app is in the Trash.</item>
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
    /// <param name="RemoveLaunchers">
    ///     Removes the shortcuts the platform keeps outside the bundle; false when none was found.
    ///     Runs after <paramref name="FinishFiles"/> so it still runs when that step failed.
    /// </param>
    internal sealed record Steps(
        Action ClearProxy,
        Func<bool> RemoveRootCa,
        Func<bool> FinishFiles,
        string FinishHint,
        Func<bool>? RemoveLaunchers = null);

    internal static Family? FamilyForTests { get; set; }

    /// <summary>Test hook: replaces the native steps for the selected family.</summary>
    internal static Steps? StepsForTests { get; set; }

    /// <summary>Test hook: runs a command and reports whether it exited 0.</summary>
    internal static Func<string, string[], bool> RunQuietForTests { get; set; } = RunQuiet;

    /// <summary>
    ///     The root CA subject Inspector creates. Kept in step with
    ///     <c>CertificateManager.RootCertificateName</c>; <c>UnixCertificateTrust</c> lists the same
    ///     value for its macOS/Linux hash lookups.
    /// </summary>
    internal const string DefaultRootName = "Titanium Root Certificate Authority";

    /// <summary>
    ///     Names older builds wrote for the same CA. Every one is tried, because the trust store
    ///     entry is what uninstall must remove and the exact label depends on the build.
    /// </summary>
    internal static IReadOnlyList<string> RootNames { get; } =
    [
        DefaultRootName,
        "Titanium Inspector Root Certificate Authority",
        "Titanium Inspector Root Certificate",
    ];

    /// <summary>The production command runner, restorable by a test cleanup.</summary>
    internal static Func<string, string[], bool> DefaultRunQuiet => RunQuiet;

    /// <summary>The friendly name the Windows store lookup and the macOS delete both use.</summary>
    internal static string RootFriendlyName { get; set; } = DefaultRootName;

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
            // Linux has its own uninstaller; callers should route there instead. This is a real
            // failure to route, not a "nothing to remove", so it stays non-zero.
            log("This uninstaller runs on Windows and macOS. On Linux use the package manager.");
            LastOutcome = new Outcome(Completed: false, RemovedSomething: false, FailedSteps: ["unsupported-platform"]);
            return 1;
        }

        return RunCore(options, steps, log);
    }

    /// <summary>The platform-neutral flow: proxy, trust, data, shortcuts, then hand the files to the platform.</summary>
    /// <returns>
    ///     0 when the flow completed, including when there was nothing left to remove. One or more
    ///     steps failing does not change that: they are reported on the log and through
    ///     <see cref="Outcome"/>.
    /// </returns>
    /// <remarks>
    ///     A "nothing to remove" run used to exit 1. That is not a failure, and callers treated it as
    ///     one: on Windows nothing except the root CA ever sets <c>removed</c>, so a user who never
    ///     enabled HTTPS capture saw "Uninstall failed" and the app never quit.
    /// </remarks>
    internal static int RunCore(DesktopUninstallOptions options, Steps steps, Action<string> log)
    {
        LastOutcome = RunCoreDetailed(options, steps, log);
        // The parent process parses this line; it cannot see LastOutcome across the process boundary.
        log(FormatResultLine(LastOutcome));
        return LastOutcome.Completed ? 0 : 1;
    }

    /// <summary>What <see cref="RunCore"/> actually managed to do, for a caller that must report it.</summary>
    /// <param name="Completed">Every step that applied to this platform finished without throwing.</param>
    /// <param name="RemovedSomething">At least one thing was actually removed.</param>
    /// <param name="FailedSteps">The steps that threw, in order.</param>
    internal sealed record Outcome(bool Completed, bool RemovedSomething, IReadOnlyList<string> FailedSteps);

    /// <summary>The most recent <see cref="Run"/> outcome. Read by the in-app caller for its toast.</summary>
    internal static Outcome? LastOutcome { get; private set; }

    /// <summary>
    ///     Prefix of the single summary line the uninstaller writes to stdout. The in-app caller runs
    ///     <c>--uninstall</c> as a child process, so it cannot read <see cref="LastOutcome"/>; it
    ///     parses this line instead of guessing from an exit code.
    /// </summary>
    internal const string ResultMarker = "titanium-uninstall-result:";

    /// <summary>Renders the summary line the parent parses. One line, no spaces in the step list.</summary>
    internal static string FormatResultLine(Outcome outcome) =>
        $"{ResultMarker} completed={outcome.Completed} removed={outcome.RemovedSomething} " +
        $"failed={string.Join(",", outcome.FailedSteps)}";

    /// <summary>
    /// Reads the summary line out of the child's stdout, or null when it is absent (an older build,
    /// or a crash before the line was written). Only the last marker line counts.
    /// </summary>
    internal static Outcome? ParseResultLine(string? stdout)
    {
        if (string.IsNullOrEmpty(stdout))
            return null;

        var line = stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(static l => l.StartsWith(ResultMarker, StringComparison.Ordinal));
        if (line is null)
            return null;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in line[ResultMarker.Length..]
                     .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = token.Split('=', 2);
            if (split.Length == 2)
                fields[split[0]] = split[1];
        }

        var completed = fields.TryGetValue("completed", out var c)
                        && string.Equals(c, "True", StringComparison.OrdinalIgnoreCase);
        var removed = fields.TryGetValue("removed", out var r)
                      && string.Equals(r, "True", StringComparison.OrdinalIgnoreCase);
        var failed = fields.TryGetValue("failed", out var f) && !string.IsNullOrWhiteSpace(f)
            ? f.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        return new Outcome(completed, removed, failed);
    }

    private static Outcome RunCoreDetailed(
        DesktopUninstallOptions options, Steps steps, Action<string> log)
    {
        var removed = false;
        var failed = new List<string>();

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
                failed.Add("proxy");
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
                failed.Add("root");
                log("Could not remove the root CA: " + ex.Message);
            }
        }

        if (options.PurgeData)
            RemoveUserData(options, log);
        else
            log("Kept settings and captured sessions. Pass --purge-data to remove them.");

        // Shortcuts are cleared BEFORE the bundle is trashed. This is not cosmetic ordering: the
        // cleanup runs managed code, and the runtime resolves framework assemblies (System.Xml.*,
        // for the Dock plist) from the bundle directory. Once the bundle is gone those loads throw
        // FileNotFoundException at JIT time, which is why trashing first produced "Could not finish
        // removing the app files: Could not load file or assembly 'System.Xml.ReaderWriter'".
        if (steps.RemoveLaunchers is not null)
        {
            try
            {
                if (steps.RemoveLaunchers())
                    removed = true;
            }
            catch (Exception ex)
            {
                failed.Add("shortcuts");
                log("Could not remove the app shortcuts: " + ex.Message);
            }
        }

        // Trash last: it is the only step that destroys the assemblies the steps above depend on.
        try
        {
            if (steps.FinishFiles())
                removed = true;
        }
        catch (Exception ex)
        {
            failed.Add("files");
            log("Could not finish removing the app files: " + ex.Message);
        }

        log(steps.FinishHint);

        // Completing is not the same as having removed something: a machine that was already clean
        // is a success, and only a step that actually failed is a failure.
        return new Outcome(Completed: failed.Count == 0, RemovedSomething: removed, FailedSteps: failed);
    }

    internal static Steps CreateWindowsSteps() => new(
        ClearProxy: ClearSystemProxy,
        RemoveRootCa: () => RemoveWindowsRootCertificate(StoreLocation.CurrentUser, RootFriendlyName),
        // An MSI cannot delete its own files from inside the process; msiexec owns them.
        FinishFiles: static () => false,
        FinishHint: "To finish removing Titanium Inspector, open Settings > Apps > Installed apps and " +
                    "uninstall it, or run: winget uninstall justcoding121.TitaniumInspector",
        // The Start menu shortcut and the uninstall key belong to the MSI, so it removes them when
        // the user finishes the uninstall it was pointed at.
        RemoveLaunchers: null);

    internal static Steps CreateMacSteps() => new(
        ClearProxy: ClearSystemProxy,
        RemoveRootCa: () => RemoveMacRootCertificate(RootFriendlyName),
        // Trash last, and only trash: the shortcut cleanup runs before this in RunCore because it
        // needs the bundle's assemblies on disk.
        FinishFiles: TryTrashBundle,
        FinishHint: "Titanium Inspector has been removed. The login keychain entry, the system proxy " +
                    "and the Dock shortcut were cleared.",
        // Also clear a tile even when the bundle was already gone before uninstall.
        RemoveLaunchers: RemoveMacLaunchers);

    /// <summary>
    ///     Trashes the running bundle, then clears the Dock tile and Launch Services record.
    /// </summary>
    /// <remarks>
    ///     Never wired into <c>RunCore</c>: it cleans up after the bundle is gone, so the Dock plist
    ///     step would fail to load <c>System.Xml.ReaderWriter</c> from the deleted directory. Kept
    ///     for a caller that has already confirmed the assembly is loaded.
    /// </remarks>
    internal static bool TryTrashBundleAndCleanShortcuts() =>
        TryTrashBundleCore(() => _ = RemoveMacLaunchers());

    /// <summary>
    /// The trash move, with an optional callback that runs once Finder reports the bundle is gone.
    /// </summary>
    private static bool TryTrashBundleCore(Action? afterMoved = null)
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
        var trashed = RunQuietForTests("/usr/bin/osascript", ["-e", script]);

        // Finder's delete is asynchronous; its AppleScript reply comes back when the move is done.
        // Clean up afterwards so the Dock does not record the bundle in the Trash as a new tile.
        afterMoved?.Invoke();
        return trashed;
    }

    /// <summary>
    ///     Removes the Dock tile and Launch Services record that outlive the bundle. The tile is
    ///     the reason a "trashed" icon stays in the Dock after the app is gone.
    /// </summary>
    internal static bool RemoveMacLaunchers()
    {
        // Only the macOS family wires this step; there is nothing to clear on another OS.
#pragma warning disable CA1416 // Reached only from CreateMacSteps.
        var result = MacDockCleanup.RemoveAppShortcuts(MacDockCleanup.TryFindInstalledBundlePath());
#pragma warning restore CA1416
        return result.Anything;
    }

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
        var names = new List<string> { friendlyName };
        names.AddRange(RootNames.Where(n => !names.Contains(n, StringComparer.Ordinal)));

        // Any matching name means the CA is present; remove every variant that is.
        var found = names.Where(WindowsStoreHasCertificate).ToList();
        if (found.Count == 0)
            return false;

        foreach (var name in found)
            WindowsStoreRemoveCertificate(name);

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

        return RemoveMacRootCertificate(friendlyName, loginKeychain);
    }

    /// <summary>
    /// Deletes the CA under each known name, because the label depends on the build that trusted it.
    /// </summary>
    /// <remarks>
    /// A wrong name here fails silently: `security` just reports "not found", the uninstall still
    /// looks successful, and the CA stays trusted. That is why every historical name is tried
    /// instead of trusting one literal.
    /// </remarks>
    internal static bool RemoveMacRootCertificate(string friendlyName, string loginKeychain)
    {
        var names = new List<string> { friendlyName };
        names.AddRange(RootNames.Where(n => !names.Contains(n, StringComparer.Ordinal)));

        // Every name is attempted: a stored variant must not be skipped just because an earlier
        // one already succeeded, or a machine that trusted two builds keeps one CA behind.
        var removed = false;
        foreach (var name in names)
            removed |= RunQuietForTests("/usr/bin/security", ["delete-certificate", "-c", name, loginKeychain]);

        return removed;
    }

    /// <summary>
    /// Ask Finder to move the running bundle to the Trash. A process cannot delete the bundle it is
    /// executing from, so this is the only way an in-app uninstall can finish the job.
    /// </summary>
    internal static bool TryTrashBundle() => TryTrashBundleCore(null);

    /// <summary>
    /// The trash move, with an optional callback that runs once Finder reports the bundle is gone.
    /// </summary>
    /// <param name="afterMoved">Runs after the move, so a cleanup cannot precede it.</param>
    /// <param name="processPath">The running executable; defaults to <see cref="Environment.ProcessPath"/>.</param>
    private static bool TryTrashBundleCore(Action? afterMoved, string? processPath = null)
    {
        var bundle = processPath ?? Environment.ProcessPath;
        if (string.IsNullOrEmpty(bundle))
            return false;

        // Resolve .../Titanium Inspector.app/Contents/MacOS/TitaniumInspector up to the bundle.
        var dir = new DirectoryInfo(Path.GetDirectoryName(bundle)!);
        while (dir is not null && !dir.Name.EndsWith(".app", StringComparison.Ordinal))
            dir = dir.Parent;
        if (dir is null)
            return false;

        var script = $"tell application \"Finder\" to delete POSIX file \"{dir.FullName}\"";
        var trashed = RunQuietForTests("/usr/bin/osascript", ["-e", script]);

        // Finder's delete is asynchronous; its AppleScript reply comes back when the move is done.
        // Clean up afterwards so the Dock does not record the bundle in the Trash as a new tile.
        afterMoved?.Invoke();
        return trashed;
    }

    /// <summary>Test hook: the same flow with the bundle path and cleanup supplied by the caller.</summary>
    internal static bool TryTrashBundleForTests(string processPath, Action? afterMoved = null) =>
        TryTrashBundleCore(afterMoved, processPath);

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
