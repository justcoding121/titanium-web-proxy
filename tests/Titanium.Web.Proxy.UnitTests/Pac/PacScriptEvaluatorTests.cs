using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

/// <summary>
///     A host environment with no I/O: name resolution and local addresses come from fixed tables, so
///     every PAC evaluation in these tests is deterministic and never touches a real resolver.
/// </summary>
internal sealed class FakePacHostEnvironment : IPacHostEnvironment
{
    private readonly Dictionary<string, IReadOnlyList<IPAddress>> hosts =
        new(StringComparer.OrdinalIgnoreCase);

    public FakePacHostEnvironment WithHost(string host, params string[] addresses)
    {
        var parsed = new List<IPAddress>();
        foreach (var address in addresses) parsed.Add(IPAddress.Parse(address));
        hosts[host] = parsed;
        return this;
    }

    public FakePacHostEnvironment WithLocal(params string[] addresses)
    {
        var parsed = new List<IPAddress>();
        foreach (var address in addresses) parsed.Add(IPAddress.Parse(address));
        LocalAddresses = parsed;
        return this;
    }

    public IReadOnlyList<IPAddress> LocalAddresses { get; private set; } = [];

    public IReadOnlyList<IPAddress> Resolve(string host) =>
        hosts.TryGetValue(host, out var addresses) ? addresses : [];
}

[TestClass]
public class PacScriptEvaluatorTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 13, 15, 30, 45, TimeSpan.Zero);

    private static PacScriptEvaluator Create(string script, IPacHostEnvironment? environment = null,
        PacScriptLimits? limits = null) =>
        new(script,
            environment: environment ?? new FakePacHostEnvironment().WithLocal("192.0.2.10"),
            limits: limits,
            timeProvider: new FixedTimeProvider(FixedNow));

    private static Uri Url(string value) => new(value);

    [TestMethod]
    public void Evaluate_ProxyDirective_ReturnsProxyThenDirect()
    {
        const string script = "function FindProxyForURL(url, host) { return \"PROXY 10.0.0.1:8080\"; }";
        var directives = Create(script).Evaluate(Url("https://example.com/"));

        Assert.AreEqual(2, directives.Count);
        Assert.AreEqual(PacDirectiveKind.Proxy, directives[0].Kind);
        Assert.AreEqual("10.0.0.1", directives[0].HostName);
        Assert.AreEqual(8080, directives[0].Port);
        Assert.AreEqual(PacDirectiveKind.Direct, directives[1].Kind,
            "A lone proxy still falls back to DIRECT so one dead hop cannot fail the request.");
    }

    [TestMethod]
    public void Evaluate_DirectOnly_ReturnsDirect()
    {
        const string script = "function FindProxyForURL(url, host) { return \"DIRECT\"; }";
        var directives = Create(script).Evaluate(Url("http://example.com/"));

        Assert.AreEqual(1, directives.Count);
        Assert.AreEqual(PacDirectiveKind.Direct, directives[0].Kind);
    }

    [TestMethod]
    public void Evaluate_ListWithoutDirect_GainsADirectFallback()
    {
        const string script = "function FindProxyForURL(url, host) { return \"PROXY a:80; SOCKS5 b:1080\"; }";
        var directives = Create(script).Evaluate(Url("http://example.com/"));

        Assert.AreEqual(3, directives.Count);
        Assert.AreEqual("a", directives[0].HostName);
        Assert.AreEqual(PacDirectiveKind.Socks5, directives[1].Kind);
        Assert.AreEqual(PacDirectiveKind.Direct, directives[2].Kind,
            "A script that never names DIRECT must still fall back to one.");
    }

    [TestMethod]
    public void Evaluate_PlanCarriesTheOrderedCandidates()
    {
        const string script = "function FindProxyForURL(url, host) { return \"PROXY a:80; DIRECT\"; }";
        var plan = Create(script).EvaluatePlan(Url("http://example.com/"));

        Assert.AreEqual(2, plan.Count);
        Assert.IsFalse(plan.StartsDirect);
        Assert.AreEqual("a", plan.CandidateAt(0).HostName);
        Assert.IsTrue(plan.CandidateAt(1).IsDirect);
        Assert.IsTrue(plan.HasNext(0));
        Assert.IsFalse(plan.HasNext(1));
    }

    [TestMethod]
    public void Evaluate_MissingEntryPoint_Throws()
    {
        var evaluator = Create("function Other(url, host) { return \"DIRECT\"; }");
        Assert.ThrowsExactly<PacScriptException>(() => evaluator.Evaluate(Url("http://example.com/")));
    }

    [TestMethod]
    public void Evaluate_RawText_IsReturnedUnparsed()
    {
        const string script = "function FindProxyForURL(url, host) { return \"PROXY  a:1 ;  \"; }";
        Assert.AreEqual("PROXY  a:1 ;  ", Create(script).EvaluateRaw(Url("http://example.com/")));
    }

    [TestMethod]
    public void Evaluate_ReturningNothing_ReportsNoRawValueAndDirect()
    {
        const string script = "function FindProxyForURL(url, host) { var x = 1; }";
        var evaluator = Create(script);
        Assert.IsNull(evaluator.EvaluateRaw(Url("http://example.com/")));
        Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(Url("http://example.com/"))[0].Kind);
    }

    [TestMethod]
    public void Evaluate_ScriptOverTheLengthLimit_IsRejected()
    {
        var script = "function FindProxyForURL(url, host) { " + new string(' ', 200) + "return \"DIRECT\"; }";
        var evaluator = Create(script, limits: new PacScriptLimits { MaxScriptLength = 64 });
        var ex = Assert.ThrowsExactly<PacScriptException>(() => evaluator.Evaluate(Url("http://e.test/")));
        StringAssert.Contains(ex.Message, "over the");
    }

    [TestMethod]
    public void Evaluate_InfiniteLoop_StopsAtTheStepLimit()
    {
        const string script = "function FindProxyForURL(url, host) { while (true) { } return \"DIRECT\"; }";
        var evaluator = Create(script, limits: new PacScriptLimits { MaxSteps = 5000 });
        var ex = Assert.ThrowsExactly<PacScriptException>(() => evaluator.Evaluate(Url("http://e.test/")));
        StringAssert.Contains(ex.Message, "step limit");
    }

    [TestMethod]
    public void Evaluate_RunawayRecursion_StopsAtTheDepthLimit()
    {
        const string script = """
            function FindProxyForURL(url, host) { return recurse(0); }
            function recurse(n) { return recurse(n + 1); }
            """;
        var evaluator = Create(script, limits: new PacScriptLimits { MaxDepth = 16 });
        var ex = Assert.ThrowsExactly<PacScriptException>(() => evaluator.Evaluate(Url("http://e.test/")));
        StringAssert.Contains(ex.Message, "call-depth limit");
    }

    [TestMethod]
    public void Evaluate_EvalFunction_IsUnavailable()
    {
        const string script = "function FindProxyForURL(url, host) { return eval(\"1+1\"); }";
        var ex = Assert.ThrowsExactly<PacScriptException>(() => Create(script).Evaluate(Url("http://e.test/")));
        StringAssert.Contains(ex.Message, "eval");
    }

    [TestMethod]
    public void Evaluate_UnknownConstructor_IsRejected()
    {
        const string script = "function FindProxyForURL(url, host) { var x = new XMLHttpRequest(); return \"DIRECT\"; }";
        var ex = Assert.ThrowsExactly<PacScriptException>(() => Create(script).Evaluate(Url("http://e.test/")));
        StringAssert.Contains(ex.Message, "XMLHttpRequest");
    }

    [TestMethod]
    public void Evaluate_SyntaxError_IsReportedAsAScriptFault()
    {
        const string script = "function FindProxyForURL(url, host) { return 1 + ; }";
        Assert.ThrowsExactly<PacScriptException>(() => Create(script).Evaluate(Url("http://e.test/")));
    }

    [TestMethod]
    public void Evaluate_FunctionExpression_IsRejected()
    {
        const string script = "function FindProxyForURL(url, host) { var f = function() { return 1; }; return \"DIRECT\"; }";
        var ex = Assert.ThrowsExactly<PacScriptException>(() => Create(script).Evaluate(Url("http://e.test/")));
        StringAssert.Contains(ex.Message, "Function expressions");
    }

    [TestMethod]
    public void Evaluate_UnterminatedStringAndComment_AreRejected()
    {
        Assert.ThrowsExactly<PacScriptException>(() =>
            Create("function FindProxyForURL(url, host) { return \"DIRECT; }").Evaluate(Url("http://e.test/")));
        Assert.ThrowsExactly<PacScriptException>(() =>
            Create("function FindProxyForURL(url, host) { /* x return \"DIRECT\"; }").Evaluate(Url("http://e.test/")));
    }

    [TestMethod]
    public void Evaluate_NonEntryPoint_StillUsesTheConfiguredName()
    {
        const string script = "function FindProxyForURLEx(url, host) { return \"PROXY v6:80\"; }";
        var evaluator = new PacScriptEvaluator(script, PacEntryPoints.Ipv6,
            new FakePacHostEnvironment(), timeProvider: new FixedTimeProvider(FixedNow));

        Assert.AreEqual(PacEntryPoints.Ipv6, evaluator.EntryPoint);
        Assert.AreEqual("v6", evaluator.Evaluate(Url("http://[2001:db8::1]/"))[0].HostName);
    }
}

/// <summary>A clock with no state, so <c>new Date()</c> and the range helpers are deterministic.</summary>
internal sealed class FixedTimeProvider : TimeProvider
{
    private readonly DateTimeOffset now;

    public FixedTimeProvider(DateTimeOffset now)
    {
        this.now = now;
    }

    public override DateTimeOffset GetUtcNow() => now;
}
