using System.Globalization;
using System.Text;
using System.Windows.Input;
using Titanium.Inspector.Localization;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.ViewModels;

/// <summary>
///     Inspect <c>Auth</c> tab: decodes the Authorization / Proxy-Authorization / WWW-Authenticate /
///     Proxy-Authenticate headers of the selected session (SPNEGO/Kerberos, NTLM, Basic, Digest, Bearer),
///     surfaces the proxy's authentication diagnostics, and can add the session's host to the Windows
///     authentication list with one click.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private string _authKeyTabPath = "";
    private string _authHeadersText = "";
    private string _authDiagnosticText = "";
    private string _authDiagnosticBanner = "";
    private bool _showAuthTab;
    private bool _showAuthDiagnosticBanner;
    private BodyInspectNoticeSeverity _authDiagnosticSeverity;
    private bool _authKeyTabError;
    private RelayCommand? _browseAuthKeyTabCommand;
    private RelayCommand? _clearAuthKeyTabCommand;
    private RelayCommand? _copyAuthDetailCommand;
    private RelayCommand? _addAuthHostToWinAuthCommand;

    // Decode cache: the selected session plus the keytab path it was decoded with.
    private long _authCacheSessionId = -1;
    private string? _authCacheKeyTab;
    private string? _authCacheRequestHeaders;
    private string? _authCacheResponseHeaders;
    private AuthInspection _authCache = AuthInspection.Empty;

    /// <summary>Optional keytab used to decrypt Kerberos tickets for the selected session.</summary>
    public string AuthKeyTabPath
    {
        get => _authKeyTabPath;
        private set => SetField(ref _authKeyTabPath, value ?? "");
    }

    /// <summary>Decoded authentication detail for the selected session, one header at a time.</summary>
    public string AuthHeadersText
    {
        get => _authHeadersText;
        private set => SetField(ref _authHeadersText, value);
    }

    /// <summary>Banner text for a channel-binding or delegation problem on the selected session.</summary>
    public string AuthDiagnosticBanner
    {
        get => _authDiagnosticBanner;
        private set => SetField(ref _authDiagnosticBanner, value);
    }

    public bool ShowAuthDiagnosticBanner
    {
        get => _showAuthDiagnosticBanner;
        private set => SetField(ref _showAuthDiagnosticBanner, value);
    }

    /// <summary>Drives the banner brush through <c>BodyInspectNoticeBrushConverter</c>.</summary>
    public BodyInspectNoticeSeverity AuthDiagnosticSeverity
    {
        get => _authDiagnosticSeverity;
        private set
        {
            if (SetField(ref _authDiagnosticSeverity, value))
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(AuthDiagnosticBanner)));
            }
        }
    }

    /// <summary>True when the supplied keytab could not be read; the field shows an error style.</summary>
    public bool AuthKeyTabError
    {
        get => _authKeyTabError;
        private set => SetField(ref _authKeyTabError, value);
    }

    /// <summary>
    /// The Auth tab stays hidden until a session actually carries an authentication header or a proxy
    /// diagnostic, the same way the frames and protobuf tabs only appear when they apply.
    /// </summary>
    public bool ShowAuthTab
    {
        get => _showAuthTab;
        private set => SetField(ref _showAuthTab, value);
    }

    public string AuthDiagnosticText
    {
        get => _authDiagnosticText;
        private set => SetField(ref _authDiagnosticText, value);
    }

    public ICommand BrowseAuthKeyTabCommand => _browseAuthKeyTabCommand ??= Cmd(BrowseAuthKeyTabAsync);

    public ICommand ClearAuthKeyTabCommand => _clearAuthKeyTabCommand ??= Cmd(ClearAuthKeyTab);

    public ICommand CopyAuthDetailCommand => _copyAuthDetailCommand ??= Cmd(() => CopyTextToClipboardAsync(_authHeadersText));

    public ICommand AddAuthHostToWinAuthCommand =>
        _addAuthHostToWinAuthCommand ??= Cmd(AddSelectedHostToWinAuthAsync);

    /// <summary>Applies the persisted keytab path. Called from the settings load path.</summary>
    private void ApplyAuthSettings()
    {
        AuthKeyTabPath = _settings.Current.AuthKeyTabPath ?? "";
        _authCacheSessionId = -1;
    }

    /// <summary>Sets the keytab path from a caller that already has one (a test, or the file picker).</summary>
    internal void SetAuthKeyTabPath(string? path)
    {
        var value = path?.Trim() ?? "";
        if (!string.Equals(value, _authKeyTabPath, StringComparison.Ordinal))
        {
            AuthKeyTabPath = value;
            _settings.Current.AuthKeyTabPath = value.Length == 0 ? null : value;
            _settings.Save();
            _authCacheSessionId = -1;
        }

        if (_selectedInspectTabIndex == (int)InspectTab.Auth)
        {
            RefreshAuthInspectors();
        }
    }

    private async Task BrowseAuthKeyTabAsync()
    {
        var path = await _pathPicker.PickOpenPathAsync(
            LanguageService.Get("auth.keyTab"),
            "Keytab",
            "*.keytab",
            "*.kt",
            "*.*").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        SetAuthKeyTabPath(path);
        SetOutcomeStatus(
            LanguageService.Format("auth.keyTabSet", Path.GetFileName(path)),
            StatusSeverity.Success);
    }

    private Task ClearAuthKeyTab()
    {
        SetAuthKeyTabPath("");
        SetGuardStatus(LanguageService.Get("auth.keyTabCleared"));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Rebuilds the Auth tab from the selected session. Only the tab's own refresh path calls this, so a
    /// streaming session does not pay the decode cost while another tab is showing.
    /// </summary>
    private void RefreshAuthInspectors()
    {
        var selected = _selected;
        if (selected is null)
        {
            _authCache = AuthInspection.Empty;
            AuthHeadersText = "";
            AuthDiagnosticText = "";
            UpdateAuthDiagnosticBanner(null);
            return;
        }

        var inspection = DecodeSelectedAuth(selected);
        AuthHeadersText = InspectorDisplayText.ForTextBox(BuildAuthText(inspection));
        AuthDiagnosticText = InspectorDisplayText.ForTextBox(BuildAuthDiagnosticText(selected));
        UpdateAuthDiagnosticBanner(selected);
    }

    /// <summary>Refreshes the Auth tab only when it is showing for <paramref name="snap" />.</summary>
    private void RefreshAuthIfVisible(SessionSnapshot snap)
    {
        if (_selectedInspectTabIndex == (int)InspectTab.Auth && ReferenceEquals(_selected, snap))
        {
            RefreshAuthInspectors();
        }
    }

    /// <summary>Decodes the selected session, reusing the previous result when nothing changed.</summary>
    private AuthInspection DecodeSelectedAuth(SessionSnapshot selected)
    {
        if (_authCacheSessionId == selected.Id
            && string.Equals(_authCacheKeyTab, _authKeyTabPath, StringComparison.Ordinal)
            && string.Equals(_authCacheRequestHeaders, selected.RequestHeadersText, StringComparison.Ordinal)
            && string.Equals(_authCacheResponseHeaders, selected.ResponseHeadersText, StringComparison.Ordinal))
        {
            return _authCache;
        }

        var inspection = AuthTokenDecoder.Decode(
            selected.RequestHeadersText,
            selected.ResponseHeadersText,
            _authKeyTabPath.Length == 0 ? null : _authKeyTabPath);

        _authCache = inspection;
        _authCacheSessionId = selected.Id;
        _authCacheKeyTab = _authKeyTabPath;
        _authCacheRequestHeaders = selected.RequestHeadersText;
        _authCacheResponseHeaders = selected.ResponseHeadersText;
        AuthKeyTabError = KeyTabPathWasRejected(_authKeyTabPath, inspection);
        return inspection;
    }

    /// <summary>
    /// A keytab that exists but could not be parsed shows through the decode status, so an operator is not
    /// left thinking the ticket simply had no identity in it.
    /// </summary>
    private static bool KeyTabPathWasRejected(string keyTabPath, AuthInspection inspection)
    {
        if (keyTabPath.Length == 0)
        {
            return false;
        }

        if (!File.Exists(keyTabPath))
        {
            return true;
        }

        var statuses = inspection.RequestHeaders.Concat(inspection.ResponseHeaders);
        return statuses.Any(h => h.Status == AuthDecodeStatus.KeyTabFailed);
    }

    private static string BuildAuthText(AuthInspection inspection)
    {
        if (inspection.IsEmpty)
        {
            return LanguageService.Get("auth.empty");
        }

        var builder = new StringBuilder();
        AppendSection(builder, LanguageService.Get("auth.request"), inspection.RequestHeaders);
        AppendSection(builder, LanguageService.Get("auth.response"), inspection.ResponseHeaders);
        return builder.ToString().TrimEnd('\n');
    }

    private static void AppendSection(StringBuilder builder, string title, IReadOnlyList<AuthHeaderInspection> headers)
    {
        if (headers.Count == 0)
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(title).Append('\n');
        foreach (var header in headers)
        {
            foreach (var line in header.Lines)
            {
                builder.Append("  ").Append(line).Append('\n');
            }

            builder.Append('\n');
        }
    }

    private static string BuildAuthDiagnosticText(SessionSnapshot selected)
    {
        var diagnostics = selected.AuthDiagnostics;
        if (diagnostics is null || diagnostics.Count == 0)
        {
            return LanguageService.Get("auth.noDiagnostics");
        }

        var builder = new StringBuilder();
        foreach (var entry in diagnostics)
        {
            builder.Append(entry.Kind);
            if (!string.IsNullOrEmpty(entry.Host))
            {
                builder.Append(" — ").Append(entry.Host);
            }

            if (!string.IsNullOrEmpty(entry.Scheme))
            {
                builder.Append(" (").Append(entry.Scheme).Append(')');
            }

            if (entry.StatusCode > 0)
            {
                builder.Append(" [HTTP ").Append(entry.StatusCode.ToString(CultureInfo.InvariantCulture)).Append(']');
            }

            builder.Append('\n').Append("  ").Append(entry.Detail).Append('\n');
        }

        return builder.ToString().TrimEnd('\n');
    }

    /// <summary>
    ///     Builds the banner above the decoded headers: the channel-binding suspicion the proxy raised wins,
    ///     then a delegation failure, then the HTTP/1.1-required downgrade note.
    /// </summary>
    private void UpdateAuthDiagnosticBanner(SessionSnapshot? selected)
    {
        var diagnostics = selected?.AuthDiagnostics;
        if (selected is null || (diagnostics is null || diagnostics.Count == 0))
        {
            if (selected is { SuspectedChannelBindingMismatch: true })
            {
                ShowBanner(LanguageService.Get("auth.banner.channelBinding"), BodyInspectNoticeSeverity.Error);
                return;
            }

            ShowBanner("", BodyInspectNoticeSeverity.None);
            return;
        }

        if (selected.SuspectedChannelBindingMismatch
            || diagnostics.Any(d => d.Kind == AuthDiagnosticKinds.ChannelBindingMismatch))
        {
            ShowBanner(LanguageService.Get("auth.banner.channelBinding"), BodyInspectNoticeSeverity.Error);
            return;
        }

        if (diagnostics.Any(d => d.IsDelegation))
        {
            ShowBanner(LanguageService.Get("auth.banner.delegation"), BodyInspectNoticeSeverity.Error);
            return;
        }

        if (diagnostics.Any(d => d.Kind == AuthDiagnosticKinds.ChannelBindingUnavailable))
        {
            ShowBanner(LanguageService.Get("auth.banner.channelBindingUnavailable"), BodyInspectNoticeSeverity.Warning);
            return;
        }

        if (diagnostics.Any(d => d.Kind == AuthDiagnosticKinds.Http11Required))
        {
            ShowBanner(LanguageService.Get("auth.banner.http11"), BodyInspectNoticeSeverity.Warning);
            return;
        }

        ShowBanner("", BodyInspectNoticeSeverity.None);
    }

    private void ShowBanner(string text, BodyInspectNoticeSeverity severity)
    {
        // Assign the text first so a binding pass never renders the old banner with the new brush.
        AuthDiagnosticBanner = text;
        AuthDiagnosticSeverity = severity;
        ShowAuthDiagnosticBanner = text.Length > 0;
    }

    /// <summary>
    /// Adds the selected session's host to the Windows authentication list, which is what makes Inspector
    /// offer an NTLM/Negotiate handshake to that host over HTTP/1.1.
    /// </summary>
    private Task AddSelectedHostToWinAuthAsync()
    {
        var host = WinAuthHostList.Normalize(_selected?.Host);
        if (host.Length == 0)
        {
            SetGuardStatus(LanguageService.Get("auth.hostUnknown"));
            return Task.CompletedTask;
        }

        var current = _settings.Current.WinAuthHosts ?? "";
        var lines = current
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimEnd('\r'))
            .Where(line => line.Length > 0)
            .ToList();

        // An exact entry already covers the host. A wildcard is left alone: it may not cover this host,
        // and the exact line is the safe addition either way.
        var alreadyListed = lines.Any(line =>
            !line.StartsWith("*.", StringComparison.Ordinal)
            && string.Equals(WinAuthHostList.Normalize(line), host, StringComparison.Ordinal));
        if (alreadyListed)
        {
            SetGuardStatus(LanguageService.Format("auth.alreadyInWinAuth", host));
            return Task.CompletedTask;
        }

        if (lines.Count >= WinAuthHostList.MaxEntries)
        {
            SetGuardStatus(LanguageService.Get(WinAuthHostList.TooMany));
            return Task.CompletedTask;
        }

        lines.Add(host);
        _settings.Current.WinAuthHosts = string.Join('\n', lines);
        _settings.Save();
        InspectorNetworkSettings.ApplyTo(_interception, _settings.Current);
        RefreshCustomSettings();
        SetOutcomeStatus(LanguageService.Format("auth.addedToWinAuth", host), StatusSeverity.Success);
        return Task.CompletedTask;
    }
}

