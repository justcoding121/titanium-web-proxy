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

    /// <summary>
    /// Edition rows that make sense on Windows and macOS, not only on the Linux runner that owns
    /// the Plus / Intercept / scripting matrix. Each of these is a shipped CLI (or library) arm
    /// with a plain-HTTP origin, so the row needs no Linux-only native and no peer binary.
    /// </summary>
    public static readonly IReadOnlySet<string> CrossOsEditionKeys =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "edition-cli-h1",
            "edition-cli-tls",
            "edition-route"
        };

    /// <summary>True when <paramref name="armName"/> belongs to the edition row <paramref name="groupKey"/>.</summary>
    public static bool EditionGroupContainsArm(string groupKey, string armName) =>
        TryEditionArms(groupKey, out var armNames)
        && armNames.Contains(armName, StringComparer.Ordinal);

    /// <summary>Headline (Tier 1) group token for <c>--tier</c>.</summary>
    public const string TierCore = "core";

    /// <summary>Long-tail group token for <c>--tier</c>: the exact complement of <see cref="TierCore"/>.</summary>
    public const string TierExotic = "exotic";

    /// <summary>Every group token for <c>--tier</c> (the default).</summary>
    public const string TierAll = "all";

    /// <summary>Validate a tier token (case-insensitive). Empty means <see cref="TierAll"/>.</summary>
    public static bool TryNormalizeTier(string? text, out string tier)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0 || value.Equals(TierAll, StringComparison.OrdinalIgnoreCase))
        {
            tier = TierAll;
            return true;
        }

        if (value.Equals(TierCore, StringComparison.OrdinalIgnoreCase))
        {
            tier = TierCore;
            return true;
        }

        if (value.Equals(TierExotic, StringComparison.OrdinalIgnoreCase))
        {
            tier = TierExotic;
            return true;
        }

        tier = TierAll;
        return false;
    }

    public static string NormalizeTier(string? text) =>
        TryNormalizeTier(text, out var tier) ? tier : TierAll;

    public static bool IsAllTier(string? tier) =>
        string.IsNullOrWhiteSpace(tier) || NormalizeTier(tier).Equals(TierAll, StringComparison.Ordinal);

    /// <summary>
    /// Does comparison group <paramref name="key"/> of <paramref name="mode"/> run in
    /// <paramref name="tier"/>? <c>all</c> always matches; <c>exotic</c> is the exact complement of
    /// <c>core</c>, so every mode partitions into the two with no overlap.
    /// <paramref name="mode"/> is the CLI mode name (for example <c>compare-product</c>).
    /// </summary>
    public static bool MatchesTier(string mode, string key, string tier)
    {
        var normalized = NormalizeTier(tier);
        if (normalized.Equals(TierAll, StringComparison.Ordinal))
            return true;

        var core = IsCoreGroup(mode, key);
        return normalized.Equals(TierCore, StringComparison.Ordinal) ? core : !core;
    }

    /// <summary>
    /// Arm-level tier test for <c>--ramp --tier</c>. Edition rows deliberately share their
    /// baseline arm (every row lists the arm it divides by), so an edition arm is kept when any
    /// row that contains it is in the requested tier: an exotic row still needs the baseline it
    /// ratios against, and dropping it would leave a one-arm row. An edition arm in no row at all
    /// also matches every tier so it is never silently dropped. Every other mode has exactly one
    /// row per arm, where core and exotic are disjoint.
    /// <para><paramref name="modeName"/> is the CLI mode name, not the arm's own
    /// <see cref="ProbeMode"/>: every edition arm carries a different ProbeMode while the mode
    /// being ramped is still <c>compare-editions</c>.</para>
    /// </summary>
    public static bool ArmMatchesTier(ProbeMode mode, string modeName, string armName, string tier)
    {
        var normalized = NormalizeTier(tier);
        if (normalized.Equals(TierAll, StringComparison.Ordinal))
            return true;

        var wantCore = normalized.Equals(TierCore, StringComparison.Ordinal);
        if (modeName.Equals("compare-editions", StringComparison.OrdinalIgnoreCase))
        {
            var inAnyRow = false;
            foreach (var group in EditionGroups)
            {
                if (!group.ArmNames.Contains(armName, StringComparer.Ordinal))
                    continue;
                inAnyRow = true;
                if (CoreEditionKeys.Contains(group.Key) == wantCore)
                    return true;
            }

            return !inAnyRow;
        }

        return MatchesTier(modeName, Key(mode, armName), normalized);
    }

    /// <summary>
    /// Wire prefix shared by the four "core" client×origin rows of the heavier suites, i.e. the
    /// H1·TLS→H1, H2·TLS→H1, H2·TLS→H2·TLS, and H3→H1 rows that the headline tables read.
    /// </summary>
    private static readonly string[] CoreHeavyWires = ["h1tls-h1c", "h2tls-h1c", "h2tls-h2tls", "h3-h1c"];

    private static readonly HashSet<string> CoreProductKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "h1c-h1c",
            "h1tls-h1c",
            "h1tls-h1tls",
            "h1tls-h2tls",
            "h2tls-h1c",
            "h2tls-h1tls",
            "h2tls-h2c",
            "h2tls-h2tls",
            "h2c-h1c",
            "h3-h1c",
            "h3-h1tls",
            "h3-h2tls",
            "h3-h3",
            "https-connect",
            "http-mitm"
        };

    private static readonly HashSet<string> CoreBodiesKeys =
        new(CoreHeavyWires.Select(w => w + "-body256k"), StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CorePostKeys =
        new(CoreHeavyWires.Select(w => w + "-post64k"), StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CoreArchKeys = BuildCoreArchKeys();

    private static readonly HashSet<string> CoreLossyKeys =
        new(new[] { "h1tls-h1c", "h2tls-h1c", "h2tls-h2tls" }.Select(w => w + "-lossy"),
            StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CoreTlsCostKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "h1tls-h1c-nc-tiny",
            "h1tls-h1c-ka-tiny"
        };

    private static readonly HashSet<string> CoreEditionKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "edition-cli-h1",
            "edition-cli-tls",
            "edition-route",
            "edition-intercept",
            "edition-static",
            "edition-logging",
            "edition-leasttime",
            "edition-extauth",
            "edition-plus-base",
            "edition-plus-cache",
            "edition-plus-waf",
            "edition-plus-cidr",
            "edition-plus-jwt",
            "edition-plus-ratelimit",
            "edition-plus-resilience",
            "edition-plus-metrics",
            "edition-script-lua-header",
            "edition-script-wasm-noop",
            "edition-plugin-dotnet-noop"
        };

    private static HashSet<string> BuildCoreArchKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wire in CoreHeavyWires)
        {
            keys.Add(wire + "-slow256k");
            keys.Add(wire + "-early64k");
        }

        keys.Add("h2tls-h2tls-duplex-h2");
        keys.Add("h1tls-h1c-duplex-ws");
        return keys;
    }

    /// <summary>
    /// True when <paramref name="key"/> is a headline (Tier 1) group of <paramref name="mode"/>.
    /// A mode with no core set (compare-product-smoke, compare-spot, compare-ceiling, ...) is
    /// wholly core, so it is reachable under every tier and never silently dropped.
    /// </summary>
    public static bool IsCoreGroup(string mode, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;
        var name = mode.Trim();
        var groupKey = key.Trim();

        if (name.Equals("compare-product", StringComparison.OrdinalIgnoreCase))
            return CoreProductKeys.Contains(groupKey);
        if (name.Equals("compare-bodies", StringComparison.OrdinalIgnoreCase))
            return CoreBodiesKeys.Contains(groupKey);
        if (name.Equals("compare-post", StringComparison.OrdinalIgnoreCase))
            return CorePostKeys.Contains(groupKey);
        if (name.Equals("compare-arch", StringComparison.OrdinalIgnoreCase))
            return CoreArchKeys.Contains(groupKey);
        if (name.Equals("compare-lossy", StringComparison.OrdinalIgnoreCase))
            return CoreLossyKeys.Contains(groupKey);
        if (name.Equals("compare-tls-cost", StringComparison.OrdinalIgnoreCase))
            return CoreTlsCostKeys.Contains(groupKey);
        if (name.Equals("compare-editions", StringComparison.OrdinalIgnoreCase))
            return CoreEditionKeys.Contains(groupKey);

        // A mode with no exotic tail (and any mode not listed above) is wholly core.
        return true;
    }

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

    /// <summary>
    /// Arm names for edition shard <paramref name="shardIndex"/> of <paramref name="shardCount"/>,
    /// where <paramref name="orderedRowKeys"/> is the row list in <c>--print-groups</c> order for
    /// the same tier. Edition rows are sharded as whole rows (row k → shard (k % n) + 1) and the
    /// result is the union of those rows' arms, so a feature arm can never land on a shard without
    /// the baseline it is divided by. Sharding edition arms individually would do exactly that,
    /// because every edition arm is its own <see cref="Key"/> group.
    /// </summary>
    public static List<string> EditionArmsForShard(IReadOnlyList<string> orderedRowKeys,
        int shardIndex, int shardCount)
    {
        if (shardCount < 1)
            throw new ArgumentOutOfRangeException(nameof(shardCount), "Shard count must be >= 1.");
        if (shardIndex < 1 || shardIndex > shardCount)
            throw new ArgumentOutOfRangeException(nameof(shardIndex), $"Shard index must be 1..{shardCount}.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < orderedRowKeys.Count; i++)
        {
            if ((i % shardCount) + 1 != shardIndex)
                continue;
            if (TryEditionArms(orderedRowKeys[i], out var armNames))
            {
                foreach (var name in armNames)
                    names.Add(name);
            }
        }

        return names.ToList();
    }

    /// <summary>True when <paramref name="armName"/> appears in at least one edition row.</summary>
    public static bool ArmIsEditionGroupMember(string armName) =>
        EditionGroups.Any(g => g.ArmNames.Contains(armName, StringComparer.Ordinal));

    /// <summary>
    /// Edition row keys in <see cref="EditionGroups"/> order that still own an arm in
    /// <paramref name="arms"/>. Used to shard rows instead of arms without knowing the tier.
    /// </summary>
    public static List<string> EditionRowKeysForArms(IReadOnlyList<string> arms)
    {
        var present = new HashSet<string>(arms, StringComparer.Ordinal);
        var keys = new List<string>();
        foreach (var group in EditionGroups)
        {
            if (group.ArmNames.Any(present.Contains))
                keys.Add(group.Key);
        }

        return keys;
    }
}
