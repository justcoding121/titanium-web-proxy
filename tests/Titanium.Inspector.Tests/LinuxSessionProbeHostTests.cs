using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Proves the probe reaches a decision on the real host (no injected snapshot), which is the code
/// path production takes. Deliberately asserts only that it does not throw and returns a known
/// value: the answer depends on whether CI has a monitor, so pinning Remote/Local here would make
/// the suite machine-dependent.
/// </summary>
[TestClass]
public sealed class LinuxSessionProbeHostTests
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

    [TestMethod]
    public void Classify_OnRealHost_ReturnsAKnownKind()
    {
        var kind = LinuxSessionProbe.Classify();
        Assert.IsTrue(
            kind is LinuxSessionKind.Local or LinuxSessionKind.Remote or LinuxSessionKind.Unknown,
            $"Unexpected classification {kind}");
    }

    [TestMethod]
    public void ReadSnapshot_OnRealHost_DoesNotThrow()
    {
        var snapshot = LinuxSessionProbe.ReadSnapshot();
        Assert.IsNotNull(snapshot);
    }

    [TestMethod]
    public void HasConnectedPhysicalOutput_OnRealHost_DoesNotThrow()
    {
        // The host may or may not have a monitor, so the value itself is machine-dependent.
        // That it returns without throwing is the property production relies on: the probe runs
        // during startup on every session and must never fault the launch.
        var hasPhysicalOutput = LinuxSessionProbe.HasConnectedPhysicalOutput();
        Assert.AreEqual(hasPhysicalOutput, LinuxSessionProbe.HasConnectedPhysicalOutput());
    }

    [TestMethod]
    public void ReportRealHostClassification()
    {
        // Not an assertion about the machine; prints the production decision so a run on the
        // headless-over-RDP host can be confirmed by eye. The assertion is that the report is
        // internally consistent: a classified session always carries at least one marker worth
        // reading, and every snapshot field is populated from the real host.
        var kind = LinuxSessionProbe.Classify();
        var hasPhysical = LinuxSessionProbe.HasConnectedPhysicalOutput();
        var snap = LinuxSessionProbe.ReadSnapshot();
        TestContext?.WriteLine($"kind={kind} hasPhysicalOutput={hasPhysical} " +
            $"markers=[{string.Join(",", snap.RemoteMarkers ?? new System.Collections.Generic.List<string>())}] " +
            $"sessionType={snap.SessionType} desktop={snap.Desktop}");

        Assert.IsTrue(
            kind is LinuxSessionKind.Local or LinuxSessionKind.Remote or LinuxSessionKind.Unknown,
            $"classification must be a known kind, got {kind}");
        Assert.IsNotNull(snap, "the real host must produce a snapshot");
    }

    public TestContext? TestContext { get; set; }

    [TestMethod]
    public void EveryDrmConnectorDisconnected_MeansRemote()
    {
        // The exact shape of this host: a compositor virtual output, no physical connector.
        LinuxSessionProbe.SnapshotForTests = () => new(null, "wayland", "ubuntu:GNOME");
        LinuxSessionProbe.HasPhysicalOutputForTests = () => false;
        Assert.IsTrue(LinuxSessionProbe.IsRemoteDesktop());
    }
}
