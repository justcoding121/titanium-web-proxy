namespace Titanium.Inspector.Services;

/// <summary>
/// Client process that was using a host when decrypt-failure bypass was learned.
/// </summary>
public sealed class LearnedBypassProcessInfo
{
    public LearnedBypassProcessInfo(string processName, bool isBrowser)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        ProcessName = processName;
        IsBrowser = isBrowser;
    }

    /// <summary>Process name with the directory and a trailing <c>.exe</c> removed.</summary>
    public string ProcessName { get; }

    /// <summary>True when <see cref="ProcessName"/> is a known browser.</summary>
    public bool IsBrowser { get; }
}
