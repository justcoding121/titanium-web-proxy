using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Help -&gt; Uninstall has to behave the same way on every platform. Linux removes the payload
/// itself (covered by LinuxUninstallTests); Windows and macOS own their files through an MSI or an
/// app bundle, so the desktop path clears trust and the proxy and hands the files to the platform.
/// </summary>
[TestClass]
public class DesktopUninstallTests
{
    private string _root = "";
    private string _home = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-desktop-uninst-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_home);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public void Sandboxed_DoesNotTouchTheRealProxyOrCertificateStores()
    {
        // The single most important property: a test run must never clear a developer's proxy or
        // remove their real root CA, so a HomeOverride run skips both.
        var lines = new List<string>();

        var code = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, lines.Add);

        StringAssert.Contains(string.Join(" | ", lines), "sandboxed home");
        Assert.IsFalse(
            lines.Any(l => l.Contains("Cleared the system proxy", StringComparison.Ordinal)),
            "a sandboxed run must not clear the real proxy");
        Assert.IsTrue(code is 0 or 1, "a sandboxed run reports whether anything was removed");
    }

    [TestMethod]
    public void PurgeData_RemovesSandboxedConfigAndCache()
    {
        var config = Path.Combine(_home, ".config", "TitaniumInspector");
        var cache = Path.Combine(_home, ".cache", "TitaniumInspector", "session-cache", "x");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(config, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(cache, "1.har"), "captured");

        _ = DesktopUninstall.Run(
            new DesktopUninstallOptions { HomeOverride = _home, PurgeData = true },
            _ => { });

        Assert.IsFalse(Directory.Exists(config), "purge must delete the sandboxed config directory");
        Assert.IsFalse(Directory.Exists(cache), "purge must delete the sandboxed session cache");
    }

    [TestMethod]
    public void WithoutPurgeData_SettingsAndSessionsSurvive()
    {
        var config = Path.Combine(_home, ".config", "TitaniumInspector");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "settings.json"), "{}");
        var lines = new List<string>();

        _ = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, lines.Add);

        Assert.IsTrue(File.Exists(Path.Combine(config, "settings.json")), "uninstall keeps settings by default");
        StringAssert.Contains(string.Join(" | ", lines), "--purge-data");
    }

    [TestMethod]
    public void UserDataDirectories_Sandboxed_AreUnderTheOverride()
    {
        var dirs = DesktopUninstall.UserDataDirectories(
            new DesktopUninstallOptions { HomeOverride = _home }).ToList();

        Assert.AreEqual(2, dirs.Count);
        Assert.IsTrue(dirs.All(d => d.StartsWith(_home, StringComparison.Ordinal)),
            "every sandboxed path must stay under the override: " + string.Join(", ", dirs));
    }

    [TestMethod]
    public void Windows_ExplainsThatTheMsiOwnsTheFiles()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Windows uninstall path only.");

        var lines = new List<string>();
        _ = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, lines.Add);
        var text = string.Join(" | ", lines);

        // Windows cannot delete its own MSI files from inside the app, so the user is told where
        // to finish; pointing at the right place is the contract this test pins down.
        Assert.IsTrue(
            text.Contains("Settings > Apps", StringComparison.Ordinal)
            || text.Contains("winget uninstall", StringComparison.Ordinal),
            text);
    }

    [TestMethod]
    public void Mac_DoesNotClaimSuccessWhenNothingWasRemoved()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Inconclusive("macOS uninstall path only.");

        // A sandboxed run removes nothing and cannot trash the running bundle from a temp path, so
        // it must report a non-zero code rather than telling the user the app is gone.
        var code = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, _ => { });
        Assert.AreEqual(1, code);
    }
}
