using System.Runtime.Versioning;
using Titanium.Web.Proxy.Abstractions.Updates;

namespace Titanium.Cli.Config;

/// <summary>
/// Where the Plus bundle lives on Linux. It has to sit outside the CLI install directory:
/// an AppImage mount is read-only, and a deb/rpm install under /opt is owned by the package
/// manager, so writing there either fails or leaves a file dpkg/rpm does not track.
/// </summary>
internal static class PlusPaths
{
    /// <summary>Root-owned location read by a <c>titanium service</c> (systemd runs as root).</summary>
    internal const string SystemDirectory = "/var/lib/titanium/plus";

    /// <summary>Test hook: overrides the user home directory.</summary>
    internal static string? HomeForTests { get; set; }

    /// <summary>Test hook: overrides <c>XDG_DATA_HOME</c>.</summary>
    internal static string? XdgDataHomeForTests { get; set; }

    /// <summary>Test hook: forces the root/non-root decision.</summary>
    internal static bool? IsRootForTests { get; set; }

    /// <summary>
    /// Test hook: forces the Linux path decision. The plugin directory only exists on Linux and
    /// the coverage host is Windows, so without this the whole resolver is untestable there.
    /// </summary>
    internal static bool? IsLinuxForTests { get; set; }

    /// <summary>
    /// True on Linux, including when a test forces the decision. Other code that moves Plus
    /// between locations uses this so the branch is exercised off Linux too.
    /// </summary>
    internal static bool IsLinux => IsLinuxForTests ?? OperatingSystem.IsLinux();

    /// <summary>
    /// The effective-UID root check. Injectable so the decision can be exercised without a
    /// Linux host, and so the platform-only call does not leak into this class.
    /// </summary>
    internal static Func<bool> IsRootProbe { get; set; } = DefaultIsRoot;

    // GetEuid is libc-only, so the call is behind an OperatingSystem guard the analyzer accepts.
    private static bool DefaultIsRoot() =>
        OperatingSystem.IsLinux() && Service.SystemdServiceManager.IsRoot();

    private static string Home =>
        string.IsNullOrWhiteSpace(HomeForTests)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : HomeForTests;

    private static bool IsRoot =>
        IsRootForTests ?? (IsLinux && IsRootProbe());

    /// <summary>
    /// Directory the update writes to and the loader reads first. Root uses the shared
    /// location so a service can see it; a normal user keeps it in their data directory.
    /// </summary>
    internal static string Directory()
    {
        if (!IsLinux)
        {
            // Windows and macOS keep Plus beside the executable.
            return AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        if (IsRoot)
            return SystemDirectory;

        var xdg = XdgDataHomeForTests ?? Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var dataHome = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Home, ".local", "share");

        return Path.Combine(dataHome, "TitaniumCli", "plus");
    }

    /// <summary>
    /// Legacy location: the CLI install directory. Read as a fallback so an existing Plus
    /// install keeps working until the next <c>titanium update --plus</c>.
    /// </summary>
    internal static string LegacyDirectory() =>
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Both locations, plugin directory first.</summary>
    internal static IEnumerable<string> SearchDirectories()
    {
        var primary = Directory();
        yield return primary;
        var legacy = LegacyDirectory();
        if (!string.Equals(
                Path.GetFullPath(primary),
                Path.GetFullPath(legacy),
                StringComparison.Ordinal))
        {
            yield return legacy;
        }
    }

    /// <summary>
    /// True when the Plus assembly at <paramref name="dllPath"/> matches the running CLI.
    /// A mismatch is refused rather than loaded, because Plus shares host types.
    /// </summary>
    internal static bool VersionMatches(string dllPath, out string? plusVersion, out string? cliVersion)
    {
        plusVersion = null;
        cliVersion = null;
        try
        {
            plusVersion = System.Reflection.AssemblyName.GetAssemblyName(dllPath).Version?.ToString();
        }
        catch
        {
            // Unreadable metadata: let the loader surface the real error.
            return true;
        }

        var cli = typeof(PlusPaths).Assembly.GetName().Version;
        cliVersion = cli?.ToString();
        if (cli is null || plusVersion is null)
            return true;

        // Compare the product version only; build and revision may legitimately differ.
        return ReleaseVersion.ToComparable(cli) == ReleaseVersion.ToComparable(new Version(plusVersion));
    }
}
