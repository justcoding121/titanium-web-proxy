using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

[TestClass]
public class PacDirectiveTests
{
    [DataTestMethod]
    [DataRow("PROXY 10.0.0.1:8080", PacDirectiveKind.Proxy, "10.0.0.1", 8080)]
    [DataRow("proxy 10.0.0.1:8080", PacDirectiveKind.Proxy, "10.0.0.1", 8080)]
    [DataRow("HTTPS 10.0.0.1:443", PacDirectiveKind.Https, "10.0.0.1", 443)]
    [DataRow("SOCKS 10.0.0.1:1080", PacDirectiveKind.Socks4, "10.0.0.1", 1080)]
    [DataRow("SOCKS4 10.0.0.1:1080", PacDirectiveKind.Socks4, "10.0.0.1", 1080)]
    [DataRow("SOCKS5 10.0.0.1:1080", PacDirectiveKind.Socks5, "10.0.0.1", 1080)]
    [DataRow("SOCKS5 [2001:db8::1]:1080", PacDirectiveKind.Socks5, "2001:db8::1", 1080)]
    public void TryParse_RecognizesEveryAccessMethod(string text, PacDirectiveKind kind, string host, int port)
    {
        Assert.IsTrue(PacDirective.TryParse(text, out var directive));
        Assert.AreEqual(kind, directive.Kind);
        Assert.AreEqual(host, directive.HostName);
        Assert.AreEqual(port, directive.Port);
    }

    [TestMethod]
    public void TryParse_Direct_HasNoEndpoint()
    {
        Assert.IsTrue(PacDirective.TryParse("DIRECT", out var directive));
        Assert.AreEqual(PacDirectiveKind.Direct, directive.Kind);
        Assert.AreEqual(string.Empty, directive.HostName);
        Assert.AreEqual(0, directive.Port);
        Assert.AreEqual("DIRECT", directive.ToString());
    }

    [TestMethod]
    public void TryParse_HostWithoutPort_UsesTheMethodDefault()
    {
        Assert.IsTrue(PacDirective.TryParse("PROXY proxy.example", out var proxy));
        Assert.AreEqual(8080, proxy.Port);

        Assert.IsTrue(PacDirective.TryParse("HTTPS proxy.example", out var https));
        Assert.AreEqual(443, https.Port);

        Assert.IsTrue(PacDirective.TryParse("SOCKS5 proxy.example", out var socks));
        Assert.AreEqual(1080, socks.Port);
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("PROXY")]
    [DataRow("PROXY ")]
    [DataRow("BOGUS 10.0.0.1:8080")]
    [DataRow("PROXY ::1:8080")]
    [DataRow("PROXY 10.0.0.1:0")]
    [DataRow("PROXY 10.0.0.1:99999")]
    [DataRow("DIRECT 10.0.0.1:8080")]
    public void TryParse_Malformed_IsRejected(string text)
    {
        Assert.IsFalse(PacDirective.TryParse(text, out _));
    }

    [TestMethod]
    public void TryParse_Null_IsRejected()
    {
        Assert.IsFalse(PacDirective.TryParse(null, out _));
    }

    [TestMethod]
    public void ParseList_EmptyInput_IsDirect()
    {
        foreach (var input in new[] { null, "", "   ", ";;" })
        {
            var parsed = PacDirective.ParseList(input);
            Assert.AreEqual(1, parsed.Count);
            Assert.AreEqual(PacDirectiveKind.Direct, parsed[0].Kind);
        }
    }

    [TestMethod]
    public void ParseList_MixedDirectives_KeepOrderAndDropGarbage()
    {
        var parsed = PacDirective.ParseList("PROXY a:80 ; garbage ; SOCKS5 b:1080; DIRECT");
        Assert.AreEqual(3, parsed.Count);
        Assert.AreEqual("a", parsed[0].HostName);
        Assert.AreEqual("b", parsed[1].HostName);
        Assert.AreEqual(PacDirectiveKind.Direct, parsed[2].Kind);
    }

    [TestMethod]
    public void ParseList_AppendsDirectWhenAbsent()
    {
        var parsed = PacDirective.ParseList("PROXY a:80");
        Assert.AreEqual(2, parsed.Count);
        Assert.AreEqual(PacDirectiveKind.Direct, parsed[^1].Kind);
    }

    [TestMethod]
    public void DefaultPort_MatchesTheSpecifiedConvention()
    {
        Assert.AreEqual(8080, PacDirective.DefaultPort(PacDirectiveKind.Proxy));
        Assert.AreEqual(443, PacDirective.DefaultPort(PacDirectiveKind.Https));
        Assert.AreEqual(1080, PacDirective.DefaultPort(PacDirectiveKind.Socks4));
        Assert.AreEqual(1080, PacDirective.DefaultPort(PacDirectiveKind.Socks5));
    }

    [TestMethod]
    public void ToCandidate_MapsEveryKindToItsWireProtocol()
    {
        Assert.IsTrue(PacDirective.ParseList("DIRECT")[0].ToCandidate().IsDirect);

        Assert.AreEqual(Models.ExternalProxyType.Http,
            PacDirective.ParseList("PROXY a:1")[0].ToCandidate().ProxyType);
        Assert.AreEqual(Models.ExternalProxyType.Https,
            PacDirective.ParseList("HTTPS a:1")[0].ToCandidate().ProxyType);
        Assert.AreEqual(Models.ExternalProxyType.Socks4,
            PacDirective.ParseList("SOCKS4 a:1")[0].ToCandidate().ProxyType);
        Assert.AreEqual(Models.ExternalProxyType.Socks5,
            PacDirective.ParseList("SOCKS5 a:1")[0].ToCandidate().ProxyType);
    }

    [TestMethod]
    public void ToString_RendersTheDirectiveForm()
    {
        Assert.IsTrue(PacDirective.TryParse("SOCKS5 10.0.0.1:1080", out var directive));
        Assert.AreEqual("SOCKS5 10.0.0.1:1080", directive.ToString());
    }
}

[TestClass]
public class PacFailoverPlanTests
{
    [TestMethod]
    public void FromDirectives_Empty_IsASingleDirect()
    {
        var plan = PacFailoverPlan.FromDirectives(null);
        Assert.AreEqual(1, plan.Count);
        Assert.IsTrue(plan.StartsDirect);
    }

    [TestMethod]
    public void CandidateAt_OutOfRange_ClampsToTheFinalDirect()
    {
        var plan = PacFailoverPlan.FromDirectives("PROXY a:80");
        Assert.AreEqual(2, plan.Count);
        Assert.AreEqual("a", plan.CandidateAt(0).HostName);
        Assert.IsTrue(plan.CandidateAt(1).IsDirect);
        Assert.IsTrue(plan.CandidateAt(99).IsDirect,
            "An out-of-range attempt must never skip the terminal DIRECT.");
        Assert.IsFalse(plan.CandidateAt(-1).IsDirect, "Negative attempts clamp to the first candidate.");
    }

    [TestMethod]
    public void Constructor_NullOrEmpty_IsDirect()
    {
        Assert.IsTrue(new PacFailoverPlan([]).StartsDirect);
        Assert.ThrowsExactly<ArgumentNullException>(() => new PacFailoverPlan(null!));
    }

    [TestMethod]
    public void Constructor_PreservesTheCandidateOrder()
    {
        var candidates = new List<Upstream.SystemProxyCandidate>
        {
            Upstream.SystemProxyCandidate.Create("a", 80),
            Upstream.SystemProxyCandidate.Direct,
        };

        var plan = new PacFailoverPlan(candidates);
        Assert.AreEqual(2, plan.Count);
        CollectionAssert.AreEqual(candidates, (System.Collections.ICollection)plan.Candidates);
    }
}
