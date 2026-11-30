using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;

namespace Titanium.Cli.Tests;

/// <summary>
/// Plus must live outside the CLI install directory: an AppImage mount is read-only and a
/// deb/rpm install belongs to the package manager.
/// </summary>
[TestClass]
public class PlusPathsTests
{
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-plus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        PlusPaths.HomeForTests = _root;
        PlusPaths.XdgDataHomeForTests = null;
        PlusPaths.IsRootForTests = false;
    }

    [TestCleanup]
    public void Cleanup()
    {
        PlusPaths.HomeForTests = null;
        PlusPaths.XdgDataHomeForTests = null;
        PlusPaths.IsRootForTests = null;
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public void UserDirectory_IsUnderXdgDataHome()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        var xdg = Path.Combine(_root, "xdg");
        PlusPaths.XdgDataHomeForTests = xdg;

        Assert.AreEqual(
            Path.Combine(xdg, "TitaniumCli", "plus"),
            PlusPaths.Directory());
    }

    [TestMethod]
    public void UserDirectory_FallsBackToDotLocalShare()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        PlusPaths.XdgDataHomeForTests = null;
        Assert.AreEqual(
            Path.Combine(_root, ".local", "share", "TitaniumCli", "plus"),
            PlusPaths.Directory());

        // A relative XDG_DATA_HOME is invalid and must be ignored.
        PlusPaths.XdgDataHomeForTests = "relative";
        Assert.AreEqual(
            Path.Combine(_root, ".local", "share", "TitaniumCli", "plus"),
            PlusPaths.Directory());
    }

    [TestMethod]
    public void RootDirectory_IsTheSharedSystemLocation()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        PlusPaths.IsRootForTests = true;
        Assert.AreEqual(PlusPaths.SystemDirectory, PlusPaths.Directory());
    }

    [TestMethod]
    public void Directory_IsOutsideTheCliInstallDirectory()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        var plugin = Path.GetFullPath(PlusPaths.Directory());
        var cli = Path.GetFullPath(AppContext.BaseDirectory);

        Assert.IsFalse(
            plugin.StartsWith(cli, StringComparison.Ordinal),
            $"Plus directory {plugin} must not be inside the CLI install directory {cli}.");
    }

    [TestMethod]
    public void SearchOrder_IsPluginDirectoryFirst_ThenLegacy()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        var dirs = PlusPaths.SearchDirectories().ToList();
        Assert.AreEqual(2, dirs.Count);
        Assert.AreEqual(PlusPaths.Directory(), dirs[0]);
        Assert.AreEqual(PlusPaths.LegacyDirectory(), dirs[1]);
    }

    [TestMethod]
    public void VersionMatches_TrueForTheRunningAssembly()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        // Any copy of a managed dll with the same product version stands in for Plus.
        var dll = typeof(PlusPaths).Assembly.Location;
        Assert.IsTrue(PlusPaths.VersionMatches(dll, out var plusVersion, out var cliVersion));
        Assert.IsFalse(string.IsNullOrEmpty(plusVersion));
        Assert.IsFalse(string.IsNullOrEmpty(cliVersion));
    }

    [TestMethod]
    public void VersionMatches_TreatsUnreadableMetadataAsUnknown()
    {
        var path = Path.Combine(_root, "not-an-assembly.dll");
        File.WriteAllText(path, "not a dll");

        // Unreadable metadata must not block install; the loader reports the real error.
        Assert.IsTrue(PlusPaths.VersionMatches(path, out var plusVersion, out _));
        Assert.IsNull(plusVersion);
    }
}
