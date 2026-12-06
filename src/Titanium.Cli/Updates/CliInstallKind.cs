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
