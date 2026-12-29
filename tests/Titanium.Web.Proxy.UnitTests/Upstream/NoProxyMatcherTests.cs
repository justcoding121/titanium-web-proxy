using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

[TestClass]
public class NoProxyMatcherTests
{
    private static readonly string[] ExpectedEntries = new[] { "a.example", "b.example", "c.example", "d.example" };
    [TestMethod]
    public void IsMatch_EmptyValue_MatchesNothing()
    {
        Assert.IsFalse(NoProxyMatcher.IsMatch(null, "example.com", 443));
        Assert.IsFalse(NoProxyMatcher.IsMatch("   ", "example.com", 443));
    }

    [TestMethod]
    public void IsMatch_EmptyHost_MatchesNothing()
    {
        Assert.IsFalse(NoProxyMatcher.IsMatch("*", null, 443));
        Assert.IsFalse(NoProxyMatcher.IsMatch("*", "", 443));
    }

    [TestMethod]
    public void IsMatch_SingleWildcard_MatchesEverything()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("*", "anything.example", 443));
    }

    [TestMethod]
    public void IsMatch_ExactHost_MatchesEveryPort()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("example.com", "example.com", 80));
        Assert.IsTrue(NoProxyMatcher.IsMatch("example.com", "example.com", 443),
            "NO_PROXY entries without a port match every port; that is what makes one entry cover HTTP and HTTPS.");
        Assert.IsTrue(NoProxyMatcher.IsMatch("example.com", "EXAMPLE.COM", 443));
        Assert.IsFalse(NoProxyMatcher.IsMatch("example.com", "www.example.com", 443));
    }

    [TestMethod]
    public void IsMatch_HostWithPort_RequiresThatPort()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("example.com:8080", "example.com", 8080));
        Assert.IsFalse(NoProxyMatcher.IsMatch("example.com:8080", "example.com", 443));
    }

    [TestMethod]
    public void IsMatch_LeadingDot_MatchesSubdomainsOnly()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch(".example.com", "api.example.com", 443));
        Assert.IsTrue(NoProxyMatcher.IsMatch(".example.com", "example.com", 443));
        Assert.IsFalse(NoProxyMatcher.IsMatch(".example.com", "notexample.com", 443));
        Assert.IsFalse(NoProxyMatcher.IsMatch(".example.com", "example.com.evil", 443));
    }

    [TestMethod]
    public void IsMatch_WildcardPrefix_MatchesSubdomainsOnly()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("*.corp.example", "host.corp.example", 80));
        Assert.IsTrue(NoProxyMatcher.IsMatch("*.corp.example", "corp.example", 80));
        Assert.IsFalse(NoProxyMatcher.IsMatch("*.corp.example", "corp.example.evil", 80));
    }

    [TestMethod]
    public void IsMatch_Cidr_MatchesAddresses()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("10.0.0.0/8", "10.9.8.7", 80));
        Assert.IsFalse(NoProxyMatcher.IsMatch("10.0.0.0/8", "11.0.0.1", 80));
        Assert.IsTrue(NoProxyMatcher.IsMatch("2001:db8::/32", "2001:db8::5", 443));
    }

    [TestMethod]
    public void IsMatch_CidrWithPort_RequiresThePort()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("10.0.0.0/8:8080", "10.1.1.1", 8080));
        Assert.IsFalse(NoProxyMatcher.IsMatch("10.0.0.0/8:8080", "10.1.1.1", 80));
    }

    [TestMethod]
    public void IsMatch_BareAddress_MatchesExactly()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("127.0.0.1", "127.0.0.1", 80));
        Assert.IsFalse(NoProxyMatcher.IsMatch("127.0.0.1", "127.0.0.2", 80));
    }

    [TestMethod]
    public void IsMatch_BracketedIpv6WithPort_Parses()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("[::1]:8080", "::1", 8080));
        Assert.IsFalse(NoProxyMatcher.IsMatch("[::1]:8080", "::1", 80));
    }

    [TestMethod]
    public void IsMatch_MultipleEntries_AnyMatchWins()
    {
        var list = "localhost,127.0.0.1,.corp.example,10.0.0.0/8";
        Assert.IsTrue(NoProxyMatcher.IsMatch(list, "localhost", 80));
        Assert.IsTrue(NoProxyMatcher.IsMatch(list, "a.corp.example", 443));
        Assert.IsTrue(NoProxyMatcher.IsMatch(list, "10.5.5.5", 443));
        Assert.IsFalse(NoProxyMatcher.IsMatch(list, "public.example", 443));
    }

    [TestMethod]
    public void SplitEntries_AcceptsCommasSpacesSemicolonsAndTabs()
    {
        var entries = NoProxyMatcher.SplitEntries(" a.example,b.example c.example;\td.example ");
        CollectionAssert.AreEqual(ExpectedEntries,
            System.Linq.Enumerable.ToArray(entries));
        Assert.AreEqual(0, NoProxyMatcher.SplitEntries(null).Count);
    }

    [TestMethod]
    public void IsMatch_TrailingRootDot_IsIgnored()
    {
        Assert.IsTrue(NoProxyMatcher.IsMatch("example.com", "example.com.", 443));
    }

    [TestMethod]
    public void IsMatch_PortOutOfRange_FallsBackToNameMatching()
    {
        // "example.com:99999" has no usable port, so the whole entry is treated as a name pattern and
        // simply does not match - it must not throw or match wildly.
        Assert.IsFalse(NoProxyMatcher.IsMatch("example.com:99999", "example.com", 443));
    }
}
