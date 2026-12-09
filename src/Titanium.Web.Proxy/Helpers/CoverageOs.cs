using System;

namespace Titanium.Web.Proxy.Helpers;

/// <summary>
///     OS and home checks the Windows coverage host can opt into.
///     Production leaves the flags unset, so the properties match the real machine.
/// </summary>
internal static class CoverageOs
{
    internal static bool TreatAsLinuxForTests { get; set; }

    internal static bool TreatAsMacForTests { get; set; }

    /// <summary>When set, file-based helpers read and write this directory instead of the user profile.</summary>
    internal static string? HomeForTests { get; set; }

    /// <summary>
    ///     Environment-variable override for the home directory. The shared test guard sets this to a
    ///     scratch directory for the whole assembly, so a test that forgets to set
    ///     <see cref="HomeForTests" /> still cannot rewrite the developer's real browser or
    ///     certificate configuration. Production never sets it.
    /// </summary>
    internal const string HomeOverrideEnvironmentVariable = "TITANIUM_TEST_HOME";

    internal static bool IsLinux => TreatAsLinuxForTests || OperatingSystem.IsLinux();

    internal static bool IsMac => TreatAsMacForTests || OperatingSystem.IsMacOS();

    internal static string Home
    {
        get
        {
            // A per-test sandbox wins over the assembly-wide one; both are scratch directories.
            if (!string.IsNullOrWhiteSpace(HomeForTests))
                return HomeForTests;

            var fromEnvironment = Environment.GetEnvironmentVariable(HomeOverrideEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
                return fromEnvironment;

            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
    }
}
