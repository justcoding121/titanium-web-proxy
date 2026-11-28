using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

[TestClass]
public class DesktopShellAndPathTests
{
    [TestMethod]
    public void GetDefaultDirectory_IsUnderLocalAppData_TitaniumInspector_SessionCache()
    {
        var expectedRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = SessionBodyDiskCache.GetDefaultDirectory();
        Assert.IsTrue(Path.IsPathRooted(dir));
        Assert.AreEqual(
            Path.GetFullPath(Path.Combine(expectedRoot, "TitaniumInspector", "session-cache")),
            Path.GetFullPath(dir));
    }

    [TestMethod]
    public void DefaultLogPath_IsUnderApplicationData_Logs()
    {
        var expectedRoot = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var path = LoggingSettingsWindow.DefaultLogPath();
        Assert.AreEqual(
            Path.GetFullPath(Path.Combine(expectedRoot, "TitaniumInspector", "logs")),
            Path.GetFullPath(path));
    }

    [TestMethod]
    public void SessionStore_DiskCacheDirectoryPath_IsRoot_RunFolderIsTimestampedChild()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-run-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new SessionStore(
                new SessionStoreOptions { SpillBodiesToDisk = true },
                dir);
            Assert.AreEqual(Path.GetFullPath(dir), Path.GetFullPath(store.DiskCacheDirectoryPath!));
            Assert.IsNotNull(store.DiskCacheRunDirectoryPath);
            Assert.IsTrue(
                Path.GetFullPath(store.DiskCacheRunDirectoryPath!)
                    .StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            Assert.AreNotEqual(
                Path.GetFullPath(dir),
                Path.GetFullPath(store.DiskCacheRunDirectoryPath!));
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    [TestMethod]
    public void SessionStore_CustomCacheDirectory_OverridesDefault()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-custom-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new SessionStore(
                new SessionStoreOptions { SpillBodiesToDisk = true },
                dir);
            Assert.AreEqual(Path.GetFullPath(dir), Path.GetFullPath(store.DiskCacheDirectoryPath!));
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    [TestMethod]
    public void SessionStore_SpillDisabled_HasNoDiskCacheDirectory()
    {
        using var store = new SessionStore(new SessionStoreOptions { SpillBodiesToDisk = false });
        Assert.IsNull(store.DiskCacheDirectoryPath);
    }

    [TestMethod]
    public void TryBuildOpenDirectory_Empty_Fails()
    {
        Assert.IsFalse(DesktopShell.TryBuildOpenDirectory("  ", OSPlatform.Windows, out _, out var error));
        Assert.IsFalse(string.IsNullOrEmpty(error));
    }

    [TestMethod]
    public void TryBuildOpenDirectory_Windows_UsesExplorer()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-open-dir");
        Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(path, OSPlatform.Windows, out var cmd, out var error));
        Assert.IsNull(error);
        Assert.AreEqual("explorer.exe", cmd.FileName);
        Assert.AreEqual("\"" + Path.GetFullPath(path) + "\"", cmd.RawArguments);
    }

    [TestMethod]
    public void TryBuildOpenDirectory_Mac_UsesOpen()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-open-dir-mac");
        var full = Path.GetFullPath(path);
        Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(path, OSPlatform.OSX, out var cmd, out _));
        Assert.AreEqual("open", cmd.FileName);
        CollectionAssert.AreEqual(new[] { full }, cmd.ArgumentList.ToArray());
    }

    [TestMethod]
    public void TryBuildOpenDirectory_Linux_UsesXdgOpen()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-open-dir-linux");
        var full = Path.GetFullPath(path);
        Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(path, OSPlatform.Linux, out var cmd, out _));
        Assert.AreEqual("xdg-open", cmd.FileName);
        CollectionAssert.AreEqual(new[] { full }, cmd.ArgumentList.ToArray());
    }

    /// <summary>
    /// macOS paths routinely contain spaces and apostrophes. The argument must reach <c>open</c> exactly
    /// as the caller wrote it: a single-quoted string through <c>Arguments</c> used to arrive with the
    /// quotes still attached, which is why "Open cache folder" did nothing on a Mac.
    /// </summary>
    [TestMethod]
    public void TryBuildOpenDirectory_Unix_PassesThePathLiterally_NoShellQuoting()
    {
        var path = "/Users/someone/Library/Application Support/TitaniumInspector/session-cache";
        var tricky = "/tmp/O'Brien's cache/dir";

        foreach (var candidate in new[] { path, tricky })
        {
            Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(candidate, OSPlatform.OSX, out var mac, out _));
            Assert.IsNull(mac.RawArguments);
            CollectionAssert.AreEqual(new[] { candidate }, mac.ArgumentList.ToArray());
            Assert.AreEqual("open", mac.FileName);

            Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(candidate, OSPlatform.Linux, out var linux, out _));
            Assert.IsNull(linux.RawArguments);
            CollectionAssert.AreEqual(new[] { candidate }, linux.ArgumentList.ToArray());
            Assert.AreEqual("xdg-open", linux.FileName);
        }
    }

    [TestMethod]
    public void TryBuildRevealFile_Windows_UsesSelect()
    {
        var file = Path.Combine(Path.GetTempPath(), "twp-log", "titanium-inspector.log");
        Assert.IsTrue(DesktopShell.TryBuildRevealFile(file, OSPlatform.Windows, out var cmd, out _));
        Assert.AreEqual("explorer.exe", cmd.FileName);
        StringAssert.StartsWith(cmd.RawArguments, "/select,\"");
        StringAssert.Contains(cmd.RawArguments, Path.GetFullPath(file));
    }

    [TestMethod]
    public void TryBuildRevealFile_Mac_UsesOpenR()
    {
        var file = Path.Combine(Path.GetTempPath(), "twp-log-mac", "titanium-inspector.log");
        var full = Path.GetFullPath(file);
        Assert.IsTrue(DesktopShell.TryBuildRevealFile(file, OSPlatform.OSX, out var cmd, out _));
        Assert.AreEqual("open", cmd.FileName);
        CollectionAssert.AreEqual(new[] { "-R", full }, cmd.ArgumentList.ToArray());
    }

    [TestMethod]
    public void TryBuildRevealFile_Linux_OpensContainingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-log-linux");
        var file = Path.Combine(dir, "titanium-inspector.log");
        Assert.IsTrue(DesktopShell.TryBuildRevealFile(file, OSPlatform.Linux, out var cmd, out _));
        Assert.AreEqual("xdg-open", cmd.FileName);
        CollectionAssert.AreEqual(new[] { Path.GetFullPath(dir) }, cmd.ArgumentList.ToArray());
        Assert.IsFalse(cmd.ArgumentList.Any(a => a.Contains("titanium-inspector.log", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void TryBuildRevealFile_Empty_Fails()
    {
        Assert.IsFalse(DesktopShell.TryBuildRevealFile(null, OSPlatform.Windows, out _, out var error));
        Assert.IsFalse(string.IsNullOrEmpty(error));
    }

    [TestMethod]
    public void GetCurrentPlatform_AndUnsupportedBuild_DoNotLaunchShell()
    {
        var current = DesktopShell.GetCurrentPlatform();
        Assert.IsTrue(
            current == OSPlatform.Windows || current == OSPlatform.OSX || current == OSPlatform.Linux);

        var unknown = OSPlatform.Create("Unknown");
        Assert.IsFalse(DesktopShell.TryBuildOpenDirectory(Path.GetTempPath(), unknown, out _, out var openError));
        Assert.IsFalse(string.IsNullOrEmpty(openError));
        Assert.IsFalse(DesktopShell.TryBuildRevealFile(
            Path.Combine(Path.GetTempPath(), "x.log"), unknown, out _, out var revealError));
        Assert.IsFalse(string.IsNullOrEmpty(revealError));
        Assert.IsFalse(DesktopShell.TryOpenDirectory("  ", out var emptyOpen));
        Assert.IsFalse(string.IsNullOrEmpty(emptyOpen));
        Assert.IsFalse(DesktopShell.TryRevealFileOrOpenDirectory(null, out var emptyReveal));
        Assert.IsFalse(string.IsNullOrEmpty(emptyReveal));
        Assert.IsFalse(DesktopShell.TryRevealFileOrOpenDirectory("  ", unknown, out _));

        var blocker = Path.Combine(Path.GetTempPath(), "twp-shell-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocker, "x");
        try
        {
            Assert.IsFalse(DesktopShell.TryOpenDirectory(blocker, current, out var blockedOpen));
            Assert.IsFalse(string.IsNullOrEmpty(blockedOpen));
            Assert.IsFalse(DesktopShell.TryRevealFileOrOpenDirectory(
                Path.Combine(blocker, "child.log"), current, out var blockedReveal));
            Assert.IsFalse(string.IsNullOrEmpty(blockedReveal));
        }
        finally
        {
            try { File.Delete(blocker); } catch { /* ignore */ }
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.IsFalse(DesktopShell.TryOpenDirectory(Path.GetTempPath(), OSPlatform.Windows, out var winErr));
            Assert.IsFalse(string.IsNullOrEmpty(winErr));
            Assert.IsFalse(            DesktopShell.TryRevealFileOrOpenDirectory(
                Path.Combine(Path.GetTempPath(), "twp-reveal.log"), OSPlatform.Windows, out _));
        }
    }

    /// <summary>
    /// End-to-end on the machine that has the real shell: a folder whose path contains a space must open.
    /// This is the "Open cache folder does nothing on Mac" regression — the builder tests alone cannot see
    /// it, because the defect was in how .NET hands the argv to the child process.
    /// </summary>
    [TestMethod]
    public void TryOpenDirectory_Unix_OpensAFolderWhosePathHasASpace()
    {
        var current = DesktopShell.GetCurrentPlatform();
        if (current != OSPlatform.OSX && current != OSPlatform.Linux)
        {
            Assert.Inconclusive("Only meaningful where open/xdg-open exists.");
            return;
        }

        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "twp shell open " + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(baseDir, "child dir");
        Directory.CreateDirectory(dir);
        try
        {
            // TryOpenDirectory must report the child's real result, not just that Process.Start ran:
            // the "Open cache folder does nothing" report was a silent success around a failed open.
            Assert.IsTrue(
                DesktopShell.TryOpenDirectory(dir, out var error),
                "TryOpenDirectory failed for a spaced path: " + error);
            Assert.IsNull(error);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public void TryOpenDirectory_Unix_SurfacesAChildFailureInsteadOfClaimingSuccess()
    {
        var command = DesktopShell.GetCurrentPlatform() == OSPlatform.Windows
            ? new DesktopShell.ShellCommand("definitely-not-a-real-command-xyz", Array.Empty<string>())
            : new DesktopShell.ShellCommand("/usr/bin/false", Array.Empty<string>());

        Assert.IsFalse(
            DesktopShell.TryOpenDirectory(Path.GetTempPath(), command, out var error),
            "A failing shell command must not be reported as a successful open.");
        Assert.IsFalse(string.IsNullOrEmpty(error));
    }

    [TestMethod]
    public void SessionBodyDiskCache_BudgetPrune_CorruptAndWrite()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-disk-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var cache = new SessionBodyDiskCache(dir, maxBytes: 50_000, maxAge: TimeSpan.FromHours(1)))
            {
                cache.Write(new SessionSnapshot
                {
                    Id = 1,
                    Method = "GET",
                    Url = "https://example.com/1",
                    ResponseBodyBytes = new byte[100],
                });
                Assert.IsTrue(File.Exists(cache.PathFor(1)));
            }

            File.WriteAllBytes(Path.Combine(dir, "1.json"), new byte[5_000]);
            using (var over = new SessionBodyDiskCache(dir, maxBytes: 100, maxAge: TimeSpan.FromHours(1)))
            {
                Assert.IsFalse(File.Exists(Path.Combine(dir, "1.json")), "Startup rebuild enforces disk budget");
            }

            File.WriteAllText(Path.Combine(dir, "2.json"), "not-json");
            using var live = new SessionBodyDiskCache(dir, maxBytes: 40_000, maxAge: TimeSpan.Zero);
            Assert.IsFalse(live.TryLoad(new SessionSnapshot { Id = 2 }));
            live.Write(new SessionSnapshot
            {
                Id = 3,
                RequestBodyBytes = new byte[80],
                ResponseBodyBytes = new byte[80],
            });
            live.Write(new SessionSnapshot
            {
                Id = 4,
                RequestBodyBytes = new byte[80],
                ResponseBodyBytes = new byte[80],
            });
            Assert.IsFalse(live.TryLoad(new SessionSnapshot { Id = 2 }));
            Assert.IsTrue(live.TryLoad(new SessionSnapshot { Id = 4 }));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }
}
