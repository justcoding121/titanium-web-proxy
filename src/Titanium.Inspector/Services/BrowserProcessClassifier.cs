namespace Titanium.Inspector.Services;

/// <summary>
/// Classifies a client process name as a known browser or another application.
/// Comparison is case-insensitive after the directory and a trailing <c>.exe</c> are removed.
/// </summary>
internal static class BrowserProcessClassifier
{
    private static readonly HashSet<string> BrowserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "opera",
        "vivaldi",
        "safari",
        "chromium",
        "arc",
        "waterfox",
        "librewolf",
        "zen",
        "iexplore",
    };

    internal static bool IsBrowserProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized is not null && BrowserNames.Contains(normalized);
    }

    /// <summary>
    /// Returns the display name and browser flag, or null when <paramref name="processName"/> is blank.
    /// </summary>
    internal static LearnedBypassProcessInfo? Describe(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        if (normalized is null)
            return null;

        return new LearnedBypassProcessInfo(normalized, BrowserNames.Contains(normalized));
    }

    internal static string? NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return null;

        var name = Path.GetFileName(processName.Trim()).Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4].Trim();

        return name.Length == 0 ? null : name;
    }
}
