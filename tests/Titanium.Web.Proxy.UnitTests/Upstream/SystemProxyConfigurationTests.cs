using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

[TestClass]
public class SystemProxyConfigurationTests
{
    [TestMethod]
    public void ParseProxyList_MixedEntries_KeepTheirWireProtocol()
    {
        var entries = SystemProxyConfiguration.ParseProxyList("http=10.0.0.1:8080;https=10.0.0.2:8443;socks=10.0.0.3:1080");

        Assert.AreEqual(4, entries.Count, "A SOCKS entry also serves the HTTPS destination.");
        Assert.AreEqual(ExternalProxyProtocol.Http, entries[0].Protocol);
        Assert.AreEqual("10.0.0.1", entries[0].Candidate.HostName);
        Assert.AreEqual(8080, entries[0].Candidate.Port);
        Assert.AreEqual(ExternalProxyType.Http, entries[0].Candidate.ProxyType);

        Assert.AreEqual(ExternalProxyProtocol.Https, entries[1].Protocol);
        Assert.AreEqual(8443, entries[1].Candidate.Port);

        Assert.AreEqual(ExternalProxyType.Socks5, entries[2].Candidate.ProxyType);
        Assert.AreEqual(ExternalProxyProtocol.Http, entries[2].Protocol);
        Assert.AreEqual(ExternalProxyType.Socks5, entries[3].Candidate.ProxyType);
        Assert.AreEqual(ExternalProxyProtocol.Https, entries[3].Protocol);
    }

    [TestMethod]
    public void ParseProxyList_BareHostPort_AppliesToBothProtocols()
    {
        var entries = SystemProxyConfiguration.ParseProxyList("10.0.0.9:3128");
        Assert.AreEqual(2, entries.Count);
        Assert.AreEqual(ExternalProxyProtocol.Http, entries[0].Protocol);
        Assert.AreEqual(ExternalProxyProtocol.Https, entries[1].Protocol);
        Assert.AreEqual(3128, entries[0].Candidate.Port);
    }

    [TestMethod]
    public void ParseProxyList_Socks4_ParsesAsSocks4()
    {
        var entries = SystemProxyConfiguration.ParseProxyList("socks4=10.0.0.4:1081");
        Assert.AreEqual(ExternalProxyType.Socks4, entries[0].Candidate.ProxyType);
    }

    [TestMethod]
    public void ParseProxyList_FtpEntry_MapsToHttp()
    {
        var entries = SystemProxyConfiguration.ParseProxyList("ftp=10.0.0.5:2121");
        Assert.AreEqual(ExternalProxyProtocol.Http, entries[0].Protocol);
        Assert.AreEqual(2121, entries[0].Candidate.Port);
    }

    [TestMethod]
    public void ParseProxyList_UnknownProtocolPrefix_IsDropped()
    {
        var entries = SystemProxyConfiguration.ParseProxyList("gopher=10.0.0.6:70;http=10.0.0.7:8080");
        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual("10.0.0.7", entries[0].Candidate.HostName);
    }

    [TestMethod]
    public void ParseProxyList_MalformedEntry_DoesNotDiscardTheRest()
    {
        var entries = SystemProxyConfiguration.ParseProxyList("http=;https=10.0.0.8:8443");
        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(8443, entries[0].Candidate.Port);
    }

    [TestMethod]
    public void ParseProxyList_NullOrBlank_ReturnsEmpty()
    {
        Assert.AreEqual(0, SystemProxyConfiguration.ParseProxyList(null).Count);
        Assert.AreEqual(0, SystemProxyConfiguration.ParseProxyList("   ").Count);
    }

    [TestMethod]
    public void TryParseAuthority_AcceptsHostPortBareHostAndUrlForms()
    {
        Assert.IsTrue(SystemProxyConfiguration.TryParseAuthority("10.0.0.1:8080", out var host, out var port));
        Assert.AreEqual("10.0.0.1", host);
        Assert.AreEqual(8080, port);

        Assert.IsTrue(SystemProxyConfiguration.TryParseAuthority("[::1]:3128", out var v6, out var v6Port));
        Assert.AreEqual("::1", v6);
        Assert.AreEqual(3128, v6Port);

        Assert.IsTrue(SystemProxyConfiguration.TryParseAuthority("http://proxy.example:9090/", out var urlHost,
            out var urlPort));
        Assert.AreEqual("proxy.example", urlHost);
        Assert.AreEqual(9090, urlPort);

        Assert.IsTrue(SystemProxyConfiguration.TryParseAuthority("proxy.example", out var bare, out var barePort));
        Assert.AreEqual("proxy.example", bare);
        Assert.AreEqual(8080, barePort);
    }

    [TestMethod]
    public void TryParseAuthority_DefaultPortFollowsTheScheme()
    {
        Assert.IsTrue(SystemProxyConfiguration.TryParseAuthority("https://proxy.example", out _, out var secure));
        Assert.AreEqual(443, secure);

        Assert.IsTrue(SystemProxyConfiguration.TryParseAuthority("socks5://proxy.example", out _, out var socks));
        Assert.AreEqual(1080, socks);
    }

    [TestMethod]
    public void TryParseAuthority_RejectsEmptyAndAmbiguousIpv6()
    {
        Assert.IsFalse(SystemProxyConfiguration.TryParseAuthority("", out _, out _));
        Assert.IsFalse(SystemProxyConfiguration.TryParseAuthority("   ", out _, out _));
        Assert.IsFalse(SystemProxyConfiguration.TryParseAuthority("::1:8080", out _, out _),
            "An unbracketed IPv6 literal with a trailing colon is ambiguous and must be rejected.");
    }

    [TestMethod]
    public void FindStatic_PrefersTheMatchingProtocol()
    {
        var settings = new SystemProxyConfiguration();
        settings.WithProxy(ExternalProxyProtocol.Http, SystemProxyCandidate.Create("http.example", 8080));

        Assert.AreEqual("http.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.IsNull(settings.FindStatic(isHttps: true),
            "A protocol with no entry routes directly; a bare host:port setting records both protocols.");

        settings.WithProxy(ExternalProxyProtocol.Https, SystemProxyCandidate.Create("secure.example", 8443));
        Assert.AreEqual("secure.example", settings.FindStatic(isHttps: true)!.HostName);
        Assert.AreEqual("http.example", settings.FindStatic(isHttps: false)!.HostName);
    }

    [TestMethod]
    public void FindStatic_NoEntries_ReturnsNull()
    {
        Assert.IsNull(new SystemProxyConfiguration().FindStatic(isHttps: true));
    }

    [TestMethod]
    public void IsEmpty_ReflectsProxyScriptAndDiscoveryState()
    {
        var settings = new SystemProxyConfiguration();
        Assert.IsTrue(settings.IsEmpty);

        settings.WithProxy(ExternalProxyProtocol.Http, SystemProxyCandidate.Create("proxy.example", 8080));
        Assert.IsFalse(settings.IsEmpty);

        var scriptOnly = new SystemProxyConfiguration { AutoConfigUrl = new Uri("http://wpad.example/proxy.pac") };
        Assert.IsFalse(scriptOnly.IsEmpty);

        var detectOnly = new SystemProxyConfiguration { AutoDetect = true };
        Assert.IsFalse(detectOnly.IsEmpty);
    }

    [TestMethod]
    public void WithBypass_ParsesIntoTheBypassList()
    {
        var settings = new SystemProxyConfiguration().WithBypass("<local>;*.corp");
        Assert.IsTrue(settings.Bypass.BypassLocalNames);
        Assert.IsTrue(settings.Bypass.IsBypassed("host.corp", 80));
        Assert.AreEqual("<local>;*.corp", settings.RawBypass);
    }

    [TestMethod]
    public void ToString_DescribesTheSnapshotWithoutSecrets()
    {
        var settings = new SystemProxyConfiguration
        {
            Source = SystemProxySource.Gnome,
            AutoDetect = true,
        };
        settings.WithProxy(ExternalProxyProtocol.Http, SystemProxyCandidate.Create("proxy.example", 8080));
        settings.WithBypass("localhost");

        var text = settings.ToString();
        StringAssert.Contains(text, "Gnome");
        StringAssert.Contains(text, "static=1");
        StringAssert.Contains(text, "wpad");
        StringAssert.Contains(text, "bypass=1");
    }
}

[TestClass]
public class SystemProxyCandidateTests
{
    [TestMethod]
    public void Create_RejectsEmptyHostAndOutOfRangePort()
    {
        Assert.ThrowsExactly<ArgumentException>(() => SystemProxyCandidate.Create(" ", 8080));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SystemProxyCandidate.Create("h", 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SystemProxyCandidate.Create("h", 70000));
    }

    [TestMethod]
    public void Direct_IsDirectAndHasNoExternalProxy()
    {
        Assert.IsTrue(SystemProxyCandidate.Direct.IsDirect);
        Assert.AreEqual("DIRECT", SystemProxyCandidate.Direct.ToString());
        Assert.IsNull(SystemProxyCandidate.Direct.ToExternalProxy());
    }

    [TestMethod]
    public void ToExternalProxy_PreservesTheWireProtocol()
    {
        var socks = SystemProxyCandidate.Create("10.0.0.1", 1080, ExternalProxyType.Socks5).ToExternalProxy()!;
        Assert.AreEqual(ExternalProxyType.Socks5, socks.ProxyType);
        Assert.IsFalse(socks.UseDefaultCredentials, "SOCKS has no challenge-response identity to fall back on.");

        var https = SystemProxyCandidate.Create("10.0.0.2", 8443, ExternalProxyType.Https).ToExternalProxy()!;
        Assert.AreEqual(ExternalProxyType.Https, https.ProxyType);
        Assert.IsTrue(https.UseDefaultCredentials);

        var http = SystemProxyCandidate.Create("10.0.0.3", 8080).ToExternalProxy()!;
        Assert.AreEqual(ExternalProxyType.Http, http.ProxyType);
        Assert.IsTrue(http.UseDefaultCredentials);
        StringAssert.Contains(http.ToString(), "10.0.0.3:8080");
    }

    [TestMethod]
    public void ToString_NamesTheProtocol()
    {
        StringAssert.Contains(SystemProxyCandidate.Create("h", 1, ExternalProxyType.Socks4).ToString(), "Socks4");
    }
}
