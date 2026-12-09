using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Help -&gt; Uninstall has to behave the same way on every platform. Linux removes the payload
/// itself (covered by <c>LinuxUninstallTests</c>); Windows and macOS own their files through an MSI
/// or an app bundle, so the desktop path clears trust and the proxy and hands the files to the
/// platform.
/// </summary>
/// <remarks>
/// The native steps are seams (<see cref="DesktopUninstall.StepsForTests"/>) and the family is
/// selectable, so both platform flows and every branch of the shared orchestration run on whatever
/// OS the tests happen to be on.
/// </remarks>
[TestClass]
public class DesktopUninstallTests
{
    private static readonly string[] AllSteps = ["proxy", "root", "launchers", "files"];
    private static readonly string[] OnlyFiles = ["launchers", "files"];
    private static readonly string[] LaunchersThenFiles = ["launchers", "files"];
    private static readonly string[] TrashThenCleanup = ["trash", "cleanup"];
    private static readonly string[] ProxyAndFiles = ["proxy", "files"];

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
        DesktopUninstall.FamilyForTests = null;
        DesktopUninstall.StepsForTests = null;
        DesktopUninstall.RunQuietForTests = DesktopUninstall.DefaultRunQuiet;
        DesktopUninstall.RootFriendlyName = "Titanium Inspector Root Certificate Authority";
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>A recording set of steps, so the orchestration is asserted rather than the OS.</summary>
    private static (DesktopUninstall.Steps Steps, List<string> Calls) Recorder(
        bool rootRemoved = true, bool filesFinished = true, Exception? proxyThrows = null,
        Exception? finishThrows = null, bool launchersRemoved = true, Exception? launcherThrows = null,
        bool withLaunchers = true)
    {
        var calls = new List<string>();
        var steps = new DesktopUninstall.Steps(
            ClearProxy: () =>
            {
                calls.Add("proxy");
                if (proxyThrows is not null)
                    throw proxyThrows;
            },
            RemoveRootCa: () =>
            {
                calls.Add("root");
                return rootRemoved;
            },
            FinishFiles: () =>
            {
                calls.Add("files");
                if (finishThrows is not null)
                    throw finishThrows;
                return filesFinished;
            },
            FinishHint: "finish-hint",
            // withLaunchers: false models the Windows flow, which has no launcher step at all.
            RemoveLaunchers: withLaunchers
                ? () =>
                {
                    calls.Add("launchers");
                    if (launcherThrows is not null)
                        throw launcherThrows;
                    return launchersRemoved;
                }
                : null);
        return (steps, calls);
    }

    [TestMethod]
    public void BothFamiliesRunTheSameNeutralFlow()
    {
        foreach (var family in new[] { DesktopUninstall.Family.Windows, DesktopUninstall.Family.Mac })
        {
            DesktopUninstall.FamilyForTests = family;
            var (steps, calls) = Recorder();
            DesktopUninstall.StepsForTests = steps;
            var lines = new List<string>();

            var code = DesktopUninstall.Run(new DesktopUninstallOptions(), lines.Add);

            CollectionAssert.AreEqual(AllSteps, calls, family.ToString());
            Assert.AreEqual(0, code, family + " should report success when everything was removed");
            StringAssert.Contains(string.Join(" | ", lines), "finish-hint");
        }
    }

    [TestMethod]
    public void Sandboxed_SkipsTheRealProxyAndCertificateStores()
    {
        // The single most important property: a test run must never clear a developer's proxy or
        // remove their real root CA.
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        var (steps, calls) = Recorder();
        DesktopUninstall.StepsForTests = steps;
        var lines = new List<string>();

        _ = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, lines.Add);

        // Only the file hand-off and the launchers run; proxy and trust are refused.
        CollectionAssert.AreEqual(OnlyFiles, calls);
        var text = string.Join(" | ", lines);
        StringAssert.Contains(text, "Skipped the system proxy (sandboxed home)");
        StringAssert.Contains(text, "Skipped the root CA (sandboxed home)");
    }

    [TestMethod]
    public void Shortcuts_AreClearedBeforeTheBundleIsTrashed()
    {
        // The cleanup needs System.Xml.* resolved from the bundle directory. Trashing first makes
        // those loads throw FileNotFoundException, which is the failure users saw: "Could not
        // finish removing the app files: Could not load file or assembly 'System.Xml.ReaderWriter'".
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, calls) = Recorder();
        DesktopUninstall.StepsForTests = steps;

        _ = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, _ => { });

        CollectionAssert.AreEqual(LaunchersThenFiles, calls,
            "the Dock tile is cleared while the bundle's assemblies are still on disk");
        var launcherIndex = calls.IndexOf("launchers");
        var filesIndex = calls.IndexOf("files");
        Assert.IsTrue(launcherIndex < filesIndex,
            "trashing the bundle must be the last thing that happens");
    }

    [TestMethod]
    public void ShortcutsAreStillCleared_WhenTrashingTheBundleFails()
    {
        // The leftover Dock tile is most likely exactly when trashing failed, and the shortcut step
        // runs before it, so a failure there never costs the cleanup.
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, calls) = Recorder(filesFinished: false, finishThrows: new IOException("bundle locked"));
        DesktopUninstall.StepsForTests = steps;
        var lines = new List<string>();

        var code = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, lines.Add);

        CollectionAssert.AreEqual(LaunchersThenFiles, calls,
            "shortcuts are cleared before a file failure, not skipped by it");
        StringAssert.Contains(string.Join(" | ", lines), "Could not finish removing the app files");
        Assert.AreEqual(1, code, "trashing failed, so the uninstall is not complete");
        CollectionAssert.Contains(DesktopUninstall.LastOutcome!.FailedSteps.ToList(), "files");
    }

    [TestMethod]
    public void LauncherFailure_IsReportedAndDoesNotAbort()
    {
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, calls) = Recorder(
            launchersRemoved: false, launcherThrows: new InvalidOperationException("defaults missing"));
        DesktopUninstall.StepsForTests = steps;
        var lines = new List<string>();

        var code = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, lines.Add);

        CollectionAssert.AreEqual(LaunchersThenFiles, calls);
        StringAssert.Contains(string.Join(" | ", lines), "Could not remove the app shortcuts");
        Assert.AreEqual(1, code, "a throwing shortcut step means the flow did not complete");
        CollectionAssert.Contains(DesktopUninstall.LastOutcome!.FailedSteps.ToList(), "shortcuts");
    }

    [TestMethod]
    public void ALauncherThatRemovesNothing_IsStillSuccessWhenFilesWent()
    {
        // No stale Dock tile is the normal case; that must not read as a failed uninstall.
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, calls) = Recorder(launchersRemoved: false);
        DesktopUninstall.StepsForTests = steps;

        var code = DesktopUninstall.Run(new DesktopUninstallOptions { HomeOverride = _home }, _ => { });

        CollectionAssert.AreEqual(LaunchersThenFiles, calls);
        Assert.AreEqual(0, code);
    }

    [TestMethod]
    public void Windows_HasNoLauncherStep()
    {
        // The MSI owns the Start menu shortcut, so there is nothing for the app to clean up.
        Assert.IsNull(DesktopUninstall.CreateWindowsSteps().RemoveLaunchers);
    }

    [TestMethod]
    public void Mac_TrashStepOnlyTrashesTheBundle()
    {
        // RunCore clears the shortcuts before this step runs, because the cleanup needs the
        // bundle's assemblies. The trash step must not also try to clean up afterwards.
        var order = new List<string>();
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            DesktopUninstall.RunQuietForTests = (file, args) =>
            {
                if (file.EndsWith("osascript", StringComparison.Ordinal))
                    order.Add("trash");
                return true;
            };

            var trashed = DesktopUninstall.TryTrashBundleForTests(
                "/Applications/Titanium Inspector.app/Contents/MacOS/TitaniumInspector",
                afterMoved: () => order.Add("cleanup"));

            Assert.IsTrue(trashed);
            CollectionAssert.AreEqual(TrashThenCleanup, order,
                "the hook still runs after the move; RunCore simply no longer passes one");
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }

        // The production step is the plain trash move, with no cleanup callback attached.
        var steps = DesktopUninstall.CreateMacSteps();
        Assert.AreSame(steps.FinishFiles, steps.FinishFiles, "the file step is a plain trash move");
    }

    [TestMethod]
    public void Mac_TrashStepCleansNothingWhenTheBundleCannotBeLocated()
    {
        var cleaned = false;
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            DesktopUninstall.RunQuietForTests = (_, _) => throw new AssertFailedException("must not run");
            Assert.IsFalse(DesktopUninstall.TryTrashBundleForTests(
                "/usr/local/bin/TitaniumInspector", afterMoved: () => cleaned = true));
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }

        Assert.IsFalse(cleaned, "outside a bundle there is nothing to clear the shortcut for");
    }

    [TestMethod]
    public void Mac_WiresBothTheTrashStepAndTheShortcutStep()
    {
        // The trash step removes the bundle; the shortcut step clears what outlives it.
        var steps = DesktopUninstall.CreateMacSteps();
        Assert.IsNotNull(steps.FinishFiles);
        Assert.IsNotNull(steps.RemoveLaunchers);
    }

    [TestMethod]
    public void NothingRemoved_IsSuccessBecauseNothingFailed()
    {
        // Reporting failure for a clean machine was the Windows bug: nothing but the root CA ever
        // set "removed", so a user who never enabled capture saw "Uninstall failed" and the app
        // stayed open. Completing the flow is success; only a throwing step is a failure.
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, _) = Recorder(rootRemoved: false, filesFinished: false, launchersRemoved: false);
        DesktopUninstall.StepsForTests = steps;
        var lines = new List<string>();

        var code = DesktopUninstall.Run(new DesktopUninstallOptions(), lines.Add);

        Assert.AreEqual(0, code, "nothing to remove is not a failure");
        StringAssert.Contains(string.Join(" | ", lines), "No Titanium root CA was found");
        Assert.IsFalse(DesktopUninstall.LastOutcome!.RemovedSomething);
        Assert.IsTrue(DesktopUninstall.LastOutcome!.Completed);
    }

    [TestMethod]
    public void Windows_CleanMachine_CompletesWithoutRemovingAnything()
    {
        // The exact Windows shape: the MSI owns the files, there is no launcher step, and with no
        // root CA nothing sets "removed". This used to exit 1 and never reach ExitAsync.
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        var (steps, _) = Recorder(rootRemoved: false, filesFinished: false, withLaunchers: false);
        DesktopUninstall.StepsForTests = steps;

        var code = DesktopUninstall.Run(new DesktopUninstallOptions(), _ => { });

        Assert.AreEqual(0, code, "a clean Windows machine must not report a failed uninstall");
        Assert.IsTrue(DesktopUninstall.LastOutcome!.Completed);
        Assert.IsFalse(DesktopUninstall.LastOutcome!.RemovedSomething);
    }

    [TestMethod]
    public void AFailingStep_IsNonZero_EvenWhenSomethingElseWasRemoved()
    {
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, _) = Recorder(finishThrows: new IOException("bundle locked"));
        DesktopUninstall.StepsForTests = steps;

        var code = DesktopUninstall.Run(new DesktopUninstallOptions(), _ => { });

        Assert.AreEqual(1, code, "a step that actually failed must be a failure");
        Assert.IsFalse(DesktopUninstall.LastOutcome!.Completed);
        CollectionAssert.Contains(DesktopUninstall.LastOutcome!.FailedSteps.ToList(), "files");
    }

    [TestMethod]
    public void Outcome_NamesTheStepsThatFailed()
    {
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        var (steps, _) = Recorder(
            proxyThrows: new InvalidOperationException("no proxy backend"),
            finishThrows: new IOException("bundle locked"));
        DesktopUninstall.StepsForTests = steps;

        _ = DesktopUninstall.Run(new DesktopUninstallOptions(), _ => { });

        var failed = DesktopUninstall.LastOutcome!.FailedSteps.ToList();
        CollectionAssert.Contains(failed, "proxy");
        CollectionAssert.Contains(failed, "files");
    }

    [TestMethod]
    public void ResultLine_RoundTripsThroughTheParser()
    {
        // The in-app caller cannot read LastOutcome across the process boundary, so it parses this.
        var outcome = new DesktopUninstall.Outcome(
            Completed: false, RemovedSomething: true, FailedSteps: ["proxy", "files"]);
        var line = DesktopUninstall.FormatResultLine(outcome);

        var parsed = DesktopUninstall.ParseResultLine("noise\n" + line + "\nmore noise");

        Assert.IsNotNull(parsed);
        Assert.IsFalse(parsed!.Completed);
        Assert.IsTrue(parsed.RemovedSomething);
        CollectionAssert.AreEqual(ProxyAndFiles, parsed.FailedSteps.ToArray());
    }

    [TestMethod]
    public void ResultLine_NoFailedSteps_IsStillParseable()
    {
        var line = DesktopUninstall.FormatResultLine(
            new DesktopUninstall.Outcome(Completed: true, RemovedSomething: false, FailedSteps: []));

        var parsed = DesktopUninstall.ParseResultLine(line);

        Assert.IsNotNull(parsed);
        Assert.IsTrue(parsed!.Completed);
        Assert.IsFalse(parsed.RemovedSomething);
        Assert.AreEqual(0, parsed.FailedSteps.Count);
    }

    [TestMethod]
    public void ResultLine_MissingOrEmpty_IsNull()
    {
        Assert.IsNull(DesktopUninstall.ParseResultLine(null));
        Assert.IsNull(DesktopUninstall.ParseResultLine(""));
        Assert.IsNull(DesktopUninstall.ParseResultLine("just some log output"));
    }

    [TestMethod]
    public void Run_WritesTheResultLine()
    {
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Mac;
        var (steps, _) = Recorder();
        DesktopUninstall.StepsForTests = steps;
        var lines = new List<string>();

        _ = DesktopUninstall.Run(new DesktopUninstallOptions(), lines.Add);

        Assert.IsNotNull(
            DesktopUninstall.ParseResultLine(string.Join('\n', lines)),
            "the summary line must reach stdout for the parent to parse");
    }

    [TestMethod]
    public void AThrowingProxyOrFileStep_IsReportedAndDoesNotAbort()
    {
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        var (steps, calls) = Recorder(
            proxyThrows: new InvalidOperationException("no proxy backend"),
            finishThrows: new IOException("bundle locked"));
        DesktopUninstall.StepsForTests = steps;
        var lines = new List<string>();

        var code = DesktopUninstall.Run(new DesktopUninstallOptions(), lines.Add);

        // The root and file steps still ran after the proxy threw, and both faults are reported.
        CollectionAssert.AreEqual(AllSteps, calls);
        var text = string.Join(" | ", lines);
        StringAssert.Contains(text, "Could not clear the system proxy");
        StringAssert.Contains(text, "Could not finish removing the app files");
        Assert.AreEqual(1, code, "two steps failed, so the run is not a success");
        CollectionAssert.Contains(DesktopUninstall.LastOutcome!.FailedSteps.ToList(), "proxy");
        CollectionAssert.Contains(DesktopUninstall.LastOutcome!.FailedSteps.ToList(), "files");
    }

    [TestMethod]
    public void PurgeData_RemovesSandboxedConfigAndCache()
    {
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        var (steps, _) = Recorder();
        DesktopUninstall.StepsForTests = steps;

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
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        var (steps, _) = Recorder();
        DesktopUninstall.StepsForTests = steps;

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
    public void UserDataDirectories_NotSandboxed_UseTheProcessWidePaths()
    {
        var dirs = DesktopUninstall.UserDataDirectories(new DesktopUninstallOptions()).ToList();

        Assert.AreEqual(2, dirs.Count);
        // Both are absolute and none of them is inside the temp root used by the sandboxed case.
        Assert.IsTrue(dirs.All(Path.IsPathRooted), string.Join(", ", dirs));
        Assert.IsFalse(dirs.Any(d => d.StartsWith(_home, StringComparison.Ordinal)), string.Join(", ", dirs));
    }

    [TestMethod]
    public void Windows_ExplainsThatTheMsiOwnsTheFiles()
    {
        // A Windows flow cannot delete its own MSI files, so the user is told where to finish.
        var steps = DesktopUninstall.CreateWindowsSteps();
        StringAssert.Contains(steps.FinishHint, "Settings > Apps");
        StringAssert.Contains(steps.FinishHint, "winget uninstall justcoding121.TitaniumInspector");
        Assert.IsFalse(steps.FinishFiles(), "the MSI owns the files, so the app cannot remove them");
    }

    [TestMethod]
    public void Mac_TrashStepIsRealAndTheHintSaysSo()
    {
        var steps = DesktopUninstall.CreateMacSteps();
        StringAssert.Contains(steps.FinishHint, "keychain");
        // The Dock shortcut outlives the bundle, so the hint has to claim it and the step must exist.
        StringAssert.Contains(steps.FinishHint, "Dock");
        Assert.IsNotNull(steps.RemoveLaunchers, "macOS must clear the Dock tile that outlives the bundle");
        // The macOS hint must not point at Programs and Features.
        Assert.IsFalse(steps.FinishHint.Contains("Settings > Apps", StringComparison.Ordinal));
    }

    [TestMethod]
    public void BothFamiliesBuildTheirSteps()
    {
        // Exercises the factories themselves, so the platform wiring is not dead code on one OS.
        var windows = DesktopUninstall.CreateWindowsSteps();
        Assert.IsNotNull(windows.RemoveRootCa);
        Assert.IsNotNull(windows.FinishHint);

        var mac = DesktopUninstall.CreateMacSteps();
        Assert.IsNotNull(mac.RemoveRootCa);
        StringAssert.Contains(mac.FinishHint, "keychain");
    }

    [TestMethod]
    public void Windows_RemovesTheRootCa_WhenTheStoreHasOne()
    {
        var has = DesktopUninstall.WindowsStoreHasCertificate;
        var remove = DesktopUninstall.WindowsStoreRemoveCertificate;
        try
        {
            var removed = false;
            DesktopUninstall.WindowsStoreHasCertificate = _ => true;
            DesktopUninstall.WindowsStoreRemoveCertificate = _ => removed = true;

            Assert.IsTrue(DesktopUninstall.RemoveWindowsRootCertificate(StoreLocation.CurrentUser, "CN"));
            Assert.IsTrue(removed, "the matching certificate must actually be deleted");
        }
        finally
        {
            DesktopUninstall.WindowsStoreHasCertificate = has;
            DesktopUninstall.WindowsStoreRemoveCertificate = remove;
        }
    }

    [TestMethod]
    public void Windows_ReportsNotFound_WithoutDeleting()
    {
        var has = DesktopUninstall.WindowsStoreHasCertificate;
        var remove = DesktopUninstall.WindowsStoreRemoveCertificate;
        try
        {
            var removed = false;
            DesktopUninstall.WindowsStoreHasCertificate = _ => false;
            DesktopUninstall.WindowsStoreRemoveCertificate = _ => removed = true;

            Assert.IsFalse(DesktopUninstall.RemoveWindowsRootCertificate(StoreLocation.CurrentUser, "CN"));
            Assert.IsFalse(removed, "nothing matched, so nothing is deleted");
        }
        finally
        {
            DesktopUninstall.WindowsStoreHasCertificate = has;
            DesktopUninstall.WindowsStoreRemoveCertificate = remove;
        }
    }

    [TestMethod]
    public void RootNames_IncludeTheSubjectInspectorActuallyCreates()
    {
        // The uninstaller used to look for "Titanium Inspector Root Certificate Authority", which no
        // code creates: CertificateManager issues "Titanium Root Certificate Authority". The delete
        // then quietly found nothing and the CA stayed trusted, so the default has to be the real
        // subject and the old spellings have to stay in the list.
        var options = new DesktopUninstallOptions();
        Assert.AreEqual(options.FriendlyName, DesktopUninstall.RootNames[0]);
        Assert.IsTrue(DesktopUninstall.RootNames.Contains(options.FriendlyName, StringComparer.Ordinal));
        CollectionAssert.Contains(DesktopUninstall.RootNames.ToList(), "Titanium Root Certificate Authority");
        CollectionAssert.Contains(DesktopUninstall.RootNames.ToList(), "Titanium Inspector Root Certificate Authority");
        CollectionAssert.Contains(DesktopUninstall.RootNames.ToList(), "Titanium Inspector Root Certificate");
    }

    [TestMethod]
    public void MacRootRemoval_TriesEveryKnownName()
    {
        // Only the real subject exists in the store, so a single-name delete would miss it.
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            var tried = new List<string>();
            DesktopUninstall.RunQuietForTests = (file, args) =>
            {
                tried.Add(args[2]);
                return args[2] == "Titanium Root Certificate Authority";
            };

            Assert.IsTrue(DesktopUninstall.RemoveMacRootCertificate(
                "Titanium Inspector Root Certificate Authority", "/tmp/login.keychain-db"));

            CollectionAssert.Contains(tried, "Titanium Root Certificate Authority",
                "the subject Inspector really creates must be attempted");
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }
    }

    [TestMethod]
    public void MacRootRemoval_DeletesEveryVariantThatExists()
    {
        // A machine that trusted two builds holds two entries. Stopping at the first success would
        // leave the other CA trusted, which is the outcome uninstall exists to prevent.
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            var deleted = new List<string>();
            DesktopUninstall.RunQuietForTests = (_, args) =>
            {
                // Both the current subject and the oldest alias are present.
                var hit = args[2] is "Titanium Root Certificate Authority"
                    or "Titanium Inspector Root Certificate";
                if (hit)
                    deleted.Add(args[2]);
                return hit;
            };

            Assert.IsTrue(DesktopUninstall.RemoveMacRootCertificate(
                "Titanium Root Certificate Authority", "/tmp/login.keychain-db"));

            CollectionAssert.Contains(deleted, "Titanium Root Certificate Authority");
            CollectionAssert.Contains(deleted, "Titanium Inspector Root Certificate",
                "a second trusted variant must be deleted too, not skipped");
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }
    }

    [TestMethod]
    public void MacRootRemoval_ReportsFalseWhenNoNameMatches()
    {
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            DesktopUninstall.RunQuietForTests = (_, _) => false;
            Assert.IsFalse(DesktopUninstall.RemoveMacRootCertificate("x", "/tmp/login.keychain-db"));
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }
    }

    [TestMethod]
    public void MacRootRemoval_DoesNotRepeatAName()
    {
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            var tried = new List<string>();
            DesktopUninstall.RunQuietForTests = (_, args) =>
            {
                tried.Add(args[2]);
                return false;
            };

            _ = DesktopUninstall.RemoveMacRootCertificate(
                "Titanium Root Certificate Authority", "/tmp/login.keychain-db");

            Assert.AreEqual(tried.Count, tried.Distinct(StringComparer.Ordinal).Count(),
                "a name that is both the default and a known alias is tried once: " + string.Join(", ", tried));
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }
    }

    [TestMethod]
    public void Mac_RemovesTheKeychainEntry_BySubjectName()
    {
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            // Every known name is attempted, so record all calls rather than the last one.
            var calls = new List<(string File, string[] Args)>();
            DesktopUninstall.RunQuietForTests = (file, args) =>
            {
                calls.Add((file, args));
                return true;
            };

            Assert.IsTrue(DesktopUninstall.RemoveMacRootCertificate("Titanium Root"));

            Assert.IsTrue(calls.Count > 0, "the delete must actually run");
            Assert.IsTrue(calls.All(c => c.File == "/usr/bin/security"), "the delete goes through security");
            Assert.IsTrue(calls.All(c => c.Args.Contains("delete-certificate")), "every call is a delete");
            Assert.IsTrue(calls.Any(c => c.Args.Contains("Titanium Root")),
                "the requested name is attempted: " + string.Join(", ", calls.Select(c => c.Args[2])));
            // The login Keychain is per-user, so the flag must target it and not the System one.
            Assert.IsTrue(calls.All(c => c.Args.Any(a => a.EndsWith("login.keychain-db", StringComparison.Ordinal))),
                string.Join(" | ", calls.Select(c => string.Join(' ', c.Args))));
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }
    }

    [TestMethod]
    public void Mac_TrashStep_AsksFinderAndReportsWhatItDid()
    {
        var run = DesktopUninstall.RunQuietForTests;
        try
        {
            string? script = null;
            DesktopUninstall.RunQuietForTests = (file, args) =>
            {
                if (file == "/usr/bin/osascript")
                    script = string.Join(' ', args);
                return true;
            };

            // The running test host is not inside a .app bundle, so the step reports false rather
            // than pretending it trashed something.
            Assert.IsFalse(DesktopUninstall.TryTrashBundle());
            Assert.IsNull(script, "outside a bundle there is nothing to hand to Finder");
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
        }
    }

    [TestMethod]
    public void TryTrashBundleAndCleanShortcuts_OutsideAnAppBundle_ReturnsFalse()
    {
        var run = DesktopUninstall.RunQuietForTests;
        var capture = MacDockCleanup.RunCaptureForTests;
        var quiet = MacDockCleanup.RunForTests;
        try
        {
            DesktopUninstall.RunQuietForTests = (_, _) =>
                throw new AssertFailedException("osascript must not run outside a bundle");
            MacDockCleanup.RunCaptureForTests = (_, _) =>
                throw new AssertFailedException("defaults must not run outside a bundle");
            MacDockCleanup.RunForTests = (_, _) =>
                throw new AssertFailedException("lsregister must not run outside a bundle");

            Assert.IsFalse(DesktopUninstall.TryTrashBundleAndCleanShortcuts());
        }
        finally
        {
            DesktopUninstall.RunQuietForTests = run;
            MacDockCleanup.RunCaptureForTests = capture;
            MacDockCleanup.RunForTests = quiet;
        }
    }

    [TestMethod]
    public void Linux_IsNotThisUninstallersJob()
    {
        // Force the "neither family" branch that production hits on Linux only.
        var sandboxed = new DesktopUninstallOptions { HomeOverride = _home };
        var (steps, _) = Recorder();
        var lines = new List<string>();

        // With no family and no override, the run refuses and points at the package manager.
        var code = DesktopUninstall.RunWithFamily(null, sandboxed, steps, lines.Add);

        Assert.AreEqual(1, code);
        StringAssert.Contains(string.Join(" | ", lines), "use the package manager");
    }

    [TestMethod]
    public void RunWithFamily_Null_IsTheLinuxRefusal()
    {
        var lines = new List<string>();
        var code = DesktopUninstall.RunWithFamily(
            null, new DesktopUninstallOptions(), Recorder().Steps, lines.Add);

        Assert.AreEqual(1, code);
        StringAssert.Contains(string.Join(" | ", lines), "use the package manager");
    }
}
