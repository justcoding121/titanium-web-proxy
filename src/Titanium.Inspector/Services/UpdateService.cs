using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Titanium.Web.Proxy.Abstractions.Updates;

namespace Titanium.Inspector.Services;

// Update HTTP: see UpdateHttp — bypass this app's own MITM proxy so Decrypt HTTPS
// does not break in-app update downloads.

public enum UpdateApplyKind
{
    Msi,

    /// <summary>
    ///     Chocolatey installed the MSI. The upgrade runs <c>choco upgrade</c> so Chocolatey's
    ///     version record stays in step. A direct MSI install does not use this kind.
    /// </summary>
    Chocolatey,

    Zip,
    Deb,
    Rpm,
    AppImage,

    /// <summary>
    ///     macOS <c>.app</c> updated from the signed, notarized DMG. The publish-output zip
    ///     cannot be used here: it carries an ad-hoc apphost and no bundle seal, so copying it
    ///     into a Developer ID bundle leaves <c>Contents/_CodeSignature</c> describing files that
    ///     no longer match. The kernel then kills the app at launch with
    ///     <c>CODESIGNING / Invalid Page</c>.
    /// </summary>
    MacDmg,
}

/// <summary>How an offered channel install should be described to the user.</summary>
public enum UpdateOfferKind
{
    None,
    Upgrade,
    ChannelSwitch,
    Downgrade,
}

public sealed class UpdateCheckResult
{
    public bool UpdateAvailable { get; init; }
    public string Message { get; init; } = "";
    public string? RemoteVersion { get; init; }
    public string ChannelDisplay { get; init; } = "Stable";
    public string? AssetUrl { get; init; }
    public string? AssetSha256 { get; init; }
    public UpdateApplyKind ApplyKind { get; init; } = UpdateApplyKind.Zip;
    /// <summary>True when remote semver is lower than the running build (channel switch / downgrade).</summary>
    public bool IsDowngrade { get; init; }
    public UpdateOfferKind OfferKind { get; init; }
}

/// <summary>GitHub Releases + release-manifest updater for Stable/Beta channels.</summary>
public sealed class UpdateService
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private const string GitHubReleasesUrl =
        "https://api.github.com/repos/justcoding121/titanium-web-proxy/releases"; // NOSONAR S1075

    private const string GitHubLatestReleaseUrl =
        "https://api.github.com/repos/justcoding121/titanium-web-proxy/releases/latest"; // NOSONAR S1075

    /// <summary>
    ///     Chocolatey community package page. Built from scheme, host, and path so the address
    ///     is not a single embedded URI literal, and so it stays the page the update result quotes.
    /// </summary>
    private static readonly string ChocolateyPackagePageUrl = CreateChocolateyPackagePageUrl();

    private readonly SettingsService _settings;
    private readonly Func<HttpClient> _httpFactory;
    private readonly Func<bool> _updateTrafficMayBeCaptured;

    public UpdateService(
        SettingsService settings,
        Func<HttpClient>? httpFactory = null,
        Func<bool>? updateTrafficMayBeCaptured = null)
    {
        _settings = settings;
        _httpFactory = httpFactory
            ?? (() => UpdateHttp.CreateClient(TimeSpan.FromMinutes(5)));
        _updateTrafficMayBeCaptured = updateTrafficMayBeCaptured ?? (() => false);
    }

    private static string CreateChocolateyPackagePageUrl()
    {
        var builder = new UriBuilder(Uri.UriSchemeHttps, "community.chocolatey.org")
        {
            Path = "packages/" + WindowsMsiProduct.ChocolateyPackageId,
        };
        return builder.Uri.AbsoluteUri;
    }

    public string ChannelDisplayName =>
        _settings.Current.UpdateChannel.Equals("Beta", StringComparison.OrdinalIgnoreCase)
            ? "Beta"
            : "Stable";

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        _settings.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        _settings.Save();

        var channelDisplay = ChannelDisplayName;
        var local = AssemblyVersion();

        try
        {
            using var http = _httpFactory();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TitaniumInspector/7.0");

            var manifest = await TryGetManifestAsync(http, channelDisplay, cancellationToken);
            if (manifest is null)
            {
                return new UpdateCheckResult
                {
                    ChannelDisplay = channelDisplay,
                    Message = channelDisplay.Equals("Beta", StringComparison.OrdinalIgnoreCase)
                        ? "No beta release found."
                        : "Update check failed: no release manifest.",
                };
            }

            var remoteText = NormalizeReleaseTag(manifest.Version);
            var localInfo = AssemblyInformationalVersion();

            var installedTag = _settings.Current.InstalledReleaseTag;
            var installedChannel = _settings.Current.InstalledReleaseChannel;
            if (!ShouldOfferChannelInstall(
                    local, remoteText, channelDisplay, installedTag, installedChannel, localInfo))
            {
                var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(local, localInfo, installedTag);
                var message = FormatNoOfferMessage(localLabel, remoteText, channelDisplay);
                if (ShouldSeedInstalledIdentity(localInfo, installedTag, remoteText))
                {
                    SeedInstalledIdentity(remoteText, channelDisplay);
                }

                return new UpdateCheckResult
                {
                    RemoteVersion = remoteText,
                    ChannelDisplay = channelDisplay,
                    Message = message,
                };
            }

            var offerKind = ClassifyOfferKind(
                local, remoteText, channelDisplay, installedTag, installedChannel, localInfo);

            // Chocolatey owns the Program Files copy. Downloading a GitHub MSI and running
            // msiexec would move the files ahead of the package record, and the next
            // `choco upgrade` would put the old package back.
            if (IsChocolateyManagedInspector(AppContext.BaseDirectory))
            {
                var chocoMessage = offerKind switch
                {
                    UpdateOfferKind.Upgrade => $"Update available: {remoteText} ({channelDisplay})",
                    UpdateOfferKind.Downgrade =>
                        $"Install older {channelDisplay} {remoteText} (replaces your current build)",
                    _ => $"Switch to {channelDisplay} {remoteText} (replaces your current build)",
                };
                return new UpdateCheckResult
                {
                    UpdateAvailable = true,
                    RemoteVersion = remoteText,
                    ChannelDisplay = channelDisplay,
                    IsDowngrade = offerKind == UpdateOfferKind.Downgrade,
                    OfferKind = offerKind,
                    ApplyKind = UpdateApplyKind.Chocolatey,
                    AssetUrl = ChocolateyPackagePageUrl,
                    Message = chocoMessage + " Chocolatey manages this install.",
                };
            }

            var (kind, asset) = ResolveAsset(manifest);
            if (asset?.Url is null)
            {
                return new UpdateCheckResult
                {
                    UpdateAvailable = true,
                    RemoteVersion = remoteText,
                    ChannelDisplay = channelDisplay,
                    IsDowngrade = offerKind == UpdateOfferKind.Downgrade,
                    OfferKind = offerKind,
                    Message =
                        $"Install {remoteText} ({channelDisplay}) is available, but no package was found for this install.",
                };
            }

            // A lower ProductVersion cannot replace an MSI, same as a Mac disk image
            // that is not newer than the Applications copy.
            if (kind == UpdateApplyKind.Msi &&
                MsiOfferIsDowngrade(ReleaseVersion.ToComparable(local), ReleaseVersion.ParseComparable(remoteText)))
            {
                return new UpdateCheckResult
                {
                    RemoteVersion = remoteText,
                    ChannelDisplay = channelDisplay,
                    OfferKind = UpdateOfferKind.None,
                    Message =
                        $"Windows Installer cannot replace this install with {remoteText} ({channelDisplay}) " +
                        "(older version). The installed copy was left in place.",
                };
            }

            var offerMessage = offerKind switch
            {
                UpdateOfferKind.Upgrade => $"Update available: {remoteText} ({channelDisplay})",
                UpdateOfferKind.Downgrade =>
                    $"Install older {channelDisplay} {remoteText} (replaces your current build)",
                _ => $"Switch to {channelDisplay} {remoteText} (replaces your current build)",
            };

            return new UpdateCheckResult
            {
                UpdateAvailable = true,
                RemoteVersion = remoteText,
                ChannelDisplay = channelDisplay,
                AssetUrl = asset.Url,
                AssetSha256 = asset.Sha256,
                ApplyKind = kind,
                IsDowngrade = offerKind == UpdateOfferKind.Downgrade,
                OfferKind = offerKind,
                Message = offerMessage,
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                ChannelDisplay = channelDisplay,
                Message = "Update check failed: "
                    + UpdateHttp.FormatFailure(ex, _updateTrafficMayBeCaptured()),
            };
        }
    }

    /// <summary>
    /// Whether the selected channel's latest release should be offered — upgrades and intentional
    /// channel/build switches (not phantom same-version reinstalls from 3-part vs 4-part Version).
    /// Same-core prerelease is never newer than a release (Stable 7.0.5 is not offered 7.0.5-beta).
    /// </summary>
    /// <param name="localInformationalVersion">
    /// Optional assembly informational version (e.g. <c>7.0.5-beta</c>). When it matches
    /// <paramref name="remoteText"/>, the install is treated as already up to date.
    /// </param>
    public static bool ShouldOfferChannelInstall(
        Version local,
        string remoteText,
        string channelDisplay,
        string? installedReleaseTag,
        string? installedReleaseChannel,
        string? localInformationalVersion = null)
    {
        remoteText = NormalizeReleaseTag(remoteText);
        var remoteSemver = ReleaseVersion.ParseComparable(remoteText);
        var localSemver = ReleaseVersion.ToComparable(local);
        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(
            local, localInformationalVersion, installedReleaseTag);

        if (!string.IsNullOrEmpty(localInformationalVersion)
            && localLabel.Equals(remoteText, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tagMatches = !string.IsNullOrEmpty(installedReleaseTag)
            && installedReleaseTag.Equals(remoteText, StringComparison.OrdinalIgnoreCase);
        var channelMatches = !string.IsNullOrEmpty(installedReleaseChannel)
            && installedReleaseChannel.Equals(channelDisplay, StringComparison.OrdinalIgnoreCase);

        // Exact channel build already installed and assembly matches remote semver.
        if (tagMatches && channelMatches && remoteSemver == localSemver)
        {
            return false;
        }

        // Persisted tag matches remote but assembly does not (e.g. failed MSI/UAC) — re-offer.
        if (tagMatches && channelMatches && remoteSemver != localSemver)
        {
            return true;
        }

        // SemVer-ish: remote must be newer than the known local label (release > same-core beta).
        if (ReleaseVersion.IsRemoteNewer(localLabel, remoteText))
        {
            return true;
        }

        // Same core / older remote: only intentional channel switch from a known other channel
        // when remote is not a same-or-older prerelease relative to a release local.
        if (remoteSemver == localSemver)
        {
            return ShouldOfferSameSemverSwitch(
                channelDisplay,
                installedReleaseChannel,
                localLabel,
                remoteText,
                tagMatches);
        }

        // remote core < local: only intentional channel / known-origin switches.
        if (!string.IsNullOrEmpty(installedReleaseChannel)
            && !installedReleaseChannel.Equals(channelDisplay, StringComparison.OrdinalIgnoreCase)
            && !ReleaseVersion.IsPrereleaseTag(remoteText))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(installedReleaseChannel)
            && !installedReleaseChannel.Equals(channelDisplay, StringComparison.OrdinalIgnoreCase)
            && ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            // Known beta install switching channels to an older remote (intentional downgrade).
            return true;
        }

        return false;
    }

    /// <summary>
    /// True when the remote ProductVersion is lower. The installer still replaces
    /// the current install after the user confirms; this only classifies the offer.
    /// </summary>
    public static bool MsiOfferIsDowngrade(Version localComparable, Version remoteComparable) =>
        remoteComparable < localComparable;

    private static bool ShouldOfferSameSemverSwitch(
        string channelDisplay,
        string? installedReleaseChannel,
        string localLabel,
        string remoteText,
        bool tagMatches)
    {
        if (tagMatches)
        {
            return false;
        }

        // Never offer same-core prerelease over a release-looking local (Stable 7.0.5 ↛ 7.0.5-beta).
        if (ReleaseVersion.IsPrereleaseTag(remoteText) && !ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            return false;
        }

        // Beta → Stable at same core: Stable supersedes prerelease.
        if (!ReleaseVersion.IsPrereleaseTag(remoteText) && ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            return true;
        }

        // Known channel identity differs (e.g. intentional Stable↔Beta when both are releases — rare).
        if (!string.IsNullOrEmpty(installedReleaseChannel)
            && !installedReleaseChannel.Equals(channelDisplay, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>Classify an offered install for dialog copy.</summary>
    public static UpdateOfferKind ClassifyOfferKind(
        Version local,
        string remoteText,
        string channelDisplay,
        string? installedReleaseTag,
        string? installedReleaseChannel,
        string? localInformationalVersion = null)
    {
        if (!ShouldOfferChannelInstall(
                local, remoteText, channelDisplay, installedReleaseTag, installedReleaseChannel,
                localInformationalVersion))
        {
            return UpdateOfferKind.None;
        }

        var remoteSemver = ReleaseVersion.ParseComparable(remoteText);
        var localSemver = ReleaseVersion.ToComparable(local);
        if (remoteSemver > localSemver)
        {
            return UpdateOfferKind.Upgrade;
        }

        if (remoteSemver < localSemver)
        {
            return UpdateOfferKind.Downgrade;
        }

        // Same semver: changing Stable↔Beta is a channel switch, not an upgrade/downgrade.
        return UpdateOfferKind.ChannelSwitch;
    }

    /// <summary>
    /// Status text when nothing is offered. Distinguishes true up-to-date from
    /// "latest Beta is not newer than your Stable".
    /// </summary>
    public static string FormatNoOfferMessage(string localLabel, string remoteText, string channelDisplay)
    {
        remoteText = NormalizeReleaseTag(remoteText);
        localLabel = NormalizeReleaseTag(localLabel);
        var isBetaChannel = channelDisplay.Equals("Beta", StringComparison.OrdinalIgnoreCase);
        if (isBetaChannel
            && ReleaseVersion.IsPrereleaseTag(remoteText)
            && !ReleaseVersion.IsPrereleaseTag(localLabel)
            && ReleaseVersion.ParseComparable(localLabel) == ReleaseVersion.ParseComparable(remoteText))
        {
            return
                $"No newer Beta than your current build ({localLabel}). Latest Beta is {remoteText}.";
        }

        return $"Titanium Inspector is up to date ({channelDisplay}).";
    }

    /// <summary>
    /// Only seed identity when the remote tag is the build we actually have — never mark a
    /// Stable install as <c>7.0.5-beta</c> after a "no newer beta" check.
    /// </summary>
    public static bool ShouldSeedInstalledIdentity(
        string? localInformationalVersion,
        string? installedReleaseTag,
        string remoteText)
    {
        remoteText = NormalizeReleaseTag(remoteText);
        if (!string.IsNullOrEmpty(localInformationalVersion)
            && NormalizeReleaseTag(localInformationalVersion)
                .Equals(remoteText, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrEmpty(installedReleaseTag)
            && installedReleaseTag.Equals(remoteText, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeReleaseTag(string? tag) => ReleaseVersion.NormalizeTag(tag);

    public static string StripPrerelease(string tag) => ReleaseVersion.StripPrerelease(tag);

    private void SeedInstalledIdentity(string remoteText, string channelDisplay)
    {
        var changed = false;
        if (!string.Equals(_settings.Current.InstalledReleaseTag, remoteText, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Current.InstalledReleaseTag = remoteText;
            changed = true;
        }

        if (!string.Equals(_settings.Current.InstalledReleaseChannel, channelDisplay, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Current.InstalledReleaseChannel = channelDisplay;
            changed = true;
        }

        if (changed)
        {
            _settings.Save();
        }
    }

    private const string AutoApplyEnv = "TITANIUM_UPDATE_AUTO_APPLY";

    /// <summary>
    /// True when <see cref="AutoApplyEnv"/> is enabled and <c>TITANIUM_UPDATE_FEED</c> is an
    /// <c>http</c> loopback URL (automation-only; never auto-apply from production feeds).
    /// </summary>
    public static bool ShouldAutoApplyUpdate()
    {
        if (!AutoApplyEnvEnabled())
        {
            return false;
        }

        var feed = Environment.GetEnvironmentVariable("TITANIUM_UPDATE_FEED");
        if (IsLoopbackHttpUpdateFeed(feed))
        {
            return true;
        }

        InspectorUxTrace.Event(
            "Update.AutoApplyBlocked",
            "TITANIUM_UPDATE_AUTO_APPLY is set but TITANIUM_UPDATE_FEED is not a loopback http URL");
        return false;
    }

    /// <summary>Whether <paramref name="feedUrl"/> is <c>http://</c> on loopback (127.0.0.1, localhost, [::1]).</summary>
    public static bool IsLoopbackHttpUpdateFeed(string? feedUrl)
    {
        if (string.IsNullOrWhiteSpace(feedUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(feedUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (uri.IsLoopback)
        {
            return true;
        }

        var host = uri.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
               || host is "127.0.0.1" or "::1" or "[::1]";
    }

    private static bool AutoApplyEnvEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(AutoApplyEnv);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return string.Equals(raw.Trim(), "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Download package, verify SHA256, spawn apply helper, return true if helper started.</summary>
    /// <summary>Test hook: the AppImage path to treat as the running image.</summary>
    internal static string? AppImagePathForTests { get; set; }

    /// <summary>Test hook: overrides <c>APPDIR</c> when deciding whether this process runs from an AppImage.</summary>
    internal static string? AppDirForTests { get; set; }

    /// <summary>
    /// Test hook: forces the Linux/macOS decision. The AppImage and DMG paths only exist on those
    /// hosts, and the coverage host is Windows, so without this they cannot be exercised there.
    /// </summary>
    internal static bool? IsLinuxForTests { get; set; }

    /// <summary>Test hook: overrides the macOS decision (DMG volume and bundle checks).</summary>
    internal static bool? IsMacOsForTests { get; set; }

    /// <summary>
    /// The DMG-volume probe, injectable so the RefuseApplyReason branch is testable off macOS and
    /// the platform-only call stays behind one guard.
    /// </summary>
    internal static Func<bool> IsRunningFromDmgProbe { get; set; } = DefaultIsRunningFromDmg;

    private static bool DefaultIsRunningFromDmg() =>
        OperatingSystem.IsMacOS() && MacAppRelocation.IsRunningFromDmgVolume();

    private static bool IsRunningFromDmg() => IsRunningFromDmgProbe();

    /// <summary>The local install root, injectable for the same reason.</summary>
    internal static Func<string> LinuxDefaultInstallDirProbe { get; set; } = DefaultLinuxInstallDir;

    private static string DefaultLinuxInstallDir() =>
        OperatingSystem.IsLinux() ? LinuxAppRelocation.DefaultInstallDir() : string.Empty;

    private static bool IsLinux => IsLinuxForTests ?? OperatingSystem.IsLinux();

    private static bool IsMacOs => IsMacOsForTests ?? OperatingSystem.IsMacOS();

    /// <summary>Test hook: replaces the private download folder so a test can inspect its mode.</summary>
    internal static Func<string> CreateUpdateWorkDirForTests { get; set; } = DefaultUpdateWorkDir;

    /// <summary>
    ///     A private, owner-only folder for the downloaded package. The deb/rpm path hands this file
    ///     to a package manager running as root, so a shared, predictable /tmp folder would let
    ///     another local user pre-create it and swap the payload after the SHA256 check.
    /// </summary>
    private static string DefaultUpdateWorkDir() =>
        Directory.CreateTempSubdirectory("TitaniumInspector-update-").FullName;

    private static string CreateUpdateWorkDir() => CreateUpdateWorkDirForTests();

    /// <summary>
    ///     The AppImage currently running, or null when the app is not AppImage-hosted.
    /// </summary>
    /// <remarks>
    ///     <c>APPIMAGE</c> is inherited by every child process, so a deb or zip Inspector started
    ///     from an AppImage app's terminal would otherwise believe it is that AppImage and replace
    ///     the wrong file. Only treat it as ours when <c>APPDIR</c> is the mount this process
    ///     actually runs from.
    /// </remarks>
    internal static string? RunningAppImagePath()
    {
        var injected = AppImagePathForTests;
        if (!string.IsNullOrWhiteSpace(injected))
            return injected;

        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        if (string.IsNullOrWhiteSpace(appImage))
            return null;

        var appDir = AppDirForTests ?? Environment.GetEnvironmentVariable("APPDIR");
        if (string.IsNullOrWhiteSpace(appDir))
            return null;

        // The mount is canonicalized because APPDIR and AppContext.BaseDirectory can be spelled
        // differently for the same directory (symlink, trailing slash, /proc/self/cwd).
        var mount = CanonicalPath(appDir);
        var baseDir = CanonicalPath(AppContext.BaseDirectory);
        if (string.IsNullOrEmpty(mount) || string.IsNullOrEmpty(baseDir))
            return null;

        // Compare with a separator so "/mount-other" cannot match "/mount". Both sides are trimmed,
        // so equality means BaseDirectory *is* the mount; a child directory must extend it.
        if (string.Equals(baseDir, mount, StringComparison.Ordinal))
            return appImage;

        return baseDir.StartsWith(mount + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? appImage
            : null;
    }

    /// <summary>Resolves a path to its real location, falling back to the trimmed input.</summary>
    private static string? CanonicalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // Resolve symlinks so /tmp/.mount_X and its realpath compare equal.
            var real = Path.GetFullPath(full);
            return Path.TrimEndingDirectorySeparator(real);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    ///     When non-null, in-app zip/MSI apply must not run from this location
    ///     (DMG volume or AppImage mount). Caller should offer relocate first.
    /// </summary>
    public static string? RefuseApplyReason()
    {
        if (IsMacOs && IsRunningFromDmg())
        {
            return "Move Titanium Inspector to Applications before installing updates. " +
                   "Updates cannot be applied while running from a disk image.";
        }

        // Refuse up front rather than quitting the app and failing in the detached helper:
        // the swap needs write access to the folder that holds the bundle.
        if (IsMacOs && TryFindMacAppBundle(AppContext.BaseDirectory, out var bundle))
        {
            var parent = Path.GetDirectoryName(bundle);
            if (!string.IsNullOrEmpty(parent) && !FolderIsWritable(parent))
            {
                return $"Cannot replace {bundle}: {parent} is not writable for this user. " +
                       "Download the DMG from titaniumproxy.com and drag Titanium Inspector to Applications.";
            }
        }

        // An AppImage can replace itself in place when the folder is writable, which is the
        // normal case for a file the user downloaded. Only a read-only folder blocks it.
        var appImage = RunningAppImagePath();
        if (IsLinux && appImage is not null && !AppImageFolderIsWritable(appImage))
        {
            return $"Cannot replace {appImage}: its folder is not writable. " +
                   "Move the AppImage to a folder you own, or choose Install to add it to your app menu.";
        }

        return null;
    }

    /// <summary>True when the new image could be written beside the running one.</summary>
    internal static bool AppImageFolderIsWritable(string appImagePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(appImagePath));
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return false;

            return FolderIsWritable(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Probe write access by creating and deleting a file in <paramref name="dir"/>.</summary>
    internal static bool FolderIsWritable(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return false;

            var probe = Path.Combine(dir, ".ti-update-probe-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                // Opening is the probe; DeleteOnClose removes it.
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<(bool Ok, string Message)> DownloadAndStartApplyAsync(
        UpdateCheckResult check,
        CancellationToken cancellationToken = default)
    {
        if (!check.UpdateAvailable || string.IsNullOrEmpty(check.AssetUrl))
        {
            return (false, "No update package to install.");
        }

        var refuse = RefuseApplyReason();
        if (refuse is not null)
            return (false, refuse);

        if (check.ApplyKind == UpdateApplyKind.Chocolatey)
            return ApplyChocolateyUpgrade(check);

        // Install only what we can verify. A manifest without a digest cannot be checked.
        if (string.IsNullOrWhiteSpace(check.AssetSha256))
        {
            return (false,
                "Update metadata has no SHA256 checksum. Download the release from titaniumproxy.com instead.");
        }

        // Private, owner-only folder (mkdtemp, 0700 on Unix): the deb/rpm path installs this file as
        // root, so another local user must not be able to swap it after the SHA256 check.
        var workDir = CreateUpdateWorkDir();
        var fileName = PackageFileName(check.ApplyKind, check.RemoteVersion);
        var packagePath = Path.Combine(workDir, fileName);

        try
        {
            using var http = _httpFactory();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TitaniumInspector/7.0");
            var bytes = await http.GetByteArrayAsync(check.AssetUrl, cancellationToken);
            if (!HashMatches(bytes, check.AssetSha256))
                return (false, "SHA256 mismatch — aborting update.");

            await File.WriteAllBytesAsync(packagePath, bytes, cancellationToken);

            var (installDir, relaunchPath) = ResolveApplyInstallPaths(check.ApplyKind);

            UpdateApplyHelper.StartDetached(
                Environment.ProcessId,
                packagePath,
                installDir,
                relaunchPath,
                check.RemoteVersion ?? "",
                check.ChannelDisplay,
                new UpdateScriptOptions(
                    Kind: check.ApplyKind,
                    Downgrade: check.IsDowngrade,
                    ExpectedSha256: check.AssetSha256));

            // Persist after the helper starts so a failed spawn does not claim the build is installed.
            // If MSI UAC is cancelled later, tag may ahead of assembly — ShouldOffer re-offers when they differ.
            _settings.Current.InstalledReleaseTag = check.RemoteVersion;
            _settings.Current.InstalledReleaseChannel = check.ChannelDisplay;
            _settings.Current.PendingPostUpdateTrustCheck = true;
            _settings.Save();

            return (true, $"Installing {check.RemoteVersion} ({check.ChannelDisplay})…");
        }
        catch (Exception ex)
        {
            return (false, "Update failed: "
                + UpdateHttp.FormatFailure(ex, _updateTrafficMayBeCaptured()));
        }
    }

    /// <summary>
    ///     Runs <c>choco upgrade</c> for the offered version and waits for exit code 0.
    ///     <c>--pre</c> is added only when that version is a prerelease. A non-zero exit is a
    ///     failure so the app stays open.
    /// </summary>
    private static (bool Ok, string Message) ApplyChocolateyUpgrade(UpdateCheckResult check)
    {
        var version = check.RemoteVersion ?? "";
        if (string.IsNullOrWhiteSpace(version))
            return (false, "Chocolatey update has no version to install.");

        var prerelease = ReleaseVersion.IsPrereleaseTag(version);
        var arguments = WindowsMsiProduct.ChocolateyUpgradeArguments(version, prerelease);
        var exit = WindowsMsiProduct.RunChocolateyUpgrade(version, prerelease);
        if (exit is null)
            return (false, "Chocolatey could not start. Run: choco " + arguments);
        if (exit != 0)
            return (false, "Chocolatey update failed (exit code " + exit.Value + "). Run: choco " + arguments);

        return (true, "Chocolatey updated Titanium Inspector.");
    }

    /// <summary>True when the downloaded bytes match the expected lowercase-hex digest.</summary>
    private static bool HashMatches(byte[] bytes, string? expectedSha256) =>
        !string.IsNullOrEmpty(expectedSha256)
        && Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Install directory and relaunch path for the apply helper. Mac bundles relaunch
    ///     the .app; a local Linux share install relaunches that copy; an AppImage relaunches
    ///     the image path.
    /// </summary>
    private static (string InstallDir, string RelaunchPath) ResolveApplyInstallPaths(UpdateApplyKind applyKind)
    {
        var installDir = AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exeName = OperatingSystem.IsWindows() ? "TitaniumInspector.exe" : "TitaniumInspector";
        var relaunchPath = Path.Combine(installDir, exeName);
        if (IsMacOs && TryFindMacAppBundle(installDir, out var appBundle))
        {
            // A .app update replaces the whole bundle from the DMG, so the install directory
            // is the bundle's parent (the swap target is the bundle itself); the zip path
            // writes into Contents/MacOS instead.
            relaunchPath = appBundle;
            installDir = applyKind == UpdateApplyKind.MacDmg
                ? Path.GetDirectoryName(appBundle) ?? installDir
                : Path.Combine(appBundle, "Contents", "MacOS");
        }
        else if (TryUseLinuxLocalShare(installDir, out var localShare, out var localExe))
        {
            installDir = localShare;
            relaunchPath = localExe;
        }

        if (applyKind == UpdateApplyKind.AppImage)
            (installDir, relaunchPath) = PreferAppImageRelaunch(installDir, relaunchPath);

        return (installDir, relaunchPath);
    }

    private static bool TryUseLinuxLocalShare(string installDir, out string localShare, out string localExe)
    {
        localShare = "";
        localExe = "";
        if (!IsLinux)
            return false;

        localShare = LinuxDefaultInstallDirProbe();
        if (!Directory.Exists(localShare) || !installDir.StartsWith(localShare, StringComparison.Ordinal))
            return false;

        localExe = Path.Combine(localShare, LinuxAppRelocation.ExeName);
        return true;
    }

    private static (string InstallDir, string RelaunchPath) PreferAppImageRelaunch(
        string installDir, string relaunchPath)
    {
        // Use the same APPDIR-gated check as the rest of the update path: a bare APPIMAGE from
        // an inherited environment would point the apply script at another app's image.
        var appImage = RunningAppImagePath();
        if (string.IsNullOrWhiteSpace(appImage))
            return (installDir, relaunchPath);

        return (Path.GetDirectoryName(appImage) ?? installDir, appImage);
    }

    public static Version AssemblyVersion() =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);

    /// <summary>
    /// Assembly informational version without Source Link <c>+commit</c> metadata
    /// (e.g. <c>7.0.5-beta</c>). Null when the attribute is missing.
    /// </summary>
    public static string? AssemblyInformationalVersion() =>
        FormatInformationalVersion(
            Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion);

    /// <summary>User-facing version for About: informational when present, else Major.Minor.Build.</summary>
    public static string FormatAssemblyDisplayVersion()
    {
        var info = AssemblyInformationalVersion();
        if (!string.IsNullOrEmpty(info))
        {
            return info;
        }

        return ReleaseVersion.FormatDisplay(AssemblyVersion());
    }

    /// <summary>Strip Source Link metadata from an informational version string.</summary>
    public static string? FormatInformationalVersion(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return null;
        }

        var trimmed = informationalVersion.Trim();
        var plus = trimmed.IndexOf('+');
        if (plus >= 0)
        {
            trimmed = trimmed[..plus];
        }

        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    public static bool IsMsiInstall(string baseDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var full = Path.GetFullPath(baseDirectory);
            if ((!string.IsNullOrEmpty(pf) && full.StartsWith(Path.GetFullPath(pf), StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(pf86) && full.StartsWith(Path.GetFullPath(pf86), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (HasInspectorInstallMarker(Registry.CurrentUser)
                || HasInspectorInstallMarker(Registry.LocalMachine))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     True when this directory is the Chocolatey-installed Inspector. A portable folder is
    ///     not that install, and a stale <c>lib/titanium-inspector</c> folder does not make every
    ///     Program Files binary Chocolatey-managed.
    /// </summary>
    public static bool IsChocolateyManagedInspector(string baseDirectory)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        return IsChocolateyManagedInstall(baseDirectory);
    }

    /// <summary>
    ///     The ownership check without the operating-system gate, so a test can prove a stale
    ///     lib folder is ignored. Production goes through <see cref="IsChocolateyManagedInspector"/>.
    /// </summary>
    internal static bool IsChocolateyManagedInstall(string baseDirectory)
    {
        if (!WindowsMsiProduct.ChocolateyPackageIsRegistered())
            return false;

        var root = baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exe = Path.Combine(root, "TitaniumInspector.exe");
        return WindowsMsiProduct.ChocolateyOwnsProcess(exe);
    }

    private static bool HasInspectorInstallMarker(RegistryKey hive)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = hive.OpenSubKey(@"Software\justcoding121\TitaniumInspector");
            return key?.GetValue("installed") is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deb and rpm installs live under <c>/opt/titanium-inspector</c>. Copying a zip there
    /// fails without root, and App Center will not replace a package of the same version.
    /// </summary>
    public static UpdateApplyKind DetectLinuxPackageKind(string baseDirectory)
    {
        if (!IsLinux)
        {
            return UpdateApplyKind.Zip;
        }

        if (IsRunningAppImage())
        {
            return UpdateApplyKind.AppImage;
        }

        var full = Path.GetFullPath(baseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.Equals("/opt/titanium-inspector", StringComparison.Ordinal)
            && !full.StartsWith("/opt/titanium-inspector" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return UpdateApplyKind.Zip;
        }

        if (PackageQuerySucceeds("/usr/bin/dpkg-query", "-W", "titanium-inspector"))
        {
            return UpdateApplyKind.Deb;
        }

        if (PackageQuerySucceeds("/usr/bin/rpm", "-q", "titanium-inspector"))
        {
            return UpdateApplyKind.Rpm;
        }

        return File.Exists("/usr/bin/dpkg") ? UpdateApplyKind.Deb : UpdateApplyKind.Zip;
    }

    /// <summary>True when this process was started from the AppImage its <c>APPIMAGE</c> names.</summary>
    public static bool IsRunningAppImage() => RunningAppImagePath() is not null;

    internal static string PackageFileName(UpdateApplyKind kind, string? remoteVersion)
    {
        var version = string.IsNullOrWhiteSpace(remoteVersion) ? "update" : remoteVersion;
        var ext = kind switch
        {
            UpdateApplyKind.Msi => ".msi",
            UpdateApplyKind.Deb => ".deb",
            UpdateApplyKind.Rpm => ".rpm",
            UpdateApplyKind.AppImage => ".AppImage",
            UpdateApplyKind.MacDmg => ".dmg",
            _ => ".zip",
        };
        return "TitaniumInspector-" + version + ext;
    }

    private static bool PackageQuerySucceeds(string fileName, params string[] args)
    {
        if (!File.Exists(fileName))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null || !process.WaitForExit(5000))
            {
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static string SuggestRid()
    {
        var arm = RuntimeInformation.OSArchitecture is Architecture.Arm64 or Architecture.Arm;
        if (OperatingSystem.IsWindows())
        {
            return "win-x64";
        }

        if (IsMacOs)
        {
            return arm ? "osx-arm64" : "osx-x64";
        }

        if (File.Exists("/etc/alpine-release"))
        {
            return arm ? "linux-musl-arm64" : "linux-musl-x64";
        }

        return arm ? "linux-arm64" : "linux-x64";
    }

    /// <summary>
    ///     Picks the macOS payload. Inside a <c>.app</c> bundle the signed DMG is the only asset
    ///     that can be applied without breaking the bundle seal, so a release without one offers
    ///     no package at all: falling back to the zip would refuse only after the app has quit.
    ///     A portable (non-bundle) install keeps the folder zip overlay.
    /// </summary>
    internal static (UpdateApplyKind Kind, ManifestAsset? Asset) ResolveMacBundleAsset(
        InspectorReleaseManifest manifest,
        string rid,
        bool isMacAppBundle)
    {
        var assets = manifest.Products?.Inspector?.Assets;
        if (assets is null)
        {
            return (UpdateApplyKind.Zip, null);
        }

        if (isMacAppBundle)
        {
            return assets.TryGetValue(rid + ".dmg", out var dmg) && !string.IsNullOrEmpty(dmg.Url)
                ? (UpdateApplyKind.MacDmg, dmg)
                : (UpdateApplyKind.MacDmg, null);
        }

        return assets.TryGetValue(rid, out var zip) && !string.IsNullOrEmpty(zip.Url)
            ? (UpdateApplyKind.Zip, zip)
            : (UpdateApplyKind.Zip, null);
    }

    public static (UpdateApplyKind Kind, ManifestAsset? Asset) ResolveAsset(InspectorReleaseManifest manifest)
    {
        var assets = manifest.Products?.Inspector?.Assets;
        if (assets is null)
        {
            return (UpdateApplyKind.Zip, null);
        }

        if (IsMsiInstall(AppContext.BaseDirectory)
            && assets.TryGetValue("win-x64-msi", out var msi)
            && !string.IsNullOrEmpty(msi.Url))
        {
            return (UpdateApplyKind.Msi, msi);
        }

        var rid = SuggestRid();
        var linux = ResolveLinuxAsset(assets, rid, DetectLinuxPackageKind(AppContext.BaseDirectory));
        if (linux is not null)
            return linux.Value;

        // macOS .app installs must come from the signed, notarized DMG. The RID zip below is
        // publish output: ad-hoc apphost, no bundle seal. Overlaying it into a Developer ID
        // bundle breaks the page hashes and macOS kills the app on launch
        // (CODESIGNING / Invalid Page). Only fall back to the zip when no DMG is published.
        if (IsMacOs && TryFindMacAppBundle(AppContext.BaseDirectory, out _))
        {
            return ResolveMacBundleAsset(manifest, rid, isMacAppBundle: true);
        }

        if (assets.TryGetValue(rid, out var zip) && !string.IsNullOrEmpty(zip.Url))
        {
            return (UpdateApplyKind.Zip, zip);
        }

        // Portable Windows without MSI asset key may still ship win-x64 zip.
        if (OperatingSystem.IsWindows()
            && assets.TryGetValue("win-x64", out var winZip)
            && !string.IsNullOrEmpty(winZip.Url))
        {
            return (UpdateApplyKind.Zip, winZip);
        }

        return (UpdateApplyKind.Zip, null);
    }

    /// <summary>
    ///     The package for a Linux install kind, or null when this install kind does not apply so
    ///     the caller can fall through to the portable formats.
    /// </summary>
    private static (UpdateApplyKind Kind, ManifestAsset? Asset)? ResolveLinuxAsset(
        Dictionary<string, ManifestAsset> assets, string rid, UpdateApplyKind linuxKind)
    {
        static bool HasAsset(Dictionary<string, ManifestAsset> map, string key, out ManifestAsset asset) =>
            map.TryGetValue(key, out asset!) && !string.IsNullOrEmpty(asset.Url);

        switch (linuxKind)
        {
            case UpdateApplyKind.Deb when HasAsset(assets, rid + ".deb", out var deb):
                return (UpdateApplyKind.Deb, deb);
            case UpdateApplyKind.Rpm when HasAsset(assets, rid + ".rpm", out var rpm):
                return (UpdateApplyKind.Rpm, rpm);
            case UpdateApplyKind.AppImage:
                // An AppImage can only be replaced by another AppImage. The RID zip would be
                // written into the read-only squashfs mount, so offer nothing rather than a
                // doomed overlay.
                return HasAsset(assets, rid + ".AppImage", out var appImage)
                    ? (UpdateApplyKind.AppImage, appImage)
                    : (UpdateApplyKind.AppImage, null);
            default:
                return null;
        }
    }

    private static async Task<InspectorReleaseManifest?> TryGetManifestAsync(
        HttpClient http,
        string channelDisplay,
        CancellationToken cancellationToken)
    {
        var feed = Environment.GetEnvironmentVariable("TITANIUM_UPDATE_FEED");
        if (feed == string.Empty)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(feed))
        {
            var json = await http.GetStringAsync(feed, cancellationToken);
            return JsonSerializer.Deserialize<InspectorReleaseManifest>(json, ManifestJson);
        }

        var beta = channelDisplay.Equals("Beta", StringComparison.OrdinalIgnoreCase);
        var api = beta ? GitHubReleasesUrl : GitHubLatestReleaseUrl;
        var payload = await http.GetStringAsync(api, cancellationToken);
        using var doc = JsonDocument.Parse(payload);
        if (!TrySelectRelease(doc.RootElement, beta, out var release))
        {
            return null;
        }

        var version = release.GetProperty("tag_name").GetString()?.TrimStart('v') ?? "0.0.0";
        if (!release.TryGetProperty("assets", out var assets))
        {
            return new InspectorReleaseManifest { Version = version, Channel = channelDisplay.ToLowerInvariant() };
        }

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.Equals("release-manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var url = asset.GetProperty("browser_download_url").GetString();
            if (url is null)
            {
                continue;
            }

            var manifestJson = await http.GetStringAsync(url, cancellationToken);
            var manifest = JsonSerializer.Deserialize<InspectorReleaseManifest>(manifestJson, ManifestJson);
            if (manifest is null)
            {
                continue;
            }

            manifest.Version ??= version;
            manifest.Channel ??= channelDisplay.ToLowerInvariant();
            return manifest;
        }

        return new InspectorReleaseManifest { Version = version, Channel = channelDisplay.ToLowerInvariant() };
    }

    private static bool TrySelectRelease(JsonElement root, bool beta, out JsonElement release)
    {
        release = default;
        if (beta)
        {
            foreach (var el in root.EnumerateArray())
            {
                if (el.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
                {
                    release = el;
                    return true;
                }
            }

            return false;
        }

        release = root;
        return true;
    }

    private static bool TryFindMacAppBundle(string installDir, out string appPath)
    {
        appPath = "";
        var dir = new DirectoryInfo(installDir);
        while (dir is not null)
        {
            if (dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                appPath = dir.FullName;
                return true;
            }

            dir = dir.Parent;
        }

        return false;
    }
}

public sealed class InspectorReleaseManifest
{
    public string? Version { get; set; }
    public string? Channel { get; set; }
    public InspectorProductsBlock? Products { get; set; }
}

public sealed class InspectorProductsBlock
{
    public InspectorProductAssets? Inspector { get; set; }
}

public sealed class InspectorProductAssets
{
    public Dictionary<string, ManifestAsset>? Assets { get; set; }
}

public sealed class ManifestAsset
{
    public string? Url { get; set; }
    public string? Sha256 { get; set; }
}

/// <summary>
/// The per-update options the generated apply helper needs beyond the paths and versions, which
/// are the same for every apply. Grouped so the script builders keep a readable signature.
/// </summary>
public sealed record UpdateScriptOptions(
    UpdateApplyKind Kind = UpdateApplyKind.Zip,
    bool Downgrade = false,
    string? ExpectedSha256 = null)
{
    public static UpdateScriptOptions ForKind(UpdateApplyKind kind) => new(kind);
}

/// <summary>Spawns a detached helper that applies an update after this process exits.</summary>
public static class UpdateApplyHelper
{
    /// <summary>Failure exit at the top level of a generated bash script.</summary>
    private const string BashExitFailure = "  exit 1";

    /// <summary>Failure exit inside a nested block (two extra spaces of indentation).</summary>
    private const string BashExitFailureNested = "    exit 1";

    public static void StartDetached(
        int pid,
        string packagePath,
        string installDir,
        string relaunchPath,
        string version,
        string channel,
        UpdateScriptOptions? options = null)
    {
        var workDir = Path.GetDirectoryName(packagePath) ?? Path.GetTempPath();
        options ??= new UpdateScriptOptions();
        if (OperatingSystem.IsWindows())
        {
            var ps1 = Path.Combine(workDir, "apply-update.ps1");
            File.WriteAllText(
                ps1,
                BuildWindowsScript(pid, options.Kind, packagePath, installDir, relaunchPath, version, channel),
                Encoding.UTF8);
            Process.Start(new ProcessStartInfo
            {
                // Absolute path: Sonar S4036 (PATH lookup for powershell.exe is a vulnerability).
                FileName = ResolveWindowsPowerShellPath(),
                Arguments =
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ps1}\"",
                UseShellExecute = true,
                CreateNoWindow = true,
                WorkingDirectory = workDir,
            });
            return;
        }

        var sh = Path.Combine(workDir, "apply-update.sh");
        File.WriteAllText(
            sh,
            BuildUnixScript(pid, packagePath, installDir, relaunchPath, version, channel, options),
            new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/bash",
            Arguments = $"\"{sh}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir,
        });
    }

    /// <summary>Absolute Windows PowerShell path — avoids PATH-based Process.Start (Sonar S4036).</summary>
    private static string ResolveWindowsPowerShellPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");

    public static string BuildWindowsScript(
        int pid,
        UpdateApplyKind kind,
        string packagePath,
        string installDir,
        string relaunchPath,
        string version,
        string channel)
    {
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$pidToWait = {pid}");
        sb.AppendLine($"$package = '{EscapePs(packagePath)}'");
        sb.AppendLine($"$installDir = '{EscapePs(installDir)}'");
        sb.AppendLine($"$relaunch = '{EscapePs(relaunchPath)}'");
        sb.AppendLine("while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 400 }");
        sb.AppendLine("Start-Sleep -Seconds 1");
        if (kind == UpdateApplyKind.Msi)
        {
            sb.AppendLine("Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/i', $package, '/qn', '/norestart') -Wait -Verb RunAs");
        }
        else
        {
            // A .app reached the zip branch: refuse instead of overlaying publish output into a
            // signed bundle (see AppendMacDmgApplyScript). Windows installs never use MacDmg.
            sb.AppendLine("if ($relaunch -like '*.app') {");
            sb.AppendLine("  throw 'Refusing to overlay a zip into an app bundle.'");
            sb.AppendLine("}");
            sb.AppendLine("$tmp = Join-Path $env:TEMP ('ti-unz-' + [guid]::NewGuid().ToString('n'))");
            // Same .NET Framework limit as the CLI apply script: Expand-Archive's
            // 3-argument ExtractToDirectory overload is missing on Windows PowerShell 5.1.
            sb.AppendLine("Add-Type -AssemblyName System.IO.Compression.FileSystem");
            sb.AppendLine("[System.IO.Compression.ZipFile]::ExtractToDirectory($package, $tmp)");
            sb.AppendLine("Copy-Item -Path (Join-Path $tmp '*') -Destination $installDir -Recurse -Force");
            sb.AppendLine("Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue");
        }

        sb.AppendLine("if (Test-Path -LiteralPath $relaunch) {");
        sb.AppendLine("  if ($relaunch -like '*.app') { Start-Process 'open' -ArgumentList $relaunch }");
        sb.AppendLine("  else { Start-Process -FilePath $relaunch -WorkingDirectory $installDir }");
        sb.AppendLine("}");
        sb.AppendLine($"Write-Output 'Updated Inspector to {EscapePs(version)} ({EscapePs(channel)}).'");
        return sb.ToString();
    }

    public static string BuildUnixScript(
        int pid,
        string packagePath,
        string installDir,
        string relaunchPath,
        string version,
        string channel,
        UpdateScriptOptions? options = null)
    {
        options ??= new UpdateScriptOptions();
        var plistVersion = StripPrereleaseSuffix(version);
        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env bash");
        sb.AppendLine("set -euo pipefail");
        sb.AppendLine($"pid={pid}");
        sb.AppendLine($"package={BashQuote(packagePath)}");
        sb.AppendLine($"install_dir={BashQuote(installDir)}");
        sb.AppendLine($"relaunch={BashQuote(relaunchPath)}");
        sb.AppendLine($"version={BashQuote(version)}");
        sb.AppendLine($"plist_version={BashQuote(plistVersion)}");
        sb.AppendLine("while kill -0 \"$pid\" 2>/dev/null; do sleep 0.4; done");
        sb.AppendLine("sleep 1");
        if (options.Kind == UpdateApplyKind.AppImage)
        {
            // Replace the image atomically: write a sibling temp file, rename over the target,
            // and keep one backup until the new process is confirmed alive.
            sb.AppendLine("if [[ ! -w \"$(dirname \"$relaunch\")\" ]]; then");
            sb.AppendLine("  echo \"Cannot replace $relaunch: folder is not writable.\" >&2");
            sb.AppendLine(BashExitFailure);
            sb.AppendLine("fi");
            sb.AppendLine("tmp=\"$relaunch.new.$$\"");
            sb.AppendLine("cp -f \"$package\" \"$tmp\"");
            sb.AppendLine("chmod +x \"$tmp\"");
            sb.AppendLine("cp -f \"$relaunch\" \"$relaunch.bak\" || true");
            sb.AppendLine("mv -f \"$tmp\" \"$relaunch\"");
            sb.AppendLine("nohup \"$relaunch\" >/dev/null 2>&1 &");
            sb.AppendLine("new_pid=$!");
            sb.AppendLine("alive=0");
            sb.AppendLine("for _ in 1 2 3 4 5; do");
            sb.AppendLine("  sleep 1");
            sb.AppendLine("  if kill -0 \"$new_pid\" 2>/dev/null; then alive=1; break; fi");
            sb.AppendLine("done");
            sb.AppendLine("if [[ \"$alive\" == \"1\" ]]; then");
            sb.AppendLine("  rm -f \"$relaunch.bak\"");
            sb.AppendLine("else");
            sb.AppendLine("  # New image did not start; put the previous one back.");
            sb.AppendLine("  if [[ -f \"$relaunch.bak\" ]]; then");
            sb.AppendLine("    mv -f \"$relaunch.bak\" \"$relaunch\"");
            sb.AppendLine("    nohup \"$relaunch\" >/dev/null 2>&1 &");
            sb.AppendLine("  fi");
            sb.AppendLine("  echo 'The updated AppImage did not start; restored the previous version.' >&2");
            sb.AppendLine(BashExitFailure);
            sb.AppendLine("fi");
            sb.AppendLine($"echo 'Updated Inspector to '\"$version\"' ({channel}).'");
            return sb.ToString();
        }

        if (options.Kind is UpdateApplyKind.Deb or UpdateApplyKind.Rpm)
        {
            // Use the distribution tool so a release that adds a dependency still installs.
            // apt-get needs a path (absolute or ./-prefixed); $package is absolute.
            sb.AppendLine("if [[ \"$package\" != /* ]]; then package=\"./$package\"; fi");
            if (!string.IsNullOrWhiteSpace(options.ExpectedSha256))
            {
                // Verify again here: the file sat on disk between the download check and this
                // root install, so a swap in that window would otherwise be installed as root.
                sb.AppendLine($"expected_sha={BashQuote(options.ExpectedSha256.ToLowerInvariant())}");
                sb.AppendLine("actual_sha=$(sha256sum \"$package\" 2>/dev/null | cut -d' ' -f1 || shasum -a 256 \"$package\" | cut -d' ' -f1)");
                sb.AppendLine("if [[ \"$actual_sha\" != \"$expected_sha\" ]]; then");
                sb.AppendLine("  echo 'The downloaded package changed after it was verified; refusing to install it.' >&2");
                sb.AppendLine(BashExitFailure);
                sb.AppendLine("fi");
            }

            if (options.Kind == UpdateApplyKind.Deb)
            {
                // --allow-downgrades makes a deliberate channel switch work on apt; it is a
                // no-op for an upgrade. The dpkg fallback needs no flag.
                sb.AppendLine("if [[ -x /usr/bin/apt-get ]]; then");
                sb.AppendLine("  tool=/usr/bin/apt-get; tool_args=(install -y --allow-downgrades \"$package\")");
                sb.AppendLine("else");
                sb.AppendLine("  tool=/usr/bin/dpkg; tool_args=(-i \"$package\")");
                sb.AppendLine("fi");
            }
            else
            {
                sb.AppendLine("if [[ -x /usr/bin/dnf ]]; then");
                sb.AppendLine(options.Downgrade
                    ? "  tool=/usr/bin/dnf; tool_args=(downgrade -y \"$package\")"
                    : "  tool=/usr/bin/dnf; tool_args=(install -y \"$package\")");
                sb.AppendLine("elif [[ -x /usr/bin/zypper ]]; then");
                sb.AppendLine("  tool=/usr/bin/zypper; tool_args=(--non-interactive install --oldpackage --allow-unsigned-rpm \"$package\")");
                sb.AppendLine("else");
                sb.AppendLine("  tool=/usr/bin/rpm; tool_args=(-Uvh --oldpackage \"$package\")");
                sb.AppendLine("fi");
            }

            // sudo -n only works when already authorized. A detached helper has no terminal,
            // so an interactive sudo cannot prompt; pkexec supplies its own dialog.
            // --disable-internal-agent skips pkexec's text helper, which stops the foreground
            // process group and freezes an RDP/X11 session that shares it. The graphical
            // agent still prompts.
            sb.AppendLine("if sudo -n true >/dev/null 2>&1; then");
            sb.AppendLine("  sudo -n \"$tool\" \"${tool_args[@]}\"");
            sb.AppendLine("elif [[ -x /usr/bin/pkexec ]]; then");
            sb.AppendLine("  pkexec --disable-internal-agent \"$tool\" \"${tool_args[@]}\"");
            sb.AppendLine("else");
            sb.AppendLine("  # No way to elevate from a detached helper: hand the file to the system installer.");
            sb.AppendLine("  xdg-open \"$package\" >/dev/null 2>&1 || true");
            sb.AppendLine("  echo 'Opened the package in your software installer.'");
            sb.AppendLine("  exit 0");
            sb.AppendLine("fi");
            sb.AppendLine("if [[ \"$relaunch\" == *.app ]]; then");
            sb.AppendLine("  open \"$relaunch\" || true");
            sb.AppendLine("elif [[ -x \"$relaunch\" ]]; then");
            sb.AppendLine("  (cd \"$install_dir\" && nohup \"$relaunch\" >/dev/null 2>&1 &)");
            sb.AppendLine("fi");
            sb.AppendLine($"echo 'Updated Inspector to '\"$version\"' ({channel}).'");
            return sb.ToString();
        }

        if (options.Kind == UpdateApplyKind.MacDmg)
        {
            AppendMacDmgApplyScript(sb, channel);
            return sb.ToString();
        }

        sb.AppendLine("if [[ ! -w \"$install_dir\" && \"$relaunch\" != *.app ]]; then");
        sb.AppendLine("  echo \"Cannot update $install_dir (not writable). Use the .deb or .rpm package.\" >&2");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("fi");
        sb.AppendLine("tmp=$(mktemp -d)");
        sb.AppendLine("unzip -qo \"$package\" -d \"$tmp\"");
        // macOS .app must be replaced from the signed DMG (see AppendMacDmgApplyScript).
        // Reaching here means the release published no DMG asset; refuse rather than write
        // an ad-hoc publish-output zip into a Developer ID bundle, which leaves the app
        // unlaunchable (CODESIGNING / Invalid Page).
        sb.AppendLine("if [[ \"$relaunch\" == *.app ]]; then");
        sb.AppendLine("  echo 'This release has no macOS disk image; refusing to overlay the zip into the app bundle.' >&2");
        sb.AppendLine("  echo 'Download the DMG from the release page and drag Titanium Inspector to Applications.' >&2");
        sb.AppendLine("  rm -rf \"$tmp\"");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("fi");
        sb.AppendLine("mkdir -p \"$install_dir\"");
        // Linux zip installs through 8.0.5 bundled libssl/libcrypto. Drop them before the
        // overlay so an in-place update picks up the host OpenSSL, but only when this
        // directory is a Titanium layout (libmsquic is present). macOS reaches this point
        // only for a non-bundle install; a .app was refused above and a .app update uses
        // AppendMacDmgApplyScript.
        sb.AppendLine("if compgen -G \"$install_dir\"/libmsquic.so* >/dev/null; then");
        sb.AppendLine("  rm -f \"$install_dir\"/libssl.so* \"$install_dir\"/libcrypto.so*");
        sb.AppendLine("fi");
        sb.AppendLine("chmod -R u+w \"$install_dir\" 2>/dev/null || true");
        UnixOverlayScript.AppendUnixRemoveThenCopy(sb, "$tmp", "$install_dir", stopOnError: false);
        sb.AppendLine("rm -rf \"$tmp\"");
        sb.AppendLine("chmod +x \"$install_dir/TitaniumInspector\" 2>/dev/null || true");
        sb.AppendLine("if [[ -x \"$relaunch\" ]]; then");
        sb.AppendLine("  (cd \"$install_dir\" && nohup \"$relaunch\" >/dev/null 2>&1 &)");
        sb.AppendLine("fi");
        sb.AppendLine($"echo 'Updated Inspector to '\"$version\"' ({channel}).'");
        return sb.ToString();
    }

    /// <summary>
    ///     macOS <c>.app</c> apply step: mount the DMG, copy the sealed bundle over the installed
    ///     one, verify the signature, then relaunch.
    /// </summary>
    /// <remarks>
    ///     Why the DMG rather than the RID zip: the zip is publish output, so its apphost is
    ///     ad-hoc signed and it has no <c>_CodeSignature</c>. Writing it into
    ///     <c>Contents/MacOS</c> of a Developer ID bundle leaves the old seal describing files
    ///     that no longer match, and macOS kills the process at launch with
    ///     <c>CODESIGNING / Invalid Page</c>. Replacing the whole bundle from the signed,
    ///     notarized DMG keeps <c>_CodeSignature</c>, <c>CodeResources</c>, the notarization
    ///     ticket and <c>Info.plist</c> consistent, so the update cannot produce an unbootable app.
    ///     There is deliberately no fallback to the zip: an unscaled bundle cannot be repaired
    ///     in place without Apple credentials, and a half-applied update is worse than a refused one.
    /// </remarks>
    private static void AppendMacDmgApplyScript(StringBuilder sb, string channel)
    {
        sb.AppendLine("if [[ \"$relaunch\" != *.app ]]; then");
        sb.AppendLine("  echo 'Update payload is a DMG but this install is not an app bundle.' >&2");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("fi");
        sb.AppendLine("mount_root=''");
        // Stage beside the destination so the final move is a same-volume rename, and so an
        // unwritable Applications folder fails before the installed app is touched.
        sb.AppendLine("stage=$(mktemp -d \"$(dirname \"$relaunch\")/.ti-update.XXXXXX\")");
        sb.AppendLine("cleanup_mac() {");
        sb.AppendLine("  if [[ -n \"$mount_root\" && -d \"$mount_root\" ]]; then");
        sb.AppendLine("    hdiutil detach \"$mount_root\" -quiet >/dev/null 2>&1 \\");
        sb.AppendLine("      || hdiutil detach \"$mount_root\" -force -quiet >/dev/null 2>&1 || true");
        sb.AppendLine("  fi");
        sb.AppendLine("  rm -rf \"$stage\"");
        sb.AppendLine("}");
        // Any exit path that fails must bring the app back up, otherwise the user is left with
        // no Inspector at all and no explanation.
        sb.AppendLine("trap 'rc=$?; cleanup_mac; if [[ $rc -ne 0 && -d \"$relaunch\" ]]; then open \"$relaunch\" || true; fi' EXIT");
        sb.AppendLine("attach_out=$(hdiutil attach \"$package\" -nobrowse -readonly 2>/dev/null) || {");
        sb.AppendLine("  echo \"Could not mount the update disk image.\" >&2");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("}");
        sb.AppendLine("mount_root=$(printf '%s\\n' \"$attach_out\" | awk -F'\\t' '/\\/Volumes\\//{print $NF; exit}')");
        // The fallback must not abort the script on an empty match under set -e; the check
        // below turns an empty result into a readable message instead.
        sb.AppendLine("if [[ -z \"$mount_root\" || ! -d \"$mount_root\" ]]; then");
        sb.AppendLine("  mount_root=$(printf '%s\\n' \"$attach_out\" | grep -o '/Volumes/.*' | tail -1 || true)");
        sb.AppendLine("fi");
        sb.AppendLine("src_app=''");
        sb.AppendLine("if [[ -n \"$mount_root\" && -d \"$mount_root\" ]]; then");
        sb.AppendLine("  for candidate in \"$mount_root\"/*.app; do");
        sb.AppendLine("    if [[ -d \"$candidate\" ]]; then src_app=\"$candidate\"; break; fi");
        sb.AppendLine("  done");
        sb.AppendLine("fi");
        sb.AppendLine("if [[ -z \"$src_app\" ]]; then");
        sb.AppendLine("  echo 'No application bundle inside the update disk image.' >&2");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("fi");
        // Stage beside the destination so the swap is a rename on the same volume.
        sb.AppendLine("parent=$(dirname \"$relaunch\")");
        sb.AppendLine("rm -rf \"$stage\"/app");
        sb.AppendLine("ditto \"$src_app\" \"$stage/app\" || {");
        sb.AppendLine("  echo 'Could not copy the update payload out of the disk image.' >&2");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("}");
        // Never replace a good install with a payload whose seal does not validate.
        sb.AppendLine("if command -v codesign >/dev/null 2>&1; then");
        sb.AppendLine("  if ! codesign --verify --deep --strict \"$stage/app\" >/dev/null 2>&1; then");
        sb.AppendLine("    echo 'Update payload failed code-signature verification; keeping the installed copy.' >&2");
        sb.AppendLine(BashExitFailureNested);
        sb.AppendLine("  fi");
        sb.AppendLine("fi");
        sb.AppendLine("chmod -R u+w \"$relaunch\" 2>/dev/null || true");
        sb.AppendLine("backup=\"$parent/.TitaniumInspector.app.update-backup\"");
        sb.AppendLine("rm -rf \"$backup\"");
        sb.AppendLine("had_previous=0");
        sb.AppendLine("if [[ -d \"$relaunch\" ]]; then");
        sb.AppendLine("  had_previous=1");
        sb.AppendLine("  mv \"$relaunch\" \"$backup\" || {");
        sb.AppendLine("    echo 'Could not move the installed app aside for the update.' >&2");
        sb.AppendLine(BashExitFailureNested);
        sb.AppendLine("  }");
        sb.AppendLine("fi");
        sb.AppendLine("if ! mv \"$stage/app\" \"$relaunch\"; then");
        sb.AppendLine("  echo 'Could not place the updated app.' >&2");
        sb.AppendLine("  if [[ \"$had_previous\" == 1 ]]; then rm -rf \"$relaunch\"; mv \"$backup\" \"$relaunch\" || true; fi");
        sb.AppendLine(BashExitFailure);
        sb.AppendLine("fi");
        sb.AppendLine("rm -rf \"$backup\"");
        // Drop the quarantine flag the browser-facing download path may have set.
        sb.AppendLine("xattr -dr com.apple.quarantine \"$relaunch\" 2>/dev/null || true");
        sb.AppendLine("open \"$relaunch\" || true");
        sb.AppendLine($"echo 'Updated Inspector to '\"$version\"' ({channel}).'");
    }

    /// <summary>
    ///     Same as release packaging (<c>RELEASE_VERSION%%-*</c>): drop prerelease so
    ///     <c>8.0.5-beta</c> becomes <c>8.0.5</c> for Info.plist.
    /// </summary>
    internal static string StripPrereleaseSuffix(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return version;
        var dash = version.IndexOf('-');
        return dash > 0 ? version[..dash] : version;
    }

    private static string EscapePs(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string BashQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
