#pragma warning disable TWP001 // Experimental HTTP/3 API — these tests assert the explicit-listener opt-in.

using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Inspector.Views;
using Titanium.Web.Proxy.Models;

namespace Titanium.Inspector.Tests;

[TestClass]
public class ExplicitHttp3SettingsTests
{
    [TestMethod]
    public void Defaults_KeepExplicitHttp3Off_AndOriginHttp3On()
    {
        var settings = new InspectorSettings();
        Assert.IsFalse(settings.EnableExplicitHttp3);
        Assert.IsFalse(settings.AdvertiseExplicitHttp3AltSvc);
        Assert.IsTrue(settings.EnableHttp3);

        using var interception = new InterceptionService(new RecordingSystemProxyController());
        Assert.IsFalse(interception.EnableExplicitHttp3);
        Assert.IsFalse(interception.AdvertiseExplicitHttp3AltSvc);
        Assert.IsTrue(interception.PreferHttp3);
    }

    [TestMethod]
    public void Settings_RoundTrip_AndMissingFieldsStayOff()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-explicit-h3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, """{"bindAddress":"127.0.0.1","bindPort":8866}""");
            var missing = new SettingsService(path);
            Assert.IsFalse(missing.Current.EnableExplicitHttp3);
            Assert.IsFalse(missing.Current.AdvertiseExplicitHttp3AltSvc);
            Assert.IsTrue(missing.Current.EnableHttp3);

            missing.Current.EnableHttp3 = false;
            missing.Current.EnableExplicitHttp3 = true;
            missing.Current.AdvertiseExplicitHttp3AltSvc = true;
            missing.Save();

            var loaded = new SettingsService(path).Current;
            Assert.IsFalse(loaded.EnableHttp3);
            Assert.IsTrue(loaded.EnableExplicitHttp3);
            Assert.IsTrue(loaded.AdvertiseExplicitHttp3AltSvc);

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.IsTrue(doc.RootElement.GetProperty("enableExplicitHttp3").GetBoolean());
            Assert.IsTrue(doc.RootElement.GetProperty("advertiseExplicitHttp3AltSvc").GetBoolean());
            Assert.IsFalse(doc.RootElement.GetProperty("enableHttp3").GetBoolean());
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Temp cleanup is best-effort.
            }
        }
    }

    [TestMethod]
    public void ApplyTo_CopiesExplicitFlags_WithoutChangingOriginPreference()
    {
        var settings = new InspectorSettings
        {
            EnableHttp3 = false,
            EnableExplicitHttp3 = true,
            AdvertiseExplicitHttp3AltSvc = true,
        };
        using var interception = new InterceptionService(new RecordingSystemProxyController());
        InspectorNetworkSettings.ApplyTo(interception, settings);
        Assert.IsFalse(interception.PreferHttp3);
        Assert.IsFalse(interception.Http3Enabled);
        Assert.IsTrue(interception.EnableExplicitHttp3);
        Assert.IsTrue(interception.AdvertiseExplicitHttp3AltSvc);
    }

    [TestMethod]
    public void ViewModel_Load_AppliesExplicitFlags()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-explicit-h3-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new SettingsService(Path.Combine(dir, "settings.json"));
            settings.Current.AutoStartCapture = false;
            settings.Current.EnableHttp3 = true;
            settings.Current.EnableExplicitHttp3 = true;
            settings.Current.AdvertiseExplicitHttp3AltSvc = false;
            settings.Save();

            using var interception = new InterceptionService(new RecordingSystemProxyController())
            {
                UseInMemoryTrustState = true,
            };
            var registry = new SessionRegistry();
            _ = new MainWindowViewModel(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                interception,
                new ScriptedInspectorDialogs(),
                new ScriptedInspectorPathPicker());

            Assert.IsTrue(interception.PreferHttp3);
            Assert.IsTrue(interception.EnableExplicitHttp3);
            Assert.IsFalse(interception.AdvertiseExplicitHttp3AltSvc);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Temp cleanup is best-effort.
            }
        }
    }

    [TestMethod]
    public async Task Start_Default_LeavesExplicitListenerOff()
    {
        using var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        await interception.StartAsync(IPAddress.Loopback, 0);
        try
        {
            var (proxy, endpoint) = ListenerOf(interception);
            Assert.IsFalse(endpoint.EnableHttp3);
            Assert.IsNull(endpoint.AltSvc);
            Assert.AreEqual(InterceptionService.IsHttp3Supported, proxy.EnableHttp3);
            Assert.IsTrue(interception.PreferHttp3);
        }
        finally
        {
            interception.Stop();
        }
    }

    [TestMethod]
    public void OptIn_EnablesSamePortHttp3_WithoutAltSvc_AndKeepsOriginOff()
    {
        using var held = HoldProxy(new InterceptionService(new RecordingSystemProxyController())
        {
            PreferHttp3 = false,
            EnableExplicitHttp3 = true,
            AdvertiseExplicitHttp3AltSvc = false,
        });
        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true);
        ApplyExplicit(held.Interception, endpoint);

        var supported = InterceptionService.IsHttp3Supported;
        Assert.IsFalse(held.Interception.Http3Enabled);
        Assert.AreEqual(supported, endpoint.EnableHttp3);
        Assert.AreEqual(supported, held.Proxy.EnableHttp3);
        Assert.IsNull(endpoint.AltSvc);

        held.Interception.ApplyHttpProtocols();
        Assert.IsFalse(held.Interception.Http3Enabled);
        Assert.AreEqual(supported, held.Proxy.EnableHttp3);
    }

    [TestMethod]
    public void OptInAltSvc_AdvertisesSamePort_AndIsIgnoredWhenExplicitIsOff()
    {
        using var on = HoldProxy(new InterceptionService(new RecordingSystemProxyController())
        {
            PreferHttp3 = false,
            EnableExplicitHttp3 = true,
            AdvertiseExplicitHttp3AltSvc = true,
        });
        var advertised = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true);
        ApplyExplicit(on.Interception, advertised);
        if (InterceptionService.IsHttp3Supported)
        {
            Assert.IsTrue(advertised.EnableHttp3);
            Assert.IsNotNull(advertised.AltSvc);
            Assert.IsTrue(advertised.AltSvc!.Enabled);
            Assert.IsNull(advertised.AltSvc.Port);
            Assert.IsTrue(on.Proxy.EnableHttp3);
        }
        else
        {
            Assert.IsFalse(advertised.EnableHttp3);
            Assert.IsNull(advertised.AltSvc);
            Assert.IsFalse(on.Proxy.EnableHttp3);
        }

        using var silent = HoldProxy(new InterceptionService(new RecordingSystemProxyController())
        {
            PreferHttp3 = true,
            EnableExplicitHttp3 = false,
            AdvertiseExplicitHttp3AltSvc = true,
        });
        var quiet = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true);
        ApplyExplicit(silent.Interception, quiet);
        Assert.IsFalse(quiet.EnableHttp3);
        Assert.IsNull(quiet.AltSvc);
    }

    [TestMethod]
    public void CustomReport_ListsOptIn_AndRestoreClearsIt()
    {
        var settings = new InspectorSettings
        {
            EnableHttp3 = true,
            EnableExplicitHttp3 = true,
            AdvertiseExplicitHttp3AltSvc = true,
        };
        var keys = CustomSettingsReport.ListDeviations(settings).Select(item => item.TextKey).ToArray();
        CollectionAssert.Contains(keys, CustomSettingsReport.ExplicitHttp3On);
        CollectionAssert.Contains(keys, CustomSettingsReport.ExplicitHttp3AltSvc);

        settings.AdvertiseExplicitHttp3AltSvc = false;
        keys = CustomSettingsReport.ListDeviations(settings).Select(item => item.TextKey).ToArray();
        CollectionAssert.Contains(keys, CustomSettingsReport.ExplicitHttp3On);
        CollectionAssert.DoesNotContain(keys, CustomSettingsReport.ExplicitHttp3AltSvc);

        settings.EnableExplicitHttp3 = false;
        settings.AdvertiseExplicitHttp3AltSvc = true;
        Assert.IsFalse(CustomSettingsReport.ListDeviations(settings).Any(item =>
            item.TextKey is CustomSettingsReport.ExplicitHttp3On or CustomSettingsReport.ExplicitHttp3AltSvc));

        settings.EnableExplicitHttp3 = true;
        settings.AdvertiseExplicitHttp3AltSvc = true;
        CustomSettingsReport.RestoreDefaults(settings);
        Assert.IsTrue(settings.EnableHttp3);
        Assert.IsFalse(settings.EnableExplicitHttp3);
        Assert.IsFalse(settings.AdvertiseExplicitHttp3AltSvc);
        Assert.AreEqual(0, CustomSettingsReport.ListDeviations(settings).Count);

        InspectorNetworkSettings.ResetToDefaults(settings);
        Assert.IsFalse(settings.EnableExplicitHttp3);
        Assert.IsFalse(settings.AdvertiseExplicitHttp3AltSvc);
        Assert.IsTrue(settings.EnableHttp3);
    }

    [TestMethod]
    public async Task NetworkSettings_ExplicitHttp3Toggle_ClearsAltSvcWhenAcceptIsOff_AndSavesBoth()
    {
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        var dir = Path.Combine(Path.GetTempPath(), "ti-explicit-h3-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(Path.Combine(dir, "settings.json"));
        try
        {
            await session.Dispatch(() =>
            {
                var window = new NetworkSettingsWindow(settings, "127.0.0.1", 8866, captureRunning: false);
                window.Show();

                window.ExplicitHttp3Check.IsChecked = true;
                Assert.IsTrue(window.ExplicitHttp3AltSvcCheck.IsEnabled);
                window.ExplicitHttp3AltSvcCheck.IsChecked = true;
                window.ExplicitHttp3Check.IsChecked = false;
                Assert.IsFalse(window.ExplicitHttp3AltSvcCheck.IsChecked == true,
                    "Turning accept off must clear the Alt-Svc advertisement.");
                window.ExplicitHttp3Check.IsChecked = true;
                window.ExplicitHttp3AltSvcCheck.IsChecked = true;
                window.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
                // Temp cleanup is best-effort.
            }
        }

        Assert.IsTrue(settings.Current.EnableExplicitHttp3);
        Assert.IsTrue(settings.Current.AdvertiseExplicitHttp3AltSvc);
    }

    private static (Titanium.Web.Proxy.ProxyServer Proxy, ExplicitProxyEndPoint Endpoint) ListenerOf(
        InterceptionService interception)
    {
        var proxy = (Titanium.Web.Proxy.ProxyServer)typeof(InterceptionService)
            .GetField("_proxy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(interception)!;
        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        return (proxy, endpoint);
    }

    /// <summary>
    /// Applies the same listener method <see cref="InterceptionService"/> uses at capture start,
    /// without binding UDP. The test host refuses a wildcard QUIC listen.
    /// </summary>
    private static void ApplyExplicit(InterceptionService interception, ExplicitProxyEndPoint endpoint)
    {
        var method = typeof(InterceptionService).GetMethod(
            "ApplyExplicitHttp3Endpoint",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(interception, [endpoint]);
    }

    private static HeldProxy HoldProxy(InterceptionService interception)
    {
        var proxy = new Titanium.Web.Proxy.ProxyServer(
            userTrustRootCertificate: false,
            machineTrustRootCertificate: false);
        typeof(InterceptionService)
            .GetField("_proxy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(interception, proxy);
        return new HeldProxy(interception, proxy);
    }

    private sealed class HeldProxy : IDisposable
    {
        public HeldProxy(InterceptionService interception, Titanium.Web.Proxy.ProxyServer proxy)
        {
            Interception = interception;
            Proxy = proxy;
        }

        public InterceptionService Interception { get; }

        public Titanium.Web.Proxy.ProxyServer Proxy { get; }

        public void Dispose()
        {
            typeof(InterceptionService)
                .GetField("_proxy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(Interception, null);
            Proxy.Dispose();
            Interception.Dispose();
        }
    }
}
