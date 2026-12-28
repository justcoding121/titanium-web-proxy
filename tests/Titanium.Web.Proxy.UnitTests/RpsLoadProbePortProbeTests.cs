using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class RpsLoadProbePortProbeTests
{
    [TestMethod]
    public void IsLoopbackUdpPortFree_RejectsBoundLoopbackUdpPort_AndAcceptsItAfterRelease()
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            using var occupier = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)occupier.Client.LocalEndPoint!).Port;

            Assert.IsFalse(TitaniumCliHost.IsLoopbackUdpPortFree(port),
                "a bound loopback UDP socket must make the port unavailable");

            occupier.Dispose();
            if (TitaniumCliHost.IsLoopbackUdpPortFree(port))
            {
                return;
            }
        }

        Assert.Fail("Could not observe a loopback port that became UDP-free after release.");
    }

    [TestMethod]
    public void GetFreeTcpPort_RequiresLoopbackUdpAvailability()
    {
        var port = TitaniumCliHost.GetFreeTcpPort();
        Assert.IsTrue(TitaniumCliHost.IsLoopbackUdpPortFree(port));

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            TitaniumCliHost.GetFreeTcpPort(static _ => false));
        StringAssert.Contains(ex.Message, "64 attempts");
    }
}
