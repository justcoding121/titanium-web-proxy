using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

[TestClass]
public class InspectorLogFilesTests
{
    [TestMethod]
    public void NewFileName_UsesReadableTimestamp()
    {
        var name = InspectorLogFiles.NewFileName(new DateTime(2026, 10, 12, 14, 30, 5));
        Assert.AreEqual("titanium-inspector-2026-10-12_14-30-05.log", name);
    }

    [TestMethod]
    public void UniquePath_AddsSuffixWhenNameExists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-logfiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var now = new DateTime(2026, 10, 12, 14, 30, 5);
            var first = InspectorLogFiles.UniquePath(dir, now);
            File.WriteAllText(first, "a");
            var second = InspectorLogFiles.UniquePath(dir, now);
            Assert.AreEqual(Path.Combine(dir, "titanium-inspector-2026-10-12_14-30-05_2.log"), second);
            Assert.AreNotEqual(first, second);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void Prune_KeepsNewestByWriteTime_NeverDeletesCurrent_IgnoresUnrelated()    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var unrelated = Path.Combine(dir, "notes.txt");
            File.WriteAllText(unrelated, "keep");
            var legacy = Path.Combine(dir, "titanium-inspector.log");
            File.WriteAllText(legacy, "old");
            File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow.AddMinutes(-10));
            var older = Path.Combine(dir, "titanium-inspector-2026-10-01_00-00-00.log");
            File.WriteAllText(older, "older");
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-5));
            var current = Path.Combine(dir, "titanium-inspector-2026-10-12_14-30-05.log");
            File.WriteAllText(current, "current");
            File.SetLastWriteTimeUtc(current, DateTime.UtcNow);

            InspectorLogFiles.Prune(dir, keep: 2, currentFile: current);

            Assert.IsTrue(File.Exists(unrelated));
            Assert.IsTrue(File.Exists(current));
            Assert.IsTrue(File.Exists(older));
            Assert.IsFalse(File.Exists(legacy));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void Prune_LeavesExactlyKeepFiles_WhenAllWriteTimesTie()
    {
        // Regression: files created within one second share LastWriteTimeUtc, so the old sort had no
        // stable order, the protected current file could be counted last, and keep:2 left three
        // logs behind. Ordering now tie-breaks on the _N generation suffix.
        var dir = Path.Combine(Path.GetTempPath(), "twp-prune-tie-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var stamp = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            var first = Path.Combine(dir, "titanium-inspector-2026-11-30_12-00-00.log");
            var second = Path.Combine(dir, "titanium-inspector-2026-11-30_12-00-00_2.log");
            var third = Path.Combine(dir, "titanium-inspector-2026-11-30_12-00-00_4.log");
            foreach (var path in new[] { third, first, second })
            {
                File.WriteAllText(path, "x");
                File.SetLastWriteTimeUtc(path, stamp);
            }

            InspectorLogFiles.Prune(dir, keep: 2, currentFile: third);

            var remaining = Directory.GetFiles(dir, "titanium-inspector*.log*");
            Assert.AreEqual(2, remaining.Length,
                "expected exactly 2 files, got " + string.Join(", ", remaining.Select(Path.GetFileName)));
            Assert.IsTrue(File.Exists(third), "the protected current file must survive");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void FileOrderSuffix_ReadsTheGeneration()
    {
        Assert.AreEqual(1, InspectorLogFiles.FileOrderSuffix("titanium-inspector-2026-11-30_12-00-00.log"));
        Assert.AreEqual(2, InspectorLogFiles.FileOrderSuffix("titanium-inspector-2026-11-30_12-00-00_2.log"));
        Assert.AreEqual(12, InspectorLogFiles.FileOrderSuffix("titanium-inspector-2026-11-30_12-00-00_12.log"));
        // A legacy name has no generation and sorts as the oldest.
        Assert.AreEqual(1, InspectorLogFiles.FileOrderSuffix("titanium-inspector.log"));
    }

    [TestMethod]
    public void MigrateFilePathToFolder_StripsLogFileName()
    {
        Assert.AreEqual(@"C:\logs", InspectorLogFiles.MigrateFilePathToFolder(@"C:\logs\titanium-inspector.log"));
        Assert.AreEqual(@"C:\logs", InspectorLogFiles.MigrateFilePathToFolder(@"C:\logs"));
        Assert.IsNull(InspectorLogFiles.MigrateFilePathToFolder(null));
        Assert.AreEqual("", InspectorLogFiles.MigrateFilePathToFolder(""));
    }

    [TestMethod]
    public async Task TryOpenLogsFolder_FailsClosed_WhenTheFolderCannotBeCreatedOrTheOpenerIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "twp-logopen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var blocker = Path.Combine(root, "not-a-directory");
        File.WriteAllText(blocker, "file");
        DesktopShell.ResolveExecutableOverrideForTests = static _ => Path.Combine(Path.GetTempPath(), "twp-missing-opener");
        try
        {
            Assert.IsFalse(InspectorLogFiles.TryOpenLogsFolder(Path.Combine(blocker, "logs"), out var createError));
            Assert.IsFalse(string.IsNullOrEmpty(createError));

            var opened = false;
            Assert.IsFalse(InspectorLogFiles.TryOpenLogsFolder(root, () => opened = true, out var launchError));
            Assert.IsFalse(opened, "A missing launcher must not be reported as an opened folder.");
            Assert.IsFalse(string.IsNullOrEmpty(launchError));

            var asyncResult = await InspectorLogFiles.TryOpenLogsFolderAsync(root);
            Assert.IsFalse(asyncResult.Ok);
            Assert.IsFalse(string.IsNullOrEmpty(asyncResult.Error));
        }
        finally
        {
            DesktopShell.ResolveExecutableOverrideForTests = null;
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void IsInspectorLogFileName_MatchesDatedAndLegacy()
    {
        Assert.IsTrue(InspectorLogFiles.IsInspectorLogFileName("titanium-inspector-2026-10-12_14-30-05.log"));
        Assert.IsTrue(InspectorLogFiles.IsInspectorLogFileName("titanium-inspector.log"));
        Assert.IsTrue(InspectorLogFiles.IsInspectorLogFileName("titanium-inspector.log.2"));
        Assert.IsFalse(InspectorLogFiles.IsInspectorLogFileName("notes.txt"));
        Assert.IsFalse(InspectorLogFiles.IsInspectorLogFileName("other.log"));
    }
}
