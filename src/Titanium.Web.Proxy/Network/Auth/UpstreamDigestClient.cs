using System;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Auth;

/// <summary>
///     Answers an upstream proxy's <c>407 Proxy-Authenticate: Digest</c> challenge with a
///     <c>Proxy-Authorization: Digest</c> request header, using the credentials configured on
///     <see cref="IExternalProxy" />.
///     <para>
///         The nonce, algorithm, and opaque value from the challenge are remembered in the caller's
///         per-request data store, because a server may re-challenge with a new nonce at any time (and a
///         CONNECT handshake and the request that follows it each need the current values).
///     </para>
/// </summary>
internal static class UpstreamDigestClient
{
    private const string StateKey = "UpstreamDigestState";

    /// <summary>
    ///     True when the upstream proxy type authenticates with a user name and password the proxy can
    ///     answer a Digest challenge with.
    /// </summary>
    internal static bool HasDigestCredentials(IExternalProxy proxy)
    {
        return !string.IsNullOrEmpty(proxy.UserName) && proxy.Password != null;
    }

    /// <summary>
    ///     Builds the header value for a fresh challenge, replacing any state left from a previous nonce.
    /// </summary>
    /// <param name="proxy">The upstream proxy the credentials belong to.</param>
    /// <param name="challengeParameters">The challenge value with the <c>Digest</c> token already removed.</param>
    /// <param name="method">Request method the digest covers (<c>CONNECT</c> or the origin method).</param>
    /// <param name="uri">Request target the digest covers, exactly as it goes on the wire.</param>
    /// <param name="data">Per-request data store that keeps the nonce count between legs.</param>
    internal static bool TryCreateAuthorization(IExternalProxy proxy, string challengeParameters, string method,
        string uri, InternalDataStore data)
    {
        if (!HasDigestCredentials(proxy)) return false;
        if (!DigestAuthenticationHelper.TryParseChallenge(challengeParameters, out var challenge)) return false;
        if (!DigestAuthenticationHelper.IsSupportedAlgorithm(challenge.Algorithm)) return false;
        if (!DigestAuthenticationHelper.QopIsSupported(challenge.Qop)) return false;

        // Only qop=auth is implemented; a peer that offers "auth,auth-int" is still served by auth,
        // because the client picks the qop it will use. A peer offering only auth-int cannot be served.
        var qop = challenge.Qop is null ? null : DigestAuthenticationHelper.QopAuth;

        // The nonce count is bound to one nonce: a repeated challenge for the same nonce is another leg
        // of the same exchange (the peer's replay guard requires a strictly higher nc), while a rotated
        // nonce starts again at 1.
        long nonceCount = 0;
        if (data.TryGetValueAs(StateKey, out DigestState? previous) &&
            previous!.Nonce == challenge.Nonce &&
            previous.Realm == challenge.Realm)
            nonceCount = previous.NonceCount;

        var state = new DigestState
        {
            Nonce = challenge.Nonce,
            Realm = challenge.Realm,
            Opaque = challenge.Opaque,
            Algorithm = challenge.Algorithm,
            NonceCount = nonceCount + 1
        };

        data[StateKey] = state;

        return WriteHeader(proxy, state, method, uri, qop, data);
    }

    /// <summary>The header value a previous leg stored, if any.</summary>
    internal static string? CurrentHeaderValue(InternalDataStore data)
    {
        return data.TryGetValueAs(StateKey, out DigestState? state) ? state!.HeaderValue : null;
    }

    private static bool WriteHeader(IExternalProxy proxy, DigestState state, string method, string uri,
        string? qop, InternalDataStore data)
    {
        var value = DigestAuthenticationHelper.BuildAuthorization(state.Algorithm, proxy.UserName ?? string.Empty,
            state.Realm, method, uri, state.Nonce, state.Opaque, state.NonceCount, proxy.Password ?? string.Empty,
            useQop: qop != null);

        state.HeaderValue = value;
        data[StateKey] = state;
        return true;
    }

    private sealed class DigestState
    {
        internal string Nonce = string.Empty;

        internal string Realm = string.Empty;

        internal string? Opaque;

        internal string Algorithm = DigestAuthenticationHelper.Md5;

        internal long NonceCount;

        internal string? HeaderValue;
    }
}
