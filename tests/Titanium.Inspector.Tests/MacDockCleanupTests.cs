using System.Diagnostics;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// The Dock tile and the Launch Services record are what make a removed macOS app keep a shortcut
/// that reports the app is in the Trash. They live outside the bundle, so trashing the bundle never
/// touches them; this covers the removal of both.
/// </summary>
/// <remarks>
/// Every system call is a seam, so the parsing, the tile matching and the full flow run on any OS
/// without reading or writing the developer's real Dock, Launch Services database or Dock process.
/// </remarks>
[TestClass]
public class MacDockCleanupTests
{
    private const string InspectorId = "io.github.justcoding121.TitaniumInspector";
    private const string TrashUrl = "file:///Users/qa/.Trash/Titanium%20Inspector.app/";

    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-dock-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        MacDockCleanup.RunCaptureForTests = MacDockCleanup.DefaultRunCapture;
        MacDockCleanup.RunForTests = MacDockCleanup.DefaultRunQuiet;
        MacDockCleanup.HomeForTests = null;
        MacDockCleanup.DockDomain = "com.apple.dock";
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>A Dock domain with a stale Inspector tile beside a tile that must survive.</summary>
    private static string DockDomainWithStaleTile() => """
        <?xml version="1.0" encoding="UTF-8"?>
        <plist version="1.0">
        <dict>
            <key>persistent-apps</key>
            <array>
                <dict>
                    <key>GUID</key><integer>1</integer>
                    <key>tile-type</key><string>file-tile</string>
                    <key>tile-data</key>
                    <dict>
                        <key>bundle-identifier</key><string>com.apple.Safari</string>
                        <key>file-label</key><string>Safari</string>
                        <key>file-data</key>
                        <dict>
                            <key>_CFURLString</key><string>file:///System/Applications/Safari.app/</string>
                            <key>_CFURLStringType</key><integer>15</integer>
                        </dict>
                    </dict>
                </dict>
                <dict>
                    <key>GUID</key><integer>2</integer>
                    <key>tile-type</key><string>file-tile</string>
                    <key>tile-data</key>
                    <dict>
                        <key>bundle-identifier</key><string>io.github.justcoding121.TitaniumInspector</string>
                        <key>file-label</key><string>Titanium Inspector</string>
                        <key>file-data</key>
                        <dict>
                            <key>_CFURLString</key><string>file:///Users/qa/.Trash/Titanium%20Inspector.app/</string>
                            <key>_CFURLStringType</key><integer>15</integer>
                        </dict>
                    </dict>
                </dict>
            </array>
            <key>recent-apps</key>
            <array>
                <dict>
                    <key>tile-type</key><string>file-tile</string>
                    <key>tile-data</key>
                    <dict>
                        <key>bundle-identifier</key><string>io.github.justcoding121.TitaniumInspector</string>
                        <key>file-label</key><string>Titanium Inspector</string>
                        <key>file-data</key>
                        <dict>
                            <key>_CFURLString</key><string>file:///Users/qa/.Trash/Titanium%20Inspector.app/</string>
                        </dict>
                    </dict>
                </dict>
            </array>
            <key>persistent-others</key>
            <array>
                <dict>
                    <key>tile-type</key><string>directory-tile</string>
                    <key>tile-data</key>
                    <dict>
                        <key>file-label</key><string>Downloads</string>
                        <key>file-data</key>
                        <dict>
                            <key>_CFURLString</key><string>file:///Users/qa/Downloads/</string>
                        </dict>
                    </dict>
                </dict>
            </array>
            <key>version</key><integer>1</integer>
        </dict>
        </plist>
        """;

    [TestMethod]
    public void PlistValue_PairsKeysWithTheirSiblingValues()
    {
        // A plist dict is flat: the key and its value are siblings, not parent and child.
        var dict = System.Xml.Linq.XElement.Parse(
            "<dict><key>a</key><string>1</string><key>b</key><integer>2</integer></dict>");

        Assert.AreEqual("1", MacDockCleanup.PlistValue(dict, "a")!.Value);
        Assert.AreEqual("integer", MacDockCleanup.PlistValue(dict, "b")!.Name.LocalName);
        Assert.IsNull(MacDockCleanup.PlistValue(dict, "missing"));
    }

    [TestMethod]
    public void PlistValue_ReturnsNullForANonDict()
    {
        Assert.IsNull(MacDockCleanup.PlistValue(null, "a"));
        Assert.IsNull(MacDockCleanup.PlistValue(System.Xml.Linq.XElement.Parse("<array/>"), "a"));
    }

    [TestMethod]
    public void UrlToPath_HandlesBothUrlAndBarePath()
    {
        // Current tiles write a file:// URL with percent escapes; older ones wrote a bare path.
        Assert.AreEqual("/Users/qa/.Trash/Titanium Inspector.app", MacDockCleanup.UrlToPath(TrashUrl));
        Assert.AreEqual("/Applications/Titanium Inspector.app",
            MacDockCleanup.UrlToPath("/Applications/Titanium Inspector.app"));
    }

    [TestMethod]
    public void UrlToPath_RejectsSomethingThatIsNotAFileUrl()
    {
        Assert.IsNull(MacDockCleanup.UrlToPath("https://example.com/x.app"));
    }

    [TestMethod]
    public void IsInspectorTile_MatchesOnBundleIdentifier()
    {
        var tile = System.Xml.Linq.XElement.Parse(
            "<dict><key>tile-data</key><dict>" +
            "<key>bundle-identifier</key><string>" + InspectorId + "</string>" +
            "</dict></dict>");

        Assert.IsTrue(MacDockCleanup.IsInspectorTile(tile));
    }

    [TestMethod]
    public void IsInspectorTile_MatchesTheBundleNameWhenNoIdentifierWasWritten()
    {
        var tile = System.Xml.Linq.XElement.Parse(
            "<dict><key>tile-data</key><dict>" +
            "<key>file-data</key><dict>" +
            "<key>_CFURLString</key><string>file:///Users/qa/.Trash/Titanium%20Inspector.app/</string>" +
            "</dict></dict></dict>");

        Assert.IsTrue(MacDockCleanup.IsInspectorTile(tile), "an old tile without an identifier is still ours");
    }

    [TestMethod]
    public void IsInspectorTile_LeavesOtherAppsAlone()
    {
        var tile = System.Xml.Linq.XElement.Parse(
            "<dict><key>tile-data</key><dict>" +
            "<key>bundle-identifier</key><string>com.apple.Safari</string>" +
            "<key>file-data</key><dict>" +
            "<key>_CFURLString</key><string>file:///System/Applications/Safari.app/</string>" +
            "</dict></dict></dict>");

        Assert.IsFalse(MacDockCleanup.IsInspectorTile(tile));
    }

    [TestMethod]
    public void RemoveStaleTiles_DeletesOnlyTheInspectorTilesAndKeepsEverythingElse()
    {
        string? imported = null;
        var calls = new List<string>();
        MacDockCleanup.RunCaptureForTests = (file, args) =>
        {
            calls.Add(file + " " + string.Join(' ', args));
            return (true, DockDomainWithStaleTile());
        };
        MacDockCleanup.RunForTests = (file, args) =>
        {
            calls.Add(file + " " + string.Join(' ', args));
            // The import hands `defaults` a temp file; capture it before the caller deletes it.
            if (args.Length == 3 && args[0] == "import")
                imported = File.ReadAllText(args[2]);
            return true;
        };

        var removed = MacDockCleanup.RemoveStaleTiles();

        // One from persistent-apps, one from recent-apps.
        Assert.AreEqual(2, removed);
        Assert.IsNotNull(imported, "the cleaned domain must be written back");
        StringAssert.Contains(imported, "com.apple.Safari", "a pinned non-Inspector tile must survive");
        StringAssert.Contains(imported, "Downloads", "a folder tile in the Dock must survive");
        Assert.IsFalse(imported.Contains(InspectorId, StringComparison.Ordinal),
            "no Inspector tile may remain in the imported domain");
        Assert.IsTrue(calls.Any(c => c.Contains("import com.apple.dock", StringComparison.Ordinal)),
            "the domain is written through defaults, not by editing the plist file");
    }

    [TestMethod]
    public void RemoveStaleTiles_IgnoresAnImportFileThatIsStillOpen()
    {
        FileStream? locked = null;
        MacDockCleanup.RunCaptureForTests = (_, _) => (true, DockDomainWithStaleTile());
        MacDockCleanup.RunForTests = (_, args) =>
        {
            if (args.Length == 3 && args[0] == "import")
                locked = new FileStream(args[2], FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        };

        try
        {
            Assert.AreEqual(2, MacDockCleanup.RemoveStaleTiles());
            Assert.IsNotNull(locked, "the import file has to stay open so delete fails");
        }
        finally
        {
            var leftover = locked?.Name;
            locked?.Dispose();
            if (leftover is not null)
            {
                try
                {
                    File.Delete(leftover);
                }
                catch (IOException)
                {
                    // The import path already tried this delete while the handle was open.
                }
            }
        }
    }

    [TestMethod]
    public async Task StartupOffer_AThrowingDialogDoesNotBlockAndStaysOffTheRealHome()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var image = Path.Combine(home, "TitaniumInspector.AppImage");
        File.WriteAllText(image, "image");
        var previousImage = Environment.GetEnvironmentVariable("APPIMAGE");
        var previousPackage = Environment.GetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv);
        LinuxAppRelocation.HomeForTests = home;
        LinuxAppRelocation.TreatAsLinuxForTests = true;
        Environment.SetEnvironmentVariable("APPIMAGE", image);
        Environment.SetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv, "");
        var asked = false;
        SimpleConfirmDialog.AnswerForTests = _ =>
        {
            asked = true;
            throw new InvalidOperationException("dialog");
        };

        var settingsPath = Path.Combine(home, "settings.json");
        var settings = new SettingsService(settingsPath);
        settings.Current.AutoStartCapture = false;
        settings.Current.AutoSystemProxyOnStart = false;
        settings.Current.AcceptedLicenseVersion = LicenseTerms.CurrentVersion;
        settings.Current.LinuxAppImageInstallPromptDismissed = false;
        settings.Save();
        var dialogs = new ScriptedInspectorDialogs();
        var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        var registry = new SessionRegistry();
        var vm = new MainWindowViewModel(
            new SessionStreamBuffer(registry),
            registry,
            new UpdateService(settings),
            settings,
            interception,
            dialogs);
        try
        {
            var outcome = await vm.RunStartupPromptsAsync();

            Assert.AreEqual(StartupPromptOutcome.Continue, outcome);
            if (OperatingSystem.IsLinux())
            {
                Assert.IsTrue(asked, "the install offer has to reach the dialog before it fails");
                Assert.IsFalse(UpdateService.IsChocolateyManagedInspector(AppContext.BaseDirectory));
                var find = typeof(WindowsMsiProduct).GetMethod(
                    "FindProductCode", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.IsNull(find!.Invoke(null, [AppContext.BaseDirectory]));
            }
        }
        finally
        {
            SimpleConfirmDialog.AnswerForTests = null;
            LinuxAppRelocation.HomeForTests = null;
            LinuxAppRelocation.TreatAsLinuxForTests = false;
            Environment.SetEnvironmentVariable("APPIMAGE", previousImage);
            Environment.SetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv, previousPackage);
            interception.EnsureShutdown();
        }
    }

    [TestMethod]
    public void RemoveStaleTiles_WritesAPlistThePlatformActuallyAccepts()
    {
        // XDocument.Save emits a DOCTYPE with an empty internal subset, which Apple's parser
        // rejects ("unexpected character [ while parsing DTD"). `defaults` then fails on stderr
        // while the removal has already been counted, so the tile silently stays. Guard the shape
        // that the platform parses: a plist root element and no internal subset.
        string? written = null;
        MacDockCleanup.RunCaptureForTests = (_, _) => (true, DockDomainWithStaleTile());
        MacDockCleanup.RunForTests = (_, args) =>
        {
            if (args.Length == 3 && args[0] == "import")
                written = File.ReadAllText(args[2]);
            return true;
        };

        Assert.AreEqual(2, MacDockCleanup.RemoveStaleTiles());

        Assert.IsNotNull(written, "the cleaned domain must be written back");
        Assert.IsFalse(written.Contains("[]", StringComparison.Ordinal),
            "an empty DOCTYPE internal subset is rejected by Apple's plist parser");
        Assert.IsFalse(written.Contains("<!DOCTYPE", StringComparison.Ordinal),
            "CFPropertyList does not need a DOCTYPE and is stricter about it than .NET");

        // The file has to be a plist document, not a bare <dict> fragment.
        var parsed = System.Xml.Linq.XDocument.Parse(written);
        Assert.AreEqual("plist", parsed.Root!.Name.LocalName);
        Assert.IsNotNull(parsed.Root.Element("dict"), "the plist root must hold the domain dict");
    }

    [TestMethod]
    public void RemoveStaleTiles_DoesNotWriteWhenThereIsNothingToRemove()
    {
        MacDockCleanup.RunCaptureForTests = (_, _) => (true, """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>persistent-apps</key><array/>
            </dict></plist>
            """);
        var wrote = false;
        MacDockCleanup.RunForTests = (_, _) =>
        {
            wrote = true;
            return true;
        };

        Assert.AreEqual(0, MacDockCleanup.RemoveStaleTiles());
        Assert.IsFalse(wrote, "a clean Dock must not be rewritten");
    }

    [TestMethod]
    public void RemoveStaleTiles_ReturnsZeroWhenTheDomainCannotBeRead()
    {
        // cfprefsd can refuse the export; that is not worth failing an uninstall over.
        MacDockCleanup.RunCaptureForTests = (_, _) => (false, "");
        MacDockCleanup.RunForTests = (_, _) => throw new AssertFailedException("must not write");

        Assert.AreEqual(0, MacDockCleanup.RemoveStaleTiles());
    }

    [TestMethod]
    public void RemoveStaleTiles_ReturnsZeroOnMalformedXml()
    {
        MacDockCleanup.RunCaptureForTests = (_, _) => (true, "<plist><dict><key>a</key>");
        MacDockCleanup.RunForTests = (_, _) => throw new AssertFailedException("must not write");

        Assert.AreEqual(0, MacDockCleanup.RemoveStaleTiles());
    }

    [TestMethod]
    public void LaunchServices_WithdrawsEachCandidateOnce()
    {
        var seen = new List<string>();
        MacDockCleanup.RunForTests = (file, args) =>
        {
            seen.Add(args[^1]);
            return true;
        };
        MacDockCleanup.HomeForTests = "/Users/qa";

        var cleared = MacDockCleanup.UnregisterFromLaunchServices(
            MacDockCleanup.CandidateBundlePaths("/Applications/Titanium Inspector.app"));

        Assert.IsTrue(cleared);
        CollectionAssert.Contains(seen, "/Applications/Titanium Inspector.app");
        CollectionAssert.Contains(seen, "/Users/qa/.Trash/Titanium Inspector.app");
        CollectionAssert.Contains(seen, "/Volumes/Titanium Inspector/Titanium Inspector.app");
        Assert.AreEqual(seen.Count, seen.Distinct(StringComparer.Ordinal).Count(),
            "a path is withdrawn once, even when two candidates name it");
    }

    [TestMethod]
    public void TrashBundles_IncludeFinderTimestampedRenames()
    {
        // Finder renames a colliding Trash move ("Titanium Inspector 10.13.08 AM.app"), and each
        // rename left its own Launch Services record. Exact-name matching missed all of them.
        var trash = Path.Combine(_root, ".Trash");
        Directory.CreateDirectory(trash);
        foreach (var name in new[]
                 {
                     "Titanium Inspector.app",
                     "Titanium Inspector 10.13.08 AM.app",
                     "TitaniumInspector 10.10.07 AM.app",
                     "Unrelated.app",
                     "Titanium Inspector notes.txt",
                 })
        {
            // A directory named *.app is enough; the match is on the name.
            Directory.CreateDirectory(Path.Combine(trash, name));
        }

        var found = MacDockCleanup.TrashBundlesNamedAfterInspector(trash)
            .Select(Path.GetFileName)
            .ToList();

        CollectionAssert.Contains(found, "Titanium Inspector.app");
        CollectionAssert.Contains(found, "Titanium Inspector 10.13.08 AM.app");
        CollectionAssert.Contains(found, "TitaniumInspector 10.10.07 AM.app");
        CollectionAssert.DoesNotContain(found, "Unrelated.app");
        CollectionAssert.DoesNotContain(found, "Titanium Inspector notes.txt",
            "only bundles are candidates, not files that merely share the prefix");
    }

    [TestMethod]
    public void TrashBundles_MissingTrashYieldsNothing()
    {
        var missing = Path.Combine(_root, "no-such-trash");
        Assert.AreEqual(0, MacDockCleanup.TrashBundlesNamedAfterInspector(missing).Count());
    }

    [TestMethod]
    public void CandidatePaths_IncludeTrashedRenames()
    {
        var trash = Path.Combine(_root, ".Trash");
        Directory.CreateDirectory(Path.Combine(trash, "TitaniumInspector 10.10.07 AM.app"));
        MacDockCleanup.HomeForTests = _root;

        var candidates = MacDockCleanup.CandidateBundlePaths(null).ToList();

        Assert.IsTrue(
            candidates.Any(c => c.EndsWith("TitaniumInspector 10.10.07 AM.app", StringComparison.Ordinal)),
            "a Finder-renamed Trash bundle must be withdrawn too: " + string.Join(", ", candidates));
    }

    [TestMethod]
    public void RemoveAppShortcuts_RestartsTheDockOnlyWhenATileWasRemoved()
    {
        var restarted = 0;
        MacDockCleanup.RunCaptureForTests = (_, _) => (true, DockDomainWithStaleTile());
        MacDockCleanup.RunForTests = (file, args) =>
        {
            if (file.EndsWith("killall", StringComparison.Ordinal) && args[0] == "Dock")
                restarted++;
            return true;
        };

        var result = InvokeRemoveAppShortcuts(null);

        Assert.AreEqual(2, result.Tiles);
        Assert.AreEqual(1, restarted, "the Dock re-reads its tile list only when it is restarted");
    }

    [TestMethod]
    public void RemoveAppShortcuts_SurvivesAnUnreadableDomainAndStillClearsLaunchServices()
    {
        MacDockCleanup.RunCaptureForTests = (_, _) => (false, "");
        var registered = new List<string>();
        MacDockCleanup.RunForTests = (file, args) =>
        {
            if (file.EndsWith("lsregister", StringComparison.Ordinal))
                registered.Add(args[^1]);
            return true;
        };

        var result = InvokeRemoveAppShortcuts("/Applications/Titanium Inspector.app");

        Assert.AreEqual(0, result.Tiles);
        Assert.IsTrue(result.LaunchServices);
        Assert.IsTrue(result.Anything, "a withdrawn registration still counts as cleanup");
        Assert.IsTrue(registered.Count > 1, "every candidate path is withdrawn");
    }

    [TestMethod]
    public void Result_AnythingIsFalseWhenNothingWasRemoved()
    {
        Assert.IsFalse(new MacDockCleanup.Result(0, false).Anything);
        Assert.IsTrue(new MacDockCleanup.Result(1, false).Anything);
        Assert.IsTrue(new MacDockCleanup.Result(0, true).Anything);
    }

    [TestMethod]
    public void Report_SaysWhatHappened()
    {
        var lines = new List<string>();
        MacDockCleanup.Report(new MacDockCleanup.Result(2, true), lines.Add);

        var text = string.Join(" | ", lines);
        StringAssert.Contains(text, "Removed 2 Dock shortcut(s)");
        StringAssert.Contains(text, "Launch Services");
    }

    [TestMethod]
    public void Report_SaysSoWhenNothingWasFound()
    {
        var lines = new List<string>();
        MacDockCleanup.Report(new MacDockCleanup.Result(0, false), lines.Add);

        StringAssert.Contains(string.Join(" | ", lines), "No Dock shortcut was found");
    }

    [TestMethod]
    public void Run_IsANoOpOffMacOs()
    {
        if (OperatingSystem.IsMacOS())
            Assert.Inconclusive("This covers the non-macOS refusal.");

        var lines = new List<string>();
        Assert.AreEqual(0, MacDockCleanup.Run(lines.Add));
        StringAssert.Contains(string.Join(" | ", lines), "macOS");
    }

    [TestMethod]
    public void RemoveStaleTiles_IgnoresNonXmlAndNonArrayLists()
    {
        MacDockCleanup.RunForTests = (_, _) => throw new AssertFailedException("must not write");
        MacDockCleanup.RunCaptureForTests = (_, _) => (true, "this is not a plist");
        Assert.AreEqual(0, MacDockCleanup.RemoveStaleTiles());

        MacDockCleanup.RunCaptureForTests = (_, _) => (true, """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>persistent-apps</key>
                <string>not-an-array</string>
                <key>recent-apps</key>
                <integer>1</integer>
            </dict>
            </plist>
            """);
        Assert.AreEqual(0, MacDockCleanup.RemoveStaleTiles());
    }

    [TestMethod]
    public void UnregisterFromLaunchServices_EmptyOrFailedRuns_ClearNothing()
    {
        var calls = 0;
        MacDockCleanup.RunForTests = (_, _) =>
        {
            calls++;
            return false;
        };

        Assert.IsFalse(MacDockCleanup.UnregisterFromLaunchServices([]));
        Assert.IsFalse(MacDockCleanup.UnregisterFromLaunchServices(["", "   "]));
        Assert.AreEqual(0, calls);

        Assert.IsFalse(MacDockCleanup.UnregisterFromLaunchServices(
            ["/Applications/Titanium Inspector.app"]));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void RealCommandSeams_ReturnFalseWhenTheToolIsMissingOrExitsNonZero()
    {
        var missing = Path.Combine(_root, "no-such-tool");
        var (captured, stdout) = MacDockCleanup.DefaultRunCapture(missing, []);
        Assert.IsFalse(captured);
        Assert.AreEqual(string.Empty, stdout);
        Assert.IsFalse(MacDockCleanup.DefaultRunQuiet(missing, []));

        var (tool, args) = FailingShell();
        Assert.IsFalse(MacDockCleanup.DefaultRunQuiet(tool, args));
        var (again, text) = MacDockCleanup.DefaultRunCapture(tool, args);
        Assert.IsFalse(again);
        Assert.AreEqual(string.Empty, text.Trim());
    }

    [TestMethod]
    public void CandidatePaths_UnreadableTrash_AddsNoEnumeratedBundles()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var trash = Path.Combine(home, ".Trash");
        try
        {
            MakeUnreadableTrash(home, trash);
            Assert.IsTrue(Directory.Exists(trash));
            Assert.IsTrue(TrashEnumerationFails(trash));

            MacDockCleanup.HomeForTests = home;
            var candidates = MacDockCleanup.CandidateBundlePaths(null).ToList();
            Assert.AreEqual(MacDockCleanup.BundleFileNames.Count * 2, candidates.Count);
        }
        finally
        {
            RestoreTrash(trash);
        }
    }

    private static (string Tool, string[] Args) FailingShell()
    {
        if (OperatingSystem.IsWindows())
            return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "exit 1"]);

        return ("/bin/sh", ["-c", "exit 1"]);
    }

    private static void MakeUnreadableTrash(string home, string trash)
    {
        if (OperatingSystem.IsWindows())
        {
            var missing = Path.Combine(home, "missing-trash-target");
            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("mklink");
            info.ArgumentList.Add("/J");
            info.ArgumentList.Add(trash);
            info.ArgumentList.Add(missing);
            using var process = Process.Start(info);
            Assert.IsNotNull(process);
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.IsTrue(process.WaitForExit(5_000));
            Assert.AreEqual(0, process.ExitCode, stdout + stderr);
            return;
        }

        Directory.CreateDirectory(trash);
        File.SetUnixFileMode(trash, UnixFileMode.None);
    }

    private static void RestoreTrash(string trash)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(trash))
            return;

        File.SetUnixFileMode(
            trash,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static bool TrashEnumerationFails(string trash)
    {
        try
        {
            _ = Directory.GetDirectories(trash);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Calls the macOS-only entry point without tripping the platform analyzer: the whole method is
    /// a seam-driven call that never reaches a real system call in this test.
    /// </summary>
    private static MacDockCleanup.Result InvokeRemoveAppShortcuts(string? bundlePath)
    {
#pragma warning disable CA1416 // Seams replace every system call; nothing touches a real Dock.
        return MacDockCleanup.RemoveAppShortcuts(bundlePath);
#pragma warning restore CA1416
    }
}
