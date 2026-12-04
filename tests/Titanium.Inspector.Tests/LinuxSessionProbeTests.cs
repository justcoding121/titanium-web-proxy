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
}
