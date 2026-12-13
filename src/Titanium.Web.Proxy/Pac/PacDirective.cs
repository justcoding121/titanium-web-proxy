using System;
using System.Collections.Generic;
using System.Globalization;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.Pac;

/// <summary>The access method named by one proxy auto-configuration directive.</summary>
public enum PacDirectiveKind
{
    /// <summary>Connect without a proxy.</summary>
    Direct = 0,

    /// <summary>An HTTP proxy (<c>PROXY</c>).</summary>
    Proxy = 1,

    /// <summary>An HTTP proxy reached over TLS (<c>HTTPS</c>).</summary>
    Https = 2,

    /// <summary>A SOCKS4 proxy (<c>SOCKS4</c> or bare <c>SOCKS</c>).</summary>
    Socks4 = 3,

    /// <summary>A SOCKS5 proxy (<c>SOCKS5</c> or bare <c>SOCKS</c>).</summary>
    Socks5 = 4,
}

/// <summary>
///     One parsed entry from a <c>FindProxyForURL</c> result string, for example <c>PROXY 10.0.0.1:8080</c>
///     or <c>DIRECT</c>.
/// </summary>
public sealed class PacDirective
{
    private PacDirective(PacDirectiveKind kind, string hostName, int port)
    {
        Kind = kind;
        HostName = hostName;
        Port = port;
    }

    /// <summary>The access method.</summary>
    public PacDirectiveKind Kind { get; }

    /// <summary>Upstream host name or address literal; empty for <see cref="PacDirectiveKind.Direct" />.</summary>
    public string HostName { get; }

    /// <summary>Upstream port; zero for <see cref="PacDirectiveKind.Direct" />.</summary>
    public int Port { get; }

    /// <summary>The <c>DIRECT</c> directive.</summary>
    public static PacDirective Direct { get; } = new(PacDirectiveKind.Direct, string.Empty, 0);

    /// <summary>
    ///     Parses a directive list in order, dropping malformed entries. A list that parses to nothing is
    ///     reported as a single <c>DIRECT</c>, which is what every client does with an unusable answer.
    /// </summary>
    /// <param name="directives">The raw <c>FindProxyForURL</c> result, for example <c>PROXY a:1; SOCKS b:2</c>.</param>
    /// <returns>The parsed directives, at least one entry, always ending with an attempt to connect directly.</returns>
    public static IReadOnlyList<PacDirective> ParseList(string? directives)
    {
        if (string.IsNullOrWhiteSpace(directives)) return [Direct];

        var parsed = new List<PacDirective>();
        foreach (var raw in directives.Split(';'))
        {
            if (TryParse(raw, out var directive)) parsed.Add(directive);
        }

        if (parsed.Count == 0) return [Direct];

        // A PAC answer that never names DIRECT still has to fall back to one, otherwise a single dead
        // proxy would make every request fail where the browser itself would have gone direct.
        if (parsed[^1].Kind != PacDirectiveKind.Direct) parsed.Add(Direct);

        return parsed;
    }

    /// <summary>
    ///     Parses one directive such as <c>PROXY host:8080</c>, <c>SOCKS5 host:1080</c>, or <c>DIRECT</c>.
    /// </summary>
    /// <param name="text">The directive text.</param>
    /// <param name="directive">The parsed directive.</param>
    /// <returns><see langword="true" /> when the text is a usable directive.</returns>
    public static bool TryParse(string? text, out PacDirective directive)
    {
        directive = Direct;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.Trim();

        // The host part can never contain a space, so splitting on the first space keeps a trailing
        // comment-free "PROXY" keyword separate from its authority.
        var split = trimmed.IndexOf(' ');
        string keyword;
        string authority;
        if (split < 0)
        {
            keyword = trimmed;
            authority = string.Empty;
        }
        else
        {
            keyword = trimmed[..split];
            authority = trimmed[(split + 1)..].Trim();
        }

        var kind = ParseKind(keyword);
        if (kind is null) return false;

        if (kind.Value == PacDirectiveKind.Direct)
        {
            // DIRECT never carries an authority; anything after it is a malformed entry.
            if (authority.Length != 0) return false;
            directive = Direct;
            return true;
        }

        if (!AuthorityParser.TryParse(authority, DefaultPort(kind.Value), out var host, out var port) || port < 1)
            return false;

        directive = new PacDirective(kind.Value, host, port);
        return true;
    }

    /// <summary>The default port for an access method, used when a directive omits one.</summary>
    /// <param name="kind">The access method.</param>
    /// <returns>The conventional port for that method.</returns>
    public static int DefaultPort(PacDirectiveKind kind) => kind switch
    {
        PacDirectiveKind.Https => 443,
        PacDirectiveKind.Socks4 or PacDirectiveKind.Socks5 => 1080,
        _ => 8080,
    };

    /// <summary>Converts this directive into the upstream-proxy model used by the connection factory.</summary>
    /// <returns>A candidate; <see cref="SystemProxyCandidate.Direct" /> for <c>DIRECT</c>.</returns>
    public SystemProxyCandidate ToCandidate()
    {
        if (Kind == PacDirectiveKind.Direct) return SystemProxyCandidate.Direct;

        var proxyType = Kind switch
        {
            PacDirectiveKind.Https => ExternalProxyType.Https,
            PacDirectiveKind.Socks4 => ExternalProxyType.Socks4,
            PacDirectiveKind.Socks5 => ExternalProxyType.Socks5,
            _ => ExternalProxyType.Http,
        };

        return SystemProxyCandidate.Create(HostName, Port, proxyType);
    }

    /// <inheritdoc />
    public override string ToString() => Kind == PacDirectiveKind.Direct
        ? "DIRECT"
        : string.Concat(Kind.ToString().ToUpperInvariant(), " ", HostName, ":",
            Port.ToString(CultureInfo.InvariantCulture));

    private static PacDirectiveKind? ParseKind(string keyword) => keyword.ToUpperInvariant() switch
    {
        "DIRECT" => PacDirectiveKind.Direct,
        "PROXY" => PacDirectiveKind.Proxy,
        "HTTPS" => PacDirectiveKind.Https,
        "SOCKS" => PacDirectiveKind.Socks4,
        "SOCKS4" => PacDirectiveKind.Socks4,
        "SOCKS5" => PacDirectiveKind.Socks5,
        _ => null,
    };
}

/// <summary>
///     Ordered failover over a proxy auto-configuration directive list: the first candidate is tried,
///     and each connect failure advances to the next one, ending with <c>DIRECT</c>.
/// </summary>
public sealed class PacFailoverPlan
{
    private readonly IReadOnlyList<SystemProxyCandidate> candidates;

    /// <summary>Creates a plan from an ordered candidate list.</summary>
    /// <param name="candidates">The candidates to try in order; empty means <c>DIRECT</c>.</param>
    public PacFailoverPlan(IReadOnlyList<SystemProxyCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        this.candidates = candidates.Count == 0 ? [SystemProxyCandidate.Direct] : candidates;
    }

    /// <summary>Builds a plan from a raw <c>FindProxyForURL</c> result string.</summary>
    /// <param name="directives">The raw directive list.</param>
    /// <returns>The plan.</returns>
    public static PacFailoverPlan FromDirectives(string? directives)
    {
        var parsed = PacDirective.ParseList(directives);
        var mapped = new SystemProxyCandidate[parsed.Count];
        for (var i = 0; i < parsed.Count; i++) mapped[i] = parsed[i].ToCandidate();
        return new PacFailoverPlan(mapped);
    }

    /// <summary>The ordered candidates; never empty.</summary>
    public IReadOnlyList<SystemProxyCandidate> Candidates => candidates;

    /// <summary>True when the first candidate is <c>DIRECT</c>.</summary>
    public bool StartsDirect => candidates[0].IsDirect;

    /// <summary>Number of candidates.</summary>
    public int Count => candidates.Count;

    /// <summary>
    ///     The candidate an attempt should use, clamped to the last entry so an out-of-range index can
    ///     never skip the final <c>DIRECT</c> fallback.
    /// </summary>
    /// <param name="attempt">Zero-based attempt number.</param>
    /// <returns>The candidate for that attempt.</returns>
    public SystemProxyCandidate CandidateAt(int attempt)
    {
        if (attempt <= 0) return candidates[0];
        return attempt < candidates.Count ? candidates[attempt] : candidates[^1];
    }

    /// <summary>True when there is another candidate after <paramref name="attempt" />.</summary>
    /// <param name="attempt">Zero-based attempt number.</param>
    /// <returns><see langword="true" /> when another candidate remains.</returns>
    public bool HasNext(int attempt) => attempt + 1 < candidates.Count;
}
