using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

/// <summary>
///     The standard and IPv6 helper set a real proxy auto-configuration script uses. Every case runs
///     against a fixed host environment and a fixed clock, so nothing here touches DNS or the system
///     time and the assertions are stable on any machine.
/// </summary>
[TestClass]
public class PacHelperFunctionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 15, 30, 45, TimeSpan.Zero);

    private static FakePacHostEnvironment Environment() =>
        new FakePacHostEnvironment()
            .WithHost("intranet", "10.1.2.3")
            .WithHost("dual.example", "10.0.0.5", "2001:db8::5")
            .WithLocal("192.0.2.10", "2001:db8::10");

    /// <summary>
    ///     Runs a script body that returns the directive text produced by <paramref name="body" />, which
    ///     may be a single expression or any number of statements ending in a <c>return</c>.
    /// </summary>
    private static string EvalBody(string body)
    {
        var script = "function FindProxyForURL(url, host) { " + body + " }";
        var evaluator = new PacScriptEvaluator(script, environment: Environment(),
            timeProvider: new FixedTimeProvider(Now));
        return evaluator.EvaluateRaw(new Uri("http://www.example.com/path"))!;
    }

    private static void AssertTrue(string expression) =>
        Assert.AreEqual("PROXY matched:1", EvalBody($"if ({expression}) {{ return \"PROXY matched:1\"; }} return \"DIRECT\";"),
            $"Expected '{expression}' to be truthy.");

    private static void AssertFalse(string expression) =>
        Assert.AreEqual("DIRECT", EvalBody($"if ({expression}) {{ return \"PROXY matched:1\"; }} return \"DIRECT\";"),
            $"Expected '{expression}' to be falsy.");

    /// <summary>Asserts that a statement sequence returns <c>PROXY matched:1</c>.</summary>
    private static void AssertBody(string statements) =>
        Assert.AreEqual("PROXY matched:1", EvalBody(statements), statements);

    [TestMethod]
    public void IsPlainHostName_MatchesDotlessNames()
    {
        AssertTrue("isPlainHostName(\"intranet\")");
        AssertFalse("isPlainHostName(\"intranet.example\")");
    }

    [TestMethod]
    public void DnsDomainIs_MatchesTheSuffix()
    {
        AssertTrue("dnsDomainIs(\"www.example.com\", \".example.com\")");
        AssertTrue("dnsDomainIs(\"www.example.com\", \".EXAMPLE.COM\")");
        AssertFalse("dnsDomainIs(\"www.example.com\", \".other.com\")");
        AssertFalse("dnsDomainIs(\"www.example.com\", \"\")");
    }

    [TestMethod]
    public void LocalHostOrDomainIs_MatchesHostOrItsDotlessPrefix()
    {
        AssertTrue("localHostOrDomainIs(\"www.example.com\", \"www.example.com\")");
        AssertTrue("localHostOrDomainIs(\"www\", \"www.example.com\")");
        AssertFalse("localHostOrDomainIs(\"other\", \"www.example.com\")");
        AssertFalse("localHostOrDomainIs(\"wwww\", \"www.example.com\")");
    }

    [TestMethod]
    public void IsResolvable_UsesTheHostEnvironment()
    {
        AssertTrue("isResolvable(\"intranet\")");
        AssertFalse("isResolvable(\"missing.example\")");
        AssertTrue("isResolvableEx(\"dual.example\")");
    }

    [TestMethod]
    public void DnsResolve_ReturnsTheFirstAddressOrFalse()
    {
        AssertTrue("dnsResolve(\"intranet\") == \"10.1.2.3\"");
        AssertTrue("dnsResolve(\"missing.example\") == false");
    }

    [TestMethod]
    public void DnsResolveEx_JoinsEveryAddress()
    {
        AssertTrue("dnsResolveEx(\"dual.example\") == \"10.0.0.5;2001:db8::5\"");
        AssertTrue("dnsResolveEx(\"missing.example\") == \"\"");
    }

    [TestMethod]
    public void MyIpAddress_ReturnsAnIPv4LocalAddress()
    {
        AssertTrue("myIpAddress() == \"192.0.2.10\"");
    }

    [TestMethod]
    public void MyIpAddress_WithoutLocalAddresses_FallsBackToLoopback()
    {
        const string script = "function FindProxyForURL(url, host) { return myIpAddress(); }";
        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment(),
            timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("127.0.0.1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void MyIpAddressEx_JoinsEveryLocalAddress()
    {
        AssertTrue("myIpAddressEx() == \"192.0.2.10;2001:db8::10\"");
    }

    [TestMethod]
    public void DnsDomainLevels_CountsDots()
    {
        AssertTrue("dnsDomainLevels(\"a.b.c.example\") == 3");
        AssertTrue("dnsDomainLevels(\"intranet\") == 0");
    }

    [TestMethod]
    public void IsInNet_MatchesAPrefix()
    {
        AssertTrue("isInNet(\"10.1.2.3\", \"10.0.0.0\", \"255.0.0.0\")");
        AssertFalse("isInNet(\"11.1.2.3\", \"10.0.0.0\", \"255.0.0.0\")");
        AssertFalse("isInNet(\"10.0.0.5\", \"10.0.0.0\", \"255.0.0.0;garbage\")");
    }

    [TestMethod]
    public void IsInNet_MalformedInput_IsFalseNotAFault()
    {
        AssertFalse("isInNet(\"not-an-address\", \"10.0.0.0\", \"255.0.0.0\")");
        AssertFalse("isInNet(\"10.1.2.3\", \"2001:db8::\", \"ffff::\")");
    }

    [TestMethod]
    public void IsInNetEx_MatchesSemicolonSeparatedPrefixes()
    {
        AssertTrue("isInNetEx(\"10.1.2.3\", \"10.0.0.0/8\")");
        AssertTrue("isInNetEx(\"10.1.2.3\", \"192.168.0.0/16; 10.0.0.0/8\")");
        AssertFalse("isInNetEx(\"11.1.2.3\", \"10.0.0.0/8\")");
        AssertTrue("isInNetEx(\"2001:db8::5\", \"2001:db8::/32\")");
        AssertFalse("isInNetEx(\"2001:db9::5\", \"2001:db8::/32\")");
    }

    [TestMethod]
    public void IsInNetEx_BareAddressAndMalformedPrefixes()
    {
        AssertTrue("isInNetEx(\"10.1.2.3\", \"10.1.2.3\")");
        AssertFalse("isInNetEx(\"10.1.2.3\", \"10.1.2.3/99\")");
        AssertFalse("isInNetEx(\"not-an-address\", \"10.0.0.0/8\")");
    }

    [TestMethod]
    public void ShExpMatch_MatchesTheWholeString()
    {
        AssertTrue("shExpMatch(\"www.example.com\", \"*.example.com\")");
        AssertTrue("shExpMatch(\"anything\", \"*\")");
        AssertTrue("shExpMatch(\"a\", \"?\")");
        AssertFalse("shExpMatch(\"www.example.com\", \"example.com\")");
        AssertFalse("shExpMatch(\"www.example.com\", \"*.other.com\")");
    }

    [TestMethod]
    public void ShExpMatch_PathologicalPatterns_DoNotBlowUp()
    {
        // A classic catastrophic-backtracking pattern: the iterative matcher must finish immediately.
        AssertFalse("shExpMatch(\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaa\", \"*a*a*a*a*a*a*b\")");
    }

    [TestMethod]
    public void WeekdayRange_MatchesTheFixedDay()
    {
        // 2026-12-13 is a Sunday.
        AssertTrue("weekdayRange(\"SUN\")");
        AssertFalse("weekdayRange(\"MON\")");
        AssertTrue("weekdayRange(\"SAT\", \"MON\")");
        AssertFalse("weekdayRange(\"MON\", \"FRI\")");
        AssertTrue("weekdayRange(\"SUN\", \"GMT\")");
    }

    [TestMethod]
    public void WeekdayRange_InvalidArguments_AreFalse()
    {
        AssertFalse("weekdayRange()");
        AssertFalse("weekdayRange(\"FUNDAY\")");
        AssertFalse("weekdayRange(\"MON\", \"NOTADAY\")");
        AssertFalse("weekdayRange(\"MON\", \"TUE\", \"WED\")");
    }

    [TestMethod]
    public void DateRange_SupportsEveryDocumentedForm()
    {
        // 2026-12-13: the 13th of December 2026.
        AssertTrue("dateRange(13)");
        AssertFalse("dateRange(14)");
        AssertTrue("dateRange(10, 20)");
        AssertFalse("dateRange(1, 5)");
        AssertTrue("dateRange(\"DEC\")");
        AssertFalse("dateRange(\"JAN\")");
        AssertTrue("dateRange(\"NOV\", \"JAN\")");
        AssertTrue("dateRange(2026)");
        AssertFalse("dateRange(2027)");
        AssertTrue("dateRange(2020, 2030)");
        AssertTrue("dateRange(11, \"DEC\", 20, \"DEC\")");
        AssertTrue("dateRange(13, \"DEC\", 2026)");
        AssertTrue("dateRange(\"DEC\", 2026, \"JAN\", 2027)");
        AssertTrue("dateRange(13, \"DEC\", 2026, \"GMT\")");
    }

    [TestMethod]
    public void DateRange_InvalidForms_AreFalse()
    {
        AssertFalse("dateRange()");
        AssertFalse("dateRange(\"NOTAMONTH\")");
        AssertFalse("dateRange(1, 2, 3)");
        AssertFalse("dateRange(11, \"DEC\", 20, \"DEC\", 2026, 2027, 2028)");
    }

    [TestMethod]
    public void TimeRange_SupportsHourMinuteAndSecondForms()
    {
        // 15:30:45 UTC.
        AssertTrue("timeRange(15)");
        AssertFalse("timeRange(9)");
        AssertTrue("timeRange(9, 17)");
        AssertFalse("timeRange(16, 18)");
        AssertTrue("timeRange(15, 0, 16, 0)");
        AssertTrue("timeRange(15, 30, 15, 31)");
        AssertTrue("timeRange(15, 30, 45, 15, 30, 46)");
        AssertTrue("timeRange(23, 0, 16, 0)");
        AssertTrue("timeRange(15, \"GMT\")");
    }

    [TestMethod]
    public void TimeRange_OutOfRangeValues_AreFalse()
    {
        AssertFalse("timeRange(25, 26)");
        AssertFalse("timeRange(10, 60, 11, 0)");
        AssertFalse("timeRange(10, 0, 0, 10, 0, 60)");
        AssertFalse("timeRange()");
        AssertFalse("timeRange(1, 2, 3)");
    }

    [TestMethod]
    public void SortIpAddressList_OrdersIpv4BeforeIpv6()
    {
        AssertTrue("sortIpAddressList(\"10.0.0.10;10.0.0.2\") == \"10.0.0.2;10.0.0.10\"");
        AssertTrue("sortIpAddressList(\"2001:db8::5;10.0.0.1\") == \"10.0.0.1;2001:db8::5\"");
        AssertTrue("sortIpAddressList(\"\") == \"\"");
    }

    [TestMethod]
    public void ConvertAddr_ReturnsTheNumericValue()
    {
        AssertTrue("convert_addr(\"0.0.0.1\") == 1");
        AssertTrue("convert_addr(\"0.0.1.0\") == 256");
        AssertTrue("convert_addr(\"not-an-address\") == 0");
    }

    [TestMethod]
    public void Alert_IsASilentNoOp()
    {
        AssertTrue("alert(\"ignored\") == undefined");
    }

    [TestMethod]
    public void NewDate_ExposesTheUtcFields()
    {
        AssertTrue("(new Date()).getUTCFullYear() == 2026");
        AssertTrue("(new Date()).getUTCMonth() == 11");
        AssertTrue("(new Date()).getUTCDate() == 13");
        AssertTrue("(new Date()).getUTCDay() == 0");
        AssertTrue("(new Date()).getUTCHours() == 15");
        AssertTrue("(new Date()).getUTCMinutes() == 30");
        AssertTrue("(new Date()).getUTCSeconds() == 45");
        AssertTrue("(new Date()).getDay() == 0");
        AssertTrue("(new Date()).getMonth() == 11");
        AssertTrue("(new Date()).getDate() == 13");
        AssertTrue("(new Date()).getFullYear() == 2026");
        AssertTrue("(new Date()).getHours() == 15");
        AssertTrue("(new Date()).getMinutes() == 30");
        AssertTrue("(new Date()).getSeconds() == 45");
        AssertTrue("(new Date()).getTime() > 0");
    }

    [TestMethod]
    public void NewDate_FromEpochAndStringAndGarbage()
    {
        AssertTrue("(new Date(0)).getUTCFullYear() == 1970");
        AssertTrue("(new Date(\"2024-03-01T00:00:00Z\")).getUTCFullYear() == 2024");
        AssertTrue("(new Date(\"not a date\")).getUTCFullYear() == 2026");
    }

    [TestMethod]
    public void NewDate_WithoutAnArgumentUsesTheClock()
    {
        AssertTrue("(new Date()).getUTCFullYear() == 2026");
        AssertTrue("(new Date()).getUTCSeconds() == 45");
    }

    [TestMethod]
    public void NewDate_WithExtraArguments_StillUsesOnlyTheFirstValue()
    {
        // The language evaluates every argument expression but only the first one selects the instant,
        // so a second argument that the sandbox would reject if it were used must not change the result.
        AssertTrue("(new Date(0, \"ignored\")).getUTCFullYear() == 1970");
        AssertBody("var d = new Date(0, 1, 2); if (d.getUTCFullYear() == 1970) { return \"PROXY matched:1\"; }" +
                   " return \"DIRECT\";");
    }

    [TestMethod]
    public void NewDate_WithOneArgumentThatIsNeitherAStringNorANumber_UsesTheClock()
    {
        AssertTrue("(new Date(undefined)).getUTCFullYear() == 2026");
        AssertTrue("(new Date(true)).getUTCFullYear() == 1970");
    }

    [TestMethod]
    public void NewDate_AnyConstructorOtherThanDate_IsRejected()
    {
        var evaluator = new PacScriptEvaluator(
            "function FindProxyForURL(url, host) { return \"\" + new RegExp(\"a\"); }",
            environment: Environment(), timeProvider: new FixedTimeProvider(Now));

        Assert.ThrowsExactly<PacScriptException>(() => evaluator.EvaluateRaw(new Uri("http://www.example.com/")));
    }

    [TestMethod]
    public void StringMethods_AreAvailable()
    {
        AssertTrue("\"ABC\".toLowerCase() == \"abc\"");
        AssertTrue("\"abc\".toUpperCase() == \"ABC\"");
        AssertTrue("\"abcdef\".indexOf(\"cd\") == 2");
        AssertTrue("\"abcdef\".substring(1, 3) == \"bc\"");
        AssertTrue("\"abcdef\".substring(3, 1) == \"bc\"");
        AssertTrue("\"abcdef\".substring(100) == \"\"");
        AssertTrue("\"abcdef\".length == 6");
        AssertTrue("(42).toString() == \"42\"");
    }

    [TestMethod]
    public void ArrayLiteralsAndIndexing_Work()
    {
        AssertTrue("(0) == 0");
        AssertBody("var a = [1, 2, 3]; return a.length == 3 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = [\"x\", \"y\"]; return a[1] == \"y\" ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = [1]; return a[4] == undefined ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = [1]; a[2] = 7; return a[2] == 7 && a.length == 3 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = [1]; a[\"nope\"] = 7; return a.length == 1 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertTrue("[1, 2].toString() == \"1,2\"");
        AssertTrue("[].toString() == \"\"");
        AssertTrue("[1, undefined, 2].toString() == \"1,,2\"");
    }

    [TestMethod]
    public void Objects_AreReadAndWrittenAsUndefinedFreeProperties()
    {
        AssertBody("var o = {}; o.x = 1; return o.x == 1 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var o = {}; o[\"y\"] = 2; return o.y == 2 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var o = {}; return o.missing == undefined ? \"PROXY matched:1\" : \"DIRECT\";");
    }

    [TestMethod]
    public void Operators_FollowTheLanguageSemantics()
    {
        AssertTrue("1 + 1 == 2");
        AssertTrue("\"a\" + 1 == \"a1\"");
        AssertTrue("5 - 2 == 3");
        AssertTrue("3 * 4 == 12");
        AssertTrue("7 / 2 == 3.5");
        AssertTrue("7 % 3 == 1");
        AssertTrue("1 / 0 == Infinity");
        AssertTrue("0 / 0 != 0 / 0");
        AssertTrue("5 % 0 != 5 % 0");
        AssertTrue("\"5\" == 5");
        AssertTrue("null == undefined");
        AssertTrue("null !== undefined");
        AssertTrue("1 <= 1 && 2 >= 2");
        AssertTrue("\"b\" > \"a\"");
        AssertTrue("!0 && !\"\" && !null && !undefined");
        AssertTrue("-(-3) == 3");
        AssertTrue("+\"7\" == 7");
        AssertTrue("typeof undefined == \"undefined\"");
        AssertTrue("typeof 1 == \"number\"");
        AssertTrue("typeof \"s\" == \"string\"");
        AssertTrue("typeof true == \"boolean\"");
        AssertTrue("typeof null == \"object\"");
        AssertTrue("typeof FindProxyForURL == \"function\"");
        AssertTrue("typeof notDeclaredAnywhere == \"undefined\"");
        AssertTrue("typeof [1] == \"object\"");
        AssertTrue("typeof (new Date()) == \"object\"");
        AssertTrue("typeof nope == \"undefined\" && 1 == 1");
        AssertTrue("true ? 1 : 2");
        AssertTrue("false || \"fallback\"");
        AssertTrue("1 && \"second\"");
        AssertTrue("0 ? false : true");
    }

    [TestMethod]
    public void ControlFlow_ForWhileBreakContinueAndReturn()
    {
        AssertBody("var s = 0; for (var i = 0; i < 5; i++) { s += i; } return s == 10 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var s = 0; var i = 0; while (i < 3) { s++; i++; } return s == 3 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var s = 0; for (var i = 0; i < 5; i++) { if (i == 2) { continue; } if (i == 4) { break; } s += i; } " +
                   "return s == 4 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var s = 0; for (var i = 0; i < 2; i++) for (var j = 0; j < 2; j++) s++; " +
                   "return s == 4 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 1; a += 2; a -= 1; return a == 2 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 1; a++; return a == 2 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 1; return ++a == 2 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 2; a--; return a == 1 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 2; return a-- == 2 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 1; var b = a = 5; return b == 5 ? \"PROXY matched:1\" : \"DIRECT\";");
    }

    [TestMethod]
    public void Functions_AreHoistedAndCallableBeforeTheirDeclaration()
    {
        const string script = """
            function FindProxyForURL(url, host) { return pick(host); }
            function pick(h) { return "PROXY " + h + ":1"; }
            """;
        var evaluator = new PacScriptEvaluator(script, environment: Environment(),
            timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY www.example.com:1",
            evaluator.EvaluateRaw(new Uri("http://www.example.com/")));
    }

    [TestMethod]
    public void UndeclaredVariable_AssignmentCreatesAGlobal()
    {
        const string script = """
            function FindProxyForURL(url, host) { leaked = "PROXY x:1"; return leaked; }
            """;
        var evaluator = new PacScriptEvaluator(script, environment: Environment(),
            timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY x:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void UndeclaredRead_IsAScriptFault()
    {
        const string script = "function FindProxyForURL(url, host) { return missingSymbol; }";
        var evaluator = new PacScriptEvaluator(script, environment: Environment(),
            timeProvider: new FixedTimeProvider(Now));
        var ex = Assert.ThrowsExactly<PacScriptException>(() =>
            evaluator.Evaluate(new Uri("http://example.com/")));
        StringAssert.Contains(ex.Message, "missingSymbol");
    }

    [TestMethod]
    public void CallingANonFunction_IsAScriptFault()
    {
        const string script = "function FindProxyForURL(url, host) { var x = 1; return x(); }";
        var evaluator = new PacScriptEvaluator(script, environment: Environment(),
            timeProvider: new FixedTimeProvider(Now));
        Assert.ThrowsExactly<PacScriptException>(() => evaluator.Evaluate(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void Comments_AreSkipped()
    {
        const string script = """
            // line comment
            /* block
               comment */
            function FindProxyForURL(url, host) { return "DIRECT"; } // trailing
            """;
        var evaluator = new PacScriptEvaluator(script, environment: Environment(),
            timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("DIRECT", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void HexAndEscapedStringLiterals_Parse()
    {
        AssertTrue("0x10 == 16");
        AssertTrue("\"a\\nb\".indexOf(\"b\") == 2");
        AssertTrue("\"\\u0041\" == \"A\"");
        AssertTrue("\"\\x41\" == \"A\"");
        AssertTrue("'single' == \"single\"");
        AssertTrue("\"tab\\there\".length == 8");
    }

    [TestMethod]
    public void LetConstAndMultipleDeclarators_Parse()
    {
        AssertBody("let a = 1; const b = 2; return a + b == 3 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a = 1, b = 2; return a + b == 3 ? \"PROXY matched:1\" : \"DIRECT\";");
        AssertBody("var a; return a == undefined ? \"PROXY matched:1\" : \"DIRECT\";");
    }
}
