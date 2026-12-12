using Avalonia.Controls;
using Avalonia.Interactivity;
using Titanium.Inspector.Localization;
using Titanium.Inspector.Services;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Inspector.Views;

public partial class NetworkSettingsWindow : Window
{
    private readonly SettingsService _settings;
    private readonly string _bindAddress;
    private readonly int _bindPort;
    private bool _saved;

    public NetworkSettingsWindow() : this(SettingsService.Load(), "127.0.0.1", 8866, captureRunning: false)
    {
    }

    public NetworkSettingsWindow(SettingsService settings, string bindAddress, int bindPort, bool captureRunning)
    {
        _settings = settings;
        _bindAddress = bindAddress;
        _bindPort = bindPort;
        InitializeComponent();
        LanguageService.AttachWindow(this);
        DialogWorkArea.Attach(this);
        LoadFromSettings();
        RestartCheck.IsVisible = captureRunning;
        NoneRadio.IsCheckedChanged += (_, _) => UpdateFieldsEnabled();
        ProxyRadio.IsCheckedChanged += (_, _) => UpdateFieldsEnabled();
        Http2Check.IsCheckedChanged += (_, _) => UpdateSummary();
        Http3Check.IsCheckedChanged += (_, _) => UpdateSummary();
        ExplicitHttp3Check.IsCheckedChanged += (_, _) => UpdateExplicitHttp3Fields();
        TlsCombo.SelectionChanged += (_, _) => UpdateTlsWarning();
        SaveButton.Click += OnSave;
        CancelButton.Click += (_, _) => Close();
        ResetButton.Click += (_, _) =>
        {
            NoneRadio.IsChecked = true;
            HostBox.Text = string.Empty;
            PortBox.Text = InspectorNetworkSettings.DefaultUpstreamPort.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            Http2Check.IsChecked = true;
            Http3Check.IsChecked = true;
            ExplicitHttp3Check.IsChecked = false;
            ExplicitHttp3AltSvcCheck.IsChecked = false;
            SelectTls(InspectorNetworkSettings.TlsDefault);
            ReuseCheck.IsChecked = true;
            LoadStackChoice(managed: false);
            WinAuthBox.Text = string.Empty;
            StatusText.Text = string.Empty;
            UpdateFieldsEnabled();
            UpdateExplicitHttp3Fields();
            UpdateSummary();
            UpdateTlsWarning();
        };
        WinAuthSection.IsVisible = OperatingSystem.IsWindows();
        var quic = InterceptionService.IsHttp3Supported;
        Http3Check.IsEnabled = quic;
        var mismatch = MacHttp3NativeArch.DetectMismatch();
        if (mismatch != MacHttp3NativeMismatchKind.None)
        {
            Http3UnavailableText.Text = LanguageService.Get(
                mismatch == MacHttp3NativeMismatchKind.WrongArchitectureUnderRosetta
                    ? "network.http3WrongArchAppleSilicon"
                    : "network.http3WrongArch");
            Http3UnavailableText.IsVisible = true;
        }
        else
        {
            Http3UnavailableText.IsVisible = !quic;
        }

        UpdateFieldsEnabled();
        UpdateExplicitHttp3Fields();
        UpdateSummary();
        UpdateTlsWarning();
    }

    public bool Saved => _saved;

    public bool RestartCapture => RestartCheck.IsChecked == true;

    public static async Task<NetworkSettingsWindow> ShowAsync(
        Window owner,
        SettingsService settings,
        string bindAddress,
        int bindPort,
        bool captureRunning)
    {
        var window = new NetworkSettingsWindow(settings, bindAddress, bindPort, captureRunning);
        await window.ShowDialog(owner);
        return window;
    }

    private void LoadFromSettings()
    {
        var s = _settings.Current;
        var enabled = s.UpstreamProxyEnabled;
        NoneRadio.IsChecked = !enabled;
        ProxyRadio.IsChecked = enabled;
        HostBox.Text = s.UpstreamProxyHost;
        PortBox.Text = s.UpstreamProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Http2Check.IsChecked = s.EnableHttp2;
        Http3Check.IsChecked = s.EnableHttp3;
        ExplicitHttp3Check.IsChecked = s.EnableExplicitHttp3;
        ExplicitHttp3AltSvcCheck.IsChecked = s.AdvertiseExplicitHttp3AltSvc;
        SelectTls(s.OutboundTlsPreset);
        ReuseCheck.IsChecked = s.ReuseServerConnections;
        WinAuthBox.Text = s.WinAuthHosts;
        LoadStackChoice(s.UseManagedStack);
    }

    private static bool StackChoiceForced() =>
        InterceptionService.FipsEnabled()
        || InterceptionService.ManagedStackKilledByEnvironment();

    private void LoadStackChoice(bool managed)
    {
        bool forced = StackChoiceForced();
        ManagedStackRadio.IsEnabled = !forced;
        if (forced || !managed)
        {
            PlatformStackRadio.IsChecked = true;
        }
        else
        {
            ManagedStackRadio.IsChecked = true;
        }

        if (!forced)
        {
            StackForcedText.IsVisible = false;
            return;
        }

        string reason = InterceptionService.FipsEnabled() ? "FIPS" : "TITANIUM_MANAGED_STACK=0";
        StackForcedText.Text = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            LanguageService.Get("network.stackForced"),
            reason);
        StackForcedText.IsVisible = true;
    }

    private void SelectTls(string? preset)
    {
        var wanted = string.IsNullOrWhiteSpace(preset) ? InspectorNetworkSettings.TlsDefault : preset;
        foreach (var item in TlsCombo.Items)
        {
            if (item is ComboBoxItem combo && string.Equals(combo.Tag as string, wanted, StringComparison.OrdinalIgnoreCase))
            {
                TlsCombo.SelectedItem = combo;
                return;
            }
        }

        TlsCombo.SelectedIndex = 0;
    }

    private string SelectedTlsPreset() =>
        (TlsCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? InspectorNetworkSettings.TlsDefault;

    private void UpdateExplicitHttp3Fields()
    {
        var quic = InterceptionService.IsHttp3Supported;
        ExplicitHttp3Check.IsEnabled = quic;
        var accept = quic && ExplicitHttp3Check.IsChecked == true;
        ExplicitHttp3AltSvcCheck.IsEnabled = accept;
        if (!accept)
        {
            ExplicitHttp3AltSvcCheck.IsChecked = false;
        }
    }

    private void UpdateSummary()
    {
        var http3 = Http3Check.IsChecked == true && Http3Check.IsEnabled;
        SummaryText.Text = LanguageService.Get(
            InspectorNetworkSettings.ProtocolSummaryKey(Http2Check.IsChecked == true, http3));
    }

    private void UpdateTlsWarning() =>
        TlsLegacyWarning.IsVisible = string.Equals(
            SelectedTlsPreset(), InspectorNetworkSettings.TlsLegacy, StringComparison.OrdinalIgnoreCase);

    private void UpdateFieldsEnabled()
    {
        var on = ProxyRadio.IsChecked == true;
        HostBox.IsEnabled = on;
        PortBox.IsEnabled = on;
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        var enabled = ProxyRadio.IsChecked == true;
        if (!int.TryParse(PortBox.Text?.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var port))
        {
            port = enabled ? 0 : InspectorNetworkSettings.DefaultUpstreamPort;
        }

        var error = InspectorNetworkSettings.Validate(enabled, HostBox.Text, port, _bindAddress, _bindPort);
        if (error is not null)
        {
            StatusText.Text = LanguageService.Get(error);
            return;
        }

        var winAuthError = WinAuthHostList.Validate(WinAuthBox.Text);
        if (winAuthError is not null)
        {
            StatusText.Text = LanguageService.Get(winAuthError);
            return;
        }

        var s = _settings.Current;
        s.UpstreamProxyEnabled = enabled;
        s.UpstreamProxyHost = HostBox.Text?.Trim() ?? string.Empty;
        if (enabled)
        {
            s.UpstreamProxyPort = port;
        }
        else if (port is >= 1 and <= 65535)
        {
            s.UpstreamProxyPort = port;
        }
        else
        {
            s.UpstreamProxyPort = InspectorNetworkSettings.DefaultUpstreamPort;
        }
        s.EnableHttp2 = Http2Check.IsChecked == true;
        s.EnableHttp3 = Http3Check.IsEnabled && Http3Check.IsChecked == true;
        s.EnableExplicitHttp3 = ExplicitHttp3Check.IsEnabled && ExplicitHttp3Check.IsChecked == true;
        s.AdvertiseExplicitHttp3AltSvc = s.EnableExplicitHttp3
            && ExplicitHttp3AltSvcCheck.IsChecked == true;
        s.OutboundTlsPreset = SelectedTlsPreset();
        s.ReuseServerConnections = ReuseCheck.IsChecked == true;
        s.UseManagedStack = !StackChoiceForced() && ManagedStackRadio.IsChecked == true;
        s.WinAuthHosts = WinAuthBox.Text?.Replace("\r\n", "\n", StringComparison.Ordinal) ?? string.Empty;
        _settings.Save();
        _saved = true;
        Close();
    }
}
