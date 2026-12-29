using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

[TestClass]
public class SystemProxyPacHelperTests
{
    [TestMethod]
    public void ScutilIndicatesPacOrWpad_DetectsPacEnable()
    {
        const string pac = """
            <dictionary> {
              HTTPEnable : 1
              HTTPPort : 8866
              HTTPProxy : 127.0.0.1
              ProxyAutoConfigEnable : 1
            }
            """;
        Assert.IsTrue(SystemProxyPacHelper.ScutilIndicatesPacOrWpad(pac));
    }

    [TestMethod]
    public void ScutilIndicatesPacOrWpad_DetectsWpad()
    {
        const string wpad = """
            ProxyAutoDiscoveryEnable : 1
            HTTPEnable : 0
            """;
        Assert.IsTrue(SystemProxyPacHelper.ScutilIndicatesPacOrWpad(wpad));
    }

    [TestMethod]
    public void ScutilIndicatesPacOrWpad_ManualProxyOnly_IsFalse()
    {
        const string manual = """
            HTTPEnable : 1
            HTTPPort : 8866
            HTTPProxy : 127.0.0.1
            ProxyAutoConfigEnable : 0
            SOCKSEnable : 0
            """;
        Assert.IsFalse(SystemProxyPacHelper.ScutilIndicatesPacOrWpad(manual));
        Assert.IsFalse(SystemProxyPacHelper.ScutilIndicatesPacOrWpad(""));
        Assert.IsFalse(SystemProxyPacHelper.ScutilIndicatesPacOrWpad(null));
    }

    [TestMethod]
    public void ScutilIndicatesPacOrWpad_AcceptsTheTrueAndYesSpellings()
    {
        Assert.IsTrue(SystemProxyPacHelper.ScutilIndicatesPacOrWpad("ProxyAutoConfigEnable : true"));
        Assert.IsTrue(SystemProxyPacHelper.ScutilIndicatesPacOrWpad("ProxyAutoDiscoveryEnable : YES"));
        Assert.IsFalse(SystemProxyPacHelper.ScutilIndicatesPacOrWpad("ProxyAutoConfigEnable : 0"));
        Assert.IsFalse(SystemProxyPacHelper.ScutilIndicatesPacOrWpad("SomeOtherKey : 1"));
    }

    /// <summary>
    ///     The WPAD warning is derived from the detection, so the two can never disagree. On a host with no
    ///     Windows Internet Options the detection is false and no warning is produced; the assertion is
    ///     written to hold either way, because it is the relationship that matters.
    /// </summary>
    [TestMethod]
    public void DescribeWpadWarning_IsConsistentWithTheDetection()
    {
        var detected = SystemProxyPacHelper.IsWpadOnlyConfiguration();
        var warning = SystemProxyPacHelper.DescribeWpadWarning();

        Assert.AreEqual(detected, warning is not null,
            "A warning must exist exactly when a WPAD-only configuration was detected.");

        if (warning is not null) StringAssert.Contains(warning, "WPAD");
    }

    [TestMethod]
    public void IsWpadOnlyConfiguration_DoesNotThrowOnAnyHost()
    {
        // A read-only probe of the current user's Internet Options; it may legitimately be false.
        Assert.IsFalse(SystemProxyPacHelper.IsWpadOnlyConfiguration() && !OperatingSystem.IsWindows(),
            "Only Windows carries the WinINet connection-settings blob.");
    }

    [TestMethod]
    public void HasActivePacScript_DoesNotThrowOnAnyHost()
    {
        bool result = SystemProxyPacHelper.HasActivePacScript();
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            Assert.IsFalse(result, "Only Windows and macOS carry PAC settings.");
        }

        Assert.AreEqual(result, SystemProxyPacHelper.HasActivePacScript(), "Repeated probes must agree.");
    }
}
