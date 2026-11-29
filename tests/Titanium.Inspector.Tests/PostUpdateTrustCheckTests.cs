using System.Net;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Regression coverage for the first launch after an in-app update: the pending Root-store
/// reverify used to run before the proxy loaded its root PFX. With no root to compare, the read
/// answered "not trusted", so Decrypt was forced off with an error toast — and the first Decrypt
/// click after the update re-asked the same question and toasted the same failure.
/// </summary>
[TestClass]
public class PostUpdateTrustCheckTests
{
    [TestMethod]
    public async Task PostUpdateReverify_WithoutCapture_KeepsPendingFlagAndStaysQuiet()
    {
        var dir = NewTempDir();
        try
        {
            var settings = new SettingsService(Path.Combine(dir, "settings.json"));
            settings.Current.AutoStartCapture = false;
            settings.Current.AutoSystemProxyOnStart = false;
            settings.Current.DecryptHttps = false;
            settings.Current.PendingPostUpdateTrustCheck = true;
            settings.Save();

            var recorder = new RecordingSystemProxyController();
            using var interception = new InterceptionService(recorder) { UseInMemoryTrustState = true };
            OverrideRootPfx(interception, Path.Combine(dir, "rootCert.pfx"));
            var registry = new SessionRegistry();
            var vm = new MainWindowViewModel(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                interception)
            {
                BindPort = 0,
                BindAddress = "127.0.0.1",
            };

            await vm.TryAutoStartAsync();

            Assert.IsFalse(interception.IsRunning, "capture must stay off for this scenario");
            Assert.IsTrue(
                new SettingsService(Path.Combine(dir, "settings.json")).Current.PendingPostUpdateTrustCheck,
                "the reverify request must survive until a root is loaded to measure");
            Assert.IsFalse(
                vm.StatusText.Contains("not trusted", StringComparison.OrdinalIgnoreCase),
                "startup must not claim the CA is untrusted when nothing was measured: " + vm.StatusText);

            vm.EnsureShutdown();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [TestMethod]
    public async Task PostUpdateReverify_AfterStart_ConsumesFlagAndKeepsDecryptOn()
    {
        var dir = NewTempDir();
        try
        {
            var settings = new SettingsService(Path.Combine(dir, "settings.json"));
            settings.Current.AutoStartCapture = true;
            settings.Current.AutoSystemProxyOnStart = false;
            settings.Current.DecryptHttps = true;
            settings.Current.PendingPostUpdateTrustCheck = true;
            settings.Save();

            var recorder = new RecordingSystemProxyController();
            using var interception = new InterceptionService(recorder) { UseInMemoryTrustState = true };
            OverrideRootPfx(interception, Path.Combine(dir, "rootCert.pfx"));

            // A CA this user already trusted before the update.
            await interception.StartAsync(IPAddress.Loopback, 0);
            Assert.IsTrue(interception.InstallRootCertificate(machineStore: false));
            // Stop clears the cached verdict; the next StartAsync re-reads the trusted root,
            // which is exactly the post-update relaunch order this test depends on.
            interception.Stop();

            var registry = new SessionRegistry();
            var vm = new MainWindowViewModel(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                interception)
            {
                BindPort = 0,
                BindAddress = "127.0.0.1",
            };

            await vm.TryAutoStartAsync();
            await WaitUntil(
                () => !new SettingsService(Path.Combine(dir, "settings.json")).Current.PendingPostUpdateTrustCheck,
                10000);

            Assert.IsTrue(interception.IsRunning, vm.StatusText);
            Assert.IsTrue(vm.DecryptHttps, "an already-trusted CA must not turn Decrypt off: " + vm.StatusText);
            Assert.IsFalse(
                vm.StatusText.Contains("not trusted", StringComparison.OrdinalIgnoreCase),
                "no error toast after an update that left trust intact: " + vm.StatusText);

            vm.EnsureShutdown();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [TestMethod]
    public void RefreshTrustState_WithNoLoadedRoot_KeepsKnownVerdict()
    {
        using var interception = new InterceptionService(new RecordingSystemProxyController());
        ForceIsRootTrusted(interception, true);

        // No proxy instance, so no root PFX is loaded: the Root store cannot be matched against
        // anything. Answering "untrusted" here is what disabled Decrypt right after an update.
        Assert.IsTrue(
            interception.RefreshTrustState(),
            "an unmeasurable trust state must not be downgraded to untrusted");
        Assert.IsTrue(interception.IsRootTrusted);
    }

    private static void ForceIsRootTrusted(InterceptionService interception, bool trusted)
    {
        var field = typeof(InterceptionService).GetField(
            "<IsRootTrusted>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "IsRootTrusted backing field moved");
        field!.SetValue(interception, trusted);
    }

    private static void OverrideRootPfx(InterceptionService interception, string path)
    {
        var field = typeof(InterceptionService).GetField(
            "_rootPfxPath",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        field!.SetValue(interception, path);
    }

    private static async Task WaitUntil(Func<bool> done, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!done())
        {
            if (Environment.TickCount64 >= deadline)
            {
                Assert.Fail("Timed out waiting for the post-update trust re-check.");
            }

            await Task.Delay(25);
        }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-post-update-trust-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // temp cleanup
        }
    }
}
