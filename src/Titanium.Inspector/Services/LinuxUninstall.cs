using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network;

namespace Titanium.Inspector.Services;

/// <summary>What <see cref="LinuxUninstall"/> should remove.</summary>
internal sealed record LinuxUninstallOptions
{
    /// <summary>Remove the root CA from the machine-wide store. Requires root.</summary>
    public bool System { get; init; }

    /// <summary>Also remove settings, the root key file and captured sessions.</summary>
    public bool PurgeData { get; init; }

    /// <summary>Home directory to clean. Defaults to the real profile.</summary>
    public string? HomeOverride { get; init; }

    /// <summary>
    /// True when <see cref="HomeOverride"/> is set: nothing outside that folder is touched, so a
    /// test never clears the developer's real proxy or certificate stores.
    /// </summary>
    internal bool IsSandboxed => !string.IsNullOrEmpty(HomeOverride);

    /// <summary>Root CA friendly name. Matches the certificate subject CertificateManager creates.</summary>
    public string FriendlyName { get; init; } = "Titanium Root Certificate Authority";
}

/// <summary>
///     Removes what an Inspector install leaves behind on Linux: the loopback system proxy,
///     the trusted root CA, the app menu entries and the payload. Captured sessions survive
///     unless <see cref="LinuxUninstallOptions.PurgeData"/> is set.
/// </summary>
internal static class LinuxUninstall
{
    private const string LocalDirName = ".local";
    private const string ShareDirName = "share";

    private static readonly string[] LauncherFiles =
    [
        Path.Combine(LocalDirName, "bin", "titanium-inspector"),
        Path.Combine(LocalDirName, ShareDirName, "applications", "titanium-inspector.desktop"),
        Path.Combine(LocalDirName, ShareDirName, "applications", "TitaniumInspector.desktop"),
        Path.Combine(".config", "autostart", "titanium-inspector-clear-proxy.desktop"),
    ];

    private static readonly string[] IconSizes = ["16x16", "32x32", "48x48", "128x128", "256x256", "512x512"];

    /// <summary>Icon id installed by <see cref="LinuxAppRelocation.TryInstallIcons" />.</summary>
    internal static string IconIdForTests { get; set; } = LinuxAppRelocation.IconId;

    /// <summary>
    ///     Test seam: the user hicolor directory the launcher icons were written into. Empty means
    ///     the real <c>~/.local/share/icons/hicolor</c>.
    /// </summary>
    internal static string? IconRootOverrideForTests { get; set; }

    /// <summary>Runs the uninstall. Never throws; every step is best-effort.</summary>
    /// <param name="options">What to remove.</param>
    /// <param name="write">Receives one line per action; defaults to stdout.</param>
    /// <returns>The process exit code: 0 when it finished.</returns>
    [SupportedOSPlatform("linux")]
    public static int Run(LinuxUninstallOptions? options = null, Action<string>? write = null)
    {
        options ??= new LinuxUninstallOptions();
        var log = write ?? Console.WriteLine;
        var home = options.HomeOverride ?? ResolveProcessHome();

        if (options.IsSandboxed)
        {
            // A test home: never touch the developer's real desktop or NSS stores.
            log("Skipped the system proxy (sandboxed home).");
        }
        else
        {
            ClearSystemProxy(log);
        }

        UntrustRootCertificate(options, home, log);
        RemoveLaunchers(home, log);
        RemoveInstallDirectory(home, log);
        if (options.PurgeData)
            RemoveUserData(home, options, log);
        else
        {
            // Settings stay, including a "Not now" on the AppImage install prompt. The local
            // install is gone, so the next time that AppImage opens it is a first run again.
            RearmAppImageInstallPrompt(home, options, log);
            log("Kept settings and captured sessions. Pass --purge-data to remove them.");
        }
        return 0;
    }

    /// <summary>
    ///     The home a production (non-overridden) run cleans. Honors the same environment override the
    ///     proxy helpers read, so a test that exercises the real path cannot delete the developer's
    ///     launchers. Production never sets that variable.
    /// </summary>
    private static string ResolveProcessHome()
    {
        var overridden = Environment.GetEnvironmentVariable(HomeOverrideEnvironmentVariable);
        return string.IsNullOrWhiteSpace(overridden)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : overridden;
    }

    /// <summary>Mirrors <c>CoverageOs.HomeOverrideEnvironmentVariable</c>, which is internal to the proxy.</summary>
    private const string HomeOverrideEnvironmentVariable = "TITANIUM_TEST_HOME";

    private static void ClearSystemProxy(Action<string> log)
    {
        try
        {
            InstalledProxyCleanup.ForceClear();
            log("Cleared the system proxy.");
        }
        catch (Exception ex)
        {
            log("Could not clear the system proxy: " + ex.Message);
        }
    }

    /// <summary>Unit tests point this at a scratch folder instead of the system CA directory.</summary>
    internal static string SystemCaDirectory { get; set; } = "/usr/local/share/ca-certificates";

    /// <summary>Unit tests replace the trust-store refresh; returns true when it ran.</summary>
    internal static Func<bool> RefreshSystemCaStore { get; set; } = RefreshCaStore;

    /// <summary>The production refresh: <c>update-ca-certificates</c>. Also the value tests restore.</summary>
    internal static bool RefreshCaStore() => TryRun("update-ca-certificates");

    /// <summary>Unit tests force the root decision.</summary>
    internal static bool? IsRootForTests { get; set; }

    private static bool IsRoot => IsRootForTests ?? Environment.UserName == "root";

    private static void UntrustRootCertificate(
        LinuxUninstallOptions options, string home, Action<string> log)
    {
        // The key file normally lives in the config directory, which survives a non-purge uninstall,
        // so read it there rather than assuming the payload is gone.
        var removed = UntrustByNickname(options.FriendlyName, home, log);

        var pfx = Path.Combine(ConfigDirectory(home, options), "rootCert.pfx");
        if (File.Exists(pfx))
        {
            try
            {
                // Load just enough to identify the certificate; the private key is not needed.
                using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                    pfx, password: null, X509KeyStorageFlags.EphemeralKeySet);
                log("Found the root key file at " + pfx + " (removed with --purge-data).");
            }
            catch (Exception ex)
            {
                log("Could not read the root key file: " + ex.Message);
            }
        }

        // Every Firefox profile can hold its own trust entry; the default profile alone is not enough.
        if (!options.IsSandboxed)
            removed |= FirefoxCertificateTrust.UntrustInstalledProfiles(options.FriendlyName);

        // The Chromium managed CA policy is separate from NSS: decrypt writes it into each
        // browser's policies/managed directory, and it survives removal of the NSS entry.
        // Leaving it in place keeps a deleted install's CA trusted by every Chromium browser,
        // which is exactly the interception the uninstall is meant to revoke.
        //
        // Runs even for a sandboxed home: RemoveBrowserCaPolicy points the policy resolver at this
        // run's home, so it only ever deletes files under that directory.
        removed |= RemoveBrowserCaPolicy(home, log);

        if (options.System)
            removed |= RemoveSystemTrust(options.FriendlyName, log);

        log(removed ? "Untrusted the Titanium root CA." : "No Titanium root CA trust entries were found.");
    }

    /// <summary>
    ///     Removes the Chromium/Edge/Brave managed CA policy files. Separate from the NSS untrust so a
    ///     CA installed only as browser policy is still revoked.
    /// </summary>
    /// <param name="home">Home whose browser policy directories are cleared.</param>
    /// <param name="log">Receives one line per failure.</param>
    private static bool RemoveBrowserCaPolicy(string home, Action<string> log)
    {
        try
        {
            // CertificateManager owns the resolver and the file name, so a real run clears the real
            // browsers and a sandboxed run can only touch files under the supplied home.
            return CertificateManager.RemoveLinuxBrowserCaPolicy(home);
        }
        catch (Exception ex)
        {
            log("Could not remove the browser CA policy: " + ex.Message);
            return false;
        }
    }

    /// <summary>Mirrors UnixCertificateTrust.SanitizeFileName so the name matches what TrustLinuxSystem wrote.</summary>
    internal static string SystemCaFileName(string friendlyName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = friendlyName.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == ' ')
                chars[i] = '-';
        return new string(chars) + ".crt";
    }

    /// <summary>
    ///     Nicknames older builds wrote for the same certificate. Kept as a field so the removal
    ///     path can try both without duplicating the list.
    /// </summary>
    internal static IReadOnlyList<string> LegacyNicknames => LegacyFriendlyNames;

    private static bool RemoveSystemTrust(string friendlyName, Action<string> log)
    {
        if (!IsRoot)
        {
            log("Removing the machine-wide trust entry needs root; run this as root, or let the package manager remove it.");
            return false;
        }

        var path = Path.Combine(SystemCaDirectory, SystemCaFileName(friendlyName));
        if (!File.Exists(path))
            return false;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Could not remove {path}: {ex.Message}");
            return false;
        }

        log(RefreshSystemCaStore()
            ? "Removed the machine-wide root CA."
            : $"Removed {path}; run update-ca-certificates to refresh the system store.");
        return true;
    }

    /// <summary>Nicknames older builds wrote for the same certificate.</summary>
    private static readonly string[] LegacyFriendlyNames = ["Titanium Inspector Root Certificate"];

    /// <summary>
    ///     Deletes the CA nickname from every NSS database, repeating because a database can
    ///     hold the same certificate under several nicknames left by older builds.
    /// </summary>
    /// <remarks>
    ///     When the root key file is still on disk, a nickname is only deleted when the
    ///     certificate under it is the Titanium root CA. Matching the nickname alone would delete
    ///     an unrelated certificate that happens to carry the same name.
    /// </remarks>
    private static bool UntrustByNickname(string friendlyName, string home, Action<string> log)
    {
        var certutil = CertutilPath ?? FindOnPath("certutil");
        if (certutil is null)
            return false;

        var expectedPem = UntrustRootCertificatePem ?? TryReadRootCertificatePem(home);
        var nicknames = new List<string> { friendlyName };
        nicknames.AddRange(LegacyFriendlyNames);

        var removed = false;
        foreach (var db in NssDatabaseDirectories(home).Where(Directory.Exists))
        {
            foreach (var nickname in nicknames.Distinct(StringComparer.Ordinal))
            {
                if (expectedPem is not null && !NicknameHoldsOurCertificate(certutil, db, nickname, expectedPem))
                    continue;

                removed |= DeleteNickname(certutil, db, nickname);
            }
        }

        if (removed)
            log("Removed the root CA from the browser certificate store.");
        return removed;
    }

    /// <summary>Unit tests point this at a stub certutil so the NSS path runs without NSS.</summary>
    internal static string? CertutilPath { get; set; }

    /// <summary>
    /// Delete one nickname, repeating because a database can hold the same certificate under
    /// several entries left by older builds. Returns true when at least one delete succeeded.
    /// </summary>
    private static bool DeleteNickname(string certutil, string db, string nickname)
    {
        var removed = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (!TryRun(certutil, "-D", "-d", "sql:" + db, "-n", nickname))
                break;
            removed = true;
        }

        return removed;
    }

    /// <summary>Unit tests inject the certificate bytes instead of writing a pfx.</summary>
    internal static string? UntrustRootCertificatePem { get; set; }

    /// <summary>The PEM of the root CA in the config directory, or null when it is not there.</summary>
    private static string? TryReadRootCertificatePem(string home)
    {
        try
        {
            var pfx = Path.Combine(home, ".config", "TitaniumInspector", "rootCert.pfx");
            if (!File.Exists(pfx))
                return null;

            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                pfx, password: null, X509KeyStorageFlags.EphemeralKeySet);
            return certificate.ExportCertificatePem();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    ///     True when the certificate stored under <paramref name="nickname"/> is the one we are
    ///     removing, compared as normalized PEM text so line-ending differences do not matter.
    /// </summary>
    internal static bool NicknameHoldsOurCertificate(
        string certutil, string db, string nickname, string expectedPem)
    {
        var (ok, stdout) = TryRunCapture(certutil, "-L", "-d", "sql:" + db, "-n", nickname, "-a");
        if (!ok)
            return false;

        return NormalizePem(stdout) == NormalizePem(expectedPem);
    }

    /// <summary>Strips whitespace so the same certificate compares equal across line endings.</summary>
    internal static string NormalizePem(string pem) =>
        new(pem.Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>
    ///     NSS databases that can hold the root CA. Mirrors
    ///     <c>UnixCertificateTrust.LinuxNssDatabaseDirectories</c>; duplicating the list keeps
    ///     that helper internal while the uninstaller covers the same browsers.
    /// </summary>
    private static IEnumerable<string> NssDatabaseDirectories(string home)
    {
        const string db = "nssdb";
        yield return Path.Combine(home, ".pki", db);
        yield return Path.Combine(home, "snap", "chromium", "common", ".pki", db);
        yield return Path.Combine(home, "snap", "chromium", "current", ".pki", db);
        yield return Path.Combine(home, "snap", "google-chrome", "common", ".pki", db);
        yield return Path.Combine(home, "snap", "google-chrome", "current", ".pki", db);
        yield return Path.Combine(home, ".var", "app", "org.chromium.Chromium", ".pki", db);
        yield return Path.Combine(home, ".var", "app", "com.google.Chrome", ".pki", db);
        yield return Path.Combine(home, ".var", "app", "com.brave.Browser", ".pki", db);
        yield return Path.Combine(home, "snap", "microsoft-edge", "common", ".pki", db);
        yield return Path.Combine(home, "snap", "microsoft-edge", "current", ".pki", db);
        yield return Path.Combine(home, ".var", "app", "com.microsoft.Edge", ".pki", db);
    }

    private static void RemoveLaunchers(string home, Action<string> log)
    {
        foreach (var relative in LauncherFiles)
        {
            TryDelete(Path.Combine(home, relative), log);
        }

        var iconRoot = string.IsNullOrEmpty(IconRootOverrideForTests)
            ? Path.Combine(home, LocalDirName, ShareDirName, "icons", "hicolor")
            : IconRootOverrideForTests;
        foreach (var path in IconPathsToRemove(iconRoot))
        {
            TryDelete(path, log);
        }

        var apps = Path.Combine(home, LocalDirName, ShareDirName, "applications");
        Run("update-desktop-database", apps);
        Run("gtk-update-icon-cache", "-f", "-t", iconRoot);
    }

    /// <summary>
    ///     Every launcher icon <see cref="LinuxAppRelocation.TryInstallIcons" /> could have written.
    /// </summary>
    /// <remarks>
    ///     Derived from the directory rather than a hardcoded size list: install copies whatever
    ///     sizes the AppImage ships, so a new size would otherwise be left behind in the icon theme
    ///     after uninstall. The fixed size list stays as a fallback for a pruned theme tree.</remarks>
    internal static IEnumerable<string> IconPathsToRemove(string iconRoot)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var icon in InstalledIconFiles(iconRoot).Where(seen.Add))
        {
            yield return icon;
        }

        // Keep the known sizes as a fallback for an install whose theme directory was pruned.
        foreach (var size in IconSizes)
        {
            var known = Path.Combine(iconRoot, size, "apps", IconIdForTests + ".png");
            if (seen.Add(known))
            {
                yield return known;
            }
        }
    }

    /// <summary>Every icon this app could have written into an existing hicolor theme tree.</summary>
    private static IEnumerable<string> InstalledIconFiles(string iconRoot)
    {
        if (!Directory.Exists(iconRoot))
        {
            yield break;
        }

        foreach (var sizeDir in Directory.GetDirectories(iconRoot))
        {
            var appsDir = Path.Combine(sizeDir, "apps");
            if (!Directory.Exists(appsDir))
                continue;

            foreach (var icon in Directory.GetFiles(appsDir, IconIdForTests + ".*"))
            {
                yield return icon;
            }
        }
    }

    private static void RemoveInstallDirectory(string home, Action<string> log)
    {
        var dir = Path.Combine(home, LocalDirName, ShareDirName, LinuxAppRelocation.AppDirName);
        if (!Directory.Exists(dir))
            return;

        // Older builds kept captured sessions here; never delete them on uninstall.
        var cache = Path.Combine(dir, LinuxAppRelocation.SessionCacheFolderName);
        try
        {
            foreach (var child in Directory.GetFileSystemEntries(dir))
            {
                if (string.Equals(child, cache, StringComparison.Ordinal))
                    continue;
                DeletePath(child);
            }

            if (Directory.Exists(cache))
                log($"Kept captured sessions in {cache}");
            else
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex)
        {
            log("Could not remove the install directory: " + ex.Message);
        }
    }

    /// <summary>
    ///     Clears <see cref="InspectorSettings.LinuxAppImageInstallPromptDismissed"/> when settings
    ///     are kept. "Not now" only applies while the user is still choosing not to install; once
    ///     the install has been removed, opening the AppImage must offer Install locally again.
    /// </summary>
    private static void RearmAppImageInstallPrompt(string home, LinuxUninstallOptions options, Action<string> log)
    {
        try
        {
            var path = Path.Combine(ConfigDirectory(home, options), "settings.json");
            if (!File.Exists(path))
                return;

            var settings = new SettingsService(path);
            if (!settings.Current.LinuxAppImageInstallPromptDismissed)
                return;

            settings.Current.LinuxAppImageInstallPromptDismissed = false;
            settings.Save();
            log("The AppImage install prompt will be offered the next time the AppImage is opened.");
        }
        catch (Exception ex)
        {
            log("Could not re-arm the AppImage install prompt: " + ex.Message);
        }
    }

    private static void RemoveUserData(string home, LinuxUninstallOptions options, Action<string> log)
    {
        TryDeleteDirectory(ConfigDirectory(home, options), log);
        var sessionCache = SessionCacheDirectory(home, options);
        TryDeleteDirectory(sessionCache, log);
        RemoveEmptyParent(sessionCache, log);
        var legacyCache = Path.Combine(
            home, LocalDirName, ShareDirName, LinuxAppRelocation.AppDirName,
            LinuxAppRelocation.SessionCacheFolderName);
        TryDeleteDirectory(legacyCache, log);
        RemoveEmptyParent(legacyCache, log);
    }

    /// <summary>Config directory for <paramref name="home"/>, honouring the override in tests.</summary>
    private static string ConfigDirectory(string home, LinuxUninstallOptions options) =>
        options.IsSandboxed
            ? Path.Combine(home, ".config", "TitaniumInspector")
            : InspectorPaths.ConfigDirectory();

    /// <summary>Session cache for <paramref name="home"/>, honouring the override in tests.</summary>
    private static string SessionCacheDirectory(string home, LinuxUninstallOptions options) =>
        options.IsSandboxed
            ? Path.Combine(home, ".cache", "TitaniumInspector", "session-cache")
            : SessionBodyDiskCache.GetDefaultDirectory();

    private static void TryDelete(string path, Action<string> log)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                log("Removed " + path);
            }
        }
        catch (Exception ex)
        {
            log($"Could not remove {path}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Deletes <paramref name="path"/>'s parent when the purge left it empty. Session files live
    ///     in <c>TitaniumInspector/session-cache</c>, so removing only that folder leaves
    ///     <c>~/.cache/TitaniumInspector</c> behind.
    /// </summary>
    private static void RemoveEmptyParent(string path, Action<string> log)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return;

        try
        {
            if (Directory.EnumerateFileSystemEntries(parent).Any())
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("Could not inspect " + parent + ": " + ex.Message);
            return;
        }

        TryDeleteDirectory(parent, log);
    }

    private static void TryDeleteDirectory(string path, Action<string> log)
    {
        try
        {
            if (!Directory.Exists(path))
                return;
            Directory.Delete(path, recursive: true);
            log("Removed " + path);
        }
        catch (Exception ex)
        {
            log($"Could not remove {path}: {ex.Message}");
        }
    }

    private static void DeletePath(string path)
    {
        if (Directory.Exists(path) && !File.Exists(path))
            Directory.Delete(path, recursive: true);
        else
            File.Delete(path);
    }

    private static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static bool TryRun(string fileName, params string[] args)
    {
        // A test that injects only the exit code still needs the capturing hook to stay wired,
        // so an injected run is used for the delete path and capture is left untouched.
        var injected = CertutilRunForTests;
        return injected is not null && !IsCaptureCall(args)
            ? injected(fileName, args) == 0
            : TryRunCapture(fileName, args).Ok;
    }

    /// <summary>True for a <c>certutil -L -a</c> read, which must go through the capture hook.</summary>
    private static bool IsCaptureCall(string[] args) =>
        args.Contains("-L") || args.Contains("-a");

    /// <summary>Unit tests replace the process call so the NSS path runs without certutil or NSS.</summary>
    internal static Func<string, string[], int>? CertutilRunForTests { get; set; }

    /// <summary>Unit tests replace the capturing variant (a <c>-L -a</c> read).</summary>
    internal static Func<string, string[], (bool Ok, string StdOut)>? CertutilCaptureForTests { get; set; }

    private static (bool Ok, string StdOut) TryRunCapture(string fileName, params string[] args)
    {
        var injected = CertutilCaptureForTests;
        if (injected is not null)
            return injected(fileName, args);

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
            // ArgumentList quotes each value, so a home path with a space still reaches certutil intact.
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return (false, "");
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit(15_000);
            return (process.ExitCode == 0, stdout);
        }
        catch
        {
            return (false, "");
        }
    }

    private static void Run(string fileName, params string[] args)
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
            System.Diagnostics.Process.Start(info)?.WaitForExit(10_000);
        }
        catch
        {
            // best-effort helper
        }
    }
}
