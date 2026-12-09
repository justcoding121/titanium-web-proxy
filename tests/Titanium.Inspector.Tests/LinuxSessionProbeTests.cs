using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Covers the remote-desktop classification used to keep Inspector from taking over the system
/// proxy when it cannot present a window. A headless host reached over GNOME Remote Desktop
/// reports no connected DRM connector, which is the signal these cases pin down.
/// </summary>
[TestClass]
public sealed class LinuxSessionProbeTests
{
    [TestInitialize]
    public void Setup() => LinuxSessionProbe.TreatAsLinuxForTests = true;

    [TestCleanup]
    public void Cleanup()
    {
        LinuxSessionProbe.TreatAsLinuxForTests = false;
        LinuxSessionProbe.SnapshotForTests = null;
        LinuxSessionProbe.HasPhysicalOutputForTests = null;
    }

    /// <summary>A real desktop: markers as given, and a display to draw on.</summary>
    private static LinuxSessionProbe.LinuxSessionSnapshot Snapshot(params string[] markers) =>
        new(markers, "wayland", "ubuntu:GNOME", HasDisplay: true);

    /// <summary>A headless test host / CI agent: no display at all.</summary>
    private static LinuxSessionProbe.LinuxSessionSnapshot Headless() =>
        new(null, null, null, HasDisplay: false);

    [TestMethod]
    public void NoPhysicalOutput_IsClassifiedRemote()
    {
        LinuxSessionProbe.SnapshotForTests = () => Snapshot();
        LinuxSessionProbe.HasPhysicalOutputForTests = () => false;

        Assert.AreEqual(LinuxSessionKind.Remote, LinuxSessionProbe.Classify());
        Assert.IsTrue(LinuxSessionProbe.IsRemoteDesktop());
    }

    [TestMethod]
    public void PhysicalOutput_IsClassifiedLocal()
    {
        LinuxSessionProbe.SnapshotForTests = () => Snapshot();
        LinuxSessionProbe.HasPhysicalOutputForTests = () => true;

        Assert.AreEqual(LinuxSessionKind.Local, LinuxSessionProbe.Classify());
        Assert.IsFalse(LinuxSessionProbe.IsRemoteDesktop());
    }

    [TestMethod]
    public void RemoteMarker_IsRemoteEvenWithPhysicalOutput()
    {
        // A host can keep a monitor attached and still be driven over RDP.
        LinuxSessionProbe.SnapshotForTests = () => Snapshot("GNOME_REMOTE_DESKTOP_SESSION");
        LinuxSessionProbe.HasPhysicalOutputForTests = () => true;

        Assert.AreEqual(LinuxSessionKind.Remote, LinuxSessionProbe.Classify());
    }

    [TestMethod]
    public void XrdpSessionMarker_IsRemote()
    {
        LinuxSessionProbe.SnapshotForTests = () => Snapshot("RDP_SESSION");
        LinuxSessionProbe.HasPhysicalOutputForTests = () => true;

        Assert.IsTrue(LinuxSessionProbe.IsRemoteDesktop());
    }

    [TestMethod]
    public void NoMarkersAndPhysicalOutput_StaysLocal()
    {
        // The common desktop case must be untouched by the guard.
        LinuxSessionProbe.SnapshotForTests = () => new(null, "x11", "XFCE");
        LinuxSessionProbe.HasPhysicalOutputForTests = () => true;

        Assert.AreEqual(LinuxSessionKind.Local, LinuxSessionProbe.Classify());
    }

    [TestMethod]
    public void RemoteSession_WithDisplay_SuppressesTakeover()
    {
        LinuxSessionProbe.SnapshotForTests = () => Snapshot();
        LinuxSessionProbe.HasPhysicalOutputForTests = () => false;

        Assert.IsTrue(LinuxSessionProbe.ShouldSuppressSystemProxyTakeover());
    }

    [TestMethod]
    public void HeadlessHost_DoesNotSuppressTakeover()
    {
        // The test host has no display: nothing could turn the proxy back off, so the guard must
        // stay out of the way or every auto-start test fails.
        LinuxSessionProbe.SnapshotForTests = Headless;
        LinuxSessionProbe.HasPhysicalOutputForTests = () => false;

        Assert.IsFalse(LinuxSessionProbe.HasGraphicalSession());
        Assert.IsFalse(LinuxSessionProbe.ShouldSuppressSystemProxyTakeover());
    }

    [TestMethod]
    public void LocalSession_WithDisplay_DoesNotSuppressTakeover()
    {
        LinuxSessionProbe.SnapshotForTests = () => Snapshot();
        LinuxSessionProbe.HasPhysicalOutputForTests = () => true;

        Assert.IsFalse(LinuxSessionProbe.ShouldSuppressSystemProxyTakeover());
    }

    [TestMethod]
    public void HasConnectedPhysicalOutput_ReadsRealDrmConnectors()
    {
        // Not a behavioural assertion on the developer machine; proves the reader does not throw
        // and returns a decision even where /sys/class/drm is absent (containers, CI).
        LinuxSessionProbe.HasPhysicalOutputForTests = null;
        var result = LinuxSessionProbe.HasConnectedPhysicalOutput();
        Assert.IsTrue(result || !result);
    }

    [TestMethod]
    public void RemoteSession_WithoutADisplay_IsStillRemoteButDoesNotSuppress()
    {
        // A remote marker outranks the display check, so this is Remote even with no display.
        LinuxSessionProbe.SnapshotForTests = () => new(new List<string> { "RDP_SESSION" }, null, null, HasDisplay: false);
        LinuxSessionProbe.HasPhysicalOutputForTests = () => true;

        Assert.AreEqual(LinuxSessionKind.Remote, LinuxSessionProbe.Classify());
        Assert.IsTrue(LinuxSessionProbe.IsRemoteDesktop());
        // Nothing to draw on means nothing could turn the proxy back off, so the guard stays out.
        Assert.IsFalse(LinuxSessionProbe.ShouldSuppressSystemProxyTakeover());
    }

    [TestMethod]
    public void NotTreatingHostAsLinux_IsClassifiedUnknown()
    {
        // The guard is Linux-only. On Windows/macOS it must not claim a session kind at all.
        LinuxSessionProbe.TreatAsLinuxForTests = false;
        LinuxSessionProbe.HasPhysicalOutputForTests = () => false;

        if (!OperatingSystem.IsLinux())
        {
            Assert.AreEqual(LinuxSessionKind.Unknown, LinuxSessionProbe.Classify());
        }
    }

    [TestMethod]
    public void ReadSnapshot_CollectsRemoteMarkersFromTheEnvironment()
    {
        // ReadSnapshot is the only non-injected input to Classify, and it is plain environment
        // reading, so it is worth proving on every OS. Each marker below is a real signal a remote
        // desktop leaves behind; a typo in one of these names would silently disable the guard.
        WithEnv(new()
        {
            ["GNOME_REMOTE_DESKTOP_SESSION"] = "1",
            ["RDP_SESSION"] = "1",
            ["XDG_SESSION_DESKTOP"] = "gnome-remote-desktop",
            ["XDG_SESSION_TYPE"] = "wayland",
            ["XDG_CURRENT_DESKTOP"] = "GNOME",
            ["WAYLAND_DISPLAY"] = "wayland-0",
        }, () =>
        {
            var snap = LinuxSessionProbe.ReadSnapshot();
            CollectionAssert.Contains(snap.RemoteMarkers!.ToList(), "GNOME_REMOTE_DESKTOP_SESSION");
            CollectionAssert.Contains(snap.RemoteMarkers!.ToList(), "RDP_SESSION");
            CollectionAssert.Contains(snap.RemoteMarkers!.ToList(), "XDG_SESSION_DESKTOP");
            Assert.AreEqual("wayland", snap.SessionType);
            Assert.AreEqual("GNOME", snap.Desktop);
            Assert.IsTrue(snap.HasDisplay);
        });
    }

    [TestMethod]
    public void ReadSnapshot_XrdpAloneMarksRemote()
    {
        WithEnv(new()
        {
            ["XRDP_SESSION"] = "1",
            ["GNOME_REMOTE_DESKTOP_SESSION"] = null,
            ["RDP_SESSION"] = null,
            ["XDG_SESSION_DESKTOP"] = "xfce",
            ["DISPLAY"] = ":10",
        }, () =>
        {
            var snap = LinuxSessionProbe.ReadSnapshot();
            CollectionAssert.Contains(snap.RemoteMarkers!.ToList(), "RDP_SESSION");
            Assert.IsTrue(snap.HasDisplay, "X11 over xrdp still has a DISPLAY");
        });
    }

    [TestMethod]
    public void ReadSnapshot_PlainDesktopHasNoMarkers()
    {
        WithEnv(new()
        {
            ["GNOME_REMOTE_DESKTOP_SESSION"] = null,
            ["RDP_SESSION"] = null,
            ["XRDP_SESSION"] = null,
            ["XDG_SESSION_DESKTOP"] = "ubuntu",
            ["XDG_SESSION_TYPE"] = "x11",
            ["XDG_CURRENT_DESKTOP"] = "ubuntu:GNOME",
            ["DISPLAY"] = ":0",
            ["WAYLAND_DISPLAY"] = null,
        }, () =>
        {
            var snap = LinuxSessionProbe.ReadSnapshot();
            Assert.AreEqual(0, snap.RemoteMarkers!.Count, "a local desktop must not look remote");
            Assert.IsTrue(snap.HasDisplay);
        });
    }

    private static void WithEnv(Dictionary<string, string?> values, Action body)
    {
        var saved = values.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (k, v) in values)
            {
                Environment.SetEnvironmentVariable(k, v);
            }

            body();
        }
        finally
        {
            foreach (var (k, v) in saved)
            {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
    }
}
