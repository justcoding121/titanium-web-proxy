using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

[TestClass]
public class SystemProxyBypassTests
{
    [TestMethod]
    public void Parse_Null_ReturnsEmptyThatBypassesNothing()
    {
        var bypass = SystemProxyBypass.Parse(null);
        Assert.AreEqual(0, bypass.Count);
        Assert.IsFalse(bypass.BypassLoopback);
        Assert.IsFalse(bypass.BypassLocalNames);
        Assert.IsFalse(bypass.IsBypassed("example.com", 80));
    }

    [TestMethod]
    public void Parse_Blank_ReturnsTheSharedEmptyInstance()
    {
        Assert.AreSame(SystemProxyBypass.Empty, SystemProxyBypass.Parse("   "));
        Assert.AreSame(SystemProxyBypass.Empty, SystemProxyBypass.Parse(""));
    }

    [TestMethod]
    public void IsBypassed_Loopback_IsBypassedByDefault()
    {
        var bypass = SystemProxyBypass.Parse("example.com");
        Assert.IsTrue(bypass.IsBypassed("127.0.0.1", 80), "WinINet bypasses loopback unless told otherwise.");
        Assert.IsTrue(bypass.IsBypassed("::1", 443));
        Assert.IsFalse(bypass.IsBypassed("10.0.0.1", 80));
    }

    [TestMethod]
    public void IsBypassed_LoopbackRule_SendsLoopbackThroughTheProxy()
    {
        var bypass = SystemProxyBypass.Parse("<-loopback>");
        Assert.IsTrue(bypass.BypassLoopback);
        Assert.IsFalse(bypass.IsBypassed("127.0.0.1", 80),
            "<-loopback> removes the implicit loopback bypass.");
        Assert.IsFalse(bypass.IsBypassed("::1", 80));
    }

    [TestMethod]
    public void IsBypassed_LoopbackRule_IsCaseInsensitiveAndTrimmed()
    {
        var bypass = SystemProxyBypass.Parse("  <-LoopBack>  ");
        Assert.IsTrue(bypass.BypassLoopback);
        Assert.IsFalse(bypass.IsBypassed("127.0.0.1", 80));
    }

    [TestMethod]
    public void IsBypassed_LocalRule_MatchesSingleLabelHosts()
    {
        var bypass = SystemProxyBypass.Parse("<local>");
        Assert.IsTrue(bypass.BypassLocalNames);
        Assert.IsTrue(bypass.IsBypassed("intranet", 80));
        Assert.IsFalse(bypass.IsBypassed("intranet.example.com", 80));
    }

    [TestMethod]
    public void IsBypassed_ExactHost_MatchesOnlyThatHost()
    {
        var bypass = SystemProxyBypass.Parse("example.com");
        Assert.IsTrue(bypass.IsBypassed("example.com", 80));
        Assert.IsTrue(bypass.IsBypassed("EXAMPLE.COM", 80));
        Assert.IsTrue(bypass.IsBypassed("example.com.", 80), "A trailing root dot is the same host.");
        Assert.IsFalse(bypass.IsBypassed("www.example.com", 80),
            "A bare host entry does not match subdomains, matching every platform's own matcher.");
    }

    [TestMethod]
    public void IsBypassed_LeadingDotSuffix_MatchesHostAndSubdomains()
    {
        var bypass = SystemProxyBypass.Parse(".example.com");
        Assert.IsTrue(bypass.IsBypassed("example.com", 80));
        Assert.IsTrue(bypass.IsBypassed("a.b.example.com", 80));
        Assert.IsFalse(bypass.IsBypassed("notexample.com", 80));
        Assert.IsFalse(bypass.IsBypassed("example.com.evil.test", 80));
    }

    [TestMethod]
    public void IsBypassed_WildcardSuffix_IsTreatedAsALeadingDot()
    {
        var bypass = SystemProxyBypass.Parse("*.corp.example");
        Assert.IsTrue(bypass.IsBypassed("host.corp.example", 80));
        Assert.IsTrue(bypass.IsBypassed("corp.example", 80));
        Assert.IsFalse(bypass.IsBypassed("corp.example.evil", 80));
    }

    [TestMethod]
    public void IsBypassed_Cidr_MatchesAddressRange()
    {
        var bypass = SystemProxyBypass.Parse("10.0.0.0/8;2001:db8::/32");
        Assert.IsTrue(bypass.IsBypassed("10.20.30.40", 80));
        Assert.IsFalse(bypass.IsBypassed("11.0.0.1", 80));
        Assert.IsTrue(bypass.IsBypassed("2001:db8::1", 443));
        Assert.IsFalse(bypass.IsBypassed("2001:db9::1", 443));
        Assert.IsFalse(bypass.IsBypassed("example.com", 80));
    }

    [TestMethod]
    public void IsBypassed_BareAddress_MatchesOnlyThatAddress()
    {
        var bypass = SystemProxyBypass.Parse("192.168.1.9");
        Assert.IsTrue(bypass.IsBypassed("192.168.1.9", 80));
        Assert.IsFalse(bypass.IsBypassed("192.168.1.10", 80));
    }

    [TestMethod]
    public void IsBypassed_HostWithPort_RequiresThatPort()
    {
        var bypass = SystemProxyBypass.Parse("example.com:8443");
        Assert.IsTrue(bypass.IsBypassed("example.com", 8443));
        Assert.IsFalse(bypass.IsBypassed("example.com", 443),
            "An entry that names a port must not match a different one.");
        Assert.IsTrue(bypass.IsBypassed("example.com", 0),
            "A caller that does not know the port still matches the entry.");
    }

    [TestMethod]
    public void IsBypassed_BracketedIpv6WithPort_Parses()
    {
        var bypass = SystemProxyBypass.Parse("[2001:db8::1]:8080");
        Assert.IsTrue(bypass.IsBypassed("2001:db8::1", 8080));
        Assert.IsFalse(bypass.IsBypassed("2001:db8::1", 443));
    }

    [TestMethod]
    public void IsBypassed_SingleWildcard_BypassesEverything()
    {
        var bypass = SystemProxyBypass.Parse("*");
        Assert.IsTrue(bypass.MatchesEverything);
        Assert.IsTrue(bypass.IsBypassed("anything.example", 443));
    }

    [TestMethod]
    public void Parse_SplitsOnSemicolonAndComma()
    {
        var bypass = SystemProxyBypass.Parse("a.example;b.example,c.example");
        Assert.AreEqual(3, bypass.Count);
        Assert.IsTrue(bypass.IsBypassed("c.example", 80));
    }

    [TestMethod]
    public void Parse_MalformedEntries_AreDroppedWithoutThrowing()
    {
        var bypass = SystemProxyBypass.Parse(";;[::1;example.com:notaport;ok.example");
        Assert.IsTrue(bypass.IsBypassed("ok.example", 80));
        Assert.IsFalse(bypass.IsBypassed("example.com", 80));
    }

    [TestMethod]
    public void IsBypassed_NullOrEmptyHost_IsNeverBypassed()
    {
        var bypass = SystemProxyBypass.Parse("*");
        Assert.IsFalse(bypass.IsBypassed(null, 80));
        Assert.IsFalse(bypass.IsBypassed("", 80));
    }

    [TestMethod]
    public void IsBypassed_Ipv4MappedIpv6_MatchesTheIpv4Entry()
    {
        var bypass = SystemProxyBypass.Parse("::ffff:10.1.2.3");
        Assert.IsTrue(bypass.IsBypassed("10.1.2.3", 80));
    }
}
