using System.Text.Json;
using System.Text.Json.Serialization;
using Titanium.Web.Proxy;

namespace Titanium.Inspector.Services;

public enum ThemeMode
{
    Automatic,
    Light,
    Dark,
}

public sealed class AutoResponderRuleDto
{
    public string MatchUrl { get; set; } = "*";
    public int StatusCode { get; set; } = 200;
    public string Body { get; set; } = string.Empty;
    public string ContentType { get; set; } = "text/plain";
    public bool Enabled { get; set; } = true;

    /// <summary>When set, response body is read from this file (Map Local) instead of <see cref="Body"/>.</summary>
    public string? LocalFilePath { get; set; }

    /// <summary>Optional GraphQL operationName; when set, rule matches only that operation.</summary>
    public string? GraphQlOperationName { get; set; }
}

public sealed class MapRemoteRuleDto
{
    public string MatchUrl { get; set; } = "*";
    public string TargetUrl { get; set; } = "http://127.0.0.1/";
    public bool Enabled { get; set; } = true;
    public string? GraphQlOperationName { get; set; }
}

public sealed class InspectorSettings
{
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string UpdateChannel { get; set; } = "Stable";

    /// <summary>Release tag last applied via in-app update (e.g. 7.0.5-beta). Null when unknown / manual install.</summary>
    public string? InstalledReleaseTag { get; set; }

    /// <summary>Channel of <see cref="InstalledReleaseTag"/> (Stable or Beta). Null when unknown.</summary>
    public string? InstalledReleaseChannel { get; set; }

    public string BindAddress { get; set; } = "127.0.0.1";
    public int BindPort { get; set; } = 8866;

    public bool AutoResponderEnabled { get; set; }
    public List<AutoResponderRuleDto> AutoResponderRules { get; set; } = new();

    public bool MapRemoteEnabled { get; set; }
    public List<MapRemoteRuleDto> MapRemoteRules { get; set; } = new();

    public bool BreakpointEnabled { get; set; }
    public string BreakpointUrlFilter { get; set; } = "*";
    public bool BreakpointOnResponse { get; set; }

    /// <summary>Optional GraphQL operationName for breakpoints.</summary>
    public string? BreakpointGraphQlOperationName { get; set; }

    public string? ScriptOnRequest { get; set; }
    public string? ScriptOnResponse { get; set; }

    public bool LoggingEnabled { get; set; } = true;
#if DEBUG
    public string LoggingMinimumLevel { get; set; } = "Debug";
    public bool LoggingEnableFile { get; set; } = true;
#else
    public string LoggingMinimumLevel { get; set; } = "Error";
    public bool LoggingEnableFile { get; set; }
#endif
    /// <summary>Folder where dated Inspector log files are written. Empty uses the default folder.</summary>
    public string? LoggingFilePath { get; set; }

    /// <summary>Maximum size of one log file before a new dated file starts, in megabytes.</summary>
    public int LoggingMaxFileSizeMb { get; set; } = 50;

    /// <summary>Newest dated log files to keep (including the current file).</summary>
    public int LoggingMaxRolledFiles { get; set; } = 5;

    /// <summary>Lines kept in the Recent logs window.</summary>
    public int LoggingMemoryLines { get; set; } = 2000;

    /// <summary>
    /// 0 = pre-migration (file path + 10 MB truncate model). 1 = folder + dated files + 50 MB default.
    /// </summary>
    public int LoggingModelVersion { get; set; } = 1;

    public double RunLogWindowWidth { get; set; } = 720;

    public double RunLogWindowHeight { get; set; } = 480;

    /// <summary>Accept upstream TLS that fails normal validation (lab / self-signed hosts). Off by default.</summary>
    public bool IgnoreServerCertificateErrors { get; set; }

    /// <summary>
    /// When true, inject the library default Via header (<c>titanium-web-proxy</c>) on intercepted
    /// requests/responses. When false, Via injection and Via-based loop detection are disabled.
    /// </summary>
    public bool AddViaHeader { get; set; } = true;

    /// <summary>Start listener when the main window opens.</summary>
    public bool AutoStartCapture { get; set; } = true;

    /// <summary>Enable system proxy after auto-start (or first start when requested).</summary>
    public bool AutoSystemProxyOnStart { get; set; } = true;

    /// <summary>When false, HTTPS stays opaque CONNECT tunnels (debugging-proxy default).</summary>
    public bool DecryptHttps { get; set; }

    /// <summary>App color theme: follow OS (Automatic), Light, or Dark.</summary>
    public ThemeMode ThemeMode { get; set; } = ThemeMode.Automatic;

    /// <summary>On-screen clock. Old settings files omit this and stay on this PC.</summary>
    public InspectorClock TimeDisplay { get; set; } = InspectorClock.Local;

    /// <summary>UI language: <c>auto</c> follows the OS UI language, or a shipped culture name such as <c>de</c>.</summary>
    public string UiLanguage { get; set; } = "auto";

    /// <summary>Keep the main window above other windows. Some desktops ignore this.</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>Session grid column widths, order, and sort across launches.</summary>
    public SessionGridLayoutDto? SessionGridLayout { get; set; }

    /// <summary>Hard cap on sessions retained in the Inspector grid.</summary>
    public int MaxSessionsInMemory { get; set; } = 10_000;

    /// <summary>Legacy body-RAM soft budget. Ignored by SessionStore (bodies always spill).</summary>
    public long MaxCaptureBytesInMemory { get; set; } = 512L * 1024 * 1024;

    /// <summary>Legacy hot-window size. Ignored by SessionStore (bodies always spill).</summary>
    public int HotBodySessions { get; set; } = 2_000;

    /// <summary>Legacy spill toggle. SessionStore always spills finished bodies when a cache is configured.</summary>
    public bool SpillBodiesToDisk { get; set; } = true;

    /// <summary>Max size of the on-disk session body cache.</summary>
    public long DiskCacheMaxBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Legacy max age. Ignored by SessionStore (process-lifetime cache; budget prune only).</summary>
    public int DiskCacheMaxAgeDays { get; set; } = 7;

    /// <summary>Host patterns that skip HTTPS decryption (tunnel only). Supports *.example.com.</summary>
    public List<string> DecryptSkipHosts { get; set; } = new();

    /// <summary>
    /// Legacy decrypt-only allowlist. Inspector no longer edits or applies this; kept for settings back-compat.
    /// </summary>
    public List<string> DecryptOnlyHosts { get; set; } = new();

    /// <summary>OS system-proxy bypass patterns when System proxy is on (Replace mode — full list).</summary>
    public List<string> SystemProxyBypassHosts { get; set; } = new();

    /// <summary>When true, localhost uses the proxy (WinINET &lt;-loopback&gt; / Unix NO_PROXY parity).</summary>
    public bool ProxyLoopback { get; set; } = true;

    /// <summary>
    /// When true, Inspector auto-tunnels hosts whose origin TLS fails under decrypt (learned, session-only).
    /// Default on.
    /// </summary>
    public bool EnableDecryptFailureBypass { get; set; } = true;

    /// <summary>
    /// When true, <see cref="SystemProxyBypassHosts"/> and <see cref="DecryptSkipHosts"/> were seeded
    /// from factory defaults (or saved by the user). When false, load applies factory seed once.
    /// </summary>
    public bool ExclusionsInitialized { get; set; }

    /// <summary>
    ///     Version of the factory tunnel-only host list last merged into
    ///     <see cref="DecryptSkipHosts"/>. Bump <see cref="SettingsService.CurrentTunnelOnlyDefaultsVersion"/>
    ///     when new factory hosts ship so upgraded installs receive them once without undoing a later removal.
    /// </summary>
    public int TunnelOnlyDefaultsVersion { get; set; }

    /// <summary>User acknowledged PAC replace warning when enabling System proxy.</summary>
    public bool WarnedAboutPacReplace { get; set; }

    /// <summary>
    /// When true, skip the macOS “Move to Applications” prompt after the user chose Not Now
    /// while running from a DMG volume.
    /// </summary>
    public bool MacDmgMovePromptDismissed { get; set; }

    /// <summary>
    ///     User chose "Not now" on the AppImage install prompt. Uninstall clears it, because the
    ///     home-folder copy is gone and the next AppImage open is a first run again.
    /// </summary>
    public bool LinuxAppImageInstallPromptDismissed { get; set; }

    /// <summary>
    ///     Set when an in-app update apply starts; cleared after the next-launch trust reverify.
    /// </summary>
    public bool PendingPostUpdateTrustCheck { get; set; }

    /// <summary>
    ///     Version of the license terms the user accepted, or null when they have not accepted any.
    /// </summary>
    /// <remarks>
    ///     Stored as the terms version rather than a bool. An app update keeps this value, so the
    ///     dialog is not shown again. Raising <c>LicenseTerms.CurrentVersion</c> when the legal text
    ///     changes re-prompts on every platform. Inspector is PolyForm Noncommercial, which requires
    ///     accepting the terms once per terms version.
    /// </remarks>
    public string? AcceptedLicenseVersion { get; set; }

    /// <summary>Optional FileDescriptorSet path for protobuf decode on inspect.</summary>
    public string? ProtobufDescriptorSetPath { get; set; }

    /// <summary>Active network throttle profile name (<c>None</c>, <c>Slow 3G</c>, …).</summary>
    public string NetworkThrottleProfile { get; set; } = "None";

    /// <summary>When true, new capture sessions chain through <see cref="UpstreamProxyHost"/>.</summary>
    public bool UpstreamProxyEnabled { get; set; }

    /// <summary>Manual upstream HTTP proxy host. Ignored unless <see cref="UpstreamProxyEnabled"/>.</summary>
    public string UpstreamProxyHost { get; set; } = string.Empty;

    /// <summary>Manual upstream HTTP proxy port.</summary>
    public int UpstreamProxyPort { get; set; } = InspectorNetworkSettings.DefaultUpstreamPort;

    /// <summary>Offer HTTP/2 on new connections. On by default, matching the engine.</summary>
    public bool EnableHttp2 { get; set; } = true;

    /// <summary>Offer HTTP/3 from Inspector to servers when this computer supports QUIC.</summary>
    public bool EnableHttp3 { get; set; } = true;

    /// <summary>
    /// Accept direct HTTP/3 proxy clients on the explicit listener (same-port UDP, with Alt-Svc).
    /// Off by default. Distinct from <see cref="EnableHttp3"/>, which is HTTP/3 toward origin servers.
    /// </summary>
    public bool EnableExplicitHttp3 { get; set; }

    /// <summary>
    /// Use the managed TLS and QUIC stacks. On by default.
    /// FIPS mode and <c>TITANIUM_MANAGED_STACK=0</c> (or <c>false</c>) force the platform stacks even when this is true.
    /// </summary>
    public bool UseManagedStack { get; set; } = true;

    /// <summary><c>Default</c>, <c>Tls12</c>, or <c>Legacy</c>. Outbound to servers only.</summary>
    public string OutboundTlsPreset { get; set; } = InspectorNetworkSettings.TlsDefault;

    /// <summary>Keep server connections and reuse them. On by default.</summary>
    public bool ReuseServerConnections { get; set; } = true;

    /// <summary>
    /// Hosts that receive automatic Windows authentication, one host or <c>*.suffix</c> per line.
    /// Empty means off. Windows only; other systems keep the list but do not send credentials.
    /// </summary>
    public string WinAuthHosts { get; set; } = string.Empty;

    /// <summary>
    /// Optional keytab used by the Inspect Auth tab to decrypt Kerberos tickets for the selected session.
    /// Null or empty leaves tickets encrypted.
    /// </summary>
    public string? AuthKeyTabPath { get; set; }

    /// <summary>
    /// When set, the user chose whether the Inspect headers pane is collapsed.
    /// Null keeps the automatic rule (collapsed when the pane is shorter than 420px).
    /// </summary>
    public bool? InspectHeadersCollapsed { get; set; }

    /// <summary>
    /// Headers' share of the headers-plus-body split (about 0.12 to 0.70). 0 means the default, one third.
    /// </summary>
    public double InspectHeadersRatio { get; set; }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    public SettingsService(string? path = null)
    {
        // InspectorPaths handles the Linux case where ApplicationData is empty until
        // ~/.config exists, which previously produced a relative path.
        var dir = InspectorPaths.EnsureConfigDirectory();
        _path = path ?? Path.Combine(dir, "settings.json");
        Current = LoadFromDisk();
    }

    public InspectorSettings Current { get; private set; }

    public static SettingsService Load() => new();

    /// <summary>
    ///     Once set, <see cref="Save"/> does nothing. Uninstall with "also delete settings" sets this
    ///     so closing the window cannot write the file back after it was removed.
    /// </summary>
    private bool _suppressSaves;

    /// <summary>Stops later saves from restoring settings a purge just deleted.</summary>
    internal void SuppressSaves() => _suppressSaves = true;

    public void Save()
    {
        if (_suppressSaves)
            return;

        File.WriteAllText(_path, JsonSerializer.Serialize(Current, JsonOptions));
    }

    /// <summary>
    /// Seeds OS-bypass and tunnel-only lists from <see cref="MitmExclusionDefaults"/> when not yet initialized.
    /// Persists when seeding changes settings.
    /// </summary>
    public bool EnsureExclusionsSeeded()
    {
        if (Current.ExclusionsInitialized)
        {
            return false;
        }

        ApplyFactoryExclusionDefaults(Current);
        Current.ExclusionsInitialized = true;
        Save();
        return true;
    }

    /// <summary>Restores factory OS-bypass and tunnel-only lists.</summary>
    public void ResetExclusionsToFactoryDefaults()
    {
        ApplyFactoryExclusionDefaults(Current);
        Current.DecryptOnlyHosts = [];
        Current.ExclusionsInitialized = true;
        Save();
    }

    /// <summary>
    ///     Bump when <see cref="MitmExclusionDefaults.TunnelOnlyPinningDomains"/> gains hosts that
    ///     upgraded Inspector installs must receive once.
    /// </summary>
    public const int CurrentTunnelOnlyDefaultsVersion = 1;

    public static void ApplyFactoryExclusionDefaults(InspectorSettings settings)
    {
        settings.SystemProxyBypassHosts = MitmExclusionDefaults.SystemProxyBypassRules.ToList();
        settings.DecryptSkipHosts = MitmExclusionDefaults.TunnelOnlyPinningDomains.ToList();
        settings.TunnelOnlyDefaultsVersion = CurrentTunnelOnlyDefaultsVersion;
    }

    /// <summary>
    ///     Adds any factory OS-bypass hosts missing from the saved list (does not remove user entries).
    ///     Returns true when the list changed.
    /// </summary>
    internal static bool MergeMissingFactoryOsBypassHosts(InspectorSettings settings)
    {
        settings.SystemProxyBypassHosts ??= [];
        var changed = false;
        foreach (var rule in MitmExclusionDefaults.SystemProxyBypassRules)
        {
            if (settings.SystemProxyBypassHosts.Any(h =>
                    string.Equals(h, rule, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            settings.SystemProxyBypassHosts.Add(rule);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    ///     One-time append of new factory tunnel-only hosts into an upgraded install's
    ///     <see cref="InspectorSettings.DecryptSkipHosts"/>. Hosts the user later removes stay removed.
    /// </summary>
    internal static bool MergeMissingFactoryTunnelOnlyHosts(InspectorSettings settings)
    {
        if (settings.TunnelOnlyDefaultsVersion >= CurrentTunnelOnlyDefaultsVersion)
            return false;

        settings.DecryptSkipHosts ??= [];
        foreach (var host in MitmExclusionDefaults.TunnelOnlyPinningDomains)
        {
            if (settings.DecryptSkipHosts.Any(h =>
                    string.Equals(h, host, StringComparison.OrdinalIgnoreCase)))
                continue;

            settings.DecryptSkipHosts.Add(host);
        }

        // Always bump the version so a second load is a no-op even when every host was already present.
        settings.TunnelOnlyDefaultsVersion = CurrentTunnelOnlyDefaultsVersion;
        return true;
    }

    /// <summary>
    /// Replace preferences with factory defaults and write settings.json.
    /// Does not touch the root CA, OS trust stores, or captured sessions / disk body cache.
    /// </summary>
    public void ResetToFactoryDefaults()
    {
        Current = new InspectorSettings();
        ApplyFactoryExclusionDefaults(Current);
        Current.ExclusionsInitialized = true;
        Current.LoggingModelVersion = 1;
        Save();
    }

    /// <summary>
    /// Migrates pre–dated-file logging settings once. Returns true when anything changed.
    /// </summary>
    internal static bool MigrateLoggingModel(InspectorSettings settings)
    {
        if (settings.LoggingModelVersion >= 1)
        {
            return false;
        }

        settings.LoggingFilePath = InspectorLogFiles.MigrateFilePathToFolder(settings.LoggingFilePath);
        if (settings.LoggingMaxFileSizeMb == 10)
        {
            settings.LoggingMaxFileSizeMb = 50;
        }

        if (settings.LoggingMaxRolledFiles <= 0)
        {
            settings.LoggingMaxRolledFiles = 1;
        }
        else
        {
            settings.LoggingMaxRolledFiles = Math.Clamp(settings.LoggingMaxRolledFiles, 1, 100);
        }

        settings.LoggingMaxFileSizeMb = Math.Clamp(settings.LoggingMaxFileSizeMb, 1, 4096);
        settings.LoggingModelVersion = 1;
        return true;
    }

    private InspectorSettings LoadFromDisk()
    {
        if (!File.Exists(_path))
        {
            var fresh = new InspectorSettings();
            ApplyFactoryExclusionDefaults(fresh);
            fresh.ExclusionsInitialized = true;
            fresh.LoggingModelVersion = 1;
            return fresh;
        }

        try
        {
            var json = File.ReadAllText(_path);
            var loaded = JsonSerializer.Deserialize<InspectorSettings>(json, JsonOptions)
                         ?? new InspectorSettings();
            var writeBack = false;
            if (!loaded.ExclusionsInitialized)
            {
                // Migrate: empty lists previously relied on silent Merge of factory defaults.
                if (loaded.SystemProxyBypassHosts.Count == 0 && loaded.DecryptSkipHosts.Count == 0)
                {
                    ApplyFactoryExclusionDefaults(loaded);
                }

                loaded.ExclusionsInitialized = true;
                writeBack = true;
            }
            else if (MergeMissingFactoryOsBypassHosts(loaded))
            {
                // Additive: new factory SSO/identity hosts must land in existing settings.json or
                // Inspector Replace-mode system proxy omits them.
                writeBack = true;
            }

            if (MergeMissingFactoryTunnelOnlyHosts(loaded))
            {
                // Additive: new Apple / pinning tunnel-only hosts for upgraded Replace-mode installs.
                writeBack = true;
            }

            if (MigrateLoggingModel(loaded))
            {
                writeBack = true;
            }

            if (writeBack)
            {
                try
                {
                    File.WriteAllText(_path, JsonSerializer.Serialize(loaded, JsonOptions));
                }
                catch
                {
                    // best effort
                }
            }

            return loaded;
        }
        catch
        {
            var fallback = new InspectorSettings();
            ApplyFactoryExclusionDefaults(fallback);
            fallback.ExclusionsInitialized = true;
            fallback.LoggingModelVersion = 1;
            return fallback;
        }
    }
}
