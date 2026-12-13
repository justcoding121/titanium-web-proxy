using System.Collections;
using System.Net;
using System.Reflection;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.Views;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Inspector.Tests;

[TestClass]
public class LearnedBypassProcessDiagnosticsTests
{
    [TestMethod]
    public void BrowserProcessClassifier_DistinguishesBrowsersFromApps()
    {
        Assert.IsTrue(BrowserProcessClassifier.IsBrowserProcess("msedge.exe"));
        Assert.IsTrue(BrowserProcessClassifier.IsBrowserProcess("chrome"));
        Assert.IsTrue(BrowserProcessClassifier.IsBrowserProcess(@"C:\Program Files\Google\Chrome\Application\CHROME.EXE"));
        Assert.IsFalse(BrowserProcessClassifier.IsBrowserProcess("dotnet.exe"));
        Assert.IsFalse(BrowserProcessClassifier.IsBrowserProcess("notepad.exe"));
        Assert.IsFalse(BrowserProcessClassifier.IsBrowserProcess(null));
        Assert.IsFalse(BrowserProcessClassifier.IsBrowserProcess("  "));
        Assert.IsNull(BrowserProcessClassifier.Describe(null));
        Assert.IsNull(BrowserProcessClassifier.Describe("   "));
        Assert.IsNull(BrowserProcessClassifier.Describe(".exe"));

        var edge = BrowserProcessClassifier.Describe("msedge.exe");
        Assert.IsNotNull(edge);
        Assert.AreEqual("msedge", edge.ProcessName);
        Assert.IsTrue(edge.IsBrowser);

        var dotnet = BrowserProcessClassifier.Describe("dotnet.exe");
        Assert.IsNotNull(dotnet);
        Assert.AreEqual("dotnet", dotnet.ProcessName);
        Assert.IsFalse(dotnet.IsBrowser);

        var notepad = BrowserProcessClassifier.Describe("notepad.exe");
        Assert.IsNotNull(notepad);
        Assert.AreEqual("notepad", notepad.ProcessName);
        Assert.IsFalse(notepad.IsBrowser);
    }

    [TestMethod]
    public async Task InterceptionService_TracksRemovesAndClearsLearnedBypassProcess()
    {
        using var svc = new InterceptionService(new RecordingSystemProxyController());
        svc.RememberDecryptableConnectProcess(
            "Example.COM:443",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe");
        svc.RememberDecryptableConnectProcess("api.internal", "dotnet.exe");
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("example.com"));

        await svc.StartAsync(System.Net.IPAddress.Loopback, port: 0);
        Assert.IsTrue(svc.ForceLearnDecryptBypass("example.com"));
        Assert.IsTrue(svc.ForceLearnDecryptBypass("API.INTERNAL"));

        var edge = svc.GetLearnedBypassProcessInfo("example.com");
        Assert.IsNotNull(edge);
        Assert.AreEqual("msedge", edge.ProcessName);
        Assert.IsTrue(edge.IsBrowser);

        var dotnet = svc.GetLearnedBypassProcessInfo("api.internal");
        Assert.IsNotNull(dotnet);
        Assert.AreEqual("dotnet", dotnet.ProcessName);
        Assert.IsFalse(dotnet.IsBrowser);

        Assert.IsTrue(svc.RemoveDecryptFailureBypass("example.com"));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("example.com"));
        Assert.IsNotNull(svc.GetLearnedBypassProcessInfo("api.internal"));

        svc.ClearDecryptFailureBypass();
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("api.internal"));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("example.com"));

        svc.RememberDecryptableConnectProcess("again.example", "notepad.exe");
        Assert.IsTrue(svc.ForceLearnDecryptBypass("again.example"));
        var notepad = svc.GetLearnedBypassProcessInfo("again.example");
        Assert.IsNotNull(notepad);
        Assert.AreEqual("notepad", notepad.ProcessName);
        Assert.IsFalse(notepad.IsBrowser);

        svc.Dispose();
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("again.example"));
    }

    [TestMethod]
    public void FormatLearnedDisplay_IncludesProcessKindWhenKnown()
    {
        var entry = new DecryptFailureBypassEntry(
            "pin.example.com",
            strikes: 2,
            learnedAtUtc: new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            expiresAtUtc: DateTime.UtcNow.AddMinutes(30),
            bypassActive: true);
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC-6", TimeSpan.FromHours(-6), "UTC-6", "UTC-6");
        var plain = ExcludedHostsWindow.FormatLearnedDisplay(entry, InspectorClock.Local, zone);

        var unknown = ExcludedHostsWindow.FormatLearnedDisplay(entry, InspectorClock.Local, zone, process: null);
        Assert.AreEqual(plain, unknown);
        StringAssert.Contains(unknown, "pin.example.com");
        StringAssert.Contains(unknown, "Decrypt failure");
        Assert.IsFalse(unknown.Contains("(browser)", StringComparison.Ordinal));
        Assert.IsFalse(unknown.Contains("(app)", StringComparison.Ordinal));
        StringAssert.EndsWith(unknown, "2026-01-01 21:04:05 -06:00");

        var browser = ExcludedHostsWindow.FormatLearnedDisplay(
            entry,
            InspectorClock.Local,
            zone,
            new LearnedBypassProcessInfo("msedge", isBrowser: true));
        StringAssert.Contains(browser, "pin.example.com  ·  msedge (browser)  ·  Decrypt failure  ·  ");
        StringAssert.EndsWith(browser, "2026-01-01 21:04:05 -06:00");

        var app = ExcludedHostsWindow.FormatLearnedDisplay(
            entry,
            InspectorClock.Local,
            zone,
            new LearnedBypassProcessInfo("dotnet", isBrowser: false));
        StringAssert.Contains(app, "pin.example.com  ·  dotnet (app)  ·  Decrypt failure  ·  ");
        StringAssert.EndsWith(app, "2026-01-01 21:04:05 -06:00");
    }

    [TestMethod]
    public async Task LearnedBypass_BlankHostIpv6UpdateAndCachedPid_AreRecorded()
    {
        using var svc = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
            DecryptHttps = true,
        };

        Assert.IsNull(svc.GetLearnedBypassProcessInfo(""));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("   "));
        svc.RememberDecryptableConnectProcess(null, "chrome.exe");
        svc.RememberDecryptableConnectProcess("   ", "chrome.exe");
        svc.RememberDecryptableConnectProcess("blank-proc.example", null);
        svc.RememberDecryptableConnectProcess("blank-proc.example", "   ");
        svc.RememberDecryptableConnectProcess("blank-proc.example", ".exe");

        svc.RememberDecryptableConnectProcess("[2001:Db8::1]:443", "firefox.exe");
        await svc.StartAsync(IPAddress.Loopback, 0);
        Assert.IsFalse(svc.RemoveDecryptFailureBypass(""));
        Assert.IsFalse(svc.RemoveDecryptFailureBypass("   "));
        Assert.IsFalse(svc.ForceLearnDecryptBypass("   "));

        var onChanged = typeof(InterceptionService).GetMethod(
            "OnDecryptFailureBypassChanged",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var learned = new List<string>();
        svc.DecryptFailureBypassLearned += (_, entry) => learned.Add(entry.Host);
        var empty = new DecryptFailureBypassEntry(
            "",
            strikes: 1,
            learnedAtUtc: DateTime.UtcNow,
            expiresAtUtc: DateTime.UtcNow.AddMinutes(1),
            bypassActive: true);
        onChanged.Invoke(svc, [svc, empty]);
        CollectionAssert.Contains(learned, "");
        Assert.IsNull(svc.GetLearnedBypassProcessInfo(""));

        Assert.IsTrue(svc.ForceLearnDecryptBypass("blank-proc.example"));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("blank-proc.example"));

        Assert.IsTrue(svc.ForceLearnDecryptBypass("2001:db8::1"));
        var v6 = svc.GetLearnedBypassProcessInfo("[2001:db8::1]");
        Assert.IsNotNull(v6);
        Assert.AreEqual("firefox", v6.ProcessName);
        Assert.IsTrue(v6.IsBrowser);

        svc.RememberDecryptableConnectProcess("[2001:db8::1]:443", @"C:\Windows\notepad.exe");
        var updated = svc.GetLearnedBypassProcessInfo("2001:db8::1");
        Assert.IsNotNull(updated);
        Assert.AreEqual("notepad", updated.ProcessName);
        Assert.IsFalse(updated.IsBrowser);

        var rememberName = typeof(InterceptionService).GetMethod(
            "RememberProcessName",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        const int cachedPid = 4242;
        rememberName.Invoke(svc, [cachedPid, "chrome.exe"]);

        InvokeBeforeTunnel(svc, "cached-pid.example:443", EvaluatedPid(cachedPid));
        Assert.IsTrue(svc.ForceLearnDecryptBypass("cached-pid.example"));
        var cached = svc.GetLearnedBypassProcessInfo("cached-pid.example");
        Assert.IsNotNull(cached);
        Assert.AreEqual("chrome", cached.ProcessName);
        Assert.IsTrue(cached.IsBrowser);

        InvokeBeforeTunnel(svc, "uncached-pid.example:443", EvaluatedPid(999_999));
        Assert.IsTrue(svc.ForceLearnDecryptBypass("uncached-pid.example"));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("uncached-pid.example"));

        InvokeBeforeTunnel(svc, "zero-pid.example:443", EvaluatedPid(0));
        Assert.IsTrue(svc.ForceLearnDecryptBypass("zero-pid.example"));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("zero-pid.example"));

        InvokeBeforeTunnel(svc, "cold-pid.example:443", new Lazy<int>(() => 77));
        Assert.IsTrue(svc.ForceLearnDecryptBypass("cold-pid.example"));
        Assert.IsNull(svc.GetLearnedBypassProcessInfo("cold-pid.example"));
    }

    [TestMethod]
    public async Task ExcludedHostsWindow_ListsLearnedProcessKind()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-learned-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(Path.Combine(dir, "settings.json"));
        using var svc = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        svc.RememberDecryptableConnectProcess("ui.example", "msedge.exe");
        await svc.StartAsync(IPAddress.Loopback, 0);
        try
        {
            Assert.IsTrue(svc.ForceLearnDecryptBypass("ui.example"));
            using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
            await session.Dispatch(() =>
            {
                var window = new ExcludedHostsWindow(settings, readOnly: true, onSaved: null, interception: svc);
                window.Show();
                var shown = ((IEnumerable)window.LearnedList.ItemsSource!).Cast<LearnedHostRow>().ToList();
                Assert.AreEqual(1, shown.Count);
                Assert.AreEqual("ui.example", shown[0].Host);
                Assert.AreEqual("msedge (browser)", shown[0].Process);
                StringAssert.Contains(shown[0].Summary, "ui.example  ·  msedge (browser)  ·  Decrypt failure  ·  ");
                window.Close();
            }, CancellationToken.None);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // The settings file can still be open on the UI thread; the temp dir is unique.
            }
        }
    }

    private static Lazy<int> EvaluatedPid(int pid)
    {
        var lazy = new Lazy<int>(() => pid);
        _ = lazy.Value;
        return lazy;
    }

    private static void InvokeBeforeTunnel(InterceptionService svc, string authority, Lazy<int> processId)
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy,
            new IPEndPoint(IPAddress.Loopback, 4433),
            new IPEndPoint(IPAddress.Loopback, 12345));
        using var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        var tunnel = new TunnelConnectSessionEventArgs(
            proxy,
            endPoint,
            new ConnectRequest(authority.GetByteString()),
            clientStream,
            cts);
        tunnel.HttpClient.ProcessId = processId;
        var beforeTunnel = typeof(InterceptionService).GetMethod(
            "OnBeforeTunnelConnect",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((Task)beforeTunnel.Invoke(svc, [svc, tunnel])!).GetAwaiter().GetResult();
    }
}
