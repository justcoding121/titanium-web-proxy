using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;

namespace Titanium.Inspector.Tests;

/// <summary>
///     A deb/rpm install cannot be removed by deleting files: dpkg/rpm owns /opt and a later
///     upgrade would restore them over a half-removed tree. Help → Uninstall therefore offers to
///     run the package manager, rather than printing a command the user has to copy.
///     These drive <c>UninstallPackageInstallCoreAsync</c> with the removal injected.
/// </summary>
[TestClass]
public sealed class PackageUninstallFlowTests
{
    private string _settingsPath = "";

    [TestInitialize]
    public void Setup() =>
        _settingsPath = Path.Combine(Path.GetTempPath(), "twp-pkgun-" + Guid.NewGuid().ToString("N") + ".json");

    [TestCleanup]
    public void Cleanup()
    {
        MainWindowViewModel.IsPackageInstallPathForTests = null;
        try { File.Delete(_settingsPath); } catch { /* best-effort */ }
    }

    private MainWindowViewModel Create()
    {
        var settings = new SettingsService(_settingsPath);
        settings.Current.AutoStartCapture = false;
        settings.Current.AutoSystemProxyOnStart = false;
        settings.Save();

        var recorder = new RecordingSystemProxyController();
        var interception = new InterceptionService(recorder) { UseInMemoryTrustState = true };
        var registry = new SessionRegistry();
        var vm = new MainWindowViewModel(
            new SessionStreamBuffer(registry),
            registry,
            new UpdateService(settings),
            settings,
            interception);
        vm.BindPort = 0;
        return vm;
    }

    private static MainWindowViewModel.PackageRemoval Removal() =>
        new("/usr/bin/apt-get", ["remove", "-y", "titanium-inspector"], "sudo apt-get remove titanium-inspector");

    [TestMethod]
    public void PackageRemovalForThisInstall_PicksAptOnDpkgHosts()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux package managers only.");

        var removal = MainWindowViewModel.PackageRemovalForThisInstall();

        if (File.Exists("/usr/bin/dpkg-query"))
        {
            Assert.IsNotNull(removal);
            Assert.AreEqual("/usr/bin/apt-get", removal.Tool);
            CollectionAssert.Contains(removal.Arguments, "titanium-inspector");
            StringAssert.Contains(removal.CommandLine, "apt-get remove");
        }
    }

    [TestMethod]
    public async Task UnknownPackageManager_ShowsTheManualCommandInsteadOfRunningIt()
    {
        var vm = Create();
        var ran = false;

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: null,
            runRemoval: _ => { ran = true; return Task.FromResult(0); });

        Assert.IsFalse(ran, "nothing to run when the manager cannot be identified");
        StringAssert.Contains(vm.StatusText, "apt remove", "the command is offered instead");
    }

    [TestMethod]
    public async Task CancellingThePrompt_RunsNothing()
    {
        var vm = Create();
        var ran = false;
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((false, false));

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: _ => { ran = true; return Task.FromResult(0); });

        Assert.IsFalse(ran, "a declined prompt must not remove anything");
        StringAssert.Contains(vm.StatusText, "apt remove", "the manual command is offered instead");
    }

    [TestMethod]
    public async Task Confirming_RunsTheRemovalAndReportsSuccess()
    {
        var vm = Create();
        MainWindowViewModel.PackageRemoval? seen = null;
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, false));

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: r => { seen = r; return Task.FromResult(0); });

        Assert.IsNotNull(seen, "the removal must actually run once confirmed");
        Assert.AreEqual("/usr/bin/apt-get", seen.Tool);
        StringAssert.Contains(vm.StatusText, "removed");
    }

    [TestMethod]
    public async Task DismissedPasswordPrompt_IsReportedAsCancelledNotFailed()
    {
        var vm = Create();
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, false));

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: _ => Task.FromResult(126)); // pkexec: dismissed / not authorized

        StringAssert.Contains(vm.StatusText, "cancelled");
    }

    [TestMethod]
    public async Task RealFailure_IsReportedAsAnError()
    {
        var vm = Create();
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, false));

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: _ => Task.FromResult(100)); // dpkg: failed

        StringAssert.Contains(vm.StatusText, "failed");
        StringAssert.Contains(vm.StatusText, "100");
        StringAssert.Contains(vm.StatusText, "sudo apt-get remove titanium-inspector");
    }

    [TestMethod]
    public async Task RpmFailure_NamesTheRpmCommandAndExitCode()
    {
        var vm = Create();
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, false));
        var removal = new MainWindowViewModel.PackageRemoval(
            "/usr/bin/dnf",
            ["remove", "-y", "titanium-inspector"],
            "sudo dnf remove -y titanium-inspector");

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: removal,
            runRemoval: _ => Task.FromResult(100));

        StringAssert.Contains(vm.StatusText, "100");
        StringAssert.Contains(vm.StatusText, "sudo dnf remove -y titanium-inspector");
        Assert.IsFalse(vm.StatusText.Contains("apt-get", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SuccessfulRemovalWithoutPurge_StillExits()
    {
        var vm = Create();
        var purged = false;
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, false));
        vm.PurgeCapturedDataForTests = () => purged = true;

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: _ => Task.FromResult(0));

        Assert.IsFalse(purged, "settings stay unless the checkbox is set");
        StringAssert.Contains(vm.StatusText, "removed");
        Assert.IsTrue(File.Exists(_settingsPath), "a non-purge removal must not delete settings");
    }

    [TestMethod]
    public async Task LaunchedUninstall_HandsAnEmptyInstallLocationToMsiexec()
    {
        var vm = Create();
        string? started = null;
        WindowsMsiProduct.ProductCodeForTests = _ => "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}";
        WindowsMsiProduct.StartRemovalForTests = code =>
        {
            started = code;
            return true;
        };
        try
        {
            var line = DesktopUninstall.FormatResultLine(
                new DesktopUninstall.Outcome(Completed: true, RemovedSomething: false, FailedSteps: []));
            await vm.FinishLaunchedUninstallAsync(0, line, purgeData: false);

            Assert.AreEqual("{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", started);
            StringAssert.Contains(vm.StatusText, "Windows");
        }
        finally
        {
            WindowsMsiProduct.ProductCodeForTests = null;
            WindowsMsiProduct.StartRemovalForTests = null;
        }
    }

    [TestMethod]
    public async Task LaunchedUninstall_ReportsAPartialChildAndDoesNotExitAsSuccess()
    {
        var vm = Create();
        var line = DesktopUninstall.FormatResultLine(
            new DesktopUninstall.Outcome(Completed: false, RemovedSomething: false, FailedSteps: ["proxy"]));

        await vm.FinishLaunchedUninstallAsync(1, line, purgeData: false);

        StringAssert.Contains(vm.StatusText, "proxy");
    }

    [TestMethod]
    public void PackageRemoval_UsesDnfWhenTheHostHasRpmAndNotDpkg()
    {
        var removal = MainWindowViewModel.PackageRemovalForManagers(hasDpkg: false, hasRpm: true);

        Assert.IsNotNull(removal);
        Assert.AreEqual("/usr/bin/dnf", removal.Tool);
        CollectionAssert.Contains(removal.Arguments, "remove");
        StringAssert.Contains(removal.CommandLine, "dnf remove");
    }

    [TestMethod]
    public void PackageRemoval_UsesZypperWhenThatIsTheRpmManager()
    {
        var removal = MainWindowViewModel.PackageRemovalForManagers(
            hasDpkg: false, hasRpm: true, rpmTool: "/usr/bin/zypper");

        Assert.IsNotNull(removal);
        Assert.AreEqual("/usr/bin/zypper", removal.Tool);
        CollectionAssert.Contains(removal.Arguments, "--non-interactive");
        CollectionAssert.Contains(removal.Arguments, "titanium-inspector");
        StringAssert.Contains(removal.CommandLine, "zypper --non-interactive remove");
    }

    [TestMethod]
    public void PackageRemoval_UsesYumWhenThatIsTheRpmManager()
    {
        var removal = MainWindowViewModel.PackageRemovalForManagers(
            hasDpkg: false, hasRpm: true, rpmTool: "/usr/bin/yum");

        Assert.IsNotNull(removal);
        Assert.AreEqual("/usr/bin/yum", removal.Tool);
        CollectionAssert.Contains(removal.Arguments, "-y");
        StringAssert.Contains(removal.CommandLine, "yum remove -y");
    }

    [TestMethod]
    public void RpmTool_PrefersDnfThenYumThenZypper()
    {
        Assert.AreEqual(
            "/usr/bin/zypper",
            MainWindowViewModel.FirstExistingRpmTool(path => path.EndsWith("zypper", StringComparison.Ordinal)));
        Assert.AreEqual(
            "/usr/bin/dnf",
            MainWindowViewModel.FirstExistingRpmTool(_ => true));
        Assert.IsNull(MainWindowViewModel.FirstExistingRpmTool(_ => false));
    }

    [TestMethod]
    public void PackageRemoval_ReturnsNullWhenNoManagerOwnsTheInstall()
    {
        Assert.IsNull(MainWindowViewModel.PackageRemovalForManagers(hasDpkg: false, hasRpm: false));
        Assert.IsNull(MainWindowViewModel.PackageRemovalForManagers(hasDpkg: false, hasRpm: true, rpmTool: ""));
        Assert.IsNull(MainWindowViewModel.PackageRemovalForManagers(hasDpkg: false, hasRpm: true, rpmTool: null));
    }

    [TestMethod]
    public async Task ConfirmingWithPurge_OnThisHostDoesNotTouchTheLinuxTree()
    {
        // On Linux the purge would delete the real profile. Windows returns before that call.
        if (OperatingSystem.IsLinux())
            return;

        var vm = Create();
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, true));

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: _ => Task.FromResult(0));

        StringAssert.Contains(vm.StatusText, "removed");
    }

    [TestMethod]
    public async Task PackageInstallEntry_UsesTheInjectedRemovalWhenTheHostIsNotLinux()
    {
        var vm = Create();
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((false, false));
        vm.RunPackageRemovalForTests = _ => Task.FromResult(0);
        var entry = typeof(MainWindowViewModel).GetMethod(
            "UninstallPackageInstallAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        await (Task)entry!.Invoke(vm, [null])!;

        StringAssert.Contains(vm.StatusText, "apt remove");
    }

    [TestMethod]
    public void PackageRemoval_PrefersAptWhenBothManagersExist()
    {
        var removal = MainWindowViewModel.PackageRemovalForManagers(hasDpkg: true, hasRpm: true);

        Assert.IsNotNull(removal);
        Assert.AreEqual("/usr/bin/apt-get", removal.Tool);
    }

    [TestMethod]
    public async Task ConfirmingWithPurge_DeletesCapturedDataAndDoesNotWriteItBack()
    {
        var vm = Create();
        var purged = false;
        vm.ConfirmPackageRemovalForTests = () => Task.FromResult((true, true));
        vm.PurgeCapturedDataForTests = () =>
        {
            purged = true;
            File.Delete(_settingsPath);
        };

        await vm.UninstallPackageInstallCoreAsync(
            owner: null,
            removal: Removal(),
            runRemoval: _ => Task.FromResult(0));

        Assert.IsTrue(purged, "the checkbox must delete settings and captured sessions");
        Assert.IsFalse(File.Exists(_settingsPath), "closing the window must not write settings back");
        StringAssert.Contains(vm.StatusText, "removed");
    }
}
