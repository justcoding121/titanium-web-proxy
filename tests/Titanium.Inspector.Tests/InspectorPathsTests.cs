using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Inspector's config paths must be absolute and inside the user profile.
/// </summary>
/// <remarks>
/// On Linux, <c>GetFolderPath(SpecialFolder.ApplicationData)</c> returns an empty string until
/// <c>~/.config</c> exists. Combining that with a name produced a <b>relative</b> path, so a
/// fresh account wrote settings, logs and the root key into the process working directory.
/// </remarks>
[TestClass]
public class InspectorPathsTests
{
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        InspectorPaths.HomeForTests = _root;
        // Empty means "not set": the resolver then falls back to the home directory. Leaving it
        // null would read the real XDG_CONFIG_HOME, which a CI runner may set.
        InspectorPaths.XdgConfigHomeForTests = "";
    }

    [TestCleanup]
    public void Cleanup()
    {
        InspectorPaths.HomeForTests = null;
        InspectorPaths.XdgConfigHomeForTests = null;
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public void ConfigDirectory_IsAlwaysAbsolute()
    {
        var dir = InspectorPaths.ConfigDirectory();

        Assert.IsTrue(Path.IsPathRooted(dir), $"Config directory must be absolute, got '{dir}'.");
    }

    [TestMethod]
    public void ConfigDirectory_WorksBeforeDotConfigExists()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux XDG path only.");

        // The fresh-account case: no ~/.config yet. This is the regression.
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, ".config")));

        var dir = InspectorPaths.ConfigDirectory();

        Assert.AreEqual(Path.Combine(_root, ".config", "TitaniumInspector"), dir);
        Assert.IsTrue(Path.IsPathRooted(dir));
    }

    [TestMethod]
    public void ConfigDirectory_UsesXdgConfigHome()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux XDG path only.");

        var xdg = Path.Combine(_root, "xdg-config");
        InspectorPaths.XdgConfigHomeForTests = xdg;

        Assert.AreEqual(Path.Combine(xdg, "TitaniumInspector"), InspectorPaths.ConfigDirectory());
    }

    [TestMethod]
    public void ConfigDirectory_IgnoresRelativeXdgConfigHome()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux XDG path only.");

        InspectorPaths.XdgConfigHomeForTests = "relative/config";

        Assert.AreEqual(
            Path.Combine(_root, ".config", "TitaniumInspector"),
            InspectorPaths.ConfigDirectory());
    }

    [TestMethod]
    public void DerivedPaths_AreAbsoluteAndNamedAsExpected()
    {
        var settings = InspectorPaths.SettingsPath();
        var pfx = InspectorPaths.RootCertificatePath();

        Assert.IsTrue(Path.IsPathRooted(settings));
        Assert.IsTrue(Path.IsPathRooted(pfx));
        Assert.AreEqual("settings.json", Path.GetFileName(settings));
        Assert.AreEqual("rootCert.pfx", Path.GetFileName(pfx));
        Assert.AreEqual(InspectorPaths.ConfigDirectory(), Path.GetDirectoryName(settings));
        Assert.AreEqual(InspectorPaths.ConfigDirectory(), Path.GetDirectoryName(pfx));
    }

    [TestMethod]
    public void EnsureConfigDirectory_CreatesIt()
    {
        var dir = InspectorPaths.EnsureConfigDirectory();

        Assert.IsTrue(Directory.Exists(dir));
        Assert.AreEqual(dir, InspectorPaths.ConfigDirectory());
    }

    [TestMethod]
    public void LogFolder_IsInsideTheConfigDirectory()
    {
        var logs = InspectorLogFiles.DefaultFolder();

        Assert.IsTrue(Path.IsPathRooted(logs));
        Assert.AreEqual("logs", Path.GetFileName(logs));
        Assert.AreEqual(
            Path.GetFullPath(InspectorPaths.ConfigDirectory()),
            Path.GetFullPath(Path.GetDirectoryName(logs)!));
    }
}
