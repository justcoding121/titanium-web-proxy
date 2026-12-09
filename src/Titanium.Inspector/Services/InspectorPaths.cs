namespace Titanium.Inspector.Services;

/// <summary>
/// Resolves the per-user directories Inspector writes to.
/// </summary>
/// <remarks>
/// <c>Environment.GetFolderPath(SpecialFolder.ApplicationData)</c> returns an
/// <b>empty string</b> on Linux when <c>~/.config</c> does not exist yet. <c>Path.Combine("",
/// "TitaniumInspector")</c> is then a relative path, so a fresh account wrote its settings and
/// root key into whatever directory the process happened to start in. Resolve the directory
/// explicitly instead of trusting the platform probe.
/// </remarks>
internal static class InspectorPaths
{
    /// <summary>Test hook: overrides the user's home directory.</summary>
    internal static string? HomeForTests { get; set; }

    /// <summary>Test hook: overrides <c>XDG_CONFIG_HOME</c>.</summary>
    internal static string? XdgConfigHomeForTests { get; set; }

    private static string Home =>
        string.IsNullOrWhiteSpace(HomeForTests)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : HomeForTests;

    private static string? XdgConfigHome =>
        XdgConfigHomeForTests ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

    /// <summary>
    /// Per-user configuration directory for Inspector. Windows and macOS keep the platform
    /// location; Linux follows the XDG base directory spec.
    /// </summary>
    public static string ConfigDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData))
            {
                // Same empty-string trap on the other platforms; fall back to the home marker.
                appData = Path.Combine(Home, ".config");
            }

            return Path.Combine(appData, "TitaniumInspector");
        }

        var xdg = XdgConfigHome;
        var configHome = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Home, ".config");

        return Path.Combine(configHome, "TitaniumInspector");
    }

    /// <summary>
    /// Config directory, created if needed. Callers that only read should use
    /// <see cref="ConfigDirectory"/> so a missing directory is not created as a side effect.
    /// </summary>
    public static string EnsureConfigDirectory()
    {
        var dir = ConfigDirectory();
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Root certificate key file path (may not exist).</summary>
    public static string RootCertificatePath() =>
        Path.Combine(ConfigDirectory(), "rootCert.pfx");

    /// <summary>Settings file path (may not exist).</summary>
    public static string SettingsPath() =>
        Path.Combine(ConfigDirectory(), "settings.json");
}
