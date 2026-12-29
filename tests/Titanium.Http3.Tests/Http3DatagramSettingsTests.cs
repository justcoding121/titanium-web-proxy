using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;

namespace Titanium.Http3.Tests;

[TestClass]
public sealed class Http3DatagramSettingsTests
{
    [TestMethod]
    public void SettingsH3DatagramRoundTripsAsZeroOrOne()
    {
        ulong datagramSettingId = (ulong)Http3SettingsId.H3Datagram;
        Assert.AreEqual(0x33UL, datagramSettingId);

        var enabled = new Http3Settings();
        enabled.SetEnableH3Datagram(true);
        Assert.IsTrue(enabled.EnableH3Datagram);

        Http3Settings parsed = Http3Settings.Parse(enabled.Serialize());
        Assert.IsTrue(parsed.EnableH3Datagram);
        Assert.IsTrue(parsed.Parameters.Contains((Http3SettingsId.H3Datagram, 1UL)));

        var disabled = new Http3Settings();
        disabled.SetEnableH3Datagram(false);
        Assert.IsFalse(disabled.EnableH3Datagram);
        Assert.IsFalse(Http3Settings.Parse(disabled.Serialize()).EnableH3Datagram);

        Http3Settings zero = Http3Settings.Parse(new byte[] { 0x33, 0x00 });
        Assert.IsFalse(zero.EnableH3Datagram);
        Assert.IsTrue(zero.Parameters.Contains((Http3SettingsId.H3Datagram, 0UL)));
    }

    [TestMethod]
    public void SettingsH3DatagramRejectsAnyValueOtherThanZeroOrOne()
    {
        Http3ConnectionException added = Assert.ThrowsExactly<Http3ConnectionException>(
            () => new Http3Settings().Add(Http3SettingsId.H3Datagram, 2));
        Assert.AreEqual(Http3ErrorCode.SettingsError, added.ErrorCode);

        Http3ConnectionException parsed = Assert.ThrowsExactly<Http3ConnectionException>(
            () => Http3Settings.Parse(new byte[] { 0x33, 0x02 }));
        Assert.AreEqual(Http3ErrorCode.SettingsError, parsed.ErrorCode);
    }
}
