using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;
using Titanium.Web.Proxy.Pac.Scripting;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

/// <summary>
///     Value coercion corners that only surface through the language: an array or a function used in a
///     numeric or string context, <c>typeof</c> on each kind, and the identity rules. Each case runs
///     through the evaluator, so the assertion is about behavior a real script depends on.
/// </summary>
[TestClass]
public class PacValueCoercionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 15, 30, 45, TimeSpan.Zero);

    private static void AssertString(string expression, string expected)
    {
        // "" + value is the language's own string coercion, so the assertion is about the value's ToText
        // rather than about a builtin this sandbox does not provide.
        var script = "function FindProxyForURL(url, host) { " +
                     "if (\"\" + (" + expression + ") === " + Quote(expected) + ") { return \"PROXY ok:1\"; } " +
                     "return \"DIRECT\"; }";
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")),
            $"'' + ({expression}) should be \"{expected}\".");
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    [TestMethod]
    public void ArrayToString_JoinsWithCommas()
    {
        AssertString("[1, 2, 3]", "1,2,3");
        AssertString("[1, [2, 3]]", "1,2,3");
        AssertString("[null, undefined]", ",");
        AssertString("[]", "");
    }

    [TestMethod]
    public void ObjectToString_IsTheObjectTag()
    {
        AssertString("{}", "[object Object]");
    }

    [TestMethod]
    public void FunctionToString_IsTheFunctionTag()
    {
        AssertString("FindProxyForURL", "function");
    }

    [TestMethod]
    public void DateToString_IsIso8601()
    {
        AssertString("new Date()", "2026-12-13T15:30:45Z");
    }

    [TestMethod]
    public void NullAndUndefinedToString_UseTheirNames()
    {
        AssertString("null", "null");
        AssertString("undefined", "undefined");
    }

    [TestMethod]
    public void BooleanToString_IsLowerCase()
    {
        AssertString("true", "true");
        AssertString("false", "false");
    }

    [TestMethod]
    public void NumberToString_HandlesIntegersAndFractions()
    {
        AssertString("42", "42");
        AssertString("1.5", "1.5");
        AssertString("-0.25", "-0.25");
        AssertString("1 / 0", "Infinity");
        AssertString("-1 / 0", "-Infinity");
        AssertString("0 / 0", "NaN");
        AssertString("1e21", "1E+21");
    }

    [TestMethod]
    public void ToNumber_CoercesEveryKind()
    {
        var script = """
            function FindProxyForURL(url, host) {
              if ((true + 1) === 2 && ("7" - 1) === 6 && (null + 1) === 1 &&
                  ((undefined + 1) !== (undefined + 1)) && (-"3" === -3)) { return "PROXY ok:1"; }
              return "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void DateComparison_UsesTheEpochMilliseconds()
    {
        var script = """
            function FindProxyForURL(url, host) {
              var t = (new Date()).getTime();
              if (t > 0 && (new Date()) - 0 === t) { return "PROXY ok:1"; }
              return "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void StrictEquality_ComparesObjectsByIdentity()
    {
        var script = """
            function FindProxyForURL(url, host) {
              var a = [1];
              var b = [1];
              if (a === a && a !== b && null === null && undefined === undefined &&
                  "x" === "x" && 1 === 1 && true === true) { return "PROXY ok:1"; }
              return "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void LooseEquality_CoercesAcrossKinds()
    {
        var script = """
            function FindProxyForURL(url, host) {
              if ("5" == 5 && true == 1 && null == undefined && !(null === undefined) &&
                  "a" == "a" && false == 0) { return "PROXY ok:1"; }
              return "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void NumericEquality_IsExactButNeverTrueForNaN()
    {
        var script = """
            function FindProxyForURL(url, host) {
              if (0 === -0 && (1 / 0) === (1 / 0) && 0.1 + 0.2 !== 0.3 &&
                  !((0 / 0) === (0 / 0)) && !((0 / 0) == (0 / 0)) && (0 / 0) != (0 / 0)) {
                return "PROXY ok:1";
              }
              return "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void NumericEquality_ComparesEveryDoubleBitPatternLikeTheLanguage()
    {
        Assert.IsTrue(JsValue.FromNumber(0).StrictEquals(JsValue.FromNumber(-0.0)));
        Assert.IsTrue(JsValue.FromNumber(double.PositiveInfinity)
            .StrictEquals(JsValue.FromNumber(double.PositiveInfinity)));
        Assert.IsTrue(JsValue.FromNumber(double.Epsilon).StrictEquals(JsValue.FromNumber(double.Epsilon)));
        Assert.IsFalse(JsValue.FromNumber(double.Epsilon).StrictEquals(JsValue.FromNumber(0)));

        // NaN is the only value that never equals itself.
        var nan = JsValue.FromNumber(double.NaN);
        Assert.IsFalse(nan.StrictEquals(JsValue.FromNumber(double.NaN)));
        Assert.IsFalse(JsValue.NumbersEqual(double.NaN, double.NaN));
        Assert.IsFalse(JsValue.NumbersEqual(1, double.NaN));
        Assert.IsFalse(JsValue.NumbersEqual(double.NaN, 1));

        Assert.IsTrue(JsValue.FromNumber(-0.0).StrictEquals(JsValue.FromNumber(0)));

        // Fractions compare by value, so equal fractions are equal and no tolerance is applied.
        Assert.IsTrue(JsValue.FromNumber(0.1 + 0.2).StrictEquals(JsValue.FromNumber(0.30000000000000004)));
        Assert.IsFalse(JsValue.FromNumber(0.1 + 0.2).StrictEquals(JsValue.FromNumber(0.3)));

        Assert.IsFalse(JsValue.FromNumber(1).StrictEquals(JsValue.FromString("1")));
    }

    [TestMethod]
    public void RelationalComparison_IsLexicalForStringsAndNumericOtherwise()
    {
        var script = """
            function FindProxyForURL(url, host) {
              if ("b" > "a" && "10" < "9" && 10 > 9 && !("abc" > 1)) { return "PROXY ok:1"; }
              return "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY ok:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void ImplicitGlobal_IsVisibleInALaterCall()
    {
        var script = """
            function setIt() { shared = "PROXY shared:1"; }
            function FindProxyForURL(url, host) { setIt(); return shared; }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY shared:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void ScopedVariable_ShadowsTheGlobalOfTheSameName()
    {
        var script = """
            var value = "global";
            function FindProxyForURL(url, host) {
              var value = "local";
              return value === "local" ? "PROXY local:1" : "DIRECT";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.AreEqual("PROXY local:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void ReturnAtTopLevel_EndsTheScript()
    {
        var script = """
            return;
            function FindProxyForURL(url, host) { return "PROXY after:1"; }
            """;
        // A top-level return stops evaluation, so the entry point is never declared.
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(Now));
        Assert.ThrowsExactly<PacScriptException>(() => evaluator.Evaluate(new Uri("http://example.com/")));
    }

    [TestMethod]
    public void Evaluate_IsRepeatableAcrossDestinations()
    {
        var script = """
            function FindProxyForURL(url, host) {
              return dnsDomainIs(host, ".corp") ? "DIRECT" : "PROXY proxy:8080";
            }
            """;
        var evaluator = new PacScriptEvaluator(script,
            environment: new FakePacHostEnvironment().WithHost("a.corp", "10.0.0.1"),
            timeProvider: new FixedTimeProvider(Now));

        Assert.AreEqual(PacDirectiveKind.Proxy, evaluator.Evaluate(new Uri("https://example.com/"))[0].Kind);
        Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(new Uri("https://a.corp/"))[0].Kind);
        Assert.AreEqual(PacDirectiveKind.Proxy, evaluator.Evaluate(new Uri("https://example.com/"))[0].Kind,
            "A second evaluation must not see state left by the first.");
    }
}
