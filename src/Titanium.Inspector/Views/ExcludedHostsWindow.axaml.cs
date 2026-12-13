using Titanium.Inspector.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Titanium.Inspector.Services;
using Titanium.Web.Proxy.Models;

namespace Titanium.Inspector.Views;

public partial class ExcludedHostsWindow : Window
{
    private readonly SettingsService _settings;
    private readonly Action? _onSaved;
    private readonly InterceptionService? _interception;
    private bool _saved;
    private bool _subscribed;

    public ExcludedHostsWindow() : this(SettingsService.Load(), readOnly: false, null, null)
    {
    }

    public ExcludedHostsWindow(
        SettingsService settings,
        bool readOnly,
        Action? onSaved,
        InterceptionService? interception = null)
    {
        _settings = settings;
        _onSaved = onSaved;
        _interception = interception;
        InitializeComponent();
        LanguageService.AttachWindow(this);
        DialogWorkArea.Attach(this);
        Title = readOnly ? "Excluded hosts (view)" : "Excluded hosts";
        _settings.EnsureExclusionsSeeded();
        LoadFromSettings();
        RefreshLearnedList();
        if (readOnly)
        {
            BypassHostsBox.IsReadOnly = true;
            SkipHostsBox.IsReadOnly = true;
            LearningEnabledCheck.IsEnabled = false;
            PromoteLearnedButton.IsEnabled = false;
            ForgetLearnedButton.IsEnabled = false;
            ClearLearnedButton.IsEnabled = false;
            ResetDefaultsButton.IsVisible = false;
            SaveButton.IsVisible = false;
            CancelButton.Content = "Close";
        }
        else
        {
            SaveButton.Click += OnSave;
            ResetDefaultsButton.Click += OnResetDefaults;
            LearningEnabledCheck.IsCheckedChanged += (_, _) => UpdateLearningPausedUi();
            PromoteLearnedButton.Click += OnPromoteLearned;
            ForgetLearnedButton.Click += OnForgetLearned;
            ClearLearnedButton.Click += OnClearLearned;
        }

        CancelButton.Click += (_, _) => Close();
        UpdateLearningPausedUi();
        SubscribeLearnedUpdates();
        SessionDisplayFormat.ClockChanged += OnClockChanged;
        Closed += (_, _) =>
        {
            UnsubscribeLearnedUpdates();
            SessionDisplayFormat.ClockChanged -= OnClockChanged;
        };
    }

    public bool Saved => _saved;

    public static async Task<bool> ShowAsync(
        Window owner,
        SettingsService settings,
        bool readOnly,
        Action? onSaved,
        InterceptionService? interception = null)
    {
        var w = new ExcludedHostsWindow(settings, readOnly, onSaved, interception);
        await w.ShowDialog(owner);
        return w.Saved;
    }

    private void LoadFromSettings()
    {
        var s = _settings.Current;
        BypassHostsBox.Text = HostListFormat.Join(s.SystemProxyBypassHosts);
        SkipHostsBox.Text = HostListFormat.Join(s.DecryptSkipHosts);
        LearningEnabledCheck.IsChecked = s.EnableDecryptFailureBypass;
    }

    private void UpdateLearningPausedUi()
    {
        var on = LearningEnabledCheck.IsChecked == true;
        LearningPausedBanner.IsVisible = !on;
        LearnedList.Opacity = on ? 1 : 0.55;
    }

    private void SubscribeLearnedUpdates()
    {
        if (_interception is null || _subscribed)
            return;
        _interception.DecryptFailureBypassLearned += OnDecryptFailureBypassLearned;
        _subscribed = true;
    }

    private void UnsubscribeLearnedUpdates()
    {
        if (_interception is null || !_subscribed)
            return;
        _interception.DecryptFailureBypassLearned -= OnDecryptFailureBypassLearned;
        _subscribed = false;
    }

    private void OnClockChanged(object? sender, EventArgs e) =>
        MarshalToUi(() => RefreshLearnedList());

    private void OnDecryptFailureBypassLearned(object? sender, DecryptFailureBypassEntry entry)
    {
        // Preserve Bypass / Not decrypted text boxes — only refresh the learned list.
        MarshalToUi(() => RefreshLearnedList(preferHost: entry.Host));
    }

    private static void MarshalToUi(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    /// <summary>
    /// Rebuilds the learned ListBox from the live cache. Preserves selection by hostname;
    /// when <paramref name="preferHost"/> is set and nothing was selected, selects that host.
    /// </summary>
    internal void RefreshLearnedList(string? preferHost = null)
    {
        var previousHost = SelectedLearned()?.Host;
        var entries = _interception?.GetDecryptFailureBypassEntries()
                      ?? Array.Empty<DecryptFailureBypassEntry>();
        var active = entries.Where(e => e.BypassActive).ToList();
        LearnedList.ItemsSource = active
            .Select(e => FormatLearnedRow(
                e,
                SessionDisplayFormat.Clock,
                TimeZoneInfo.Local,
                _interception?.GetLearnedBypassProcessInfo(e.Host)))
            .ToList();
        LearnedList.Tag = active;
        LearnedEmptyText.IsVisible = active.Count == 0;
        LearnedList.IsVisible = active.Count > 0;

        var selectHost = previousHost ?? preferHost;
        if (selectHost is null || active.Count == 0)
            return;

        var idx = active.FindIndex(e =>
            string.Equals(e.Host, selectHost, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            return;

        LearnedList.SelectedIndex = idx;
        if (previousHost is null && preferHost is not null && LearnedList.SelectedItem is not null)
        {
            LearnedList.ScrollIntoView(LearnedList.SelectedItem);
        }
    }

    internal static string FormatLearnedDisplay(DecryptFailureBypassEntry e) =>
        FormatLearnedDisplay(e, SessionDisplayFormat.Clock, TimeZoneInfo.Local);

    internal static string FormatLearnedDisplay(DecryptFailureBypassEntry e, InspectorClock clock, TimeZoneInfo zone) =>
        FormatLearnedDisplay(e, clock, zone, process: null);

    internal static string FormatLearnedDisplay(
        DecryptFailureBypassEntry e,
        InspectorClock clock,
        TimeZoneInfo zone,
        LearnedBypassProcessInfo? process) =>
        FormatLearnedRow(e, clock, zone, process).Summary;

    /// <summary>
    /// Builds the two-line learned-host row: host, then process / reason / timestamp. The reason is the
    /// localized description of why the host was learned, so an HTTP block is not shown as a generic
    /// decrypt failure. Unknown reasons keep the historical generic label.
    /// </summary>
    internal static LearnedHostRow FormatLearnedRow(
        DecryptFailureBypassEntry e,
        InspectorClock clock,
        TimeZoneInfo zone,
        LearnedBypassProcessInfo? process)
    {
        var when = SessionDisplayFormat.FormatAbsolute(SessionDisplayFormat.AsUtc(e.LearnedAtUtc), clock, zone);
        return new LearnedHostRow(e.Host, FormatProcessLabel(process), FormatReasonLabel(e.Reason), when);
    }

    /// <summary>
    /// Localized reason text for a learned-bypass entry. Falls back to the generic label for
    /// <see cref="DecryptFailureBypassReason.Unknown" /> and for a value this build does not know.
    /// </summary>
    internal static string FormatReasonLabel(DecryptFailureBypassReason reason) => reason switch
    {
        DecryptFailureBypassReason.Http403Block => LanguageService.Get("excluded.reason.http403"),
        DecryptFailureBypassReason.Http429Block => LanguageService.Get("excluded.reason.http429"),
        DecryptFailureBypassReason.CertificateRejected => LanguageService.Get("excluded.reason.certificate"),
        DecryptFailureBypassReason.OriginTlsFailure => LanguageService.Get("excluded.reason.originTls"),
        _ => LanguageService.Get("excluded.reason.generic")
    };

    private static string? FormatProcessLabel(LearnedBypassProcessInfo? process)
    {
        if (process is null || string.IsNullOrWhiteSpace(process.ProcessName))
            return null;

        var kind = process.IsBrowser ? "browser" : "app";
        return process.ProcessName + " (" + kind + ")";
    }

    private DecryptFailureBypassEntry? SelectedLearned()
    {
        if (LearnedList.Tag is not List<DecryptFailureBypassEntry> list)
            return null;
        var idx = LearnedList.SelectedIndex;
        if (idx < 0 || idx >= list.Count)
            return null;
        return list[idx];
    }

    private void OnPromoteLearned(object? sender, RoutedEventArgs e)
    {
        var entry = SelectedLearned();
        if (entry is null)
            return;

        var hosts = HostListFormat.Parse(SkipHostsBox.Text);
        if (!hosts.Contains(entry.Host, StringComparer.OrdinalIgnoreCase))
            hosts.Add(entry.Host);
        SkipHostsBox.Text = HostListFormat.Join(hosts);
        _interception?.RemoveDecryptFailureBypass(entry.Host);
        RefreshLearnedList();
    }

    private void OnForgetLearned(object? sender, RoutedEventArgs e)
    {
        var entry = SelectedLearned();
        if (entry is null)
            return;
        _interception?.RemoveDecryptFailureBypass(entry.Host);
        RefreshLearnedList();
    }

    private void OnClearLearned(object? sender, RoutedEventArgs e)
    {
        _interception?.ClearDecryptFailureBypass();
        RefreshLearnedList();
    }

    private void OnResetDefaults(object? sender, RoutedEventArgs e)
    {
        SettingsService.ApplyFactoryExclusionDefaults(_settings.Current);
        BypassHostsBox.Text = HostListFormat.Join(_settings.Current.SystemProxyBypassHosts);
        SkipHostsBox.Text = HostListFormat.Join(_settings.Current.DecryptSkipHosts);
        LearningEnabledCheck.IsChecked = true;
        UpdateLearningPausedUi();
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        var s = _settings.Current;
        s.SystemProxyBypassHosts = HostListFormat.Parse(BypassHostsBox.Text);
        s.DecryptSkipHosts = HostListFormat.Parse(SkipHostsBox.Text);
        s.EnableDecryptFailureBypass = LearningEnabledCheck.IsChecked == true;
        s.ExclusionsInitialized = true;
        _settings.Save();
        if (_interception is not null)
        {
            _interception.EnableDecryptFailureBypass = s.EnableDecryptFailureBypass;
            _interception.ApplyDecryptFailureBypassSetting();
        }

        _onSaved?.Invoke();
        _saved = true;
        Close();
    }
}
