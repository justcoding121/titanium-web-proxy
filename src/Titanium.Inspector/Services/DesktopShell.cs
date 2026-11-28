using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Titanium.Inspector.Services;

/// <summary>
/// Cross-platform open-in-file-manager helpers. Command builders are pure for unit tests;
/// <see cref="TryOpenDirectory"/> / <see cref="TryRevealFileOrOpenDirectory"/> invoke the OS.
/// </summary>
public static class DesktopShell
{
    /// <summary>
    /// Executable plus how to launch it. Unix takes literal argv via <see cref="ProcessStartInfo.ArgumentList"/>,
    /// because .NET splits an <c>Arguments</c> string itself and only honours double quotes: a single-quoted
    /// path such as <c>'/Users/me/Library/Application Support/…'</c> reached <c>open</c> with its quotes
    /// attached and failed. Windows keeps <see cref="RawArguments"/> where explorer needs an exact command
    /// line (<c>/select,"C:\path"</c> is not equivalent to a quoted <c>"/select,C:\path"</c> token).
    /// </summary>
    public readonly record struct ShellCommand(
        string FileName,
        IReadOnlyList<string> ArgumentList,
        string? RawArguments = null);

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
        TryOpenDirectory(directory, GetCurrentPlatform(), out error);

    public static bool TryOpenDirectory(string? directory, OSPlatform platform, out string? error)
    {
        if (!TryBuildOpenDirectory(directory, platform, out var command, out error))
        {
            return false;
        }

        return TryStartCreating(directory, command, out error);
    }

    /// <summary>
    /// Launches <paramref name="command"/> against <paramref name="directory"/> without going through the
    /// platform builder, so a test can force a child that fails.
    /// </summary>
    internal static bool TryOpenDirectory(string? directory, ShellCommand command, out string? error) =>
        TryStartCreating(directory, command, out error);

    private static bool TryStartCreating(string? directory, ShellCommand command, out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(Path.GetFullPath(directory!.Trim()));
            Start(command);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryRevealFileOrOpenDirectory(string? filePath, out string? error) =>
        TryRevealFileOrOpenDirectory(filePath, GetCurrentPlatform(), out error);

    public static bool TryRevealFileOrOpenDirectory(string? filePath, OSPlatform platform, out string? error)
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

        return TryStartCreating(directory, command, out error);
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

    private static void Start(ShellCommand command)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command.FileName,
            UseShellExecute = false,
            RedirectStandardError = true,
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

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start " + command.FileName + ".");

        // `start`/`xdg-open`/`open` fork and return at once; a bad path shows up only as a non-zero
        // exit with a message on stderr. Without this the caller reported success and the button
        // looked dead with no feedback.
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(5000))
        {
            return;
        }

        if (process.ExitCode != 0)
        {
            var detail = stderr.Trim();
            throw new IOException(
                string.IsNullOrEmpty(detail)
                    ? command.FileName + " exited with code " + process.ExitCode + "."
                    : detail);
        }
    }

    private static string QuoteWindowsArg(string path) =>
        "\"" + path.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
