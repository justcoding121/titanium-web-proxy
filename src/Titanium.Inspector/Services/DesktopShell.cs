using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Titanium.Inspector.Services;

/// <summary>
/// Cross-platform open-in-file-manager helpers. Command builders are pure for unit tests;
/// <see cref="TryOpenDirectory"/> / <see cref="TryRevealFileOrOpenDirectory"/> invoke the OS.
/// </summary>
/// <remarks>
/// Arguments are never assembled into a shell-style string: each token is passed through
/// <see cref="ProcessStartInfo.ArgumentList"/>. On Unix .NET parses an <c>Arguments</c> string
/// itself and honours only double quotes, so a single-quoted path such as
/// <c>'/Users/me/Library/Application Support/…'</c> reaches <c>open</c>/<c>xdg-open</c> with its
/// quotes attached and fails. Windows <c>explorer.exe</c> keeps a raw command line because it
/// needs the exact <c>/select,"C:\path"</c> form, which is not the same as a quoted token.
/// </remarks>
public static class DesktopShell
{
    /// <summary>Executable plus how to launch it: literal argv on Unix, an exact command line for explorer.</summary>
    public readonly record struct ShellCommand(
        string FileName,
        IReadOnlyList<string> ArgumentList,
        string? RawArguments = null);

    /// <summary>
    /// How long to wait for a launcher that reports its own failure. Past this the child has handed
    /// off to the file manager (or is waiting on a portal dialog), and still running is success.
    /// </summary>
    private static readonly TimeSpan LauncherExitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Linux fallbacks in preference order. <c>xdg-open</c> is the standard entry point, but it is a
    /// shell script that fails outright on minimal or partially configured desktops, so the
    /// underlying desktop tools and file managers are worth trying in turn.
    /// </summary>
    private static readonly string[] LinuxOpeners =
    [
        "xdg-open",
        "gio",
        "kde-open5",
        "kde-open",
        "gnome-open",
        "nautilus",
        "dolphin",
        "thunar",
        "nemo",
        "caja",
        "pcmanfm",
    ];

    /// <summary>Test seam: substitutes the executable used for a launcher name.</summary>
    internal static Func<string, string>? ResolveExecutableOverrideForTests { get; set; }

    /// <summary>Test seam: observes that a launcher was started, with its process id.</summary>
    internal static Action<int>? LaunchedForTests { get; set; }

    public static bool TryBuildOpenDirectory(
        string? directory,
        OSPlatform platform,
        out ShellCommand command,
        out string? error)
    {
        command = default;
        error = null;
        if (string.IsNullOrWhiteSpace(directory))
        {
            error = "Directory path is empty.";
            return false;
        }

        var full = Path.GetFullPath(directory.Trim());
        if (platform == OSPlatform.Windows)
        {
            command = new ShellCommand("explorer.exe", Array.Empty<string>(), QuoteWindowsArg(full));
            return true;
        }

        if (platform == OSPlatform.OSX)
        {
            command = new ShellCommand("open", new[] { full });
            return true;
        }

        if (platform == OSPlatform.Linux)
        {
            command = new ShellCommand("xdg-open", new[] { full });
            return true;
        }

        error = "Unsupported operating system.";
        return false;
    }

    public static bool TryBuildRevealFile(
        string? filePath,
        OSPlatform platform,
        out ShellCommand command,
        out string? error)
    {
        command = default;
        error = null;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "File path is empty.";
            return false;
        }

        var full = Path.GetFullPath(filePath.Trim());
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(directory))
        {
            error = "File path has no directory.";
            return false;
        }

        if (platform == OSPlatform.Windows)
        {
            // explorer /select,"C:\path\file.log" — the quote must open the path itself.
            command = new ShellCommand(
                "explorer.exe",
                Array.Empty<string>(),
                "/select," + QuoteWindowsArg(full));
            return true;
        }

        if (platform == OSPlatform.OSX)
        {
            command = new ShellCommand("open", new[] { "-R", full });
            return true;
        }

        if (platform == OSPlatform.Linux)
        {
            // No portable reveal; open the containing folder.
            return TryBuildOpenDirectory(directory, platform, out command, out error);
        }

        error = "Unsupported operating system.";
        return false;
    }

    public static bool TryOpenDirectory(string? directory, out string? error) =>
        TryOpenDirectory(directory, GetCurrentPlatform(), onOpened: null, out error);

    public static bool TryOpenDirectory(string? directory, OSPlatform platform, out string? error) =>
        TryOpenDirectory(directory, platform, onOpened: null, out error);

    /// <summary>
    /// Opens <paramref name="directory"/>. <paramref name="onOpened"/> runs after the launcher
    /// accepts the request, so the caller can step its own window back and let the folder be seen.
    /// </summary>
    public static bool TryOpenDirectory(
        string? directory,
        OSPlatform platform,
        Action? onOpened,
        out string? error)
    {
        if (!TryBuildOpenDirectory(directory, platform, out var command, out error))
        {
            return false;
        }

        return TryStartCreating(directory, platform, command, onOpened, out error);
    }

    /// <summary>
    /// Launches <paramref name="command"/> against <paramref name="directory"/> without going through the
    /// platform builder, so a test can force a child that fails.
    /// </summary>
    internal static bool TryOpenDirectory(string? directory, ShellCommand command, out string? error) =>
        TryStartCreating(directory, GetCurrentPlatform(), command, onOpened: null, out error);

    /// <summary>
    /// Same call, completed off the UI thread. The launcher round trip can take seconds when the
    /// desktop is slow to answer, and the old synchronous call froze the window it was clicked in.
    /// </summary>
    public static Task<(bool Ok, string? Error)> TryOpenDirectoryAsync(
        string? directory,
        Action? onOpened = null) =>
        Task.Run(() =>
        {
            var ok = TryOpenDirectory(directory, GetCurrentPlatform(), onOpened, out var error);
            return (ok, error);
        });

    private static bool TryStartCreating(
        string? directory,
        OSPlatform platform,
        ShellCommand command,
        Action? onOpened,
        out string? error)
    {
        error = null;
        string full;
        try
        {
            full = Path.GetFullPath(directory!.Trim());
            Directory.CreateDirectory(full);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        return platform == OSPlatform.Linux
            ? LaunchLinuxOpeners(full, command, onOpened, out error)
            : Launch(command, platform != OSPlatform.Windows, onOpened, out error);
    }

    public static bool TryRevealFileOrOpenDirectory(string? filePath, out string? error) =>
        TryRevealFileOrOpenDirectory(filePath, GetCurrentPlatform(), onOpened: null, out error);

    public static bool TryRevealFileOrOpenDirectory(string? filePath, OSPlatform platform, out string? error) =>
        TryRevealFileOrOpenDirectory(filePath, platform, onOpened: null, out error);

    /// <summary>Same call, completed off the UI thread; see <see cref="TryOpenDirectoryAsync"/>.</summary>
    public static Task<(bool Ok, string? Error)> TryRevealFileOrOpenDirectoryAsync(
        string? filePath,
        Action? onOpened = null) =>
        Task.Run(() =>
        {
            var ok = TryRevealFileOrOpenDirectory(
                filePath, GetCurrentPlatform(), onOpened, out var error);
            return (ok, error);
        });

    private static bool TryRevealFileOrOpenDirectory(
        string? filePath,
        OSPlatform platform,
        Action? onOpened,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "File path is empty.";
            return false;
        }

        var full = Path.GetFullPath(filePath.Trim());
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(directory))
        {
            error = "File path has no directory.";
            return false;
        }

        if (!TryBuildRevealFile(full, platform, out var command, out error))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        // Linux has no portable reveal, so TryBuildRevealFile returns a folder open; route it through
        // the same opener fallback rather than a single xdg-open attempt.
        return platform == OSPlatform.Linux
            ? LaunchLinuxOpeners(directory, command, onOpened, out error)
            : Launch(command, platform != OSPlatform.Windows, onOpened, out error);
    }

    public static OSPlatform GetCurrentPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return OSPlatform.Windows;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return OSPlatform.OSX;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return OSPlatform.Linux;
        }

        return OSPlatform.Create("Unknown");
    }

    /// <summary>
    /// Tries the built launcher first, then the standard Linux openers in turn, stopping at the first
    /// that succeeds. xdg-open reports a bad path as a non-zero exit, which was previously ignored
    /// entirely, and it can be missing or broken on minimal desktops.
    /// </summary>
    private static bool LaunchLinuxOpeners(
        string full,
        ShellCommand primary,
        Action? onOpened,
        out string? error)
    {
        error = null;
        var lastError = (string?)null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in BuildLinuxOpenDirectoryCandidates(full).Prepend(primary))
        {
            if (!seen.Add(candidate.FileName))
            {
                continue;
            }

            if (Launch(candidate, trustExitCode: true, onOpened, out var candidateError))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(candidateError))
            {
                lastError = candidateError;
            }
        }

        error = lastError ?? "No file manager could open " + full + ".";
        return false;
    }

    /// <summary>Linux open attempts, best first. <c>gio</c> takes its own <c>open</c> subcommand.</summary>
    private static IEnumerable<ShellCommand> BuildLinuxOpenDirectoryCandidates(string full)
    {
        foreach (var opener in LinuxOpeners)
        {
            yield return opener == "gio"
                ? new ShellCommand(opener, new[] { "open", full })
                : new ShellCommand(opener, new[] { full });
        }
    }

    /// <summary>Starts the launcher, treating a reported child failure as an error.</summary>
    /// <param name="trustExitCode">
    /// False for <c>explorer.exe</c>, which returns 1 even when it opened the folder successfully, so
    /// Windows keeps its previous behavior: launch success is the only signal there.
    /// </param>
    /// <param name="onOpened">
    /// Invoked once the launcher accepts the request, so the caller can yield the foreground.
    /// </param>
    private static bool Launch(ShellCommand command, bool trustExitCode, Action? onOpened, out string? error)
    {
        error = null;
        var executable = ResolveExecutable(command.FileName);
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            // Only the trusted path reads stderr; explorer.exe keeps its original, minimal setup.
            RedirectStandardError = trustExitCode,
        };

        if (command.RawArguments is { } raw)
        {
            psi.Arguments = raw;
        }
        else
        {
            // ArgumentList passes each token through untouched: spaces, quotes, and apostrophes in a
            // path need no shell-style quoting of our own.
            for (var i = 0; i < command.ArgumentList.Count; i++)
            {
                psi.ArgumentList.Add(command.ArgumentList[i]);
            }
        }

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        if (process is null)
        {
            error = "Could not start " + executable + ".";
            return false;
        }

        LaunchedForTests?.Invoke(process.Id);

        if (!trustExitCode)
        {
            // Windows: explorer.exe detaches immediately; its exit code is meaningless.
            NotifyOpened(onOpened);
            return true;
        }

        try
        {
            // `open`/`xdg-open` fork and return at once; a bad path shows up only as a non-zero exit
            // with a message on stderr. Without reading it the caller reported success and the
            // button looked dead with no feedback.
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(LauncherExitTimeout))
            {
                // Handed off to the file manager (or waiting on a portal dialog). Deliberately left
                // undisposed: the stderr read is still in flight, and the child exits on its own.
                NotifyOpened(onOpened);
                return true;
            }

            if (process.ExitCode == 0)
            {
                NotifyOpened(onOpened);
                return true;
            }

            error = stderr.Wait(TimeSpan.FromSeconds(1)) && !string.IsNullOrWhiteSpace(stderr.Result)
                ? stderr.Result.Trim()
                : executable + " exited with code " + process.ExitCode + ".";
            return false;
        }
        catch (Exception ex)
        {
            // Never let process bookkeeping surface as an unhandled UI-thread exception.
            error = ex.Message;
            return false;
        }
        finally
        {
            if (process.HasExited)
            {
                try
                {
                    process.Dispose();
                }
                catch
                {
                    // best-effort
                }
            }
        }
    }

    /// <summary>Reports a successful open. A throw here must not turn it into a failure.</summary>
    private static void NotifyOpened(Action? onOpened)
    {
        try
        {
            onOpened?.Invoke();
        }
        catch
        {
            // Yielding the foreground is cosmetic; the folder is open either way.
        }
    }

    /// <summary>
    /// Prefers an absolute path so a hijacked PATH entry cannot be executed, and so a launcher that
    /// exists but is missing from PATH is still found. Falls back to the bare name.
    /// </summary>
    private static string ResolveExecutable(string name)
    {
        if (ResolveExecutableOverrideForTests is { } resolve)
        {
            return resolve(name);
        }

        if (name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
        {
            return name;
        }

        foreach (var directory in new[] { "/usr/bin", "/usr/local/bin", "/bin", "/snap/bin" })
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return name;
    }

    private static string QuoteWindowsArg(string path) =>
        "\"" + path.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
