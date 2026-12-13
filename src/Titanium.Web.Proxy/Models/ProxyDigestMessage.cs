using System;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     RFC 7616 HTTP Digest parameters as carried by a <c>Proxy-Authenticate: Digest …</c> challenge.
///     Exposed so a custom authenticator can inspect exactly what the proxy advertised.
/// </summary>
public sealed class ProxyDigestChallenge
{
    /// <summary>Protection realm the peer named (empty when it sent none).</summary>
    public string Realm { get; init; } = string.Empty;

    /// <summary>The server nonce the client must echo in its response.</summary>
    public string Nonce { get; init; } = string.Empty;

    /// <summary>Opaque value the peer asked to be echoed unchanged.</summary>
    public string? Opaque { get; init; }

    /// <summary>The <c>qop</c> options offered by the peer, or <see langword="null" /> when absent.</summary>
    public string? Qop { get; init; }

    /// <summary>Hash algorithm the peer named; <c>MD5</c> when it named none.</summary>
    public string Algorithm { get; init; } = "MD5";

    /// <summary>True when the peer rejected a previous nonce only because it expired.</summary>
    public bool Stale { get; init; }

    /// <summary>Charset the peer declared, if any.</summary>
    public string? Charset { get; init; }

    /// <summary>The challenge parameters without the leading scheme token.</summary>
    public string RawParameters { get; init; } = string.Empty;
}

/// <summary>
///     RFC 7616 HTTP Digest parameters as carried by a <c>Proxy-Authorization: Digest …</c> header.
///     Passed to <see cref="ProxyServer.ProxyDigestAuthenticateFunc" /> so a host can look credentials up
///     by the exact realm, nonce, and URI the client used.
/// </summary>
public sealed class ProxyDigestAuthorization
{
    /// <summary>Username the client claims. Null when the header omitted it.</summary>
    public string? UserName { get; init; }

    /// <summary>Realm the client hashed into its response.</summary>
    public string? Realm { get; init; }

    /// <summary>Server nonce the client answered.</summary>
    public string? Nonce { get; init; }

    /// <summary>Request URI the client hashed into its response.</summary>
    public string? Uri { get; init; }

    /// <summary>The client's response hash.</summary>
    public string? Response { get; init; }

    /// <summary>Hash algorithm the client used; null when the header omitted it (MD5).</summary>
    public string? Algorithm { get; init; }

    /// <summary>Quality of protection the client selected; null for the legacy no-qop form.</summary>
    public string? Qop { get; init; }

    /// <summary>Nonce count, as the client sent it (hex).</summary>
    public string? NonceCount { get; init; }

    /// <summary>Client nonce, as the client sent it.</summary>
    public string? ClientNonce { get; init; }

    /// <summary>Opaque value the client echoed.</summary>
    public string? Opaque { get; init; }

    /// <summary>Whether the client sent the username hashed rather than in the clear.</summary>
    public string? UserHash { get; init; }

    /// <summary>
    ///     The nonce count parsed from <see cref="NonceCount" /> (hexadecimal), or <see langword="null" />
    ///     when absent or malformed.
    /// </summary>
    public long? ParsedNonceCount => ParsedCount;

    internal long? ParsedCount { get; init; }
}
