using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class MitmExclusionDefaultsTests
{
    [TestMethod]
    public void CreateSystemProxySettings_Merge_KeepsIdentityHost()
    {
        var settings = MitmExclusionDefaults.CreateSystemProxySettings(
            proxyLoopback: true,
            ["*.corp.example.com"],
            MitmExclusionMode.Merge);
        Assert.IsTrue(settings.BypassRules.Contains("login.live.com"));
        Assert.IsTrue(settings.BypassRules.Contains("*.corp.example.com"));
    }

    [TestMethod]
    public void SystemProxyBypassRules_DoNotBypassGitHubSoBrowserCaptureWorks()
    {
        Assert.IsFalse(MitmExclusionDefaults.SystemProxyBypassRules.Contains("github.com"));
        Assert.IsFalse(MitmExclusionDefaults.SystemProxyBypassRules.Any(r =>
            r.Contains("github", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(MitmExclusionDefaults.IsBuiltInSslBypass("github.com"));
        Assert.IsFalse(MitmExclusionDefaults.IsBuiltInSslBypass("api.github.com"));
    }

    [TestMethod]
    public void CreateSystemProxySettings_Replace_OmitsIdentityHostWhenRemoved()
    {
        var withoutIdentity = MitmExclusionDefaults.SystemProxyBypassRules
            .Where(r => r != "login.live.com")
            .ToList();
        var settings = MitmExclusionDefaults.CreateSystemProxySettings(
            proxyLoopback: true,
            withoutIdentity,
            MitmExclusionMode.Replace);
        Assert.IsFalse(settings.BypassRules.Contains("login.live.com"));
        Assert.IsTrue(settings.BypassRules.Contains("*.microsoftonline.com"));
        Assert.AreEqual(withoutIdentity.Count, settings.BypassRules.Count);
    }

    [TestMethod]
    public void ShouldDisableSslDecrypt_Merge_ForcesBuiltIn()
    {
        Assert.IsTrue(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "login.live.com", null, ["login.live.com"], MitmExclusionMode.Merge));
        Assert.IsTrue(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "content.dropbox.com", [], null, MitmExclusionMode.Merge));
    }

    [TestMethod]
    public void IsBuiltInSslBypass_AppleSafariServices_AreTunnelOnly()
    {
        Assert.IsTrue(MitmExclusionDefaults.IsBuiltInSslBypass("www.apple.com"));
        Assert.IsTrue(MitmExclusionDefaults.IsBuiltInSslBypass("api-safari-ause1c.smoot.apple.com"));
        Assert.IsTrue(MitmExclusionDefaults.IsBuiltInSslBypass("www.icloud.com"));
        Assert.IsFalse(MitmExclusionDefaults.IsBuiltInSslBypass("www.google.com"));
        Assert.IsTrue(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "www.apple.com", [], null, MitmExclusionMode.Merge));
    }

    [TestMethod]
    public void ShouldDisableSslDecrypt_Merge_DoesNotTreatLoopbackAsADecryptBypass()
    {
        Assert.IsFalse(MitmExclusionDefaults.IsBuiltInSslBypass("localhost"));
        Assert.IsFalse(MitmExclusionDefaults.IsBuiltInSslBypass("127.0.0.1"));
        Assert.IsFalse(MitmExclusionDefaults.IsBuiltInSslBypass("::1"));
        Assert.IsFalse(MitmExclusionDefaults.ShouldDisableSslDecrypt("localhost"));
        Assert.IsFalse(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "localhost", null, null, MitmExclusionMode.Merge));
        Assert.IsFalse(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "127.0.0.1", null, null, MitmExclusionMode.Merge));
        Assert.IsTrue(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "login.live.com", null, null, MitmExclusionMode.Merge));
    }

    [TestMethod]
    public void BuildProxyOverride_ProxyLoopbackTrue_OmitsExplicitLoopbackHosts()
    {
        var settings = MitmExclusionDefaults.CreateSystemProxySettings(proxyLoopback: true);
        var proxyOverride = settings.BuildProxyOverride("localhost;127.0.0.1;::1;*.corp");
        StringAssert.StartsWith(proxyOverride, "<-loopback>");
        foreach (var rule in proxyOverride.Split(';'))
        {
            Assert.IsFalse(rule.Equals("localhost", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(rule.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(rule.Equals("::1", StringComparison.OrdinalIgnoreCase));
        }

        StringAssert.Contains(proxyOverride, "*.corp");
        StringAssert.Contains(proxyOverride, "*.microsoftonline.com");

        var off = new SystemProxySettings { ProxyLoopback = false };
        off.BypassRules.Add("localhost");
        Assert.AreEqual("localhost", off.BuildProxyOverride(null));
    }

    [TestMethod]
    public void ShouldDisableSslDecrypt_Replace_HonorsCallerListOnly()
    {
        Assert.IsFalse(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "login.live.com", [], null, MitmExclusionMode.Replace));
        Assert.IsTrue(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "login.live.com", ["login.live.com"], null, MitmExclusionMode.Replace));
        Assert.IsFalse(MitmExclusionDefaults.ShouldDisableSslDecrypt(
            "content.dropbox.com", ["webex.com"], null, MitmExclusionMode.Replace));
    }
}
