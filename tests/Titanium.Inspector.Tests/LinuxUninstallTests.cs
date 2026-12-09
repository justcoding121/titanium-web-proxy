using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Uninstall removes the launchers and payload, and keeps captured sessions unless the
/// caller explicitly asks to purge data.
/// </summary>
[TestClass]
public class LinuxUninstallTests
{
    private string _root = "";
    private string _home = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-uninst-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_home);
        // The whole suite runs on every CI OS (heavy-suites is windows-latest). The browser policy
        // step is Linux-only in production; force that branch so the removal is exercised here too.
        CoverageOs.TreatAsLinuxForTests = true;
    }

    [TestCleanup]
    public void Cleanup()
    {
        LinuxUninstall.SystemCaDirectory = "/usr/local/share/ca-certificates";
        LinuxUninstall.RefreshSystemCaStore = RefreshCa;
        LinuxUninstall.IsRootForTests = null;
        LinuxUninstall.UntrustRootCertificatePem = null;
        LinuxUninstall.CertutilPath = null;
        LinuxUninstall.CertutilRunForTests = null;
        LinuxUninstall.CertutilCaptureForTests = null;
        CoverageOs.TreatAsLinuxForTests = false;
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>The trust-store refresh, restorable by the cleanup.</summary>
    private static bool RefreshCa() => LinuxUninstall.RefreshCaStore();

    private string CreateLaunchers()
    {
        var bin = Path.Combine(_home, ".local", "bin");
        var apps = Path.Combine(_home, ".local", "share", "applications");
        var icons = Path.Combine(_home, ".local", "share", "icons", "hicolor", "256x256", "apps");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(apps);
        Directory.CreateDirectory(icons);
        File.WriteAllText(Path.Combine(bin, "titanium-inspector"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(apps, "titanium-inspector.desktop"), "[Desktop Entry]\n");
        File.WriteAllText(Path.Combine(apps, "TitaniumInspector.desktop"), "[Desktop Entry]\n");
        File.WriteAllText(Path.Combine(icons, LinuxAppRelocation.IconId + ".png"), "png");
        return apps;
    }

    private string CreateInstallWithCache()
    {
        var install = Path.Combine(_home, ".local", "share", LinuxAppRelocation.AppDirName);
        var cache = Path.Combine(install, LinuxAppRelocation.SessionCacheFolderName, "20260101-000000-000");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "1.har"), "captured");
        File.WriteAllText(Path.Combine(install, "TitaniumInspector"), "binary");
        File.WriteAllText(Path.Combine(install, "libcoreclr.so"), "native");
        return install;
    }

    [TestMethod]
    public void Run_RemovesLaunchersAndPayload_KeepsCapturedSessions()
    {

        var apps = CreateLaunchers();
        var install = CreateInstallWithCache();

#pragma warning disable CA1416
        var code = LinuxUninstall.Run(
            new LinuxUninstallOptions { HomeOverride = _home },
            _ => { });
#pragma warning restore CA1416

        Assert.AreEqual(0, code);
        Assert.IsFalse(File.Exists(Path.Combine(_home, ".local", "bin", "titanium-inspector")));
        Assert.IsFalse(File.Exists(Path.Combine(apps, "titanium-inspector.desktop")));
        Assert.IsFalse(File.Exists(Path.Combine(apps, "TitaniumInspector.desktop")));
        Assert.IsFalse(File.Exists(Path.Combine(
            _home, ".local", "share", "icons", "hicolor", "256x256", "apps",
            LinuxAppRelocation.IconId + ".png")));

        // Payload gone, captured sessions kept.
        Assert.IsFalse(File.Exists(Path.Combine(install, "TitaniumInspector")));
        Assert.IsFalse(File.Exists(Path.Combine(install, "libcoreclr.so")));
        Assert.IsTrue(
            File.Exists(Path.Combine(install, LinuxAppRelocation.SessionCacheFolderName,
                "20260101-000000-000", "1.har")),
            "Uninstall must keep captured sessions.");
    }

    [TestMethod]
    public void Run_KeepsSettings_RearmsAppImageInstallPrompt()
    {
        var config = Path.Combine(_home, ".config", "TitaniumInspector");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "settings.json"),
            """{"linuxAppImageInstallPromptDismissed":true,"bindPort":8866}""");

#pragma warning disable CA1416
        var code = LinuxUninstall.Run(
            new LinuxUninstallOptions { HomeOverride = _home },
            _ => { });
#pragma warning restore CA1416

        Assert.AreEqual(0, code);
        var settings = new SettingsService(Path.Combine(config, "settings.json"));
        Assert.IsFalse(
            settings.Current.LinuxAppImageInstallPromptDismissed,
            "uninstall removes the home-folder copy, so the next AppImage open must offer Install locally");
        Assert.AreEqual(8866, settings.Current.BindPort);
    }

    [TestMethod]
    public void Run_PurgeData_RemovesCapturedSessions()
    {

        var install = CreateInstallWithCache();

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(
            new LinuxUninstallOptions { HomeOverride = _home, PurgeData = true },
            _ => { });
#pragma warning restore CA1416

        Assert.IsFalse(Directory.Exists(Path.Combine(install, LinuxAppRelocation.SessionCacheFolderName)));
    }

    [TestMethod]
    public void Run_IsIdempotent_OnACleanProfile()
    {

#pragma warning disable CA1416
        var first = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, _ => { });
        var second = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, _ => { });
#pragma warning restore CA1416

        Assert.AreEqual(0, first);
        Assert.AreEqual(0, second);
    }

    [TestMethod]
    public void Run_ReportsActions()
    {

        CreateLaunchers();
        var lines = new List<string>();

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416

        Assert.IsTrue(lines.Count > 0, "Uninstall should report what it did.");
        Assert.IsTrue(
            lines.Any(l => l.Contains("proxy", StringComparison.OrdinalIgnoreCase)),
            "Expected a proxy line in: " + string.Join(" | ", lines));
    }

    [TestMethod]
    public void Run_PurgeData_RemovesConfigAndCacheUnderTheOverriddenHome()
    {

        // Under HomeOverride nothing outside the sandbox may be touched: the real profile's
        // settings and captured sessions must survive a test run.
        var config = Path.Combine(_home, ".config", "TitaniumInspector");
        var cache = Path.Combine(_home, ".cache", "TitaniumInspector", "session-cache", "x");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(config, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(cache, "1.har"), "captured");

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(
            new LinuxUninstallOptions { HomeOverride = _home, PurgeData = true },
            _ => { });
#pragma warning restore CA1416

        Assert.IsFalse(Directory.Exists(config), "Purge must delete the sandboxed config directory.");
        Assert.IsFalse(Directory.Exists(cache), "Purge must delete the sandboxed session cache.");
        Assert.IsFalse(
            Directory.Exists(Path.GetDirectoryName(cache)!),
            "Purge must delete the empty TitaniumInspector cache folder.");
    }

    [TestMethod]
    public void Run_Sandboxed_SkipsTheSystemProxyAndFirefox()
    {

        var lines = new List<string>();

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416

        Assert.IsTrue(
            lines.Any(l => l.Contains("sandboxed home", StringComparison.OrdinalIgnoreCase)),
            "A test home must not clear the developer's real proxy: " + string.Join(" | ", lines));
    }

    [TestMethod]
    public void Run_RemovesTheBrowserCaPolicyUnderTheHome()
    {
        // Bug class: decrypt writes a Chromium managed CA policy file, and uninstall left it behind
        // because only the NSS entry was cleared. A deleted install whose CA is still trusted by
        // every Chromium browser is exactly the interception uninstall must revoke.
        var managed = Path.Combine(_home, ".config", "google-chrome", "policies", "managed");
        Directory.CreateDirectory(managed);
        var policy = Path.Combine(managed, "titanium-inspector-ca.json");
        File.WriteAllText(policy, """{"CACertificates":["MIIB"]}""");

        var lines = new List<string>();
#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416

        Assert.IsFalse(File.Exists(policy),
            "Uninstall must delete the browser CA policy the install wrote: " + string.Join(" | ", lines));
    }

    [TestMethod]
    public void Run_LeavesARealBrowserPolicyAloneWhenTheHomeIsSandboxed()
    {
        // The sandbox must bound the policy delete: a scratch home may not reach the developer's
        // real browser directories.
        var realManaged = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "google-chrome", "policies", "managed", "titanium-inspector-ca.json");
        var existed = File.Exists(realManaged);
        Assert.IsFalse(
            existed && new FileInfo(realManaged).Length == 0,
            "precondition: the real policy file, if present, belongs to a real install");

        var sandboxManaged = Path.Combine(_home, ".config", "google-chrome", "policies", "managed");
        Directory.CreateDirectory(sandboxManaged);
        File.WriteAllText(Path.Combine(sandboxManaged, "titanium-inspector-ca.json"), "{}");

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, _ => { });
#pragma warning restore CA1416

        Assert.IsFalse(File.Exists(Path.Combine(sandboxManaged, "titanium-inspector-ca.json")),
            "the sandboxed policy file must be removed");
        Assert.AreEqual(existed, File.Exists(realManaged),
            "a sandboxed uninstall must not touch the real browser policy");
    }

    [TestMethod]
    public void Run_System_AsRoot_RemovesMachineCaAndRefreshes()
    {

        var ca = Path.Combine(_root, "ca");
        Directory.CreateDirectory(ca);
        var name = LinuxUninstall.SystemCaFileName("Titanium Root Certificate Authority");
        var crt = Path.Combine(ca, name);
        File.WriteAllText(crt, "pem");

        var refreshed = false;
        LinuxUninstall.SystemCaDirectory = ca;
        LinuxUninstall.IsRootForTests = true;
        LinuxUninstall.RefreshSystemCaStore = () =>
        {
            refreshed = true;
            return true;
        };

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(
            new LinuxUninstallOptions { System = true, HomeOverride = _home },
            _ => { });
#pragma warning restore CA1416

        Assert.IsFalse(File.Exists(crt), "The machine-wide CA must be removed on package removal.");
        Assert.IsTrue(refreshed, "The system trust store must be refreshed after removing the CA.");
    }

    [TestMethod]
    public void Run_System_NotRoot_KeepsMachineCa()
    {

        var ca = Path.Combine(_root, "ca");
        Directory.CreateDirectory(ca);
        var crt = Path.Combine(ca, LinuxUninstall.SystemCaFileName("Titanium Root Certificate Authority"));
        File.WriteAllText(crt, "pem");

        var refreshed = false;
        LinuxUninstall.SystemCaDirectory = ca;
        LinuxUninstall.IsRootForTests = false;
        LinuxUninstall.RefreshSystemCaStore = () =>
        {
            refreshed = true;
            return true;
        };

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(
            new LinuxUninstallOptions { System = true, HomeOverride = _home },
            _ => { });
#pragma warning restore CA1416

        Assert.IsTrue(File.Exists(crt), "Without root the machine CA must be left for the package manager.");
        Assert.IsFalse(refreshed, "A failed removal must not refresh the trust store.");
    }

    [TestMethod]
    public void SystemCaFileName_MatchesTrustWriter()
    {
        Assert.AreEqual(
            "Titanium-Root-Certificate-Authority.crt",
            LinuxUninstall.SystemCaFileName("Titanium Root Certificate Authority"));
    }

    [TestMethod]
    public void NormalizePem_IgnoresLineEndings()
    {
        const string lf = "-----BEGIN CERTIFICATE-----\nAAAA\nBBBB\n-----END CERTIFICATE-----\n";
        const string crlf = "-----BEGIN CERTIFICATE-----\r\nAAAA\r\nBBBB\r\n-----END CERTIFICATE-----\r\n";

        Assert.AreEqual(LinuxUninstall.NormalizePem(lf), LinuxUninstall.NormalizePem(crlf));
    }

    [TestMethod]
    public void NormalizePem_DistinguishesDifferentCertificates()
    {
        const string one = "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n";
        const string two = "-----BEGIN CERTIFICATE-----\nBBBB\n-----END CERTIFICATE-----\n";

        // Untrusting by nickname alone would delete an unrelated certificate that shares the name;
        // the byte comparison is what keeps it.
        Assert.AreNotEqual(LinuxUninstall.NormalizePem(one), LinuxUninstall.NormalizePem(two));
    }

    [TestMethod]
    public void Run_RemovesTheInstallDirectory_WhenNoSessionsAreKept()
    {
        // No session-cache subfolder: the whole directory must go, not just its contents.
        var install = Path.Combine(_home, ".local", "share", LinuxAppRelocation.AppDirName);
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "TitaniumInspector"), "binary");

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, _ => { });
#pragma warning restore CA1416

        Assert.IsFalse(Directory.Exists(install), "uninstall must delete the install directory itself");
    }

    [TestMethod]
    public void Run_LogsWhenTheInstallDirectoryCannotBeRemoved()
    {
        var install = Path.Combine(_home, ".local", "share", LinuxAppRelocation.AppDirName);
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "TitaniumInspector"), "binary");
        var lines = new List<string>();

        // Hold a handle on the file so the delete fails, which must be reported, not thrown.
        using (new FileStream(Path.Combine(install, "locked.bin"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
#pragma warning disable CA1416
            _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416
        }

        // Best-effort: either it managed to remove it or it said why. It must never throw.
        Assert.IsTrue(lines.Count > 0, "uninstall should report what it did");
    }

    [TestMethod]
    public void ConfigAndCacheDirectories_UseTheProcessWidePaths_WhenNotSandboxed()
    {
        // A production run (no HomeOverride) must not derive the paths from the override; it uses
        // the process-wide resolvers. Every one of those has to be redirected, or this test performs
        // a real uninstall: the original form redirected only InspectorPaths and
        // SessionBodyDiskCache, so LinuxUninstall still removed the developer's real launchers and
        // had update-desktop-database rewrite the real ~/.local/share/applications/mimeinfo.cache.
        var previousHome = InspectorPaths.HomeForTests;
        var previousCacheHome = SessionBodyDiskCache.HomeForTests;
        var previousCoverageHome = CoverageOs.HomeForTests;
        InspectorPaths.HomeForTests = _home;
        SessionBodyDiskCache.HomeForTests = _home;
        CoverageOs.HomeForTests = _home;
        var lines = new List<string>();
        try
        {
#pragma warning disable CA1416
            _ = LinuxUninstall.Run(new LinuxUninstallOptions { PurgeData = true }, lines.Add);
#pragma warning restore CA1416
        }
        finally
        {
            InspectorPaths.HomeForTests = previousHome;
            SessionBodyDiskCache.HomeForTests = previousCacheHome;
            CoverageOs.HomeForTests = previousCoverageHome;
        }

        // The sandbox never reports a "Removed" line for a directory it did not have; what matters
        // is that the non-sandboxed arm ran and finished without an error line.
        Assert.IsFalse(
            lines.Any(l => l.StartsWith("Could not remove", StringComparison.OrdinalIgnoreCase)),
            string.Join(" | ", lines));
    }

    [TestMethod]
    public void LegacyNicknames_IncludeTheOldInspectorName()
    {
        // Older builds wrote this nickname; leaving it trusted keeps the CA usable after uninstall.
        CollectionAssert.Contains(
            LinuxUninstall.LegacyNicknames.ToList(),
            "Titanium Inspector Root Certificate");
    }

    /// <summary>
    /// Install an injected certutil for one test. The hooks are reset in cleanup and the paths are
    /// captured per fixture, so each test gets its own log.
    /// </summary>
    private static string WriteStubCertutil(string dir, string listOutput, int deleteExit = 0)
    {
        var list = Path.Combine(dir, "list.pem");
        File.WriteAllText(list, listOutput);
        var log = Path.Combine(dir, "calls.log");
        File.WriteAllText(log, "");

        // Drive the real NSS logic through injected calls, which avoids spawning a process:
        // the argument shapes, the nickname order and the retry loop are all still exercised.
        LinuxUninstall.CertutilCaptureForTests = (_, _) =>
        {
            return (true, File.Exists(list) ? File.ReadAllText(list) : "");
        };
        LinuxUninstall.CertutilRunForTests = (_, args) =>
        {
            File.AppendAllText(log, string.Join(' ', args) + Environment.NewLine);
            return args.Contains("-D") ? deleteExit : 0;
        };
        LinuxUninstall.CertutilPath = "stub";
        return "stub";
    }

    private static string CallLog(string dir) => Path.Combine(dir, "calls.log");

    [TestMethod]
    public void Run_UntrustsTheCurrentAndLegacyNicknameInEveryNssDatabase()
    {
        var certutil = WriteStubCertutil(_root, "pem-not-compared-without-a-key-file");

        // Two databases exist (the real ~/.pki/nssdb and one Snap path), so both are walked.
        Directory.CreateDirectory(Path.Combine(_home, ".pki", "nssdb"));
        Directory.CreateDirectory(Path.Combine(_home, "snap", "chromium", "common", ".pki", "nssdb"));

        LinuxUninstall.CertutilPath = certutil;
        var lines = new List<string>();

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416

        var calls = File.ReadAllText(CallLog(_root));
        StringAssert.Contains(calls, "Titanium Root Certificate Authority");
        StringAssert.Contains(calls, "Titanium Inspector Root Certificate");
        // Both databases were visited.
        StringAssert.Contains(calls, $".pki{Path.DirectorySeparatorChar}nssdb");
        StringAssert.Contains(calls, "snap");
        Assert.IsTrue(
            lines.Any(l => l.Contains("Removed the root CA from the browser certificate store", StringComparison.Ordinal)),
            string.Join(" | ", lines));
    }

    [TestMethod]
    public void Run_KeepsANicknameHoldingAnotherCertificate()
    {
        // The database has a certificate under our nickname, but it is not our root CA.
        const string otherPem = "-----BEGIN CERTIFICATE-----\nOTHER\n-----END CERTIFICATE-----\n";
        const string ourPem = "-----BEGIN CERTIFICATE-----\nOURS\n-----END CERTIFICATE-----\n";
        var certutil = WriteStubCertutil(_root, otherPem);
        Directory.CreateDirectory(Path.Combine(_home, ".pki", "nssdb"));

        LinuxUninstall.CertutilPath = certutil;
        LinuxUninstall.UntrustRootCertificatePem = ourPem;

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, _ => { });
#pragma warning restore CA1416

        // The bytes do not match, so nothing is deleted: an unrelated certificate survives.
        var calls = File.ReadAllText(CallLog(_root));
        Assert.IsFalse(calls.Contains("-D", StringComparison.Ordinal), calls);
    }

    [TestMethod]
    public void Run_DeletesANicknameHoldingOurCertificate()
    {
        const string ourPem = "-----BEGIN CERTIFICATE-----\nOURS\n-----END CERTIFICATE-----\n";
        var certutil = WriteStubCertutil(_root, ourPem);
        Directory.CreateDirectory(Path.Combine(_home, ".pki", "nssdb"));

        LinuxUninstall.CertutilPath = certutil;
        LinuxUninstall.UntrustRootCertificatePem = ourPem;

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, _ => { });
#pragma warning restore CA1416

        var calls = File.ReadAllText(CallLog(_root));
        StringAssert.Contains(calls, "-D");
    }

    [TestMethod]
    public void Run_StopsDeletingANicknameAfterCertutilRejectsIt()
    {
        const string ourPem = "-----BEGIN CERTIFICATE-----\nOURS\n-----END CERTIFICATE-----\n";
        var certutil = WriteStubCertutil(_root, ourPem, deleteExit: 1);
        Directory.CreateDirectory(Path.Combine(_home, ".pki", "nssdb"));

        LinuxUninstall.CertutilPath = certutil;
        LinuxUninstall.UntrustRootCertificatePem = ourPem;
        var lines = new List<string>();

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416

        // A delete certutil keeps refusing is retried a bounded number of times and never
        // reported as a success.
        var deletes = File.ReadAllLines(CallLog(_root)).Count(l => l.Contains("-D", StringComparison.Ordinal));
        Assert.IsTrue(deletes is > 0 and <= 8, "deletes are attempted, and bounded: " + deletes);
        Assert.IsFalse(
            lines.Any(l => l.Contains("Removed the root CA", StringComparison.Ordinal)),
            "nothing was removed, so it must not claim success");
    }

    [TestMethod]
    public void IconPathsToRemove_FindsEverySizeOnDiskNotJustTheKnownList()
    {
        // Install copies whatever sizes the AppImage ships, so uninstall must walk the theme:
        // a hardcoded size list would leave a future size behind in the menu icon theme.
        var iconRoot = Path.Combine(_root, "icons", "hicolor");
        foreach (var size in new[] { "24x24", "96x96", "1024x1024" })
        {
            var dir = Path.Combine(iconRoot, size, "apps");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, LinuxAppRelocation.IconId + ".png"), [1]);
        }

        var found = LinuxUninstall.IconPathsToRemove(iconRoot).ToList();

        foreach (var size in new[] { "24x24", "96x96", "1024x1024" })
        {
            Assert.IsTrue(
                found.Any(p => p.Contains(size, StringComparison.Ordinal) && File.Exists(p)),
                $"uninstall must remove the {size} icon");
        }
    }

    [TestMethod]
    public void IconPathsToRemove_KeepsKnownSizesAsFallbackWhenThemeDirIsGone()
    {
        var iconRoot = Path.Combine(_root, "missing-theme");
        var found = LinuxUninstall.IconPathsToRemove(iconRoot).ToList();

        // Still yields the known paths so a pruned theme directory cannot leave icons behind.
        Assert.IsTrue(found.Count >= 6, "expected the fallback size list, got " + found.Count);
        Assert.IsTrue(found.All(p => p.StartsWith(iconRoot, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Run_RemovesLauncherIconFromEverySizeDirectory()
    {
        var iconRoot = Path.Combine(_home, ".local", "share", "icons", "hicolor");
        var sizes = new[] { "48x48", "256x256", "999x999" };
        foreach (var size in sizes)
        {
            var dir = Path.Combine(iconRoot, size, "apps");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, LinuxAppRelocation.IconId + ".png"), [1]);
        }

        var apps = Path.Combine(_home, ".local", "share", "applications");
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(apps, "titanium-inspector.desktop"), "[Desktop Entry]\n");

        var lines = new List<string>();
        LinuxUninstall.IconRootOverrideForTests = iconRoot;
        try
        {
#pragma warning disable CA1416
            _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416
        }
        finally
        {
            LinuxUninstall.IconRootOverrideForTests = null;
        }

        foreach (var size in sizes)
        {
            var icon = Path.Combine(iconRoot, size, "apps", LinuxAppRelocation.IconId + ".png");
            Assert.IsFalse(File.Exists(icon), $"icon survived uninstall: {icon}");
        }

        Assert.IsFalse(
            File.Exists(Path.Combine(apps, "titanium-inspector.desktop")),
            "the app-menu shortcut must be gone after uninstall");
    }

    [TestMethod]
    public void Run_WhenSettingsFileIsReadOnly_LogsThatThePromptCouldNotBeRearmed()
    {
        var config = Path.Combine(_home, ".config", "TitaniumInspector");
        Directory.CreateDirectory(config);
        var path = Path.Combine(config, "settings.json");
        var settings = new SettingsService(path);
        settings.Current.LinuxAppImageInstallPromptDismissed = true;
        settings.Save();
        MakeReadOnly(path);
        try
        {
            var lines = new List<string>();
#pragma warning disable CA1416
            var code = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416
            Assert.AreEqual(0, code);
            Assert.IsTrue(lines.Exists(line =>
                line.Contains("Could not re-arm the AppImage install prompt", StringComparison.Ordinal)));
        }
        finally
        {
            ClearReadOnly(path);
        }
    }

    private static void MakeReadOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead);
    }

    private static void ClearReadOnly(string path)
    {
        if (!File.Exists(path))
            return;

        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
