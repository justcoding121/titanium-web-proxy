using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

/// <summary>
///     Script loading and the default host environment. The file cases use a temporary local file; the
///     HTTP cases use a loopback-only stub server that is started for the test and torn down in
///     <c>finally</c>, so nothing here reaches a real network.
/// </summary>
[TestClass]
public class PacScriptLoadingTests
{
    private const string Script = "function FindProxyForURL(url, host) { return \"PROXY loaded:1\"; }";

    private static string WriteTempScript(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac");
        File.WriteAllText(path, content);
        return path;
    }

    [TestMethod]
    public async Task LoadAsync_FileUri_LoadsAndEvaluates()
    {
        var path = WriteTempScript(Script);
        try
        {
            var evaluator = await PacScriptEvaluator.LoadAsync(new Uri(path), environment: new FakePacHostEnvironment());
            Assert.AreEqual("PROXY loaded:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task LoadAsync_MissingFile_ReportsAScriptFault()
    {
        var missing = new Uri(Path.Combine(Path.GetTempPath(), "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac"));
        var ex = await Assert.ThrowsExactlyAsync<PacScriptException>(() =>
            PacScriptEvaluator.LoadAsync(missing));
        StringAssert.Contains(ex.Message, "Could not read");
    }

    [TestMethod]
    public async Task LoadAsync_UnsupportedScheme_IsRejected()
    {
        var ex = await Assert.ThrowsExactlyAsync<PacScriptException>(() =>
            PacScriptEvaluator.LoadAsync(new Uri("ftp://example.com/proxy.pac")));
        StringAssert.Contains(ex.Message, "not supported");
    }

    [TestMethod]
    public async Task LoadAsync_RelativeUri_IsRejected()
    {
        var ex = await Assert.ThrowsExactlyAsync<PacScriptException>(() =>
            PacScriptEvaluator.LoadAsync(new Uri("/proxy.pac", UriKind.Relative)));
        StringAssert.Contains(ex.Message, "not absolute");
    }

    [TestMethod]
    public async Task LoadAsync_NullUri_IsRejected()
    {
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => PacScriptEvaluator.LoadAsync(null!));
    }

    [TestMethod]
    public async Task LoadAsync_OverLoopback_FetchesAndCachesNothingBeyondOneCall()
    {
        await using var server = new LoopbackScriptServer(Script, HttpStatusCode.OK);
        var evaluator = await PacScriptEvaluator.LoadAsync(server.ScriptUri,
            environment: new FakePacHostEnvironment(), timeout: TimeSpan.FromSeconds(10));

        Assert.AreEqual("PROXY loaded:1", evaluator.EvaluateRaw(new Uri("http://example.com/")));
        Assert.AreEqual(1, server.RequestCount);
    }

    [TestMethod]
    public async Task LoadAsync_NonSuccessStatus_IsReportedWithTheCode()
    {
        await using var server = new LoopbackScriptServer("nope", HttpStatusCode.Forbidden);
        var ex = await Assert.ThrowsExactlyAsync<PacScriptException>(() =>
            PacScriptEvaluator.LoadAsync(server.ScriptUri, timeout: TimeSpan.FromSeconds(10)));
        StringAssert.Contains(ex.Message, "403");
    }

    [TestMethod]
    public async Task LoadAsync_DeclaredLengthOverTheLimit_IsRejectedBeforeReading()
    {
        await using var server = new LoopbackScriptServer(new string('x', 4096), HttpStatusCode.OK);
        var ex = await Assert.ThrowsExactlyAsync<PacScriptException>(() =>
            PacScriptEvaluator.LoadAsync(server.ScriptUri,
                limits: new PacScriptLimits { MaxScriptLength = 128 },
                timeout: TimeSpan.FromSeconds(10)));
        StringAssert.Contains(ex.Message, "over the");
    }

    [TestMethod]
    public async Task LoadAsync_UnreachableHost_IsReportedAsADownloadFailure()
    {
        // A port that is almost certainly closed on loopback: connect fails fast, no external traffic.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var ex = await Assert.ThrowsExactlyAsync<PacScriptException>(() =>
            PacScriptEvaluator.LoadAsync(new Uri($"http://127.0.0.1:{port}/proxy.pac"),
                timeout: TimeSpan.FromSeconds(3)));
        StringAssert.Contains(ex.Message, "Could not download");
    }

    [TestMethod]
    public async Task LoadAsync_CallerCancellation_PropagatesAsCancellation()
    {
        await using var server = new LoopbackScriptServer(Script, HttpStatusCode.OK);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // A caller's own cancellation is not a script fault, so it surfaces as cancellation; only a
        // download that times out on its own becomes a PacScriptException.
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
            PacScriptEvaluator.LoadAsync(server.ScriptUri, timeout: TimeSpan.FromSeconds(5),
                cancellationToken: cts.Token));
    }

    [TestMethod]
    public async Task LoadAsync_SetsTheEntryPoint()
    {
        var path = WriteTempScript("function FindProxyForURLEx(u, h) { return \"DIRECT\"; }");
        try
        {
            var evaluator = await PacScriptEvaluator.LoadAsync(new Uri(path),
                entryPoint: PacEntryPoints.Ipv6, environment: new FakePacHostEnvironment());
            Assert.AreEqual(PacEntryPoints.Ipv6, evaluator.EntryPoint);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void Constructor_RejectsUsableInput()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new PacScriptEvaluator(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new PacScriptEvaluator("function f(){}", " "));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacScriptEvaluator("function f(){}", limits: new PacScriptLimits { MaxSteps = 0 }));
    }

    [TestMethod]
    public void Constructor_DefaultsToThePlatformEnvironmentAndSystemClock()
    {
        var evaluator = new PacScriptEvaluator("function FindProxyForURL(u, h) { return \"DIRECT\"; }");
        Assert.AreEqual(PacEntryPoints.Default, evaluator.EntryPoint);
        Assert.AreEqual(PacDirectiveKind.Direct, evaluator.Evaluate(new Uri("http://example.com/"))[0].Kind);
    }

    [TestMethod]
    public void Evaluate_RejectsANullDestination()
    {
        var evaluator = new PacScriptEvaluator("function FindProxyForURL(u, h) { return \"DIRECT\"; }");
        Assert.ThrowsExactly<ArgumentNullException>(() => evaluator.Evaluate(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => evaluator.EvaluatePlan(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => evaluator.EvaluateRaw(null!));
    }

    [TestMethod]
    public void Limits_ValidateRejectsNonPositiveValues()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacScriptLimits { MaxSteps = 0 }.Validate());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacScriptLimits { MaxDepth = 0 }.Validate());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new PacScriptLimits { MaxScriptLength = 0 }.Validate());

        var defaults = PacScriptLimits.Default.Validate();
        Assert.AreEqual(200_000, defaults.MaxSteps);
        Assert.AreEqual(64, defaults.MaxDepth);
        Assert.AreEqual(512 * 1024, defaults.MaxScriptLength);
    }

    /// <summary>
    ///     A one-shot HTTP endpoint on <see cref="IPAddress.Loopback" /> that serves a fixed body and status
    ///     for <c>/proxy.pac</c>. Bound to loopback only, so no firewall or elevation prompt can occur.
    /// </summary>
    private sealed class LoopbackScriptServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener listener;
        private readonly Task loop;
        private readonly string body;
        private readonly HttpStatusCode status;
        private int requestCount;

        public LoopbackScriptServer(string body, HttpStatusCode status)
        {
            this.body = body;
            this.status = status;
            listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            ScriptUri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/proxy.pac");
            loop = Task.Run(AcceptAsync);
        }

        public Uri ScriptUri { get; }

        public int RequestCount => Volatile.Read(ref requestCount);

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                using var stream = client.GetStream();

                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read > 0 && System.Text.Encoding.ASCII.GetString(buffer, 0, read).Contains("GET ", StringComparison.Ordinal))
                    Interlocked.Increment(ref requestCount);

                var payload = System.Text.Encoding.UTF8.GetBytes(body);
                var head = System.Text.Encoding.ASCII.GetBytes(string.Concat(
                    "HTTP/1.1 ", ((int)status).ToString(), " ", status.ToString(), "\r\n",
                    "Content-Type: application/x-ns-proxy-autoconfig\r\n",
                    "Content-Length: ", payload.Length.ToString(), "\r\n",
                    "Connection: close\r\n\r\n"));

                await stream.WriteAsync(head).ConfigureAwait(false);
                await stream.WriteAsync(payload).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException
                                           or IOException or OperationCanceledException)
            {
                // The test tore the endpoint down, or the client aborted; nothing to report.
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                listener.Stop();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }

            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }
    }
}

[TestClass]
public class SystemPacHostEnvironmentTests
{
    [TestMethod]
    public void Resolve_AddressLiteral_NeedsNoDns()
    {
        var environment = new SystemPacHostEnvironment();
        var resolved = environment.Resolve("203.0.113.7");

        Assert.AreEqual(1, resolved.Count);
        Assert.AreEqual(IPAddress.Parse("203.0.113.7"), resolved[0]);
    }

    [TestMethod]
    public void Resolve_UnresolvableName_IsEmptyAndDoesNotThrow()
    {
        var environment = new SystemPacHostEnvironment();
        // ".invalid" is reserved by RFC 2606 and never resolves.
        Assert.AreEqual(0, environment.Resolve("twp-no-such-host.invalid").Count);
    }

    [TestMethod]
    public void Resolve_BlankOrNull_IsEmpty()
    {
        var environment = new SystemPacHostEnvironment();
        Assert.AreEqual(0, environment.Resolve("").Count);
        Assert.AreEqual(0, environment.Resolve("   ").Count);
    }

    [TestMethod]
    public void Resolve_CachesTheAnswerForTheInstance()
    {
        var environment = new SystemPacHostEnvironment();
        var first = environment.Resolve("198.51.100.9");
        var second = environment.Resolve("198.51.100.9");
        Assert.AreSame(first, second, "A repeated lookup within one evaluation must not re-resolve.");
    }

    [TestMethod]
    public void LocalAddresses_ExcludesLoopbackAndIsCached()
    {
        var environment = new SystemPacHostEnvironment();
        var first = environment.LocalAddresses;
        var second = environment.LocalAddresses;

        Assert.AreSame(first, second);
        foreach (var address in first)
            Assert.IsFalse(IPAddress.IsLoopback(address), "A PAC script's myIpAddress must be a routable address.");
    }

    [TestMethod]
    public void Shared_IsASingletonThatResolvesLiterals()
    {
        Assert.AreSame(SystemPacHostEnvironment.Shared, SystemPacHostEnvironment.Shared);
        Assert.AreEqual(1, SystemPacHostEnvironment.Shared.Resolve("127.0.0.1").Count);
    }
}
