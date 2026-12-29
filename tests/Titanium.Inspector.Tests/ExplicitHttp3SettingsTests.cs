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
        Assert.IsTrue(settings.EnableHttp3);

        using var interception = new InterceptionService(new RecordingSystemProxyController());
        Assert.IsFalse(interception.EnableExplicitHttp3);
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
            Assert.IsTrue(missing.Current.EnableHttp3);

            missing.Current.EnableHttp3 = false;
            missing.Current.EnableExplicitHttp3 = true;
            missing.Save();

            var loaded = new SettingsService(path).Current;
            Assert.IsFalse(loaded.EnableHttp3);
            Assert.IsTrue(loaded.EnableExplicitHttp3);

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.IsTrue(doc.RootElement.GetProperty("enableExplicitHttp3").GetBoolean());
            Assert.IsFalse(doc.RootElement.GetProperty("enableHttp3").GetBoolean());
            Assert.IsFalse(doc.RootElement.TryGetProperty("advertiseExplicitHttp3AltSvc", out _));
            Assert.IsFalse(doc.RootElement.TryGetProperty("AdvertiseExplicitHttp3AltSvc", out _));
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
    public void LegacyJson_AdvertiseExplicitHttp3AltSvc_LoadsWithoutError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-explicit-h3-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, """{"enableExplicitHttp3":true,"AdvertiseExplicitHttp3AltSvc":true}""");
            var pascal = new SettingsService(path).Current;
            Assert.IsTrue(pascal.EnableExplicitHttp3, "A legacy Alt-Svc property must not fail the load.");
            Assert.IsTrue(pascal.EnableHttp3);

            File.WriteAllText(path, """{"enableExplicitHttp3":false,"advertiseExplicitHttp3AltSvc":true}""");
            var camel = new SettingsService(path).Current;
            Assert.IsFalse(camel.EnableExplicitHttp3);
            Assert.IsTrue(camel.EnableHttp3);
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
    public void ApplyTo_CopiesExplicitFlag_WithoutChangingOriginPreference()
    {
        var settings = new InspectorSettings
        {
            EnableHttp3 = false,
            EnableExplicitHttp3 = true,
        };
        using var interception = new InterceptionService(new RecordingSystemProxyController());
        InspectorNetworkSettings.ApplyTo(interception, settings);
        Assert.IsFalse(interception.PreferHttp3);
        Assert.IsFalse(interception.Http3Enabled);
        Assert.IsTrue(interception.EnableExplicitHttp3);
    }

    [TestMethod]
    public void ViewModel_Load_AppliesExplicitFlag()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-explicit-h3-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new SettingsService(Path.Combine(dir, "settings.json"));
            settings.Current.AutoStartCapture = false;
            settings.Current.EnableHttp3 = true;
            settings.Current.EnableExplicitHttp3 = true;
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
    public void OptIn_EnablesSamePortHttp3_AndAltSvc_WithoutChangingOrigin()
    {
        using var held = HoldProxy(new InterceptionService(new RecordingSystemProxyController())
        {
            PreferHttp3 = false,
            EnableExplicitHttp3 = true,
        });
        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true);
        ApplyExplicit(held.Interception, endpoint);

        var supported = InterceptionService.IsHttp3Supported;
        Assert.IsFalse(held.Interception.Http3Enabled);
        Assert.AreEqual(supported, endpoint.EnableHttp3);
        Assert.AreEqual(supported, held.Proxy.EnableHttp3);
        if (supported)
        {
            Assert.IsNotNull(endpoint.AltSvc);
            Assert.IsTrue(endpoint.AltSvc!.Enabled);
            Assert.IsNull(endpoint.AltSvc.Port);
        }
        else
        {
            Assert.IsFalse(endpoint.EnableHttp3);
            Assert.IsNull(endpoint.AltSvc);
        }

        held.Interception.ApplyHttpProtocols();
        Assert.IsFalse(held.Interception.Http3Enabled);
        Assert.AreEqual(supported, held.Proxy.EnableHttp3);

        using var off = HoldProxy(new InterceptionService(new RecordingSystemProxyController())
        {
            PreferHttp3 = true,
            EnableExplicitHttp3 = false,
        });
        var quiet = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true);
        ApplyExplicit(off.Interception, quiet);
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
        };
        var keys = CustomSettingsReport.ListDeviations(settings).Select(item => item.TextKey).ToArray();
        CollectionAssert.Contains(keys, CustomSettingsReport.ExplicitHttp3On);
        CollectionAssert.DoesNotContain(keys, "custom.explicitHttp3AltSvc");

        settings.EnableExplicitHttp3 = false;
        Assert.IsFalse(CustomSettingsReport.ListDeviations(settings).Any(item =>
            item.TextKey == CustomSettingsReport.ExplicitHttp3On));

        settings.EnableExplicitHttp3 = true;
        CustomSettingsReport.RestoreDefaults(settings);
        Assert.IsTrue(settings.EnableHttp3);
        Assert.IsFalse(settings.EnableExplicitHttp3);
        Assert.AreEqual(0, CustomSettingsReport.ListDeviations(settings).Count);

        settings.EnableExplicitHttp3 = true;
        InspectorNetworkSettings.ResetToDefaults(settings);
        Assert.IsFalse(settings.EnableExplicitHttp3);
        Assert.IsTrue(settings.EnableHttp3);
        Assert.AreEqual(0, CustomSettingsReport.ListDeviations(settings).Count);
    }

    [TestMethod]
    public async Task NetworkSettings_LoadsResetsAndSavesExplicitHttp3()
    {
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        var dir = Path.Combine(Path.GetTempPath(), "ti-explicit-h3-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(Path.Combine(dir, "settings.json"));
        settings.Current.EnableExplicitHttp3 = true;
        settings.Save();
        try
        {
            await session.Dispatch(() =>
            {
                Assert.IsNull(typeof(NetworkSettingsWindow).GetField(
                    "ExplicitHttp3AltSvcCheck",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic));

                var window = new NetworkSettingsWindow(settings, "127.0.0.1", 8866, captureRunning: false);
                window.Show();
                Assert.AreEqual(true, window.ExplicitHttp3Check.IsChecked);
                Assert.AreEqual(InterceptionService.IsHttp3Supported, window.ExplicitHttp3Check.IsEnabled);

                window.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.AreNotEqual(true, window.ExplicitHttp3Check.IsChecked);
                window.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, CancellationToken.None);

            Assert.IsFalse(settings.Current.EnableExplicitHttp3);

            await session.Dispatch(() =>
            {
                var window = new NetworkSettingsWindow(settings, "127.0.0.1", 8866, captureRunning: false);
                window.Show();
                Assert.AreNotEqual(true, window.ExplicitHttp3Check.IsChecked);
                window.ExplicitHttp3Check.IsChecked = true;
                window.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, CancellationToken.None);

            Assert.AreEqual(InterceptionService.IsHttp3Supported, settings.Current.EnableExplicitHttp3);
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
    public async Task NetworkSettings_RestartCapture_FollowsStackExplicitAndUpstreamWhileCapturing()
    {
        await UseNetworkWindowAsync(captureRunning: true, settings =>
        {
            settings.UpstreamProxyEnabled = false;
            settings.UpstreamProxyHost = string.Empty;
            settings.UpstreamProxyPort = InspectorNetworkSettings.DefaultUpstreamPort;
            settings.UseManagedStack = true;
            settings.EnableExplicitHttp3 = false;
        }, window =>
        {
            Assert.IsFalse(window.RestartCapture);
            Assert.IsTrue(window.ManagedStackRadio.IsEnabled, "Stack choice must be editable in this test.");
            Assert.AreEqual(true, window.ManagedStackRadio.IsChecked);

            window.PortBox.Text = "0";
            Assert.IsFalse(window.RestartCapture);
            window.PortBox.Text = "zz";
            Assert.IsFalse(window.RestartCapture);
            window.PortBox.Text = "9090";
            Assert.IsTrue(window.RestartCapture);
            window.PortBox.Text = InspectorNetworkSettings.DefaultUpstreamPort.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.IsFalse(window.RestartCapture);

            window.HostBox.Text = "10.0.0.8";
            Assert.IsTrue(window.RestartCapture);
            window.HostBox.Text = string.Empty;
            Assert.IsFalse(window.RestartCapture);

            window.ProxyRadio.IsChecked = true;
            Assert.IsTrue(window.RestartCapture);
            window.NoneRadio.IsChecked = true;
            Assert.IsFalse(window.RestartCapture);

            EnsureExplicitHttp3Editable(window);
            window.ExplicitHttp3Check.IsChecked = true;
            Assert.IsTrue(window.RestartCapture);
            window.ExplicitHttp3Check.IsChecked = false;
            Assert.IsFalse(window.RestartCapture);

            window.PlatformStackRadio.IsChecked = true;
            Assert.IsTrue(window.RestartCapture);
            window.ManagedStackRadio.IsChecked = true;
            Assert.IsFalse(window.RestartCapture);
        });

        await UseNetworkWindowAsync(captureRunning: true, settings =>
        {
            settings.UpstreamProxyEnabled = true;
            settings.UpstreamProxyHost = "10.0.0.8";
            settings.UpstreamProxyPort = 8080;
            settings.UseManagedStack = true;
            settings.EnableExplicitHttp3 = false;
        }, window =>
        {
            window.HostBox.Text = "10.0.0.9";
            Assert.IsTrue(window.RestartCapture);
            window.HostBox.Text = "10.0.0.8";
            Assert.IsFalse(window.RestartCapture);

            window.PortBox.Text = "8888";
            Assert.IsTrue(window.RestartCapture);
            window.PortBox.Text = "nope";
            Assert.IsTrue(window.RestartCapture);
            window.PortBox.Text = "8080";
            Assert.IsFalse(window.RestartCapture);

            window.NoneRadio.IsChecked = true;
            Assert.IsTrue(window.RestartCapture);
        });

        await UseNetworkWindowAsync(captureRunning: false, _ => { }, window =>
        {
            window.PlatformStackRadio.IsChecked = true;
            window.ProxyRadio.IsChecked = true;
            window.HostBox.Text = "127.0.0.1";
            window.PortBox.Text = "8888";
            EnsureExplicitHttp3Editable(window);
            window.ExplicitHttp3Check.IsChecked = true;
            Assert.IsFalse(window.RestartCapture);
        });
    }

    [TestMethod]
    public async Task NetworkSettings_RestartCapture_StaysOffForLiveProtocolToggles()
    {
        await UseNetworkWindowAsync(captureRunning: true, settings =>
        {
            settings.EnableHttp2 = true;
            settings.EnableHttp3 = true;
            settings.UseManagedStack = true;
            settings.EnableExplicitHttp3 = false;
        }, window =>
        {
            Assert.IsFalse(window.RestartCapture);
            window.Http2Check.IsChecked = false;
            Assert.IsFalse(window.RestartCapture);
            window.Http3Check.IsChecked = false;
            Assert.IsFalse(window.RestartCapture);
            window.Http2Check.IsChecked = true;
            window.Http3Check.IsChecked = true;
            Assert.IsFalse(window.RestartCapture);
        });
    }

    [TestMethod]
    public async Task NetworkSettings_RestartCapture_ManualUncheckSticksUntilReset()
    {
        await UseNetworkWindowAsync(captureRunning: true, settings =>
        {
            settings.UseManagedStack = true;
            settings.EnableExplicitHttp3 = false;
            settings.UpstreamProxyEnabled = false;
        }, window =>
        {
            window.ProxyRadio.IsChecked = true;
            window.HostBox.Text = "127.0.0.1";
            window.PortBox.Text = "8888";
            Assert.IsTrue(window.RestartCapture);

            window.RestartCheck.IsChecked = false;
            Assert.IsFalse(window.RestartCapture);

            window.HostBox.Text = "10.0.0.2";
            window.PortBox.Text = "7777";
            window.PlatformStackRadio.IsChecked = true;
            EnsureExplicitHttp3Editable(window);
            window.ExplicitHttp3Check.IsChecked = true;
            Assert.IsFalse(window.RestartCapture);

            window.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(true, window.PlatformStackRadio.IsChecked);
            Assert.IsTrue(window.RestartCapture);
        });
    }

    private static void EnsureExplicitHttp3Editable(NetworkSettingsWindow window)
    {
        if (!window.ExplicitHttp3Check.IsEnabled)
        {
            window.ExplicitHttp3Check.IsEnabled = true;
        }
    }

    private static async Task UseNetworkWindowAsync(
        bool captureRunning,
        Action<InspectorSettings> arrange,
        Action<NetworkSettingsWindow> act)
    {
        string? previousStack = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        Func<bool> savedFips = InterceptionService.FipsEnabled;
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        var dir = Path.Combine(Path.GetTempPath(), "ti-net-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", null);
            InterceptionService.FipsEnabled = static () => false;
            var settings = new SettingsService(Path.Combine(dir, "settings.json"));
            arrange(settings.Current);
            await session.Dispatch(() =>
            {
                var window = new NetworkSettingsWindow(settings, "127.0.0.1", 8866, captureRunning);
                window.Show();
                try
                {
                    act(window);
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            InterceptionService.FipsEnabled = savedFips;
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", previousStack);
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
