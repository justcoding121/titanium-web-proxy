using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
///     Launching the AppImage without installing it must still give the dock an icon to draw.
///     On Wayland the window carries <c>app_id = "titanium-inspector"</c>; the compositor can only
///     resolve that to the Inspector logo when a matching desktop entry and a theme icon exist.
///     A bare AppImage launch used to install neither, so the window showed a generic gear.
/// </summary>
[TestClass]
// These exercise a Linux-only API. They run on every CI OS so the pure path logic is covered
// everywhere; the annotations are inert off Linux. Mirrors LinuxAppRelocationPathTests.
#pragma warning disable CA1416
public sealed class LinuxAppImageRegistrationTests
{
    private string _home = "";

    [TestInitialize]
    public void Setup()
    {
        _home = Path.Combine(Path.GetTempPath(), "ti-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_home, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public void RegistrationWithoutAppImageEnv_WritesNothing()
    {
        // Not an AppImage launch: the installed copy must not overwrite the package's launcher.
        var saved = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", null);
        try
        {
            LinuxAppRelocation.RegisterRunningAppImageForTests(_home, exePath: "/tmp/whatever/TitaniumInspector");
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", saved);
        }

        Assert.IsFalse(
            Directory.Exists(Path.Combine(_home, ".local", "share", "applications")) &&
            File.Exists(Path.Combine(_home, ".local", "share", "applications", "titanium-inspector.desktop")),
            "a non-AppImage launch must not write a launcher entry");
    }

    [TestMethod]
    public void Registration_WritesDesktopEntryPointingAtAppImage()
    {
        var appImage = Path.Combine(_home, "TitaniumInspector.AppImage");
        File.WriteAllText(appImage, "stub");

        LinuxAppRelocation.RegisterRunningAppImageForTests(
            _home, exePath: Path.Combine(_home, "usr", "bin", "TitaniumInspector"), appImagePath: appImage);

        var desktop = Path.Combine(_home, ".local", "share", "applications", "titanium-inspector.desktop");
        Assert.IsTrue(File.Exists(desktop), "the launcher entry is what lets the dock find the icon");

        var text = File.ReadAllText(desktop);
        StringAssert.Contains(text, "Icon=titanium-inspector");
        // The entry must launch the *installed* AppImage file, not a path inside the temporary
        // mount that disappears. Assert on the file name rather than the full path: the entry
        // records the OS-native path (backslashes on Windows CI, since these tests run there too).
        var fileName = Path.GetFileName(appImage);
        var execLine = text.Split('\n').First(l => l.StartsWith("Exec=", StringComparison.Ordinal));
        StringAssert.Contains(execLine, fileName, "Exec must point at the AppImage file");
        StringAssert.Contains(text, "StartupWMClass=TitaniumInspector");
        // StartupNotify makes GNOME hold a busy cursor until an XDG startup-notification arrives.
        // Avalonia never sends one, so the desktop waits out its ~10s timeout before the taskbar
        // item appears. StartupWMClass is what pairs the window to its icon and must stay.
        Assert.IsFalse(
            text.Contains("StartupNotify", StringComparison.Ordinal),
            "StartupNotify must not be declared: Avalonia cannot complete the handshake");
    }

    [TestMethod]
    public void Registration_FallsBackToRunningExecutableWhenAppImageIsGone()
    {
        var exe = Path.Combine(_home, "TitaniumInspector");
        File.WriteAllText(exe, "stub");

        LinuxAppRelocation.RegisterRunningAppImageForTests(
            _home, exePath: exe, appImagePath: Path.Combine(_home, "deleted.AppImage"));

        var desktop = Path.Combine(_home, ".local", "share", "applications", "titanium-inspector.desktop");
        Assert.IsTrue(File.Exists(desktop));
        // Same reasoning as above: the recorded path is OS-native, so compare the file name.
        var execLine = File.ReadAllText(desktop)
            .Split('\n')
            .First(l => l.StartsWith("Exec=", StringComparison.Ordinal));
        StringAssert.Contains(execLine, Path.GetFileName(exe));
    }

    [TestMethod]
    public void Registration_SwallowsIoFailuresWhenTheHomeIsNotADirectory()
    {
        var blocker = Path.Combine(_home, "not-a-directory");
        File.WriteAllText(blocker, "x");

        LinuxAppRelocation.RegisterRunningAppImageForTests(blocker, exePath: "titanium", appImagePath: "app.img");

        Assert.AreEqual("x", File.ReadAllText(blocker));
        Assert.IsFalse(File.Exists(Path.Combine(blocker, ".local", "share", "applications", "titanium-inspector.desktop")));
    }
}
