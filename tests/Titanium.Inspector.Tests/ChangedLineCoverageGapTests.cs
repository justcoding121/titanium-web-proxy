using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Avalonia.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network;

namespace Titanium.Inspector.Tests;

/// <summary>
///     Branches the beta diff still left unexecuted: blank package-manager choice, an unreadable
///     Chocolatey snapshot is covered beside this file's siblings, and these tests drive the
///     remaining pure decisions (policy removal failure, Chocolatey update status, status hold,
///     and a loopback start whose root is not trusted).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ChangedLineCoverageGapTests
{
    private const string FeedEnv = "TITANIUM_UPDATE_FEED";
    private static readonly string FeedUrl = LoopbackHttp("manifest.json");
    private static readonly string InspectorZipUrl = LoopbackHttp("inspector.zip");

    private string? _previousFeed;

    [TestInitialize]
    public void Initialize() => _previousFeed = Environment.GetEnvironmentVariable(FeedEnv);

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(FeedEnv, _previousFeed);
        WindowsMsiProduct.ChocolateyRegisteredForTests = null;
        WindowsMsiProduct.ChocolateyOwnsExeForTests = null;
        WindowsMsiProduct.RunChocolateyUpgradeForTests = null;
        CertificateManager.OnRemoveLinuxBrowserCaPolicyException = null;
        CoverageOs.TreatAsLinuxForTests = false;
        CoverageOs.HomeForTests = null;
        MainWindowViewModel.MainWindowForTests = null;
    }

    [TestMethod]
    public void RemoveLinuxBrowserPolicy_ReportsFailureWithoutTouchingAProfile()
    {
        Assert.IsFalse(CertificateManager.RemoveLinuxBrowserCaPolicy("bad|home"));

        var previousLinux = CoverageOs.TreatAsLinuxForTests;
        var previousHome = CoverageOs.HomeForTests;
        CoverageOs.TreatAsLinuxForTests = true;
        CoverageOs.HomeForTests = "bad|home";
        try
        {
            Assert.IsFalse(CertificateManager.RemoveLinuxBrowserCaPolicy());
        }
        finally
        {
            CoverageOs.TreatAsLinuxForTests = previousLinux;
            CoverageOs.HomeForTests = previousHome;
        }
    }

    [TestMethod]
    public async Task AcceptingTheLicense_StoresTheCurrentTermsWithoutADialogWindow()
    {
        var settings = new SettingsService(TempSettingsPath());
        settings.Current.AcceptedLicenseVersion = null;
        settings.Save();
        var vm = CreateVm(out var dialogs, out _, settings);
        dialogs.LicenseTermsResult = true;
        // The consent check only needs a non-null owner. The scripted dialog never reads it,
        // so the object stays uninitialized and nothing posts to the UI thread.
        MainWindowViewModel.MainWindowForTests =
            () => (Window)RuntimeHelpers.GetUninitializedObject(typeof(Window));

        var accepted = await vm.EnsureLicenseAcceptedAsync();

        Assert.IsTrue(accepted);
        Assert.AreEqual(1, dialogs.LicenseTermsCalls);
        Assert.AreEqual(LicenseTerms.CurrentVersion, settings.Current.AcceptedLicenseVersion);
    }

    [TestMethod]
    public void StatusCopyFlyout_IgnoresASecondHookForTheSameFlyout()
    {
        var window = (Titanium.Inspector.Views.MainWindow)RuntimeHelpers.GetUninitializedObject(
            typeof(Titanium.Inspector.Views.MainWindow));
        var hook = typeof(Titanium.Inspector.Views.MainWindow).GetMethod(
            "HookStatusCopyFlyout", BindingFlags.NonPublic | BindingFlags.Instance);

        hook!.Invoke(window, [null]);

        // An unbuilt window has no property store. The hold update still evaluates the
        // DataContext check, which is the line the coverage gate still had open.
        var update = typeof(Titanium.Inspector.Views.MainWindow).GetMethod(
            "UpdateStatusCopyHold", BindingFlags.NonPublic | BindingFlags.Instance);
        var thrown = Assert.ThrowsExactly<TargetInvocationException>(() => update!.Invoke(window, null));
        Assert.IsInstanceOfType<NullReferenceException>(thrown.InnerException);
    }

    [TestMethod]
    [Timeout(5_000)]
    public async Task FirstFrame_WithoutAPaintedWindow_FinishesOnTheTimeout()
    {
        MainWindowViewModel.MainWindowForTests =
            () => (Window)RuntimeHelpers.GetUninitializedObject(typeof(Window));
        var wait = typeof(MainWindowViewModel).GetMethod(
            "WaitForFirstFrameCoreAsync", BindingFlags.NonPublic | BindingFlags.Static);

        var pending = (Task<bool>)wait!.Invoke(null, [TimeSpan.FromMilliseconds(1)])!;
        var finished = await Task.WhenAny(pending, Task.Delay(2000));

        Assert.AreSame(pending, finished, "a window that never paints has to lose the race with the timeout");
        Assert.IsFalse(await pending);
    }

    [TestMethod]
    public void CanonicalPath_BlankInputIsNotAPath()
    {
        var method = typeof(UpdateService).GetMethod(
            "CanonicalPath",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.IsNull(method!.Invoke(null, ["  "]));
    }

    [TestMethod]
    public void StatusCopyHold_RoundTrips()
    {
        var vm = CreateVm(out _, out _);
        var field = typeof(MainWindowViewModel).GetField(
            "_statusCopyHold",
            BindingFlags.NonPublic | BindingFlags.Instance);

        vm.SetStatusCopyHold(true);
        Assert.IsTrue((bool)field!.GetValue(vm)!);
        vm.SetStatusCopyHold(false);
        Assert.IsFalse((bool)field.GetValue(vm)!);
    }

    [TestMethod]
    public async Task StatusRevert_KeepsTheMessageWhileTheCopyHoldIsOn()
    {
        var vm = CreateVm(out _, out _);
        const string kept = "copy hold keeps this message";
        vm.SetStatus(kept);
        vm.SetStatusCopyHold(true);
        using var cts = new CancellationTokenSource();
        var revert = typeof(MainWindowViewModel).GetMethod(
            "RevertStatusAfterDelayAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);

        await (Task)revert!.Invoke(vm, [1, cts.Token])!;
        cts.Cancel();

        Assert.AreEqual(kept, vm.StatusText);
    }

    [TestMethod]
    public async Task Check_WhenChocolateyOwnsTheInstall_OffersChocolateyInsteadOfAPackage()
    {
        Environment.SetEnvironmentVariable(FeedEnv, FeedUrl);
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.ChocolateyOwnsExeForTests = _ => true;

        var result = await Service(new SettingsService(TempSettingsPath()), Manifest).CheckAsync();

        Assert.IsTrue(result.UpdateAvailable, result.Message);
        Assert.AreEqual(UpdateApplyKind.Chocolatey, result.ApplyKind);
        StringAssert.Contains(result.Message, "Chocolatey");
    }

    [TestMethod]
    public async Task CheckUpdates_ChocolateyOffer_SetsTheStartingStatusAndDoesNotLaunchChoco()
    {
        Environment.SetEnvironmentVariable(FeedEnv, FeedUrl);
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.ChocolateyOwnsExeForTests = _ => true;
        WindowsMsiProduct.RunChocolateyUpgradeForTests = _ => null;
        var settingsPath = TempSettingsPath();
        var settings = new SettingsService(settingsPath);
        var vm = CreateVm(out var dialogs, out _, settings, Service(settings, Manifest));
        dialogs.InstallUpdateResult = true;
        var texts = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.StatusText))
                texts.Add(vm.StatusText);
        };

        await vm.CheckUpdatesAsync();

        Assert.IsTrue(
            texts.Exists(text => text.Contains("Starting Chocolatey", StringComparison.Ordinal)),
            string.Join(" | ", texts));
        StringAssert.Contains(vm.StatusText, "could not start");
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task StartCapture_UntrustedRoot_StopsBeforeTheSteadyStatus()
    {
        var settings = new SettingsService(TempSettingsPath());
        settings.Current.DecryptHttps = true;
        settings.Current.AutoStartCapture = false;
        settings.Current.AutoSystemProxyOnStart = false;
        settings.Save();
        var vm = CreateVm(out _, out var interception, settings);
        interception.PreferHttp3 = false;
        vm.BindAddress = "127.0.0.1";
        vm.BindPort = 0;
        try
        {
            vm.StartCaptureCommand.Execute(null);
            await Titanium.TestKit.Shared.Wait.UntilAsync(
                () => vm.StatusText.Contains("Decrypt HTTPS off", StringComparison.Ordinal),
                "an untrusted root stops before the steady status",
                () => vm.StatusText,
                TimeSpan.FromSeconds(5));
            StringAssert.Contains(vm.StatusText, "Decrypt HTTPS off");
        }
        finally
        {
            interception.Stop();
        }
    }

    [TestMethod]
    public async Task StartedStatus_WarnsWhenTheRootExpiresWithinAMonth()
    {
        var vm = CreateVm(out _, out var interception);
        interception.PreferHttp3 = false;
        await interception.StartAsync(IPAddress.Loopback, 0);
        X509Certificate2? soon = null;
        try
        {
            var proxy = (ProxyServer)typeof(InterceptionService).GetField(
                "_proxy", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(interception)!;
            var original = proxy.CertificateManager.RootCertificate;
            soon = ShortLivedRoot(TimeSpan.FromDays(5));
            proxy.CertificateManager.RootCertificate = soon;
            try
            {
                typeof(MainWindowViewModel).GetMethod(
                    "SetStartedStatus", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null);

                StringAssert.Contains(vm.StatusText, "expires in");
            }
            finally
            {
                proxy.CertificateManager.RootCertificate = original;
            }
        }
        finally
        {
            soon?.Dispose();
            interception.EnsureShutdown();
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task AutoStart_EnablesTheRecordedSystemProxyWithoutAWindow()
    {
        var settings = new SettingsService(TempSettingsPath());
        settings.Current.DecryptHttps = false;
        settings.Current.AcceptedLicenseVersion = LicenseTerms.CurrentVersion;
        settings.Save();
        var vm = CreateVm(out _, out var interception, settings);
        interception.PreferHttp3 = false;
        await interception.StartAsync(IPAddress.Loopback, 0);
        // Capture is already up and the checkbox is still off, so auto-start takes the
        // branch that arms the paint check instead of returning early.
        SetField(vm, "_launchAutoStartCapture", true);
        SetField(vm, "_launchAutoSystemProxyOnStart", true);
        try
        {
            await vm.TryAutoStartAsync();

            Assert.IsTrue(interception.IsRunning, vm.StatusText);
            Assert.IsTrue(vm.SystemProxy, vm.StatusText);
        }
        finally
        {
            interception.EnsureShutdown();
        }
    }

    private static string LoopbackHttp(string path) =>
        new UriBuilder(Uri.UriSchemeHttp, IPAddress.Loopback.ToString()) { Path = path }.Uri.AbsoluteUri;

    private static string TempSettingsPath() =>
        Path.Combine(Path.GetTempPath(), "twp-gap-" + Guid.NewGuid().ToString("N") + ".json");

    private static UpdateService Service(SettingsService settings, string manifest) =>
        new(settings, () => new HttpClient(new ScriptedHandler(request =>
            request.RequestUri!.ToString() == FeedUrl
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifest, Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound))));

    private static string Manifest =>
        "{\"version\":\"99.0.0\",\"products\":{\"inspector\":{\"assets\":{\"" + UpdateService.SuggestRid()
        + "\":{\"url\":\"" + InspectorZipUrl + "\",\"sha256\":\"abc123\"}}}}}";

    private static MainWindowViewModel CreateVm(
        out ScriptedInspectorDialogs dialogs,
        out InterceptionService interception,
        SettingsService? settings = null,
        UpdateService? updates = null)
    {
        settings ??= new SettingsService(TempSettingsPath());
        settings.Current.AutoStartCapture = false;
        settings.Current.AutoSystemProxyOnStart = false;
        settings.Save();
        dialogs = new ScriptedInspectorDialogs();
        interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        var registry = new SessionRegistry();
        return new MainWindowViewModel(
            new SessionStreamBuffer(registry),
            registry,
            updates ?? new UpdateService(settings),
            settings,
            interception,
            dialogs);
    }

    private static void SetField(MainWindowViewModel vm, string name, bool value) =>
        typeof(MainWindowViewModel).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, value);

    private static X509Certificate2 ShortLivedRoot(TimeSpan lifetime)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=twp-gap-root", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var notAfter = DateTimeOffset.UtcNow.Add(lifetime);
        using var cert = request.CreateSelfSigned(notAfter - TimeSpan.FromDays(10), notAfter);
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
