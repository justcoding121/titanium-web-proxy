using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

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
    }

    [TestCleanup]
    public void Cleanup()
    {
        LinuxUninstall.SystemCaDirectory = "/usr/local/share/ca-certificates";
        LinuxUninstall.RefreshSystemCaStore = RefreshCa;
        LinuxUninstall.IsRootForTests = null;
        LinuxUninstall.UntrustRootCertificatePem = null;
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
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
    public void Run_PurgeData_RemovesCapturedSessions()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
        // Recursive delete removes session-cache itself; its TitaniumInspector parent may remain empty.
        Assert.IsFalse(Directory.Exists(cache), "Purge must delete the sandboxed session cache.");
    }

    [TestMethod]
    public void Run_Sandboxed_SkipsTheSystemProxyAndFirefox()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

        var lines = new List<string>();

#pragma warning disable CA1416
        _ = LinuxUninstall.Run(new LinuxUninstallOptions { HomeOverride = _home }, lines.Add);
#pragma warning restore CA1416

        Assert.IsTrue(
            lines.Any(l => l.Contains("sandboxed home", StringComparison.OrdinalIgnoreCase)),
            "A test home must not clear the developer's real proxy: " + string.Join(" | ", lines));
    }

    [TestMethod]
    public void Run_System_AsRoot_RemovesMachineCaAndRefreshes()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux uninstall only.");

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
    public void LegacyNicknames_IncludeTheOldInspectorName()
    {
        // Older builds wrote this nickname; leaving it trusted keeps the CA usable after uninstall.
        CollectionAssert.Contains(
            LinuxUninstall.LegacyNicknames.ToList(),
            "Titanium Inspector Root Certificate");
    }
}
