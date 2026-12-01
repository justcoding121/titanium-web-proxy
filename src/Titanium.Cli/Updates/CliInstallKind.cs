namespace Titanium.Cli.Updates;

/// <summary>How this CLI copy was installed. Decides how an update may be applied.</summary>
internal enum CliInstallKind
{
    /// <summary>Plain directory (zip, or the installer's ~/.local payload).</summary>
    Zip,

    /// <summary>Running from an AppImage mount; only the image file can be replaced.</summary>
    AppImage,

    /// <summary>Installed by the deb package under /opt/titanium-cli.</summary>
    Deb,

    /// <summary>Installed by the rpm package under /opt/titanium-cli.</summary>
    Rpm,
}

/// <summary>
/// Detects the install kind and the commands needed to update it. Paths and the package
/// query are injectable so the decision can be tested without a real install.
/// </summary>
internal static class CliInstallKindDetector
{
    /// <summary>Package-managed install root written by the deb/rpm packaging.</summary>
    internal const string PackageRoot = "/opt/titanium-cli";

    /// <summary>Test hook: overrides <see cref="Environment.GetEnvironmentVariable"/> for APPIMAGE.</summary>
    internal static string? AppImageEnvForTests { get; set; }

    /// <summary>Test hook: overrides <see cref="Environment.GetEnvironmentVariable"/> for APPDIR.</summary>
    internal static string? AppDirForTests { get; set; }

    /// <summary>Test hook: replaces the AppImage existence probe.</summary>
    internal static Func<string, bool> AppImageExistsForTests { get; set; } = File.Exists;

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

    /// <summary>
    ///     The running AppImage path, or null when not AppImage-hosted.
    /// </summary>
    /// <remarks>
    ///     <c>APPIMAGE</c> is inherited by every child process, so a deb or zip CLI started from
    ///     an AppImage app's terminal would otherwise believe it is that AppImage and replace the
    ///     wrong file. Require <c>APPDIR</c> to be the mount this process runs from.
    /// </remarks>
    internal static string? RunningAppImage()
    {
        var value = AppImageEnvForTests ?? Environment.GetEnvironmentVariable("APPIMAGE");
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var appDir = AppDirForTests ?? Environment.GetEnvironmentVariable("APPDIR");
        if (string.IsNullOrWhiteSpace(appDir))
            return null;

        // Compare on one separator so the decision matches on every host (the coverage host is
        // Windows, where the separator differs from the Linux paths in the tests).
        static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

        var mount = Normalize(appDir);
        var baseDir = Normalize(BaseDirectory);
        if (!baseDir.StartsWith(mount + "/", StringComparison.Ordinal))
            return null;

        return AppImageExistsForTests(value) ? value : null;
    }

    internal static CliInstallKind Detect() => Detect(BaseDirectory, RunningAppImage(), PackageOwnedProbeForTests);

    internal static CliInstallKind Detect(string baseDirectory, string? appImage, Func<string, bool> packageOwned)
    {
        if (!IsLinux)
            return CliInstallKind.Zip;

        if (appImage is not null)
            return CliInstallKind.AppImage;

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

    /// <summary>True when installing a service from here would point at a temporary path.</summary>
    internal static bool ServiceInstallIsUnsafe(string? programPath)
    {
        if (string.IsNullOrWhiteSpace(programPath))
            return false;

        // Build the mount prefix from the platform temp path rather than a hardcoded /tmp, so the
        // check is the same on every host and does not name a publicly writable directory.
        var tempRoot = NormalizeSlashes(Path.GetTempPath()).TrimEnd('/');
        var normalized = NormalizeSlashes(Path.GetFullPath(programPath));
        if (normalized.StartsWith(tempRoot + "/.mount_", StringComparison.Ordinal)
            || normalized.Contains("/.mount_", StringComparison.Ordinal))
        {
            return true;
        }

        // Anywhere else under the temp root can be cleared by the system at any time, which
        // would leave the service pointing at a path that no longer exists.
        return normalized.StartsWith(tempRoot + "/", StringComparison.Ordinal) && RunningAppImage() is not null;
    }

    private static string NormalizeSlashes(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '/').Replace('\\', '/');

    /// <summary>Package that owns the current install, used in user-facing messages.</summary>
    internal static string PackageManagerFor(CliInstallKind kind) => kind switch
    {
        CliInstallKind.Deb => "apt",
        CliInstallKind.Rpm => "dnf",
        _ => "",
    };

    /// <summary>Test hook: replaces the package-query probe.</summary>
    internal static Func<string, string[], bool> PackageQueryForTests { get; set; } = PackageQuerySucceeds;

    private static bool DefaultPackageOwned(string kind) => QueryOwnershipForTests(kind, PackageQuerySucceeds);

    private static bool PackageQuerySucceeds(string fileName, params string[] args)
    {
        try
        {
            if (!File.Exists(fileName))
                return false;

            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
                info.ArgumentList.Add(arg);

            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return false;
            process.WaitForExit(10_000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
