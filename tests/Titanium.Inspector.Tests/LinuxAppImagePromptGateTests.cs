using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
///     Covers when the AppImage install prompt is offered. The post-install case regressed once:
///     a completed install records <c>LinuxAppImageInstallPromptDismissed = false</c> so future
///     upgrades stay offerable, and the old gate read that flag first, so the next launch found the
///     copy it had just written, compared equal, and asked whether to open it instead.
/// </summary>
[TestClass]
[DoNotParallelize] // mutates process-wide statics (HomeForTests / env vars)
// These exercise a Linux-only API on every CI OS, as LinuxAppRelocationPathTests does.
#pragma warning disable CA1416
public sealed class LinuxAppImagePromptGateTests
{
    private string _home = "";

    [TestInitialize]
    public void Setup()
    {
        _home = Path.Combine(Path.GetTempPath(), "ti-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        LinuxAppRelocation.HomeForTests = _home;
        LinuxAppRelocation.TreatAsLinuxForTests = true;
        // "Pretend no package is installed": without this the gate short-circuits on IsPackageInstallPresent,
        // which probes the real /opt path and would make these tests depend on the host.
        Environment.SetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv, "");
    }

    [TestCleanup]
    public void Cleanup()
    {
        LinuxAppRelocation.HomeForTests = null;
        LinuxAppRelocation.TreatAsLinuxForTests = false;
        Environment.SetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv, null);
        Environment.SetEnvironmentVariable("APPIMAGE", null);
        try { Directory.Delete(_home, recursive: true); } catch { /* best-effort */ }
    }

    private void BeAnAppImage()
    {
        var image = Path.Combine(_home, "TitaniumInspector.AppImage");
        File.WriteAllText(image, "image");
        Environment.SetEnvironmentVariable("APPIMAGE", image);
    }

    /// <summary>Installs a copy whose reported version equals the running one.</summary>
    private static void InstallCopyOfRunningVersion()
    {
        var dir = LinuxAppRelocation.DefaultInstallDir();
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, LinuxAppRelocation.ExeName);
        File.WriteAllText(exe, "stub");
        // ReadInstalledVersion falls back to the sibling dll's file version; writing neither
        // version resource leaves it null, which DecideRelocateAction treats as OpenExisting.
    }

    [TestMethod]
    public void AfterInstallingTheSameVersion_DoesNotPrompt()
    {
        BeAnAppImage();
        InstallCopyOfRunningVersion();

        // Exactly what MainWindowViewModel records after a successful install.
        var settings = new InspectorSettings { LinuxAppImageInstallPromptDismissed = false };

        Assert.AreEqual(
            LinuxRelocateAction.OpenExisting,
            LinuxAppRelocation.DecideRelocateAction(),
            "an installed equal-version copy must read as OpenExisting");
        Assert.IsFalse(
            LinuxAppRelocation.ShouldOfferInstall(settings),
            "the post-install launch must not ask to open the copy it just installed");
    }

    [TestMethod]
    public void NewerAppImage_StillPromptsToUpdate()
    {
        BeAnAppImage();
        InstallCopyOfRunningVersion();

        var settings = new InspectorSettings { LinuxAppImageInstallPromptDismissed = true };
        var decision = LinuxAppRelocation.DecideRelocateAction(
            runningVersion: new Version(9, 0, 0),
            installedVersion: new Version(8, 0, 0));

        Assert.AreEqual(LinuxRelocateAction.Replace, decision, "a newer AppImage is the upgrade path");
    }

    [TestMethod]
    public void FreshAppImage_NotDismissed_Prompts()
    {
        BeAnAppImage();

        // DecideRelocateAction reads DefaultInstallDir(); HomeForTests points it at the temp home,
        // which is empty, so this is a genuine first-run state.
        Assert.IsFalse(
            System.IO.Directory.Exists(LinuxAppRelocation.DefaultInstallDir()),
            "a fresh home must have no installed copy");
        Assert.AreEqual(LinuxRelocateAction.Install, LinuxAppRelocation.DecideRelocateAction());
        Assert.IsTrue(LinuxAppRelocation.ShouldOfferInstall(new InspectorSettings()));
    }

    [TestMethod]
    public void FreshAppImage_Dismissed_DoesNotPrompt()
    {
        BeAnAppImage();

        Assert.IsFalse(
            LinuxAppRelocation.ShouldOfferInstall(
                new InspectorSettings { LinuxAppImageInstallPromptDismissed = true }),
            "\"Not now\" must stick");
    }

    [TestMethod]
    public void NotAnAppImage_NeverPrompts()
    {
        Environment.SetEnvironmentVariable("APPIMAGE", null);

        Assert.IsFalse(LinuxAppRelocation.ShouldOfferInstall(new InspectorSettings()));
    }
}
