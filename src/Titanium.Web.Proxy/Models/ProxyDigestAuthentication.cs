using System;
using System.Security.Principal;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     Credential material the proxy uses to verify an RFC 7616 HTTP Digest response from a downstream
///     client. Supply either the plaintext <see cref="Password" /> (the helper derives the HA1 hash) or a
///     precomputed <see cref="Ha1" /> when the proxy must never hold the password.
/// </summary>
public sealed class ProxyDigestCredentials
{
    /// <summary>Plaintext password for the account. Ignored when <see cref="Ha1" /> is set.</summary>
    public string? Password { get; set; }

    /// <summary>
    ///     Precomputed HA1 (<c>H(username:realm:password)</c>) in lowercase hex. Takes precedence over
    ///     <see cref="Password" />.
    /// </summary>
    public string? Ha1 { get; set; }

    /// <summary>
    ///     Hash algorithm the HA1 was computed with: <c>MD5</c> (default) or <c>SHA-256</c>. It must match
    ///     the algorithm the proxy advertises, otherwise the response cannot be verified.
    /// </summary>
    public string Algorithm { get; set; } = "MD5";

    /// <summary>True when this instance can verify a response at all.</summary>
    public bool HasSecret => !string.IsNullOrEmpty(Ha1) || Password != null;
}

/// <summary>
///     Downstream Digest authentication knobs for <c>ProxyServer.ProxyDigestAuthenticateFunc</c>.
/// </summary>
public sealed class ProxyDigestAuthenticationOptions
{
    /// <summary>
    ///     Realm sent in the <c>Proxy-Authenticate: Digest</c> challenge and hashed into the client's
    ///     response. Defaults to <see cref="ProxyServer.ProxyAuthenticationRealm" /> when left unset.
    /// </summary>
    public string? Realm { get; set; }

    /// <summary>
    ///     Hash algorithm to advertise: <c>MD5</c> (default, universally supported) or <c>SHA-256</c>
    ///     (RFC 7616, preferred when every client supports it).
    /// </summary>
    public string Algorithm { get; set; } = "MD5";

    /// <summary>
    ///     How long a minted nonce stays fresh before the proxy re-challenges with <c>stale=true</c>.
    ///     Defaults to five minutes.
    /// </summary>
    public TimeSpan NonceLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     When true (the default), a valid-but-expired nonce triggers a fresh challenge carrying
    ///     <c>stale=true</c> so the client retries silently instead of prompting the user again.
    /// </summary>
    public bool RechallengeStaleNonce { get; set; } = true;
}

/// <summary>
///     Built-in downstream <c>Proxy-Authorization: Negotiate</c> / <c>NTLM</c> / <c>Kerberos</c>
///     acceptor settings.
///     <para>
///         The acceptor runs on <see cref="System.Net.Security.NegotiateAuthentication" />, so the same
///         configuration negotiates through SSPI on Windows, GSSAPI on Linux, and GSS.framework on
///         macOS. Setting <see cref="ProxyServer.ProxyNegotiateAuthenticateFunc" /> is what enables the
///         built-in acceptor: the callback authorizes the identity the negotiation produced, which keeps
///         the accept decision with the host instead of this library.
///     </para>
/// </summary>
public sealed class ProxyNegotiateAuthenticationOptions
{
    /// <summary>Package the acceptor offers in its <c>Proxy-Authenticate</c> challenge. Defaults to <c>Negotiate</c>.</summary>
    public string Package { get; set; } = "Negotiate";

    /// <summary>
    ///     Impersonation level the acceptor requires from the client. Defaults to
    ///     <see cref="TokenImpersonationLevel.Identification" />, the least privilege that still names the
    ///     caller. Phase 3 constrained delegation raises this to
    ///     <see cref="TokenImpersonationLevel.Delegation" /> only when a downstream origin needs the
    ///     client's identity forwarded.
    /// </summary>
    public TokenImpersonationLevel RequiredImpersonationLevel { get; set; } =
        TokenImpersonationLevel.Identification;

    /// <summary>
    ///     Maximum handshake legs accepted for one client connection before the proxy gives up. Defaults
    ///     to 4, which covers a Negotiate → NTLM fallback plus one extra continuation.
    /// </summary>
    public int MaxRounds { get; set; } = 4;
}
