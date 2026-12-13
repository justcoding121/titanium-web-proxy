using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Titanium.Inspector.Localization;
using Titanium.Inspector.Services;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Inspector.Views;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Network;

namespace Titanium.Inspector.ViewModels;

/// <summary>What the first-launch prompts decided. Decline never falls through into an install.</summary>
internal enum StartupPromptOutcome
{
    Continue,
    Declined,
    Relocate,
}

public sealed partial class MainWindowViewModel : INotifyPropertyChanged, INotifyDataErrorInfo
{
    private const string ZipFileFilter = "*.zip";

    private readonly SessionStreamBuffer _buffer;
    private readonly SessionRegistry _registry;
    private readonly SessionStore _store;
    private readonly UpdateService _updates;
    private readonly SettingsService _settings;
    private readonly InterceptionService _interception;
    private readonly IInspectorDialogs _dialogs;
    private readonly IInspectorPathPicker _pathPicker;
    private readonly IExternalUriLauncher _uriLauncher;
    private IStatusNotifier _statusNotifier;
    private readonly ObservableCollection<SessionSnapshot> _all;
    private readonly List<SessionSnapshot> _selectedSessions = new();
    private readonly RelayCommand _clearSessionsCommand;
    private readonly RelayCommand _removeSelectedSessionsCommand;
    private readonly RelayCommand _keepOnlySelectedCommand;
    private readonly RelayCommand _removeMatchingCommand;
    private readonly RelayCommand _exportSelectedHarCommand;
    private readonly RelayCommand _exportSelectedArchiveCommand;
    private readonly RelayCommand _copyAsCurlCommand;
    private readonly RelayCommand _copyAsFetchCommand;
    private readonly RelayCommand _copyAsPowerShellCommand;
    private readonly RelayCommand _copyAsPythonCommand;
    private readonly RelayCommand _copyAsTableCommand;
    private readonly RelayCommand _saveRawHttpCommand;
    private readonly RelayCommand _diffSessionsCommand;
    private string _sessionDiffText = "";
    private long _diffLeftId;
    private long _diffRightId;
    private static string StatusReady => LanguageService.Get("status.ready");
    private const string StartProxyFirstStatus = "Start the proxy first";
    private const string SystemProxyRestoredStatus = "System proxy restored";
    private const string TrustingRootCaWindowsStatus =
        "Trusting root CA… if Windows asks Trusted Root Yes/No, choose Yes";
    private const string TrustingRootCaStatus = "Trusting root CA…";
    private string _statusText = StatusReady;
    private StatusSeverity _statusSeverity = StatusSeverity.Neutral;
    private bool _isStatusBusy;
    private int _statusAttentionTick;
    private int _themeRefreshTick;
    private bool _settingStatus;
    private bool _statusCopyHold;
    private CancellationTokenSource? _statusRevertCts;
    private CancellationToken StatusCancelToken => _statusRevertCts?.Token ?? CancellationToken.None;
    private const int GuardStatusRevertMs = 3000;
    private const int OutcomeSuccessRevertMs = 5000;
    /// <summary>Match Error/Warning toast duration so status bar stays readable.</summary>
    private const int OutcomeErrorRevertMs = 15000;
    private const int OutcomeWarningRevertMs = 15000;
    private string _sessionCountText = "Sessions: 0";
    private string _exclusionSummaryText = "";
    private string _searchQuery = "";
    private bool _firefoxTrustHintShown;
    /// <summary>Sessions hard-evicted by retention this process (not user clear/remove).</summary>
    private int _retentionEvictedTotal;
    /// <summary>When &gt; 0, <see cref="OnSessionsRemoved"/> skips retention accounting/status.</summary>
    private int _userRemovalDepth;
    private SessionSnapshot? _selected;
    private string _selectedRequestHeaders = "";
    private string _selectedResponseHeaders = "";
    private string _selectedRequestBody = "";
    private string _selectedResponseBody = "";
    private string _selectedFrames = "";
    private bool _capturing = true;
    private bool _systemProxy;
    private bool _autoStartCapture = true;
    private bool _autoSystemProxyOnStart = true;
    private bool _debugFileLogging;
    /// <summary>Prefs as loaded from disk — used for auto-start so MenuItem binding cannot clobber before Opened.</summary>
    private bool _launchAutoStartCapture = true;
    private bool _alwaysOnTop;
    private bool _launchAutoSystemProxyOnStart = true;
    private bool _decryptHttps;
    private bool _decryptHttpsBusy;
    private int _decryptEnableGeneration;
    /// <summary>Exclusive gate for Install / Remove / Rotate / Trust Firefox (CryptUI + store).</summary>
    private bool _trustCommandBusy;
    private string _autoResponderMatch = "*";
    private string _autoResponderBody = "OK";
    private string _autoResponderContentType = "text/plain";
    private string _autoResponderLocalFilePath = string.Empty;
    private int _autoResponderStatus = 200;
    private string _autoResponderStatusText = "200";
    private string _mapRemoteMatch = "*";
    private string _mapRemoteTarget = "http://127.0.0.1/";
    private string _mapRemoteGraphQlOperation = string.Empty;
    private string _autoResponderGraphQlOperation = string.Empty;
    private string _plusPanelsSummary = "";
    private string _bindAddress = "127.0.0.1";
    private int _bindPort = 8866;
    private string _bindPortText = "8866";
    private string _endpointStatusText = "Proxy stopped";
    private string _interceptToggleText = "Start proxy";
    /// <summary>Sticky intent: re-enable system proxy on the next Start after a Stop that had it on.</summary>
    private bool _reenableSystemProxyOnStart;
    private bool _stopBusy;
    private bool _startBusy;
    private int _systemProxyApplyGeneration;
    /// <summary>Explains a proxy rollback; preferred over the generic "restored" message.</summary>
    private string? _pendingSystemProxyRollbackReason;
    private int _proxyLoopbackApplyGeneration;
    private int _decryptTrustVerifyGeneration;
    private bool _breakpointOnResponse;
    private string _breakpointEditBody = "";
    private string? _scriptOnRequest;
    private string? _scriptOnResponse;
    private bool _selectGridFromTimeline;
    private int _selectedOuterPaneIndex;
    private int _selectedInspectTabIndex;
    private int _lastCoreInspectTab;
    private int _selectedToolsTabIndex;
    private int _selectedPaneNavIndex;
    private bool _showSessionDetails;
    private double _sessionDetailsWidth = 520;
    /// <summary>
    /// When true, assigning <see cref="SelectedSession"/> must not force the details pane open
    /// (filter restore / bulk removal — DataGrid may briefly re-select a neighbor row).
    /// </summary>
    private bool _suppressOpenSessionDetails;

    /// <summary>
    /// Holds open-on-select across a filter's grid reset and the deferred
    /// <c>SelectedItem</c> write. A user pointer or key cancels it immediately.
    /// </summary>
    private int _echoSuppressDepth;

    private int _echoSuppressTicket;
    private bool _showWsFramesTab;
    private bool _showSseTab;
    private bool _showProtobufTab;
    private string _selectedSseEvents = "";
    private string _selectedProtobufDecoded = "";
    private string _networkThrottleProfile = "None";
    private string _composerMethod = "GET";
    private string _composerUrl = "";
    private string _composerHeaders = "";
    private string _composerBody = "";

    public MainWindowViewModel(
        SessionStreamBuffer buffer,
        SessionRegistry registry,
        UpdateService updates,
        SettingsService settings,
        InterceptionService? interception = null,
        IInspectorDialogs? dialogs = null,
        IInspectorPathPicker? pathPicker = null)
        : this(new InspectorViewModelServices(buffer, registry, updates, settings, interception, dialogs, pathPicker))
    {
    }

    public MainWindowViewModel(InspectorViewModelServices services)
    {
        NoteAvaloniaApp();
        _buffer = services.Buffer;
        _registry = services.Registry;
        _store = services.Registry.Store;
        _all = _store.Sessions;
        _updates = services.Updates;
        _settings = services.Settings;
        _interception = services.Interception ?? new InterceptionService();
        _dialogs = services.Dialogs ?? new AvaloniaInspectorDialogs();
        _pathPicker = services.PathPicker ?? new AvaloniaInspectorPathPicker();
        _uriLauncher = services.UriLauncher ?? new WindowUriLauncher(() =>
        {
            var owner = TryGetMainWindow();
            return owner is null ? null : TopLevel.GetTopLevel(owner);
        });
        _statusNotifier = services.StatusNotifier ?? NullStatusNotifier.Instance;
        Sessions = new SessionListCollection();
        Breakpoints = new BreakpointViewModel();
        AutoResponder = new AutoResponderViewModel();
        MapRemote = new MapRemoteViewModel();
        _interception.AutoResponder = AutoResponder;
        _interception.MapRemote = MapRemote;
        _interception.Breakpoints = Breakpoints;

        LoadFromSettings();

        CheckForUpdatesCommand = Cmd(async () => await CheckUpdatesAsync(promptIfAvailable: true));
        SetUpdateChannelStableCommand = Cmd(() =>
        {
            UpdateChannelIsBeta = false;
            return Task.CompletedTask;
        });
        SetUpdateChannelBetaCommand = Cmd(() =>
        {
            UpdateChannelIsBeta = true;
            return Task.CompletedTask;
        });
        SetThemeLightCommand = Cmd(() =>
        {
            SetThemeMode(ThemeMode.Light);
            return Task.CompletedTask;
        });
        SetThemeDarkCommand = Cmd(() =>
        {
            SetThemeMode(ThemeMode.Dark);
            return Task.CompletedTask;
        });
        SetThemeAutomaticCommand = Cmd(() =>
        {
            SetThemeMode(ThemeMode.Automatic);
            return Task.CompletedTask;
        });
        SetTimeDisplayLocalCommand = Cmd(() =>
        {
            SetTimeDisplay(InspectorClock.Local);
            return Task.CompletedTask;
        });
        SetTimeDisplayUtcCommand = Cmd(() =>
        {
            SetTimeDisplay(InspectorClock.Utc);
            return Task.CompletedTask;
        });
        SetUiLanguageCommand = CmdWithParameter(parameter =>
        {
            SetUiLanguage(parameter as string ?? LanguageService.AutomaticSetting);
            return Task.CompletedTask;
        });
        ToggleCheckForUpdatesOnStartupCommand = Cmd(() =>
        {
            CheckForUpdatesOnStartup = !CheckForUpdatesOnStartup;
            return Task.CompletedTask;
        });
        ExportHarCommand = Cmd(async () => await ExportHarAsync());
        _exportSelectedHarCommand = Cmd(async () => await ExportSelectedHarAsync(), () => HasSelectedSessions);
        ExportSelectedHarCommand = _exportSelectedHarCommand;
        ImportHarCommand = Cmd(async () => await ImportHarAsync());
        ExportArchiveCommand = Cmd(async () => await ExportArchiveAsync());
        _exportSelectedArchiveCommand = Cmd(async () => await ExportSelectedArchiveAsync(), () => HasSelectedSessions);
        ExportSelectedArchiveCommand = _exportSelectedArchiveCommand;
        ImportArchiveCommand = Cmd(async () => await ImportArchiveAsync());
        ExitCommand = Cmd(ExitAsync);
        StartCaptureCommand = Cmd(async () => await StartCaptureAsync());
        StopCaptureCommand = Cmd(StopCaptureAsync);
        ToggleInterceptCommand = Cmd(ToggleInterceptAsync);
        ToggleCapturingCommand = Cmd(ToggleCapturingAsync);
        ToggleAutoStartCaptureCommand = Cmd(() =>
        {
            AutoStartCapture = !AutoStartCapture;
            return Task.CompletedTask;
        });
        ToggleAutoSystemProxyOnStartCommand = Cmd(() =>
        {
            AutoSystemProxyOnStart = !AutoSystemProxyOnStart;
            return Task.CompletedTask;
        });
        ToggleDecryptHttpsCommand = Cmd(ToggleDecryptHttpsAsync);
        ToggleDisableCachingCommand = Cmd(() =>
        {
            DisableCaching = !DisableCaching;
            return Task.CompletedTask;
        });
        ToggleForceUncompressedCommand = Cmd(() =>
        {
            ForceUncompressed = !ForceUncompressed;
            return Task.CompletedTask;
        });
        ToggleIgnoreServerCertificateErrorsCommand = Cmd(() =>
        {
            IgnoreServerCertificateErrors = !IgnoreServerCertificateErrors;
            return Task.CompletedTask;
        });
        ToggleAddViaHeaderCommand = Cmd(() =>
        {
            AddViaHeader = !AddViaHeader;
            return Task.CompletedTask;
        });
        ToggleProxyLocalhostCommand = Cmd(() =>
        {
            ProxyLoopback = !ProxyLoopback;
            return Task.CompletedTask;
        });
        _clearSessionsCommand = Cmd(ClearSessionsAsync, () => HasSessions);
        ClearSessionsCommand = _clearSessionsCommand;
        _removeSelectedSessionsCommand = Cmd(RemoveSelectedSessionsAsync, () => HasSelectedSessions);
        RemoveSelectedSessionsCommand = _removeSelectedSessionsCommand;
        _keepOnlySelectedCommand = Cmd(KeepOnlySelectedAsync, () => CanKeepOnlySelected);
        KeepOnlySelectedCommand = _keepOnlySelectedCommand;
        _removeMatchingCommand = Cmd(RemoveMatchingFilterAsync, () => CanRemoveMatchingFilter);
        RemoveMatchingFilterCommand = _removeMatchingCommand;
        ToggleSystemProxyCommand = Cmd(ToggleSystemProxyAsync);
        InstallCaCommand = Cmd(InstallCaAsync);
        TrustFirefoxCaCommand = Cmd(TrustFirefoxCaAsync);
        UntrustCaCommand = Cmd(UntrustCaAsync);
        RotateCaCommand = Cmd(RotateCaAsync);
        RemoveOldRootCasCommand = Cmd(RemoveOldRootCasAsync);
        ExportCaCommand = Cmd(ExportCaAsync);
        DeviceCaSetupCommand = Cmd(DeviceCaSetupAsync);
        OpenLoopbackExemptCommand = Cmd(OpenLoopbackExemptAsync);
        OpenSessionRetentionCommand = Cmd(OpenSessionRetentionAsync);
        ToggleGridColumnCommand = CmdWithParameter(parameter =>
        {
            if (parameter is string key && SessionGridColumnCatalog.Find(key) is { CanHide: true })
            {
                SetGridColumnVisible(key, !IsGridColumnVisible(key, platformAvailable: true));
            }

            return Task.CompletedTask;
        }, parameter => parameter is string key && SessionGridColumnCatalog.Find(key) is { CanHide: true });
        ResetGridColumnsCommand = Cmd(() =>
        {
            ResetGridColumns();
            return Task.CompletedTask;
        });
        OpenLoggingSettingsCommand = Cmd(OpenLoggingSettingsAsync);
        OpenRunLogCommand = Cmd(OpenRunLogAsync);
        OpenTimelineCommand = Cmd(OpenTimeline);
        OpenNetworkSettingsCommand = Cmd(OpenNetworkSettingsAsync);
        OpenAboutCommand = Cmd(OpenAboutAsync);
        OpenKeyboardShortcutsCommand = Cmd(OpenKeyboardShortcutsAsync);
        UninstallCommand = Cmd(UninstallAsync);
        OpenDocumentationCommand = Cmd(() => _uriLauncher.LaunchAsync(InspectorLinks.Documentation));
        OpenReportIssueCommand = Cmd(() => _uriLauncher.LaunchAsync(InspectorLinks.ReportIssue));
        OpenHttpsDecryptHostsCommand = Cmd(OpenExcludedHostsAsync);
        ExcludeHostCommand = Cmd(ExcludeHostAsync);
        ResetSettingsCommand = Cmd(ResetSettingsAsync);
        ToggleAlwaysOnTopCommand = Cmd(() =>
        {
            AlwaysOnTop = !AlwaysOnTop;
            return Task.CompletedTask;
        });
        ResetCustomSettingsCommand = Cmd(ResetCustomSettingsAsync);
        ReplayCommand = Cmd(async () => await ReplaySelectedAsync());
        LoadFromSelectedCommand = Cmd(LoadFromSelectedAsync);
        LoadIntoComposerCommand = Cmd(LoadIntoComposerAsync);
        CopyUrlCommand = Cmd(CopyUrlAsync);
        _copyAsCurlCommand = Cmd(CopyAsCurlAsync, () => CanCopyAsCurl);
        CopyAsCurlCommand = _copyAsCurlCommand;
        _copyAsFetchCommand = Cmd(CopyAsFetchAsync, () => CanCopyAsCurl);
        CopyAsFetchCommand = _copyAsFetchCommand;
        _copyAsPowerShellCommand = Cmd(CopyAsPowerShellAsync, () => CanCopyAsCurl);
        CopyAsPowerShellCommand = _copyAsPowerShellCommand;
        _copyAsPythonCommand = Cmd(CopyAsPythonAsync, () => CanCopyAsCurl);
        CopyAsPythonCommand = _copyAsPythonCommand;
        _copyAsTableCommand = Cmd(CopyAsTableAsync, () => CanCopyAsTable);
        CopyAsTableCommand = _copyAsTableCommand;
        _saveRawHttpCommand = Cmd(SaveRawHttpAsync, () => CanSaveRawHttp);
        SaveRawHttpCommand = _saveRawHttpCommand;
        _diffSessionsCommand = Cmd(DiffSessionsAsync, () => CanDiffSessions);
        DiffSessionsCommand = _diffSessionsCommand;
        FilterByHostCommand = Cmd(FilterByHostAsync);
        FilterByStatusCommand = Cmd(FilterByStatusAsync);
        SetMarkCommand = CmdWithParameter(parameter =>
        {
            SetMark(parameter);
            return Task.CompletedTask;
        });
        CommentCommand = Cmd(CommentAsync);
        FindRelatedCommand = CmdWithParameter(parameter => FindRelatedAsync(parameter as string));
        HideHostCommand = Cmd(HideHostAsync);
        FilterByProcessCommand = Cmd(FilterByProcessAsync);
        HideProcessCommand = Cmd(HideProcessAsync);
        OpenExclusionSummaryCommand = Cmd(OpenExcludedHostsAsync);
        SendComposerCommand = Cmd(async () => await SendComposerAsync());
        AddAutoResponderRuleCommand = Cmd(AddAutoResponderRuleAsync);
        DeleteAutoResponderRuleCommand = Cmd(DeleteAutoResponderRuleAsync);
        UpdateAutoResponderRuleCommand = Cmd(UpdateAutoResponderRuleAsync);
        BrowseAutoResponderLocalFileCommand = Cmd(BrowseAutoResponderLocalFileAsync);
        FillGraphQlFromSelectedCommand = Cmd(FillGraphQlFromSelectedAsync);
        AddMapRemoteRuleCommand = Cmd(AddMapRemoteRuleAsync);
        DeleteMapRemoteRuleCommand = Cmd(DeleteMapRemoteRuleAsync);
        UpdateMapRemoteRuleCommand = Cmd(UpdateMapRemoteRuleAsync);
        ContinueBreakpointCommand = Cmd(() =>
        {
            Breakpoints.Continue();
            return Task.CompletedTask;
        });
        AbortBreakpointCommand = Cmd(() =>
        {
            Breakpoints.Abort();
            return Task.CompletedTask;
        });
        ApplyEditBodyCommand = Cmd(ApplyEditBodyAsync);
        ToggleDebugLoggingCommand = Cmd(ToggleDebugLoggingAsync);
        CloseSessionDetailsCommand = Cmd(CloseSessionDetailsAsync);
        TogglePaneNavInspectCommand = Cmd(() => TogglePaneNavAsync(0));
        TogglePaneNavComposerCommand = Cmd(() => TogglePaneNavAsync(1));
        TogglePaneNavBreakpointsCommand = Cmd(() => TogglePaneNavAsync(2));
        TogglePaneNavAutoResponderCommand = Cmd(() => TogglePaneNavAsync(3));
        TogglePaneNavScriptsCommand = Cmd(() => TogglePaneNavAsync(4));
        TogglePaneNavMapRemoteCommand = Cmd(() => TogglePaneNavAsync(5));
        OpenToolsComposerCommand = Cmd(() => OpenToolsTabAsync(0));
        OpenToolsBreakpointsCommand = Cmd(() => OpenToolsTabAsync(1));
        OpenToolsAutoResponderCommand = Cmd(() => OpenToolsTabAsync(2));
        OpenToolsScriptsCommand = Cmd(() => OpenToolsTabAsync(3));
        OpenToolsMapRemoteCommand = Cmd(() => OpenToolsTabAsync(4));
        ClearFiltersCommand = Cmd(() =>
        {
            SearchQuery = SessionSearch.ClearFilters(SearchQuery);
            return Task.CompletedTask;
        });
        OpenFiltersCommand = Cmd(OpenFiltersAsync);
        RemoveHiddenHostCommand = CmdWithParameter(RemoveHiddenHostAsync);
        RemoveHiddenProcessCommand = CmdWithParameter(RemoveHiddenProcessAsync);
        WireMethodFilter();
        WireBodyInspectCommands();

        WireEventHandlers();
        LoadPlusPanels();
        _interception.ConfigureLogging(_settings.Current);
        _interception.IgnoreServerCertificateErrors = _settings.Current.IgnoreServerCertificateErrors;
        _interception.AddViaHeader = _settings.Current.AddViaHeader;
        _interception.DecryptHttps = _decryptHttps;
        ApplyExclusionSettingsFromSettings();
        ShowLoopbackExemptMenu = AppContainerLoopback.IsSupported;
        ShowProcessColumn = ClientProcessId.IsSupported;
    }

    /// <summary>Exposed for E2E / headless tests.</summary>
    public InterceptionService Interception => _interception;

    /// <summary>Exposed for E2E / headless tests.</summary>
    public IInspectorDialogs Dialogs => _dialogs;

    /// <summary>Exposed for E2E / headless tests.</summary>
    public IInspectorPathPicker PathPicker => _pathPicker;

    /// <summary>Attach window toast host after the main window template is ready.</summary>
    public void AttachStatusNotifier(IStatusNotifier notifier) =>
        _statusNotifier = notifier ?? NullStatusNotifier.Instance;

    /// <summary>
    /// MainWindow pushes CheckBox/MenuItem IsChecked via SetCurrentValue (Avalonia 11.2 OneWay
    /// bindings break after ToggleButton click). Null in unit tests.
    /// </summary>
    internal Action<string, bool>? SyncToggleVisual { get; set; }

    /// <summary>Exposed for E2E / headless tests — seeds the in-memory capture list.</summary>
    public void SeedSession(SessionSnapshot snapshot)
    {
        _store.Add(snapshot);
        OnSessionAddedToFilter(snapshot);
    }

    /// <summary>Test hook: same UI path as <see cref="InterceptionService.SessionUpdated"/>.</summary>
    internal void ApplySessionUpdated(SessionSnapshot snapshot)
    {
        _store.NotifyUpdated(snapshot);
        OnSessionUpdatedForFilter(snapshot);
        if (ReferenceEquals(SelectedSession, snapshot))
        {
            UpdateWsFramesVisibility();
            RefreshSelectedInspectors();
            RefreshStatisticsIfVisible();
            RefreshAuthIfVisible(snapshot);
        }
    }

    /// <summary>Called from the session grid when Extended multi-select changes.</summary>
    public void SetSelectedSessions(IReadOnlyList<SessionSnapshot> selected)
    {
        _selectedSessions.Clear();
        _selectedSessions.AddRange(selected);
        NotifyFilterSelectionProperties();
        RefreshStatisticsIfVisible();
    }

    /// <summary>True when the store has at least one session (Clear sessions).</summary>
    public bool HasSessions => _all.Count > 0;

    /// <summary>Semantic color / busy state for the status bar.</summary>
    public StatusSeverity StatusSeverity
    {
        get => _statusSeverity;
        private set => SetField(ref _statusSeverity, value);
    }

    /// <summary>True while an async menu/action is waiting for a result.</summary>
    public bool IsStatusBusy
    {
        get => _isStatusBusy;
        private set => SetField(ref _isStatusBusy, value);
    }

    /// <summary>Increments when a non-busy result should briefly pulse the status text.</summary>
    public int StatusAttentionTick
    {
        get => _statusAttentionTick;
        private set => SetField(ref _statusAttentionTick, value);
    }

    /// <summary>Increments when the active theme variant changes so status-code brushes rebind.</summary>
    public int ThemeRefreshTick
    {
        get => _themeRefreshTick;
        private set => SetField(ref _themeRefreshTick, value);
    }

    /// <summary>
    /// Update status bar text, severity, busy indicator, and optionally toast important outcomes.
    /// </summary>
    public void SetStatus(string text, StatusSeverity severity = StatusSeverity.Neutral, bool toastImportant = false)
    {
        CancelStatusRevert();
        _settingStatus = true;
        try
        {
            SetField(ref _statusText, text, nameof(StatusText));
            StatusSeverity = severity;
            IsStatusBusy = severity == StatusSeverity.Busy;
            if (severity is StatusSeverity.Success or StatusSeverity.Warning or StatusSeverity.Error)
            {
                StatusAttentionTick++;
            }

            if (toastImportant)
            {
                _statusNotifier.Show(text, severity);
            }
        }
        finally
        {
            _settingStatus = false;
        }
    }

    private void SetSteadyStatus(string text) => SetStatus(text, StatusSeverity.Neutral);

    internal void SetTransientStatus(
        string text,
        StatusSeverity severity,
        bool toastImportant = false,
        int revertMs = OutcomeSuccessRevertMs,
        StatusSeverity? toastSeverity = null)
    {
        SetStatus(text, severity);
        if (toastImportant)
        {
            _statusNotifier.Show(text, toastSeverity ?? severity);
        }

        ScheduleStatusRevert(revertMs);
    }

    private void SetGuardStatus(string text) =>
        SetTransientStatus(text, StatusSeverity.Warning, revertMs: GuardStatusRevertMs);

    private void SetOutcomeStatus(
        string text,
        StatusSeverity severity,
        bool toastImportant = false,
        StatusSeverity? toastSeverity = null)
    {
        var revertMs = severity switch
        {
            StatusSeverity.Error => OutcomeErrorRevertMs,
            StatusSeverity.Warning => OutcomeWarningRevertMs,
            _ => OutcomeSuccessRevertMs,
        };
        SetTransientStatus(text, severity, toastImportant, revertMs, toastSeverity);
    }

    private void RestoreBaselineStatus()
    {
        if (_interception.IsRunning)
        {
            SetSteadyStatus(StatusReady);
        }
        else
        {
            SetSteadyStatus("Proxy stopped");
        }
    }

    private void CancelStatusRevert()
    {
        if (_statusRevertCts is null)
        {
            return;
        }

        _statusRevertCts.Cancel();
        _statusRevertCts.Dispose();
        _statusRevertCts = null;
    }

    private void ScheduleStatusRevert(int revertMs)
    {
        CancelStatusRevert();
        if (revertMs <= 0)
        {
            RestoreBaselineStatus();
            return;
        }

        _statusRevertCts = new CancellationTokenSource();
        var token = _statusRevertCts.Token;
        _ = RevertStatusAfterDelayAsync(revertMs, token);
    }

    private async Task RevertStatusAfterDelayAsync(int revertMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(revertMs, token).ConfigureAwait(false);
            await MarshalToUiAsync(() =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                // Pointer, focus, or the copy menu is on the status text. Keep the same
                // message and check again after this interval. Does not cancel StatusCancelToken.
                if (_statusCopyHold)
                {
                    _ = RevertStatusAfterDelayAsync(revertMs, token);
                    return;
                }

                RestoreBaselineStatus();
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer status message
        }
    }

    /// <summary>
    /// While true, a transient status message is not replaced by the idle baseline.
    /// Set from the status bar while the user is selecting or copying that text.
    /// </summary>
    internal void SetStatusCopyHold(bool hold) => _statusCopyHold = hold;

    /// <summary>
    ///     macOS DMG: offer to copy into Applications. Returns true when this process
    ///     should exit (relaunch of the installed copy was started).
    /// </summary>
    public async Task<bool> TryOfferMacDmgMoveAsync()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        if (!MacAppRelocation.ShouldOfferMove(_settings.Current))
            return false;

        var action = MacAppRelocation.DecideRelocateAction();
        var owner = TryGetMainWindow();

        if (action == MacRelocateAction.OpenExisting)
        {
            var installedPath = MacAppRelocation.TryFindInstalledAppPath();
            if (installedPath is null)
                return false;

            var open = await SimpleConfirmDialog.ShowAsync(
                owner,
                "Open installed Titanium Inspector",
                "A same or newer copy is already in Applications. Open that copy instead of replacing it from this disk image?",
                accept: "Open Applications copy",
                cancel: "Stay on DMG",
                height: 240).ConfigureAwait(true);

            if (!open)
            {
                _settings.Current.MacDmgMovePromptDismissed = true;
                _settings.Save();
                return false;
            }

            MacAppRelocation.RelaunchInstalledApp(installedPath);
            return true;
        }

        var title = action == MacRelocateAction.Replace
            ? "Update Titanium Inspector"
            : "Install Titanium Inspector";
        var body = action == MacRelocateAction.Replace
            ? "A newer Titanium Inspector is on this disk image. Replace the Applications copy with this version (recommended), then eject the DMG."
            : "Titanium Inspector is running from a disk image. Move it to Applications for a normal install (recommended), then eject the DMG.";
        var accept = action == MacRelocateAction.Replace
            ? "Update Applications"
            : "Move to Applications";

        var move = await SimpleConfirmDialog.ShowAsync(
            owner,
            title,
            body,
            accept: accept,
            cancel: "Not Now",
            height: 240).ConfigureAwait(true);

        if (!move)
        {
            _settings.Current.MacDmgMovePromptDismissed = true;
            _settings.Save();
            return false;
        }

        try
        {
            var installed = MacAppRelocation.CopyBundleToApplications();
            _settings.Current.MacDmgMovePromptDismissed = false;
            _settings.Save();
            MacAppRelocation.RelaunchInstalledApp(installed);
            return true;
        }
        catch (Exception ex)
        {
            SetOutcomeStatus(
                "Could not copy to Applications: " + ex.Message,
                StatusSeverity.Error,
                toastImportant: true);
            return false;
        }
    }

    /// <summary>
    ///     AppImage first-run / newer package: install into ~/.local/share/TitaniumInspector.
    /// </summary>
    public async Task<bool> TryOfferLinuxAppImageInstallAsync()
    {
        if (!OperatingSystem.IsLinux())
            return false;

        // The launcher entry and icons are already registered from App.OnFrameworkInitializationCompleted,
        // before the window was created, so this method only decides whether to offer the install.
        if (!LinuxAppRelocation.ShouldOfferInstall(_settings.Current))
            return false;

        // Agreement is a condition of use. Copying into the home folder is an install, so a
        // decline has to exit before that copy exists. The window-open path asks first as well;
        // this covers Check for updates, which can offer the same dialog on its own.
        if (!await EnsureLicenseAcceptedAsync().ConfigureAwait(true))
            return false;

        // A deb/rpm install already provides a system launcher. Writing ~/.local files here
        // would shadow it with a copy the package manager does not track.
        if (LinuxAppRelocation.IsPackageInstallPresent())
        {
            var packageExe = LinuxAppRelocation.PackageExecutablePath;
            var openPackaged = await SimpleConfirmDialog.ShowAsync(
                TryGetMainWindow(),
                "Titanium Inspector is already installed",
                "This machine has the packaged Titanium Inspector installed. Open that copy instead of adding a second one from this AppImage?",
                accept: "Open installed app",
                cancel: "Stay on AppImage",
                height: 240).ConfigureAwait(true);
            if (!openPackaged)
            {
                // Remember the choice, the same way "Open installed app" does, so the prompt
                // does not come back on the next launch.
                _settings.Current.LinuxAppImageInstallPromptDismissed = true;
                _settings.Save();
                return false;
            }

            LinuxAppRelocation.RelaunchInstalled(Path.GetDirectoryName(packageExe)!);
            _settings.Current.LinuxAppImageInstallPromptDismissed = true;
            _settings.Save();
            return true;
        }

        var action = LinuxAppRelocation.DecideRelocateAction();
        var owner = TryGetMainWindow();

        if (action == LinuxRelocateAction.OpenExisting)
        {
            // ShouldOfferInstall already returns false for this case, so reaching here means the
            // install landed after that check. Keep running the AppImage the user launched rather
            // than prompting and swapping processes: the two are the same version, so a relaunch
            // only makes the window disappear and reappear, which reads as a crash.
            return false;
        }

        var title = action == LinuxRelocateAction.Replace
            ? "Update Titanium Inspector"
            : "Add Titanium Inspector to your app menu?";
        var body = action == LinuxRelocateAction.Replace
            ? "A newer Titanium Inspector is in this AppImage. Replace the copy in your home folder with this version?"
            : "Installs into your home folder so you can open it from the app menu and get updates. You can delete the downloaded file afterwards.";
        var accept = action == LinuxRelocateAction.Replace
            ? "Update"
            : "Install";

        var install = await SimpleConfirmDialog.ShowAsync(
            owner,
            title,
            body,
            accept: accept,
            cancel: "Not now",
            height: 240).ConfigureAwait(true);

        if (!install)
        {
            _settings.Current.LinuxAppImageInstallPromptDismissed = true;
            _settings.Save();
            return false;
        }

        try
        {
            LinuxAppRelocation.InstallToLocalShare();
            _settings.Current.LinuxAppImageInstallPromptDismissed = false;
            _settings.Save();

            // Keep running in the window the user is already looking at. The installed copy is the
            // same binaries and settings, so relaunching it only made the window vanish and a new
            // one appear, which reads as a crash. The launcher written by InstallToLocalShare is
            // what the app menu starts next time.
            SetOutcomeStatus(
                "Titanium Inspector was added to your app menu. You can delete the downloaded AppImage.",
                StatusSeverity.Success);
            return false;
        }
        catch (Exception ex)
        {
            SetOutcomeStatus(
                "Could not install AppImage locally: " + ex.Message,
                StatusSeverity.Error,
                toastImportant: true);
            return false;
        }
    }

    /// <summary>
    ///     Accept or decline, then the platform install offer. Decline stops startup before an
    ///     AppImage is copied into the home folder or a DMG is copied into Applications.
    /// </summary>
    internal async Task<StartupPromptOutcome> RunStartupPromptsAsync()
    {
        if (!await EnsureLicenseAcceptedAsync().ConfigureAwait(true))
            return StartupPromptOutcome.Declined;

        try
        {
            if (await TryOfferMacDmgMoveAsync().ConfigureAwait(true)
                || await TryOfferLinuxAppImageInstallAsync().ConfigureAwait(true))
            {
                return StartupPromptOutcome.Relocate;
            }
        }
        catch
        {
            // never block startup on DMG / AppImage relocate failure
        }

        return StartupPromptOutcome.Continue;
    }

    /// <summary>
    ///     Asks for the license once. Returns false when the user declines, after closing the window.
    ///     No window (headless host, unit tests) counts as not asked, so startup is not blocked.
    /// </summary>
    internal async Task<bool> EnsureLicenseAcceptedAsync()
    {
        if (LicenseTerms.IsAccepted(_settings.Current))
            return true;

        // Skipped when there is no window to attach the dialog to: the gate is a user-facing
        // consent step, and blocking startup with no way to answer would leave the app unusable.
        if (TryGetMainWindow() is not { } licenseOwner)
            return true;

        var accepted = await AwaitDialogAsync(_dialogs.ShowLicenseTermsAsync(licenseOwner))
            .ConfigureAwait(true);
        InspectorUxTrace.Event("License.Accept", $"accepted={accepted}");
        if (!accepted)
        {
            // The license makes agreement a condition of use, so declining exits instead of
            // continuing in a restricted mode.
            await ExitAsync().ConfigureAwait(true);
            return false;
        }

        _settings.Current.AcceptedLicenseVersion = LicenseTerms.CurrentVersion;
        _settings.Save();
        return true;
    }

    /// <summary>
    /// After the main window is shown: optionally start capture and system proxy.
    /// Idempotent if already running.
    /// </summary>
    public async Task TryAutoStartAsync()
    {
        InspectorUxTrace.Event("Session.Open", $"uxTrace={InspectorUxTrace.LogFilePath}");

        // The window-open path asks before the AppImage install offer. This second check covers
        // callers that start capture without that path, and is a no-op once the terms are stored.
        if (!await EnsureLicenseAcceptedAsync().ConfigureAwait(true))
            return;

        // MenuItem CheckBox TwoWay bindings can write false during init and PersistSettings.
        // Prefer the disk snapshot from LoadFromSettings for this first-start decision.
        RestoreLaunchPreferencesIfClobbered();

        // Hard kill / power loss leave localhost system proxy pointing at a dead port.
        // Clear those before capture so browsing works even when auto-start is off.
        try
        {
            var orphan = _interception.ClearOrphanedLocalSystemProxy();
            if (orphan.Succeeded)
                InspectorUxTrace.Event("Proxy.OrphanClear", orphan.Message ?? "ok");
            else
                InspectorUxTrace.Event("Proxy.OrphanClearFailed", orphan.Message ?? "failed");
        }
        catch (Exception ex)
        {
            InspectorUxTrace.Event("Proxy.OrphanClearFailed", Truncate(ex.Message, 120));
        }

        if (!_launchAutoStartCapture)
        {
            return;
        }

        if (!_interception.IsRunning)
        {
            await StartCaptureAsync();
        }

        if (!_launchAutoSystemProxyOnStart || !_interception.IsRunning || SystemProxy)
        {
            return;
        }

        // Never take over the system proxy from a launch context that may not be able to show
        // a window. On a headless host reached over GNOME Remote Desktop, an X11 client lands in
        // the rootless XWayland session and stays iconified, so the user would get a machine-wide
        // proxy with no visible UI to turn it off. Capture still starts; only the takeover waits
        // for an explicit click from a window the user can actually see.
        SystemProxy = true;
        if (!SystemProxy)
        {
            SetStatus(
                $"Proxy running on {FormatBindDisplay()}:{BindPort}, but system proxy failed to enable — use the System proxy checkbox.",
                StatusSeverity.Warning);
        }
        else
        {
            // Enabled as the default says; roll back only if the window never paints.
            _ = VerifyWindowPaintedAfterProxyEnableAsync();
        }
        // On success the SystemProxy setter already shows "System proxy enabled" — do not overwrite with Ready.
    }

    /// <summary>
    ///     Watches for the first presented frame after the system proxy was enabled, and rolls the
    ///     proxy back if nothing ever reaches the screen.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The system proxy defaults to ON for a clean install on every OS, including a remote
    ///         desktop where the compositor offers only a virtual output. That default is only safe
    ///         when the window can actually be seen: an invisible Inspector holding a machine-wide
    ///         proxy leaves the user with no internet and, worse, no visible control to undo it.
    ///         The fail-open helper does not cover this (it only covers a Chrome profile pin), and
    ///         the clear-proxy timer ships with the package, not with an AppImage run.
    ///     </para>
    ///     <para>
    ///         So the proxy is enabled as documented, then this waits one beat for the window to
    ///         paint. A presented frame cancels the rollback; nothing cancels nothing.
    ///     </para>
    /// </remarks>
    internal async Task VerifyWindowPaintedAfterProxyEnableAsync()
    {
        try
        {
            var painted = await WaitForFirstFrameAsync(WindowPaintGrace).ConfigureAwait(true);
            if (painted)
            {
                InspectorUxTrace.Event("SystemProxy.WindowPainted", "proxy kept");
                return;
            }

            if (!SystemProxy)
                return; // user already turned it off

            InspectorUxTrace.Event("SystemProxy.NoWindowRollback", "no frame presented; proxy disabled");
            // Turning the proxy off dispatches ApplySystemProxyAsync, whose completion writes its
            // own "System proxy restored" status after this method returns. Record why, and let the
            // completion path prefer this explanation over the generic restored message.
            _pendingSystemProxyRollbackReason =
                "The Inspector window could not be drawn on this display, so the system proxy was " +
                "turned back off to keep your internet working. Start Inspector from a desktop " +
                "session and enable System proxy in the toolbar.";
            SystemProxy = false;
        }
        catch (Exception ex)
        {
            // A failed check must never leave the machine in a worse state than the default.
            InspectorUxTrace.Event("SystemProxy.PaintCheckFailed", Truncate(ex.Message, 120));
        }
    }

    /// <summary>How long a window gets to present its first frame before the proxy is backed out.</summary>
    internal static TimeSpan WindowPaintGrace { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Test seam: replaces the frame wait so the rollback is testable without a display.</summary>
    internal Func<TimeSpan, Task<bool>>? WaitForFirstFrameForTests { get; set; }

    private Task<bool> WaitForFirstFrameAsync(TimeSpan timeout)
    {
        if (WaitForFirstFrameForTests is { } seam)
        {
            return seam(timeout);
        }

        // Never read Dispatcher.UIThread without an Application. Its first access creates a
        // dispatcher owned by the calling thread and caches it in the process-wide static
        // s_uiThread; any later headless session then fails "The calling thread cannot access
        // this object because a different thread owns it" from DefaultRenderLoop.Add, which is
        // exactly how the macOS UI leg crashed. With no Application there is no window to paint,
        // and the core wait returns true without touching the dispatcher.
        if (Application.Current is null)
        {
            return WaitForFirstFrameCoreAsync(timeout);
        }

        return Dispatcher.UIThread.CheckAccess()
            ? WaitForFirstFrameCoreAsync(timeout)
            : Dispatcher.UIThread.InvokeAsync(() => WaitForFirstFrameCoreAsync(timeout));
    }

    /// <summary>
    ///     Completes true when the main window presents a frame, false on timeout. Subscribes to the
    ///     compositor animation clock, which only ticks once a frame is actually being produced.
    /// </summary>
    private static async Task<bool> WaitForFirstFrameCoreAsync(TimeSpan timeout)
    {
        var window = TryGetMainWindow();
        // No window at all is not the failure this guards against: that is a headless test host or
        // a CLI-style launch, where there is no user to strand and the caller drives the VM itself.
        // Only a window that exists but never paints means an invisible Inspector.
        if (window is null)
            return true;

        var presented = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.RequestAnimationFrame(_ => presented.TrySetResult(true));
        }
        catch (InvalidOperationException)
        {
            // The window's dispatcher belongs to another thread, or the window was never realised, so no
            // frame can be observed from here. A startup guard must report "not presented" instead of
            // throwing; the timeout below is the same verdict.
        }

        var finished = await Task.WhenAny(presented.Task, Task.Delay(timeout, CancellationToken.None))
            .ConfigureAwait(true);
        return finished == presented.Task;
    }

    /// <summary>
    /// If Avalonia menu bindings flipped prefs before Opened, put launch-time values back
    /// (and rewrite settings) so auto-start and the menu checkboxes stay honest.
    /// </summary>
    private void RestoreLaunchPreferencesIfClobbered()
    {
        var changed = false;
        if (_autoStartCapture != _launchAutoStartCapture)
        {
            _autoStartCapture = _launchAutoStartCapture;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoStartCapture)));
            changed = true;
        }

        if (_autoSystemProxyOnStart != _launchAutoSystemProxyOnStart)
        {
            _autoSystemProxyOnStart = _launchAutoSystemProxyOnStart;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoSystemProxyOnStart)));
            changed = true;
        }

        if (changed)
        {
            PersistSettings();
        }
    }

    /// <summary>Idempotent teardown for tests / process exit (restores WinINET).</summary>
    public void EnsureShutdown()
    {
        try
        {
            PersistSettings();
        }
        catch
        {
            // ignore
        }

        _interception.EnsureShutdown();
        CancelStatusRevert();
        Interlocked.Increment(ref _systemProxyApplyGeneration);
        SetSystemProxyCore(false);
        RefreshEndpointAndBindUi();
        _registry.Dispose();
    }

    /// <summary>
    /// Title-bar / File → Exit: show Busy, then stop and restore the system proxy off the UI thread.
    /// </summary>
    public async Task PrepareCloseAsync()
    {
        SetStatus("Stopping…", StatusSeverity.Busy);
        await Task.Yield();
        await RunOffUiAsync(EnsureShutdown, StatusCancelToken);
    }

    /// <summary>
    /// Title-bar close: save settings and stop the proxy off the UI thread so WinINET
    /// refresh cannot deadlock the closing window.
    /// </summary>
    public void BeginBackgroundShutdown()
    {
        try
        {
            PersistSettings();
        }
        catch
        {
            // ignore
        }

        // UI flag only — do not call SetSystemProxy on the UI thread (WinINET deadlock risk).
        Interlocked.Increment(ref _systemProxyApplyGeneration);
        SetSystemProxyCore(false);
        _interception.BeginBackgroundShutdown();
        CancelStatusRevert();
    }

    private void WireEventHandlers()
    {
        WireAutoResponderHandlers();
        WireMapRemoteHandlers();
        WireBreakpointHandlers();
        WireSessionPipelineHandlers();
    }

    private void WireAutoResponderHandlers()
    {
        AutoResponder.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AutoResponderViewModel.SelectedRule) &&
                AutoResponder.SelectedRule is { } selected)
            {
                AutoResponderMatch = selected.MatchUrl;
                AutoResponderStatus = selected.StatusCode;
                AutoResponderBody = selected.Body;
                AutoResponderContentType = selected.ContentType;
                AutoResponderLocalFilePath = selected.LocalFilePath;
                AutoResponderGraphQlOperation = selected.GraphQlOperationName;
            }
        };
        AutoResponder.EnabledChanged += (_, _) => PersistAutoResponder();
        AutoResponder.Rules.CollectionChanged += (_, _) => { /* persistence via explicit commands */ };
    }

    private void WireMapRemoteHandlers()
    {
        MapRemote.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MapRemoteViewModel.SelectedRule) &&
                MapRemote.SelectedRule is { } selected)
            {
                MapRemoteMatch = selected.MatchUrl;
                MapRemoteTarget = selected.TargetUrl;
                MapRemoteGraphQlOperation = selected.GraphQlOperationName;
            }
        };
        MapRemote.EnabledChanged += (_, _) => PersistMapRemote();
        MapRemote.Rules.CollectionChanged += (_, _) => { /* persistence via explicit commands */ };
    }

    private void WireBreakpointHandlers()
    {
        Breakpoints.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(BreakpointViewModel.Enabled)
                or nameof(BreakpointViewModel.UrlFilter)
                or nameof(BreakpointViewModel.GraphQlOperationName))
            {
                PersistSettings();
            }

            if (e.PropertyName is nameof(BreakpointViewModel.LastOverflowMessage)
                && !string.IsNullOrEmpty(Breakpoints.LastOverflowMessage))
            {
                MarshalToUi(() => SetOutcomeStatus(Breakpoints.LastOverflowMessage, StatusSeverity.Warning));
            }
        };
        Breakpoints.ActiveHitChanged += (_, _) => MarshalToUi(OnBreakpointActiveHitChanged);
    }

    private void OnBreakpointActiveHitChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveBreakpoint)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BreakpointHitBanner)));

        if (Breakpoints.Active is { } hit)
        {
            var body = hit.Session.RequestBodyText
                       ?? (hit.Session.RequestBodyBytes is { Length: > 0 } bytes
                           ? Encoding.UTF8.GetString(bytes)
                           : "");
            BreakpointEditBody = body;
            StatusText = Breakpoints.ActiveSummary;
            StatusSeverity = StatusSeverity.Warning;
            // If the tools pane is already open, switch to Breakpoints so Continue/Abort are
            // visible — never force-open a closed pane (status/banner still notify).
            if (ShowSessionDetails)
            {
                SelectedPaneNavIndex = 2;
            }
        }
        else if (!string.IsNullOrEmpty(Breakpoints.LastOverflowMessage))
        {
            SetOutcomeStatus(Breakpoints.LastOverflowMessage, StatusSeverity.Warning);
        }
        else
        {
            SetTransientStatus("Breakpoint cleared", StatusSeverity.Neutral);
        }
    }

    private void WireSessionPipelineHandlers()
    {
        // Capture adds/updates reach the grid through a paced, time-budgeted flush (see
        // MainWindowViewModel.CaptureUiPump.cs) so a heavy capture can never saturate the UI thread.
        _buffer.SessionsBatchAdded += EnqueueCapturedBatch;
        _store.SessionsRemoved += removed => MarshalToUi(() => OnSessionsRemoved(removed));
        _interception.SessionCaptured += (_, snap) => _buffer.Publish(snap);
        _interception.SessionUpdated += (_, snap) => EnqueueCapturedUpdate(snap);
        _interception.DecryptFailureBypassLearned += (_, entry) =>
            MarshalToUi(() =>
            {
                StatusText =
                    $"Auto-tunneled {entry.Host} (decrypt failure). New connections skip MITM.";
                UpdateExclusionSummary();
            });
    }

    /// <summary>
    /// SessionStreamBuffer publishes from a background reader — marshal to UI thread
    /// so ObservableCollection / DataGrid bindings actually update. When no Avalonia
    /// Application is running (unit/E2E), invoke synchronously.
    /// </summary>
    private static void MarshalToUi(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private static async Task MarshalToUiAsync(Action action, CancellationToken cancellationToken = default)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        // Prefer Post over InvokeAsync so headless WaitUntil pumps (RunJobs) can drain the
        // callback without a nested InvokeAsync wait. Retry IFontManagerImpl races on macOS CI.
        const int maxAttempts = 8;
        Exception? last = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (InvalidOperationException ex) when (
                attempt < maxAttempts
                && ex.Message.Contains("IFontManagerImpl", StringComparison.Ordinal))
            {
                last = ex;
                await Task.Delay(25 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        throw last!;
    }

    /// <summary>
    /// Run blocking OS I/O (Root store, WinINET, listener start/stop) off the Avalonia dispatcher
    /// so checkboxes and Busy status can paint. Same rationale as <see cref="StopCaptureCoreAsync"/>.
    /// </summary>
    private static Task RunOffUiAsync(Action work, CancellationToken cancellationToken = default) =>
        Task.Run(work, cancellationToken);

    private static Task<T> RunOffUiAsync<T>(Func<T> work, CancellationToken cancellationToken = default) =>
        Task.Run(work, cancellationToken);

    private void LoadPlusPanels()
    {
        var panels = PlusInspectorLoader.TryLoadPanels(out var plusWarning);
        if (plusWarning is not null)
        {
            StatusText = plusWarning;
        }

        if (panels.Count > 0)
        {
            PlusPanelsSummary = string.Join("; ", panels.Select(DescribePanel));
        }
    }

    /// <summary>
    /// When the open Mac build’s app-local MsQuic dylib does not match this process, show that once in the status bar.
    /// </summary>
    public void NotifyHttp3NativeArchMismatchIfNeeded()
    {
        var mismatch = MacHttp3NativeArch.DetectMismatch();
        if (mismatch == MacHttp3NativeMismatchKind.None)
        {
            return;
        }

        var key = mismatch == MacHttp3NativeMismatchKind.WrongArchitectureUnderRosetta
            ? "network.http3WrongArchAppleSilicon"
            : "network.http3WrongArch";
        SetStatus(LanguageService.Get(key), StatusSeverity.Warning);
    }

    private async Task ToggleInterceptAsync()
    {
        if (_interception.IsRunning)
        {
            await StopCaptureAsync();
        }
        else
        {
            await StartCaptureAsync();
        }
    }

    private async Task StopCaptureAsync() =>
        await StopCaptureCoreAsync("Stopped (system proxy restored if it was on)");

    /// <summary>
    /// Tear down the proxy off the UI thread — WinINET restore + listener stop can hang Avalonia
    /// for several seconds if run on the dispatcher (same rationale as <see cref="BeginBackgroundShutdown"/>).
    /// </summary>
    private async Task StopCaptureCoreAsync(string statusAfterStop)
    {
        if (_stopBusy || !_interception.IsRunning)
        {
            return;
        }

        using var scope = InspectorUxTrace.Scope("StopCapture");
        _stopBusy = true;
        _reenableSystemProxyOnStart = SystemProxy;
        // Invalidate in-flight optimistic System proxy applies before WinINET restore in Stop().
        Interlocked.Increment(ref _systemProxyApplyGeneration);
        SetSystemProxyCore(false);
        SetStatus("Stopping…", StatusSeverity.Busy);

        try
        {
            await RunOffUiAsync(() => _interception.Stop(), _statusRevertCts?.Token ?? CancellationToken.None);

            // Stay on UI sync context when Avalonia has one (StatusText / checkbox). Unit tests
            // without a sync context continue inline on the thread-pool — fine without bindings.
            SetSystemProxyCore(false);
            PersistSettings();
            RefreshEndpointAndBindUi();
            SetSteadyStatus(statusAfterStop);
        }
        finally
        {
            _stopBusy = false;
        }
    }

    private Task ToggleCapturingAsync()
    {
        Capturing = !Capturing;
        return Task.CompletedTask;
    }



    private Task ToggleSystemProxyAsync() => TryToggleSystemProxyAsync();

    private async Task TryToggleSystemProxyAsync()
    {
        if (SystemProxy)
        {
            SystemProxy = false;
            return;
        }

        if (!_interception.IsRunning)
        {
            SetGuardStatus("Start the proxy before enabling system proxy");
            await SnapSystemProxyUiAsync();
            return;
        }

        var s = _settings.Current;
        if (!s.WarnedAboutPacReplace)
        {
            // macOS scutil can block up to 3s — keep it off the dispatcher.
            // Stay on the UI sync context afterward: ConfirmPacReplaceAsync uses ShowDialog.
            var hasPac = await RunOffUiAsync(
                SystemProxyPacHelper.HasActivePacScript,
                StatusCancelToken);
            if (hasPac)
            {
                var owner = TryGetMainWindow();
                if (!await AwaitDialogAsync(_dialogs.ConfirmPacReplaceAsync(owner)))
                {
                    StatusText = "System proxy not enabled (PAC replace cancelled)";
                    await SnapSystemProxyUiAsync();
                    return;
                }

                s.WarnedAboutPacReplace = true;
                _settings.Save();
            }
        }

        SystemProxy = true;
    }

    private Task<T> AwaitCancellableAsync<T>(Task<T> task) => task.WaitAsync(StatusCancelToken);

    /// <summary>
    /// Modal consent dialogs must not share <see cref="StatusCancelToken"/>.
    /// A prior outcome's status-bar revert cancels that token (~5s) and would abort
    /// ShowDialog as a silent OperationCanceledException (no toast, no Confirm* ux-trace)
    /// — the "Nth Clear+Install did nothing" failure mode.
    /// </summary>
    private static Task<T> AwaitDialogAsync<T>(Task<T> task) => task;









    private async Task OpenLoopbackExemptAsync()
    {
        if (!AppContainerLoopback.IsSupported)
        {
            StatusText = "Allowing Store apps requires Windows 8 or later";
            return;
        }

        var owner = TryGetMainWindow();
        if (owner is null)
        {
            if (AppContainerLoopback.TryProbeApis(out var msg))
            {
                StatusText = "Store app allow-list OK (no UI owner): " + msg;
            }
            else
            {
                StatusText = msg;
            }

            return;
        }

        var result = await AwaitDialogAsync(LoopbackExemptWindow.ShowAsync(owner, CreateLoopbackExemptSession()));
        StatusText = result.StatusText;
    }

    private LoopbackExemptSession CreateLoopbackExemptSession() => new()
    {
        Readiness = ReadLoopbackCaptureReadiness,
        RefreshRunningAppsAsync = RefreshStoreAppsAfterLoopbackChangeAsync,
    };

    private LoopbackCaptureReadiness ReadLoopbackCaptureReadiness()
    {
        if (!_interception.IsRunning)
            return LoopbackCaptureReadiness.ProxyStopped;
        if (!_interception.SystemProxyEnabled)
            return LoopbackCaptureReadiness.SystemProxyOff;
        return LoopbackCaptureReadiness.Ready;
    }

    /// <summary>
    /// One off/on cycle of the system proxy after the Store-app allow list changes.
    /// Runs off the UI thread. Does nothing when System proxy is already off.
    /// </summary>
    private async Task<bool> RefreshStoreAppsAfterLoopbackChangeAsync()
    {
        if (!_interception.SystemProxyEnabled || !_interception.IsRunning)
            return false;

        var ok = await RunOffUiAsync(
            () => _interception.NudgeSystemProxy(
                stillWanted: () => _systemProxy && _interception.IsRunning),
            CancellationToken.None).ConfigureAwait(true);

        if (!_interception.SystemProxyEnabled && _systemProxy)
        {
            await MarshalToUiAsync(() =>
            {
                SetSystemProxyCore(false);
                SetOutcomeStatus(
                    FormatSystemProxyFailureStatus(true, _interception.LastSystemProxyError),
                    StatusSeverity.Error,
                    toastImportant: true);
            }, CancellationToken.None).ConfigureAwait(true);
        }

        return ok && _interception.SystemProxyEnabled;
    }

    private async Task OpenSessionRetentionAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = "Session retention requires the main window";
            return;
        }

        var saved = await AwaitCancellableAsync(SessionRetentionWindow.ShowAsync(owner, _settings, _store));
        if (!saved)
        {
            StatusText = "Session retention cancelled";
            return;
        }

        // ApplyOptions raises SessionsRemoved when the new limit evicts rows; that refreshes the count.
        _store.ApplyOptions(SessionStoreOptions.FromSettings(_settings.Current));
        StatusText = "Session retention applied";
    }


    private async Task OpenNetworkSettingsAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = "Network settings require the main window";
            return;
        }

        var window = await AwaitCancellableAsync(NetworkSettingsWindow.ShowAsync(
            owner,
            _settings,
            BindAddress,
            BindPort,
            _interception.IsRunning));
        if (!window.Saved)
        {
            StatusText = "Network settings cancelled";
            return;
        }

        InspectorNetworkSettings.ApplyTo(_interception, _settings.Current);
        RefreshCustomSettings();
        if (window.RestartCapture && _interception.IsRunning)
        {
            await StopCaptureCoreAsync("Restarting capture…");
            await StartCaptureAsync();
            return;
        }

        StatusText = _interception.IsRunning
            ? "Network settings saved. Applies the next time capture starts."
            : "Network settings saved";
    }

    private async Task OpenKeyboardShortcutsAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = "Keyboard shortcuts require the main window";
            return;
        }

        await KeyboardShortcutsWindow.ShowAsync(owner);
    }

    public bool TryHandleShortcut(ShortcutAction action)
    {
        ICommand? command = action switch
        {
            ShortcutAction.ToggleCapture => ToggleCapturingCommand,
            ShortcutAction.ClearSessions => ClearSessionsCommand,
            ShortcutAction.RemoveSelected => RemoveSelectedSessionsCommand,
            ShortcutAction.Replay => HasSingleSelectedSession ? ReplayCommand : null,
            _ => null,
        };
        if (command is null || !command.CanExecute(null))
            return false;

        command.Execute(null);
        return true;
    }

    private Task OpenRunLogAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = LanguageService.Get("runLog.needsWindow");
            return Task.CompletedTask;
        }

        RunLogWindow.Show(owner, _interception.RunLog, _settings, () => _ = OpenLoggingSettingsAsync());
        return Task.CompletedTask;
    }

    private Task OpenTimeline()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = LanguageService.Get("timeline.needsWindow");
            return Task.CompletedTask;
        }

        TimelineWindow.Show(
            owner,
            _store,
            SelectTimelineSession,
            () =>
            {
                if (_selectedSessions.Count > 0)
                {
                    return _selectedSessions.Select(s => s.Id).ToArray();
                }

                return _selected is null ? Array.Empty<long>() : new[] { _selected.Id };
            });
        return Task.CompletedTask;
    }

    private void SelectTimelineSession(long id)
    {
        var session = _store.TryGet(id);
        if (session is null)
        {
            return;
        }

        if (ReferenceEquals(SelectedSession, session))
        {
            SetSelectedSessions([session]);
            return;
        }

        _selectGridFromTimeline = true;
        SetSelectedSessions([session]);
        SelectSessionWithoutOpeningDetails(session);
    }

    /// <summary>True once after a timeline click, so the grid replaces its selection and scrolls.</summary>
    public bool ConsumeTimelineGridSelection()
    {
        var pending = _selectGridFromTimeline;
        _selectGridFromTimeline = false;
        return pending;
    }

    private async Task OpenLoggingSettingsAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            // Headless / unit tests: apply defaults path without UI.
            StatusText = "Logging settings require the main window";
            return;
        }

        var saved = await AwaitCancellableAsync(LoggingSettingsWindow.ShowAsync(
            owner,
            _settings,
            s =>
            {
                _interception.ConfigureLogging(s);
                DebugFileLogging = IsDebugFileLoggingEnabled(s);
            },
            () => _interception.CurrentLogFilePath));
        if (saved)
        {
            StatusText = BuildLoggingSavedStatus(
                _settings.Current.LoggingEnableFile,
                InspectorLogFiles.ResolveFolder(_settings.Current.LoggingFilePath),
                _interception.CurrentLogFilePath);
        }
        else
        {
            StatusText = "Logging settings cancelled";
        }
    }

    private static string BuildLoggingSavedStatus(bool fileEnabled, string folder, string? currentFile)
    {
        if (!fileEnabled)
        {
            return "Logging saved (file logging off)";
        }

        if (currentFile is not null)
        {
            return $"Logging saved: {folder} (current: {Path.GetFileName(currentFile)})";
        }

        return $"Logging saved: {folder}";
    }

    private async Task OpenExcludedHostsAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = "Excluded hosts requires the main window";
            return;
        }

        var saved = await AwaitCancellableAsync(ExcludedHostsWindow.ShowAsync(
            owner,
            _settings,
            readOnly: false,
            ApplyExclusionSettingsFromSettings,
            _interception));
        if (saved)
        {
            if (SystemProxy)
            {
                var ok = await RunOffUiAsync(
                    () => _interception.ReapplySystemProxyIfEnabled(),
                    StatusCancelToken);
                StatusText = ok
                    ? "Excluded hosts saved (applies to new connections)"
                    : "Exclusions saved; re-toggle System proxy to apply OS bypass changes";
            }
            else
            {
                StatusText = "Excluded hosts saved (applies to new connections)";
            }

            UpdateExclusionSummary();
        }
        else
        {
            StatusText = "Excluded hosts cancelled";
        }
    }

    private async Task ExcludeHostAsync()
    {
        var selected = SelectedSession;
        if (selected is null || string.IsNullOrWhiteSpace(selected.Host))
        {
            StatusText = "Select a session with a host to exclude";
            return;
        }

        var owner = TryGetMainWindow();
        if (owner is null)
        {
            StatusText = "Exclude host requires the main window";
            return;
        }

        var (saved, _) = await AwaitCancellableAsync(ExcludeHostDialog.ShowAsync(owner, _settings, selected.Host));
        if (!saved)
        {
            StatusText = "Exclude host cancelled";
            return;
        }

        ApplyExclusionSettingsFromSettings();
        UpdateExclusionSummary();
        StatusText = $"Excluded {selected.Host} — still listed, HTTPS not read";
    }

    private async Task ResetSettingsAsync()
    {
        var owner = TryGetMainWindow();
        if (!await AwaitDialogAsync(_dialogs.ConfirmResetSettingsAsync(owner)))
        {
            StatusText = "Reset settings cancelled";
            return;
        }

        _settings.ResetToFactoryDefaults();
        LoadFromSettings();
        NotifySettingsUiChanged();
        GridColumnsChanged?.Invoke(null);
        // Defaults turn Decrypt off — bounce in case Avalonia left a OneWay CheckBox ticked.
        _ = SnapDecryptHttpsUiAsync();
        StatusText =
            "Settings restored to defaults — restart Inspector so retention limits fully apply. Root CA and sessions were not changed.";
    }

    private void ApplyExclusionSettingsFromSettings()
    {
        var s = _settings.Current;
        _interception.DecryptSkipHosts = s.DecryptSkipHosts?.ToList() ?? [];
        _interception.DecryptOnlyHosts = s.DecryptOnlyHosts?.ToList() ?? [];
        _interception.SystemProxyBypassHosts = s.SystemProxyBypassHosts?.ToList() ?? [];
        _interception.ProxyLoopback = s.ProxyLoopback;
        _interception.EnableDecryptFailureBypass = s.EnableDecryptFailureBypass;
        _interception.ApplyDecryptFailureBypassSetting();
        _interception.SystemProxySettings = s;
        UpdateExclusionSummary();
    }

    private void UpdateExclusionSummary()
    {
        var learned = _interception.GetDecryptFailureBypassEntries().Count(e => e.BypassActive);
        ExclusionSummaryText = ExclusionPreview.ExclusionSummary(_settings.Current, learned);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExclusionSummaryText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasExclusionSummary)));
    }











    private SessionSnapshot? ResolveSingleCopySession()
    {
        var selection = ResolveFilterSelection();
        return selection.Count == 1 ? selection[0] : null;
    }





    public bool CanExcludeHost => CanFilterByHost;

    public string ExclusionSummaryText
    {
        get => _exclusionSummaryText;
        private set => SetField(ref _exclusionSummaryText, value);
    }

    public bool HasExclusionSummary => !string.IsNullOrEmpty(_exclusionSummaryText);

    /// <summary>True while a request is paused on a breakpoint.</summary>
    public bool HasActiveBreakpoint => Breakpoints.HasActiveHit;

    /// <summary>Compact banner for the Breakpoints pane while a hit is active.</summary>
    public string BreakpointHitBanner => Breakpoints.HasActiveHit
        ? Breakpoints.ActiveSummary
        : "";

    /// <summary>Toolbar CA trust / decrypt health pip (empty when decrypt is off).</summary>
    public string DecryptTrustHealthText
    {
        get
        {
            if (!_decryptHttps)
                return "";
            return _interception.IsRootTrusted
                ? LanguageService.Get("trust.health.trusted")
                : LanguageService.Get("trust.health.untrusted");
        }
    }

    public bool ShowDecryptTrustHealth => _decryptHttps;

    public bool IsDecryptTrustHealthy => _decryptHttps && _interception.IsRootTrusted;

    public string SelectedOpaqueHint =>
        _selected is { IsTunnel: true } && _selected.OpaqueReason != OpaqueTunnelReason.None
            ? _selected.OpaqueReasonDisplay
            : "";

    public bool ShowSelectedOpaqueHint => !string.IsNullOrEmpty(SelectedOpaqueHint);

    /// <summary>True when selection shares one non-empty process (single or multi-select).</summary>
    public bool CanFilterByProcess =>
        ShowProcessColumn && ResolveUnanimousFilterProcess() is not null;




    /// <summary>True when exactly one non-tunnel session with a URL is selected (curl/fetch).</summary>
    public bool CanCopyAsCurl
    {
        get
        {
            var session = ResolveSingleCopySession();
            return SessionRequestCodegen.CanGenerate(session);
        }
    }

    /// <summary>True when the selection (or visible grid) has rows to copy as a table.</summary>
    public bool CanCopyAsTable => HasSelectedSessions || Sessions.Count > 0;

    /// <summary>True when the Copy submenu should appear.</summary>
    public bool CanCopySessionMenu => CanCopyUrl || CanCopyAsCurl || CanCopyAsTable;

    /// <summary>True when one selected session can be saved as raw HTTP text.</summary>
    public bool CanSaveRawHttp => HasSingleSelectedSession;


    /// <summary>Last Session Diff text (Inspect Diff tab / probe).</summary>
    public string SessionDiffText
    {
        get => _sessionDiffText;
        private set
        {
            if (SetField(ref _sessionDiffText, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanShowSessionDiffTab)));
            }
        }
    }

    /// <summary>Show Inspect Diff tab after a Session Diff has been computed.</summary>
    public bool CanShowSessionDiffTab => !string.IsNullOrEmpty(SessionDiffText);
















    private Task ApplyEditBodyAsync()
    {
        if (_selected?.ResponseBodyCapture == BodyCaptureState.Streaming
            || _selected?.ResponseBodyStreamOpen == true
            || _selected?.IsServerSentEvents == true)
        {
            SetGuardStatus("Cannot edit a streaming body");
            return Task.CompletedTask;
        }

        if (!string.IsNullOrEmpty(BreakpointEditBody)
            && BreakpointEditBody.Length > InspectorBodyLimits.MaxInlineToolBodyChars)
        {
            SetOutcomeStatus(
                $"Breakpoint body is large ({SessionDisplayFormat.FormatByteSize(BreakpointEditBody.Length)}); applying anyway",
                StatusSeverity.Warning);
        }

        Breakpoints.EditBody(BreakpointEditBody);
        StatusText = "Breakpoint body edit applied (Continue to send)";
        return Task.CompletedTask;
    }

    public ObservableCollection<SessionSnapshot> Sessions { get; }
    public BreakpointViewModel Breakpoints { get; }
    public AutoResponderViewModel AutoResponder { get; }
    public MapRemoteViewModel MapRemote { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand SetUpdateChannelStableCommand { get; }
    public ICommand SetUpdateChannelBetaCommand { get; }
    public ICommand SetThemeLightCommand { get; }
    public ICommand SetThemeDarkCommand { get; }
    public ICommand SetThemeAutomaticCommand { get; }
    public ICommand SetTimeDisplayLocalCommand { get; }
    public ICommand SetTimeDisplayUtcCommand { get; }
    public ICommand ToggleCheckForUpdatesOnStartupCommand { get; }
    public ICommand ExportHarCommand { get; }
    public ICommand ExportSelectedHarCommand { get; }
    public ICommand ImportHarCommand { get; }
    public ICommand ExportArchiveCommand { get; }
    public ICommand ExportSelectedArchiveCommand { get; }
    public ICommand ImportArchiveCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand StartCaptureCommand { get; }
    public ICommand StopCaptureCommand { get; }
    public ICommand ToggleInterceptCommand { get; }
    public ICommand ToggleCapturingCommand { get; }
    public ICommand ToggleAutoStartCaptureCommand { get; }
    public ICommand ToggleAutoSystemProxyOnStartCommand { get; }
    public ICommand ToggleDecryptHttpsCommand { get; }
    public ICommand ToggleDisableCachingCommand { get; }
    public ICommand ToggleForceUncompressedCommand { get; }
    public ICommand ToggleIgnoreServerCertificateErrorsCommand { get; }
    public ICommand ToggleAddViaHeaderCommand { get; }
    public ICommand ToggleProxyLocalhostCommand { get; }
    public ICommand ClearSessionsCommand { get; }
    public ICommand RemoveSelectedSessionsCommand { get; }
    public ICommand KeepOnlySelectedCommand { get; }
    public ICommand RemoveMatchingFilterCommand { get; }
    public ICommand ToggleSystemProxyCommand { get; }
    public ICommand InstallCaCommand { get; }
    public ICommand TrustFirefoxCaCommand { get; }
    public ICommand UntrustCaCommand { get; }
    public ICommand RotateCaCommand { get; }
    public ICommand RemoveOldRootCasCommand { get; }
    public ICommand ExportCaCommand { get; }
    public ICommand DeviceCaSetupCommand { get; }
    public ICommand OpenLoopbackExemptCommand { get; }
    public ICommand OpenSessionRetentionCommand { get; }

    /// <summary>Show or hide one sessions-grid column; the parameter is its catalog key.</summary>
    public ICommand ToggleGridColumnCommand { get; }

    /// <summary>Restore the default columns (visibility, order, widths, sort).</summary>
    public ICommand ResetGridColumnsCommand { get; }
    public ICommand OpenLoggingSettingsCommand { get; }

    public ICommand OpenRunLogCommand { get; }
    public ICommand OpenTimelineCommand { get; }
    public ICommand OpenNetworkSettingsCommand { get; }
    public ICommand OpenAboutCommand { get; }
    public ICommand OpenKeyboardShortcutsCommand { get; }

    /// <summary>Linux only: remove the app, its trust entry and its launchers.</summary>
    public ICommand UninstallCommand { get; }

    /// <summary>Drives menu items that only make sense on Linux.</summary>
    /// <remarks>
    /// Read by an Avalonia <c>{Binding IsLinuxHost}</c>, which needs an instance property; the
    /// binding engine does not read a static one.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "Data-bound from MainWindow.axaml; Avalonia bindings are instance members.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Minor Code Smell",
        "S2325:Methods and properties that don't access instance data should be static",
        Justification = "Data-bound from MainWindow.axaml; Avalonia bindings are instance members.")]
    public bool IsLinuxHost => OperatingSystem.IsLinux();
    public ICommand OpenDocumentationCommand { get; }
    public ICommand OpenReportIssueCommand { get; }
    public ICommand OpenHttpsDecryptHostsCommand { get; }
    public ICommand ExcludeHostCommand { get; }
    public ICommand OpenExclusionSummaryCommand { get; }
    public ICommand ResetSettingsCommand { get; }
    public ICommand ToggleAlwaysOnTopCommand { get; }
    public ICommand ResetCustomSettingsCommand { get; }
    public ICommand ReplayCommand { get; }
    public ICommand LoadFromSelectedCommand { get; }
    public ICommand LoadIntoComposerCommand { get; }
    public ICommand CopyUrlCommand { get; }
    public ICommand CopyAsCurlCommand { get; }
    public ICommand CopyAsFetchCommand { get; }
    public ICommand CopyAsPowerShellCommand { get; }
    public ICommand CopyAsPythonCommand { get; }
    public ICommand CopyAsTableCommand { get; }
    public ICommand SaveRawHttpCommand { get; }
    public ICommand DiffSessionsCommand { get; }
    public ICommand FilterByHostCommand { get; }
    public ICommand FilterByStatusCommand { get; }
    public ICommand SetMarkCommand { get; }
    public ICommand CommentCommand { get; }
    public ICommand FindRelatedCommand { get; }
    public ICommand HideHostCommand { get; }
    public ICommand FilterByProcessCommand { get; }
    public ICommand HideProcessCommand { get; }
    public ICommand SendComposerCommand { get; }
    public ICommand AddAutoResponderRuleCommand { get; }
    public ICommand DeleteAutoResponderRuleCommand { get; }
    public ICommand UpdateAutoResponderRuleCommand { get; }
    public ICommand BrowseAutoResponderLocalFileCommand { get; }
    public ICommand FillGraphQlFromSelectedCommand { get; }
    public ICommand AddMapRemoteRuleCommand { get; }
    public ICommand DeleteMapRemoteRuleCommand { get; }
    public ICommand UpdateMapRemoteRuleCommand { get; }
    public ICommand ContinueBreakpointCommand { get; }
    public ICommand AbortBreakpointCommand { get; }
    public ICommand ApplyEditBodyCommand { get; }
    public ICommand ToggleDebugLoggingCommand { get; }
    public ICommand CloseSessionDetailsCommand { get; }
    public ICommand TogglePaneNavInspectCommand { get; }
    public ICommand TogglePaneNavComposerCommand { get; }
    public ICommand TogglePaneNavBreakpointsCommand { get; }
    public ICommand TogglePaneNavAutoResponderCommand { get; }
    public ICommand TogglePaneNavScriptsCommand { get; }
    public ICommand TogglePaneNavMapRemoteCommand { get; }
    public ICommand OpenToolsComposerCommand { get; }
    public ICommand OpenToolsBreakpointsCommand { get; }
    public ICommand OpenToolsAutoResponderCommand { get; }
    public ICommand OpenToolsScriptsCommand { get; }
    public ICommand OpenToolsMapRemoteCommand { get; }
    public ICommand ClearFiltersCommand { get; }
    public ICommand OpenFiltersCommand { get; }
    public ICommand RemoveHiddenHostCommand { get; }
    public ICommand RemoveHiddenProcessCommand { get; }

    public string BindAddress
    {
        get => _bindAddress;
        set => SetField(ref _bindAddress, value);
    }

    public int BindPort
    {
        get => _bindPort;
        set
        {
            SetField(ref _bindPort, value);
            if (!TryParseBindPort(_bindPortText, out var represented) || represented != value)
            {
                _bindPortText = FormatBindPortText(value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindPortText)));
                NotifyBindPortErrors();
            }
        }
    }

    /// <summary>Toolbar port box. Empty or <c>*</c> is an OS-chosen port; keep this a string so typing is not an int conversion error.</summary>
    public string BindPortText
    {
        get => _bindPortText;
        set
        {
            var text = value ?? string.Empty;
            if (!SetField(ref _bindPortText, text))
            {
                return;
            }

            if (TryParseBindPort(text, out var port))
            {
                _bindPort = port;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindPort)));
            }

            NotifyBindPortErrors();
        }
    }

    public bool HasErrors =>
        !TryParseBindPort(_bindPortText, out _) ||
        !TryParseHttpStatus(_autoResponderStatusText, out _);

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public IEnumerable GetErrors(string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return ConcatErrors(BindPortErrors(), AutoResponderStatusErrors());
        }

        if (propertyName == nameof(BindPortText))
        {
            return BindPortErrors();
        }

        if (propertyName == nameof(AutoResponderStatusText))
        {
            return AutoResponderStatusErrors();
        }

        return Array.Empty<object>();
    }

    private object[] BindPortErrors() =>
        TryParseBindPort(_bindPortText, out _)
            ? Array.Empty<object>()
            : new object[] { InvalidBindPortMessage(_bindPortText) };

    private object[] AutoResponderStatusErrors() =>
        TryParseHttpStatus(_autoResponderStatusText, out _)
            ? Array.Empty<object>()
            : new object[] { InvalidHttpStatusMessage(_autoResponderStatusText) };

    private static IEnumerable ConcatErrors(IEnumerable first, IEnumerable second)
    {
        foreach (var item in first)
        {
            yield return item;
        }

        foreach (var item in second)
        {
            yield return item;
        }
    }

    private void NotifyBindPortErrors() =>
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(nameof(BindPortText)));

    private void NotifyAutoResponderStatusErrors() =>
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(nameof(AutoResponderStatusText)));

    /// <summary>Bind address/port are start-time config; editable only while the proxy is stopped.</summary>
    public bool BindFieldsEnabled => !_interception.IsRunning;

    /// <summary>True while the proxy endpoint is Proxy running on (drives toolbar accent / live indicator).</summary>
    public bool IsIntercepting => _interception.IsRunning;

    /// <summary>Toolbar button label: Start or Stop proxy.</summary>
    public string InterceptToggleText
    {
        get => _interceptToggleText;
        private set => SetField(ref _interceptToggleText, value);
    }

    /// <summary>Compact live endpoint label (toolbar / status); distinct from transient <see cref="StatusText"/>.</summary>
    public string EndpointStatusText
    {
        get => _endpointStatusText;
        private set => SetField(ref _endpointStatusText, value);
    }

    public bool BreakpointOnResponse
    {
        get => _breakpointOnResponse;
        set
        {
            if (SetField(ref _breakpointOnResponse, value))
            {
                _interception.BreakpointOnResponse = value;
                PersistSettings();
            }
        }
    }

    public string BreakpointEditBody
    {
        get => _breakpointEditBody;
        set => SetField(ref _breakpointEditBody, value);
    }

    public string? ScriptOnRequest
    {
        get => _scriptOnRequest;
        set
        {
            if (SetField(ref _scriptOnRequest, value))
            {
                _interception.ScriptOnRequest = value;
                if (value is { Length: > InspectorBodyLimits.MaxScriptChars })
                {
                    SetOutcomeStatus(
                        $"On-request script is large ({SessionDisplayFormat.FormatByteSize(value.Length)})",
                        StatusSeverity.Warning);
                }
            }
        }
    }

    public string? ScriptOnResponse
    {
        get => _scriptOnResponse;
        set
        {
            if (SetField(ref _scriptOnResponse, value))
            {
                _interception.ScriptOnResponse = value;
                if (value is { Length: > InspectorBodyLimits.MaxScriptChars })
                {
                    SetOutcomeStatus(
                        $"On-response script is large ({SessionDisplayFormat.FormatByteSize(value.Length)})",
                        StatusSeverity.Warning);
                }
            }
        }
    }

    public string ComposerMethod
    {
        get => _composerMethod;
        set => SetField(ref _composerMethod, value);
    }

    public string ComposerUrl
    {
        get => _composerUrl;
        set => SetField(ref _composerUrl, value);
    }

    public string ComposerHeaders
    {
        get => _composerHeaders;
        set => SetField(ref _composerHeaders, value);
    }

    public string ComposerBody
    {
        get => _composerBody;
        set => SetField(ref _composerBody, value);
    }

    public string AutoResponderMatch
    {
        get => _autoResponderMatch;
        set => SetField(ref _autoResponderMatch, value);
    }

    public string AutoResponderBody
    {
        get => _autoResponderBody;
        set => SetField(ref _autoResponderBody, value);
    }

    public string AutoResponderContentType
    {
        get => _autoResponderContentType;
        set => SetField(ref _autoResponderContentType, value);
    }

    /// <summary>Optional Map Local file path; when set, response body is read from disk.</summary>
    public string AutoResponderLocalFilePath
    {
        get => _autoResponderLocalFilePath;
        set => SetField(ref _autoResponderLocalFilePath, value);
    }

    public string MapRemoteMatch
    {
        get => _mapRemoteMatch;
        set => SetField(ref _mapRemoteMatch, value);
    }

    public string MapRemoteTarget
    {
        get => _mapRemoteTarget;
        set => SetField(ref _mapRemoteTarget, value);
    }

    public string MapRemoteGraphQlOperation
    {
        get => _mapRemoteGraphQlOperation;
        set => SetField(ref _mapRemoteGraphQlOperation, value);
    }

    public string AutoResponderGraphQlOperation
    {
        get => _autoResponderGraphQlOperation;
        set => SetField(ref _autoResponderGraphQlOperation, value);
    }

    public int AutoResponderStatus
    {
        get => _autoResponderStatus;
        set
        {
            SetField(ref _autoResponderStatus, value);
            if (!TryParseHttpStatus(_autoResponderStatusText, out var represented) || represented != value)
            {
                _autoResponderStatusText = FormatHttpStatusText(value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoResponderStatusText)));
                NotifyAutoResponderStatusErrors();
            }
        }
    }

    /// <summary>AutoResponder status box. Empty means 200; keep this a string so typing is not an int conversion error.</summary>
    public string AutoResponderStatusText
    {
        get => _autoResponderStatusText;
        set
        {
            var text = value ?? string.Empty;
            if (!SetField(ref _autoResponderStatusText, text))
            {
                return;
            }

            if (TryParseHttpStatus(text, out var status))
            {
                _autoResponderStatus = status;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoResponderStatus)));
            }

            NotifyAutoResponderStatusErrors();
        }
    }

    public string PlusPanelsSummary
    {
        get => _plusPanelsSummary;
        set => SetField(ref _plusPanelsSummary, value);
    }

    public bool Capturing
    {
        get => _capturing;
        set
        {
            if (!SetField(ref _capturing, value))
            {
                return;
            }

            _interception.Capturing = value;
            StatusText = value ? "Capturing on" : "Capturing paused (proxy still listening)";
        }
    }

    public bool SystemProxy
    {
        get => _systemProxy;
        set // NOSONAR S4275 -- fail paths leave _systemProxy unchanged and re-raise PropertyChanged to snap the checkbox back
        {
            if (_systemProxy == value)
            {
                return;
            }

            if (value)
            {
                if (!_interception.IsRunning)
                {
                    SetGuardStatus("Start the proxy before enabling system proxy");
                    _ = SnapSystemProxyUiAsync();
                    return;
                }

                // Optimistic check; WinINET runs off the UI thread (same hang risk as Stop).
                SetSystemProxyCore(true);
                SetStatus("Enabling system proxy…", StatusSeverity.Busy);
                _ = ApplySystemProxyAsync(enable: true);
                return;
            }

            SetSystemProxyCore(false);
            // Always schedule restore when the proxy is up — SystemProxyEnabled may still be false
            // while an optimistic enable is in flight; generation + lock cancel the enable safely.
            if (_interception.IsRunning)
            {
                SetStatus("Restoring system proxy…", StatusSeverity.Busy);
                _ = ApplySystemProxyAsync(enable: false);
                return;
            }

            SetOutcomeStatus(SystemProxyRestoredStatus, StatusSeverity.Success);
            _ = SnapSystemProxyUiAsync();
        }
    }

    private void SetSystemProxyCore(bool enabled)
    {
        if (_systemProxy == enabled)
        {
            SyncToggleVisual?.Invoke(nameof(SystemProxy), enabled);
            return;
        }

        _systemProxy = enabled;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SystemProxy)));
        SyncToggleVisual?.Invoke(nameof(SystemProxy), enabled);
    }

    /// <summary>
    /// Avalonia 11.2 OneWay + ToggleButton: after a local click, same-value PropertyChanged is
    /// ignored. Snap via SetCurrentValue — never flip the backing field (MenuItem Command can
    /// fire and toggle DecryptHttps back on).
    /// </summary>
    private Task SnapProxyLoopbackUiAsync() =>
        BounceBoolBindingAsync(
            get: () => _interception.ProxyLoopback,
            propertyName: nameof(ProxyLoopback));

    private Task SnapSystemProxyUiAsync() =>
        BounceBoolBindingAsync(
            get: () => _systemProxy,
            propertyName: nameof(SystemProxy));

    private Task SnapDecryptHttpsUiAsync() =>
        BounceBoolBindingAsync(
            get: () => _decryptHttps,
            propertyName: nameof(DecryptHttps));

    private async Task BounceBoolBindingAsync(Func<bool> get, string propertyName)
    {
        void Bounce()
        {
            var actual = get();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            SyncToggleVisual?.Invoke(propertyName, actual);
        }

        // Unit tests / no Avalonia app — bounce inline.
        if (Application.Current is null)
        {
            Bounce();
            return;
        }

        try
        {
            // Defer past ToggleButton.OnClick. Never hang if the dispatcher is not pumping
            // (headless tests, or a stuck UI thread during CryptUI).
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Bounce();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, DispatcherPriority.Background);

            var finished = await Task.WhenAny(tcs.Task, Task.Delay(250, CancellationToken.None)).ConfigureAwait(true);
            if (finished != tcs.Task)
            {
                Bounce();
                return;
            }

            await tcs.Task.ConfigureAwait(true);
        }
        catch
        {
            Bounce();
        }
    }

    /// <summary>
    /// Applies or restores WinINET / OS system proxy off the UI thread. Reverts the checkbox on failure.
    /// Last-write-wins via generation counter when the user toggles quickly or Stop invalidates applies.
    /// </summary>
    private async Task ApplySystemProxyAsync(bool enable)
    {
        var generation = Interlocked.Increment(ref _systemProxyApplyGeneration);
        using var scope = InspectorUxTrace.Scope("ApplySystemProxy", $"enable={enable} gen={generation}");
        try
        {
            var ok = await RunOffUiAsync(
                () => _interception.SetSystemProxy(
                    enable,
                    enable ? _settings.Current : null,
                    stillWanted: () => generation == Volatile.Read(ref _systemProxyApplyGeneration)),
                StatusCancelToken).ConfigureAwait(false);

            if (generation != Volatile.Read(ref _systemProxyApplyGeneration))
            {
                return;
            }

            await MarshalToUiAsync(
                () => ApplySystemProxyUiResult(enable, ok, generation),
                StatusCancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // status revert / shutdown
        }
    }

    private void ApplySystemProxyUiResult(bool enable, bool ok, int generation)
    {
        if (generation != Volatile.Read(ref _systemProxyApplyGeneration))
        {
            return;
        }

        if (ok)
        {
            // Stop / uncheck may have cleared the UI intent while WinINET still reported success.
            if (enable && (!_systemProxy || !_interception.IsRunning))
            {
                return;
            }

            if (enable)
            {
                SetOutcomeStatus(
                    SystemProxyEnabledStatusMessage(),
                    StatusSeverity.Success);
            }
            else if (_pendingSystemProxyRollbackReason is { } reason)
            {
                // A rollback because the window never painted must say so, not "restored".
                _pendingSystemProxyRollbackReason = null;
                SetOutcomeStatus(reason, StatusSeverity.Warning);
            }
            else
            {
                SetOutcomeStatus(SystemProxyRestoredStatus, StatusSeverity.Success);
            }

            return;
        }

        // Cancelled by stillWanted (superseded) — do not treat as user-visible failure.
        if (string.IsNullOrEmpty(_interception.LastSystemProxyError))
        {
            return;
        }

        // Revert optimistic checkbox to match OS state.
        SetSystemProxyCore(!enable);
        _ = SnapSystemProxyUiAsync();
        SetOutcomeStatus(
            FormatSystemProxyFailureStatus(enable, _interception.LastSystemProxyError),
            StatusSeverity.Error,
            toastImportant: true);
    }

    private static string FormatSystemProxyFailureStatus(bool enable, string? detail)
    {
        if (enable)
        {
            return string.IsNullOrWhiteSpace(detail)
                ? "Failed to enable system proxy (permissions, cancelled admin prompt, or unsupported desktop environment)"
                : "Failed to enable system proxy: " + Truncate(detail, 180);
        }

        return string.IsNullOrWhiteSpace(detail)
            ? "Failed to restore system proxy settings"
            : "Failed to restore system proxy: " + Truncate(detail, 180);
    }

    /// <summary>When true, localhost uses the system proxy (WinINET &lt;-loopback&gt; / Unix NO_PROXY parity).</summary>
    public bool ProxyLoopback
    {
        get => _interception.ProxyLoopback;
        set
        {
            if (_interception.ProxyLoopback == value)
            {
                return;
            }

            _interception.ProxyLoopback = value;
            PersistSettings();
            _interception.SystemProxySettings = _settings.Current;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProxyLoopback)));

            if (!SystemProxy)
            {
                StatusText = value
                    ? "Capture local traffic on — localhost uses the system proxy"
                    : "Capture local traffic off — localhost skips the system proxy";
                return;
            }

            // Optimistic UI; re-apply WinINET off the dispatcher.
            StatusText = value
                ? "Capture local traffic on — applying…"
                : "Capture local traffic off — applying…";
            var generation = Interlocked.Increment(ref _proxyLoopbackApplyGeneration);
            _ = ReapplySystemProxyAfterLoopbackChangeAsync(value, generation);
        }
    }

    private async Task ReapplySystemProxyAfterLoopbackChangeAsync(bool loopbackDesired, int generation)
    {
        try
        {
            var ok = await RunOffUiAsync(
                () => _interception.ReapplySystemProxyIfEnabled(),
                StatusCancelToken).ConfigureAwait(false);

            if (generation != Volatile.Read(ref _proxyLoopbackApplyGeneration))
            {
                return;
            }

            await MarshalToUiAsync(() =>
            {
                if (generation != Volatile.Read(ref _proxyLoopbackApplyGeneration))
                {
                    return;
                }

                if (!ok)
                {
                    // Revert optimistic checkbox + model so OneWay targets match reality.
                    _interception.ProxyLoopback = !loopbackDesired;
                    PersistSettings();
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProxyLoopback)));
                    _ = SnapProxyLoopbackUiAsync();
                    SetOutcomeStatus(
                        "Capture local traffic apply failed - checkbox restored",
                        StatusSeverity.Error,
                        toastImportant: true);
                    return;
                }

                StatusText = loopbackDesired
                    ? "Capture local traffic on — localhost uses the system proxy"
                    : "Capture local traffic off — localhost skips the system proxy";
            }, StatusCancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // status revert / shutdown
        }
    }

    public string ProxyLocalhostTip
    {
        get
        {
            // Touch instance state so Avalonia {Binding} + PropertyChanged stay valid (CA1822 / S2325).
            _ = _settings;
            return OsTrustUxCopy.ProxyLocalhostTip();
        }
    }

    public bool AutoStartCapture
    {
        get => _autoStartCapture;
        set
        {
            if (SetField(ref _autoStartCapture, value))
            {
                PersistSettings();
            }
        }
    }

    public bool AutoSystemProxyOnStart
    {
        get => _autoSystemProxyOnStart;
        set
        {
            if (SetField(ref _autoSystemProxyOnStart, value))
            {
                PersistSettings();
            }
        }
    }

    public bool UpdateChannelIsBeta
    {
        get => _settings.Current.UpdateChannel.Equals("Beta", StringComparison.OrdinalIgnoreCase);
        set
        {
            var next = value ? "Beta" : "Stable";
            if (string.Equals(_settings.Current.UpdateChannel, next, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _settings.Current.UpdateChannel = next;
            PersistSettings();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateChannelIsBeta)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateChannelIsStable)));
        }
    }

    public bool UpdateChannelIsStable
    {
        get => !UpdateChannelIsBeta;
        set
        {
            if (value)
            {
                UpdateChannelIsBeta = false;
            }
        }
    }

    public bool ThemeModeIsLight => _settings.Current.ThemeMode == ThemeMode.Light;

    public bool ThemeModeIsDark => _settings.Current.ThemeMode == ThemeMode.Dark;

    public bool ThemeModeIsAutomatic => _settings.Current.ThemeMode == ThemeMode.Automatic;

    public bool TimeDisplayIsLocal => _settings.Current.TimeDisplay == InspectorClock.Local;

    public bool TimeDisplayIsUtc => _settings.Current.TimeDisplay == InspectorClock.Utc;

    /// <summary><c>auto</c> or a shipped culture name. Radios bind this; it is not the resolved catalog.</summary>
    public string UiLanguage =>
        string.IsNullOrWhiteSpace(_settings.Current.UiLanguage)
            ? LanguageService.AutomaticSetting
            : _settings.Current.UiLanguage;

    public ICommand SetUiLanguageCommand { get; }

    public bool CheckForUpdatesOnStartup
    {
        get => _settings.Current.CheckForUpdatesOnStartup;
        set
        {
            if (_settings.Current.CheckForUpdatesOnStartup == value)
            {
                return;
            }

            _settings.Current.CheckForUpdatesOnStartup = value;
            PersistSettings();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckForUpdatesOnStartup)));
        }
    }

    /// <summary>When true, file logging is on at Debug level.</summary>
    public bool DebugFileLogging
    {
        get => _debugFileLogging;
        private set => SetField(ref _debugFileLogging, value);
    }

    /// <summary>When true, MITM decrypts HTTPS; when false, tunnels stay CONNECT.</summary>
    public bool DecryptHttps
    {
        get => _decryptHttps;
        set // NOSONAR S4275 -- true path updates _decryptHttps via SetDecryptHttpsCore after async trust flow
        {
            if (_decryptHttps == value)
            {
                return;
            }

            if (!value)
            {
                // Last-write-wins: invalidate in-flight enable / background re-verify.
                Interlocked.Increment(ref _decryptEnableGeneration);
                Interlocked.Increment(ref _decryptTrustVerifyGeneration);
                _decryptHttpsBusy = false;
                SetDecryptHttpsCore(false);
                StatusText = "Decrypt HTTPS off — HTTPS shown as encrypted tunnels (not decrypted)";
                return;
            }

                        if (_trustCommandBusy || _decryptHttpsBusy)
            {
                // ToggleButton already flipped the CheckBox locally - snap back.
                _ = SnapDecryptHttpsUiAsync();
                if (_trustCommandBusy)
                    SetGuardStatus("Another certificate action is already in progress");
                return;
            }

            // Already capturing + trusted: optimistic check + MITM (no store Find on UI thread).
            // macOS: require live SSL policy verify — IsRootTrusted alone can lag Keychain.
            if (_interception.IsRunning && _interception.IsRootTrusted)
            {
                if (OperatingSystem.IsMacOS() && !_interception.VerifyOsUserSslTrust())
                {
                    _ = SnapDecryptHttpsUiAsync();
                    var enableGenerationMac = Interlocked.Increment(ref _decryptEnableGeneration);
                    _ = EnableDecryptHttpsAsync(enableGenerationMac);
                    return;
                }

                SetDecryptHttpsCore(true);
                SetOutcomeStatus("Decrypting HTTPS", StatusSeverity.Success, toastImportant: true);
                MaybeToastSafariRelaunchAfterDecrypt();
                _ = ReverifyDecryptTrustInBackgroundAsync();
                _ = VerifyDecryptProbeInBackgroundAsync();
                return;
            }

            var enableGeneration = Interlocked.Increment(ref _decryptEnableGeneration);
            // CheckBox/Menu ToggleButton flips IsChecked locally; Avalonia 11.2 OneWay will not
            // accept a same-value PropertyChanged until we bounce (see SnapDecryptHttpsUiAsync).
            _ = SnapDecryptHttpsUiAsync();
            _ = EnableDecryptHttpsAsync(enableGeneration);
        }
    }

    private Task ToggleDecryptHttpsAsync()
    {
        DecryptHttps = !DecryptHttps;
        return Task.CompletedTask;
    }

    /// <summary>Session-only. Strips conditional cache headers. Not written to settings.</summary>
    public bool DisableCaching
    {
        get => _interception.DisableCaching;
        private set
        {
            if (_interception.DisableCaching == value)
                return;

            _interception.DisableCaching = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisableCaching)));
        }
    }

    /// <summary>Session-only. Sends Accept-Encoding: identity. Not written to settings.</summary>
    public bool ForceUncompressed
    {
        get => _interception.ForceUncompressed;
        private set
        {
            if (_interception.ForceUncompressed == value)
                return;

            _interception.ForceUncompressed = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ForceUncompressed)));
        }
    }

    /// <summary>When true, accept upstream TLS certs that would otherwise fail validation.</summary>
    public bool IgnoreServerCertificateErrors
    {
        get => _interception.IgnoreServerCertificateErrors;
        set
        {
            if (_interception.IgnoreServerCertificateErrors == value)
            {
                return;
            }

            _interception.IgnoreServerCertificateErrors = value;
            PersistSettings();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IgnoreServerCertificateErrors)));
            StatusText = value
                ? "Ignoring insecure server certificates"
                : "Validating server certificates";
        }
    }

    /// <summary>When true, append the default Via header on intercepted traffic.</summary>
    public bool AddViaHeader
    {
        get => _interception.AddViaHeader;
        set
        {
            if (_interception.AddViaHeader == value)
            {
                return;
            }

            _interception.AddViaHeader = value;
            PersistSettings();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AddViaHeader)));
            StatusText = value
                ? $"Via header on ({ProxyServer.DefaultViaHeaderPseudonym})"
                : "Via header off";
        }
    }

    public bool ShowLoopbackExemptMenu { get; }

    /// <summary>True when this OS can resolve local client process ids for the Process column.</summary>
    public bool ShowProcessColumn { get; }

    /// <summary>Right content pane visibility (Inspect / tools). Icon rail stays visible.</summary>
    public bool ShowSessionDetails
    {
        get => _showSessionDetails;
        set
        {
            if (SetField(ref _showSessionDetails, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SessionDetailsPaneWidth)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SessionDetailsPaneMinWidth)));
                NotifyPaneNavChrome();
            }
        }
    }

    public GridLength SessionDetailsPaneWidth =>
        _showSessionDetails ? new GridLength(_sessionDetailsWidth) : new GridLength(0);

    /// <summary>Min width for the content column when open; 0 when closed so only the rail remains.</summary>
    /// <summary>
    /// Floor for the open details column. Wide enough for Pretty, Hex, and Save request/response
    /// on one line so the checkbox label is not covered by the button.
    /// </summary>
    public double SessionDetailsPaneMinWidth => _showSessionDetails ? 360 : 0;

    public string PaneContentTitle => SelectedPaneNavIndex switch
    {
        0 => LanguageService.Get("pane.inspect"),
        1 => LanguageService.Get("pane.composer"),
        2 => LanguageService.Get("pane.breakpoints"),
        3 => LanguageService.Get("pane.autoResponder"),
        4 => LanguageService.Get("pane.scripts"),
        5 => LanguageService.Get("pane.mapRemote"),
        _ => LanguageService.Get("pane.inspect"),
    };

    public bool IsInspectRailPressed => _showSessionDetails && SelectedPaneNavIndex == 0;
    public bool IsComposerRailPressed => _showSessionDetails && SelectedPaneNavIndex == 1;
    public bool IsBreakpointsRailPressed => _showSessionDetails && SelectedPaneNavIndex == 2;
    public bool IsAutoResponderRailPressed => _showSessionDetails && SelectedPaneNavIndex == 3;
    public bool IsScriptsRailPressed => _showSessionDetails && SelectedPaneNavIndex == 4;
    public bool IsMapRemoteRailPressed => _showSessionDetails && SelectedPaneNavIndex == 5;

    public bool HasSelectedSession => _selected is not null;

    public bool ShowInspectEmpty => _selected is null;

    public bool ShowWsFramesTab
    {
        get => _showWsFramesTab;
        private set => SetField(ref _showWsFramesTab, value);
    }

    public bool ShowSseTab
    {
        get => _showSseTab;
        private set => SetField(ref _showSseTab, value);
    }

    public bool ShowProtobufTab
    {
        get => _showProtobufTab;
        private set => SetField(ref _showProtobufTab, value);
    }

    public string SelectedSseEvents
    {
        get => _selectedSseEvents;
        private set => SetField(ref _selectedSseEvents, value);
    }

    public string SelectedProtobufDecoded
    {
        get => _selectedProtobufDecoded;
        private set => SetField(ref _selectedProtobufDecoded, value);
    }

    /// <summary>Network throttle profile name applied to capture (None / Slow 3G / Fast 3G / LTE).</summary>
    public string NetworkThrottleProfile
    {
        get => _networkThrottleProfile;
        set
        {
            if (!SetField(ref _networkThrottleProfile, value ?? "None"))
            {
                return;
            }

            _interception.ThrottleProfile = NetworkThrottle.Find(_networkThrottleProfile) is { IsEnabled: true } p
                ? p
                : null;
            _settings.Current.NetworkThrottleProfile = _networkThrottleProfile;
            _settings.Save();
        }
    }

    public IReadOnlyList<string> NetworkThrottleProfileNames { get; } =
        NetworkThrottle.Profiles.Select(p => p.Name).ToArray();

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetField(ref _searchQuery, value))
            {
                ApplyFilter();
                RefreshSessionCountText();
                NotifyQuickFilterProperties();
                RefreshHiddenChips();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveSearch)));
                _removeMatchingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>True when the search box has any filter text (enables Clear filters).</summary>
    public bool HasActiveSearch => !string.IsNullOrWhiteSpace(_searchQuery);

    /// <summary>
    /// Remove-matching needs a real filter. An empty search matches every row, which would
    /// wipe the list (use Clear sessions for that).
    /// </summary>
    public bool CanRemoveMatchingFilter => HasActiveSearch && Sessions.Count > 0;

    /// <summary>Quick filter: exclude CONNECT/tunnel rows (<c>hide:tunnel</c>). The Method menu writes <c>-method:</c> instead; this remains for typed queries and tests.</summary>
    public bool HideTunnelsFilter
    {
        get => SessionSearch.ContainsToken(_searchQuery, "hide", "tunnel");
        set
        {
            if (value == HideTunnelsFilter)
            {
                return;
            }

            SearchQuery = SessionSearch.ToggleToken(_searchQuery, "hide", "tunnel");
        }
    }

    /// <summary>Quick filter: exclude image/static rows (<c>hide:image</c>).</summary>
    public bool HideImagesFilter
    {
        get => SessionSearch.ContainsToken(_searchQuery, "hide", "image");
        set
        {
            if (value == HideImagesFilter)
            {
                return;
            }

            SearchQuery = SessionSearch.ToggleToken(_searchQuery, "hide", "image");
        }
    }

    /// <summary>Quick filter: only 4xx/5xx responses (<c>is:error</c>).</summary>
    public bool ErrorsOnlyFilter
    {
        get => SessionSearch.ContainsToken(_searchQuery, "is", "error");
        set
        {
            if (value == ErrorsOnlyFilter)
            {
                return;
            }

            SearchQuery = SessionSearch.ToggleToken(_searchQuery, "is", "error");
        }
    }

    public SessionSnapshot? SelectedSession
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, value))
            {
                return;
            }

            _store.PinnedSessionId = value?.Id;

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSelectedSession)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowInspectEmpty)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedOpaqueHint)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowSelectedOpaqueHint)));
            NotifyFilterSelectionProperties();

            // Drop previous Inspect strings / preview immediately so a large prior selection
            // does not stay duplicated in the VM while the next row loads from disk.
            if (value is null)
            {
                RefreshSelectedInspectors();
                RefreshAuthInspectors();
            }
            else
            {
                SelectedRequestHeaders = "";
                SelectedResponseHeaders = "";
                SelectedRequestBody = "";
                SelectedResponseBody = "";
                SelectedFrames = "";
                SelectedSseEvents = "";
                SelectedProtobufDecoded = "";
                RequestBodyPreviewBitmap = null;
                ResponseBodyPreviewBitmap = null;
                ClearBodyInspectCache();
            }

            if (value is not null && !IsOpenSessionDetailsSuppressed)
            {
                var openingPane = !ShowSessionDetails;
                ShowSessionDetails = true;
                // Opening the pane from a closed state lands on Inspect. While a tool is
                // showing (Composer, etc.), selecting a session must not steal focus.
                if (openingPane)
                {
                    SelectedPaneNavIndex = 0;
                }
            }

            UpdateWsFramesVisibility();
            if (value is { BodiesOnDisk: true })
            {
                _ = LoadSelectedBodiesAsync(value);
            }
            else if (value is not null)
            {
                RefreshSelectedInspectors();
            }

            RefreshStatisticsIfVisible();
            if (_selectedInspectTabIndex == (int)InspectTab.Auth)
            {
                RefreshAuthInspectors();
            }
        }
    }

    public string SelectedRequestHeaders { get => _selectedRequestHeaders; set => SetField(ref _selectedRequestHeaders, value); }

    public string SelectedResponseHeaders
    {
        get => _selectedResponseHeaders;
        set
        {
            if (SetField(ref _selectedResponseHeaders, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResponseHeadersOpacity)));
            }
        }
    }

    public string SelectedRequestBody
    {
        get => _selectedRequestBody;
        set
        {
            if (SetField(ref _selectedRequestBody, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RequestBodyOpacity)));
            }
        }
    }

    public string SelectedResponseBody
    {
        get => _selectedResponseBody;
        set
        {
            if (SetField(ref _selectedResponseBody, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResponseBodyOpacity)));
            }
        }
    }

    public double ResponseHeadersOpacity => IsNoResponseText(_selectedResponseHeaders) ? 0.65 : 1;
    public double RequestBodyOpacity => _selectedRequestBody == NoRequestBodyPlaceholder ? 0.65 : 1;
    public double ResponseBodyOpacity =>
        _selectedResponseBody == NoRequestBodyPlaceholder || IsNoResponseText(_selectedResponseBody) ? 0.65 : 1;
    public string SelectedFrames { get => _selectedFrames; set => SetField(ref _selectedFrames, value); }

    /// <summary>Vertical pane nav: 0 Inspect, 1 Composer, 2 Breakpoints, 3 AutoResponder, 4 Scripts, 5 Map Remote.</summary>
    public int SelectedPaneNavIndex
    {
        get => _selectedPaneNavIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 5);
            if (!SetField(ref _selectedPaneNavIndex, clamped))
            {
                return;
            }

            if (clamped == 0)
            {
                _selectedOuterPaneIndex = 0;
            }
            else
            {
                _selectedOuterPaneIndex = 1;
                _selectedToolsTabIndex = clamped - 1;
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedOuterPaneIndex)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedToolsTabIndex)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedDetailTabIndex)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowInspectPane)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowComposerPane)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowBreakpointsPane)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAutoResponderPane)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowScriptsPane)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowMapRemotePane)));
            NotifyPaneNavChrome();
        }
    }

    public bool ShowInspectPane => SelectedPaneNavIndex == 0;
    public bool ShowComposerPane => SelectedPaneNavIndex == 1;
    public bool ShowBreakpointsPane => SelectedPaneNavIndex == 2;
    public bool ShowAutoResponderPane => SelectedPaneNavIndex == 3;
    public bool ShowScriptsPane => SelectedPaneNavIndex == 4;
    public bool ShowMapRemotePane => SelectedPaneNavIndex == 5;

    private void NotifyPaneNavChrome()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PaneContentTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsInspectRailPressed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsComposerRailPressed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBreakpointsRailPressed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAutoResponderRailPressed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsScriptsRailPressed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMapRemoteRailPressed)));
    }

    /// <summary>0 = Inspect, 1 = Tools (compatibility).</summary>
    public int SelectedOuterPaneIndex
    {
        get => _selectedOuterPaneIndex;
        set
        {
            var clamped = value <= 0 ? 0 : 1;
            if (clamped == 0)
            {
                SelectedPaneNavIndex = 0;
            }
            else if (SelectedPaneNavIndex == 0)
            {
                SelectedPaneNavIndex = 1 + Math.Clamp(_selectedToolsTabIndex, 0, 4);
            }
            else
            {
                _selectedOuterPaneIndex = 1;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedOuterPaneIndex)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedDetailTabIndex)));
            }
        }
    }

    /// <summary>Inspect tabs. See <see cref="InspectTab"/>.</summary>
    public int SelectedInspectTabIndex
    {
        get => _selectedInspectTabIndex;
        set
        {
            if (SetField(ref _selectedInspectTabIndex, value))
            {
                if (value is (int)InspectTab.Request or (int)InspectTab.Response)
                {
                    _lastCoreInspectTab = value;
                    RefreshSelectedInspectors();
                }
                else if (value == (int)InspectTab.Auth)
                {
                    RefreshAuthInspectors();
                }

                RefreshStatisticsIfVisible();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedDetailTabIndex)));
            }
        }
    }

    /// <summary>Tools tabs: 0 Composer, 1 Breakpoints, 2 AutoResponder, 3 Scripts, 4 Map Remote.</summary>
    public int SelectedToolsTabIndex
    {
        get => _selectedToolsTabIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 4);
            if (SelectedPaneNavIndex == 0)
            {
                SelectedPaneNavIndex = 1 + clamped;
                return;
            }

            if (SetField(ref _selectedToolsTabIndex, clamped))
            {
                _selectedPaneNavIndex = 1 + clamped;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedPaneNavIndex)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedDetailTabIndex)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowComposerPane)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowBreakpointsPane)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAutoResponderPane)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowScriptsPane)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowMapRemotePane)));
            }
        }
    }

    /// <summary>
    /// Compatibility index for tests: 0–<see cref="InspectTabCount"/>-1 Inspect,
    /// then Tools (Composer…Map Remote) when on tools.
    /// </summary>
    public int SelectedDetailTabIndex
    {
        get => SelectedPaneNavIndex == 0
            ? SelectedInspectTabIndex
            : InspectTabCount + (SelectedPaneNavIndex - 1);
        set
        {
            if (value < InspectTabCount)
            {
                SelectedPaneNavIndex = 0;
                SelectedInspectTabIndex = Math.Clamp(value, 0, (int)InspectTab.Statistics);
            }
            else
            {
                SelectedPaneNavIndex = 1 + Math.Clamp(value - InspectTabCount, 0, ToolsTabCount - 1);
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedDetailTabIndex)));
        }
    }

    public string StatusText
    {
        get
        {
            // Headless polls read this after SetupUnsafe. Present any export/import
            // result that was stashed while ResetForUnitTests was tearing the clock down.
            if (Volatile.Read(ref _hasDeferredUi) != 0)
            {
                FlushDeferredInspectorUi();
            }

            return _statusText;
        }
        set
        {
            if (_settingStatus)
            {
                SetField(ref _statusText, value);
                return;
            }

            // Direct assignments (toggles / guards) stay Neutral and clear busy.
            SetStatus(value, StatusSeverity.Neutral);
        }
    }

    /// <summary>Live session total; kept separate so capture traffic does not wipe command feedback.</summary>
    public string SessionCountText
    {
        get => _sessionCountText;
        private set => SetField(ref _sessionCountText, value);
    }

    /// <summary>Translated lines for network settings that differ from factory defaults.</summary>
    public IReadOnlyList<string> CustomSettingLines => _customSettingLines;

    /// <summary>Status-strip label. Empty when <see cref="HasCustomSettings"/> is false.</summary>
    public string CustomSettingsLabel => _customSettingsLabel;

    /// <summary>Same lines as the flyout, for the hover tip.</summary>
    public string CustomSettingsDetail => _customSettingsDetail;

    /// <summary>True when at least one tracked network setting differs from its default.</summary>
    public bool HasCustomSettings => _hasCustomSettings;

    private string[] _customSettingLines = [];
    private string _customSettingsLabel = "";
    private string _customSettingsDetail = "";
    private bool _hasCustomSettings;

    private void RefreshCustomSettings()
    {
        var deviations = CustomSettingsReport.ListDeviations(_settings.Current);
        _customSettingLines = deviations
            .Select(item => item.Suffix is null
                ? LanguageService.Get(item.TextKey)
                : LanguageService.Get(item.TextKey) + " " + item.Suffix)
            .ToArray();
        _customSettingsDetail = string.Join(Environment.NewLine, _customSettingLines);
        _hasCustomSettings = _customSettingLines.Length > 0;
        _customSettingsLabel = _hasCustomSettings
            ? string.Format(
                CultureInfo.InvariantCulture,
                LanguageService.Get("custom.settings"),
                _customSettingLines.Length)
            : "";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CustomSettingLines)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CustomSettingsLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CustomSettingsDetail)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasCustomSettings)));
    }

    private Task ResetCustomSettingsAsync()
    {
        var upstreamWasOn = _settings.Current.UpstreamProxyEnabled;
        var captureRunning = _interception.IsRunning;
        CustomSettingsReport.RestoreDefaults(_settings.Current);
        _settings.Save();
        InspectorNetworkSettings.ApplyTo(_interception, _settings.Current);
        RefreshCustomSettings();
        StatusText = upstreamWasOn && captureRunning
            ? LanguageService.Get("custom.upstreamNextStart")
            : LanguageService.Get("custom.resetDone");
        return Task.CompletedTask;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SessionGridLayoutDto? GetSessionGridLayout() => _settings.Current.SessionGridLayout;

    public void PersistSessionGridLayout(SessionGridLayoutDto layout)
    {
        // The grid captures widths/order/sort only; column visibility is owned here.
        layout.ColumnVisibility ??= _settings.Current.SessionGridLayout?.ColumnVisibility;
        _settings.Current.SessionGridLayout = layout;
        _settings.Save();
    }

    /// <summary>
    /// Raised after the user shows/hides a column (argument is its key) or resets the grid columns
    /// (argument is null). The window applies the change to the live grid.
    /// </summary>
    public event Action<string?>? GridColumnsChanged;

    /// <summary>Effective visibility of a sessions-grid column (saved choice, else the default).</summary>
    public bool IsGridColumnVisible(string key) => IsGridColumnVisible(key, ShowProcessColumn);

    private bool IsGridColumnVisible(string key, bool platformAvailable) =>
        SessionGridColumnCatalog.IsVisible(
            key,
            _settings.Current.SessionGridLayout?.ColumnVisibility,
            platformAvailable);

    /// <summary>Show or hide a column and persist the choice. False when the column cannot be hidden.</summary>
    public bool SetGridColumnVisible(string key, bool visible)
    {
        if (SessionGridColumnCatalog.Find(key) is not { CanHide: true } info)
        {
            return false;
        }

        var layout = _settings.Current.SessionGridLayout ??= new SessionGridLayoutDto();
        var overrides = SessionGridColumnCatalog.WithVisibility(layout.ColumnVisibility, info.Key, visible);
        layout.ColumnVisibility = overrides.Count == 0 ? null : overrides;
        _settings.Save();
        GridColumnsChanged?.Invoke(info.Key);
        return true;
    }

    /// <summary>Forget the saved columns (visibility, order, widths, sort) and restore the defaults.</summary>
    public void ResetGridColumns()
    {
        _settings.Current.SessionGridLayout = null;
        _settings.Save();
        GridColumnsChanged?.Invoke(null);
    }

    private void LoadFromSettings()
    {
        var s = _settings.Current;
        // Before any child setter that calls PersistSettings, so a reset is not copied back.
        _alwaysOnTop = s.AlwaysOnTop;
        BindAddress = s.BindAddress;
        BindPort = s.BindPort is >= 0 and <= 65535 ? s.BindPort : 8866;
        _launchAutoStartCapture = _autoStartCapture = s.AutoStartCapture;
        _launchAutoSystemProxyOnStart = _autoSystemProxyOnStart = s.AutoSystemProxyOnStart;
        _decryptHttps = s.DecryptHttps;
        _breakpointOnResponse = s.BreakpointOnResponse;
        _scriptOnRequest = s.ScriptOnRequest;
        _scriptOnResponse = s.ScriptOnResponse;
        // Apply interception flags before AutoResponder/Breakpoints mutations — those can PersistSettings.
        _interception.BreakpointOnResponse = _breakpointOnResponse;
        _interception.ScriptOnRequest = _scriptOnRequest;
        _interception.ScriptOnResponse = _scriptOnResponse;
        _interception.IgnoreServerCertificateErrors = s.IgnoreServerCertificateErrors;
        _interception.AddViaHeader = s.AddViaHeader;
        _interception.DecryptHttps = _decryptHttps;
        _interception.ProtobufDescriptorSetPath = s.ProtobufDescriptorSetPath;
        _networkThrottleProfile = string.IsNullOrWhiteSpace(s.NetworkThrottleProfile) ? "None" : s.NetworkThrottleProfile;
        _interception.ThrottleProfile = NetworkThrottle.Find(_networkThrottleProfile) is { IsEnabled: true } tp
            ? tp
            : null;
        ApplyExclusionSettingsFromSettings();
        _debugFileLogging = IsDebugFileLoggingEnabled(s);
        _interception.ConfigureLogging(s);
        InspectorNetworkSettings.ApplyTo(_interception, s);

        AutoResponder.Enabled = s.AutoResponderEnabled;
        AutoResponder.LoadFromDtos(s.AutoResponderRules);
        MapRemote.Enabled = s.MapRemoteEnabled;
        MapRemote.LoadFromDtos(s.MapRemoteRules);
        Breakpoints.Enabled = s.BreakpointEnabled;
        Breakpoints.UrlFilter = string.IsNullOrEmpty(s.BreakpointUrlFilter) ? "*" : s.BreakpointUrlFilter;
        Breakpoints.GraphQlOperationName = s.BreakpointGraphQlOperationName ?? "";
        ApplyInspectLayoutFromSettings();
        ApplyAlwaysOnTop();
        RefreshCustomSettings();
        ApplySavedTimeDisplay();
        ApplyAuthSettings();
    }

    /// <summary>Applies <see cref="AlwaysOnTop"/> to the main window only. Dialogs are left alone.</summary>
    public void ApplyAlwaysOnTop()
    {
        if (TryGetMainWindow() is { } window)
        {
            ApplyAlwaysOnTop(window);
        }
    }

    /// <summary>
    /// Applies the saved flag to <paramref name="window"/>. Call this from the main window only.
    /// Open dialogs follow the owner: macOS keeps a child at its own NSWindow level, so a topmost
    /// main window would otherwise cover every modal.
    /// </summary>
    public void ApplyAlwaysOnTop(Window window)
    {
        // SetRequested, not a bare assignment: while the window has yielded for an opened folder it is
        // already not topmost, so a bare false would raise no change and the guard would keep the old
        // intent and re-float on the next activation.
        TopmostActivationGuard.SetRequested(window, _alwaysOnTop);
        DialogTopmostSync.SyncOwnedWindows(window);
    }

    /// <summary>Keep the main window above other windows. Saved immediately.</summary>
    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            if (_alwaysOnTop == value)
            {
                return;
            }

            _alwaysOnTop = value;
            _settings.Current.AlwaysOnTop = value;
            _settings.Save();
            ApplyAlwaysOnTop();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlwaysOnTop)));
        }
    }

    private void NotifySettingsUiChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindAddress)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindPort)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindPortText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoStartCapture)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoSystemProxyOnStart)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DecryptHttps)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProxyLoopback)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IgnoreServerCertificateErrors)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AddViaHeader)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BreakpointOnResponse)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ScriptOnRequest)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ScriptOnResponse)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DebugFileLogging)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateChannelIsBeta)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateChannelIsStable)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckForUpdatesOnStartup)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeIsLight)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeIsDark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeIsAutomatic)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeDisplayIsLocal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeDisplayIsUtc)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlwaysOnTop)));
        ThemeService.ApplyThemeMode(_settings.Current.ThemeMode);
    }

    private void SetUiLanguage(string setting)
    {
        var normalized = string.IsNullOrWhiteSpace(setting)
            ? LanguageService.AutomaticSetting
            : setting;
        if (string.Equals(_settings.Current.UiLanguage, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.Current.UiLanguage = normalized;
        _settings.Save();
        LanguageService.Apply(normalized);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UiLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProxyLocalhostTip)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PaneContentTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DecryptTrustHealthText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InspectHeadersToggleTip)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RequestHeadersCaption)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResponseHeadersCaption)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BodyPrettyToolTip)));
        RefreshEndpointAndBindUi();
        RefreshSelectedInspectors();
        RefreshCustomSettings();
        RefreshStatisticsIfVisible();
    }

    private void SetThemeMode(ThemeMode mode)
    {
        if (_settings.Current.ThemeMode == mode)
        {
            return;
        }

        _settings.Current.ThemeMode = mode;
        _settings.Save();
        ThemeService.ApplyThemeMode(mode);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeIsLight)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeIsDark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeModeIsAutomatic)));
    }

    private void SetTimeDisplay(InspectorClock clock)
    {
        if (_settings.Current.TimeDisplay == clock)
        {
            return;
        }

        _settings.Current.TimeDisplay = clock;
        _settings.Save();
        ApplySavedTimeDisplay();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeDisplayIsLocal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeDisplayIsUtc)));
    }

    private void ApplySavedTimeDisplay()
    {
        if (!SessionDisplayFormat.SetClock(_settings.Current.TimeDisplay))
        {
            return;
        }

        foreach (var session in _store.Sessions)
        {
            session.NotifyTimeDisplayChanged();
        }

        RefreshSessionCountText();
    }

    /// <summary>Rebind theme-aware brushes after <see cref="Application.ActualThemeVariant"/> changes.</summary>
    public void NotifyThemeVariantChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusSeverity)));
        ThemeRefreshTick++;
    }

    private static bool IsDebugFileLoggingEnabled(InspectorSettings s) =>
        s.LoggingEnableFile &&
        string.Equals(s.LoggingMinimumLevel, "Debug", StringComparison.OrdinalIgnoreCase);

    private void PersistAutoResponder()
    {
        _settings.Current.AutoResponderEnabled = AutoResponder.Enabled;
        _settings.Current.AutoResponderRules = AutoResponder.ToDtos();
        _settings.Save();
        AutoResponder.NotifyRulesChanged();
    }

    private void PersistMapRemote()
    {
        _settings.Current.MapRemoteEnabled = MapRemote.Enabled;
        _settings.Current.MapRemoteRules = MapRemote.ToDtos();
        _settings.Save();
        MapRemote.NotifyRulesChanged();
    }

    private void PersistSettings()
    {
        var s = _settings.Current;
        s.BindAddress = BindAddress;
        s.BindPort = BindPort;
        s.AutoStartCapture = AutoStartCapture;
        s.AlwaysOnTop = AlwaysOnTop;
        s.AutoSystemProxyOnStart = AutoSystemProxyOnStart;
        s.DecryptHttps = DecryptHttps;
        s.ProxyLoopback = _interception.ProxyLoopback;
        s.IgnoreServerCertificateErrors = _interception.IgnoreServerCertificateErrors;
        s.AddViaHeader = _interception.AddViaHeader;
        s.AutoResponderEnabled = AutoResponder.Enabled;
        s.AutoResponderRules = AutoResponder.ToDtos();
        s.MapRemoteEnabled = MapRemote.Enabled;
        s.MapRemoteRules = MapRemote.ToDtos();
        s.BreakpointEnabled = Breakpoints.Enabled;
        s.BreakpointUrlFilter = Breakpoints.UrlFilter;
        s.BreakpointGraphQlOperationName = string.IsNullOrWhiteSpace(Breakpoints.GraphQlOperationName)
            ? null
            : Breakpoints.GraphQlOperationName;
        s.BreakpointOnResponse = BreakpointOnResponse;
        s.ScriptOnRequest = ScriptOnRequest;
        s.ScriptOnResponse = ScriptOnResponse;
        s.LoggingEnabled = _settings.Current.LoggingEnabled;
        s.LoggingMinimumLevel = _settings.Current.LoggingMinimumLevel;
        s.LoggingEnableFile = _settings.Current.LoggingEnableFile;
        s.LoggingFilePath = _settings.Current.LoggingFilePath;
        _settings.Save();
    }

    private Task CloseSessionDetailsAsync()
    {
        ShowSessionDetails = false;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Assign <see cref="SelectedSession"/> without opening the details pane
    /// (Composer Send, context-menu prep, filter restore).
    /// </summary>
    public void SelectSessionWithoutOpeningDetails(SessionSnapshot? snap)
    {
        using (SuppressOpenSessionDetails())
        {
            SelectedSession = snap;
        }
    }

    private bool IsOpenSessionDetailsSuppressed =>
        _suppressOpenSessionDetails || _echoSuppressDepth > 0;

    /// <summary>
    /// A pointer or key on a session row cancels filter-echo suppression so that
    /// selection still opens Inspect.
    /// </summary>
    public void NoteUserSessionSelectionGesture()
    {
        _echoSuppressTicket++;
        _echoSuppressDepth = 0;
    }

    /// <summary>
    /// Run a filter grid update without letting a selection echo open Inspect.
    /// Unit tests (no <see cref="Application.Current"/>) release before return.
    /// A live UI releases on the next dispatcher pass, after the deferred binding write.
    /// </summary>
    private void RunWithGridEchoSuppress(Action action)
    {
        _echoSuppressDepth++;
        var ticket = _echoSuppressTicket;
        try
        {
            action();
        }
        finally
        {
            void Release()
            {
                if (ticket != _echoSuppressTicket)
                {
                    return;
                }

                _echoSuppressDepth = Math.Max(0, _echoSuppressDepth - 1);
            }

            if (Application.Current is null)
            {
                Release();
            }
            else
            {
                Dispatcher.UIThread.Post(Release, DispatcherPriority.Background);
            }
        }
    }

    /// <summary>
    /// The selected row left the visible grid. Close Inspect; leave Composer and other tools open.
    /// </summary>
    private void ClearSelectionRemovedByFilter()
    {
        SelectedSession = null;
        if (SelectedPaneNavIndex == 0)
        {
            ShowSessionDetails = false;
        }
    }

    /// <summary>
    /// Suppress open-on-select for the duration of a DataGrid selection write
    /// (e.g. right-click selecting a row for a context menu).
    /// </summary>
    public IDisposable SuppressOpenSessionDetails()
    {
        _suppressOpenSessionDetails = true;
        return new OpenSessionDetailsSuppressor(this);
    }

    private sealed class OpenSessionDetailsSuppressor : IDisposable
    {
        private MainWindowViewModel? _owner;

        public OpenSessionDetailsSuppressor(MainWindowViewModel owner) => _owner = owner;

        public void Dispose()
        {
            if (_owner is null)
            {
                return;
            }

            _owner._suppressOpenSessionDetails = false;
            _owner = null;
        }
    }

    /// <summary>
    /// Icon-rail toggle: same icon while open closes content; otherwise select + open.
    /// Does not rely on SelectedIndex re-selection (SetField would no-op).
    /// </summary>
    private Task TogglePaneNavAsync(int paneNavIndex)
    {
        var clamped = Math.Clamp(paneNavIndex, 0, 5);
        if (ShowSessionDetails && SelectedPaneNavIndex == clamped)
        {
            ShowSessionDetails = false;
            return Task.CompletedTask;
        }

        SelectedPaneNavIndex = clamped;
        ShowSessionDetails = true;
        return Task.CompletedTask;
    }

    private Task OpenToolsTabAsync(int toolsTabIndex)
    {
        SelectedPaneNavIndex = 1 + Math.Clamp(toolsTabIndex, 0, 4);
        ShowSessionDetails = true;
        return Task.CompletedTask;
    }

    private void UpdateWsFramesVisibility()
    {
        ShowWsFramesTab = _selected?.IsWebSocket == true;
        ShowSseTab = _selected?.IsServerSentEvents == true ||
                     (_selected?.SseEvents?.Count > 0);
        ShowProtobufTab = _selected?.IsGrpc == true ||
                          _selected?.IsTranscoded == true ||
                          !string.IsNullOrEmpty(_selected?.ProtobufDecodedText);
        ShowAuthTab = AuthTabApplies(_selected);
        if ((!ShowWsFramesTab && SelectedInspectTabIndex == (int)InspectTab.WsFrames) ||
            (!ShowSseTab && SelectedInspectTabIndex == (int)InspectTab.Sse) ||
            (!ShowAuthTab && SelectedInspectTabIndex == (int)InspectTab.Auth) ||
            (!ShowProtobufTab && SelectedInspectTabIndex == (int)InspectTab.Protobuf))
        {
            // Contextual tab went away: return to the core tab the user was last on, not always tab 0.
            SelectedInspectTabIndex = _lastCoreInspectTab;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedDetailTabIndex)));
        }
    }

    /// <summary>
    /// True when the Auth tab has something to show: an authentication header, a proxy diagnostic, or the
    /// channel-binding suspicion the proxy raised for this session. A header-name scan is enough here; the
    /// token bytes are decoded only when the tab actually renders.
    /// </summary>
    private static bool AuthTabApplies(SessionSnapshot? selected)
    {
        if (selected is null)
        {
            return false;
        }

        if (selected.SuspectedChannelBindingMismatch || selected.AuthDiagnostics is { Count: > 0 })
        {
            return true;
        }

        return HasAuthHeader(selected.RequestHeadersText) || HasAuthHeader(selected.ResponseHeadersText);
    }

    private static bool HasAuthHeader(string? headerText) =>
        AuthTokenDecoder.EnumerateHeaders(headerText)
            .Any(header => AuthTokenDecoder.IsAuthHeaderName(header.Name));








    private string FormatBindDisplay()
    {
        var address = ParseBindAddress(BindAddress);
        return address.Equals(IPAddress.Any) ? "0.0.0.0" : BindAddress;
    }

    private Task ToggleDebugLoggingAsync()
    {
        // Kept for tests that invoke ToggleDebugLoggingCommand; opens Logging… when UI is available,
        // otherwise toggles the previous Debug-file latch in settings.
        if (TryGetMainWindow() is not null)
        {
            return OpenLoggingSettingsAsync();
        }

        var s = _settings.Current;
        var enable = !IsDebugFileLoggingEnabled(s);
        s.LoggingEnabled = true;
        s.LoggingEnableFile = enable;
        s.LoggingMinimumLevel = enable ? "Debug" : "Error";
        if (string.IsNullOrWhiteSpace(s.LoggingFilePath))
        {
            s.LoggingFilePath = InspectorLogFiles.DefaultFolder();
        }

        _interception.ConfigureLogging(s);
        _settings.Save();
        DebugFileLogging = enable;
        var folder = InspectorLogFiles.ResolveFolder(s.LoggingFilePath);
        StatusText = enable
            ? $"Debug file logging on: {folder}"
            : "Debug file logging off (Error level, file logging off)";
        return Task.CompletedTask;
    }

    private void RefreshSelectedInspectors()
    {
        if (_selected is null)
        {
            SelectedRequestHeaders = SelectedResponseHeaders = SelectedRequestBody = SelectedResponseBody = SelectedFrames = "";
            PublishHeaderCounts(null);
            RequestBodyCaptureHint = "";
            ResponseBodyCaptureHint = "";
            RequestBodyCaptureNotice = "";
            ResponseBodyCaptureNotice = "";
            RequestBodyCaptureNoticeSeverity = BodyInspectNoticeSeverity.None;
            ResponseBodyCaptureNoticeSeverity = BodyInspectNoticeSeverity.None;
            RequestBodyPreviewBitmap = null;
            ResponseBodyPreviewBitmap = null;
            ClearBodyInspectCache();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedOpaqueHint)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowSelectedOpaqueHint)));
            NotifySaveBodyCanExecute();
            return;
        }

        SelectedRequestHeaders = BuildSelectedRequestHeadersText(_selected);
        SelectedResponseHeaders = BuildSelectedResponseHeadersText(_selected);
        PublishHeaderCounts(_selected);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedOpaqueHint)));
        RefreshBodyInspector();
        SelectedFrames = InspectorDisplayText.ForTextBox(BuildSelectedFramesText(_selected));
        SelectedSseEvents = InspectorDisplayText.ForTextBox(BuildSelectedSseText(_selected));
        SelectedProtobufDecoded = InspectorDisplayText.ForTextBox(BuildSelectedProtobufText(_selected));
        // The Auth banner is cheap (structured diagnostics only) and must be right even when the Auth
        // tab is not the one on screen, so it is rebuilt with the rest of the selection text.
        UpdateAuthDiagnosticBanner(_selected);
    }

    private long _lastSelectedRefreshTicks;
    private bool _selectedRefreshPending;

    /// <summary>
    ///     Live-update refresh of the selected session. A chatty WebSocket (one update per frame) or a
    ///     streaming body would otherwise rebuild every Inspect text box on the UI thread per event;
    ///     coalesce to <see cref="InspectorBodyLimits.TeeUiCoalesceMs" /> with a trailing refresh so
    ///     the final state is always shown. Selection changes still refresh immediately, and without a
    ///     running Avalonia application (unit tests) the refresh stays synchronous.
    /// </summary>
    private void RefreshSelectedInspectorsCoalesced(SessionSnapshot snap)
    {
        if (Application.Current is null)
        {
            RefreshSelectedInspectors();
            return;
        }

        var interval = TimeSpan.FromMilliseconds(InspectorBodyLimits.TeeUiCoalesceMs);
        if (_lastSelectedRefreshTicks == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(_lastSelectedRefreshTicks) >= interval)
        {
            _lastSelectedRefreshTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            RefreshSelectedInspectors();
            return;
        }

        if (_selectedRefreshPending)
        {
            return;
        }

        _selectedRefreshPending = true;
        var remaining = interval - System.Diagnostics.Stopwatch.GetElapsedTime(_lastSelectedRefreshTicks);
        DispatcherTimer.RunOnce(
            () =>
            {
                _selectedRefreshPending = false;
                if (ReferenceEquals(SelectedSession, snap))
                {
                    _lastSelectedRefreshTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    RefreshSelectedInspectors();
                }
            },
            remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1));
    }

    private static string BuildSelectedRequestHeadersText(SessionSnapshot selected)
    {
        var sb = new StringBuilder();
        if (selected.IsTranscoded)
        {
            sb.AppendLine("=== gRPC-JSON transcoded ===");
            sb.Append("Client: ").Append(selected.ClientMethod ?? selected.Method)
                .Append(' ').AppendLine(selected.ClientPathAndQuery ?? selected.Url);
            if (!string.IsNullOrEmpty(selected.ClientContentType))
                sb.Append("Client Content-Type: ").AppendLine(selected.ClientContentType);
            sb.Append("Upstream: ").Append(selected.UpstreamMethod ?? "POST")
                .Append(' ').AppendLine(selected.UpstreamPath ?? "");
            if (!string.IsNullOrEmpty(selected.UpstreamContentType))
                sb.Append("Upstream Content-Type: ").AppendLine(selected.UpstreamContentType);
            sb.AppendLine();
        }

        sb.AppendLine(string.IsNullOrEmpty(selected.RequestHeadersText)
            ? "(empty)"
            : selected.RequestHeadersText);
        AppendNameValues(sb, "=== Cookies ===",
            SessionInspectors.ParseCookies(SessionInspectors.ParseHeaderBlock(selected.RequestHeadersText)));
        AppendNameValues(sb, "=== Query ===", SessionInspectors.ParseQuery(selected.Url));
        return sb.ToString();
    }

    private static string BuildSelectedResponseHeadersText(SessionSnapshot selected)
    {
        if (ResponseNotStarted(selected))
        {
            return NoResponseText(selected);
        }

        return string.IsNullOrEmpty(selected.ResponseHeadersText)
            ? "(empty)"
            : selected.ResponseHeadersText;
    }

    private static void AppendNameValues(
        StringBuilder sb, string heading, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
            return;
        sb.AppendLine(heading);
        foreach (var pair in values)
            sb.Append(pair.Key).Append('=').AppendLine(pair.Value);
    }

    private static string BuildSelectedFramesText(SessionSnapshot selected)
    {
        if (selected.WebSocketFrames is not { Count: > 0 } frames)
            return selected.IsWebSocket ? "(no frames parsed)" : "";

        var fb = new StringBuilder();
        foreach (var f in frames)
        {
            fb.Append('[').Append(f.Direction).Append(' ').Append(f.Opcode).Append("] ")
                .AppendLine(f.PayloadPreview);
        }

        return fb.ToString();
    }

    private static string BuildSelectedSseText(SessionSnapshot selected)
    {
        if (selected.SseEvents is not { Count: > 0 } sse)
            return selected.IsServerSentEvents ? "(no events parsed)" : "";

        var sseSb = new StringBuilder();
        foreach (var ev in sse)
        {
            sseSb.Append("event=").Append(ev.Event);
            if (!string.IsNullOrEmpty(ev.Id))
                sseSb.Append(" id=").Append(ev.Id);
            sseSb.AppendLine();
            sseSb.AppendLine(ev.Data);
            sseSb.AppendLine("---");
        }

        return sseSb.ToString();
    }

    private static string BuildSelectedProtobufText(SessionSnapshot selected)
    {
        if (!string.IsNullOrEmpty(selected.ProtobufDecodedText))
            return selected.ProtobufDecodedText;
        if (selected.IsGrpc || selected.IsTranscoded)
        {
            return ProtobufMessageDecoder.DecodeWireFormat(
                selected.UpstreamResponseBodyBytes ?? selected.UpstreamRequestBodyBytes ?? selected.ResponseBodyBytes);
        }

        return "";
    }








    private Task ExitAsync()
    {
        // Close the main window so OnClosing runs BeginBackgroundShutdown (system proxy restore).
        var window = TryGetMainWindow();
        if (window is not null)
        {
            window.Close();
            return Task.CompletedTask;
        }

        BeginBackgroundShutdown();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }

        return Task.CompletedTask;
    }

    private async Task StartCaptureAsync()
    {
        if (_startBusy || _interception.IsRunning)
        {
            return;
        }

        using var scope = InspectorUxTrace.Scope("StartCapture", $"{BindAddress}:{BindPortText}");
        InspectorUxTrace.Event("UxTrace.Path", InspectorUxTrace.LogFilePath);
        _startBusy = true;
        try
        {
            if (!TryResolveStartBind(out var address, out var port))
            {
                return;
            }

            BindPort = port;
            PersistSettings();
            _interception.BreakpointOnResponse = BreakpointOnResponse;
            _interception.ScriptOnRequest = ScriptOnRequest;
            _interception.ScriptOnResponse = ScriptOnResponse;
            _interception.IgnoreServerCertificateErrors = _settings.Current.IgnoreServerCertificateErrors;
            _interception.AddViaHeader = _settings.Current.AddViaHeader;
            _interception.DecryptHttps = _decryptHttps;
            _interception.ConfigureLogging(_settings.Current);
            InspectorNetworkSettings.ApplyTo(_interception, _settings.Current);
            SetStatus("Starting proxy…", StatusSeverity.Busy);
            var token = StatusCancelToken;
            // Listener start + first Root-store trust refresh can stall Crypt32 — keep off UI.
            // Use async Task.Run (not GetResult) to avoid sync-over-async deadlocks on a sync context.
            await Task.Run(
                async () => await _interception.StartAsync(address, port, token).ConfigureAwait(false),
                token);

            await PublishRunningCaptureAsync();
        }
        catch (ProxyListenException ex)
        {
            SetOutcomeStatus(
                ex.IsAddressInUse ? PortInUseMessage(ex.Port) : ex.Message,
                StatusSeverity.Error,
                toastImportant: true);
        }
        finally
        {
            _startBusy = false;
        }
    }

    /// <summary>
    ///     Applies the bound port and running status after the listener has started. Stays on the UI
    ///     sync context so StatusText and Capturing bind correctly.
    /// </summary>
    private async Task PublishRunningCaptureAsync()
    {
        if (_interception.BoundPort > 0)
        {
            BindPort = _interception.BoundPort;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindPort)));
        }

        Capturing = true;
        RefreshEndpointAndBindUi();

        // A completed in-app update asks for one Root-store reverify. StartAsync has now loaded the
        // root PFX, so trust is measurable. Running this before the proxy existed compared no
        // thumbprint at all, reported "not trusted", and switched Decrypt off with an error toast
        // on the first launch (and first Decrypt click) after an update.
        if (_settings.Current.PendingPostUpdateTrustCheck)
        {
            _settings.Current.PendingPostUpdateTrustCheck = false;
            _settings.Save();
            _ = ReverifyDecryptTrustInBackgroundAsync();
        }

        var showedSystemProxyGuidance = EnableSystemProxyAfterStart();

        // Upgrade / persisted Decrypt-on: trust was refreshed during StartAsync. If the current root
        // is not SSL-trusted (stale Keychain generation or stub), force Decrypt off and warn — same
        // mental model as a clean install. A false return means the start status is already final.
        if (!await ApplyStartTrustStateAsync())
        {
            return;
        }

        // Keep the system-proxy restart guidance visible; do not replace it with Ready.
        // Also do not clobber a newer status if the user already acted during start
        // (Install CA / Decrypt can finish while StartCaptureAsync is still awaiting UI marshal).
        if (!showedSystemProxyGuidance && IsStatusBusyOrStartingProxy())
        {
            SetStartedStatus();
        }
    }

    /// <summary>
    ///     The default is system proxy ON, on every OS and every session, including a remote desktop.
    ///     That default is only safe if the window actually reaches the screen: if it never paints,
    ///     the user has a machine-wide proxy and no visible control to turn it off. So enable first
    ///     (the documented behavior) and arm a one-shot check that backs the proxy out only when no
    ///     frame was presented in time. See WatchFirstFrameAsync.
    /// </summary>
    /// <returns>True when the system proxy was enabled and its restart guidance must stay visible.</returns>
    private bool EnableSystemProxyAfterStart()
    {
        var wantSystemProxy = _reenableSystemProxyOnStart || AutoSystemProxyOnStart;
        _reenableSystemProxyOnStart = false;

        var showedSystemProxyGuidance = false;
        if (wantSystemProxy && !SystemProxy)
        {
            // Optimistic SystemProxy path — WinINET applies off UI.
            SystemProxy = true;
            showedSystemProxyGuidance = SystemProxy;
        }

        if (showedSystemProxyGuidance)
        {
            _ = VerifyWindowPaintedAfterProxyEnableAsync();
        }

        return showedSystemProxyGuidance;
    }

    /// <summary>Reconciles Decrypt with the root store once StartAsync has read it.</summary>
    /// <returns>False when Decrypt was forced off, so no steady status should replace the warning.</returns>
    private async Task<bool> ApplyStartTrustStateAsync()
    {
        if (_decryptHttps && !_interception.IsRootTrusted)
        {
            await ForceDecryptHttpsOffAsync();
            SetStatus(UntrustedRootStatus(), StatusSeverity.Warning);
            return false;
        }

        // Decrypt was bound while IsRootTrusted was still false. Refresh the pip now that
        // StartAsync has read the store, or a trusted root stays labeled "CA not trusted".
        NotifyDecryptTrustHealth();

        // A later launch with Decrypt already on must still put the CA in Firefox profiles.
        // The enable click is not repeated, and Linux enterprise-roots does not see ~/.pki/nssdb.
        if (_decryptHttps && _interception.IsRootTrusted)
        {
            _interception.ScheduleFirefoxEnterpriseRootsBestEffort();
        }

        return true;
    }

    private bool IsStatusBusyOrStartingProxy() =>
        IsStatusBusy || StatusText.StartsWith("Starting proxy", StringComparison.Ordinal);

    private void SetStartedStatus()
    {
        if (_interception.IsRootCertificateExpiringSoon)
        {
            var days = Math.Max(0, (int)Math.Ceiling(_interception.RootCertificateDaysRemaining ?? 0));
            SetStatus(
                $"Root CA expires in {days} day(s). Rotate and Install CA before then.",
                StatusSeverity.Warning);
        }
        else
        {
            SetSteadyStatus(StatusReady);
        }
    }

    private string UntrustedRootStatus()
    {
        var where = $"Proxy running on {FormatBindDisplay()}:{BindPort}";
        if (_interception.IsRootCertificateExpired || _interception.RootCertificateWasReplacedDueToExpiry)
        {
            return SystemProxy
                ? where + "; system proxy on — Decrypt HTTPS off (Root CA expired; created a new one, trust it to enable Decrypt)."
                : where + " — Decrypt HTTPS off (Root CA expired; created a new one, trust it to enable Decrypt).";
        }

        return SystemProxy
            ? where + "; system proxy on — Decrypt HTTPS off (CA not trusted for this root). Install CA…"
            : where + " — Decrypt HTTPS off (CA not trusted for this root). Install CA…";
    }

    /// <summary>Parses bind address/port for start; shows error status and returns false on invalid input.</summary>
    private bool TryResolveStartBind(out IPAddress address, out int port)
    {
        address = IPAddress.Any;
        port = 0;
        try
        {
            address = ParseBindAddress(BindAddress);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            SetOutcomeStatus(InvalidBindAddressMessage(BindAddress), StatusSeverity.Error, toastImportant: true);
            return false;
        }

        try
        {
            port = ParseBindPort(BindPortText);
        }
        catch (FormatException)
        {
            SetOutcomeStatus(InvalidBindPortMessage(BindPortText), StatusSeverity.Error, toastImportant: true);
            return false;
        }

        return true;
    }

    private void RefreshEndpointAndBindUi()
    {
        EndpointStatusText = _interception.IsRunning
            ? LanguageService.Format("status.proxyRunning", $"{FormatBindDisplay()}:{BindPort}")
            : LanguageService.Get("status.proxyStopped");
        InterceptToggleText = _interception.IsRunning
            ? LanguageService.Get("menu.stopProxy")
            : LanguageService.Get("menu.startProxy");
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BindFieldsEnabled)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIntercepting)));
    }

    private static IPAddress ParseBindAddress(string bindAddress)
    {
        var host = (bindAddress ?? string.Empty).Trim();
        if (host.Length == 0 || host is "0.0.0.0" or "*")
        {
            return IPAddress.Any;
        }

        if (host == "127.0.0.1" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        return IPAddress.Parse(host);
    }

    internal static string InvalidBindAddressMessage(string bindAddress) =>
        $"Invalid bind address '{bindAddress}'. Use 127.0.0.1 or localhost for this PC only, or 0.0.0.0 or * for all network adapters.";

    internal static bool TryParseBindPort(string? text, out int port)
    {
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0 || raw == "*")
        {
            port = 0;
            return true;
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 0 and <= 65535)
        {
            port = parsed;
            return true;
        }

        port = 0;
        return false;
    }

    internal static int ParseBindPort(string text)
    {
        if (TryParseBindPort(text, out var port))
        {
            return port;
        }

        throw new FormatException(InvalidBindPortMessage(text));
    }

    internal static string FormatBindPortText(int port) =>
        port == 0 ? "*" : port.ToString(CultureInfo.InvariantCulture);

    internal static string InvalidBindPortMessage(string text) =>
        $"Invalid port '{text}'. Use 1–65535, or * (or empty) for an OS-chosen port.";

    internal static string PortInUseMessage(int port) =>
        $"Port {port} is already in use. Pick another port, or enter * for a free port, then start again.";

    internal static bool TryParseHttpStatus(string? text, out int status)
    {
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            status = 200;
            return true;
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 100 and <= 599)
        {
            status = parsed;
            return true;
        }

        status = 0;
        return false;
    }

    internal static string FormatHttpStatusText(int status) =>
        status.ToString(CultureInfo.InvariantCulture);

    internal static string InvalidHttpStatusMessage(string text) =>
        $"Invalid status '{text}'. Use an HTTP status 100–599, or leave empty for 200.";




    private static string? TryHost(string url)
    {
        try
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : null;
        }
        catch
        {
            return null;
        }
    }








    private static string DescribePanel(object panel)
    {
        var type = panel.GetType();
        var title = type.GetProperty("Title")?.GetValue(panel)?.ToString();
        var desc = type.GetProperty("Description")?.GetValue(panel)?.ToString();
        return string.IsNullOrEmpty(title) ? type.Name : $"{title}: {desc}";
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    private RelayCommand Cmd(Func<Task> execute, Func<bool>? canExecute = null) =>
        new(execute, canExecute, ReportActionFailure);

    private ParameterRelayCommand CmdWithParameter(Func<object?, Task> execute, Func<object?, bool>? canExecute = null) =>
        new(execute, canExecute, ReportActionFailure);

    internal void ReportActionFailure(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return;
        }

        SetOutcomeStatus(
            "Action failed: " + Truncate(ex.Message, 160),
            StatusSeverity.Error,
            toastImportant: true);
    }

    private static string SystemProxyEnabledStatusMessage()
    {
        if (OperatingSystem.IsMacOS())
            return "System proxy enabled. Restart Firefox if it was already open so it picks up the proxy.";

        if (OperatingSystem.IsLinux())
            return "System proxy enabled. New connections use the system proxy. Restart a browser only if it was already open and does not switch.";

        return "System proxy enabled";
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    /// <summary>Tests supply the owner window without making it the process main window.</summary>
    internal static Func<Window?>? MainWindowForTests { get; set; }

    private static Window? TryGetMainWindow()
    {
        if (MainWindowForTests is { } probe)
            return probe();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }

        return null;
    }
}


/// <summary>Command that passes <c>CommandParameter</c> through (menu items sharing one command).</summary>
internal sealed class ParameterRelayCommand(
    Func<object?, Task> execute,
    Func<object?, bool>? canExecute = null,
    Action<Exception>? onError = null) : ICommand
{
    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public async void Execute(object? parameter)
    {
        try
        {
            await execute(parameter);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                return;
            }

            onError?.Invoke(ex);
        }
    }

    public event EventHandler? CanExecuteChanged
    {
        add => _ = value;
        remove => _ = value;
    }
}

internal sealed class RelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null) : ICommand
{
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

    public async void Execute(object? parameter)
    {
        try
        {
            // Preserve Avalonia UI sync context so StatusText / collection updates after
            // awaits are applied on the UI thread (ConfigureAwait(false) caused macOS
            // headless flakes where export wrote the file but StatusText stayed "Ready").
            await execute();
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                return;
            }

            // UI commands must not tear down the process (async void).
            onError?.Invoke(ex);
        }
    }

    public event EventHandler? CanExecuteChanged;
}
