using System;

namespace Titanium.Web.Proxy.Pac;

/// <summary>
///     Budget for one proxy auto-configuration evaluation. A script is third-party text that runs on
///     the connection path, so every evaluation is bounded in work, in call depth, and in source size.
/// </summary>
public sealed class PacScriptLimits
{
    /// <summary>Default limits: enough for real enterprise scripts, far below anything that can stall a request.</summary>
    public static PacScriptLimits Default { get; } = new();

    /// <summary>Maximum interpreted operations (statements and expressions) per evaluation. Default: 200000.</summary>
    public int MaxSteps { get; init; } = 200_000;

    /// <summary>Maximum function-call depth. Default: 64.</summary>
    public int MaxDepth { get; init; } = 64;

    /// <summary>Maximum script source length in characters. Default: 512 KiB.</summary>
    public int MaxScriptLength { get; init; } = 512 * 1024;

    /// <summary>Validates the limits, rejecting non-positive values that would disable the guard.</summary>
    /// <exception cref="ArgumentOutOfRangeException">When a limit is not positive.</exception>
    public PacScriptLimits Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSteps, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxScriptLength, 1);
        return this;
    }
}
