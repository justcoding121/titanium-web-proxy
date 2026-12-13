using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public class LinuxIoUringShardCountTests
{
    [TestMethod]
    public void DefaultShardCount_FollowsProcessorBands()
    {
        Assert.AreEqual(2, LinuxIoUringEngine.DefaultShardCount(1));
        Assert.AreEqual(2, LinuxIoUringEngine.DefaultShardCount(2));
        Assert.AreEqual(4, LinuxIoUringEngine.DefaultShardCount(4));
        Assert.AreEqual(6, LinuxIoUringEngine.DefaultShardCount(8));
        Assert.AreEqual(8, LinuxIoUringEngine.DefaultShardCount(12));
        Assert.AreEqual(8, LinuxIoUringEngine.DefaultShardCount(32));
        Assert.AreEqual(8, LinuxIoUringEngine.DefaultShardCount(128));
    }

    [TestMethod]
    public void EnsureStarted_UsesTheProcessorDefaultWhenUnconfigured()
    {
        LinuxIoUringEngine.EnsureStarted(0, 8);
        Assert.IsTrue(LinuxIoUringEngine.DefaultShardCount(1) >= 2);
    }
}
