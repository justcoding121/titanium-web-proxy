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
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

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
}
