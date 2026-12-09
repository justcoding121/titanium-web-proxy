namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Comparison-group (wiki-row) keys for arm sharding. One Client×Origin (+ workload suffix)
/// must stay on a single GHA job so TWP÷YARP and Lite÷Reverse ratios stay same-VM.
/// </summary>
internal static class ComparisonGroup
{
    private static readonly string[] WorkloadSuffixes =
    [
        "-body64k", "-body256k", "-post64k", "-lossy",
        "-slow256k", "-early64k", "-duplex-h2",
        // Longer WS suffixes first so ExtractWorkloadSuffix does not stop at "-duplex-ws".
        "-duplex-ws-h1tls", "-duplex-ws-h2", "-duplex-ws",
        "-ka-tiny", "-nc-tiny", "-ka-256k"
    ];

    /// <summary>
    /// Map ProbeMode → canonical Client×Origin wire id. Peers that share a wiki cell share a key.
    /// MITM Lite/Full reuse the same ProbeMode as TWP reverse, so they group automatically.
    /// </summary>
    private static readonly Dictionary<ProbeMode, string> WireByMode = BuildWireMap();

    public static string Key(ProbeMode mode, string armName)
    {
        var suffix = ExtractWorkloadSuffix(armName);

        // Unary gRPC wiki rows — distinguish H2 TLS↔H2 TLS vs H2 TLS→h2c.
        if (armName.Contains("-grpc-h2c", StringComparison.OrdinalIgnoreCase))
            return "grpc-unary-h2c";
        if (armName.Contains("-grpc-", StringComparison.OrdinalIgnoreCase)
            || armName.StartsWith("grpc-", StringComparison.OrdinalIgnoreCase))
            return suffix == null ? "grpc-unary" : "grpc-unary" + suffix;

        // CONNECT MITM pair: both Lite and Full use HttpsMitm.
        if (mode is ProbeMode.HttpsMitm)
            return suffix == null ? "https-connect" : "https-connect" + suffix;

        if (!WireByMode.TryGetValue(mode, out var wire))
            wire = mode.ToString();

        return suffix == null ? wire : wire + suffix;
    }

    /// <summary>
    /// Wire legs that terminate TCP TLS with <c>SslStream</c>. A leg that is neither cleartext
    /// (<c>h1c</c> / <c>h2c</c>) nor QUIC (<c>h3</c>) is one of these.
    /// </summary>
    private static readonly HashSet<string> TcpTlsLegs = new(StringComparer.OrdinalIgnoreCase)
    {
        "h1tls", "h2tls"
    };

    /// <summary>
    /// True when the comparison group (wiki row) opens TCP TLS on either leg, i.e. the row
    /// cannot run where <c>SslStream</c> TLS 1.3 is broken (macOS .NET 11, dotnet/runtime#138774).
    /// Cleartext TCP rows (<c>h1c</c>, <c>h2c</c>, <c>http-mitm</c>, <c>origin-direct</c>) stay false.
    /// Cleartext HTTP/3 rows (<c>h3-h1c</c>, <c>h3-h2c</c>, <c>h3-h3</c>) run on macOS (QUIC uses
    /// libmsquic, not <c>Network.framework</c> <c>SslStream</c>). HTTP/3 with TCP-TLS origins
    /// (<c>h3-h1tls</c>, <c>h3-h2tls</c>) are skipped because the origin leg still opens TCP TLS 1.3.
    /// </summary>
    public static bool KeyUsesTcpTls(string groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey))
            return false;

        var key = groupKey.Trim();

        // Edition rows are named after the feature, not the wire, so classify from their arms.
        // They run on Linux only, but the source of truth still has to answer correctly.
        if (TryEditionArms(key, out var editionArms))
        {
            return editionArms.Any(name =>
                name.Contains("-tls", StringComparison.OrdinalIgnoreCase)
                || name.Contains("tlsterm", StringComparison.OrdinalIgnoreCase));
        }

        var suffix = ExtractWorkloadSuffix(key);
        var wire = suffix == null ? key : key[..^suffix.Length];

        // A CONNECT MITM row and every unary-gRPC row terminate TLS on the client leg.
        if (wire.Equals("https-connect", StringComparison.OrdinalIgnoreCase))
            return true;
        if (wire.StartsWith("grpc-unary", StringComparison.OrdinalIgnoreCase))
            return true;
        // Explicit cleartext proxy row: both legs are plain HTTP/1.
        if (wire.Equals("http-mitm", StringComparison.OrdinalIgnoreCase))
            return false;

        var dash = wire.IndexOf('-');
        if (dash > 0)
        {
            var client = wire[..dash];
            var origin = wire[(dash + 1)..];
            return TcpTlsLegs.Contains(client) || TcpTlsLegs.Contains(origin);
        }

        // Non-wire keys are enum names from the edition / CLI modes and name their TLS terminate.
        return wire.Contains("Tls", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when one arm of the mode opens TCP TLS on either leg.</summary>
    public static bool ArmUsesTcpTls(ProbeMode mode, string armName) => KeyUsesTcpTls(Key(mode, armName));

    public static string? ExtractWorkloadSuffix(string armName)
    {
        foreach (var suffix in WorkloadSuffixes)
        {
            if (armName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return suffix;
        }

        return null;
    }

    /// <summary>
    /// Keep arms whose comparison group maps to shard <paramref name="shardIndex"/> of
    /// <paramref name="shardCount"/> (1-based). Groups are assigned in first-seen order:
    /// group k → shard (k % n) + 1. Preserves original arm order inside the shard.
    /// </summary>
    public static List<T> ApplyShard<T>(IReadOnlyList<T> arms, Func<T, string> keySelector,
        int shardIndex, int shardCount)
    {
        if (shardCount < 1)
            throw new ArgumentOutOfRangeException(nameof(shardCount), "Shard count must be >= 1.");
        if (shardIndex < 1 || shardIndex > shardCount)
            throw new ArgumentOutOfRangeException(nameof(shardIndex),
                $"Shard index must be 1..{shardCount}.");
        if (shardCount == 1)
            return arms.ToList();

        var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<T>(arms.Count / shardCount + 1);
        foreach (var arm in arms)
        {
            var key = keySelector(arm);
            if (!groupIndex.TryGetValue(key, out var gi))
            {
                gi = groupIndex.Count;
                groupIndex[key] = gi;
            }

            if ((gi % shardCount) + 1 == shardIndex)
                kept.Add(arm);
        }

        return kept;
    }

    /// <summary>
    /// Keep only arms that belong to the comparison group <paramref name="groupKey"/> (one wiki row).
    /// Match is case-insensitive. Preserves arm order. Used by the row-level GHA suite where each
    /// job runs exactly one group.
    /// </summary>
    public static List<T> ApplyGroup<T>(IReadOnlyList<T> arms, Func<T, string> keySelector, string groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey))
            throw new ArgumentException("Group key must be non-empty.", nameof(groupKey));
        var key = groupKey.Trim();
        return arms.Where(a => string.Equals(keySelector(a), key, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Distinct group keys (first-seen order) with arm counts.</summary>
    public static List<(string Key, int ArmCount)> ListGroups<T>(IReadOnlyList<T> arms, Func<T, string> keySelector)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var arm in arms)
        {
            var key = keySelector(arm);
            if (counts.TryGetValue(key, out var n))
            {
                counts[key] = n + 1;
            }
            else
            {
                counts[key] = 1;
                order.Add(key);
            }
        }

        return order.Select(k => (k, counts[k])).ToList();
    }

    private static Dictionary<ProbeMode, string> BuildWireMap()
    {
        var map = new Dictionary<ProbeMode, string>();

        void Wire(string id, params ProbeMode[] modes)
        {
            foreach (var m in modes)
                map[m] = id;
        }

        // H1 plain client
        Wire("h1c-h1c", ProbeMode.ReverseHttp1, ProbeMode.YarpReverseHttp1, ProbeMode.NginxReverseHttp1,
            ProbeMode.HaproxyReverseHttp1, ProbeMode.EnvoyReverseHttp1, ProbeMode.BareReverseHttp1);
        Wire("h1c-h1tls", ProbeMode.ReverseHttp1ToHttps, ProbeMode.YarpReverseHttp1ToHttps,
            ProbeMode.NginxReverseHttp1ToHttps, ProbeMode.HaproxyReverseHttp1ToHttps,
            ProbeMode.EnvoyReverseHttp1ToHttps);
        Wire("h1c-h2c", ProbeMode.ReverseHttp1PlainToH2c, ProbeMode.YarpReverseHttp1PlainToH2c,
            ProbeMode.HaproxyReverseHttp1PlainToH2c, ProbeMode.EnvoyReverseHttp1PlainToH2c);
        Wire("h1c-h2tls", ProbeMode.ReverseHttp1PlainToHttp2, ProbeMode.YarpReverseHttp1PlainToHttp2,
            ProbeMode.HaproxyReverseHttp1PlainToHttp2, ProbeMode.EnvoyReverseHttp1PlainToHttp2);
        Wire("h1c-h3", ProbeMode.ReverseHttp1PlainToHttp3, ProbeMode.YarpReverseHttp1PlainToHttp3,
            ProbeMode.HaproxyReverseHttp1PlainToHttp3, ProbeMode.EnvoyReverseHttp1PlainToHttp3);

        // H1 TLS client
        Wire("h1tls-h1c", ProbeMode.ReverseHttp1Tls, ProbeMode.YarpReverseHttp1Tls,
            ProbeMode.NginxReverseHttp1Tls, ProbeMode.HaproxyReverseHttp1Tls,
            ProbeMode.EnvoyReverseHttp1Tls, ProbeMode.BareReverseHttp1Tls);
        Wire("h1tls-h1tls", ProbeMode.ReverseHttp1Mitm, ProbeMode.YarpReverseHttp1TlsToHttps,
            ProbeMode.NginxReverseHttp1TlsToHttps, ProbeMode.HaproxyReverseHttp1TlsToHttps,
            ProbeMode.EnvoyReverseHttp1TlsToHttps);
        Wire("h1tls-h2c", ProbeMode.ReverseHttp1ToH2c, ProbeMode.YarpReverseHttp1ToH2c,
            ProbeMode.HaproxyReverseHttp1ToH2c, ProbeMode.EnvoyReverseHttp1ToH2c);
        Wire("h1tls-h2tls", ProbeMode.ReverseHttp11ToHttp2, ProbeMode.YarpReverseHttp11ToHttp2,
            ProbeMode.HaproxyReverseHttp11ToHttp2, ProbeMode.EnvoyReverseHttp11ToHttp2);
        Wire("h1tls-h3", ProbeMode.ReverseHttp1ToHttp3, ProbeMode.YarpReverseHttp1ToHttp3,
            ProbeMode.HaproxyReverseHttp1ToHttp3, ProbeMode.EnvoyReverseHttp1ToHttp3);

        // H2 plain (h2c) client
        Wire("h2c-h1c", ProbeMode.ReverseH2cToH1, ProbeMode.YarpReverseH2cToH1,
            ProbeMode.NginxReverseH2cToH1, ProbeMode.HaproxyReverseH2cToH1, ProbeMode.EnvoyReverseH2cToH1);
        Wire("h2c-h1tls", ProbeMode.ReverseH2cToHttps, ProbeMode.YarpReverseH2cToHttps,
            ProbeMode.NginxReverseH2cToHttps, ProbeMode.HaproxyReverseH2cToHttps,
            ProbeMode.EnvoyReverseH2cToHttps);
        Wire("h2c-h2c", ProbeMode.ReverseH2cToH2c, ProbeMode.YarpReverseH2cToH2c,
            ProbeMode.HaproxyReverseH2cToH2c, ProbeMode.EnvoyReverseH2cToH2c);
        Wire("h2c-h2tls", ProbeMode.ReverseH2c, ProbeMode.YarpReverseH2c, ProbeMode.HaproxyReverseH2c,
            ProbeMode.EnvoyReverseH2c);
        Wire("h2c-h3", ProbeMode.ReverseH2cToH3, ProbeMode.YarpReverseH2cToH3,
            ProbeMode.HaproxyReverseH2cToH3, ProbeMode.EnvoyReverseH2cToH3);

        // H2 TLS client — terminate-to-H1 vs same-protocol H2 are different wiki rows
        Wire("h2tls-h1c", ProbeMode.ReverseHttp2Cleartext, ProbeMode.YarpReverseHttp2,
            ProbeMode.NginxReverseHttp2, ProbeMode.HaproxyReverseHttp2, ProbeMode.EnvoyReverseHttp2);
        Wire("h2tls-h1tls", ProbeMode.MitmHttp2ToHttp1, ProbeMode.YarpReverseHttp2ToHttpsHttp1,
            ProbeMode.NginxReverseHttp2ToHttpsHttp1, ProbeMode.HaproxyReverseHttp2ToHttpsHttp1,
            ProbeMode.EnvoyReverseHttp2ToHttpsHttp1);
        Wire("h2tls-h2c", ProbeMode.ReverseHttp2ToH2c, ProbeMode.YarpReverseHttp2ToH2c,
            ProbeMode.HaproxyReverseHttp2ToH2c, ProbeMode.EnvoyReverseHttp2ToH2c);
        Wire("h2tls-h2tls", ProbeMode.ReverseHttp2, ProbeMode.YarpReverseHttp2ToHttps,
            ProbeMode.HaproxyReverseHttp2ToHttps, ProbeMode.EnvoyReverseHttp2ToHttps);
        Wire("h2tls-h3", ProbeMode.ReverseHttp2ToHttp3, ProbeMode.YarpReverseHttp2ToHttp3,
            ProbeMode.HaproxyReverseHttp2ToHttp3, ProbeMode.EnvoyReverseHttp2ToHttp3);

        // H3 client
        Wire("h3-h1c", ProbeMode.ReverseHttp3Cleartext, ProbeMode.YarpReverseHttp3Cleartext,
            ProbeMode.NginxReverseHttp3Cleartext, ProbeMode.HaproxyReverseHttp3Cleartext,
            ProbeMode.EnvoyReverseHttp3Cleartext);
        Wire("h3-h1tls", ProbeMode.MitmHttp3ToHttp1, ProbeMode.YarpReverseHttp3ToHttpsHttp1,
            ProbeMode.NginxReverseHttp3ToHttpsHttp1, ProbeMode.HaproxyReverseHttp3ToHttpsHttp1,
            ProbeMode.EnvoyReverseHttp3ToHttpsHttp1);
        Wire("h3-h2c", ProbeMode.ReverseHttp3ToH2c, ProbeMode.YarpReverseHttp3ToH2c,
            ProbeMode.HaproxyReverseHttp3ToH2c, ProbeMode.EnvoyReverseHttp3ToH2c);
        Wire("h3-h2tls", ProbeMode.ReverseHttp3ToHttp2, ProbeMode.YarpReverseHttp3ToHttp2,
            ProbeMode.HaproxyReverseHttp3ToHttp2, ProbeMode.EnvoyReverseHttp3ToHttp2);
        Wire("h3-h3", ProbeMode.ReverseHttp3, ProbeMode.YarpReverseHttp3ToHttp3,
            ProbeMode.HaproxyReverseHttp3ToHttp3, ProbeMode.EnvoyReverseHttp3ToHttp3);

        Wire("https-connect", ProbeMode.HttpsMitm);
        Wire("http-mitm", ProbeMode.HttpMitm);

        return map;
    }

    /// <summary>
    /// Editions wiki rows. The baseline arm is listed in every row that divides by it so a shard
    /// never ratios a feature from one VM against a CLI baseline from another.
    /// </summary>
    private static readonly (string Key, string[] ArmNames)[] EditionGroups =
    [
        ("edition-cli-h1", ["twp-cli-reverse-http1", "twp-reverse-http1"]),
        ("edition-cli-tls", ["twp-cli-reverse-http1-tls", "twp-reverse-http1-tls"]),
        ("edition-route", ["twp-cli-reverse-http1-route", "twp-cli-reverse-http1"]),
        ("edition-plus-base", ["twp-cli-plus-base-http1", "twp-cli-reverse-http1"]),
        // Cold, hit, and the CLI baseline share one job so both ratios are same-VM.
        // Re-measure this group after the other Plus shards.
        ("edition-plus-cache", ["twp-cli-plus-cache-http1", "twp-cli-plus-cache-hit-http1", "twp-cli-reverse-http1"]),
        ("edition-intercept", ["twp-cli-intercept-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-waf", ["twp-cli-plus-waf-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-waf-screen", ["twp-cli-plus-waf-screen-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-cidr", ["twp-cli-plus-cidr-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-jwt", ["twp-cli-plus-jwt-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-ratelimit", ["twp-cli-plus-ratelimit-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-fleet-ratelimit", ["twp-cli-plus-fleet-ratelimit-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-manager-agent", ["twp-cli-plus-manager-agent-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-resilience", ["twp-cli-plus-resilience-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-discovery", ["twp-cli-plus-discovery-file-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-metrics", ["twp-cli-plus-metrics-scrape-http1", "twp-cli-reverse-http1"]),
        ("edition-static", ["twp-cli-static-http1", "twp-cli-reverse-http1"]),
        ("edition-logging", ["twp-cli-logging-http1", "twp-cli-reverse-http1"]),
        ("edition-leasttime", ["twp-cli-lb-leasttime-http1", "twp-cli-reverse-http1-route"]),
        ("edition-dialect", ["twp-cli-dialect-twp-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-cors", ["twp-cli-plus-cors-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-circuit", ["twp-cli-plus-circuit-http1", "twp-cli-reverse-http1"]),
        ("edition-plus-retry", ["twp-cli-plus-retry-http1", "twp-cli-reverse-http1"]),
        ("edition-extauth", ["twp-cli-extauth-http1", "twp-cli-reverse-http1"]),
        // Scripting (S9). A script arm is a route with middleware, so the route arm is the baseline. The slow-upstream
        // script arm is compared with its own no-script slow origin, so latency (not CPU) is what could drop the ratio.
        // The scripting natives (lua54 / wasmtime) must sit beside the CLI or the arm fails to start.
        ("edition-script-lua-noop", ["twp-cli-script-lua-noop-http1", "twp-cli-reverse-http1-route"]),
        ("edition-script-lua-header", ["twp-cli-script-lua-header-http1", "twp-cli-reverse-http1-route"]),
        ("edition-script-wasm-noop", ["twp-cli-script-wasm-noop-http1", "twp-cli-reverse-http1-route"]),
        ("edition-script-slow-upstream", ["twp-cli-script-lua-slow-upstream-http1", "twp-cli-slow-upstream-http1"]),
        ("edition-script-1in50", ["twp-cli-script-1in50-http1", "twp-cli-reverse-http1-route"]),
        ("edition-plugin-dotnet-noop", ["twp-cli-plugin-dotnet-noop-http1", "twp-cli-reverse-http1-route"]),
        // Leftover placeholders (F01): each feature later edits only its arm's config.
        ("edition-geo", ["twp-cli-geo-http1", "twp-cli-reverse-http1-route"]),
        ("edition-compress-h2-h2", ["twp-cli-compress-h2-h2", "twp-cli-reverse-http1-route"]),
        ("edition-compress-h3", ["twp-cli-compress-h3", "twp-cli-reverse-http1-route"]),
        ("edition-health-grpc", ["twp-cli-health-grpc-http1", "twp-cli-reverse-http1-route"]),
        ("edition-zoneaware", ["twp-cli-zoneaware-http1", "twp-cli-reverse-http1-route"]),
        ("edition-tcp-tlsterm", ["twp-cli-tcp-tlsterm", "twp-cli-reverse-http1-route"]),
        ("edition-ws-h3", ["twp-ws-h3", "twp-cli-reverse-http1-route"]),
        ("edition-compress-zstd", ["twp-cli-compress-zstd-http1", "twp-cli-reverse-http1-route"]),
        ("edition-overload", ["twp-cli-overload-http1", "twp-cli-reverse-http1-route"]),
        ("edition-hotrestart", ["twp-cli-hotrestart-http1", "twp-cli-reverse-http1-route"]),
    ];

    public static IReadOnlyList<(string Key, int ArmCount)> ListEditionGroups() =>
        EditionGroups.Select(g => (g.Key, g.ArmNames.Length)).ToList();

    public static bool TryEditionArms(string groupKey, out string[] armNames)
    {
        foreach (var group in EditionGroups)
        {
            if (string.Equals(group.Key, groupKey, StringComparison.OrdinalIgnoreCase))
            {
                armNames = group.ArmNames;
                return true;
            }
        }

        armNames = [];
        return false;
    }
}
