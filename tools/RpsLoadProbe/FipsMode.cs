using Titanium.Tls;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// FIPS sanity mode for the probe: <c>off</c> (shipping default), <c>fips</c> (managed stacks with
/// the approved algorithm policy), and <c>strict-fips</c> (platform stacks).
/// </summary>
internal enum FipsMode
{
    Off = 0,
    Fips = 1,
    StrictFips = 2
}

internal static class FipsModeOption
{
    /// <summary>
    /// Reaches the proxy, CLI, and load-generator children through the environment, the same way
    /// <see cref="TitaniumCliHost.ManagedStackEnvironmentVariable"/> does.
    /// </summary>
    public const string EnvironmentVariable = "TWP_RPS_FIPS_MODE";

    public static bool TryParse(string? text, out FipsMode mode)
    {
        mode = FipsMode.Off;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        switch (text.Trim().ToLowerInvariant())
        {
            case "off":
                mode = FipsMode.Off;
                return true;
            case "fips":
                mode = FipsMode.Fips;
                return true;
            case "strict-fips":
                mode = FipsMode.StrictFips;
                return true;
            default:
                return false;
        }
    }

    public static string ToArgument(FipsMode mode) => mode switch
    {
        FipsMode.Fips => "fips",
        FipsMode.StrictFips => "strict-fips",
        _ => "off"
    };

    public static FipsMode FromEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
            return FipsMode.Off;
        if (!TryParse(raw, out var mode))
            throw new InvalidOperationException(
                $"{EnvironmentVariable} must be off, fips or strict-fips (got '{raw}').");
        return mode;
    }

    /// <summary>
    /// Maps the probe mode to the shipping algorithm policy. <c>off</c> keeps the ordinary set;
    /// both FIPS modes restrict managed handshakes to FIPS-approved algorithms.
    /// </summary>
    public static TlsAlgorithmPolicy AlgorithmPolicyFor(FipsMode mode) =>
        mode == FipsMode.Off ? TlsAlgorithmPolicy.Default : TlsAlgorithmPolicy.FipsApprovedOnly;

    /// <summary>True for the FIPS modes (everything except <c>off</c>).</summary>
    public static bool IsFips(FipsMode mode) => mode != FipsMode.Off;

    /// <summary><c>fips</c> keeps the managed stacks with the FIPS override; <c>off</c> leaves the choice untouched.</summary>
    public static bool ForcesManagedStack(FipsMode mode) => mode == FipsMode.Fips;

    /// <summary><c>strict-fips</c> selects the platform stacks; <c>off</c> leaves the choice untouched.</summary>
    public static bool ForcesPlatformStack(FipsMode mode) => mode == FipsMode.StrictFips;
}
