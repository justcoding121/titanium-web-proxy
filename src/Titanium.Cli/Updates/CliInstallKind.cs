using System.Diagnostics;

namespace Titanium.Cli.Updates;

/// <summary>How this CLI copy was installed. Decides how an update may be applied.</summary>
internal enum CliInstallKind
{
    /// <summary>Plain directory (zip, or the installer's ~/.local payload).</summary>
    Zip,

    /// <summary>Installed by the deb package under /opt/titanium-cli.</summary>
    Deb,

    /// <summary>Installed by the rpm package under /opt/titanium-cli.</summary>
    Rpm,

    /// <summary>winget portable package. The manifest owns the version, so a zip overlay would be replaced on the next upgrade.</summary>
    Winget,

    /// <summary>Chocolatey zip package under the Chocolatey lib folder.</summary>
    Chocolatey,

    /// <summary>Homebrew formula. The cellar copy is replaced by <c>brew upgrade</c>.</summary>
    Homebrew,
}

/// <summary>
/// Detects the install kind and the commands needed to update it. Paths and the package
/// query are injectable so the decision can be tested without a real install.
/// </summary>
internal static class CliInstallKindDetector
{
    /// <summary>Package-managed install root written by the deb/rpm packaging.</summary>
    internal const string PackageRoot = "/opt/titanium-cli";

    /// <summary>Test hook: overrides <c>AppContext.BaseDirectory</c>.</summary>
    internal static string? BaseDirectoryForTests { get; set; }

    /// <summary>Test hook: replaces the dpkg/rpm probe with a caller-supplied predicate.</summary>
    internal static Func<string, bool> PackageOwnedProbeForTests { get; set; } = DefaultPackageOwned;

    /// <summary>
    /// The ownership decision with an injectable process probe. Production uses
    /// <see cref="PackageQuerySucceeds"/>; tests assert the exact dpkg/rpm arguments without
    /// running a package manager (the coverage host has neither).
    /// </summary>
    internal static bool QueryOwnershipForTests(string kind, Func<string, string[], bool> probe) =>
        kind switch
        {
            // 'dpkg-query -W <pkg>' also succeeds for a removed package that left config files
            // behind, so ownership is asked of the binary path instead.
            "deb" => probe("/usr/bin/dpkg-query", ["-S", PackageRoot + "/titanium"]),
            "rpm" => probe("/usr/bin/rpm", ["-qf", PackageRoot + "/titanium"]),
            _ => false,
        };

    /// <summary>
    ///     Test hook: forces the Linux decision path. The install kinds only exist on Linux, and
    ///     the coverage host is Windows, so without this the whole decision is untestable there.
    /// </summary>
    internal static bool? IsLinuxForTests { get; set; }

    private static bool IsLinux => IsLinuxForTests ?? OperatingSystem.IsLinux();

    internal static string BaseDirectory =>
        (BaseDirectoryForTests ?? AppContext.BaseDirectory).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static CliInstallKind Detect() => Detect(BaseDirectory, PackageOwnedProbeForTests);

    internal static CliInstallKind Detect(string baseDirectory, Func<string, bool> packageOwned)
    {
        // These managers keep their own copy of the files. A directory overlay desyncs them
        // on every OS, so the path is checked before the Linux package-root decision.
        var external = DetectExternalManager(baseDirectory);
        if (external is not null)
            return external.Value;

        if (!IsLinux)
            return CliInstallKind.Zip;

        var full = Path.GetFullPath(baseDirectory).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Compare the normalized root so the decision is the same on every host (the coverage
        // host is Windows and normalizes "/opt/titanium-cli" to a drive-letter path).
        var root = Path.GetFullPath(PackageRoot).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var inPackageRoot = full.Equals(root, StringComparison.Ordinal)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!inPackageRoot)
            return CliInstallKind.Zip;

        if (packageOwned("deb"))
            return CliInstallKind.Deb;
        if (packageOwned("rpm"))
            return CliInstallKind.Rpm;

        // A writable /opt copy that no package owns behaves like a plain directory.
        return CliInstallKind.Zip;
    }

    /// <summary>
    ///     Winget, Chocolatey, or Homebrew when <paramref name="baseDirectory"/> is inside that
    ///     install. Null for a direct zip, deb, or rpm.
    /// </summary>
    internal static CliInstallKind? DetectExternalManager(string baseDirectory)
    {
        var path = baseDirectory.Replace('\\', '/');
        if (ContainsSegment(path, "chocolatey") && HasConsecutive(path, "lib", "titanium-cli"))
            return CliInstallKind.Chocolatey;

        // A custom ChocolateyInstall root does not contain the default "chocolatey" segment.
        if (IsUnderChocolateyInstall(path))
            return CliInstallKind.Chocolatey;

        if (HasConsecutive(path, "WinGet", "Packages") || HasConsecutive(path, "WinGet", "Links"))
            return CliInstallKind.Winget;

        // Cellar/titanium is the formula layout on macOS and Linux. A direct /opt/titanium-cli
        // install does not use that directory.
        if (HasConsecutive(path, "Cellar", "titanium"))
            return CliInstallKind.Homebrew;

        return null;
    }

    /// <summary>
    ///     The command that updates a manager-owned install. Null when this copy updates itself.
    /// </summary>
    internal static string? ExternalUpdateCommand(CliInstallKind kind) => kind switch
    {
        CliInstallKind.Chocolatey => "choco upgrade titanium-cli",
        CliInstallKind.Winget => "winget upgrade --id justcoding121.TitaniumCli",
        CliInstallKind.Homebrew => "brew upgrade titanium",
        _ => null,
    };

    private static bool IsUnderChocolateyInstall(string slashPath)
    {
        var root = Environment.GetEnvironmentVariable("ChocolateyInstall");
        if (string.IsNullOrWhiteSpace(root))
            return false;

        var prefix = root.Replace('\\', '/').TrimEnd('/');
        var lib = prefix + "/lib/titanium-cli";
        return slashPath.Equals(lib, StringComparison.OrdinalIgnoreCase)
            || slashPath.StartsWith(lib + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsSegment(string path, string segment) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals(segment, StringComparison.OrdinalIgnoreCase));

    private static bool HasConsecutive(string path, string first, string second)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals(first, StringComparison.OrdinalIgnoreCase)
                && parts[i + 1].Equals(second, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Package that owns the current install, used in user-facing messages.</summary>
    internal static string PackageManagerFor(CliInstallKind kind) => kind switch
    {
        CliInstallKind.Deb => "apt",
        CliInstallKind.Rpm => "dnf",
        CliInstallKind.Winget => "winget",
        CliInstallKind.Chocolatey => "chocolatey",
        CliInstallKind.Homebrew => "homebrew",
        _ => "",
    };

    /// <summary>Test hook: replaces the package-query probe.</summary>
    internal static Func<string, string[], bool> PackageQueryForTests { get; set; } = PackageQuerySucceeds;

    private static bool DefaultPackageOwned(string kind) => QueryOwnershipForTests(kind, PackageQuerySucceeds);

    private static bool PackageQuerySucceeds(string fileName, params string[] args) =>
        RunOwnershipProbe(fileName, args, timeoutMs: 10_000);

    /// <summary>
    ///     Runs a package-manager ownership query. A timeout is an undecided install, not "unowned":
    ///     callers must not fall through to a zip overlay.
    /// </summary>
    internal static bool RunOwnershipProbe(string fileName, IReadOnlyList<string> args, int timeoutMs)
    {
        if (!File.Exists(fileName))
            return false;

        var info = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info);
        if (process is null)
            return false;

        // Drain while waiting. A full unread pipe deadlocks WaitForExit and used to look like a hang
        // that then fell through as "not owned".
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already exited between the timeout and the kill.
            }

            try
            {
                process.WaitForExit(2_000);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // The process is gone.
            }

            try
            {
                Task.WhenAll(stdout, stderr).Wait(1_000);
            }
            catch (Exception ex) when (ex is AggregateException or IOException or ObjectDisposedException)
            {
                // The pipes closed when the process was killed.
            }

            throw new PackageOwnershipUndecidedException(fileName);
        }

        // No-timeout WaitForExit finishes redirected output after a successful timed wait.
        process.WaitForExit();
        _ = stdout.GetAwaiter().GetResult();
        _ = stderr.GetAwaiter().GetResult();
        return process.ExitCode == 0;
    }
}

/// <summary>The package query did not finish, so install ownership is unknown.</summary>
internal sealed class PackageOwnershipUndecidedException : Exception
{
    internal PackageOwnershipUndecidedException(string tool)
        : base("Could not decide how this CLI was installed: '" + tool +
               "' did not finish. Refusing to replace files.")
    {
    }
}
