using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;

namespace Titanium.Inspector.Tests;

/// <summary>
/// The desktop entry a local install writes must be complete enough for the app menu to
/// show the right name and icon, and must not shadow a deb/rpm install.
/// </summary>
[TestClass]
public class LinuxLauncherTests
{
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ti-launcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        LinuxAppRelocation.PackageExecutablePath = Path.Combine(_root, "no-package", "TitaniumInspector");
    }

    [TestCleanup]
    public void Cleanup()
    {
        LinuxAppRelocation.HomeForTests = null;
        LinuxAppRelocation.PackageExecutablePath = "/opt/titanium-inspector/TitaniumInspector";
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private string Install()
    {
        var source = Path.Combine(_root, "payload");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, LinuxAppRelocation.ExeName), "binary");
        var dest = Path.Combine(_root, ".local", "share", LinuxAppRelocation.AppDirName);
#pragma warning disable CA1416
        return LinuxAppRelocation.InstallToLocalShare(source, dest, _root);
#pragma warning restore CA1416
    }

    [TestMethod]
    public void DesktopEntry_HasIconTryExecSingleCategoryAndNoStartupNotify()
    {
        _ = Install();

        var entry = Path.Combine(_root, ".local", "share", "applications", "titanium-inspector.desktop");
        Assert.IsTrue(File.Exists(entry), "Desktop entry was not written.");

        var text = File.ReadAllText(entry);
        StringAssert.Contains(text, "Icon=titanium-inspector");
        StringAssert.Contains(text, "TryExec=" + Path.Combine(_root, ".local", "share", LinuxAppRelocation.AppDirName, LinuxAppRelocation.ExeName));
        StringAssert.Contains(text, "Categories=Development;");
        StringAssert.Contains(text, "Comment=Desktop MITM traffic debugger");
        StringAssert.Contains(text, "StartupWMClass=TitaniumInspector");

        // StartupNotify must NOT be declared. It tells the desktop to hold a busy cursor until the
        // app sends an XDG startup-notification; Avalonia never sends one, so GNOME waits out its
        // ~10s timeout before the taskbar entry shows. StartupWMClass is what pairs the window to
        // its icon, and that stays.
        Assert.IsFalse(
            text.Contains("StartupNotify", StringComparison.Ordinal),
            "StartupNotify must not be declared: Avalonia cannot complete the handshake");

        // One main category only; two makes the menu list the app twice.
        Assert.IsFalse(text.Contains("Categories=Network;", StringComparison.Ordinal));
        Assert.AreEqual(1, text.Split('\n').Count(l => l.StartsWith("Categories=", StringComparison.Ordinal)));
        Assert.AreEqual(1, text.Split('\n').Count(l => l.StartsWith("Icon=", StringComparison.Ordinal)));

        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(entry);
            Assert.AreEqual(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead));
            Assert.IsFalse(mode.HasFlag(UnixFileMode.UserExecute), "Desktop entry must not be executable.");
        }
    }

    [TestMethod]
    public void Icons_CopiedIntoUserIconTheme()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux icon layout only.");

        var source = Path.Combine(_root, "payload", "usr", "bin");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, LinuxAppRelocation.ExeName), "binary");
        var iconDir = Path.Combine(_root, "payload", "usr", "share", "icons", "hicolor", "256x256", "apps");
        Directory.CreateDirectory(iconDir);
        var icon = Path.Combine(iconDir, LinuxAppRelocation.IconId + ".png");
        File.WriteAllBytes(icon, [0x89, 0x50, 0x4E, 0x47]);

        var dest = Path.Combine(_root, ".local", "share", LinuxAppRelocation.AppDirName);
#pragma warning disable CA1416
        _ = LinuxAppRelocation.InstallToLocalShare(source, dest, _root);
#pragma warning restore CA1416

        var expected = Path.Combine(
            _root, ".local", "share", "icons", "hicolor", "256x256", "apps",
            LinuxAppRelocation.IconId + ".png");
        Assert.IsTrue(File.Exists(expected), $"Icon was not copied to {expected}.");
    }

    [TestMethod]
    public void Install_DoesNotShadowPackageInstall()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        var packageExe = Path.Combine(_root, "opt", "TitaniumInspector");
        Directory.CreateDirectory(Path.GetDirectoryName(packageExe)!);
        File.WriteAllText(packageExe, "packaged");
        LinuxAppRelocation.PackageExecutablePath = packageExe;

#pragma warning disable CA1416
        Assert.IsTrue(LinuxAppRelocation.IsPackageInstallPresent());
#pragma warning restore CA1416

        // With no package, the same check is false and the local install path is offered.
        LinuxAppRelocation.PackageExecutablePath = Path.Combine(_root, "absent", "TitaniumInspector");
#pragma warning disable CA1416
        Assert.IsFalse(LinuxAppRelocation.IsPackageInstallPresent());
#pragma warning restore CA1416
    }

    [TestMethod]
    public void ResolveAppImageRoot_StripsUsrBin()
    {
        var payload = Path.Combine(_root, "mount", "usr", "bin");
        Directory.CreateDirectory(payload);

#pragma warning disable CA1416
        Assert.AreEqual(
            Path.Combine(_root, "mount"),
            LinuxAppRelocation.ResolveAppImageRootFrom(payload));
        // A payload that is already a root directory is returned unchanged.
        Assert.AreEqual(
            Path.Combine(_root, "mount"),
            LinuxAppRelocation.ResolveAppImageRootFrom(Path.Combine(_root, "mount")));
#pragma warning restore CA1416
    }

    [TestMethod]
    public void ShouldOfferInstall_FalseWhenAPackageIsInstalled()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        var packageExe = Path.Combine(_root, "opt", "TitaniumInspector");
        Directory.CreateDirectory(Path.GetDirectoryName(packageExe)!);
        File.WriteAllText(packageExe, "packaged");
        LinuxAppRelocation.PackageExecutablePath = packageExe;

        var image = Path.Combine(_root, "Titanium.AppImage");
        File.WriteAllText(image, "image");
        var previousImage = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", image);
        try
        {
            // A package owns the launcher; a local install would shadow it with an untracked copy.
#pragma warning disable CA1416
            Assert.IsFalse(LinuxAppRelocation.ShouldOfferInstall(new InspectorSettings()));
#pragma warning restore CA1416
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previousImage);
        }
    }

    [TestMethod]
    public void EscapeDesktopExec_EscapesShellAndFieldCodeCharacters()
    {
        // "$" expands and "%" starts a field code inside Exec=, so both must be escaped or the
        // entry will not launch the app.
        Assert.AreEqual(
            "\"/home/u/a\\\\b/\\$x/\\`y/%%z/\\\"q\\\"\"",
            LinuxAppRelocation.EscapeDesktopExec("/home/u/a\\b/$x/`y/%z/\"q\""));
    }

    [TestMethod]
    public void IsPackageInstallPath_TrueOnlyUnderThePackageRoot()
    {
        // Help -> Uninstall must route a deb/rpm install to the package manager. Deleting files
        // under /opt desyncs the package and the next upgrade restores them.
        Assert.IsTrue(MainWindowViewModel.IsPackageInstallPath("/opt/titanium-inspector/TitaniumInspector"));
        Assert.IsFalse(MainWindowViewModel.IsPackageInstallPath(
            "/home/u/.local/share/TitaniumInspector/TitaniumInspector"));
        Assert.IsFalse(MainWindowViewModel.IsPackageInstallPath("/tmp/appimage/TitaniumInspector"));
        Assert.IsFalse(MainWindowViewModel.IsPackageInstallPath(null));
    }

    [TestMethod]
    public void UninstallMessage_TellsTheUserWhichPackageCommandRemovesIt()
    {
        var text = Titanium.Inspector.Localization.LanguageService.Get("uninstall.usePackageManager");
        StringAssert.Contains(text, "apt remove titanium-inspector");
        StringAssert.Contains(text, "dnf remove titanium-inspector");
    }
}
