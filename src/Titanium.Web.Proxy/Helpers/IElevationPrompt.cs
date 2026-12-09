using System;
using System.Diagnostics;

namespace Titanium.Web.Proxy.Helpers;

/// <summary>
///     Runs a command with an OS admin prompt (UAC / macOS auth / polkit). Cancel returns null.
/// </summary>
internal interface IElevationPrompt
{
    /// <summary>
    ///     Prompts for elevation and runs <paramref name="fileName"/> <paramref name="arguments"/>.
    ///     Returns the process result, or null if the user cancelled / no GUI / launch failed.
    /// </summary>
    ProcessRunResult? RunElevated(string fileName, string arguments);
}

/// <summary>OS-native elevation: Windows runas, macOS osascript admin, Linux pkexec.</summary>
internal sealed class OsElevationPrompt : IElevationPrompt
{
    private readonly IProcessRunner _runner;

    public OsElevationPrompt(IProcessRunner? runner = null)
    {
        _runner = runner ?? new ProcessRunner();
    }

    public ProcessRunResult? RunElevated(string fileName, string arguments)
    {
        if (RunTime.IsWindows)
            return RunWindowsElevated(fileName, arguments);

        if (RunTime.IsMac)
            return RunMacElevated(fileName, arguments);

        if (RunTime.IsLinux)
            return RunLinuxElevated(fileName, arguments);

        return null;
    }

    private static ProcessRunResult? RunWindowsElevated(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                ErrorDialog = false
            };

            using var process = Process.Start(psi);
            if (process is null) return null;

            process.WaitForExit();
            // stdout/stderr not available with UseShellExecute + runas
            return new ProcessRunResult(process.ExitCode, string.Empty, string.Empty);
        }
        catch (Exception)
        {
            // User cancelled UAC or elevation unavailable
            return null;
        }
    }

    private ProcessRunResult? RunMacElevated(string fileName, string arguments)
    {
        // osascript prompts with the standard macOS admin password dialog.
        var shell = EscapeForAppleScript($"'{EscapeSingleQuotes(fileName)}' {arguments}");
        var script = $"do shell script \"{shell}\" with administrator privileges";
        return _runner.Run("/usr/bin/osascript", $"-e {QuoteForProcess(script)}");
    }

    /// <summary>
    ///     How long an elevated package install may run. The trust-tool default is 15 seconds,
    ///     which is shorter than a polkit prompt plus <c>dnf</c>/<c>apt-get</c> and would SIGKILL
    ///     the package manager mid-transaction.
    /// </summary>
    internal static readonly TimeSpan LinuxElevationTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Passwordless <c>sudo -n</c> never touches the terminal. Otherwise
    ///     <c>pkexec --disable-internal-agent</c> uses the graphical polkit agent only.
    ///     A bare <c>pkexec</c> starts its text agent, which reads the controlling terminal.
    ///     The kernel then stops that process group with SIGTTIN. On xrdp that group is the
    ///     whole desktop (Xvnc, the window manager, Chrome), so the remote session freezes
    ///     and the machine looks offline. The same command installs <c>libnss3-tools</c> on
    ///     Debian and <c>nss-tools</c> on Fedora, so both paths must avoid the text agent.
    /// </summary>
    internal static (string FileName, string Arguments) BuildLinuxElevationCommand(
        bool passwordlessSudo, string fileName, string arguments)
    {
        var command = $"{QuoteForProcess(fileName)} {arguments}";
        return passwordlessSudo
            ? ("sudo", "-n " + command)
            : ("pkexec", "--disable-internal-agent " + command);
    }

    internal ProcessRunResult? RunLinuxElevated(string fileName, string arguments)
    {
        var passwordless = HasPasswordlessSudoFor(_runner, fileName, arguments);
        var launch = BuildLinuxElevationCommand(passwordless, fileName, arguments);
        return _runner.Run(launch.FileName, launch.Arguments, timeout: LinuxElevationTimeout);
    }

    /// <summary>
    ///     True when <c>sudo -n</c> can run <paramref name="fileName"/> without a password.
    ///     <c>sudo -n true</c> is not that check: a host may allow passwordless <c>true</c> while the
    ///     package manager still needs a password, and <c>sudo -n</c> would then fail instead of
    ///     falling back to the graphical polkit agent. <c>sudo -n -l -- command</c> exits 0 only when
    ///     sudo can list that command without prompting; the listed text must name the command so an
    ///     empty success is not treated as permission.
    /// </summary>
    internal static bool HasPasswordlessSudoFor(IProcessRunner runner, string fileName, string arguments)
    {
        var command = $"{QuoteForProcess(fileName)} {arguments}".TrimEnd();
        var listed = runner.Run("sudo", "-n -l -- " + command, timeout: TimeSpan.FromSeconds(5));
        return listed is { Succeeded: true }
               && listed.StandardOutput.Contains(fileName, StringComparison.Ordinal);
    }

    private static string EscapeSingleQuotes(string value) => value.Replace("'", "'\\''");

    private static string EscapeForAppleScript(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string QuoteForProcess(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        if (value.IndexOfAny([' ', '\t', '"', '\'']) < 0) return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }
}
