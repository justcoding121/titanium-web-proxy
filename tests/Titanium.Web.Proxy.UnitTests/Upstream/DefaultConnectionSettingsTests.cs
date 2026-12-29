using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     The WinINet <c>DefaultConnectionSettings</c> flags byte, where bit <c>0x08</c> is "Automatically
///     detect settings" (WPAD). Every case is a pure byte-array transform: no registry is read or written.
/// </summary>
[TestClass]
public class DefaultConnectionSettingsTests
{
    /// <summary>A realistic blob: signature, change counter, flags, then the (empty) bypass list.</summary>
    private static byte[] Blob(byte flags, uint counter = 0x0000000D)
    {
        var blob = new byte[20];
        blob[0] = 0x46;
        blob[1] = 0x00;
        blob[2] = 0x00;
        blob[3] = 0x00;
        blob[4] = (byte)(counter >> 24);
        blob[5] = (byte)(counter >> 16);
        blob[6] = (byte)(counter >> 8);
        blob[7] = (byte)counter;
        blob[8] = flags;
        return blob;
    }

    [TestMethod]
    public void CreateTemplate_IsWellFormedWithNoFlags()
    {
        var template = DefaultConnectionSettings.CreateTemplate();
        Assert.IsTrue(DefaultConnectionSettings.IsWellFormed(template));
        Assert.AreEqual(0, DefaultConnectionSettings.GetFlags(template));
        Assert.AreEqual(0, DefaultConnectionSettings.DescribeFlags(template).Count);
    }

    [TestMethod]
    public void IsWellFormed_RequiresTheFlagsByte()
    {
        Assert.IsTrue(DefaultConnectionSettings.IsWellFormed(new byte[9]));
        Assert.IsFalse(DefaultConnectionSettings.IsWellFormed(new byte[8]));
        Assert.IsFalse(DefaultConnectionSettings.IsWellFormed([]));
        Assert.IsFalse(DefaultConnectionSettings.IsWellFormed(null));
    }    [TestMethod]
    public void GetFlags_NullOrShort_IsZero()
    {
        Assert.AreEqual(0, DefaultConnectionSettings.GetFlags(null));
        Assert.AreEqual(0, DefaultConnectionSettings.GetFlags(new byte[4]));
        Assert.AreEqual(0x09, DefaultConnectionSettings.GetFlags(Blob(0x09)));
    }

    [TestMethod]
    public void IsAutoDetectEnabled_ReadsBit0x08()
    {
        Assert.IsTrue(DefaultConnectionSettings.IsAutoDetectEnabled(Blob(0x08)));
        Assert.IsTrue(DefaultConnectionSettings.IsAutoDetectEnabled(Blob(0x09)));
        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectEnabled(Blob(0x01)));
        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectEnabled(null));
    }

    [TestMethod]
    public void IsManualProxyEnabled_ReadsBit0x01()
    {
        Assert.IsTrue(DefaultConnectionSettings.IsManualProxyEnabled(Blob(0x01)));
        Assert.IsFalse(DefaultConnectionSettings.IsManualProxyEnabled(Blob(0x08)));
    }

    [TestMethod]
    public void IsAutoConfigEnabled_ReadsBit0x04()
    {
        Assert.IsTrue(DefaultConnectionSettings.IsAutoConfigEnabled(Blob(0x04)));
        Assert.IsFalse(DefaultConnectionSettings.IsAutoConfigEnabled(Blob(0x08)));
    }

    [TestMethod]
    public void IsAutoDetectOnly_RequiresDiscoveryWithoutManualProxyOrScript()
    {
        Assert.IsTrue(DefaultConnectionSettings.IsAutoDetectOnly(Blob(0x08)),
            "WPAD alone is the configuration that makes a manual proxy setting ineffective.");
        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectOnly(Blob(0x09)),
            "A manual proxy alongside discovery is a real configuration.");
        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectOnly(Blob(0x0C)),
            "A PAC script alongside discovery is a real configuration.");
        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectOnly(Blob(0x00)));
        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectOnly(null));
    }

    [TestMethod]
    public void WithoutAutoDetect_ClearsOnlyTheWpadBit()
    {
        var original = Blob(0x0D);
        var cleared = DefaultConnectionSettings.WithoutAutoDetect(original);

        Assert.IsFalse(DefaultConnectionSettings.IsAutoDetectEnabled(cleared));
        Assert.IsTrue(DefaultConnectionSettings.IsManualProxyEnabled(cleared), "The manual bit must stay set.");
        Assert.IsTrue(DefaultConnectionSettings.IsAutoConfigEnabled(cleared));
        Assert.IsTrue(DefaultConnectionSettings.IsAutoDetectEnabled(original),
            "The input must never be mutated; callers keep it as the restore snapshot.");
        Assert.AreNotSame(original, cleared);
    }

    [TestMethod]
    public void WithoutAutoDetect_AdvancesTheChangeCounter()
    {
        var cleared = DefaultConnectionSettings.WithoutAutoDetect(Blob(0x08, counter: 0x0000000D));
        var counter = (uint)((cleared[4] << 24) | (cleared[5] << 16) | (cleared[6] << 8) | cleared[7]);
        Assert.AreNotEqual(0x0000000Du, counter,
            "WinINet compares the counter; an unchanged value can hide the new flags from a running browser.");
    }

    [TestMethod]
    public void WithoutAutoDetect_CarriesTheCounter()
    {
        // 0x0000FFFF + 1 must roll over into the next byte, not stop at the first non-zero write.
        var cleared = DefaultConnectionSettings.WithoutAutoDetect(Blob(0x08, counter: 0x0000FFFF));
        Assert.AreEqual(0x00, cleared[4]);
        Assert.AreEqual(0x01, cleared[5]);
        Assert.AreEqual(0x00, cleared[6]);
        Assert.AreEqual(0x00, cleared[7]);
    }

    [TestMethod]
    public void WithAutoDetect_SetsTheBit()
    {
        var set = DefaultConnectionSettings.WithAutoDetect(Blob(0x01));
        Assert.IsTrue(DefaultConnectionSettings.IsAutoDetectEnabled(set));
        Assert.IsTrue(DefaultConnectionSettings.IsManualProxyEnabled(set));
    }

    [TestMethod]
    public void WithFlags_FromNull_ProducesAWellFormedTemplate()
    {
        var built = DefaultConnectionSettings.WithFlags(null, set: DefaultConnectionSettings.ManualProxyFlag);
        Assert.IsTrue(DefaultConnectionSettings.IsWellFormed(built));
        Assert.IsTrue(DefaultConnectionSettings.IsManualProxyEnabled(built));
    }

    [TestMethod]
    public void WithFlags_FromShortBlob_ProducesAWellFormedTemplate()
    {
        var built = DefaultConnectionSettings.WithFlags(new byte[2], set: DefaultConnectionSettings.AutoDetectFlag);
        Assert.IsTrue(DefaultConnectionSettings.IsWellFormed(built));
        Assert.IsTrue(DefaultConnectionSettings.IsAutoDetectEnabled(built));
    }

    [TestMethod]
    public void RestoreFlags_PutsBackOnlyTheFlagsByte()
    {
        var original = Blob(0x0B, counter: 0x00000001);
        var current = Blob(0x03, counter: 0x00000009);
        current[10] = 0xAB; // a bypass-list byte the user changed after this proxy started

        var restored = DefaultConnectionSettings.RestoreFlags(current, original);

        Assert.AreEqual(0x0B, DefaultConnectionSettings.GetFlags(restored));
        Assert.AreEqual(0xAB, restored[10], "A concurrent change to the bypass list must not be reverted.");
        Assert.AreEqual(0x03, DefaultConnectionSettings.GetFlags(current), "The input must not be mutated.");
    }

    [TestMethod]
    public void RestoreFlags_WithoutASnapshot_ReturnsTheCurrentValueCopy()
    {
        var current = Blob(0x08);
        var restored = DefaultConnectionSettings.RestoreFlags(current, null);
        Assert.AreEqual(0x08, DefaultConnectionSettings.GetFlags(restored));
        Assert.AreNotSame(current, restored);
    }

    [TestMethod]
    public void RestoreFlags_WithoutACurrentValue_ReturnsATemplate()
    {
        var restored = DefaultConnectionSettings.RestoreFlags(null, Blob(0x08));
        Assert.IsTrue(DefaultConnectionSettings.IsWellFormed(restored));
    }

    [TestMethod]
    public void DescribeFlags_NamesEverySetBit()
    {
        var names = DefaultConnectionSettings.DescribeFlags(Blob(0x0D));
        CollectionAssert.Contains((System.Collections.ICollection)names, "ManualProxy");
        CollectionAssert.Contains((System.Collections.ICollection)names, "AutoConfigScript");
        CollectionAssert.Contains((System.Collections.ICollection)names, "AutoDetect(WPAD)");
        Assert.AreEqual(3, names.Count);
    }

    [TestMethod]
    public void Constants_MatchTheDocumentedBitPositions()
    {
        var flagsOffset = DefaultConnectionSettings.FlagsOffset;
        var manualProxyFlag = DefaultConnectionSettings.ManualProxyFlag;
        var autoConfigFlag = DefaultConnectionSettings.AutoConfigFlag;
        var autoDetectFlag = DefaultConnectionSettings.AutoDetectFlag;
        Assert.AreEqual(8, flagsOffset);
        Assert.AreEqual(0x01, manualProxyFlag);
        Assert.AreEqual(0x04, autoConfigFlag);
        Assert.AreEqual(0x08, autoDetectFlag);
    }
}
