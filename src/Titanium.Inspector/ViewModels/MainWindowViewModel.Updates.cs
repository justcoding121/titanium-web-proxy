using System.Collections.ObjectModel;
using System.ComponentModel;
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
using Titanium.Inspector.Views;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Network;

namespace Titanium.Inspector.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static async Task OpenAboutAsync()
    {
        var owner = TryGetMainWindow();
        if (owner is null)
        {
            return;
        }

        await AboutWindow.ShowAsync(owner);
    }

    /// <summary>
    ///     Removes the app, its root CA trust and its launchers. Runs <c>--uninstall</c> in a
    ///     child process because the running binary cannot delete itself.
    /// </summary>
    private async Task UninstallAsync()
    {
        var owner = TryGetMainWindow();

        // A deb/rpm install owns /opt/titanium-inspector. Deleting files there would desync the
        // package, and the next upgrade would put them back, so the package manager must do it.
        if (OperatingSystem.IsLinux() && IsPackageInstallPath(Environment.ProcessPath))
        {
            await UninstallPackageInstallAsync(owner).ConfigureAwait(true);
            return;
        }

        var (confirmed, purgeData) = await SimpleConfirmDialog.ShowWithOptionAsync(
            owner,
            LanguageService.Get("menu.uninstall"),
            LanguageService.Get("uninstall.confirm"),
            accept: LanguageService.Get("uninstall.accept"),
            cancel: LanguageService.Get("common.cancel"),
            optionLabel: LanguageService.Get("uninstall.purgeOption")).ConfigureAwait(true);
        if (!confirmed)
            return;

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                // Environment.ProcessPath is captured at startup, so it goes stale once the bundle
                // is moved. A first attempt can trash the bundle while failing later, and the retry
                // then reports "could not find the binary" about a path the app no longer occupies.
                SetOutcomeStatus(
                    "Could not find the Titanium Inspector binary. It was already moved, so quit the app " +
                    "and delete Titanium Inspector.app yourself.",
                    StatusSeverity.Error,
                    toastImportant: true);
                return;
            }

            // Stop capture first: the uninstaller deletes the payload, and a running proxy would
            // leave the system proxy pointed at a port nothing is listening on.
            if (_interception.IsRunning)
            {
                await StopCaptureCoreAsync("Stopped for uninstall").ConfigureAwait(true);
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                // The uninstaller reports what it did on stdout; an exit code alone cannot say
                // whether a clean machine or a failed step produced it.
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--uninstall");
            if (purgeData)
                psi.ArgumentList.Add("--purge-data");

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                SetOutcomeStatus("Could not start the uninstaller.", StatusSeverity.Error, toastImportant: true);
                return;
            }

            // Read before waiting: a full pipe buffer would deadlock WaitForExit on a long run.
            // CancellationToken.None is deliberate: the child owns the uninstall, and abandoning the
            // read on a cancelled token would lose the outcome line the result is parsed from.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(true);
            var stdout = await stdoutTask.ConfigureAwait(true);
            _ = await stderrTask.ConfigureAwait(true);
            await FinishLaunchedUninstallAsync(process.ExitCode, stdout, purgeData).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetOutcomeStatus("Could not uninstall: " + ex.Message, StatusSeverity.Error, toastImportant: true);
        }
    }

    /// <summary>
    ///     Reports the child uninstaller, then hands program files to the install owner.
    ///     A portable folder keeps the in-app result and still quits.
    /// </summary>
    internal async Task FinishLaunchedUninstallAsync(int exitCode, string? stdout, bool purgeData)
    {
        if (ReportPartialUninstall(exitCode, DesktopUninstall.ParseResultLine(stdout)))
            return;

        if (purgeData)
        {
            // The child already deleted the files. Closing saves settings from memory, which
            // would put them back, so further saves have to stop before the window closes.
            _settings.SuppressSaves();
        }

        if (await HandOffInstalledProductAsync(purgeData).ConfigureAwait(true))
            return;

        SetOutcomeStatus(
            LanguageService.Get(purgeData ? "uninstall.ok.purged" : "uninstall.ok"),
            StatusSeverity.Success,
            toastImportant: true);
        await ExitAsync().ConfigureAwait(true);
    }

    /// <summary>
    ///     True when the child failed and the toast has been shown. An exit of 0 with no parsed
    ///     failure is success, including an older child that printed no summary line.
    /// </summary>
    private bool ReportPartialUninstall(int exitCode, DesktopUninstall.Outcome? outcome)
    {
        if (exitCode == 0 && outcome is not { Completed: false })
            return false;

        // Report what failed, not an exit code: the code means nothing to a user, and the
        // step name is what tells them whether anything is left to do by hand.
        var failedSteps = FailedStepList(outcome);
        SetOutcomeStatus(
            LanguageService.Format("uninstall.partial", failedSteps),
            StatusSeverity.Error,
            toastImportant: true);
        return true;
    }

    private static string FailedStepList(DesktopUninstall.Outcome? outcome) =>
        outcome is { FailedSteps.Count: > 0 }
            ? string.Join(", ", outcome.FailedSteps)
            : "unknown";

    /// <summary>
    ///     Hands program files to msiexec or Chocolatey. True when that owner was asked, so the
    ///     caller must not also show the portable "Uninstalled" toast.
    /// </summary>
    private async Task<bool> HandOffInstalledProductAsync(bool purgeData)
    {
        var handoff = WindowsMsiProduct.HandOff(Environment.ProcessPath);
        switch (handoff.Outcome)
        {
            case WindowsMsiProduct.Handoff.Started:
                SetOutcomeStatus(
                    LanguageService.Get(RemovingMessageKey(handoff.Owner, purgeData)),
                    StatusSeverity.Success,
                    toastImportant: true);
                await ExitAsync().ConfigureAwait(true);
                return true;
            case WindowsMsiProduct.Handoff.FailedToStart:
                SetOutcomeStatus(
                    LanguageService.Get(HandoffFailedKey(handoff.Owner)),
                    StatusSeverity.Error,
                    toastImportant: true);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Toast key for a Windows removal that has been handed to its owner.</summary>
    private static string RemovingMessageKey(WindowsMsiProduct.PackageOwner owner, bool purgeData)
    {
        if (owner == WindowsMsiProduct.PackageOwner.Chocolatey)
        {
            if (purgeData)
                return "uninstall.chocoRemoving.purged";

            return "uninstall.chocoRemoving";
        }

        if (purgeData)
            return "uninstall.msiRemoving.purged";

        return "uninstall.msiRemoving";
    }

    private static string HandoffFailedKey(WindowsMsiProduct.PackageOwner owner) =>
        owner == WindowsMsiProduct.PackageOwner.Chocolatey
            ? "uninstall.chocoHandoffFailed"
            : "uninstall.msiHandoffFailed";

    /// <summary>Test hook: overrides the package-install decision.</summary>
    internal static Func<string?, bool>? IsPackageInstallPathForTests { get; set; }

    /// <summary>
    ///     Test hook: runs the package removal and reports the exit code, so the flow is testable
    ///     without touching dpkg or raising a password prompt.
    /// </summary>
    internal Func<PackageRemoval, Task<int>>? RunPackageRemovalForTests { get; set; }

    /// <summary>How to remove this install through its package manager.</summary>
    internal sealed record PackageRemoval(string Tool, string[] Arguments, string CommandLine);

    /// <summary>
    ///     Removes a deb/rpm install through the package manager, behind a confirmation and the
    ///     manager's own password prompt.
    /// </summary>
    /// <remarks>
    ///     The app must not delete /opt/titanium-inspector itself: dpkg/rpm owns those files, and a
    ///     later upgrade would restore them over a half-removed tree. Typing the command is also a
    ///     poor answer for a user who just clicked Help -> Uninstall, so this runs it for them.
    ///     An already-authorized <c>sudo -n</c> is used first. Otherwise <c>pkexec</c> shows the
    ///     graphical password dialog, with its text helper disabled: that helper grabs the
    ///     controlling terminal and stops the process group, which freezes an RDP or X11 session
    ///     that shares the group.
    /// </remarks>
    /// <summary>
    ///     Test hook: replaces the confirmation dialog, so the flow is drivable without a window.
    ///     The second value is the "also delete settings and captured sessions" checkbox.
    /// </summary>
    internal Func<Task<(bool Confirmed, bool PurgeData)>>? ConfirmPackageRemovalForTests { get; set; }

    /// <summary>
    ///     Test hook: replaces the user-data purge. Production deletes the real config and session
    ///     cache; a test must not do that to the developer's home.
    /// </summary>
    internal Action? PurgeCapturedDataForTests { get; set; }

    private async Task UninstallPackageInstallAsync(Window? owner)
    {
        await UninstallPackageInstallCoreAsync(
            owner,
            PackageRemovalForThisInstall(),
            RunPackageRemovalForTests is { } injected
                ? injected
                : RunPackageRemovalAsync).ConfigureAwait(true);
    }

    /// <summary>
    ///     The package-removal flow with its two side effects injected, so a test can drive the
    ///     confirm / cancel / failure branches without dpkg or a password prompt.
    /// </summary>
    internal async Task UninstallPackageInstallCoreAsync(
        Window? owner,
        PackageRemoval? removal,
        Func<PackageRemoval, Task<int>> runRemoval)
    {
        if (removal is null)
        {
            SetOutcomeStatus(
                LanguageService.Get("uninstall.usePackageManager"),
                StatusSeverity.Warning,
                toastImportant: true);
            return;
        }

        // Deb and rpm share this dialog. Both install under /opt, so neither can delete its own
        // files; the package manager does that. The checkbox only covers settings and sessions,
        // which the package manager does not own.
        var (confirmed, purgeData) = ConfirmPackageRemovalForTests is { } confirm
            ? await confirm().ConfigureAwait(true)
            : await SimpleConfirmDialog.ShowWithOptionAsync(
                owner,
                LanguageService.Get("menu.uninstall"),
                LanguageService.Get("uninstall.packageConfirm"),
                accept: LanguageService.Get("uninstall.accept"),
                cancel: LanguageService.Get("common.cancel"),
                optionLabel: LanguageService.Get("uninstall.purgeOption")).ConfigureAwait(true);
        if (!confirmed)
        {
            // Declined the offer: leave the command for anyone who would rather run it themselves.
            SetOutcomeStatus(
                LanguageService.Get("uninstall.usePackageManager"),
                StatusSeverity.Neutral);
            return;
        }

        // Stop capture first: the package manager's removal script clears the system proxy, and a
        // live proxy here would fight it and leave the desktop pointing at a dead port.
        if (_interception.IsRunning)
        {
            await StopCaptureCoreAsync("Stopped for uninstall").ConfigureAwait(true);
        }

        SetOutcomeStatus(LanguageService.Get("uninstall.packageRunning"), StatusSeverity.Busy);

        var exitCode = await runRemoval(removal).ConfigureAwait(true);

        if (exitCode == 0)
        {
            if (purgeData)
                PurgeCapturedData();

            SetOutcomeStatus(
                LanguageService.Get(purgeData ? "uninstall.ok.purged" : "uninstall.packageDone"),
                StatusSeverity.Success,
                toastImportant: true);
            // The package is gone. Quit on every success so a kept-settings removal does not
            // leave the window open over a binary the package manager just deleted.
            await ExitAsync().ConfigureAwait(true);
            return;
        }

        // 126/127 from pkexec mean "dismissed the prompt" or "not authorized"; both are a cancel,
        // not an error the user needs to act on.
        if (exitCode is 126 or 127)
        {
            SetOutcomeStatus(
                LanguageService.Get("uninstall.packageCancelled"),
                StatusSeverity.Neutral);
            return;
        }

        SetOutcomeStatus(
            LanguageService.Format("uninstall.packageFailed", exitCode, removal.CommandLine),
            StatusSeverity.Error,
            toastImportant: true);
    }

    /// <summary>The deb/rpm removal for this install, or null when the manager cannot be identified.</summary>
    internal static PackageRemoval? PackageRemovalForThisInstall()
    {
        if (!OperatingSystem.IsLinux())
            return null;

        if (File.Exists("/usr/bin/dpkg-query"))
            return PackageRemovalForManagers(hasDpkg: true, hasRpm: false);

        if (!File.Exists("/usr/bin/rpm"))
            return null;

        // dnf is not installed on openSUSE, and older Enterprise Linux has yum only.
        var rpmTool = FirstExistingRpmTool(File.Exists);
        return rpmTool is null
            ? null
            : RpmRemoval(rpmTool, "titanium-inspector");
    }

    /// <summary>rpm-family managers, in preference order.</summary>
    private static readonly string[] RpmToolCandidates = ["/usr/bin/dnf", "/usr/bin/yum", "/usr/bin/zypper"];

    /// <summary>The first rpm-family manager that is actually installed, in preference order.</summary>
    internal static string? FirstExistingRpmTool(Func<string, bool> exists) =>
        RpmToolCandidates.FirstOrDefault(exists);

    /// <summary>
    ///     Picks apt when dpkg is present, otherwise dnf when rpm is. A host that has both (some
    ///     Debian systems install rpm) must stay on apt, because that is the manager that owns
    ///     the installed deb.
    /// </summary>
    internal static PackageRemoval? PackageRemovalForManagers(bool hasDpkg, bool hasRpm) =>
        PackageRemovalForManagers(hasDpkg, hasRpm, hasRpm ? "/usr/bin/dnf" : null);

    /// <summary>Same decision, with the rpm manager chosen by the caller.</summary>
    internal static PackageRemoval? PackageRemovalForManagers(bool hasDpkg, bool hasRpm, string? rpmTool)
    {
        const string packageName = "titanium-inspector";

        if (hasDpkg)
            return new PackageRemoval(
                "/usr/bin/apt-get",
                ["remove", "-y", packageName],
                $"sudo apt-get remove {packageName}");

        if (hasRpm && !string.IsNullOrEmpty(rpmTool))
            return RpmRemoval(rpmTool, packageName);

        return null;
    }

    /// <summary>Removal command for one rpm-family manager.</summary>
    internal static PackageRemoval RpmRemoval(string tool, string packageName)
    {
        if (tool.EndsWith("zypper", StringComparison.Ordinal))
        {
            return new PackageRemoval(
                tool,
                ["--non-interactive", "remove", packageName],
                $"sudo zypper --non-interactive remove {packageName}");
        }

        var name = Path.GetFileName(tool);
        return new PackageRemoval(
            tool,
            ["remove", "-y", packageName],
            $"sudo {name} remove -y {packageName}");
    }

    /// <summary>
    ///     Deletes settings and captured sessions after the package manager has removed the app.
    ///     Further saves are stopped first so closing the window cannot write the files back.
    /// </summary>
    private void PurgeCapturedData()
    {
        _settings.SuppressSaves();
        if (PurgeCapturedDataForTests is { } injected)
        {
            injected();
            return;
        }

        if (!OperatingSystem.IsLinux())
            return;

#pragma warning disable CA1416 // LinuxUninstall is linux-only; the caller already checked the OS
        LinuxUninstall.Run(new LinuxUninstallOptions { PurgeData = true });
#pragma warning restore CA1416
    }

    /// <summary>
    ///     Runs the removal with the least intrusive privilege escalation available: an already
    ///     authorized sudo, else pkexec's graphical prompt.
    /// </summary>
    private static async Task<int> RunPackageRemovalAsync(PackageRemoval removal)
    {
        try
        {
            // sudo -n never prompts and never takes the session terminal. Try it before pkexec.
            if (File.Exists("/usr/bin/sudo")
                && await Start("/usr/bin/sudo", ["-n", "true"]).ConfigureAwait(false) == 0)
            {
                return await Start("/usr/bin/sudo", ["-n", removal.Tool, .. removal.Arguments])
                    .ConfigureAwait(false);
            }

            // --disable-internal-agent keeps pkexec from starting its text helper. That helper
            // opens the controlling terminal and stops the foreground process group; on an RDP
            // session that group includes the display server, so the desktop freezes on the
            // last frame and the password can never be typed. A registered graphical agent
            // still shows its dialog. With none, pkexec exits 127 immediately.
            if (File.Exists("/usr/bin/pkexec"))
            {
                return await Start(
                    "/usr/bin/pkexec",
                    ["--disable-internal-agent", removal.Tool, .. removal.Arguments])
                    .ConfigureAwait(false);
            }

            return 127;
        }
        catch (Exception)
        {
            return -1;
        }

        static async Task<int> Start(string file, string[] args)
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = false,
            };
            foreach (var arg in args)
                info.ArgumentList.Add(arg);

            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return -1;

            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    /// <summary>True when this process runs from the deb/rpm install root.</summary>
    internal static bool IsPackageInstallPath(string? processPath) =>
        IsPackageInstallPathForTests?.Invoke(processPath)
        ?? (!string.IsNullOrEmpty(processPath)
            && processPath.StartsWith("/opt/titanium-inspector/", StringComparison.Ordinal));
    private void ReportUpToDateOrWarning(string message)
    {
        var upToDate = message.Contains("up to date", StringComparison.OrdinalIgnoreCase)
            || message.Contains("No newer Beta", StringComparison.OrdinalIgnoreCase);
        if (upToDate)
        {
            SetTransientStatus(
                message,
                StatusSeverity.Neutral,
                toastImportant: true,
                revertMs: 4000,
                toastSeverity: StatusSeverity.Success);
            return;
        }

        SetOutcomeStatus(message, StatusSeverity.Warning, toastImportant: true);
    }

    /// <summary>Startup or Help → Check for updates. When <paramref name="promptIfAvailable"/>, offer install dialog.</summary>
    public async Task CheckUpdatesAsync(bool promptIfAvailable = true)
    {
        var refuse = UpdateService.RefuseApplyReason();
        if (refuse is not null && promptIfAvailable)
        {
            // A refused apply is not the only outcome: an AppImage in a read-only folder can
            // still be installed locally, so offer that rather than only reporting the block.
            SetOutcomeStatus(refuse, StatusSeverity.Warning, toastImportant: true);
            if (OperatingSystem.IsMacOS())
                _ = await TryOfferMacDmgMoveAsync().ConfigureAwait(true);
            else if (OperatingSystem.IsLinux())
                _ = await TryOfferLinuxAppImageInstallAsync().ConfigureAwait(true);
            return;
        }

        var channel = _updates.ChannelDisplayName;
        SetStatus($"Checking for updates ({channel})…", StatusSeverity.Busy);
        var result = await _updates.CheckAsync(_statusRevertCts?.Token ?? CancellationToken.None);
        if (!result.UpdateAvailable || string.IsNullOrEmpty(result.AssetUrl))
        {
            ReportUpToDateOrWarning(result.Message);
            return;
        }

        SetOutcomeStatus(result.Message, StatusSeverity.Success, toastImportant: true);
        if (!promptIfAvailable)
        {
            return;
        }

        var owner = TryGetMainWindow();
        var version = result.RemoteVersion ?? "";
        if (!await AwaitDialogAsync(_dialogs.ConfirmInstallUpdateAsync(owner, version, result.ChannelDisplay, result.OfferKind)))
        {
            SetOutcomeStatus(result.Message, StatusSeverity.Success);
            return;
        }

        SetStatus(
            result.ApplyKind == UpdateApplyKind.Chocolatey
                ? "Starting Chocolatey…"
                : "Downloading update…",
            StatusSeverity.Busy);
        var (ok, message) = await _updates.DownloadAndStartApplyAsync(result, _statusRevertCts?.Token ?? CancellationToken.None);
        SetOutcomeStatus(message, ok ? StatusSeverity.Success : StatusSeverity.Error, toastImportant: true);
        if (!ok)
        {
            return;
        }

        SetStatus($"Installing {version} ({result.ChannelDisplay})… restarting.", StatusSeverity.Busy);
        BeginBackgroundShutdown();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
        else
        {
            TryGetMainWindow()?.Close();
        }
    }
    private async Task ReplaySelectedAsync()
    {
        if (SelectedSession is null)
        {
            SetGuardStatus("Select a session to replay");
            return;
        }

        SetStatus("Replaying…", StatusSeverity.Busy);
        await _store.EnsureBodiesLoadedAsync(SelectedSession, _statusRevertCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        var result = await ReplayService.ReplayAsync(
            SelectedSession,
            new ReplayRequestOptions(
                IgnoreServerCertificateErrors: _interception.IgnoreServerCertificateErrors),
            cancellationToken: _statusRevertCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        await MarshalToUiAsync(() =>
        {
            SetOutcomeStatus(
                result.Ok
                    ? $"Replay → HTTP {result.StatusCode}: {Truncate(result.Message, 120)}"
                    : "Replay failed: " + result.Message,
                result.Ok ? StatusSeverity.Success : StatusSeverity.Error,
                toastImportant: !result.Ok);
        }, StatusCancelToken).ConfigureAwait(false);
    }
    private async Task SendComposerAsync()
    {
        if (string.IsNullOrWhiteSpace(ComposerUrl))
        {
            SetGuardStatus("Composer URL is required");
            return;
        }

        if (string.IsNullOrWhiteSpace(ComposerBodyFilePath)
            && !string.IsNullOrEmpty(ComposerBody)
            && ComposerBody.Length > InspectorBodyLimits.MaxBodyBytes)
        {
            SetOutcomeStatus(
                $"Composer body is {SessionDisplayFormat.FormatByteSize(ComposerBody.Length)} — consider Load body from file",
                StatusSeverity.Warning);
        }

        SetStatus("Composer sending…", StatusSeverity.Busy);
        var template = new SessionSnapshot
        {
            Method = string.IsNullOrWhiteSpace(ComposerMethod) ? "GET" : ComposerMethod,
            Url = ComposerUrl,
            RequestHeadersText = ComposerHeaders,
            RequestBodyText = HasComposerBodyFile ? null : ComposerBody,
            ContentType = GuessContentType(ComposerHeaders),
        };

        ReplayResult result;
        try
        {
            result = await ReplayService.ReplayAsync(
                template,
                new ReplayRequestOptions(
                    EditedUrl: ComposerUrl,
                    EditedMethod: ComposerMethod,
                    EditedBody: HasComposerBodyFile ? null : ComposerBody,
                    EditedHeaders: ComposerHeaders,
                    BodyFilePath: ComposerBodyFilePath,
                    IgnoreServerCertificateErrors: _interception.IgnoreServerCertificateErrors),
                cancellationToken: _statusRevertCts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            SetOutcomeStatus("Composer failed: " + Truncate(ex.Message, 160), StatusSeverity.Error, toastImportant: true);
            return;
        }

        if (!result.Ok)
        {
            SetOutcomeStatus("Composer failed: " + result.Message, StatusSeverity.Error, toastImportant: true);
            return;
        }

        var requestPreview = HasComposerBodyFile
            ? $"(file: {Path.GetFileName(ComposerBodyFilePath)})"
            : InspectorBodyLimits.TruncateText(ComposerBody ?? "");
        var snap = new SessionSnapshot
        {
            Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Method = template.Method,
            Url = ComposerUrl,
            Host = TryHost(ComposerUrl),
            StartedUtc = DateTimeOffset.UtcNow,
            RequestHeadersText = ComposerHeaders,
            RequestBodyText = requestPreview,
            StatusCode = result.StatusCode,
            ResponseHeadersText = result.ResponseHeaders,
            ResponseBodyText = result.ResponseBody,
            ResponseBodyBytes = result.ResponseBodyBytes,
            ResponseBodyOriginalSize = result.ResponseBodyOriginalSize,
            ResponseBodyCapture = result.ResponseBodyCapture,
            ContentType = template.ContentType,
            BodySize = result.ResponseBodyOriginalSize ?? result.ResponseBody?.Length,
            Protocol = "Composer",
        };

        _store.Add(snap);
        OnSessionAddedToFilter(snap);
        RefreshSessionCountText();
        // Select the synthetic row without forcing Inspect open (Composer may already be showing).
        SelectSessionWithoutOpeningDetails(snap);
        SetOutcomeStatus($"Composer → HTTP {result.StatusCode} (session #{snap.Id})", StatusSeverity.Success);
    }
    private static string? GuessContentType(string headers)
    {
        var map = SessionInspectors.ParseHeaderBlock(headers);
        return map.TryGetValue("Content-Type", out var ct) ? ct : null;
    }
}
