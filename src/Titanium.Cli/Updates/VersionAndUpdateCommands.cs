using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Titanium.Cli.Config;
using Titanium.Cli.Http3;
using Titanium.Cli.Service;
using Titanium.Web.Proxy.Abstractions.Updates;

namespace Titanium.Cli.Updates;

internal static class VersionCommand
{
    internal const string StableChannel = "stable";

    public static async Task<int> ExecuteAsync(string[] args)
    {
        if (CliHelp.RequestsHelp(args.AsSpan(1)))
        {
            return PrintHelp();
        }

        var check = args.Contains("--check", StringComparer.OrdinalIgnoreCase);
        var plus = args.Contains("--plus", StringComparer.OrdinalIgnoreCase);

        if (!TryResolveChannel(args, out var channel, out var channelError))
        {
            AsyncConsole.WriteError(channelError!);
            return 1;
        }

        var channelDisplay = FormatChannel(channel);
        PrintLocalVersions(plus);

        if (!check)
        {
            return 0;
        }

        var client = new UpdateFeedClient(channel);
        var (manifest, feedError) = await client.TryGetManifestWithErrorAsync();
        if (manifest is null)
        {
            AsyncConsole.WriteError(feedError ?? "Unable to query update feed.");
            return 1;
        }

        var local = typeof(Program).Assembly.GetName().Version ?? new Version(0, 0);
        var remoteText = ReleaseVersion.NormalizeTag(manifest.Version);
        var localInfo = AssemblyInformationalVersion();
        var (installedTag, installedChannel) = UpdateCommand.ReadCliIdentity();
        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(local, localInfo, installedTag);
        var localDisplay = string.IsNullOrEmpty(localInfo)
            ? ReleaseVersion.FormatDisplay(local)
            : localLabel;

        AsyncConsole.WriteLine($"Remote Cli ({channelDisplay}): {remoteText}");
        AsyncConsole.WriteLine($"Local Cli: {localDisplay} → remote {remoteText} ({channelDisplay})");

        var exit = 0;
        if (ShouldInstallCliRelease(
                local, remoteText, channelDisplay, installedTag, installedChannel, localInfo))
        {
            AsyncConsole.WriteLine(
                $"A newer Cli build is available ({localDisplay} → {remoteText}, {channelDisplay}). Run: titanium update --channel {channel}");
            exit = 2;
        }
        else if (ReleaseVersion.CompareReleaseTags(localLabel, remoteText) > 0
                 && !ReleaseVersion.IsPrereleaseTag(remoteText))
        {
            AsyncConsole.WriteLine(
                $"Local Cli {localDisplay} is newer than {channelDisplay} {remoteText}.");
        }
        else if (channelDisplay.Equals("beta", StringComparison.OrdinalIgnoreCase)
                 && ReleaseVersion.IsPrereleaseTag(remoteText)
                 && !ReleaseVersion.IsPrereleaseTag(localLabel)
                 && ReleaseVersion.ParseComparable(localLabel) == ReleaseVersion.ParseComparable(remoteText))
        {
            AsyncConsole.WriteLine(
                $"No newer Beta than your current build ({localLabel}). Latest Beta is {remoteText}.");
        }
        else
        {
            AsyncConsole.WriteLine($"Cli is up to date ({remoteText}, {channelDisplay}).");
        }

        if (plus)
        {
            exit = Math.Max(exit, PrintPlusCheck(manifest, channel, channelDisplay));
        }

        return exit;
    }

    internal static int PrintHelp()
    {
        AsyncConsole.WriteLine("""
            titanium version [--check] [--plus] [--channel stable|beta]

              (default)   Print local Cli / Core / Abstractions / Configuration versions.
              --check     Compare local Cli (and optionally Plus) to the update feed.
              --plus      Include Plus DLL version (with or without --check).
              --channel   stable (default) or beta. Also: TITANIUM_UPDATE_CHANNEL.

            Exit codes with --check: 0 up to date, 2 update available, 1 feed error.
            """);
        CliHelp.WriteDocsFooter();
        return 0;
    }

    private static int PrintPlusCheck(ReleaseManifest manifest, string channel, string channelDisplay)
    {
        var plusLocal = TryGetLocalPlusVersion();
        var plusInfo = TryGetLocalPlusInformationalVersion();
        var plusRemoteText = ReleaseVersion.NormalizeTag(
            manifest.Products?.Plus?.Version ?? manifest.Version);

        if (plusLocal is null)
        {
            AsyncConsole.WriteLine(
                $"Plus is not installed. Run: titanium update --plus --channel {channel}");
            return 2;
        }

        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(plusLocal, plusInfo, null);
        var plusLocalDisplay = string.IsNullOrEmpty(plusInfo)
            ? ReleaseVersion.FormatDisplay(plusLocal)
            : localLabel;
        AsyncConsole.WriteLine($"Local Plus: {plusLocalDisplay} → remote {plusRemoteText} ({channelDisplay})");

        if (ShouldInstallPlusRelease(plusLocal, plusRemoteText, plusInfo))
        {
            AsyncConsole.WriteLine(
                $"A newer Plus build is available ({plusLocalDisplay} → {plusRemoteText}, {channelDisplay}). Run: titanium update --plus --channel {channel}");
            return 2;
        }

        if (ReleaseVersion.CompareReleaseTags(localLabel, plusRemoteText) > 0)
        {
            AsyncConsole.WriteLine(
                $"Local Plus {plusLocalDisplay} is newer than {channelDisplay} {plusRemoteText}.");
            return 0;
        }

        if (channelDisplay.Equals("beta", StringComparison.OrdinalIgnoreCase)
            && ReleaseVersion.IsPrereleaseTag(plusRemoteText)
            && !ReleaseVersion.IsPrereleaseTag(localLabel)
            && ReleaseVersion.ParseComparable(localLabel) == ReleaseVersion.ParseComparable(plusRemoteText))
        {
            AsyncConsole.WriteLine(
                $"No newer Beta Plus than your current build ({localLabel}). Latest Beta is {plusRemoteText}.");
            return 0;
        }

        AsyncConsole.WriteLine($"Plus is up to date ({plusRemoteText}, {channelDisplay}).");
        return 0;
    }

    internal static Version? TryGetLocalPlusVersion()
    {
        var path = ResolveInstalledPlusDll();
        if (path is null)
            return null;

        try
        {
            return AssemblyName.GetAssemblyName(path).Version;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Plus assembly in use: the plugin directory on Linux, otherwise beside the CLI.
    /// Returns null when Plus is not installed anywhere we look.
    /// </summary>
    internal static string? ResolveInstalledPlusDll()
    {
        foreach (var directory in PlusPaths.SearchDirectories())
        {
            var candidate = Path.Combine(directory, "Titanium.Plus.dll");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    internal static string? TryGetLocalPlusInformationalVersion()
    {
        // Same DLL the version check reads. On Linux that is the plugin directory, not the
        // directory beside the CLI, so this used to come back null.
        var path = ResolveInstalledPlusDll();
        if (path is null)
        {
            return null;
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return FormatInformationalVersion(info.ProductVersion);
        }
        catch
        {
            return null;
        }
    }

    private static void PrintLocalVersions(bool includePlus)
    {
        static void Print(string name, Assembly? asm)
        {
            var ver = asm?.GetName().Version;
            AsyncConsole.WriteLine($"{name}: {(ver is null ? "(not loaded)" : ReleaseVersion.FormatDisplay(ver))}");
        }

        Print("Cli", typeof(Program).Assembly);
        Print("Core", typeof(Titanium.Web.Proxy.ProxyServer).Assembly);
        Print("Abstractions", typeof(Titanium.Web.Proxy.Abstractions.ReverseProxyOptions).Assembly);
        Print("Configuration", typeof(Titanium.Web.Proxy.Configuration.TwpConfigLoader).Assembly);

        if (includePlus || ResolveInstalledPlusDll() is not null)
        {
            var module = PlusLoader.TryLoad(out var warning);
            if (warning is not null)
            {
                AsyncConsole.WriteLine($"Plus: {warning}");
            }
            else if (module is not null)
            {
                AsyncConsole.WriteLine(
                    $"Plus: {ReleaseVersion.FormatDisplay(module.GetType().Assembly.GetName().Version)} (RequiredAbstractions={module.RequiredAbstractionsVersion})");
            }
            else
            {
                AsyncConsole.WriteLine("Plus: not present");
            }
        }
    }

    /// <summary>Parse --channel; returns false when the value is not stable/beta.</summary>
    internal static bool TryResolveChannel(string[] args, out string channel, out string? error)
    {
        channel = StableChannel;
        error = null;
        string? raw = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--channel" && i + 1 < args.Length)
            {
                raw = args[i + 1].Trim().ToLowerInvariant();
                break;
            }
        }

        raw ??= (Environment.GetEnvironmentVariable("TITANIUM_UPDATE_CHANNEL") ?? StableChannel).Trim().ToLowerInvariant();
        if (raw is not (StableChannel or "beta"))
        {
            error = $"Unknown channel '{raw}'. Use --channel stable or --channel beta.";
            return false;
        }

        channel = raw;
        return true;
    }

    internal static string ParseChannel(string[] args)
    {
        if (TryResolveChannel(args, out var channel, out _))
        {
            return channel;
        }

        // Legacy tests / callers: invalid values previously fell through as stable via FormatChannel.
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--channel" && i + 1 < args.Length)
            {
                return args[i + 1].Trim().ToLowerInvariant();
            }
        }

        return (Environment.GetEnvironmentVariable("TITANIUM_UPDATE_CHANNEL") ?? StableChannel).Trim().ToLowerInvariant();
    }

    internal static string FormatChannel(string channel) =>
        channel.Equals("beta", StringComparison.OrdinalIgnoreCase) ? "beta" : StableChannel;

    internal static string StripPrerelease(string? version) => ReleaseVersion.StripPrerelease(version);

    /// <summary>
    /// Whether CLI should install the remote release. Same-core prerelease is never newer than a
    /// release (Stable 7.0.5 is not replaced by 7.0.5-beta). Beta→Stable at the same core is offered.
    /// </summary>
    internal static bool ShouldInstallCliRelease(
        Version local,
        string remoteText,
        string channelDisplay,
        string? installedReleaseTag,
        string? installedReleaseChannel,
        string? localInformationalVersion = null)
    {
        remoteText = ReleaseVersion.NormalizeTag(remoteText);
        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(
            local, localInformationalVersion, installedReleaseTag);

        if (localLabel.Equals(remoteText, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ReleaseVersion.IsRemoteNewer(localLabel, remoteText))
        {
            return true;
        }

        var remoteSemver = ReleaseVersion.ParseComparable(remoteText);
        var localSemver = ReleaseVersion.ToComparable(local);
        if (remoteSemver != localSemver)
        {
            return false;
        }

        // Same core: Stable supersedes known local beta.
        if (!ReleaseVersion.IsPrereleaseTag(remoteText) && ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            return true;
        }

        // Never Stable → same-core beta.
        if (ReleaseVersion.IsPrereleaseTag(remoteText) && !ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            return false;
        }

        _ = channelDisplay;
        _ = installedReleaseChannel;
        return false;
    }

    /// <summary>Whether Plus DLL should be installed/replaced from the feed.</summary>
    internal static bool ShouldInstallPlusRelease(
        Version? localPlusVersion,
        string remoteText,
        string? localInformationalVersion = null)
    {
        remoteText = ReleaseVersion.NormalizeTag(remoteText);
        if (localPlusVersion is null)
        {
            return true;
        }

        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(
            localPlusVersion, localInformationalVersion, null);
        if (localLabel.Equals(remoteText, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ReleaseVersion.IsRemoteNewer(localLabel, remoteText))
        {
            return true;
        }

        // Same core: Stable supersedes known local beta Plus.
        if (!ReleaseVersion.IsPrereleaseTag(remoteText) && ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            return true;
        }

        return false;
    }

    internal static string? AssemblyInformationalVersion() =>
        FormatInformationalVersion(
            typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion);

    internal static string? FormatInformationalVersion(string? informationalVersion)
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
}

internal static partial class UpdateCommand
{
    internal const string InstallDirNotWritableMessage =
        "The install directory is not writable. Run the same command with sudo.";

    /// <summary>Package-manager verb shared by dnf, yum, zypper, and apt-get.</summary>
    private const string PackageInstallVerb = "install";

    /// <summary>True when this process can create a file in <paramref name="installDir"/>.</summary>
    internal static bool InstallDirectoryIsWritable(string installDir)
    {
        try
        {
            Directory.CreateDirectory(installDir);
            // The root-owned plugin directory must be readable by every user who runs the CLI;
            // a 0700 folder would break `titanium run` for anyone who is not root.
            if (OperatingSystem.IsLinux()
                && string.Equals(
                    Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(PlusPaths.SystemDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.Ordinal))
            {
                TryWidenSystemDirectory(installDir);
            }
            else if (OperatingSystem.IsLinux())
            {
                TryNarrowUserDirectory(installDir);
            }

            var probe = Path.Combine(installDir, ".plus-write-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Make <c>/var/lib/titanium/plus</c> mode 0755. A root-created directory is 0755 by default
    ///     under the usual umask, but an explicit mode keeps a restrictive umask from producing a
    ///     folder that only root can read.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static void TryWidenSystemDirectory(string installDir)
    {
        try
        {
            var readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                           | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                           | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            if (File.GetUnixFileMode(installDir) != readable)
                File.SetUnixFileMode(installDir, readable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or ArgumentException)
        {
            // Best effort; a permission problem surfaces on the write probe below.
        }
    }

    /// <summary>
    ///     Make the user plugin directory mode 0755. <see cref="Directory.CreateDirectory(string)"/>
    ///     honours the ambient umask, and Ubuntu's default <c>umask 0002</c> produces 0775. The loader
    ///     refuses a group-writable plugin directory on purpose: any member of the group could plant a
    ///     DLL the CLI then loads. Setting the mode here fixes the install instead of relaxing that
    ///     check, and 0755 still lets the owner write.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static void TryNarrowUserDirectory(string installDir)
    {
        try
        {
            var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            if (File.GetUnixFileMode(installDir) != ownerOnly)
                File.SetUnixFileMode(installDir, ownerOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or ArgumentException)
        {
            // Best effort; the loader still refuses a group-writable directory.
        }
    }

    private static string CliIdentityPath => CliLicenseNotice.IdentityPath;

    /// <summary>
    ///     True when <c>--accept-license</c> was passed on this run. A process-wide flag because the
    ///     Plus install happens several calls deep and threading it through every signature would
    ///     touch unrelated update paths.
    /// </summary>
    internal static bool LicenseAcceptRequested { get; set; }

    public static async Task<int> ExecuteAsync(string[] args)
    {
        if (CliHelp.RequestsHelp(args.AsSpan(1)))
        {
            return PrintHelp();
        }

        var plus = args.Contains("--plus", StringComparer.OrdinalIgnoreCase);
        LicenseAcceptRequested = args.Contains(PlusLicense.AcceptFlag, StringComparer.OrdinalIgnoreCase);
        var removePlus = args.Contains("--remove-plus", StringComparer.OrdinalIgnoreCase);
        if (plus && removePlus)
        {
            AsyncConsole.WriteError("Use either --plus or --remove-plus, not both.");
            return 1;
        }

        if (removePlus)
        {
            if (await ServiceCommand.IsDefaultServiceRunningAsync().ConfigureAwait(false))
            {
                AsyncConsole.WriteError(
                    "Warning: the Titanium OS service appears to be running. Stop it before removing Plus " +
                    "(`titanium service stop`) — Plus files may be locked, and the in-process control plane " +
                    "keeps running until the proxy restarts.");
            }

            return RemovePlus();
        }

        if (!VersionCommand.TryResolveChannel(args, out var channel, out var channelError))
        {
            AsyncConsole.WriteError(channelError!);
            return 1;
        }

        var channelDisplay = VersionCommand.FormatChannel(channel);

        if (await ServiceCommand.IsDefaultServiceRunningAsync().ConfigureAwait(false))
        {
            AsyncConsole.WriteError(
                "Warning: the Titanium OS service appears to be running. Stop it before updating " +
                "(`titanium service stop`), then run update again, then `titanium service start`.");
        }

        AsyncConsole.WriteLine(plus
            ? $"Checking Plus updates ({channelDisplay})…"
            : $"Checking for updates ({channelDisplay})…");

        var client = new UpdateFeedClient(channel);
        var (manifest, feedError) = await client.TryGetManifestWithErrorAsync();
        if (manifest is null)
        {
            AsyncConsole.WriteError(feedError ?? "Unable to query update feed.");
            return 1;
        }

        if (plus)
        {
            return await UpdatePlusAsync(manifest, channelDisplay);
        }

        return await UpdateCliAsync(manifest, channelDisplay);
    }

    internal static int PrintHelp()
    {
        AsyncConsole.WriteLine("""
            titanium update [--plus] [--remove-plus] [--accept-license] [--channel stable|beta]

              (default)      Download and install a newer CLI zip when the feed is ahead.
              --plus         Install or update the Plus bundle beside the CLI.
              --remove-plus  Delete Plus files beside the CLI (no network).
              --accept-license
                             Accept the Plus license terms. Required to install Plus in a script or
                             CI; on a terminal you are prompted instead.
              --channel      stable (default) or beta. Also: TITANIUM_UPDATE_CHANNEL.

            A winget, Chocolatey, or Homebrew install is upgraded with that manager, not by
            replacing files. If an OS service is running, stop it first so the exe can be replaced.
            Plus is PolyForm Noncommercial — not for commercial use. The software is provided as is;
            as far as the law allows, the licensor is not liable for damages arising out of the terms
            or the use of the software. Installing it requires accepting the terms once per terms
            version (prompted, or --accept-license). Disable in config with plus.enabled: false; use
            --remove-plus to delete the Plus files from disk.
            """);
        CliHelp.WriteDocsFooter();
        return 0;
    }

    private static async Task<int> UpdateCliAsync(ReleaseManifest manifest, string channelDisplay)
    {
        var local = typeof(Program).Assembly.GetName().Version ?? new Version(0, 0);
        var remoteText = ReleaseVersion.NormalizeTag(manifest.Version);
        var (installedTag, installedChannel) = ReadCliIdentity();
        var localInfo = VersionCommand.AssemblyInformationalVersion();
        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(local, localInfo, installedTag);
        var localDisplay = string.IsNullOrEmpty(localInfo)
            ? ReleaseVersion.FormatDisplay(local)
            : localLabel;

        if (!VersionCommand.ShouldInstallCliRelease(
                local, remoteText, channelDisplay, installedTag, installedChannel, localInfo))
        {
            WriteCliAlreadyCurrentMessage(localDisplay, localLabel, remoteText, channelDisplay);
            return 0;
        }

        var rid = ResolveRid();
        CliInstallKind kind;
        try
        {
            kind = CliInstallKindDetector.Detect();
        }
        catch (PackageOwnershipUndecidedException ex)
        {
            // A hung package query must not be treated as "nobody owns this directory" and then
            // overlay a zip on top of a package-managed install.
            AsyncConsole.WriteError(ex.Message);
            return 1;
        }
        var external = CliInstallKindDetector.ExternalUpdateCommand(kind);
        if (external is not null)
        {
            // The manager recorded its own version. Overlaying the feed zip leaves that record
            // behind, and the next upgrade puts the old files back.
            AsyncConsole.WriteError(
                "This install is managed by " + CliInstallKindDetector.PackageManagerFor(kind) +
                ". Titanium will not replace its files. Update with: " + external);
            return 1;
        }

        var assetKey = AssetKeyFor(kind, rid);
        var asset = manifest.Products?.Cli?.Assets?.GetValueOrDefault(assetKey);
        if (asset?.Url is null)
        {
            AsyncConsole.WriteError(
                $"No CLI package for RID {rid} on channel {channelDisplay} (remote {remoteText}).");
            return 1;
        }

        var action = ReleaseVersion.IsRemoteNewer(localLabel, remoteText)
            && ReleaseVersion.ParseComparable(remoteText) > ReleaseVersion.ToComparable(local)
            ? $"Update {localDisplay} → {remoteText} ({channelDisplay})"
            : $"Switching to {remoteText} ({channelDisplay})";
        AsyncConsole.WriteLine($"{action}. Installing…");

        // A channel switch to an older build needs the distribution tool's downgrade flags,
        // otherwise apt/dnf refuse the package outright.
        var downgrade = ReleaseVersion.ParseComparable(remoteText) < ReleaseVersion.ToComparable(local);

        // Package installs are not a directory overlay.
        if (kind is CliInstallKind.Deb or CliInstallKind.Rpm)
            return await UpdatePackageAsync(kind, asset, channelDisplay, downgrade).ConfigureAwait(false);

        AsyncConsole.WriteLine("Downloading…");

        var workDir = Path.Combine(Path.GetTempPath(), "TitaniumCli-update");
        Directory.CreateDirectory(workDir);
        var destZip = Path.Combine(workDir, $"Titanium.Cli-{rid}-{remoteText}.zip");

        var downloadRc = await DownloadVerifiedAssetAsync(asset, destZip, "SHA256 mismatch — aborting update.");
        if (downloadRc != 0)
            return downloadRc;

        var installDir = AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relaunch = ResolveCliRelaunchPath(installDir);

        AsyncConsole.WriteLine("Restarting updater…");
        // Identity is written by the detached apply script after a successful
        // overlay. Writing it here made smoke assertions vacuous (parent exit
        // alone looked like a completed update).
        CliUpdateApplyHelper.StartDetached(
            Environment.ProcessId,
            destZip,
            installDir,
            relaunch,
            remoteText,
            channelDisplay,
            CliIdentityPath);

        AsyncConsole.WriteLine(
            $"Installing {remoteText} ({channelDisplay}) in the background. When finished, run: titanium version");
        return 0;
    }

    private static void WriteCliAlreadyCurrentMessage(
        string localDisplay, string localLabel, string remoteText, string channelDisplay)
    {
        if (ReleaseVersion.CompareReleaseTags(localLabel, remoteText) > 0
            && !ReleaseVersion.IsPrereleaseTag(remoteText))
        {
            AsyncConsole.WriteLine(
                $"Local Cli {localDisplay} is newer than {channelDisplay} {remoteText}. No changes.");
            return;
        }

        if (channelDisplay.Equals("beta", StringComparison.OrdinalIgnoreCase)
            && ReleaseVersion.IsPrereleaseTag(remoteText)
            && !ReleaseVersion.IsPrereleaseTag(localLabel)
            && ReleaseVersion.ParseComparable(localLabel)
            == ReleaseVersion.ParseComparable(remoteText))
        {
            AsyncConsole.WriteLine(
                $"No newer Beta than your current build ({localLabel}). Latest Beta is {remoteText}.");
            return;
        }

        AsyncConsole.WriteLine($"Titanium CLI is up to date ({remoteText}, {channelDisplay}).");
    }

    private static string ResolveCliRelaunchPath(string installDir)
    {
        var exeName = OperatingSystem.IsWindows() ? "titanium.exe" : "titanium";
        var relaunch = Path.Combine(installDir, exeName);
        if (!File.Exists(relaunch))
        {
            relaunch = Path.Combine(installDir, OperatingSystem.IsWindows() ? "twp.exe" : "twp");
        }

        return relaunch;
    }

    internal static async Task<int> DownloadVerifiedAssetAsync(
        AssetBlock asset, string destPath, string shaMismatchMessage)
    {
        // Refuse an asset we cannot verify before making any network call: a missing checksum is a
        // metadata problem, and reporting "download failed" for it hides the real cause.
        if (string.IsNullOrWhiteSpace(asset.Sha256))
        {
            AsyncConsole.WriteError(
                "Update metadata has no SHA256 checksum. Download the release from titaniumproxy.com instead.");
            return 1;
        }

        try
        {
            using var http = UpdateHttp.CreateClientForUrl(
                TimeSpan.FromMinutes(5),
                asset.Url,
                UpdateHttp.IsLoopbackProxy);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Titanium.Cli/7.0");
            var bytes = await http.GetByteArrayAsync(asset.Url);

            AsyncConsole.WriteLine("Verifying SHA256…");
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!hash.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                AsyncConsole.WriteError(shaMismatchMessage);
                return 1;
            }

            await File.WriteAllBytesAsync(destPath, bytes);
            return 0;
        }
        catch (Exception ex)
        {
            AsyncConsole.WriteError(
                "Download failed: " + UpdateHttp.FormatFailure(ex, updateTrafficMayBeCaptured: true));
            return 1;
        }
    }

    private static async Task<int> UpdatePlusAsync(ReleaseManifest manifest, string channelDisplay)
    {
        if (manifest.Products?.Plus is not { } plus)
        {
            AsyncConsole.WriteError($"No Plus package on channel {channelDisplay}.");
            return 1;
        }

        var bundle = plus.Bundle;
        var asset = plus.Asset;
        var useBundle = !string.IsNullOrWhiteSpace(bundle?.Url);
        var package = useBundle ? bundle : asset;
        if (package is null || string.IsNullOrWhiteSpace(package.Url))
        {
            AsyncConsole.WriteError($"No Plus package on channel {channelDisplay}.");
            return 1;
        }

        // Plus is PolyForm Noncommercial, so agreement is a condition of installing it. Gate before
        // any download, and only once a package exists: a user who has not agreed must not receive
        // a copy of the software, and a missing package is reported on its own.
        //
        // Refusals go to stderr because they are errors: a script that pipes stdout must still see
        // why the install did not happen, and `update --plus` exits non-zero.
        var license = PlusLicense.Evaluate(
            acceptFlag: LicenseAcceptRequested,
            alreadyAccepted: PlusLicense.IsAccepted(CliIdentityPath),
            interactive: PlusLicense.IsInteractive(),
            write: AsyncConsole.WriteLine,
            writeError: AsyncConsole.WriteError,
            confirm: PlusLicense.Confirm,
            flush: AsyncConsole.Flush);
        if (!license.Proceed)
        {
            return 1;
        }

        var remoteLabel = ReleaseVersion.NormalizeTag(plus.Version ?? manifest.Version ?? "unknown");
        // On Linux, Plus lives in a plugin directory outside the install dir: /opt belongs
        // to the package manager.
        var installDir = PlusPaths.Directory();
        var plusLocal = VersionCommand.TryGetLocalPlusVersion();
        var plusInfo = VersionCommand.TryGetLocalPlusInformationalVersion();
        if (ShouldSkipPlusUpdate(useBundle, asset, installDir, plusLocal, remoteLabel, channelDisplay, plusInfo))
        {
            // Plus is already on disk and current. Agreement still has to be saved, or the next
            // install asks again. A failed download never reaches this branch.
            RecordPlusAcceptance(license);
            return 0;
        }

        var installing = plusLocal is null;
        AsyncConsole.WriteLine(installing
            ? $"Installing Plus {remoteLabel} ({channelDisplay})…"
            : $"Updating Plus {ReleaseVersion.FormatDisplay(plusLocal)} → {remoteLabel} ({channelDisplay})…");
        AsyncConsole.WriteLine("Downloading…");

        var rc = await DownloadAndApplyPlusAsync(
            package, installDir, useBundle, remoteLabel, channelDisplay, installing).ConfigureAwait(false);

        // Record agreement only after the files are in place: a failed download must not leave an
        // identity file claiming the terms were accepted for Plus that is not installed.
        if (rc == 0)
            RecordPlusAcceptance(license);

        return rc;
    }

    private static void RecordPlusAcceptance(PlusLicense.Decision license)
    {
        if (!license.Recorded)
            return;

        try
        {
            PlusLicense.Record(CliIdentityPath);
        }
        catch (Exception ex)
        {
            AsyncConsole.WriteError("Could not record the Plus license acceptance: " + ex.Message);
        }
    }

    private static bool ShouldSkipPlusUpdate(
        bool useBundle,
        AssetBlock? asset,
        string installDir,
        Version? plusLocal,
        string remoteLabel,
        string channelDisplay,
        string? plusInfo)
    {
        if (plusLocal is null)
        {
            return false;
        }

        if (!useBundle
            && asset is not null
            && TryWritePlusAlreadyCurrent(
                asset,
                Path.Combine(installDir, "Titanium.Plus.dll"),
                plusLocal,
                remoteLabel,
                channelDisplay,
                plusInfo))
        {
            return true;
        }

        if (useBundle && !VersionCommand.ShouldInstallPlusRelease(plusLocal, remoteLabel, plusInfo))
        {
            WritePlusAlreadyCurrent(plusLocal, plusInfo, remoteLabel, channelDisplay);
            return true;
        }

        return false;
    }

    private static async Task<int> DownloadAndApplyPlusAsync(
        AssetBlock package,
        string installDir,
        bool useBundle,
        string remoteLabel,
        string channelDisplay,
        bool installing)
    {
        if (!InstallDirectoryIsWritable(installDir))
        {
            AsyncConsole.WriteError(InstallDirNotWritableMessage);
            return 1;
        }

        // Keep the download under the install directory (not Path.GetTempPath) — S5443.
        var workDir = Path.Combine(installDir, ".plus-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            var downloadPath = Path.Combine(
                workDir,
                useBundle ? $"Titanium.Plus-{SanitizeFileToken(remoteLabel)}.zip" : "Titanium.Plus.dll");

            var downloadRc = await DownloadVerifiedAssetAsync(
                package, downloadPath, "SHA256 mismatch — aborting Plus update.").ConfigureAwait(false);
            if (downloadRc != 0)
            {
                return downloadRc;
            }

            if (package.Size is > 0 && new FileInfo(downloadPath).Length != package.Size.Value)
            {
                AsyncConsole.WriteError("Plus download size mismatch — aborting Plus update.");
                return 1;
            }

            var applied = useBundle
                ? ApplyPlusBundleZip(downloadPath, installDir)
                : ApplyPlusLegacyDll(downloadPath, installDir);
            if (applied != 0)
            {
                return applied;
            }

            AsyncConsole.WriteLine(installing
                ? $"Installed Plus {remoteLabel} ({channelDisplay})."
                : $"Updated Plus to {remoteLabel} ({channelDisplay}).");
            return 0;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of the download directory beside the install.
            }
        }
    }

    private static string SanitizeFileToken(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => Array.IndexOf(invalid, c) >= 0 ? '-' : c).ToArray();
        var text = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(text) ? "plus" : text;
    }

    private static bool TryWritePlusAlreadyCurrent(
        AssetBlock asset,
        string dest,
        Version plusLocal,
        string remoteLabel,
        string channelDisplay,
        string? plusInfo)
    {
        if (!string.IsNullOrEmpty(asset.Sha256) && File.Exists(dest) && FileSha256Matches(dest, asset.Sha256))
        {
            AsyncConsole.WriteLine(
                $"Plus is already at {remoteLabel} ({channelDisplay}).");
            return true;
        }

        if (VersionCommand.ShouldInstallPlusRelease(plusLocal, remoteLabel, plusInfo))
        {
            return false;
        }

        WritePlusAlreadyCurrent(plusLocal, plusInfo, remoteLabel, channelDisplay);
        return true;
    }

    private static void WritePlusAlreadyCurrent(
        Version plusLocal,
        string? plusInfo,
        string remoteLabel,
        string channelDisplay)
    {
        var localLabel = ReleaseVersion.ResolveLocalReleaseLabel(plusLocal, plusInfo, null);
        if (ReleaseVersion.CompareReleaseTags(localLabel, remoteLabel) > 0)
        {
            AsyncConsole.WriteLine(
                $"Local Plus {localLabel} is newer than {channelDisplay} {remoteLabel}. No changes.");
        }
        else if (channelDisplay.Equals("beta", StringComparison.OrdinalIgnoreCase)
                 && ReleaseVersion.IsPrereleaseTag(remoteLabel)
                 && !ReleaseVersion.IsPrereleaseTag(localLabel))
        {
            AsyncConsole.WriteLine(
                $"No newer Beta Plus than your current build ({localLabel}). Latest Beta is {remoteLabel}.");
        }
        else
        {
            AsyncConsole.WriteLine(
                $"Plus is already at {remoteLabel} ({channelDisplay}).");
        }
    }

    private static bool FileSha256Matches(string path, string expectedHex)
    {
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            return hash.Equals(expectedHex, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryRestorePlusBackup(string dest, string backup)
    {
        try
        {
            if (File.Exists(backup))
            {
                File.Copy(backup, dest, overwrite: true);
            }
        }
        catch
        {
            // Best-effort restore.
        }
    }

    internal static (string? Tag, string? Channel) ReadCliIdentity()
    {
        try
        {
            if (!File.Exists(CliIdentityPath))
            {
                return (null, null);
            }

            var json = File.ReadAllText(CliIdentityPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag", out var t) ? t.GetString() : null;
            var channel = root.TryGetProperty("channel", out var c) ? c.GetString() : null;
            return (tag, channel);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string ResolveRid() => Http3DepsCommand.SuggestRid();

    /// <summary>Manifest key for the asset that matches how this copy was installed.</summary>
    internal static string AssetKeyFor(CliInstallKind kind, string rid) => kind switch
    {
        CliInstallKind.Deb => rid + ".deb",
        CliInstallKind.Rpm => rid + ".rpm",
        _ => rid,
    };

    private static async Task<int> UpdatePackageAsync(
        CliInstallKind kind, AssetBlock asset, string channelDisplay, bool downgrade = false)
    {
        var ext = kind == CliInstallKind.Deb ? ".deb" : ".rpm";
        // Private, owner-only folder: the package is installed as root, so a predictable shared
        // /tmp folder would let another local user swap it after the SHA256 check.
        var workDir = Directory.CreateTempSubdirectory("TitaniumCli-update-").FullName;
        var package = Path.Combine(workDir, "Titanium.Cli-update" + ext);

        var rc = await DownloadVerifiedAssetAsync(asset, package, "SHA256 mismatch — aborting update.")
            .ConfigureAwait(false);
        if (rc != 0)
            return rc;

        // The file sat on disk between the download check and this elevated install. Verify it
        // again so a file swapped in that window is never installed as root.
        if (!string.IsNullOrWhiteSpace(asset.Sha256))
        {
            var bytes = await File.ReadAllBytesAsync(package).ConfigureAwait(false);
            var actual = Convert.ToHexString(SHA256.HashData(bytes));
            if (!actual.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                AsyncConsole.WriteError("The downloaded package changed after it was verified; refusing to install it.");
                return 1;
            }
        }

        // The package manager owns /opt/titanium-cli. Overwriting files there would desync
        // dpkg/rpm from the real binary, so always install through the tool.
        var (tool, args) = PackageInstallCommand(kind, package, downgrade);
        AsyncConsole.WriteLine($"Installing {Path.GetFileName(package)} with {Path.GetFileName(tool)}…");

        var exit = RunElevated(tool, args);
        if (exit != 0)
        {
            AsyncConsole.WriteLine(
                "The package install did not complete without elevation. Run:\n  sudo " +
                tool + " " + string.Join(' ', args));
            return exit;
        }

        RestartServiceIfInstalled();
        AsyncConsole.WriteLine($"Updated the CLI package ({channelDisplay}). Run: titanium version");
        return 0;
    }

    /// <summary>Test hook for which package tools exist. Null uses <see cref="File.Exists(string)"/>.</summary>
    internal static Func<string, bool>? PackageToolExistsForTests { get; set; }

    private static bool ToolExists(string path) => (PackageToolExistsForTests ?? File.Exists)(path);

    /// <summary>
    ///     The distribution tool that installs <paramref name="packagePath"/>. <paramref name="downgrade"/>
    ///     asks for "install an older version" flags so a deliberate channel switch is not refused.
    /// </summary>
    internal static (string Tool, string[] Args) PackageInstallCommand(
        CliInstallKind kind, string packagePath, bool downgrade)
    {
        if (kind == CliInstallKind.Rpm)
        {
            if (ToolExists("/usr/bin/dnf"))
            {
                return downgrade
                    ? ("/usr/bin/dnf", ["downgrade", "-y", packagePath])
                    : ("/usr/bin/dnf", [PackageInstallVerb, "-y", packagePath]);
            }

            if (ToolExists("/usr/bin/yum"))
            {
                return downgrade
                    ? ("/usr/bin/yum", ["downgrade", "-y", packagePath])
                    : ("/usr/bin/yum", [PackageInstallVerb, "-y", packagePath]);
            }

            if (ToolExists("/usr/bin/zypper"))
            {
                return ("/usr/bin/zypper",
                    ["--non-interactive", PackageInstallVerb, "--oldpackage", "--allow-unsigned-rpm", packagePath]);
            }

            return ("/usr/bin/rpm", ["-Uvh", "--oldpackage", packagePath]);
        }

        if (ToolExists("/usr/bin/apt-get"))
        {
            // --allow-downgrades is a no-op for an upgrade, so it is always safe to pass.
            return ("/usr/bin/apt-get", [PackageInstallVerb, "-y", "--allow-downgrades", packagePath]);
        }

        return ("/usr/bin/dpkg", ["-i", packagePath]);
    }

    private static int RunElevated(string tool, string[] args)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = tool,
                UseShellExecute = false,
            };
            foreach (var arg in args)
                info.ArgumentList.Add(arg);

            // The CLI has a terminal, so an interactive sudo can prompt here.
            if (Environment.UserName != "root" && File.Exists("/usr/bin/sudo"))
            {
                info.ArgumentList.Clear();
                info.FileName = "/usr/bin/sudo";
                info.ArgumentList.Add(tool);
                foreach (var arg in args)
                    info.ArgumentList.Add(arg);
            }

            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return 1;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            AsyncConsole.WriteError($"Could not run {tool}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Bounces an installed <c>titanium service</c> so it runs the new binary.</summary>
    internal static void RestartServiceIfInstalled()
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !File.Exists("/etc/systemd/system/titanium.service"))
                return;

            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/usr/bin/systemctl",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("restart");
            info.ArgumentList.Add("titanium.service");
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return;
            process.WaitForExit(20_000);
            AsyncConsole.WriteLine(process.ExitCode == 0
                ? "Restarted the titanium service."
                : "Could not restart the titanium service; run: sudo systemctl restart titanium");
        }
        catch
        {
            // best-effort
        }
    }
}

/// <summary>Detached helper that replaces the CLI install after this process exits.</summary>
internal static class CliUpdateApplyHelper
{
    public static void StartDetached(
        int pid,
        string zipPath,
        string installDir,
        string relaunchPath,
        string version,
        string channel,
        string? identityPath = null)
    {
        var workDir = Path.GetDirectoryName(zipPath) ?? Path.GetTempPath();
        var donePath = Path.Combine(workDir, "apply.done");
        if (OperatingSystem.IsWindows())
        {
            var ps1 = Path.Combine(workDir, "apply-cli-update.ps1");
            File.WriteAllText(
                ps1,
                BuildWindowsScript(pid, new ApplyScriptTarget(zipPath, installDir, relaunchPath, version, channel, donePath, identityPath)),
                Encoding.UTF8);
            Process.Start(new ProcessStartInfo
            {
                // Absolute path: Sonar S4036 (PATH lookup for powershell.exe is a vulnerability).
                FileName = ResolveWindowsPowerShellPath(),
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ps1}\"",
                UseShellExecute = true,
                CreateNoWindow = true,
                WorkingDirectory = workDir,
            });
            return;
        }

        var sh = Path.Combine(workDir, "apply-cli-update.sh");
        // Linux zips through 8.0.5 shipped libssl/libcrypto beside libmsquic. Overlaying a
        // newer zip would leave those files, and the host OpenSSL crash would survive the update.
        // macOS still bundles libssl.3.dylib / libcrypto.3.dylib, so those stay.
        File.WriteAllText(
            sh,
            BuildUnixScript(
                pid,
                new ApplyScriptTarget(zipPath, installDir, relaunchPath, version, channel, donePath, identityPath),
                OperatingSystem.IsLinux()),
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

    /// <summary>Paths and identity the detached apply script writes. One argument keeps the builders under Sonar's parameter limit.</summary>
    internal sealed record ApplyScriptTarget(
        string ZipPath,
        string InstallDir,
        string RelaunchPath,
        string Version,
        string Channel,
        string? DonePath = null,
        string? IdentityPath = null);

    internal static string BuildWindowsScript(int pid, ApplyScriptTarget target)
    {
        var zipPath = target.ZipPath;
        var installDir = target.InstallDir;
        var relaunchPath = target.RelaunchPath;
        var version = target.Version;
        var channel = target.Channel;
        var donePath = target.DonePath;
        var identityPath = target.IdentityPath;
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$pidToWait = {pid}");
        sb.AppendLine($"$package = '{EscapePs(zipPath)}'");
        sb.AppendLine($"$installDir = '{EscapePs(installDir)}'");
        sb.AppendLine($"$relaunch = '{EscapePs(relaunchPath)}'");
        if (!string.IsNullOrEmpty(donePath))
        {
            sb.AppendLine($"$donePath = '{EscapePs(donePath)}'");
        }

        if (!string.IsNullOrEmpty(identityPath))
        {
            sb.AppendLine($"$identityPath = '{EscapePs(identityPath)}'");
        }

        sb.AppendLine("while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 400 }");
        sb.AppendLine("Start-Sleep -Seconds 1");
        sb.AppendLine("$tmp = Join-Path $env:TEMP ('ti-cli-unz-' + [guid]::NewGuid().ToString('n'))");
        if (!string.IsNullOrEmpty(donePath))
        {
            sb.AppendLine("$applyLog = Join-Path (Split-Path -Parent $donePath) 'apply.log'");
        }
        else
        {
            sb.AppendLine("$applyLog = Join-Path $env:TEMP 'titanium-cli-apply.log'");
        }

        sb.AppendLine("if ($applyLog) { Start-Transcript -LiteralPath $applyLog -Force | Out-Null }");
        sb.AppendLine("try {");
        // Windows PowerShell 5.1 Expand-Archive calls ZipFile.ExtractToDirectory with a
        // 3-argument overload that does not exist on .NET Framework. The 2-argument
        // overload creates $tmp itself.
        sb.AppendLine("Add-Type -AssemblyName System.IO.Compression.FileSystem");
        sb.AppendLine("[System.IO.Compression.ZipFile]::ExtractToDirectory($package, $tmp)");
        // Per-file remove-then-copy. Deleting a whole top-level directory would
        // remove user files that are not in the zip. Retry because a locked
        // titanium.exe (or an antivirus scan) often releases within a few seconds.
        // Walk .Name so an 8.3 TEMP path and a long FullName cannot be sliced apart.
        sb.AppendLine("function Get-RelName([string]$rootPath, $item) {");
        sb.AppendLine("  $names = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("  $cur = $item");
        sb.AppendLine("  $rootPath = $rootPath.TrimEnd('\\')");
        sb.AppendLine("  while ($null -ne $cur) {");
        sb.AppendLine("    if ([string]::Equals($cur.FullName.TrimEnd('\\'), $rootPath, 'OrdinalIgnoreCase')) { break }");
        sb.AppendLine("    $names.Insert(0, $cur.Name)");
        sb.AppendLine("    if ($cur.PSIsContainer) { $cur = $cur.Parent } else { $cur = Get-Item -LiteralPath $cur.DirectoryName }");
        sb.AppendLine("  }");
        sb.AppendLine("  return ($names -join '\\')");
        sb.AppendLine("}");
        sb.AppendLine("$root = (Get-Item -LiteralPath $tmp).FullName");
        sb.AppendLine("Get-ChildItem -LiteralPath $tmp -Recurse -Directory -Force | ForEach-Object {");
        sb.AppendLine("  $rel = Get-RelName $root $_");
        sb.AppendLine("  if ($rel) { New-Item -ItemType Directory -Force -Path (Join-Path $installDir $rel) | Out-Null }");
        sb.AppendLine("}");
        sb.AppendLine("Get-ChildItem -LiteralPath $tmp -Recurse -File -Force | ForEach-Object {");
        sb.AppendLine("  $rel = Get-RelName $root $_");
        sb.AppendLine("  $dest = Join-Path $installDir $rel");
        sb.AppendLine("  $destDir = Split-Path -Parent $dest");
        sb.AppendLine("  if ($destDir) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }");
        sb.AppendLine("  $copied = $false");
        sb.AppendLine("  for ($try = 1; $try -le 5; $try++) {");
        sb.AppendLine("    try {");
        sb.AppendLine("      if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Force }");
        sb.AppendLine("      Copy-Item -LiteralPath $_.FullName -Destination $dest -Force");
        sb.AppendLine("      $copied = $true");
        sb.AppendLine("      break");
        sb.AppendLine("    } catch {");
        sb.AppendLine("      Write-Host \"overlay retry $try $rel : $_\"");
        sb.AppendLine("      Start-Sleep -Seconds 1");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("  if (-not $copied) { throw \"overlay failed for $rel\" }");
        sb.AppendLine("}");
        sb.AppendLine("Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue");
        if (!string.IsNullOrEmpty(identityPath))
        {
            sb.AppendLine("$idDir = Split-Path -Parent $identityPath");
            sb.AppendLine("if ($idDir) { New-Item -ItemType Directory -Force -Path $idDir | Out-Null }");
            // Keep license acceptance across an app update. Replacing the file used to drop it,
            // which asked for Plus again and reprinted the CLI notice after every upgrade.
            sb.AppendLine($"$tag = '{EscapePs(version)}'");
            sb.AppendLine($"$channel = '{EscapePs(channel)}'");
            sb.AppendLine("$plus = $null");
            sb.AppendLine("$cli = $null");
            sb.AppendLine("if (Test-Path -LiteralPath $identityPath) {");
            sb.AppendLine("  try {");
            sb.AppendLine("    $prev = Get-Content -LiteralPath $identityPath -Raw | ConvertFrom-Json");
            sb.AppendLine("    if ($prev.plusLicenseVersion) { $plus = [string]$prev.plusLicenseVersion }");
            sb.AppendLine("    if ($prev.cliLicenseVersion) { $cli = [string]$prev.cliLicenseVersion }");
            sb.AppendLine("  } catch { }");
            sb.AppendLine("}");
            sb.AppendLine("$json = '{\"tag\":\"' + $tag + '\",\"channel\":\"' + $channel + '\"'");
            sb.AppendLine("if ($plus) { $json += ',\"plusLicenseVersion\":\"' + $plus + '\"' }");
            sb.AppendLine("if ($cli) { $json += ',\"cliLicenseVersion\":\"' + $cli + '\"' }");
            sb.AppendLine("$json += '}'");
            sb.AppendLine("Set-Content -LiteralPath $identityPath -Value $json -Encoding utf8");
        }

        sb.AppendLine($"Write-Host 'Updated to {EscapePs(version)} ({EscapePs(channel)}).'");
        sb.AppendLine("$relaunchRc = 0");
        sb.AppendLine("if (Test-Path -LiteralPath $relaunch) {");
        sb.AppendLine("  try {");
        sb.AppendLine("    & $relaunch version");
        sb.AppendLine("    $relaunchRc = $LASTEXITCODE");
        sb.AppendLine("  } catch {");
        sb.AppendLine("    $relaunchRc = 1");
        sb.AppendLine("    Write-Host \"relaunch failed: $_\"");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        if (!string.IsNullOrEmpty(donePath))
        {
            sb.AppendLine(
                $"Set-Content -LiteralPath $donePath -Value \"ok version={EscapePs(version)} relaunch_rc=$relaunchRc\" -Encoding utf8");
        }

        sb.AppendLine("} catch {");
        sb.AppendLine("  Write-Host \"apply failed: $_\"");
        sb.AppendLine("  [Console]::Error.WriteLine(\"apply failed: $_\")");
        if (!string.IsNullOrEmpty(donePath))
        {
            sb.AppendLine("  Set-Content -LiteralPath $donePath -Value ('fail ' + $_.Exception.Message) -Encoding utf8");
        }

        sb.AppendLine("  exit 1");
        sb.AppendLine("} finally {");
        sb.AppendLine("  if ($applyLog) { try { Stop-Transcript | Out-Null } catch { } }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    internal static string BuildUnixScript(int pid, ApplyScriptTarget target, bool removeBundledOpenSsl = false)
    {
        var zipPath = target.ZipPath;
        var installDir = target.InstallDir;
        var relaunchPath = target.RelaunchPath;
        var version = target.Version;
        var channel = target.Channel;
        var donePath = target.DonePath;
        var identityPath = target.IdentityPath;
        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env bash");
        sb.AppendLine("set -euo pipefail");
        sb.AppendLine($"pid={pid}");
        sb.AppendLine($"package={BashQuote(zipPath)}");
        sb.AppendLine($"install_dir={BashQuote(installDir)}");
        sb.AppendLine($"relaunch={BashQuote(relaunchPath)}");
        // Single-quoted so a version or channel that contains $(...) or backticks is data.
        sb.AppendLine($"release_version={BashQuote(version)}");
        sb.AppendLine($"release_channel={BashQuote(channel)}");
        if (!string.IsNullOrEmpty(donePath))
        {
            sb.AppendLine($"done_path={BashQuote(donePath)}");
        }

        if (!string.IsNullOrEmpty(identityPath))
        {
            sb.AppendLine($"identity_path={BashQuote(identityPath)}");
        }

        sb.AppendLine("die() {");
        sb.AppendLine("  echo \"apply failed: $1\" >&2");
        sb.AppendLine("  if [[ -n \"${done_path:-}\" ]]; then");
        sb.AppendLine("    printf 'fail %s\\n' \"$1\" >\"$done_path\" || true");
        sb.AppendLine("  fi");
        sb.AppendLine("  exit 1");
        sb.AppendLine("}");
        sb.AppendLine("while kill -0 \"$pid\" 2>/dev/null; do sleep 0.4; done");
        sb.AppendLine("sleep 1");
        sb.AppendLine("tmp=$(mktemp -d)");
        // Info-ZIP returns 1 for warnings (empty directory: "mkdir: Already exists").
        sb.AppendLine("set +e");
        sb.AppendLine("unzip -qo \"$package\" -d \"$tmp\"");
        sb.AppendLine("uz=$?");
        sb.AppendLine("set -e");
        sb.AppendLine("if [[ \"$uz\" -gt 1 ]]; then");
        sb.AppendLine("  die \"unzip exit $uz\"");
        sb.AppendLine("fi");
        if (removeBundledOpenSsl)
        {
            // Only a Titanium layout (libmsquic beside the binary). A shared directory
            // that merely contains libssl must keep those files.
            sb.AppendLine("if compgen -G \"$install_dir\"/libmsquic.so* >/dev/null; then");
            sb.AppendLine("  rm -f \"$install_dir\"/libssl.so* \"$install_dir\"/libcrypto.so*");
            sb.AppendLine("fi");
        }

        // Homebrew-sourced dylibs often unpack as 0444. Plain `cp -a` cannot
        // overwrite a read-only destination file (macOS and Linux). Delete each
        // destination path first so the copy creates a new inode — that also
        // clears a stale macOS kernel code-signature cache on the old Mach-O
        // (in-place overwrite kept the inode and led to SIGKILL after overlay).
        sb.AppendLine("chmod -R u+w \"$install_dir\" 2>/dev/null || true");
        UnixOverlayScript.AppendUnixRemoveThenCopy(sb, "$tmp", "$install_dir", stopOnError: true);
        sb.AppendLine("rm -rf \"$tmp\"");
        sb.AppendLine("chmod +x \"$install_dir/titanium\" \"$install_dir/twp\" 2>/dev/null || true");
        if (!string.IsNullOrEmpty(identityPath))
        {
            sb.AppendLine("mkdir -p \"$(dirname \"$identity_path\")\"");
            // Keep license acceptance across an app update. Replacing the file used to drop it.
            sb.AppendLine("plus_ver=\"\"");
            sb.AppendLine("cli_ver=\"\"");
            sb.AppendLine("if [[ -f \"$identity_path\" ]]; then");
            sb.AppendLine("  plus_ver=$(sed -n 's/.*\"plusLicenseVersion\"[[:space:]]*:[[:space:]]*\"\\([^\"]*\\)\".*/\\1/p' \"$identity_path\" | head -n 1 || true)");
            sb.AppendLine("  cli_ver=$(sed -n 's/.*\"cliLicenseVersion\"[[:space:]]*:[[:space:]]*\"\\([^\"]*\\)\".*/\\1/p' \"$identity_path\" | head -n 1 || true)");
            sb.AppendLine("fi");
            // Tag and channel are serialized in C# and passed as one single-quoted word.
            sb.AppendLine($"base_json={BashQuote(SerializeIdentityBase(version, channel))}");
            sb.AppendLine("json_escape() {");
            sb.AppendLine("  local s=$1 out=\"\" i c");
            sb.AppendLine("  for ((i=0; i<${#s}; i++)); do");
            sb.AppendLine("    c=${s:i:1}");
            sb.AppendLine("    case \"$c\" in");
            sb.AppendLine("      \\\\) out+='\\\\' ;;");
            sb.AppendLine("      \\\") out+='\\\"' ;;");
            sb.AppendLine("      $'\\n') out+='\\n' ;;");
            sb.AppendLine("      $'\\r') out+='\\r' ;;");
            sb.AppendLine("      $'\\t') out+='\\t' ;;");
            sb.AppendLine("      *) out+=\"$c\" ;;");
            sb.AppendLine("    esac");
            sb.AppendLine("  done");
            sb.AppendLine("  printf '%s' \"$out\"");
            sb.AppendLine("}");
            // Shell-quote the values read back so $(...) and backticks stay data.
            sb.AppendLine("plus_quoted=$(printf '%q' \"$plus_ver\")");
            sb.AppendLine("cli_quoted=$(printf '%q' \"$cli_ver\")");
            sb.AppendLine("{");
            sb.AppendLine("  printf '%s' \"${base_json%?}\"");
            sb.AppendLine("  if [[ -n \"$plus_ver\" ]]; then");
            sb.AppendLine("    printf ',\"plusLicenseVersion\":\"%s\"' \"$(json_escape \"$plus_ver\")\"");
            sb.AppendLine("  fi");
            sb.AppendLine("  if [[ -n \"$cli_ver\" ]]; then");
            sb.AppendLine("    printf ',\"cliLicenseVersion\":\"%s\"' \"$(json_escape \"$cli_ver\")\"");
            sb.AppendLine("  fi");
            sb.AppendLine("  printf '}\\n'");
            sb.AppendLine("} >\"$identity_path\"");
            sb.AppendLine(": \"$plus_quoted\" \"$cli_quoted\"");
        }

        sb.AppendLine("printf 'Updated to %s (%s).\\n' \"$release_version\" \"$release_channel\"");
        sb.AppendLine("relaunch_rc=0");
        sb.AppendLine("if [[ -x \"$relaunch\" ]]; then");
        sb.AppendLine("  set +e");
        sb.AppendLine("  \"$relaunch\" version");
        sb.AppendLine("  relaunch_rc=$?");
        sb.AppendLine("  set -e");
        sb.AppendLine("fi");
        if (!string.IsNullOrEmpty(donePath))
        {
            sb.AppendLine(
                "printf 'ok version=%s relaunch_rc=%s\\n' \"$release_version\" \"$relaunch_rc\" >\"$done_path\"");
        }

        return sb.ToString();
    }

    private static string EscapePs(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string BashQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>Compact identity JSON for tag and channel. License fields are appended by the shell.</summary>
    private static string SerializeIdentityBase(string version, string channel)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("tag", version);
            writer.WriteString("channel", channel);
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

internal sealed class UpdateFeedClient
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _channel;

    public UpdateFeedClient(string channel) => _channel = channel;

    public async Task<ReleaseManifest?> TryGetManifestAsync()
    {
        var (manifest, _) = await TryGetManifestWithErrorAsync();
        return manifest;
    }

    public async Task<(ReleaseManifest? Manifest, string? Error)> TryGetManifestWithErrorAsync()
    {
        var feed = Environment.GetEnvironmentVariable("TITANIUM_UPDATE_FEED");
        if (feed == string.Empty)
        {
            return (null, "Update feed disabled (TITANIUM_UPDATE_FEED is empty).");
        }

        try
        {
            using var http = UpdateHttp.CreateClientForUrl(
                TimeSpan.FromSeconds(15),
                feed,
                UpdateHttp.IsLoopbackProxy);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Titanium.Cli/7.0");

            if (!string.IsNullOrEmpty(feed))
            {
                var json = await http.GetStringAsync(feed);
                var fromFeed = JsonSerializer.Deserialize<ReleaseManifest>(json, ManifestJson);
                return fromFeed is null
                    ? (null, "Update feed returned invalid JSON.")
                    : (fromFeed, null);
            }

            var api = _channel.Equals("beta", StringComparison.OrdinalIgnoreCase)
                ? "https://api.github.com/repos/justcoding121/titanium-web-proxy/releases"
                : "https://api.github.com/repos/justcoding121/titanium-web-proxy/releases/latest";

            using var response = await http.GetAsync(api);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"Update feed HTTP {(int)response.StatusCode} from GitHub Releases.");
            }

            var payload = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(payload);
            if (!TrySelectRelease(doc.RootElement, out var release))
            {
                return (null, _channel.Equals("beta", StringComparison.OrdinalIgnoreCase)
                    ? "No beta release found."
                    : "No stable release found.");
            }

            var version = release.GetProperty("tag_name").GetString()?.TrimStart('v') ?? "0.0.0";
            var fromAsset = await TryLoadManifestAssetAsync(http, release, version);
            return (fromAsset ?? new ReleaseManifest { Version = version, Channel = _channel }, null);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"Update feed network error: {UpdateHttp.FormatFailure(ex, updateTrafficMayBeCaptured: false)}");
        }
        catch (TaskCanceledException)
        {
            return (null, "Update feed timed out.");
        }
        catch (JsonException ex)
        {
            return (null, $"Update feed JSON error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return (null, $"Unable to query update feed: {ex.Message}");
        }
    }

    private bool TrySelectRelease(JsonElement root, out JsonElement release)
    {
        release = default;
        if (_channel.Equals("beta", StringComparison.OrdinalIgnoreCase))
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

    private async Task<ReleaseManifest?> TryLoadManifestAssetAsync(
        HttpClient http,
        JsonElement release,
        string version)
    {
        if (!release.TryGetProperty("assets", out var assets))
        {
            return null;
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

            var manifestJson = await http.GetStringAsync(url);
            var manifest = JsonSerializer.Deserialize<ReleaseManifest>(manifestJson, ManifestJson);
            if (manifest is null)
            {
                continue;
            }

            manifest.Version ??= version;
            manifest.Channel ??= _channel;
            return manifest;
        }

        return null;
    }
}

internal sealed class ReleaseManifest
{
    public string? Version { get; set; }
    public string? Channel { get; set; }
    public ProductsBlock? Products { get; set; }
}

internal sealed class ProductsBlock
{
    public CliBlock? Cli { get; set; }
    public PlusProductBlock? Plus { get; set; }
    public InspectorBlock? Inspector { get; set; }
}

internal sealed class CliBlock
{
    public Dictionary<string, AssetBlock>? Assets { get; set; }
}

internal sealed class InspectorBlock
{
    public Dictionary<string, AssetBlock>? Assets { get; set; }
}

internal sealed class PlusProductBlock
{
    public string? Version { get; set; }
    /// <summary>Legacy single-DLL payload for older CLIs.</summary>
    public AssetBlock? Asset { get; set; }
    /// <summary>Preferred zip of Plus + satellites + managed deps not in the MIT CLI zip.</summary>
    public AssetBlock? Bundle { get; set; }
}

internal sealed class AssetBlock
{
    public string? Url { get; set; }
    public string? Sha256 { get; set; }
    /// <summary>Optional byte length. Checked after download when set on the Plus bundle.</summary>
    public long? Size { get; set; }
}
