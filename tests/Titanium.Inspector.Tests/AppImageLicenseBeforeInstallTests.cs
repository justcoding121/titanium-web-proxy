using Avalonia.Controls;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

// LinuxAppRelocation.DefaultInstallDir is Linux-only; these tests run on every CI OS.
#pragma warning disable CA1416

/// <summary>
///     An AppImage install copies the app into the home folder. The license makes agreement a
///     condition of use, so Accept/Decline has to come before that copy. Decline must leave nothing behind.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class AppImageLicenseBeforeInstallTests
{
    private string _home = "";
    private string _settingsPath = "";
    private SettingsService _settings = null!;

    [TestInitialize]
    public void Setup()
    {
        _home = Path.Combine(Path.GetTempPath(), "ti-lic-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        _settingsPath = Path.Combine(_home, "settings.json");
        LinuxAppRelocation.HomeForTests = _home;
        LinuxAppRelocation.TreatAsLinuxForTests = true;
        Environment.SetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv, "");
        Environment.SetEnvironmentVariable("TITANIUM_INSPECTOR_SKIP_AUTO_MAINWINDOW", "1");
        var image = Path.Combine(_home, "TitaniumInspector.AppImage");
        File.WriteAllText(image, "image");
        Environment.SetEnvironmentVariable("APPIMAGE", image);
    }

    [TestCleanup]
    public void Cleanup()
    {
        MainWindowViewModel.MainWindowForTests = null;
        SimpleConfirmDialog.AnswerForTests = null;
        LinuxAppRelocation.HomeForTests = null;
        LinuxAppRelocation.TreatAsLinuxForTests = false;
        Environment.SetEnvironmentVariable(LinuxAppRelocation.PackageExecutableOverrideEnv, null);
        Environment.SetEnvironmentVariable("APPIMAGE", null);
        try { Directory.Delete(_home, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public async Task Decline_ExitsBeforeTheLocalInstallPrompt()
    {
        using var session = HeadlessSession.Start(typeof(InspectorDispatcherCoverageBootstrap));
        await session.Dispatch(async () =>
        {
            var dialogs = new ScriptedInspectorDialogs { LicenseTermsResult = false };
            var installShown = false;
            SimpleConfirmDialog.AnswerForTests = _ =>
            {
                installShown = true;
                return (false, false);
            };

            var vm = Create(dialogs);
            var owner = new Window();
            MainWindowViewModel.MainWindowForTests = () => owner;
            try
            {
                var outcome = await vm.RunStartupPromptsAsync();

                Assert.AreEqual(StartupPromptOutcome.Declined, outcome);
                Assert.AreEqual(1, dialogs.LicenseTermsCalls);
                Assert.IsFalse(installShown, "Decline must exit before the install-locally dialog.");
                Assert.IsNull(_settings.Current.AcceptedLicenseVersion);
                Assert.IsFalse(Directory.Exists(LinuxAppRelocation.DefaultInstallDir()));
            }
            finally
            {
                if (owner.IsVisible)
                    owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task SameTerms_AreNotShownAgainAfterAnUpdate()
    {
        // Settings survive an app update. The same terms version must not interrupt that launch.
        using var session = HeadlessSession.Start(typeof(InspectorDispatcherCoverageBootstrap));
        await session.Dispatch(async () =>
        {
            var dialogs = new ScriptedInspectorDialogs { LicenseTermsResult = false };
            var vm = Create(dialogs);
            _settings.Current.AcceptedLicenseVersion = LicenseTerms.CurrentVersion;
            _settings.Save();
            var owner = new Window();
            MainWindowViewModel.MainWindowForTests = () => owner;
            try
            {
                var accepted = await vm.EnsureLicenseAcceptedAsync();

                Assert.IsTrue(accepted);
                Assert.AreEqual(0, dialogs.LicenseTermsCalls,
                    "an update that does not change the terms must not show the dialog");
            }
            finally
            {
                if (owner.IsVisible)
                    owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Accept_ShowsTheLocalInstallPromptAfterAgreement()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The AppImage install offer runs on Linux.");

        using var session = HeadlessSession.Start(typeof(InspectorDispatcherCoverageBootstrap));
        await session.Dispatch(async () =>
        {
            var dialogs = new ScriptedInspectorDialogs { LicenseTermsResult = true };
            string? installTitle = null;
            SimpleConfirmDialog.AnswerForTests = title =>
            {
                Assert.AreEqual(1, dialogs.LicenseTermsCalls, "The agreement dialog has to finish before install locally.");
                installTitle = title;
                return (false, false);
            };

            var vm = Create(dialogs);
            var owner = new Window();
            MainWindowViewModel.MainWindowForTests = () => owner;
            try
            {
                var outcome = await vm.RunStartupPromptsAsync();

                Assert.AreEqual(StartupPromptOutcome.Continue, outcome);
                Assert.AreEqual("Add Titanium Inspector to your app menu?", installTitle);
                Assert.AreEqual(LicenseTerms.CurrentVersion, _settings.Current.AcceptedLicenseVersion);
                Assert.IsFalse(
                    Directory.Exists(LinuxAppRelocation.DefaultInstallDir()),
                    "Not now must not copy the AppImage into the home folder.");
            }
            finally
            {
                if (owner.IsVisible)
                    owner.Close();
            }
        }, CancellationToken.None);
    }

    private MainWindowViewModel Create(ScriptedInspectorDialogs dialogs)
    {
        _settings = new SettingsService(_settingsPath);
        _settings.Current.AutoStartCapture = false;
        _settings.Current.AutoSystemProxyOnStart = false;
        _settings.Save();
        var registry = new SessionRegistry();
        return new MainWindowViewModel(
            new SessionStreamBuffer(registry),
            registry,
            new UpdateService(_settings),
            _settings,
            new InterceptionService(new RecordingSystemProxyController()) { UseInMemoryTrustState = true },
            dialogs);
    }
}
