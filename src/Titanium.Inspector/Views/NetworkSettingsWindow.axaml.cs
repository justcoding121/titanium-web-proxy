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
    private readonly bool _captureRunning;
    private bool _saved;
    private bool _userToggledRestart;
    private bool _syncingRestartCheck;

    public NetworkSettingsWindow() : this(SettingsService.Load(), "127.0.0.1", 8866, captureRunning: false)
    {
    }

    public NetworkSettingsWindow(SettingsService settings, string bindAddress, int bindPort, bool captureRunning)
    {
        _settings = settings;
        _bindAddress = bindAddress;
        _bindPort = bindPort;
        _captureRunning = captureRunning;
        InitializeComponent();
        LanguageService.AttachWindow(this);
        DialogWorkArea.Attach(this);
        LoadFromSettings();
        RestartCheck.IsVisible = captureRunning;
        NoneRadio.IsCheckedChanged += (_, _) =>
        {
            UpdateFieldsEnabled();
            UpdateRestartSuggestion();
        };
        ProxyRadio.IsCheckedChanged += (_, _) =>
        {
            UpdateFieldsEnabled();
            UpdateRestartSuggestion();
        };
        Http2Check.IsCheckedChanged += (_, _) => UpdateSummary();
        Http3Check.IsCheckedChanged += (_, _) => UpdateSummary();
        TlsCombo.SelectionChanged += (_, _) => UpdateTlsWarning();
        ExplicitHttp3Check.IsCheckedChanged += (_, _) => UpdateRestartSuggestion();
        ManagedStackRadio.IsCheckedChanged += (_, _) => UpdateRestartSuggestion();
        PlatformStackRadio.IsCheckedChanged += (_, _) => UpdateRestartSuggestion();
        HostBox.PropertyChanged += OnUpstreamDraftChanged;
        PortBox.PropertyChanged += OnUpstreamDraftChanged;
        RestartCheck.IsCheckedChanged += (_, _) =>
        {
            if (!_syncingRestartCheck)
            {
                _userToggledRestart = true;
            }
        };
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
            SelectTls(InspectorNetworkSettings.TlsDefault);
            ReuseCheck.IsChecked = true;
            LoadStackChoice(managed: false);
            WinAuthBox.Text = string.Empty;
            StatusText.Text = string.Empty;
            UpdateFieldsEnabled();
            UpdateSummary();
            UpdateTlsWarning();
            _userToggledRestart = false;
            UpdateRestartSuggestion();
        };
        WinAuthSection.IsVisible = OperatingSystem.IsWindows();
        var quic = InterceptionService.IsHttp3Supported;
        Http3Check.IsEnabled = quic;
        ExplicitHttp3Check.IsEnabled = quic;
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

    private void OnUpstreamDraftChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty)
        {
            UpdateRestartSuggestion();
        }
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        var enabled = ProxyRadio.IsChecked == true;
        var port = ReadUpstreamPort(enabled);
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
        s.UpstreamProxyPort = port;
        s.EnableHttp2 = Http2Check.IsChecked == true;
        s.EnableHttp3 = Http3Check.IsEnabled && Http3Check.IsChecked == true;
        s.EnableExplicitHttp3 = ReadExplicitHttp3();
        s.OutboundTlsPreset = SelectedTlsPreset();
        s.ReuseServerConnections = ReuseCheck.IsChecked == true;
        s.UseManagedStack = ReadManagedStack();
        s.WinAuthHosts = WinAuthBox.Text?.Replace("\r\n", "\n", StringComparison.Ordinal) ?? string.Empty;
        _settings.Save();
        _saved = true;
        Close();
    }

    /// <summary>
    /// Checks restart when TLS stack, direct HTTP/3, or upstream proxy differs from the loaded
    /// settings. A manual check or uncheck sticks until Reset.
    /// </summary>
    private void UpdateRestartSuggestion()
    {
        if (!_captureRunning || _userToggledRestart)
        {
            return;
        }

        _syncingRestartCheck = true;
        RestartCheck.IsChecked = RestartSettingsChanged();
        _syncingRestartCheck = false;
    }

    private bool RestartSettingsChanged()
    {
        var saved = _settings.Current;
        var enabled = ProxyRadio.IsChecked == true;
        if (enabled != saved.UpstreamProxyEnabled)
        {
            return true;
        }

        var host = HostBox.Text?.Trim() ?? string.Empty;
        if (!string.Equals(host, saved.UpstreamProxyHost.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        if (ReadUpstreamPort(enabled) != saved.UpstreamProxyPort)
        {
            return true;
        }

        if (ReadManagedStack() != saved.UseManagedStack)
        {
            return true;
        }

        return ReadExplicitHttp3() != saved.EnableExplicitHttp3;
    }

    private int ReadUpstreamPort(bool enabled)
    {
        if (!int.TryParse(
                PortBox.Text?.Trim(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var port))
        {
            port = enabled ? 0 : InspectorNetworkSettings.DefaultUpstreamPort;
        }

        if (enabled)
        {
            return port;
        }

        return port is >= 1 and <= 65535 ? port : InspectorNetworkSettings.DefaultUpstreamPort;
    }

    private bool ReadManagedStack() =>
        !StackChoiceForced() && ManagedStackRadio.IsChecked == true;

    private bool ReadExplicitHttp3() =>
        ExplicitHttp3Check.IsEnabled && ExplicitHttp3Check.IsChecked == true;
}
