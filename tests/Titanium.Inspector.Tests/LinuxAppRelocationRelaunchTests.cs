using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
///     The AppImage self-install hands off to the copy in <c>~/.local/share</c>. That child process
///     inherits this process' environment, including the <c>APPIMAGE</c> marker the AppImage runtime
///     sets. If the marker survives, the installed copy still believes it is an AppImage, offers the
///     install prompt again, then finds the copy that was just written and reports "a same or newer
///     copy is already installed" — immediately after a successful install.
/// </summary>
[TestClass]
public sealed class LinuxAppRelocationRelaunchTests
{
    [TestMethod]
    public void RelaunchStartInfo_DropsAppImageMarkers()
    {
        // The test host is not an AppImage, so the markers must be set for this to mean anything:
        // without them ProcessStartInfo.Environment has nothing to inherit and the assertion would
        // pass even with the fix removed.
        var savedImage = Environment.GetEnvironmentVariable("APPIMAGE");
        var savedDir = Environment.GetEnvironmentVariable("APPDIR");
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/TitaniumInspector.AppImage");
        Environment.SetEnvironmentVariable("APPDIR", "/tmp/.mount_Titanium");
        try
        {
            var info = LinuxAppRelocation.CreateRelaunchStartInfo("/tmp/x/TitaniumInspector", "/tmp/x");

            Assert.IsFalse(
                info.Environment.ContainsKey("APPIMAGE"),
                "The installed copy must not inherit APPIMAGE, or it re-offers the install.");
            Assert.IsFalse(info.Environment.ContainsKey("APPDIR"), "APPDIR is another AppImage marker.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", savedImage);
            Environment.SetEnvironmentVariable("APPDIR", savedDir);
        }
    }

    [TestMethod]
    public void RelaunchStartInfo_PointsAtInstalledExe()
    {
        var info = LinuxAppRelocation.CreateRelaunchStartInfo("/tmp/x/TitaniumInspector", "/tmp/x");

        Assert.AreEqual("/tmp/x/TitaniumInspector", info.FileName);
        Assert.AreEqual("/tmp/x", info.WorkingDirectory);
        Assert.IsFalse(info.UseShellExecute);
    }

    [TestMethod]
    public void RelaunchStartInfo_KeepsUnrelatedEnvironment()
    {
        // Only the AppImage markers are stripped; the child still needs the session environment
        // (WAYLAND_DISPLAY, XDG_RUNTIME_DIR, DBUS_SESSION_BUS_ADDRESS) to open its window.
        var marker = "TITANIUM_RELAUNCH_KEEP_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(marker, "kept");
        try
        {
            var info = LinuxAppRelocation.CreateRelaunchStartInfo("/tmp/x/TitaniumInspector", "/tmp/x");
            Assert.AreEqual("kept", info.Environment[marker]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(marker, null);
        }
    }
}
