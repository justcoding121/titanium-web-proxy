using System;
using System.Runtime.Versioning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     The platform configuration formats, exercised as pure text parsers so every case runs on any
///     host with no process launch, no registry access, and no desktop session.
/// </summary>
[TestClass]
public class MacOsProxyConfigurationParserTests
{
    private static readonly string[] RawExceptions = new[] { " *.corp ", "", "10.0.0.0/8" };
    private static readonly string[] ExpectedSplitExceptions = new[] { "a.example", "b.example", "c.example" };
    [TestMethod]
    public void Parse_ManualHttpAndHttps_ProducesStaticCandidates()
    {
        const string output = """
            <dictionary> {
              HTTPEnable : 1
              HTTPPort : 8080
              HTTPProxy : proxy.corp.example
              HTTPSEnable : 1
              HTTPSPort : 8443
              HTTPSProxy : secure.corp.example
              ProxyAutoConfigEnable : 0
              ProxyAutoDiscoveryEnable : 0
              SOCKSEnable : 0
            }
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);

        Assert.AreEqual(SystemProxySource.MacOs, settings.Source);
        Assert.IsNull(settings.AutoConfigUrl);
        Assert.IsFalse(settings.AutoDetect);
        Assert.AreEqual("proxy.corp.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(8080, settings.FindStatic(isHttps: false)!.Port);
        Assert.AreEqual("secure.corp.example", settings.FindStatic(isHttps: true)!.HostName);
        Assert.AreEqual(8443, settings.FindStatic(isHttps: true)!.Port);
    }

    [TestMethod]
    public void Parse_DisabledEntries_AreIgnored()
    {
        const string output = """
            HTTPEnable : 0
            HTTPProxy : ignored.example
            HTTPPort : 8080
            HTTPSEnable : 0
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);
        Assert.AreEqual(0, settings.Proxies.Count);
        Assert.IsTrue(settings.IsEmpty);
    }

    [TestMethod]
    public void Parse_PacUrl_IsCarriedAndSuppressesManualEntries()
    {
        const string output = """
            HTTPEnable : 1
            HTTPProxy : ignored.example
            HTTPPort : 8080
            ProxyAutoConfigEnable : 1
            ProxyAutoConfigURLString : http://wpad.corp.example/proxy.pac
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);

        Assert.AreEqual(new Uri("http://wpad.corp.example/proxy.pac"), settings.AutoConfigUrl);
        var normalized = MacOsProxyConfigurationParser.Normalize(settings);
        Assert.AreEqual(new Uri("http://wpad.corp.example/proxy.pac"), normalized.AutoConfigUrl);
        Assert.AreEqual(0, normalized.Proxies.Count, "A PAC script takes precedence over the manual entries.");
    }

    [TestMethod]
    public void Parse_AutoDiscovery_SetsTheWpadFlag()
    {
        const string output = """
            ProxyAutoDiscoveryEnable : 1
            ProxyAutoConfigEnable : 0
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);
        Assert.IsTrue(settings.AutoDetect);
    }

    [TestMethod]
    public void Parse_Socks_ServesBothProtocols()
    {
        const string output = """
            SOCKSEnable : 1
            SOCKSProxy : socks.corp.example
            SOCKSPort : 1080
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);
        var candidate = settings.FindStatic(isHttps: true);
        Assert.IsNotNull(candidate);
        Assert.AreEqual("socks.corp.example", candidate.HostName);
        Assert.AreEqual(1080, candidate.Port);
        Assert.AreEqual(Models.ExternalProxyType.Socks5, candidate.ProxyType);
        Assert.AreEqual(1080, settings.FindStatic(isHttps: false)!.Port);
    }

    [TestMethod]
    public void Parse_ExceptionsList_BecomesTheBypassList()
    {
        const string output = """
            ExceptionsList : <array> {
              0 : *.corp.example
              1 : 10.0.0.0/8
              2 : localhost
            }
            HTTPEnable : 1
            HTTPProxy : proxy.corp.example
            HTTPPort : 8080
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);

        Assert.AreEqual("*.corp.example;10.0.0.0/8;localhost", settings.RawBypass);
        Assert.IsTrue(settings.Bypass.IsBypassed("host.corp.example", 80));
        Assert.IsTrue(settings.Bypass.IsBypassed("10.5.5.5", 80));
        Assert.IsFalse(settings.Bypass.IsBypassed("public.example", 80));
    }

    [TestMethod]
    public void Parse_QuotedValues_AreUnquoted()
    {
        const string output = """
            HTTPEnable : 1
            HTTPProxy : "proxy.corp.example"
            HTTPPort : "8080"
            """;

        var settings = MacOsProxyConfigurationParser.Parse(output);
        Assert.AreEqual("proxy.corp.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(8080, settings.FindStatic(isHttps: false)!.Port);
    }

    [TestMethod]
    public void Parse_BlankOrMalformed_IsEmptyAndDoesNotThrow()
    {
        foreach (var input in new[] { null, "", "   ", "not a dictionary", "HTTPEnable : 1\nHTTPPort : notanumber" })
        {
            var settings = MacOsProxyConfigurationParser.Parse(input);
            Assert.AreEqual(0, settings.Proxies.Count, $"Input '{input}' must produce no proxy.");
        }
    }

    [TestMethod]
    public void Parse_PortOutOfRange_IsRejected()
    {
        const string output = """
            HTTPEnable : 1
            HTTPProxy : proxy.example
            HTTPPort : 70000
            """;

        Assert.AreEqual(0, MacOsProxyConfigurationParser.Parse(output).Proxies.Count);
    }

    [DataTestMethod]
    [DataRow("1", true)]
    [DataRow("true", true)]
    [DataRow("YES", true)]
    [DataRow("0", false)]
    [DataRow("false", false)]
    [DataRow("no", false)]
    [DataRow("", false)]
    public void IsEnabledValue_FollowsThePlatformConventions(string value, bool enabled)
    {
        Assert.AreEqual(enabled, MacOsProxyConfigurationParser.IsEnabledValue(value));
    }

    [TestMethod]
    public void SplitExceptions_HandlesCommasAndSemicolons()
    {
        CollectionAssert.AreEqual(ExpectedSplitExceptions,
            System.Linq.Enumerable.ToArray(MacOsProxyConfigurationParser.SplitExceptions("a.example, b.example; c.example")));
        Assert.AreEqual(0, MacOsProxyConfigurationParser.SplitExceptions(null).Count);
    }

    [TestMethod]
    public void FormatExceptions_RoundTripsThroughTheParser()
    {
        var formatted = MacOsProxyConfigurationParser.FormatExceptions(RawExceptions);
        Assert.AreEqual("*.corp;10.0.0.0/8", formatted);
        Assert.IsTrue(SystemProxyBypass.Parse(formatted).IsBypassed("x.corp", 80));
    }

    [TestMethod]
    public void Normalize_WithoutScript_ReturnsTheSameInstance()
    {
        var settings = new SystemProxyConfiguration();
        Assert.AreSame(settings, MacOsProxyConfigurationParser.Normalize(settings));
        Assert.ThrowsExactly<ArgumentNullException>(() => MacOsProxyConfigurationParser.Normalize(null!));
    }
}

[TestClass]
public class GnomeProxySettingsParserTests
{
    private static Func<string, string, string?> Lookup(System.Collections.Generic.Dictionary<string, string> values) =>
        (suffix, key) => values.TryGetValue(suffix + " " + key, out var value) ? value : null;

    [TestMethod]
    public void Parse_ManualMode_ProducesHttpAndHttps()
    {
        var values = new System.Collections.Generic.Dictionary<string, string>
        {
            [" mode"] = "'manual'",
            [" ignore-hosts"] = "['localhost', '*.corp']",
            [".http host"] = "'proxy.corp.example'",
            [".http port"] = "8080",
            [".http enabled"] = "true",
            [".https host"] = "'secure.corp.example'",
            [".https port"] = "8443",
        };

        var settings = GnomeProxySettingsParser.Parse(Lookup(values));

        Assert.AreEqual(SystemProxySource.Gnome, settings.Source);
        Assert.AreEqual("proxy.corp.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(8443, settings.FindStatic(isHttps: true)!.Port);
        Assert.AreEqual("localhost;*.corp", settings.RawBypass);
        Assert.IsTrue(settings.Bypass.IsBypassed("host.corp", 80));
    }

    [TestMethod]
    public void Parse_AutoMode_CarriesTheAutoConfigUrl()
    {
        var values = new System.Collections.Generic.Dictionary<string, string>
        {
            [" mode"] = "'auto'",
            [" autoconfig-url"] = "'http://wpad.corp.example/proxy.pac'",
            [".http host"] = "'ignored.example'",
            [".http port"] = "8080",
        };

        var settings = GnomeProxySettingsParser.Parse(Lookup(values));
        Assert.AreEqual(new Uri("http://wpad.corp.example/proxy.pac"), settings.AutoConfigUrl);
        Assert.AreEqual(0, settings.Proxies.Count, "In auto mode the script decides, not the static entries.");
    }

    [TestMethod]
    public void Parse_NoneMode_IsEmpty()
    {
        var values = new System.Collections.Generic.Dictionary<string, string> { [" mode"] = "'none'" };
        Assert.IsTrue(GnomeProxySettingsParser.Parse(Lookup(values)).IsEmpty);
    }

    [TestMethod]
    public void Parse_DisabledHttpEntry_IsIgnored()
    {
        var values = new System.Collections.Generic.Dictionary<string, string>
        {
            [" mode"] = "'manual'",
            [".http host"] = "'proxy.example'",
            [".http port"] = "8080",
            [".http enabled"] = "false",
        };

        Assert.AreEqual(0, GnomeProxySettingsParser.Parse(Lookup(values)).Proxies.Count,
            "GNOME treats a manual entry with enabled=false as DIRECT.");
    }

    [TestMethod]
    public void Parse_SocksEntry_ServesBothProtocols()
    {
        var values = new System.Collections.Generic.Dictionary<string, string>
        {
            [" mode"] = "'manual'",
            [".socks host"] = "'socks.example'",
            [".socks port"] = "1080",
        };

        var settings = GnomeProxySettingsParser.Parse(Lookup(values));
        Assert.AreEqual(Models.ExternalProxyType.Socks5, settings.FindStatic(isHttps: true)!.ProxyType);
        Assert.AreEqual("socks.example", settings.FindStatic(isHttps: false)!.HostName);
    }

    [TestMethod]
    public void Parse_MissingKeys_DoesNotThrow()
    {
        var settings = GnomeProxySettingsParser.Parse((_, _) => null);
        Assert.IsTrue(settings.IsEmpty);
    }

    [DataTestMethod]
    [DataRow("'manual'", "manual")]
    [DataRow("\"manual\"", "manual")]
    [DataRow("manual", "manual")]
    [DataRow("''", "")]
    [DataRow(null, "")]
    public void Unquote_StripsBothQuoteStyles(string? input, string expected)
    {
        Assert.AreEqual(expected, GnomeProxySettingsParser.Unquote(input));
    }

    [TestMethod]
    public void Unquote_HandlesAnEscapedQuote()
    {
        Assert.AreEqual("o'ne", GnomeProxySettingsParser.Unquote(@"'o\'ne'"));
    }

    [DataTestMethod]
    [DataRow("['localhost', '127.0.0.1']", "localhost;127.0.0.1")]
    [DataRow("[]", null)]
    [DataRow("@as []", null)]
    [DataRow("not-an-array", null)]
    [DataRow(null, null)]
    [DataRow("['a, b', 'c']", "a, b;c")]
    public void ParseGsettingsArray_HandlesTheArraySyntax(string? input, string? expected)
    {
        Assert.AreEqual(expected, GnomeProxySettingsParser.ParseGsettingsArray(input));
    }

    [TestMethod]
    public void SplitArrayEntries_RespectsQuotedCommas()
    {
        var entries = GnomeProxySettingsParser.SplitArrayEntries("'a, b', \"c, d\", e");
        Assert.AreEqual(3, entries.Count);
        Assert.AreEqual("'a, b'", entries[0].Trim());
        Assert.AreEqual("\"c, d\"", entries[1].Trim());
        Assert.AreEqual("e", entries[2].Trim());
    }

    [DataTestMethod]
    [DataRow("true", true)]
    [DataRow("'true'", true)]
    [DataRow("1", true)]
    [DataRow("false", false)]
    [DataRow("0", false)]
    [DataRow(null, false)]
    public void ParseBoolean_FollowsTheGsettingsForms(string? input, bool expected)
    {
        Assert.AreEqual(expected, GnomeProxySettingsParser.ParseBoolean(input));
    }
}

[TestClass]
public class KdeProxyConfigurationParserTests
{
    [TestMethod]
    public void Parse_ManualEntries_UseKdeEntrySyntax()
    {
        const string text = """
            [Proxy Settings]
            ProxyType=1
            httpProxy=http://proxy.corp.example 8080
            httpsProxy=http://secure.corp.example:8443
            NoProxyFor=localhost,*.corp
            """;

        var settings = KdeProxyConfigurationParser.Parse(text);

        Assert.AreEqual(SystemProxySource.Kde, settings.Source);
        Assert.AreEqual("proxy.corp.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(8080, settings.FindStatic(isHttps: false)!.Port);
        Assert.AreEqual("secure.corp.example", settings.FindStatic(isHttps: true)!.HostName);
        Assert.AreEqual(8443, settings.FindStatic(isHttps: true)!.Port);
        Assert.AreEqual("localhost,*.corp", settings.RawBypass);
    }

    [TestMethod]
    public void Parse_AutoConfigScript()
    {
        const string text = """
            [Proxy Settings]
            ProxyType=2
            Proxy Config Script=http://wpad.corp.example/proxy.pac
            """;

        Assert.AreEqual(new Uri("http://wpad.corp.example/proxy.pac"),
            KdeProxyConfigurationParser.Parse(text).AutoConfigUrl);
    }

    [TestMethod]
    public void Parse_AutoDetect_SetsTheWpadFlag()
    {
        const string text = """
            [Proxy Settings]
            ProxyType=3
            """;

        Assert.IsTrue(KdeProxyConfigurationParser.Parse(text).AutoDetect);
    }

    [TestMethod]
    public void Parse_DisabledOrMissingSection_IsEmpty()
    {
        Assert.IsTrue(KdeProxyConfigurationParser.Parse("[Proxy Settings]\nProxyType=0\n").IsEmpty);
        Assert.IsTrue(KdeProxyConfigurationParser.Parse("[Other]\nProxyType=1\n").IsEmpty);
        Assert.IsTrue(KdeProxyConfigurationParser.Parse(null).IsEmpty);
        Assert.IsTrue(KdeProxyConfigurationParser.Parse("").IsEmpty);
    }

    [TestMethod]
    public void Parse_SocksEntry_ServesBothProtocols()
    {
        const string text = """
            [Proxy Settings]
            ProxyType=1
            socksProxy=socks://socks.example 1080
            """;

        var settings = KdeProxyConfigurationParser.Parse(text);
        Assert.AreEqual(Models.ExternalProxyType.Socks5, settings.FindStatic(isHttps: true)!.ProxyType);
        Assert.AreEqual(1080, settings.FindStatic(isHttps: false)!.Port);
    }

    [TestMethod]
    public void ReadProxySettingsSection_IsCaseInsensitiveAndFirstSectionWins()
    {
        const string text = """
            [proxy settings]
            ProxyType=1
            [Proxy Settings]
            ProxyType=2
            """;

        var keys = KdeProxyConfigurationParser.ReadProxySettingsSection(text);
        Assert.AreEqual("1", keys["ProxyType"]);
    }

    [DataTestMethod]
    [DataRow("http://proxy.example 8080", "proxy.example", 8080)]
    [DataRow("http://proxy.example:8080", "proxy.example", 8080)]
    [DataRow("proxy.example:3128", "proxy.example", 3128)]
    [DataRow("socks://proxy.example 1080", "proxy.example", 1080)]
    [DataRow("https://proxy.example", "proxy.example", 443)]
    [DataRow("http://proxy.example", "proxy.example", 8080)]
    [DataRow("http://proxy.example notaport", "proxy.example", 8080)]
    public void TryParseKdeEntry_AcceptsSpaceAndColonAndBarePorts(string input, string host, int port)
    {
        Assert.IsTrue(KdeProxyConfigurationParser.TryParseKdeEntry(input, out var parsedHost, out var parsedPort));
        Assert.AreEqual(host, parsedHost);
        Assert.AreEqual(port, parsedPort);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("http:// 8080")]
    public void TryParseKdeEntry_RejectsUnusableValues(string? input)
    {
        Assert.IsFalse(KdeProxyConfigurationParser.TryParseKdeEntry(input, out _, out _));
    }

    [TestMethod]
    public void ProxyTypeConstants_MatchTheDocumentedValues()
    {
        var actual1 = KdeProxyConfigurationParser.ProxyTypeNone;
        Assert.AreEqual(0, actual1);
        var actual2 = KdeProxyConfigurationParser.ProxyTypeManual;
        Assert.AreEqual(1, actual2);
        var actual3 = KdeProxyConfigurationParser.ProxyTypeAutoConfig;
        Assert.AreEqual(2, actual3);
        var actual4 = KdeProxyConfigurationParser.ProxyTypeAutoDetect;
        Assert.AreEqual(3, actual4);
    }
}

[TestClass]
public class EnvironmentProxyParserTests
{
    private static Func<string, string?> Env(params (string Key, string Value)[] entries)
    {
        var map = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries) map[key] = value;
        return key => map.TryGetValue(key, out var value) ? value : null;
    }

    [TestMethod]
    public void Parse_BothSpellings_AreRead()
    {
        var settings = EnvironmentProxyParser.Parse(Env(
            ("HTTP_PROXY", "http://proxy.example:8080"),
            ("HTTPS_PROXY", "http://secure.example:8443")));

        Assert.AreEqual(SystemProxySource.Environment, settings.Source);
        Assert.AreEqual("proxy.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual("secure.example", settings.FindStatic(isHttps: true)!.HostName);
    }

    [TestMethod]
    public void Parse_LowerCaseWinsOverUpperCase()
    {
        var settings = EnvironmentProxyParser.Parse(Env(
            ("http_proxy", "http://lower.example:8080"),
            ("HTTP_PROXY", "http://upper.example:8080")));

        Assert.AreEqual("lower.example", settings.FindStatic(isHttps: false)!.HostName);
    }

    [TestMethod]
    public void Parse_AllProxy_IsTheFallbackForBothSchemes()
    {
        var settings = EnvironmentProxyParser.Parse(Env(("ALL_PROXY", "socks5://socks.example:1080")));

        Assert.AreEqual("socks.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(Models.ExternalProxyType.Socks5, settings.FindStatic(isHttps: false)!.ProxyType);
        Assert.AreEqual("socks.example", settings.FindStatic(isHttps: true)!.HostName);
    }

    [TestMethod]
    public void Parse_FtpOnly_IsUsedForHttpAndNotForHttps()
    {
        var settings = EnvironmentProxyParser.Parse(Env(("FTP_PROXY", "http://ftp.example:2121")));
        Assert.AreEqual("ftp.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.IsNull(settings.FindStatic(isHttps: true));
    }

    [TestMethod]
    public void Parse_NoProxy_IsCarriedAsTheBypassList()
    {
        var settings = EnvironmentProxyParser.Parse(Env(
            ("HTTPS_PROXY", "http://proxy.example:8080"),
            ("NO_PROXY", "localhost,127.0.0.1,.corp.example,10.0.0.0/8")));

        Assert.AreEqual("localhost,127.0.0.1,.corp.example,10.0.0.0/8", settings.RawBypass);
    }

    [TestMethod]
    public void Parse_NoVariables_IsEmpty()
    {
        Assert.IsTrue(EnvironmentProxyParser.Parse(Env()).IsEmpty);
    }

    [TestMethod]
    public void VariableNames_CoverTheDocumentedSet()
    {
        CollectionAssert.Contains((System.Collections.ICollection)EnvironmentProxyParser.VariableNames, "HTTP_PROXY");
        CollectionAssert.Contains((System.Collections.ICollection)EnvironmentProxyParser.VariableNames, "all_proxy");
        CollectionAssert.Contains((System.Collections.ICollection)EnvironmentProxyParser.VariableNames, "NO_PROXY");
    }

    [DataTestMethod]
    [DataRow("http://proxy.example:8080", "proxy.example", 8080)]
    [DataRow("http://proxy.example", "proxy.example", 80)]
    [DataRow("https://proxy.example", "proxy.example", 443)]
    [DataRow("proxy.example:3128", "proxy.example", 3128)]
    [DataRow("socks5://socks.example", "socks.example", 1080)]
    [DataRow("socks://socks.example:1081", "socks.example", 1081)]
    [DataRow("http://user:pass@proxy.example:8080/ignored", "proxy.example", 8080)]
    [DataRow("[2001:db8::1]:8080", "2001:db8::1", 8080)]
    [DataRow("proxy.example", "proxy.example", 8080)]
    public void TryParseValue_ParsesEveryDocumentedForm(string value, string host, int port)
    {
        Assert.IsTrue(EnvironmentProxyParser.TryParseValue(value, ExternalProxyProtocol.Http, out var candidate));
        Assert.AreEqual(host, candidate.HostName);
        Assert.AreEqual(port, candidate.Port);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("gopher://proxy.example:70")]
    [DataRow("://nohost")]
    public void TryParseValue_RejectsUnusableValues(string? value)
    {
        Assert.IsFalse(EnvironmentProxyParser.TryParseValue(value, ExternalProxyProtocol.Http, out _));
    }

    [TestMethod]
    public void TryParseValue_SocksSchemeSelectsSocks()
    {
        Assert.IsTrue(EnvironmentProxyParser.TryParseValue("socks4://socks.example:1080",
            ExternalProxyProtocol.Http, out var socks4));
        Assert.AreEqual(Models.ExternalProxyType.Socks4, socks4.ProxyType);

        Assert.IsTrue(EnvironmentProxyParser.TryParseValue("socks5h://socks.example:1080",
            ExternalProxyProtocol.Http, out var socks5));
        Assert.AreEqual(Models.ExternalProxyType.Socks5, socks5.ProxyType);
    }

    [TestMethod]
    public void TryParseValue_HttpsProtocolDefault_Is443()
    {
        Assert.IsTrue(EnvironmentProxyParser.TryParseValue("proxy.example", ExternalProxyProtocol.Https,
            out var candidate));
        Assert.AreEqual(443, candidate.Port);
    }
}

// The reader is [SupportedOSPlatform("windows")]; every case below drives its pure text parsers, so the
// class is annotated for the analyzer while the tests themselves run on any host.
[SupportedOSPlatform("windows")]
[TestClass]
public class WinInetProxyConfigurationReaderTests
{
    private static readonly string[] ExpectedBypassEntries = new[] { "a.example", "<-loopback>" };
    [TestMethod]
    public void ParseCurrentUser_BareHostPort_AppliesToBothProtocols()
    {
        var settings = WinInetProxyConfigurationReader.ParseCurrentUser(false, null, "10.0.0.1:8080", null);

        Assert.AreEqual(SystemProxySource.WindowsWinInet, settings.Source);
        Assert.AreEqual("10.0.0.1", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(8080, settings.FindStatic(isHttps: true)!.Port);
    }

    [TestMethod]
    public void ParseCurrentUser_SocksEntry_PreservesTheWireProtocol()
    {
        var settings = WinInetProxyConfigurationReader.ParseCurrentUser(false, null, "socks=10.0.0.2:1080", null);

        var candidate = settings.FindStatic(isHttps: false)!;
        Assert.AreEqual(Models.ExternalProxyType.Socks5, candidate.ProxyType);
        Assert.AreEqual(1080, candidate.Port);
    }

    [TestMethod]
    public void ParseCurrentUser_HttpsEntry_PreservesTheWireProtocol()
    {
        var settings = WinInetProxyConfigurationReader.ParseCurrentUser(false, null, "https=10.0.0.3:9443", null);
        Assert.AreEqual("10.0.0.3", settings.FindStatic(isHttps: true)!.HostName);
        Assert.AreEqual(9443, settings.FindStatic(isHttps: true)!.Port);
    }

    [TestMethod]
    public void ParseCurrentUser_PacUrl_SuppressesManualEntries()
    {
        var settings = WinInetProxyConfigurationReader.ParseCurrentUser(false, "http://wpad/proxy.pac",
            "http=10.0.0.1:8080", null);

        Assert.AreEqual(new Uri("http://wpad/proxy.pac"), settings.AutoConfigUrl);
        Assert.AreEqual(0, settings.Proxies.Count);
    }

    [TestMethod]
    public void ParseCurrentUser_AutoDetect_SuppressesManualEntries()
    {
        var settings = WinInetProxyConfigurationReader.ParseCurrentUser(true, null, "http=10.0.0.1:8080", null);
        Assert.IsTrue(settings.AutoDetect);
        Assert.AreEqual(0, settings.Proxies.Count);
    }

    [TestMethod]
    public void ParseCurrentUser_BypassList_IsParsed()
    {
        var settings = WinInetProxyConfigurationReader.ParseCurrentUser(false, null, "http=10.0.0.1:8080",
            "*.corp;<-loopback>");

        Assert.IsTrue(settings.Bypass.BypassLoopback);
        Assert.IsTrue(settings.Bypass.IsBypassed("host.corp", 80));
        Assert.IsFalse(settings.Bypass.IsBypassed("127.0.0.1", 80));
    }

    [TestMethod]
    public void ParseMachineWide_ProducesWinHttpSource()
    {
        var settings = WinInetProxyConfigurationReader.ParseMachineWide("10.0.0.9:8080", "localhost");

        Assert.AreEqual(SystemProxySource.WindowsWinHttp, settings.Source);
        Assert.AreEqual("10.0.0.9", settings.FindStatic(isHttps: false)!.HostName);
        Assert.IsTrue(settings.Bypass.IsBypassed("localhost", 80));
    }

    [TestMethod]
    public void ParseMachineWide_EmptyValue_IsEmpty()
    {
        Assert.IsTrue(WinInetProxyConfigurationReader.ParseMachineWide(null, null).IsEmpty);
    }

    [TestMethod]
    public void ParseNetshShowProxy_ReadsTheTextForm()
    {
        const string output = """
            Current WinHTTP proxy settings:

                Proxy Server(s) :  10.0.0.9:8080
                Bypass List     :  *.corp;10.0.0.0/8
            """;

        var settings = WinInetProxyConfigurationReader.ParseNetshShowProxy(output);

        Assert.AreEqual("10.0.0.9", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual("*.corp;10.0.0.0/8", settings.RawBypass);
    }

    [TestMethod]
    public void ParseNetshShowProxy_DirectAccess_IsEmpty()
    {
        const string output = """
            Current WinHTTP proxy settings:

                Direct access (no proxy server).
            """;

        Assert.IsTrue(WinInetProxyConfigurationReader.ParseNetshShowProxy(output).IsEmpty);
        Assert.IsTrue(WinInetProxyConfigurationReader.ParseNetshShowProxy(null).IsEmpty);
    }

    [TestMethod]
    public void ParseNetshShowProxy_NullProxyServer_IsEmpty()
    {
        const string output = "Proxy Server(s) :  (null)\nBypass List     :  (null)";
        Assert.IsTrue(WinInetProxyConfigurationReader.ParseNetshShowProxy(output).IsEmpty);
    }

    [TestMethod]
    public void FormatEntry_EmitsTheProtocolPrefix()
    {
        Assert.AreEqual("http=10.0.0.1:8080", WinInetProxyConfigurationReader.FormatEntry(
            ExternalProxyProtocol.Http, SystemProxyCandidate.Create("10.0.0.1", 8080)));
        Assert.AreEqual("https=10.0.0.2:8443", WinInetProxyConfigurationReader.FormatEntry(
            ExternalProxyProtocol.Https, SystemProxyCandidate.Create("10.0.0.2", 8443)));
        Assert.AreEqual("socks=10.0.0.3:1080", WinInetProxyConfigurationReader.FormatEntry(
            ExternalProxyProtocol.Http,
            SystemProxyCandidate.Create("10.0.0.3", 1080, Models.ExternalProxyType.Socks5)));
    }

    [TestMethod]
    public void HonoursLoopbackThroughProxy_TracksThePseudoEntry()
    {
        Assert.IsTrue(WinInetProxyConfigurationReader.HonoursLoopbackThroughProxy("<-loopback>;*.corp"));
        Assert.IsFalse(WinInetProxyConfigurationReader.HonoursLoopbackThroughProxy("*.corp"));
        Assert.IsFalse(WinInetProxyConfigurationReader.HonoursLoopbackThroughProxy(null));
    }

    [TestMethod]
    public void DescribeBypass_ListsEveryEntry()
    {
        CollectionAssert.AreEqual(ExpectedBypassEntries,
            System.Linq.Enumerable.ToArray(WinInetProxyConfigurationReader.DescribeBypass("a.example;<-loopback>")));
        Assert.AreEqual(0, WinInetProxyConfigurationReader.DescribeBypass(null).Count);
    }
}
