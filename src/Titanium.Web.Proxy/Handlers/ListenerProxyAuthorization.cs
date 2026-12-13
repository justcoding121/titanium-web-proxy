using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>
    ///     Authenticates a raw <c>Proxy-Authorization</c> header for the listeners that are not served by
    ///     the ordinary HTTP request pipeline (CONNECT-UDP, MASQUE, WebTransport).
    ///     <para>
    ///         Those listeners read the request line and headers themselves, so they cannot reuse
    ///         <c>CheckAuthorization</c>; this reuses the same configured callbacks instead of each
    ///         listener accepting Basic only and silently ignoring a configured Bearer, Digest, or scheme
    ///         authenticator.
    ///     </para>
    /// </summary>
    /// <param name="session">The session, when the listener has one (null for a raw header-only phase).</param>
    /// <param name="headerValue">The full <c>Proxy-Authorization</c> value, scheme included.</param>
    /// <param name="listenerBasicAuth">
    ///     A listener-scoped Basic callback (the endpoint's own options), which wins over the server-wide
    ///     one exactly as it does on the ordinary pipeline.
    /// </param>
    /// <param name="method">
    ///     Request method the client hashed into a Digest response. Supplied by a listener that parses the
    ///     request line itself; when null the session's own request is used.
    /// </param>
    /// <param name="uri">
    ///     Request target the client hashed into a Digest response; used when the header omits <c>uri</c>.
    /// </param>
    /// <returns>True when the client is authorized.</returns>
    internal async Task<bool> AuthenticateProxyAuthorizationHeaderAsync(SessionEventArgsBase? session,
        string? headerValue, Func<string, string, Task<bool>>? listenerBasicAuth, string? method = null,
        string? uri = null)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return false;

        var header = headerValue!;
        var firstSpace = header.IndexOf(' ');

        // Split at the first space only: a Digest value is a list of auth-params and a Bearer token may
        // contain '=' padding, so a second space is legitimate content, not a malformed header.
        if (firstSpace <= 0) return false;

        var scheme = header.AsSpan(0, firstSpace);
        var credentials = header[(firstSpace + 1)..].Trim();

        if (scheme.Equals(BearerSchemeName, StringComparison.OrdinalIgnoreCase))
            return await AuthenticateHeaderBearerAsync(session, credentials);

        if (scheme.Equals(DigestSchemeName, StringComparison.OrdinalIgnoreCase))
            return await AuthenticateHeaderDigestAsync(session, credentials, method, uri);

        if (KnownHeaders.ProxyAuthorizationBasic.Equals(scheme))
            return await AuthenticateHeaderBasicAsync(session, credentials, listenerBasicAuth);

        // Any other scheme is delegated to the pluggable scheme callback. These listeners hold one
        // request per exchange, so a continuation cannot be carried across legs here; a callback that
        // needs a multi-leg handshake should use the ordinary HTTP pipeline instead.
        if (ProxySchemeAuthenticateFunc is { } schemeAuth && session is not null)
        {
            var result = await schemeAuth(session, scheme.ToString(), credentials);
            if (result.Result != ProxyAuthenticationResult.Success) return false;

            session.SetRemoteIdentity(result.RemoteIdentity);
            return true;
        }

        return false;
    }

    private async Task<bool> AuthenticateHeaderBearerAsync(SessionEventArgsBase? session, string token)
    {
        if (ProxyBearerAuthenticateFunc is not { } bearer || token.Length == 0) return false;

        return await bearer(session, token);
    }

    private async Task<bool> AuthenticateHeaderDigestAsync(SessionEventArgsBase? session, string parameters,
        string? method, string? uri)
    {
        var request = session?.HttpClient.Request;

        // A listener that parsed the request line itself supplies the method/target the client hashed.
        // Falling back to the session's request keeps the ordinary pipeline behavior unchanged.
        return await AuthenticateDigestHeaderValueAsync(session, parameters, method ?? request?.Method ?? "CONNECT",
            uri ?? request?.RequestUriString ?? string.Empty);
    }

    private async Task<bool> AuthenticateHeaderBasicAsync(SessionEventArgsBase? session, string credentials,
        Func<string, string, Task<bool>>? listenerBasicAuth)
    {
        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(credentials));
        }
        catch (FormatException)
        {
            return false;
        }

        var split = decoded.IndexOf(':');
        if (split <= 0) return false;

        var user = decoded[..split];
        var password = decoded[(split + 1)..];

        if (listenerBasicAuth is not null) return await listenerBasicAuth(user, password);
        if (ProxyBasicAuthenticateFunc is not { } basic) return false;
        if (!await basic(session, user, password)) return false;

        session?.SetRemoteIdentity(new System.Security.Principal.GenericIdentity(user,
            KnownHeaders.ProxyAuthorizationBasic.String));
        return true;
    }

    /// <summary>
    ///     The <c>Proxy-Authenticate</c> values a 407 from a self-served listener should advertise, so a
    ///     client learns every scheme the proxy accepts instead of assuming Basic.
    /// </summary>
    /// <param name="defaultRealm">
    ///     Realm to use when <see cref="ProxyAuthenticationRealm" /> is empty. Every scheme otherwise uses
    ///     the proxy realm, because that is the realm a Digest client hashes into its response — a
    ///     listener-specific realm would make a configured HA1 unverifiable.
    /// </param>
    /// <param name="listenerBasicAuth">
    ///     A listener-scoped Basic callback; when present, the 407 advertises Basic even if the
    ///     server-wide Basic callback is unset (the listener itself is the credential authority).
    /// </param>
    internal IReadOnlyList<HttpHeader> BuildListenerProxyAuthenticateHeaders(string defaultRealm,
        bool listenerBasicAuth = false)
    {
        var realm = string.IsNullOrWhiteSpace(ProxyAuthenticationRealm) ? defaultRealm : ProxyAuthenticationRealm;
        var headers = new List<HttpHeader>(4);

        if (ProxyBasicAuthenticateFunc is not null || listenerBasicAuth)
            headers.Add(new HttpHeader(KnownHeaders.ProxyAuthenticate.String, $"Basic realm=\"{realm}\""));

        if (ProxyDigestAuthenticateFunc is not null)
            headers.Add(new HttpHeader(KnownHeaders.ProxyAuthenticate.String, CreateDigestChallenge(stale: false)));

        if (ProxyBearerAuthenticateFunc is not null)
            headers.Add(new HttpHeader(KnownHeaders.ProxyAuthenticate.String, $"Bearer realm=\"{realm}\""));

        if (ProxyNegotiateAuthenticateFunc is not null)
            headers.Add(new HttpHeader(KnownHeaders.ProxyAuthenticate.String,
                string.IsNullOrWhiteSpace(ProxyNegotiateAuthentication.Package)
                    ? "Negotiate"
                    : ProxyNegotiateAuthentication.Package));

        foreach (var scheme in ProxyAuthenticationSchemes)
            headers.Add(new HttpHeader(KnownHeaders.ProxyAuthenticate.String, scheme));

        return headers;
    }
}
