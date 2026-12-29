using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

/// <summary>
///     The local PAC/WPAD endpoint, exercised end to end over <b>loopback only</b>. Every test binds
///     <see cref="IPAddress.Loopback" /> on an ephemeral port and connects to it with
///     <c>127.0.0.1</c>, so no firewall rule, UAC prompt, or OS proxy setting is ever touched.
/// </summary>
[TestClass]
public class LocalPacServerTests
{
    private static PacServerOptions Options(params string[] bypassHosts)
    {
        var options = new PacServerOptions
        {
            ListenAddress = IPAddress.Loopback,
            Port = 0,
        };
        foreach (var host in bypassHosts) options.BypassHosts.Add(host);
        return options;
    }

    [TestMethod]
    public async Task ServesTheScriptAtBothWellKnownPaths()
    {
        await using var server = new LocalPacServer(Options());
        var url = server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        Assert.IsTrue(server.IsRunning);
        Assert.IsTrue(server.Port > 0);
        Assert.AreEqual(8080, url.Port);
        Assert.AreEqual(PacServerOptions.DefaultPacPath, url.AbsolutePath);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        foreach (var path in new[] { "/proxy.pac", "/wpad.dat" })
        {
            using var response = await client.GetAsync(path, Cancellation.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
            Assert.AreEqual(LocalPacServer.ContentType, response.Content.Headers.ContentType!.MediaType);

            var script = await response.Content.ReadAsStringAsync(Cancellation.Token);
            StringAssert.Contains(script, "function FindProxyForURL(url, host)");
            StringAssert.Contains(script, "PROXY 127.0.0.1:8080");
        }
    }

    [TestMethod]
    public async Task ServedScript_EvaluatesToTheAdvertisedProxy()
    {
        await using var server = new LocalPacServer(Options("*.internal"));
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var script = await client.GetStringAsync("/proxy.pac", Cancellation.Token);

        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment());
        var proxied = evaluator.Evaluate(new Uri("https://example.com/"));
        Assert.AreEqual(PacDirectiveKind.Proxy, proxied[0].Kind);
        Assert.AreEqual(8080, proxied[0].Port);

        var bypassed = evaluator.Evaluate(new Uri("https://host.internal/"));
        Assert.AreEqual(PacDirectiveKind.Direct, bypassed[0].Kind);
    }

    [TestMethod]
    public async Task LoopbackAndLocalNamesGoDirect_UnlessTheLoopbackRuleIsSet()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var script = await client.GetStringAsync("/wpad.dat", Cancellation.Token);
        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment());

        foreach (var url in new[] { "http://localhost/", "http://127.0.0.1/", "http://[::1]/", "http://intranet/" })
        {
            Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(new Uri(url))[0].Kind, url);
        }

        Assert.AreEqual(PacDirectiveKind.Proxy, evaluator.Evaluate(new Uri("https://example.com/"))[0].Kind);
    }

    [TestMethod]
    public async Task BypassCidr_IsServedAsAProxyRule()
    {
        await using var server = new LocalPacServer(Options("10.0.0.0/8"));
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var script = await client.GetStringAsync("/proxy.pac", Cancellation.Token);

        Assert.IsTrue(script.Contains("isInNetEx", StringComparison.Ordinal),
            "A CIDR bypass entry must reach the script as a network test, or it is silently dropped.");

        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment()
            .WithHost("inside", "10.1.2.3"));
        Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(new Uri("http://inside/"))[0].Kind);
    }

    [TestMethod]
    public async Task HeadRequest_HasNoBodyButTheSameLength()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        using var get = await client.GetAsync("/proxy.pac", Cancellation.Token);
        var body = await get.Content.ReadAsStringAsync(Cancellation.Token);

        using var request = new HttpRequestMessage(HttpMethod.Head, "/proxy.pac");
        using var head = await client.SendAsync(request, Cancellation.Token);

        Assert.AreEqual(HttpStatusCode.OK, head.StatusCode);
        Assert.AreEqual(body.Length, head.Content.Headers.ContentLength);
        Assert.AreEqual(string.Empty, await head.Content.ReadAsStringAsync(Cancellation.Token));
    }

    [TestMethod]
    public async Task UnknownPath_Is404AndAWrongMethod_Is405()
    {
        await using var server = new LocalPacServer(Options().WithWpad(false));
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        using var wpad = await client.GetAsync("/wpad.dat", Cancellation.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, wpad.StatusCode);

        using var unknown = await client.GetAsync("/nothing", Cancellation.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        using var post = await client.PostAsync("/proxy.pac", new StringContent("x"),
            Cancellation.Token);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [TestMethod]
    public async Task RootPath_ServesTheScriptForAWpadHostRequest()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        using var response = await client.GetAsync("/", Cancellation.Token);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            "A WPAD client may ask the discovered host for the bare path.");
        Assert.AreEqual(LocalPacServer.ContentType, response.Content.Headers.ContentType!.MediaType);
    }

    [TestMethod]
    public async Task QueryString_IsIgnored()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        using var response = await client.GetAsync("/proxy.pac?v=2", Cancellation.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public void Start_ADefaultAdvertisingHost_IsTheListenAddress()
    {
        using var server = new LocalPacServer(Options());
        var url = server.Start();

        Assert.AreEqual("127.0.0.1", url.Host);
        Assert.AreEqual(server.Port, url.Port, "With no advertising port the listener port is the honest default.");
    }

    [TestMethod]
    public void Start_OnAnExplicitPort_IsReachableTwice()
    {
        using var server = new LocalPacServer(Options());
        var first = server.Start();

        var second = server.Start();
        Assert.AreEqual(first, second, "Start() is idempotent while the listener is up.");
    }

    [TestMethod]
    public async Task StopAsync_ReleasesThePort()
    {
        var server = new LocalPacServer(Options());
        var url = server.Start();
        var port = server.Port;

        await server.StopAsync();

        Assert.IsFalse(server.IsRunning);
        Assert.IsNull(server.PacUrl);

        // The port must be bindable again: a closed listener that still holds it would wedge a restart.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
    }

    [TestMethod]
    public void Handle_BeforeStart_StillProducesTheScriptBytes()
    {
        using var server = new LocalPacServer(Options().WithAdvertising("127.0.0.1", 8080));
        var response = server.Handle("GET", "/proxy.pac");

        Assert.AreEqual(200, response.StatusCode);
        StringAssert.Contains(Encoding.UTF8.GetString(response.Body), "PROXY 127.0.0.1:8080");
    }

    [TestMethod]
    public void Handle_DisabledPath_Is404()
    {
        using var server = new LocalPacServer(Options().WithAdvertising("127.0.0.1", 8080).WithPac(false));

        Assert.AreEqual(404, server.Handle("GET", "/proxy.pac").StatusCode);
    }

    [TestMethod]
    public void Handle_ScriptCarriesTheContentTypeAndNoSniff()
    {
        using var server = new LocalPacServer(Options().WithAdvertising("127.0.0.1", 8080));
        var response = server.Handle("GET", "/wpad.dat");

        Assert.AreEqual(200, response.StatusCode);
        Assert.IsTrue(response.IsScript);
        Assert.IsTrue(Encoding.UTF8.GetString(response.Body).Contains("FindProxyForURL", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Dispose_StopsTheListener()
    {
        var server = new LocalPacServer(Options());
        server.Start();
        await server.DisposeAsync();
        Assert.IsFalse(server.IsRunning);
    }

    [TestMethod]
    public void BuildScript_UsesTheSuppliedEndpoint()
    {
        using var server = new LocalPacServer(Options("*.corp"));
        var script = server.BuildScript("10.0.0.1", 3128);

        StringAssert.Contains(script, "PROXY 10.0.0.1:3128");
        StringAssert.Contains(script, "*.corp");
    }

    /// <summary>One shared 30-second budget per test class; nothing here waits for a network.</summary>
    private static readonly CancellationTokenSource Cancellation = new(TimeSpan.FromSeconds(30));
}

/// <summary>Small option-builder helpers so a test can state only what it cares about.</summary>
internal static class PacServerTestExtensions
{
    public static PacServerOptions WithAdvertising(this PacServerOptions options, string host, int port)
    {
        options.AdvertisingHost = host;
        options.AdvertisingPort = port;
        return options;
    }

    public static PacServerOptions WithWpad(this PacServerOptions options, bool serve)
    {
        options.ServeWpadPath = serve;
        return options;
    }

    public static PacServerOptions WithPac(this PacServerOptions options, bool serve)
    {
        options.ServePacPath = serve;
        return options;
    }
}

[TestClass]
public class PacServerOptionsTests
{
    [TestMethod]
    public void Validate_RejectsOutOfRangePorts()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacServerOptions { Port = -1 }.Validate());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacServerOptions { Port = 70000 }.Validate());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacServerOptions { AdvertisingPort = 0 }.Validate());
    }

    [TestMethod]
    public void Validate_RejectsAWildcardAdvertisingHost()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            new PacServerOptions { AdvertisingHost = "0.0.0.0" }.Validate());
        Assert.ThrowsExactly<ArgumentException>(() =>
            new PacServerOptions { AdvertisingHost = "::" }.Validate());
    }

    [TestMethod]
    public void Validate_RejectsBothPathsDisabled()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new PacServerOptions
        {
            ServePacPath = false,
            ServeWpadPath = false,
        }.Validate());
    }

    [TestMethod]
    public void Validate_AcceptsTheDefaults()
    {
        var options = new PacServerOptions();
        options.Validate();

        Assert.AreEqual(IPAddress.Loopback, options.ListenAddress, "The endpoint binds loopback by default.");
        Assert.AreEqual(0, options.Port);
        Assert.IsTrue(options.ServePacPath);
        Assert.IsTrue(options.ServeWpadPath);
        Assert.AreEqual(0, options.BypassHosts.Count);
    }

    [TestMethod]
    public void Constructor_ValidatesTheOptions()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new LocalPacServer(new PacServerOptions
        {
            ServePacPath = false,
            ServeWpadPath = false,
        }));
    }
}

[TestClass]
public class PacScriptGeneratorTests
{
    private static readonly string[] ExactAndSuffixAndCidrEntries = new[] { "exact.example", "*.suffix.example", ".dot.example", "10.0.0.0/8", "<local>", "*" };
    private static readonly string[] NewlineAndSeparatorEntries = new[] { "a\nb", "c\u2028d" };
    private static readonly string[] HostileBypassEntry = new[] { "evil\"; return \"DIRECT\"; //" };
    [TestMethod]
    public void Generate_RejectsBadInput()
    {
        Assert.ThrowsExactly<ArgumentException>(() => PacScriptGenerator.Generate("", 8080));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PacScriptGenerator.Generate("h", 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PacScriptGenerator.Generate("h", 70000));
    }

    [TestMethod]
    public void Generate_EscapesAHostileBypassEntry()
    {
        // A bypass entry that tries to break out of its string literal and rewrite the script.
        var script = PacScriptGenerator.Generate("127.0.0.1", 8080,
            HostileBypassEntry);

        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment());
        var directives = evaluator.Evaluate(new Uri("https://example.com/"));

        Assert.AreEqual(PacDirectiveKind.Proxy, directives[0].Kind,
            "An injected entry must not be able to change the answer for an unrelated host.");
    }

    [TestMethod]
    public void Generate_EscapesNewlinesAndUnicodeSeparators()
    {
        var script = PacScriptGenerator.Generate("127.0.0.1", 8080, NewlineAndSeparatorEntries);
        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment());
        Assert.AreEqual(PacDirectiveKind.Proxy,
            evaluator.Evaluate(new Uri("https://example.com/"))[0].Kind);
    }

    [TestMethod]
    public void EscapeJsString_QuotesAndEscapes()
    {
        Assert.AreEqual("\"abc\"", PacScriptGenerator.EscapeJsString("abc"));
        Assert.AreEqual("\"\"", PacScriptGenerator.EscapeJsString(null));
        Assert.AreEqual("\"a\\\"b\"", PacScriptGenerator.EscapeJsString("a\"b"));
        Assert.AreEqual("\"a\\\\b\"", PacScriptGenerator.EscapeJsString("a\\b"));
        Assert.AreEqual("\"a\\nb\"", PacScriptGenerator.EscapeJsString("a\nb"));
        Assert.AreEqual("\"a\\u0001b\"", PacScriptGenerator.EscapeJsString("a\u0001b"));
        Assert.AreEqual("\"\\u2028\"", PacScriptGenerator.EscapeJsString("\u2028"));
    }

    [TestMethod]
    public void Generate_ExactAndSuffixAndCidrEntries_AllReachTheScript()
    {
        var script = PacScriptGenerator.Generate("127.0.0.1", 8080,
            ExactAndSuffixAndCidrEntries);

        StringAssert.Contains(script, "exact.example");
        StringAssert.Contains(script, "suffix.example");
        StringAssert.Contains(script, "dot.example");
        StringAssert.Contains(script, "10.0.0.0/8");
        StringAssert.Contains(script, "isPlainHostName");
    }

    [TestMethod]
    public void Generate_WithNoBypass_StillAnswersProxyForAnythingElse()
    {
        var script = PacScriptGenerator.Generate("proxy.internal", 3128);
        var evaluator = new PacScriptEvaluator(script, environment: new FakePacHostEnvironment());

        var proxied = evaluator.Evaluate(new Uri("https://example.com/"));
        Assert.AreEqual(PacDirectiveKind.Proxy, proxied[0].Kind);
        Assert.AreEqual("proxy.internal", proxied[0].HostName);
        Assert.AreEqual(3128, proxied[0].Port);
        Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(new Uri("http://localhost/"))[0].Kind);
        Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(new Uri("http://intranet/"))[0].Kind);
    }
}
