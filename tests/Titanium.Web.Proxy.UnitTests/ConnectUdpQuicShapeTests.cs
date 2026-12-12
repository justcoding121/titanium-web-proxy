using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Masque;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class ConnectUdpQuicShapeTests
{
    [TestMethod]
    public void NonQuicPayload_StaysOffTheTerminatedConnection()
    {
        var ordinary = new byte[] { 9, 8, 7 };
        Assert.IsFalse(QuicDatagramShape.Owns(ordinary, connectionStarted: false));
        Assert.IsFalse(QuicDatagramShape.Owns(ordinary, connectionStarted: true));

        var initial = new byte[1200];
        initial[0] = 0xC0;
        Assert.IsTrue(QuicDatagramShape.Owns(initial, connectionStarted: false));

        var shortHeader = new byte[] { 0x40, 1, 2, 3 };
        Assert.IsFalse(QuicDatagramShape.Owns(shortHeader, connectionStarted: false));
        Assert.IsTrue(QuicDatagramShape.Owns(shortHeader, connectionStarted: true));
    }
}
