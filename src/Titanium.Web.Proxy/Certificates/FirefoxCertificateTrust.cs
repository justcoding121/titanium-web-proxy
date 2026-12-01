using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Firefox-specific CA trust: Windows ImportEnterpriseRoots policy / policies.json,
///     profile <c>user.js</c> (and <c>prefs.js</c> when Firefox is not running) so Firefox
///     uses OS roots, plus optional NSS import into the default profile (<c>cert9.db</c>).
///     Does not write into the Firefox.app bundle (that would invalidate the code signature).
/// </summary>
public static class FirefoxCertificateTrust
{
    private const string WindowsPolicySubKey = @"Software\Policies\Mozilla\Firefox\Certificates";
    private const string ImportEnterpriseRootsValue = "ImportEnterpriseRoots";
    private const string EnterpriseRootsPrefName = "security.enterprise_roots.enabled";
    private const string FirefoxProcessName = "firefox";
    private const string MozillaDirName = ".mozilla";
    private const string DistributionDirName = "distribution";
    private const string PoliciesJsonFileName = "policies.json";
    private const string UserJsFileName = "user.js";
    private const string FailedStepTag = "Failed";
    private const string LibraryDirName = "Library";
    private const string ApplicationSupportDirName = "Application Support";
    private const string FirefoxDirName = "Firefox";
    private const string ProfilePathPrefix = "Path=";
    private const string ProfileIsRelativePrefix = "IsRelative=";

    /// <summary>
    ///     Last step tag from <see cref="TryEnableWindowsEnterpriseRoots"/> /
    ///     <see cref="TryEnableEnterpriseRootsUserPref"/> for Inspector ux-trace
    ///     (e.g. HkcuOk, UserJsSkippedFirefoxRunning, UserJsOk, Failed).
    /// </summary>
    public static string? LastEnterpriseRootsStep { get; private set; }
    private static readonly Regex EnterpriseRootsUserPrefLine = new(
        @"^\s*user_pref\s*\(\s*""" + Regex.Escape(EnterpriseRootsPrefName) + @"""\s*,\s*(true|false)\s*\)\s*;\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    /// <summary>True when a Firefox profiles.ini (or common profile root) is present.</summary>
    public static bool IsFirefoxProfilePresent() => TryGetProfilesIniPath(out _);

    /// <summary>
    ///     Windows: enable OS-root trust for Firefox via HKCU policy when allowed,
    ///     otherwise set <c>security.enterprise_roots.enabled</c> in the default profile <c>user.js</c>.
    ///     Also best-effort writes/merges Mozilla <c>policies.json</c> on all OSes.
    /// </summary>
    public static CertificateOsTrustResult TryEnableWindowsEnterpriseRoots()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Cross-platform policies.json is best-effort; user.js remains authoritative off Windows.
            if (TryWriteOrMergeFirefoxPoliciesJson(importEnterpriseRoots: true, userWritableOnly: true))
            {
                LastEnterpriseRootsStep = "PoliciesJsonOk";
                return CertificateOsTrustResult.Ok(
                    "Firefox policies.json updated (" + ImportEnterpriseRootsValue + "); restart Firefox to apply");
            }

            // macOS/Linux: user.js is the supported way to enable OS-root trust without
            // modifying the application bundle (which would break code signing).
            return TryEnableEnterpriseRootsUserPref();
        }

        // Windows: HKCU first. Never touch Program Files policies.json here — CreateDirectory /
        // WriteAllText under Program Files routinely stalls tens of seconds under AV and blocked
        // the Clear+Install background lane (AwaitTrustBg timed out at 8s).
        if (TryWriteWindowsImportEnterpriseRootsPolicy())
        {
            _ = TryWriteOrMergeFirefoxPoliciesJson(importEnterpriseRoots: true, userWritableOnly: true);
            LastEnterpriseRootsStep = "HkcuOk";
            return CertificateOsTrustResult.Ok(
                "Firefox will trust the Windows root CA after you restart Firefox");
        }

        if (!TryResolveDefaultProfileDirectory(out var profileDir, out var resolveError))
        {
            LastEnterpriseRootsStep = FailedStepTag;
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                "Could not set Firefox " + ImportEnterpriseRootsValue + " policy and " +
                (resolveError ?? "no Firefox profile was found"));
        }

        // Avoid prefs.js / locked profile I/O while Firefox is running (multi-minute hangs).
        if (IsFirefoxProcessRunning())
        {
            LastEnterpriseRootsStep = "UserJsSkippedFirefoxRunning";
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                "Could not set HKCU ImportEnterpriseRoots and Firefox is running — " +
                "quit Firefox or set the policy manually, then retry");
        }

        var userJs = TryWriteEnterpriseRootsUserPref(
            profileDir,
            "Firefox will trust the Windows root CA after you restart Firefox (profile preference)");
        LastEnterpriseRootsStep = userJs.Succeeded ? "UserJsOk" : FailedStepTag;
        return userJs;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TryWriteWindowsImportEnterpriseRootsPolicy()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(WindowsPolicySubKey, true);
            if (key is null)
                return false;

            key.SetValue(ImportEnterpriseRootsValue, 1, Microsoft.Win32.RegistryValueKind.DWord);
            var verify = key.GetValue(ImportEnterpriseRootsValue);
            return verify switch
            {
                int i => i == 1,
                long l => l == 1,
                null => false,
                _ => Convert.ToInt32(verify) == 1,
            };
        }
        catch
        {
            return false;
        }
    }

    private static CertificateOsTrustResult TryWriteEnterpriseRootsUserPref(string profileDir, string successMessage)
    {
        try
        {
            EnsureEnterpriseRootsUserPref(profileDir);
            if (!VerifyEnterpriseRootsUserPref(profileDir))
            {
                return CertificateOsTrustResult.Fail(
                    CertificateOsTrustKind.Failed,
                    "Wrote Firefox user.js but security.enterprise_roots.enabled did not validate");
            }

            return CertificateOsTrustResult.Ok(successMessage);
        }
        catch (Exception ex)
        {
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                "Failed to enable Firefox OS-root trust: " + ex.Message);
        }
    }

    /// <summary>Clears the HKCU ImportEnterpriseRoots value and profile user.js pref we may have set.</summary>
    public static bool TryClearWindowsEnterpriseRoots()
    {
        var cleared = false;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WindowsPolicySubKey, writable: true);
                if (key is not null)
                {
                    key.DeleteValue(ImportEnterpriseRootsValue, throwOnMissingValue: false);
                    cleared = true;
                }
            }
            catch
            {
                // ignore
            }

            // While Firefox is running, skip all profile/policies file I/O — WriteAllText /
            // ReadAllText under a locked profile routinely stalls 30–40s and blocked
            // Clear+Install (AwaitTrustBg timed out; TrustBg.Job Clear logged SLOW ~44s).
            // HKCU above is what Enable sets first and is enough to undo policy trust.
            if (IsFirefoxProcessRunning())
                return cleared;

            // User-writable policies only — never Program Files (AV / ACL stalls).
            cleared = TryClearFirefoxPoliciesJsonImportEnterpriseRoots(userWritableOnly: true) || cleared;
        }
        else
        {
            if (IsFirefoxProcessRunning())
                return cleared;

            cleared = TryClearFirefoxPoliciesJsonImportEnterpriseRoots(userWritableOnly: false);
        }

        if (TryResolveDefaultProfileDirectory(out var profileDir, out _))
        {
            try
            {
                // user.js only — never prefs.js (Firefox file lock hangs writers for tens of seconds).
                cleared = ClearEnterpriseRootsPrefFile(Path.Combine(profileDir, UserJsFileName)) || cleared;
            }
            catch
            {
                // ignore
            }
        }

        return cleared;
    }

    /// <summary>
    ///     Enables <c>security.enterprise_roots.enabled</c> in the default Firefox profile
    ///     (<c>user.js</c>; also <c>prefs.js</c> when Firefox is not running) so Firefox trusts
    ///     OS roots (Windows store / macOS Keychain / Linux system CAs).
    /// </summary>
    public static CertificateOsTrustResult TryEnableEnterpriseRootsUserPref()
    {
        // Prefer user-writable policies.json — never block on /usr or app-bundle writes.
        if (TryWriteOrMergeFirefoxPoliciesJson(importEnterpriseRoots: true, userWritableOnly: true))
        {
            LastEnterpriseRootsStep = "PoliciesJsonOk";
            return CertificateOsTrustResult.Ok(
                "Firefox policies.json updated (" + ImportEnterpriseRootsValue + "); restart Firefox to apply");
        }

        if (!TryResolveDefaultProfileDirectory(out var profileDir, out var resolveError))
        {
            LastEnterpriseRootsStep = FailedStepTag;
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                resolveError ?? "Firefox profile not found");
        }

        // Never rewrite user.js / prefs.js while Firefox is running (multi-minute hangs / locks).
        if (IsFirefoxProcessRunning())
        {
            LastEnterpriseRootsStep = "UserJsSkippedFirefoxRunning";
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                "Firefox is running — quit Firefox, then retry Trust CA in Firefox " +
                "(or Export CA and import it under Firefox Authorities)");
        }

        try
        {
            EnsureEnterpriseRootsUserPref(profileDir);
            EnsureEnterpriseRootsPrefFile(Path.Combine(profileDir, "prefs.js"));

            if (!VerifyEnterpriseRootsUserPref(profileDir))
            {
                LastEnterpriseRootsStep = FailedStepTag;
                return CertificateOsTrustResult.Fail(
                    CertificateOsTrustKind.Failed,
                    "Wrote Firefox user.js but security.enterprise_roots.enabled did not validate");
            }

            LastEnterpriseRootsStep = "UserJsOk";
            return CertificateOsTrustResult.Ok(
                "Firefox will trust the OS root CA after you restart Firefox (profile preference)");
        }
        catch (Exception ex)
        {
            LastEnterpriseRootsStep = FailedStepTag;
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                "Failed to enable Firefox OS-root trust: " + ex.Message);
        }
    }

    /// <summary>
    ///     Builds Mozilla enterprise <c>policies.json</c> content enabling ImportEnterpriseRoots,
    ///     merging into <paramref name="existingJson"/> when present so IT policies are preserved.
    /// </summary>
    internal static string BuildOrMergeFirefoxPoliciesJson(string? existingJson, bool importEnterpriseRoots)
    {
        JsonObject root;
        try
        {
            root = ParsePoliciesRoot(existingJson);
        }
        catch (JsonException)
        {
            // Corrupt / non-object existing file: start fresh rather than abort CA trust.
            root = new JsonObject();
        }

        if (root["policies"] is not JsonObject policies)
        {
            policies = new JsonObject();
            root["policies"] = policies;
        }

        if (policies["Certificates"] is not JsonObject certificates)
        {
            certificates = new JsonObject();
            policies["Certificates"] = certificates;
        }

        if (importEnterpriseRoots)
            certificates[ImportEnterpriseRootsValue] = true;
        else
            certificates.Remove(ImportEnterpriseRootsValue);

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    ///     True when JSON is a Mozilla policies document with Certificates.ImportEnterpriseRoots=true.
    ///     Extra top-level/policy keys are allowed (forward compatible).
    /// </summary>
    internal static bool TryValidateFirefoxPoliciesJson(string json, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return TryValidateFirefoxPoliciesDocument(doc.RootElement, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Best-effort write/merge of Firefox policies.json into known OS locations.</summary>
    /// <param name="userWritableOnly">
    ///     When true (Windows Clear/Install background lane), skip Program Files paths that
    ///     stall under AV / ACL denial for tens of seconds.
    /// </param>
    internal static bool TryWriteOrMergeFirefoxPoliciesJson(
        bool importEnterpriseRoots,
        bool userWritableOnly = false)
    {
        var any = false;
        foreach (var path in GetFirefoxPoliciesJsonPaths(userWritableOnly))
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var existing = File.Exists(path) ? File.ReadAllText(path) : null;
                var json = BuildOrMergeFirefoxPoliciesJson(existing, importEnterpriseRoots);
                if (importEnterpriseRoots && !TryValidateFirefoxPoliciesJson(json, out _))
                    continue;

                var temp = path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, path, overwrite: true);

                if (!importEnterpriseRoots)
                {
                    any = true;
                    continue;
                }

                var onDisk = File.ReadAllText(path);
                if (TryValidateFirefoxPoliciesJson(onDisk, out _))
                    any = true;
            }
            catch
            {
                // /etc and Program Files often need elevation — ignore.
            }
        }

        return any;
    }

    private static bool TryClearFirefoxPoliciesJsonImportEnterpriseRoots(bool userWritableOnly = false)
    {
        var cleared = false;
        foreach (var path in GetFirefoxPoliciesJsonPaths(userWritableOnly))
        {
            try
            {
                if (!File.Exists(path))
                    continue;
                var existing = File.ReadAllText(path);
                if (!existing.Contains(ImportEnterpriseRootsValue, StringComparison.Ordinal))
                    continue;
                var json = BuildOrMergeFirefoxPoliciesJson(existing, importEnterpriseRoots: false);
                File.WriteAllText(path, json);
                cleared = true;
            }
            catch
            {
                // ignore
            }
        }

        return cleared;
    }

    /// <summary>Known Mozilla policies.json locations (system + user-writable fallbacks).</summary>
    internal static IEnumerable<string> GetFirefoxPoliciesJsonPaths(bool userWritableOnly = false)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsWindows())
        {
            if (!userWritableOnly)
            {
                var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                yield return Path.Combine(programFiles, "Mozilla Firefox", DistributionDirName, PoliciesJsonFileName);
                if (!string.IsNullOrEmpty(programFilesX86))
                    yield return Path.Combine(programFilesX86, "Mozilla Firefox", DistributionDirName, PoliciesJsonFileName);
            }

            // User-level distribution next to the profile root (portable / some enterprise layouts).
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            yield return Path.Combine(appData, "Mozilla", FirefoxDirName, DistributionDirName, PoliciesJsonFileName);
            yield break;
        }

        if (OperatingSystem.IsMacOS())
        {
            // Never write Firefox.app/.../distribution — that invalidates the code signature.
            yield return Path.Combine(home, LibraryDirName, ApplicationSupportDirName, FirefoxDirName, DistributionDirName,
                PoliciesJsonFileName);
            yield return Path.Combine(home, LibraryDirName, ApplicationSupportDirName, "FirefoxDeveloperEdition",
                DistributionDirName, PoliciesJsonFileName);
            yield return Path.Combine(home, LibraryDirName, ApplicationSupportDirName, "Firefox Nightly", DistributionDirName,
                PoliciesJsonFileName);
            yield break;
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (var path in GetLinuxFirefoxPoliciesJsonPaths(home))
                yield return path;
        }
    }

    private static JsonObject ParsePoliciesRoot(string? existingJson)
    {
        if (string.IsNullOrWhiteSpace(existingJson))
            return new JsonObject();

        return JsonNode.Parse(existingJson) as JsonObject ?? new JsonObject();
    }

    private static bool TryValidateFirefoxPoliciesDocument(JsonElement root, out string? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "policies.json root must be an object";
            return false;
        }

        if (!root.TryGetProperty("policies", out var policies) ||
            policies.ValueKind != JsonValueKind.Object)
        {
            error = "missing policies object";
            return false;
        }

        if (!policies.TryGetProperty("Certificates", out var certs) ||
            certs.ValueKind != JsonValueKind.Object)
        {
            error = "missing policies.Certificates";
            return false;
        }

        if (!certs.TryGetProperty(ImportEnterpriseRootsValue, out var flag) ||
            flag.ValueKind != JsonValueKind.True)
        {
            error = ImportEnterpriseRootsValue + " is not true";
            return false;
        }

        return true;
    }

    private static IEnumerable<string> GetLinuxFirefoxPoliciesJsonPaths(string home)
    {
        yield return "/etc/firefox/policies/" + PoliciesJsonFileName;
        yield return Path.Combine("/usr/lib/firefox", DistributionDirName, PoliciesJsonFileName);
        yield return Path.Combine("/usr/lib64/firefox", DistributionDirName, PoliciesJsonFileName);
        yield return Path.Combine(home, MozillaDirName, FirefoxProcessName, DistributionDirName, PoliciesJsonFileName);
        yield return Path.Combine(home, "snap", FirefoxProcessName, "common", MozillaDirName, FirefoxProcessName,
            DistributionDirName, PoliciesJsonFileName);
        yield return Path.Combine(home, ".var", "app", "org.mozilla.firefox", MozillaDirName, FirefoxProcessName,
            DistributionDirName, PoliciesJsonFileName);
    }

    internal static void EnsureEnterpriseRootsUserPref(string profileDirectory) =>
        EnsureEnterpriseRootsPrefFile(Path.Combine(profileDirectory, UserJsFileName));

    /// <summary>
    ///     Split pref-file text into logical lines without the CRLF pitfall:
    ///     <c>Split(['\r','\n'])</c> treats CR and LF as separate separators and inserts a
    ///     phantom empty line between every real line. Re-joining with
    ///     <see cref="Environment.NewLine"/> then doubles blank lines on every rewrite —
    ///     TrustBg Clear/Enable loops grew a profile <c>user.js</c> to hundreds of MB.
    /// </summary>
    internal static string[] SplitPrefFileLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [""];

        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return text.Split('\n');
    }

    internal static void EnsureEnterpriseRootsPrefFile(string prefFile)
    {
        const string prefLine = "user_pref(\"" + EnterpriseRootsPrefName + "\", true);";
        if (File.Exists(prefFile))
        {
            // Huge prefs.js / user.js under a live profile can OOM ReadAllText in tests/CI.
            var len = new FileInfo(prefFile).Length;
            if (len > 2 * 1024 * 1024)
                throw new IOException($"Firefox pref file too large to rewrite safely ({len} bytes)");

            var text = File.ReadAllText(prefFile);
            var lines = SplitPrefFileLines(text);
            var found = false;
            for (var i = 0; i < lines.Length; i++)
            {
                // Only rewrite real user_pref lines — never comments or lockPref.
                if (!EnterpriseRootsUserPrefLine.IsMatch(lines[i]))
                    continue;
                lines[i] = prefLine;
                found = true;
            }

            if (found)
            {
                File.WriteAllText(prefFile, string.Join(Environment.NewLine, lines));
                return;
            }

            File.AppendAllText(prefFile, Environment.NewLine + prefLine + Environment.NewLine);
            return;
        }

        File.WriteAllText(prefFile, prefLine + Environment.NewLine);
    }

    internal static bool VerifyEnterpriseRootsUserPref(string profileDirectory)
    {
        var userJs = Path.Combine(profileDirectory, UserJsFileName);
        if (!File.Exists(userJs)) return false;
        foreach (var line in File.ReadLines(userJs))
        {
            var m = EnterpriseRootsUserPrefLine.Match(line);
            if (m.Success && m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    // Invoked via reflection from unit tests (BootstrapAndFirefoxHelperCoverageTests).
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell",
        "S1144:Unused private types or members should be removed",
        Justification = "Called via reflection from BootstrapAndFirefoxHelperCoverageTests.")]
    private static bool ClearEnterpriseRootsUserPref(string profileDirectory)
    {
        var cleared = ClearEnterpriseRootsPrefFile(Path.Combine(profileDirectory, UserJsFileName));
        if (!IsFirefoxProcessRunning())
            cleared = ClearEnterpriseRootsPrefFile(Path.Combine(profileDirectory, "prefs.js")) || cleared;
        return cleared;
    }

    private static bool ClearEnterpriseRootsPrefFile(string prefFile)
    {
        if (!File.Exists(prefFile)) return false;

        // Cap rewrite size — huge prefs under AV + lock can stall Clear for tens of seconds.
        var len = new FileInfo(prefFile).Length;
        if (len > 2 * 1024 * 1024)
            return false;

        string text;
        using (var fs = new FileStream(prefFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(fs))
            text = reader.ReadToEnd();

        var lines = SplitPrefFileLines(text);
        var filtered = lines.Where(l => !EnterpriseRootsUserPrefLine.IsMatch(l)).ToArray();
        if (filtered.Length == lines.Length)
            return false;

        var temp = prefFile + ".tmp";
        File.WriteAllText(temp, string.Join(Environment.NewLine, filtered));
        File.Move(temp, prefFile, overwrite: true);
        return true;
    }

    /// <summary>
    ///     Imports the CA into every installed Firefox profile NSS DB (classic, Snap, Flatpak).
    ///     Firefox does not use <c>~/.pki/nssdb</c>, so the decrypt checkbox has to trust each profile.
    /// </summary>
    public static CertificateOsTrustResult TrustInstalledProfiles(
        X509Certificate2 certificate,
        string friendlyName) =>
        TrustInstalledProfiles(certificate, friendlyName, new ProcessRunner());

    /// <summary>
    ///     Imports the CA into the default Firefox profile NSS DB via <c>certutil</c>.
    ///     Caller should ensure Firefox is not locking the DB.
    /// </summary>
    public static CertificateOsTrustResult TrustDefaultProfile(
        X509Certificate2 certificate,
        string friendlyName) =>
        TrustDefaultProfile(certificate, friendlyName, new ProcessRunner());

    /// <summary>Best-effort removal of the CA nickname from the default Firefox profile.</summary>
    public static bool UntrustDefaultProfile(string friendlyName) =>
        UntrustDefaultProfile(friendlyName, new ProcessRunner());

    /// <summary>
    ///     Removes the CA nickname from every installed Firefox profile NSS DB. Firefox keeps a
    ///     separate trust entry per profile, so clearing only the default one leaves the CA
    ///     trusted in any other profile the user opens.
    /// </summary>
    public static bool UntrustInstalledProfiles(string friendlyName) =>
        UntrustInstalledProfiles(friendlyName, new ProcessRunner());

    internal static bool UntrustInstalledProfiles(string friendlyName, IProcessRunner runner)
    {
        // certutil against a live profile DB can hang indefinitely.
        if (IsFirefoxProcessRunning())
            return false;

        var certutil = UnixCertificateTrust.FindCertutil(runner);
        if (certutil is null)
            return false;

        var removed = false;
        foreach (var profileDir in ListInstalledProfileDirectories())
        {
            if (!File.Exists(Path.Combine(profileDir, "cert9.db")) &&
                !File.Exists(Path.Combine(profileDir, "cert8.db")))
                continue;

            try
            {
                var result = runner.Run(certutil, $"-d sql:\"{profileDir}\" -D -n \"{Escape(friendlyName)}\"");
                removed |= result is { Succeeded: true };
            }
            catch
            {
                // ignore per-profile failures; the remaining profiles still get cleared
            }
        }

        return removed;
    }

    /// <summary>
    ///     Clears enterprise-roots policy/prefs (HKCU / user.js). Does <b>not</b> run NSS
    ///     <c>certutil</c> — that can hang for minutes on a locked Firefox profile and blocked
    ///     Clear/reinstall on "Finishing root CA removal…". Use Trust/Untrust Firefox for NSS.
    /// </summary>
    public static void ClearRootTrustBestEffort(string? friendlyName)
    {
        try
        {
            if (string.Equals(Environment.GetEnvironmentVariable("TITANIUM_SKIP_ROOT_STORE_UI"), "1",
                    StringComparison.Ordinal))
                return;

            _ = friendlyName; // nickname reserved for explicit Trust Firefox / Untrust Firefox
            TryClearWindowsEnterpriseRoots();
        }
        catch
        {
            // best-effort
        }
    }

    internal static CertificateOsTrustResult TrustInstalledProfiles(
        X509Certificate2 certificate,
        string friendlyName,
        IProcessRunner runner)
    {
        var profiles = ListInstalledProfileDirectories();
        if (profiles.Count == 0)
            return TrustDefaultProfile(certificate, friendlyName, runner);

        var certutil = UnixCertificateTrust.FindCertutil(runner);
        if (certutil is null)
            return UnixCertificateTrust.ProbeCertutilInstall(runner);

        var cerPath = UnixCertificateTrust.WriteTempCer(certificate);
        try
        {
            var importedProfileCount = 0;
            string? lastError = null;
            foreach (var profileDir in profiles)
            {
                if (!File.Exists(Path.Combine(profileDir, "cert9.db")) &&
                    !File.Exists(Path.Combine(profileDir, "cert8.db")))
                    continue;

                runner.Run(certutil, $"-d sql:\"{profileDir}\" -D -n \"{Escape(friendlyName)}\"");
                var add = runner.Run(certutil,
                    $"-d sql:\"{profileDir}\" -A -t \"C,,\" -n \"{Escape(friendlyName)}\" -i \"{cerPath}\"");
                var list = runner.Run(certutil, $"-d sql:\"{profileDir}\" -L");
                if (add is { Succeeded: true } &&
                    list is { Succeeded: true } &&
                    list.StandardOutput.Contains(friendlyName, StringComparison.OrdinalIgnoreCase))
                {
                    importedProfileCount++;
                    continue;
                }

                lastError = string.IsNullOrWhiteSpace(add?.StandardError)
                    ? "certutil failed to import the CA into " + profileDir
                    : add.StandardError.Trim();
            }

            if (importedProfileCount > 0)
            {
                return CertificateOsTrustResult.Ok(
                    "Firefox will use the Titanium root CA in " + importedProfileCount +
                    " profile(s) after you restart Firefox");
            }

            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.NssFailed,
                lastError ?? "No Firefox profile database accepted the CA");
        }
        catch (Exception ex)
        {
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.NssFailed,
                "Firefox NSS import failed: " + ex.Message);
        }
        finally
        {
            try { File.Delete(cerPath); } catch { /* best effort */ }
        }
    }

    internal static CertificateOsTrustResult TrustDefaultProfile(
        X509Certificate2 certificate,
        string friendlyName,
        IProcessRunner runner)
    {
        if (!TryResolveDefaultProfileDirectory(out var profileDir, out var resolveError))
        {
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                resolveError ?? "Firefox profile not found");
        }

        var certutil = UnixCertificateTrust.FindCertutil(runner);
        if (certutil is null)
            return UnixCertificateTrust.ProbeCertutilInstall(runner);

        if (IsFirefoxProcessRunning())
        {
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.Failed,
                "Firefox appears to be running. Quit Firefox, then retry Trust CA in Firefox.");
        }

        var cerPath = UnixCertificateTrust.WriteTempCer(certificate);
        try
        {
            // Delete existing nickname first (ignore failure), then add as trusted CA.
            runner.Run(certutil, $"-d sql:\"{profileDir}\" -D -n \"{Escape(friendlyName)}\"");
            var add = runner.Run(certutil,
                $"-d sql:\"{profileDir}\" -A -t \"C,,\" -n \"{Escape(friendlyName)}\" -i \"{cerPath}\"");
            if (add is not { Succeeded: true })
            {
                return CertificateOsTrustResult.Fail(
                    CertificateOsTrustKind.NssFailed,
                    string.IsNullOrWhiteSpace(add?.StandardError)
                        ? "certutil failed to import the CA into the Firefox profile"
                        : add.StandardError.Trim());
            }

            // certutil -A can exit 0 as a silent no-op when the DER exists under another nickname.
            var list = runner.Run(certutil, $"-d sql:\"{profileDir}\" -L");
            if (list is { Succeeded: true } &&
                list.StandardOutput.Contains(friendlyName, StringComparison.OrdinalIgnoreCase))
            {
                return CertificateOsTrustResult.Ok(
                    "Firefox will use the Titanium root CA after you restart Firefox");
            }

            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.NssFailed,
                "certutil reported success but the CA nickname is missing from the Firefox NSS database");
        }
        catch (Exception ex)
        {
            return CertificateOsTrustResult.Fail(
                CertificateOsTrustKind.NssFailed,
                "Firefox NSS import failed: " + ex.Message);
        }
        finally
        {
            try { File.Delete(cerPath); } catch { /* best effort */ }
        }
    }

    internal static bool UntrustDefaultProfile(string friendlyName, IProcessRunner runner)
    {
        if (!TryResolveDefaultProfileDirectory(out var profileDir, out _))
            return false;

        // certutil against a live profile DB can hang indefinitely.
        if (IsFirefoxProcessRunning())
            return false;

        var certutil = UnixCertificateTrust.FindCertutil(runner);
        if (certutil is null) return false;

        try
        {
            var result = runner.Run(certutil, $"-d sql:\"{profileDir}\" -D -n \"{Escape(friendlyName)}\"");
            return result is { Succeeded: true };
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when a firefox process is running (best-effort).</summary>
    public static bool IsFirefoxProcessRunning()
    {
        // GetProcesses() enumerates every process on the machine and routinely stalls for seconds
        // under load — that collided with Clear+Install fire-and-forget prefs work. Name lookup
        // is enough for the prefs.js lock guard.
        foreach (var name in FirefoxProcessNames)
        {
            Process[]? found = null;
            try
            {
                found = Process.GetProcessesByName(name);
                if (found.Length > 0)
                    return true;
            }
            catch
            {
                // ignore
            }
            finally
            {
                if (found != null)
                {
                    foreach (var p in found)
                    {
                        try { p.Dispose(); } catch { /* ignore */ }
                    }
                }
            }
        }

        return false;
    }

    private static readonly string[] FirefoxProcessNames =
        OperatingSystem.IsLinux()
            ? [FirefoxProcessName, FirefoxProcessName + "-bin"]
            : [FirefoxProcessName];

    /// <summary>
    ///     Asks Firefox to quit gracefully (user already consented). Waits briefly for exit.
    ///     Does not force-kill; returns false if Firefox is still running after the wait.
    /// </summary>
    public static bool TryRequestFirefoxQuit(TimeSpan? waitForExit = null) =>
        TryRequestFirefoxQuit(waitForExit, new ProcessRunner());

    /// <summary>
    ///     Asks Firefox to quit gracefully (user already consented). Waits briefly for exit.
    ///     Does not force-kill; returns false if Firefox is still running after the wait.
    /// </summary>
    internal static bool TryRequestFirefoxQuit(TimeSpan? waitForExit, IProcessRunner runner)
    {
        var wait = waitForExit ?? TimeSpan.FromSeconds(8);

        if (!IsFirefoxProcessRunning())
            return true;

        if (OperatingSystem.IsWindows())
        {
            foreach (var process in EnumerateFirefoxProcesses())
            {
                try
                {
                    process.CloseMainWindow();
                }
                catch
                {
                    // ignore per-process failures; wait loop decides success
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            // Consent already given in UI — quit the app, not Keychain UI automation.
            // osascript may be blocked by TCC; fall back to SIGTERM (never SIGKILL).
            runner.Run("osascript", "-e 'tell application \"Firefox\" to quit'");
            if (IsFirefoxProcessRunning())
                TermFirefoxProcesses(runner);
        }
        else if (OperatingSystem.IsLinux())
        {
            TermFirefoxProcesses(runner);
        }

        var deadline = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsFirefoxProcessRunning())
                return true;
            Thread.Sleep(200);
        }

        return !IsFirefoxProcessRunning();
    }

    private static void TermFirefoxProcesses(IProcessRunner runner)
    {
        foreach (var process in EnumerateFirefoxProcesses())
        {
            try
            {
                runner.Run("kill", $"-TERM {process.Id}");
            }
            catch
            {
                // ignore per-process failures; wait loop decides success
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static IEnumerable<Process> EnumerateFirefoxProcesses()
    {
        foreach (var name in FirefoxProcessNames)
        {
            Process[] found;
            try
            {
                found = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var process in found)
                yield return process;
        }
    }

    /// <summary>Resolves the default Firefox profile directory from profiles.ini.</summary>
    public static bool TryResolveDefaultProfileDirectory(out string profileDirectory, out string? error)
    {
        profileDirectory = string.Empty;
        error = null;

        if (!TryGetProfilesIniPath(out var iniPath))
        {
            error = "Firefox profile not found (no profiles.ini)";
            return false;
        }

        try
        {
            var root = Path.GetDirectoryName(iniPath);
            if (string.IsNullOrEmpty(root))
            {
                error = "Firefox profiles.ini path is invalid";
                return false;
            }
            var text = File.ReadAllText(iniPath);
            var entry = ParseDefaultProfileEntry(text);
            if (entry is null || string.IsNullOrWhiteSpace(entry.Value.Path))
            {
                error = "Firefox profiles.ini has no default profile";
                return false;
            }

            var defaultPath = entry.Value.Path;
            var full = !entry.Value.IsRelative || Path.IsPathRooted(defaultPath)
                ? defaultPath
                : Path.GetFullPath(Path.Combine(root, defaultPath));

            if (!Directory.Exists(full))
            {
                error = "Firefox default profile directory does not exist: " + full;
                return false;
            }

            profileDirectory = full;
            return true;
        }
        catch (Exception ex)
        {
            error = "Failed to read Firefox profiles.ini: " + ex.Message;
            return false;
        }
    }

    /// <summary>Prefer Default=1 profile; else first Path= under a Profile section.</summary>
    internal static string? ParseDefaultProfilePath(string profilesIni) =>
        ParseDefaultProfileEntry(profilesIni)?.Path;

    internal static (string Path, bool IsRelative)? ParseDefaultProfileEntry(string profilesIni) // NOSONAR S3776 -- profiles.ini parse is a single section walk.
    {
        string? fallbackPath = null;
        var fallbackRelative = true;
        string? currentPath = null;
        var isRelative = true;
        var isDefault = false;

        using var reader = new StringReader(profilesIni);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (isDefault && !string.IsNullOrWhiteSpace(currentPath))
                    return (currentPath, isRelative);
                if (fallbackPath is null && !string.IsNullOrWhiteSpace(currentPath))
                {
                    fallbackPath = currentPath;
                    fallbackRelative = isRelative;
                }

                currentPath = null;
                isRelative = true;
                isDefault = false;
                continue;
            }

            if (line.StartsWith(ProfilePathPrefix, StringComparison.OrdinalIgnoreCase))
                currentPath = line[ProfilePathPrefix.Length..].Trim();
            else if (line.StartsWith(ProfileIsRelativePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = line[ProfileIsRelativePrefix.Length..].Trim();
                isRelative = value is not ("0" or "false");
            }
            else if (line.StartsWith("Default=1", StringComparison.OrdinalIgnoreCase))
                isDefault = true;
        }

        if (isDefault && !string.IsNullOrWhiteSpace(currentPath))
            return (currentPath, isRelative);
        if (fallbackPath is not null)
            return (fallbackPath, fallbackRelative);
        if (!string.IsNullOrWhiteSpace(currentPath))
            return (currentPath, isRelative);
        return null;
    }

    private static List<string> ListInstalledProfileDirectories()
    {
        var found = new List<string>();
        foreach (var root in GetFirefoxRoots())
        {
            var iniPath = Path.Combine(root, "profiles.ini");
            if (!File.Exists(iniPath))
                continue;
            string text;
            try
            {
                text = File.ReadAllText(iniPath);
            }
            catch
            {
                continue;
            }

            foreach (var entry in ParseProfileEntries(text))
            {
                var full = entry.IsRelative ? Path.GetFullPath(Path.Combine(root, entry.Path)) : entry.Path;
                if (Directory.Exists(full))
                    found.Add(full);
            }
        }

        return found.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Every Path= under a Profile section.</summary>
    internal static List<(string Path, bool IsRelative)> ParseProfileEntries(string profilesIni)
    {
        var found = new List<(string Path, bool IsRelative)>();
        string? currentPath = null;
        var isRelative = true;
        using var reader = new StringReader(profilesIni);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (!string.IsNullOrWhiteSpace(currentPath))
                    found.Add((currentPath, isRelative));
                currentPath = null;
                isRelative = true;
                continue;
            }

            if (line.StartsWith(ProfilePathPrefix, StringComparison.OrdinalIgnoreCase))
                currentPath = line[ProfilePathPrefix.Length..].Trim();
            else if (line.StartsWith(ProfileIsRelativePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = line[ProfileIsRelativePrefix.Length..].Trim();
                isRelative = value is not ("0" or "false");
            }
        }

        if (!string.IsNullOrWhiteSpace(currentPath))
            found.Add((currentPath, isRelative));
        return found;
    }

    private static bool TryGetProfilesIniPath(out string iniPath)
    {
        foreach (var root in GetFirefoxRoots())
        {
            var candidate = Path.Combine(root, "profiles.ini");
            if (File.Exists(candidate))
            {
                iniPath = candidate;
                return true;
            }
        }

        iniPath = string.Empty;
        return false;
    }

    /// <summary>Known Firefox profile roots (classic, Snap, Flatpak). First hit with profiles.ini wins.</summary>
    internal static string[] GetFirefoxRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return [Path.Combine(appData, "Mozilla", FirefoxDirName)];
        }

        if (OperatingSystem.IsMacOS())
        {
            return
            [
                Path.Combine(home, LibraryDirName, ApplicationSupportDirName, FirefoxDirName),
                Path.Combine(home, LibraryDirName, ApplicationSupportDirName, "FirefoxDeveloperEdition"),
                Path.Combine(home, LibraryDirName, ApplicationSupportDirName, "Firefox Nightly"),
            ];
        }

        if (OperatingSystem.IsLinux())
        {
            return
            [
                Path.Combine(home, MozillaDirName, FirefoxProcessName),
                // Ubuntu Snap default Firefox
                Path.Combine(home, "snap", FirefoxProcessName, "common", MozillaDirName, FirefoxProcessName),
                // Flatpak (org.mozilla.Firefox / org.mozilla.firefox)
                Path.Combine(home, ".var", "app", "org.mozilla.firefox", MozillaDirName, FirefoxProcessName),
                Path.Combine(home, ".var", "app", "org.mozilla.Firefox", MozillaDirName, FirefoxProcessName),
            ];
        }

        return [];
    }

    private static string Escape(string value) => value.Replace("\"", "\\\"");
}
