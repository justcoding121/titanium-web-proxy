using System.Runtime.Versioning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;

namespace Titanium.Cli.Tests;

/// <summary>
/// Plus must live outside the CLI install directory: a deb/rpm install belongs to the package manager.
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
        // The plugin directory is a Linux concept; force the path so this suite covers the
        // resolver on the Windows coverage host too.
        PlusPaths.IsLinuxForTests = true;
    }

    [TestCleanup]
    public void Cleanup()
    {
        PlusPaths.HomeForTests = null;
        PlusPaths.XdgDataHomeForTests = null;
        PlusPaths.IsRootForTests = null;
        PlusPaths.IsLinuxForTests = null;
        PlusLoader.ResetDirectoryTrustForTests();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Real Unix modes are needed, so the callers below are Linux only.</summary>
    private static void RequireLinuxModes()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Needs real Unix file modes.");
    }

    private static void MakeSafePluginDirectory(string plugin)
    {
        Directory.CreateDirectory(plugin);
#pragma warning disable CA1416 // Every caller is Linux only (RequireLinuxModes).
        File.SetUnixFileMode(
            plugin,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
#pragma warning restore CA1416
    }

    private static void MakePrivateFile(string path)
    {
#pragma warning disable CA1416 // Every caller is Linux only (RequireLinuxModes).
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#pragma warning restore CA1416
    }

    [TestMethod]
    public void UserDirectory_IsUnderXdgDataHome()
    {
        var xdg = Path.Combine(_root, "xdg");
        PlusPaths.XdgDataHomeForTests = xdg;

        Assert.AreEqual(
            Path.Combine(xdg, "TitaniumCli", "plus"),
            PlusPaths.Directory());
    }

    [TestMethod]
    public void UserDirectory_FallsBackToDotLocalShare()
    {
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
        PlusPaths.IsRootForTests = true;
        Assert.AreEqual(PlusPaths.SystemDirectory, PlusPaths.Directory());
    }

    [TestMethod]
    public void Directory_IsOutsideTheCliInstallDirectory()
    {
        var plugin = Path.GetFullPath(PlusPaths.Directory());
        var cli = Path.GetFullPath(AppContext.BaseDirectory);

        Assert.IsFalse(
            plugin.StartsWith(cli, StringComparison.Ordinal),
            $"Plus directory {plugin} must not be inside the CLI install directory {cli}.");
    }

    [TestMethod]
    public void SearchOrder_IsPluginDirectoryFirst_ThenLegacy()
    {
        var dirs = PlusPaths.SearchDirectories().ToList();
        Assert.AreEqual(2, dirs.Count);
        Assert.AreEqual(PlusPaths.Directory(), dirs[0]);
        Assert.AreEqual(PlusPaths.LegacyDirectory(), dirs[1]);
    }

    [TestMethod]
    public void VersionMatches_TrueForTheRunningAssembly()
    {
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

    [TestMethod]
    public void IsIncomplete_FalseForACompleteBundle()
    {
        var plugin = PlusPaths.Directory();
        Directory.CreateDirectory(plugin);
        File.WriteAllText(Path.Combine(plugin, "Titanium.Plus.dll"), "placeholder");
        File.WriteAllLines(
            Path.Combine(plugin, "Titanium.Plus.files"),
            ["Titanium.Plus.dll", "Titanium.Plus.files"]);

        Assert.IsFalse(PlusLoader.IsIncomplete(plugin));
    }

    [TestMethod]
    public void IsIncomplete_TrueWhenTheListNamesAMissingAssembly()
    {
        var plugin = PlusPaths.Directory();
        Directory.CreateDirectory(plugin);
        File.WriteAllText(Path.Combine(plugin, "Titanium.Plus.dll"), "placeholder");
        File.WriteAllLines(
            Path.Combine(plugin, "Titanium.Plus.files"),
            ["Titanium.Plus.dll", "Missing.Dependency.dll", "Titanium.Plus.files"]);

        // A half-finished update: the list was written but a file was not.
        Assert.IsTrue(PlusLoader.IsIncomplete(plugin));
    }

    [TestMethod]
    public void IsIncomplete_FalseWithoutAFileList()
    {
        var plugin = PlusPaths.Directory();
        Directory.CreateDirectory(plugin);
        File.WriteAllText(Path.Combine(plugin, "Titanium.Plus.dll"), "placeholder");

        // The legacy single-asset install has no list; it is complete by definition.
        Assert.IsFalse(PlusLoader.IsIncomplete(plugin));
    }

    [TestMethod]
    public void VersionMatches_FalseForADifferentAssembly()
    {
        // A different product version must be reported as a mismatch, not silently loaded.
        Assert.IsFalse(PlusPaths.VersionMatches(
            typeof(object).Assembly.Location, out _, out _));
    }

    /// <summary>
    /// The incomplete-bundle and mismatch branches do not need real Unix modes; only the
    /// world-writable guard does. These two therefore run on every host.
    /// </summary>
    [TestMethod]
    public void TryLoad_SkipsAnIncompletePluginFolder()
    {
        // A bundle whose file list names an assembly that is not there is a half-finished update.
        var plugin = PlusPaths.Directory();
        Directory.CreateDirectory(plugin);
        File.WriteAllText(Path.Combine(plugin, "Titanium.Plus.dll"), "placeholder");
        File.WriteAllLines(
            Path.Combine(plugin, "Titanium.Plus.files"),
            ["Titanium.Plus.dll", "Missing.Dependency.dll", "Titanium.Plus.files"]);

        var module = PlusLoader.TryLoad(out var warning);

        Assert.IsNull(module);
        Assert.IsNotNull(warning);
        if (OperatingSystem.IsLinux() && PlusLoader.IsWritableByOtherUsers(plugin))
        {
            // The runner's umask made the folder unsafe, so the safety guard legitimately answers
            // first. That is the documented precedence; prove it rather than the other message.
            StringAssert.Contains(warning, "writable by other users");
            return;
        }

        StringAssert.Contains(warning, plugin);
        StringAssert.Contains(warning, "incomplete");
    }

    [TestMethod]
    public void TryLoad_SkipsAMismatchedPluginFolder()
    {
        // A different product version must be reported, not silently abandoned with no reason.
        var plugin = PlusPaths.Directory();
        Directory.CreateDirectory(plugin);
        File.Copy(typeof(object).Assembly.Location, Path.Combine(plugin, "Titanium.Plus.dll"), overwrite: true);

        var module = PlusLoader.TryLoad(out var warning);

        Assert.IsNull(module);
        Assert.IsNotNull(warning);
        if (OperatingSystem.IsLinux() && PlusLoader.IsWritableByOtherUsers(plugin))
        {
            StringAssert.Contains(warning, "writable by other users");
            return;
        }

        // Any version mismatch must be reported with a reason and a next step, not dropped.
        Assert.IsTrue(
            warning.Contains("older than CLI", StringComparison.Ordinal)
            || warning.Contains("newer than CLI", StringComparison.Ordinal)
            || warning.Contains("does not match CLI", StringComparison.Ordinal),
            "a mismatch must say which side is behind: " + warning);
    }

    [TestMethod]
    public void TryLoad_RefusesAWorldWritablePluginDirectory()
    {
        RequireLinuxModes();

        var plugin = PlusPaths.Directory();
        Directory.CreateDirectory(plugin);
        var dll = Path.Combine(plugin, "Titanium.Plus.dll");
        File.Copy(typeof(PlusPaths).Assembly.Location, dll, overwrite: true);
        MakePrivateFile(dll);
#pragma warning disable CA1416 // RequireLinuxModes returned above.
        File.SetUnixFileMode(
            plugin,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
#pragma warning restore CA1416

        try
        {
            Assert.IsTrue(PlusLoader.IsWritableByOtherUsers(plugin));
            var module = PlusLoader.TryLoad(out var warning);
            Assert.IsNull(module);
            Assert.IsNotNull(warning);
            StringAssert.Contains(warning, "writable by other users");
        }
        finally
        {
#pragma warning disable CA1416
            File.SetUnixFileMode(
                plugin,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
        }
    }

    [TestMethod]
    public void DescribeVersionMismatch_SaysWhichSideIsBehind()
    {
        Assert.IsTrue(
            PlusLoader.DescribeVersionMismatch("8.0.10.0", "8.0.11.0").Contains(
                "older", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(
            PlusLoader.DescribeVersionMismatch("8.0.12.0", "8.0.11.0").Contains(
                "newer", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void DescribeVersionMismatch_AsRootSuggestsSudo()
    {
        // A system-service Plus lives in a root-owned folder, so the fix needs sudo there.
        PlusPaths.IsRootForTests = true;
        var text = PlusLoader.DescribeVersionMismatch("8.0.10.0", "8.0.11.0");
        StringAssert.Contains(text, "sudo titanium update --plus");
    }

    [TestMethod]
    public void IsWritableByOtherUsers_TrueForAWorldWritableDllEvenInASafeFolder()
    {
        RequireLinuxModes();

        var plugin = PlusPaths.Directory();
        MakeSafePluginDirectory(plugin);
        var dll = Path.Combine(plugin, "Titanium.Plus.dll");
        File.WriteAllText(dll, "placeholder");
#pragma warning disable CA1416 // RequireLinuxModes returned above.
        File.SetUnixFileMode(
            dll,
            UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
#pragma warning restore CA1416

        // The folder is 0755; only the DLL is unsafe, and that is enough to refuse it.
        Assert.IsTrue(PlusLoader.IsWritableByOtherUsers(plugin));
    }

    [TestMethod]
    public void IsWritableByOtherUsers_TrueWhenAnotherDllIsGroupWritable()
    {
        RequireLinuxModes();

        var plugin = PlusPaths.Directory();
        MakeSafePluginDirectory(plugin);
        var plus = Path.Combine(plugin, "Titanium.Plus.dll");
        var other = Path.Combine(plugin, "Neighbor.dll");
        File.WriteAllText(plus, "plus");
        File.WriteAllText(other, "other");
        MakePrivateFile(plus);
#pragma warning disable CA1416 // RequireLinuxModes returned above.
        File.SetUnixFileMode(
            other,
            UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
#pragma warning restore CA1416

        Assert.IsTrue(PlusLoader.IsWritableByOtherUsers(plugin));
    }
}
