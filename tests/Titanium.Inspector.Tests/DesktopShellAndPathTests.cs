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
        // Linux keeps the cache in the XDG cache directory so reinstalling the app cannot
        // delete it; Windows and macOS stay under LocalApplicationData.
        var expectedRoot = OperatingSystem.IsLinux()
            ? Environment.GetEnvironmentVariable("XDG_CACHE_HOME")
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsLinux() && (string.IsNullOrWhiteSpace(expectedRoot) || !Path.IsPathRooted(expectedRoot)))
        {
            expectedRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        }

        var dir = SessionBodyDiskCache.GetDefaultDirectory();
        Assert.IsTrue(Path.IsPathRooted(dir));
        Assert.AreEqual(
            Path.GetFullPath(Path.Combine(expectedRoot!, "TitaniumInspector", "session-cache")),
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
        StringAssert.Contains(cmd.RawArguments, Path.GetFullPath(path));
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
    /// Regression: the Linux button used to pass <c>'/path'</c> as one quoted string. .NET
    /// only strips double quotes on Unix, so xdg-open received a path with literal apostrophes
    /// and exited 4 with "No such file or directory". The path must arrive verbatim, with no
    /// quoting added, including paths with spaces and non-ASCII characters.
    /// </summary>
    [TestMethod]
    public void TryBuildOpenDirectory_Unix_PassesPathVerbatim_WithoutAddingQuotes()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp open dir", "üñï");
        var full = Path.GetFullPath(path);

        Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(path, OSPlatform.Linux, out var linux, out _));
        Assert.AreEqual(1, linux.ArgumentList.Count);
        Assert.AreEqual(full, linux.ArgumentList[0]);
        Assert.IsFalse(linux.ArgumentList[0].Contains('\''), "Single quotes must never be added");
        Assert.IsFalse(linux.ArgumentList[0].Contains('"'), "Double quotes must never be added");
        Assert.IsNull(linux.RawArguments, "Unix launches must use ArgumentList, not a raw string");

        Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(path, OSPlatform.OSX, out var mac, out _));
        Assert.AreEqual(1, mac.ArgumentList.Count);
        Assert.AreEqual(full, mac.ArgumentList[0]);
        Assert.IsNull(mac.RawArguments);
    }

    /// <summary>
    /// A directory name that itself contains an apostrophe must survive intact. The old code
    /// wrapped the path in single quotes, which mangled exactly this case into a literal
    /// <c>'/path/it'\''s'</c> string for the launcher.
    /// </summary>
    [TestMethod]
    public void TryBuildOpenDirectory_Unix_PreservesApostrophesBelongingToThePath()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp it's here");
        var full = Path.GetFullPath(path);

        Assert.IsTrue(DesktopShell.TryBuildOpenDirectory(path, OSPlatform.Linux, out var cmd, out _));
        // Byte-for-byte equality is the real check: nothing was wrapped around the path.
        Assert.AreEqual(full, cmd.ArgumentList[0]);
        // And the only apostrophe is the one the user's folder name contains.
        Assert.AreEqual(1, cmd.ArgumentList[0].Count(c => c == '\''));
    }

    [TestMethod]
    public void TryBuildRevealFile_Windows_UsesSelect()
    {
        var file = Path.Combine(Path.GetTempPath(), "twp-log", "titanium-inspector.log");
        Assert.IsTrue(DesktopShell.TryBuildRevealFile(file, OSPlatform.Windows, out var cmd, out _));
        Assert.AreEqual("explorer.exe", cmd.FileName);
        // Windows keeps the raw explorer form: /select, must stay glued to the quoted path.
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
        // -R and the path are separate argv entries; "-R '/x'" would be one bogus argument.
        CollectionAssert.AreEqual(new[] { "-R", full }, cmd.ArgumentList.ToArray());
    }

    [TestMethod]
    public void TryBuildRevealFile_Linux_OpensContainingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-log-linux");
        var file = Path.Combine(dir, "titanium-inspector.log");
        Assert.IsTrue(DesktopShell.TryBuildRevealFile(file, OSPlatform.Linux, out var cmd, out _));
        Assert.AreEqual("xdg-open", cmd.FileName);
        Assert.AreEqual(1, cmd.ArgumentList.Count);
        Assert.AreEqual(Path.GetFullPath(dir), cmd.ArgumentList[0]);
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
    /// End-to-end guard for the actual regression: a fake launcher records the argv it receives,
    /// so this fails if any quoting is reintroduced. Skips on Windows (no /bin/sh).
    /// </summary>
    [TestMethod]
    public void TryOpenDirectory_LaunchesOpener_WithUnquotedPathArgument()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix launcher script test.");
        }

        var directory = Path.Combine(Path.GetTempPath(), "twp open e2e", "üñï " + Guid.NewGuid().ToString("N"));
        var capture = Path.Combine(Path.GetTempPath(), "twp-argv-" + Guid.NewGuid().ToString("N") + ".txt");
        var script = WriteRecordingScript(capture);
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        DesktopShell.ResolveExecutableOverrideForTests = _ => script;
        try
        {
            Directory.CreateDirectory(directory);
            var (ok, error) = DesktopShell.TryOpenDirectoryAsync(directory).GetAwaiter().GetResult();

            Assert.IsTrue(ok, "open should succeed; error: " + (error ?? "<none>"));
            var recorded = File.ReadAllText(capture).TrimEnd('\n');
            // Exactly one argument, byte-for-byte the path — no quotes added around it.
            Assert.AreEqual(Path.GetFullPath(directory), recorded);
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            try { File.Delete(capture); } catch { /* ignore */ }
            try { File.Delete(script); } catch { /* ignore */ }
            try { Directory.Delete(directory, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// The exact mangling the old code caused: a path containing an apostrophe arrived with
    /// extra quoting (<c>'…/it'\''s'</c>) and the file manager could not find it.
    /// </summary>
    [TestMethod]
    public void TryOpenDirectory_LaunchesOpener_WithApostropheInPath()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix launcher script test.");
        }

        var directory = Path.Combine(Path.GetTempPath(), "twp it's " + Guid.NewGuid().ToString("N"));
        var capture = Path.Combine(Path.GetTempPath(), "twp-argv-" + Guid.NewGuid().ToString("N") + ".txt");
        var script = WriteRecordingScript(capture);
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        DesktopShell.ResolveExecutableOverrideForTests = _ => script;
        try
        {
            Directory.CreateDirectory(directory);
            var (ok, error) = DesktopShell.TryOpenDirectoryAsync(directory).GetAwaiter().GetResult();

            Assert.IsTrue(ok, "error: " + (error ?? "<none>"));
            var recorded = File.ReadAllText(capture).TrimEnd('\n');
            Assert.AreEqual(Path.GetFullPath(directory), recorded);
            Assert.AreEqual(1, recorded.Count(c => c == '\''));
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            try { File.Delete(capture); } catch { /* ignore */ }
            try { File.Delete(script); } catch { /* ignore */ }
            try { Directory.Delete(directory, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// A successful open must report back so the caller can move its own window out of the way;
    /// otherwise the folder can sit behind the dialog the button was clicked in.
    /// </summary>
    [TestMethod]
    public void TryOpenDirectory_InvokesOnOpened_OnlyWhenTheOpenSucceeded()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix launcher script test.");
        }

        var directory = Path.Combine(Path.GetTempPath(), "twp-onopened-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        // Scripts, not /bin/true and /usr/bin/false: macOS runners do not have those paths, so a
        // hard-coded system binary makes the test fail there instead of exercising the behavior.
        var succeeding = WriteRecordingScript(Path.Combine(Path.GetTempPath(), "twp-noop-" + Guid.NewGuid().ToString("N") + ".txt"));
        var failing = WriteFailingScript();
        var calls = 0;
        try
        {
            DesktopShell.ResolveExecutableOverrideForTests = _ => succeeding;
            DesktopShell.TryOpenDirectory(directory, DesktopShell.GetCurrentPlatform(), () => calls++, out var error);
            Assert.IsNull(error);
            Assert.AreEqual(1, calls, "a successful open must notify the caller exactly once");

            calls = 0;
            DesktopShell.ResolveExecutableOverrideForTests = _ => failing;
            DesktopShell.TryOpenDirectory(directory, DesktopShell.GetCurrentPlatform(), () => calls++, out _);
            Assert.AreEqual(0, calls, "a failed open must not ask the caller to yield the foreground");
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            foreach (var temp in new[] { succeeding, failing })
            {
                try { File.Delete(temp); } catch { /* ignore */ }
            }

            try { Directory.Delete(directory, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>A throwing callback must not turn a successful open into a reported failure.</summary>
    [TestMethod]
    public void TryOpenDirectory_OnOpenedThrowing_DoesNotFailTheOpen()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix launcher script test.");
        }

        var directory = Path.Combine(Path.GetTempPath(), "twp-onopened-throw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        var succeeding = WriteRecordingScript(Path.Combine(Path.GetTempPath(), "twp-noop-" + Guid.NewGuid().ToString("N") + ".txt"));
        try
        {
            DesktopShell.ResolveExecutableOverrideForTests = _ => succeeding;
            var ok = DesktopShell.TryOpenDirectory(
                directory,
                DesktopShell.GetCurrentPlatform(),
                () => throw new InvalidOperationException("boom"),
                out var error);

            Assert.IsTrue(ok, "the folder is open; error: " + (error ?? "<none>"));
            Assert.IsNull(error);
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            try { File.Delete(succeeding); } catch { /* ignore */ }
            try { Directory.Delete(directory, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>A launcher that exits 4 (as xdg-open does for a bad path) must be reported, not swallowed.</summary>
    [TestMethod]
    public void TryOpenDirectory_SurfacesLauncherFailure_InsteadOfReportingSuccess()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix launcher script test.");
        }

        var script = WriteFailingScript();
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        // Every candidate fails, so the fallback chain must end in a reported error.
        DesktopShell.ResolveExecutableOverrideForTests = _ => script;
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "twp-fail-" + Guid.NewGuid().ToString("N"));
            var (ok, error) = DesktopShell.TryOpenDirectoryAsync(directory).GetAwaiter().GetResult();

            Assert.IsFalse(ok, "a non-zero launcher exit must not be reported as success");
            StringAssert.Contains(error, "no such file");
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            try { File.Delete(script); } catch { /* ignore */ }
        }
    }

    /// <summary>xdg-open failing but gio succeeding must still open the folder (the fallback chain).</summary>
    [TestMethod]
    public void TryOpenDirectory_FallsBackToNextOpener_WhenXdgOpenFails()
    {
        // Linux-only: macOS and Windows have a single launcher, so there is no chain to walk. A
        // Windows-only guard made this fail on macOS runners.
        if (DesktopShell.GetCurrentPlatform() != OSPlatform.Linux)
        {
            Assert.Inconclusive("The opener fallback chain is Linux-only.");
        }

        var failing = WriteFailingScript();
        var succeeding = WriteRecordingScript(Path.Combine(Path.GetTempPath(), "twp-noop-" + Guid.NewGuid().ToString("N") + ".txt"));
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        var tried = new List<string>();
        DesktopShell.ResolveExecutableOverrideForTests = name =>
        {
            tried.Add(name);
            // A script rather than /bin/true: macOS runners do not ship that path.
            return name == "xdg-open" ? failing : succeeding;
        };
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "twp-fallback-" + Guid.NewGuid().ToString("N"));
            var (ok, error) = DesktopShell.TryOpenDirectoryAsync(directory).GetAwaiter().GetResult();

            Assert.IsTrue(ok, "fallback opener should succeed; error: " + (error ?? "<none>"));
            // The built launcher is tried first, then the known openers in order; gio is the
            // first fallback to succeed, so nothing after it runs.
            Assert.AreEqual("xdg-open,gio", string.Join(',', tried));
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            try { File.Delete(failing); } catch { /* ignore */ }
            try { File.Delete(succeeding); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// The regression as reported: a folder whose path has a space must open. Runs against a fake
    /// launcher, never the desktop's real one — CI has no user to tolerate a Finder window, and on a
    /// macOS runner <c>open</c>/<c>xdg-open</c> may be missing, which would fall through the whole
    /// Linux opener chain with a multi-second exit timeout each.
    /// </summary>
    [TestMethod]
    public void TryOpenDirectory_Unix_OpensAFolderWhosePathHasASpace()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix launcher script test.");
            return;
        }

        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "twp shell open " + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(baseDir, "child dir");
        var capture = Path.Combine(Path.GetTempPath(), "twp-argv-" + Guid.NewGuid().ToString("N") + ".txt");
        var script = WriteRecordingScript(capture);
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        DesktopShell.ResolveExecutableOverrideForTests = _ => script;
        Directory.CreateDirectory(dir);
        try
        {
            Assert.IsTrue(
                DesktopShell.TryOpenDirectory(dir, out var error),
                "TryOpenDirectory failed for a spaced path: " + error);
            Assert.IsNull(error);

            // Proves the spaced path reached the launcher intact, not just that the call returned true.
            Assert.AreEqual(Path.GetFullPath(dir), File.ReadAllText(capture).TrimEnd('\n'));
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
            try { File.Delete(capture); } catch { /* ignore */ }
            try { File.Delete(script); } catch { /* ignore */ }
            try { Directory.Delete(baseDir, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// A child that exits non-zero must be reported, not counted as a successful open. Every opener
    /// fails here, so the Linux fallback chain cannot mask it: success would mean the failure was
    /// swallowed, which is what made the button look dead.
    /// </summary>
    [TestMethod]
    public void TryOpenDirectory_Unix_SurfacesAChildFailureInsteadOfClaimingSuccess()
    {
        var command = DesktopShell.GetCurrentPlatform() == OSPlatform.Windows
            ? new DesktopShell.ShellCommand("definitely-not-a-real-command-xyz", Array.Empty<string>())
            : new DesktopShell.ShellCommand("/usr/bin/false", Array.Empty<string>());

        // Pin the executable on every platform: unmapped, the Linux fallback chain would still walk its
        // opener list looking for a working file manager, which no CI runner should be asked to do.
        var previous = DesktopShell.ResolveExecutableOverrideForTests;
        DesktopShell.ResolveExecutableOverrideForTests = _ => OperatingSystem.IsWindows()
            ? "definitely-not-a-real-command-xyz"
            : "/usr/bin/false";

        try
        {
            Assert.IsFalse(
                DesktopShell.TryOpenDirectory(Path.GetTempPath(), command, out var error),
                "A failing shell command must not be reported as a successful open.");
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = previous;
        }
    }

    /// <summary>Writes a sh launcher that appends "$1" to <paramref name="capturePath"/> and exits 0.</summary>
    private static string WriteRecordingScript(string capturePath)
    {
        var script = Path.Combine(Path.GetTempPath(), "twp-opener-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(
            script,
            "#!/bin/sh\nprintf '%s\\n' \"$1\" >> '" + capturePath.Replace("'", "'\\''", StringComparison.Ordinal) + "'\nexit 0\n");
        MakeExecutable(script);
        return script;
    }

    /// <summary>Writes an sh launcher that mimics xdg-open failing on a bad path.</summary>
    private static string WriteFailingScript()
    {
        var script = Path.Combine(Path.GetTempPath(), "twp-opener-fail-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(script, "#!/bin/sh\necho 'no such file' >&2\nexit 4\n");
        MakeExecutable(script);
        return script;
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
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
