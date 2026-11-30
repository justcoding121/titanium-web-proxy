using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Linux keeps captured sessions outside the install directory so installing, updating or
/// removing the app never deletes them.
/// </summary>
[TestClass]
public class SessionCacheLocationTests
{
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        SessionBodyDiskCache.HomeForTests = _root;
        SessionBodyDiskCache.XdgCacheHomeForTests = null;
    }

    [TestCleanup]
    public void Cleanup()
    {
        SessionBodyDiskCache.HomeForTests = null;
        SessionBodyDiskCache.XdgCacheHomeForTests = null;
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public void LinuxCache_UsesXdgCacheHome_WhenSet()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var xdg = Path.Combine(_root, "xdg-cache");
        SessionBodyDiskCache.XdgCacheHomeForTests = xdg;

        Assert.AreEqual(
            Path.Combine(xdg, "TitaniumInspector", "session-cache"),
            SessionBodyDiskCache.GetDefaultDirectory());
    }

    [TestMethod]
    public void LinuxCache_FallsBackToDotCache_WhenXdgMissingOrRelative()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var expected = Path.Combine(_root, ".cache", "TitaniumInspector", "session-cache");

        SessionBodyDiskCache.XdgCacheHomeForTests = null;
        Assert.AreEqual(expected, SessionBodyDiskCache.GetDefaultDirectory());

        // A relative XDG_CACHE_HOME is invalid per the XDG spec and must be ignored.
        SessionBodyDiskCache.XdgCacheHomeForTests = "relative/path";
        Assert.AreEqual(expected, SessionBodyDiskCache.GetDefaultDirectory());
    }

    [TestMethod]
    public void LinuxCache_IsNotInsideTheInstallDirectory()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var cache = Path.GetFullPath(SessionBodyDiskCache.GetDefaultDirectory());
#pragma warning disable CA1416
        var install = Path.GetFullPath(LinuxAppRelocation.DefaultInstallDir());
#pragma warning restore CA1416

        // The whole point: replacing the install directory must not take the cache with it.
        Assert.IsFalse(
            cache.StartsWith(install + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            $"Cache {cache} must not live under install dir {install}.");
    }

    [TestMethod]
    public void Migration_MovesLegacyFolderContent()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var legacy = Path.Combine(_root, "legacy");
        var target = Path.Combine(_root, "new", "session-cache");
        var runDir = Path.Combine(legacy, "20260101-000000-000");
        Directory.CreateDirectory(runDir);
        File.WriteAllText(Path.Combine(runDir, "1.har"), "captured");

        Assert.IsTrue(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(legacy, target));

        Assert.IsTrue(File.Exists(Path.Combine(target, "20260101-000000-000", "1.har")));
        Assert.IsFalse(Directory.Exists(legacy), "Legacy folder should be gone after the move.");
    }

    [TestMethod]
    public void Migration_IsNoOp_WhenDestinationExists()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var legacy = Path.Combine(_root, "legacy");
        var target = Path.Combine(_root, "new", "session-cache");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "old.har"), "old");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "new.har"), "new");

        Assert.IsFalse(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(legacy, target));

        // Destination wins; the legacy folder is left alone for the user to inspect.
        Assert.IsTrue(File.Exists(Path.Combine(target, "new.har")));
        Assert.IsFalse(File.Exists(Path.Combine(target, "old.har")));
        Assert.IsTrue(Directory.Exists(legacy));
    }

    [TestMethod]
    public void Migration_IsNoOp_WhenLegacyFolderMissing()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        Assert.IsFalse(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(
            Path.Combine(_root, "absent"),
            Path.Combine(_root, "new")));
    }

    [TestMethod]
    public void Migration_LeavesNoPartialDestination_WhenTheCopyFails()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var legacy = Path.Combine(_root, "legacy");
        var target = Path.Combine(_root, "new", "session-cache");
        Directory.CreateDirectory(Path.Combine(legacy, "20260101-000000-000"));
        File.WriteAllText(Path.Combine(legacy, "20260101-000000-000", "1.har"), "captured");

        var previous = SessionBodyDiskCache.CopyTreeForTests;
        var previousForce = SessionBodyDiskCache.ForceCopyMigrationForTests;
        SessionBodyDiskCache.ForceCopyMigrationForTests = true;
        SessionBodyDiskCache.CopyTreeForTests = (_, dest) =>
        {
            Directory.CreateDirectory(dest);
            File.WriteAllText(Path.Combine(dest, "partial.har"), "half");
            throw new IOException("simulated interruption");
        };

        try
        {
            Assert.IsFalse(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(legacy, target),
                "An interrupted migration must report that nothing was migrated.");

            // Either the destination is complete or it does not exist; a partial copy would make
            // the next launch think the migration already happened and never retry.
            Assert.IsFalse(Directory.Exists(target), "a partial destination must not be left behind");
            Assert.IsTrue(
                File.Exists(Path.Combine(legacy, "20260101-000000-000", "1.har")),
                "the legacy folder must be intact so the next launch retries");
            Assert.AreEqual(
                0,
                Directory.GetDirectories(_root, "session-cache.migrating-*", SearchOption.AllDirectories).Length,
                "the temp migration folder must be cleaned up");
        }
        finally
        {
            SessionBodyDiskCache.CopyTreeForTests = previous;
            SessionBodyDiskCache.ForceCopyMigrationForTests = previousForce;
        }
    }

    [TestMethod]
    public void InstallToLocalShare_KeepsCapturedSessions()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux path only.");

        var source = Path.Combine(_root, "payload");
        var dest = Path.Combine(_root, "install", LinuxAppRelocation.AppDirName);
        var stagingCache = Path.Combine(dest, LinuxAppRelocation.SessionCacheFolderName, "20260101-000000-000");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(stagingCache);
        File.WriteAllText(Path.Combine(source, "TitaniumInspector"), "new-build");
        File.WriteAllText(Path.Combine(stagingCache, "1.har"), "captured");

#pragma warning disable CA1416
        var installed = LinuxAppRelocation.InstallToLocalShare(source, dest, _root);
#pragma warning restore CA1416

        Assert.AreEqual(dest, installed);
        Assert.IsTrue(
            File.Exists(Path.Combine(dest, LinuxAppRelocation.SessionCacheFolderName, "20260101-000000-000", "1.har")),
            "Replacing the install must carry the captured sessions across the swap.");
        Assert.IsTrue(File.Exists(Path.Combine(dest, "TitaniumInspector")));
    }
}
