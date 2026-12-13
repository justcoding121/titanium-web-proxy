using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    private const string ProxyAuthenticationInvalid = "Proxy Authentication Invalid";

    private const string BearerSchemeName = "Bearer";

    private const string DigestSchemeName = "Digest";

    /// <summary>
    ///     True when this process requires proxy authentication. HTTP/3 then skips the session-less
    ///     tiny-GET path, because a 407 needs a session. Listeners with authentication left unset
    ///     keep the fast path.
    /// </summary>
    internal bool ProxyAuthenticationRequired =>
        ProxyBasicAuthenticateFunc is not null
        || ProxySchemeAuthenticateFunc is not null
        || ProxyDigestAuthenticateFunc is not null
        || ProxyBearerAuthenticateFunc is not null
        || ProxyNegotiateAuthenticateFunc is not null;

    internal Task<bool> CheckHttp3AuthorizationAsync(SessionEventArgs session) =>
        CheckAuthorization(session, http3: true);

    private async Task<bool> CheckAuthorization(SessionEventArgsBase session, bool http3 = false)
    {
        // If we are not authorizing clients return true
        if (!ProxyAuthenticationRequired) return true;

        var httpHeaders = session.HttpClient.Request.Headers;

        try
        {
            var headerObj = httpHeaders.GetFirstHeader(KnownHeaders.ProxyAuthorization);
            if (headerObj == null)
            {
                session.HttpClient.Response = CreateAuthentication407Response("Proxy Authentication Required", http3: http3);
                return false;
            }

            var header = headerObj.Value;
            var firstSpace = header.IndexOf(' ');

            // Split at the first space only. A Digest or Bearer value legitimately contains further
            // spaces (auth-params, or a base64 token with padding), so rejecting a second space would
            // make every scheme other than Basic unusable. A bare scheme name is a valid challenge
            // start, so a missing space is not malformed either - the scheme simply has no token.
            if (firstSpace == 0)
            {
                session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
                return false;
            }

            var authenticationType = firstSpace < 0
                ? header.AsMemory()
                : header.AsMemory(0, firstSpace);
            var credentials = firstSpace < 0
                ? ReadOnlyMemory<char>.Empty
                : header.AsMemory(firstSpace + 1).Trim();

            // Each scheme owns its own branch: the incoming scheme decides which callback runs, so a
            // configured Basic callback must never be forced onto a Digest/Bearer/Negotiate request (and
            // the reverse). A scheme with no configured handler falls through to the challenge.
            if (ProxyBearerAuthenticateFunc is not null &&
                authenticationType.Span.Equals(BearerSchemeName, StringComparison.OrdinalIgnoreCase))
                return await AuthenticateUserBearer(session, credentials, http3);

            if (ProxyDigestAuthenticateFunc is not null &&
                authenticationType.Span.Equals(DigestSchemeName, StringComparison.OrdinalIgnoreCase))
                return await AuthenticateUserDigestAsync(session, credentials, http3);

            if (ProxyBasicAuthenticateFunc is not null &&
                KnownHeaders.ProxyAuthorizationBasic.Equals(authenticationType.Span))
                return await AuthenticateUserBasic(session, authenticationType, credentials,
                    ProxyBasicAuthenticateFunc, http3);

            // Built-in acceptor first: it owns the per-connection handshake state, and a configured
            // ProxySchemeAuthenticateFunc would otherwise claim the same scheme without it.
            if (ProxyNegotiateAuthenticateFunc is not null &&
                IsConnectionOrientedAuthScheme(authenticationType.ToString()))
                return await AuthenticateUserNegotiateAsync(session, authenticationType.ToString(),
                    credentials.ToString(), http3);

            if (ProxySchemeAuthenticateFunc is not null)
                return await AuthenticateUserScheme(session, authenticationType, credentials,
                    ProxySchemeAuthenticateFunc, http3);

            // A scheme was configured but the client sent one it cannot serve.
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }
        catch (Exception e)
        {
            OnException(null, new ProxyAuthorizationException("Error whilst authorizing request", session, e,
                httpHeaders));

            // Return not authorized
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }
    }

    /// <summary>
    ///     Returns the decision for a scheme callback (Success, Failure, or a continuation challenge).
    /// </summary>
    private async Task<bool> AuthenticateUserScheme(SessionEventArgsBase session,
        ReadOnlyMemory<char> authenticationType, ReadOnlyMemory<char> credentials,
        Func<SessionEventArgsBase, string, string, Task<ProxyAuthenticationContext>> proxySchemeAuthenticateFunc,
        bool http3)
    {
        var result = await proxySchemeAuthenticateFunc(session, authenticationType.ToString(),
            credentials.ToString());

        if (result.Result == ProxyAuthenticationResult.ContinuationNeeded)
        {
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid,
                result.Continuation, http3);

            return false;
        }

        if (result.Result == ProxyAuthenticationResult.Success)
        {
            session.SetRemoteIdentity(result.RemoteIdentity);
            return true;
        }

        // Failure must still produce a 407: returning false without writing a response let the
        // caller send an empty/aborted session instead of a challenge the client can answer.
        session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
        return false;
    }

    /// <summary>
    ///     Built-in downstream Negotiate/NTLM/Kerberos acceptor: runs the platform token exchange itself
    ///     and asks <see cref="ProxyNegotiateAuthenticateFunc" /> only whether the resulting identity may
    ///     use the proxy.
    /// </summary>
    private async Task<bool> AuthenticateUserNegotiateAsync(SessionEventArgsBase session, string scheme,
        string credentials, bool http3)
    {
        var options = ProxyNegotiateAuthentication;
        var connection = session.ClientConnection;

        var acceptor = connection.DownstreamNegotiate;
        if (acceptor == null || acceptor.Rounds >= options.MaxRounds)
        {
            // No context yet, or a peer that keeps the handshake alive past the round cap: start over
            // and challenge again, which is exactly what the client is being asked to do.
            ResetDownstreamNegotiate(session);
            acceptor = CreateDownstreamNegotiateAcceptor();
            connection.DownstreamNegotiate = acceptor;
        }

        var clientToken = DecodeTokenOrEmpty(credentials);

        var leg = acceptor.Accept(clientToken, out var challengeBlob);

        if (leg == ProxyNegotiateLeg.Completed)
        {
            var identity = acceptor.RemoteIdentity ?? new GenericIdentity(string.Empty, scheme);

            // Release the platform context the moment the handshake completes: nothing later in the
            // connection needs it, and holding it keeps a provider handle alive until disconnect.
            ResetDownstreamNegotiate(session);

            var allowed = ProxyNegotiateAuthenticateFunc is null
                          || await ProxyNegotiateAuthenticateFunc(session, identity);

            if (!allowed)
            {
                session.HttpClient.Response =
                    CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
                return false;
            }

            session.SetRemoteIdentity(identity);
            return true;
        }

        if (leg == ProxyNegotiateLeg.Continue)
        {
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid,
                BuildNegotiateContinuation(scheme, challengeBlob), http3);
            return false;
        }

        // The provider rejected the token (or is unavailable on this host). Drop the context so the
        // next attempt starts clean instead of retrying against a poisoned handshake.
        ResetDownstreamNegotiate(session);
        session.HttpClient.Response =
            CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
        return false;
    }

    /// <summary>
    ///     Base64-decodes a Negotiate token. A value that is not base64 is treated as an empty initial
    ///     token rather than an error, because the acceptor answers an empty token with its own
    ///     challenge — the same result a client needs.
    /// </summary>
    private static byte[] DecodeTokenOrEmpty(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return Array.Empty<byte>();

        try
        {
            return Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    internal ProxyNegotiateAcceptor CreateDownstreamNegotiateAcceptor(string? package = null)
    {
        var options = ProxyNegotiateAuthentication;
        var serverOptions = new NegotiateAuthenticationServerOptions
        {
            Package = !string.IsNullOrWhiteSpace(package)
                ? package
                : string.IsNullOrWhiteSpace(options.Package) ? "Negotiate" : options.Package,
            RequiredImpersonationLevel = options.RequiredImpersonationLevel
        };

        return new ProxyNegotiateAcceptor(serverOptions);
    }

    private static void ResetDownstreamNegotiate(SessionEventArgsBase session)
    {
        var connection = session.ClientConnection;
        connection.DownstreamNegotiate?.Dispose();
        connection.DownstreamNegotiate = null;
    }

    private static string BuildNegotiateContinuation(string scheme, byte[]? blob)
    {
        return blob is { Length: > 0 }
            ? string.Concat(scheme, " ", Convert.ToBase64String(blob))
            : scheme;
    }

    private Task<bool> AuthenticateUserBearer(SessionEventArgsBase session, ReadOnlyMemory<char> credentials,
        bool http3)
    {
        return AuthenticateUserBearerAsync(session, credentials.ToString().Trim(), http3);
    }

    private async Task<bool> AuthenticateUserBearerAsync(SessionEventArgsBase session, string token, bool http3)
    {
        var authenticate = ProxyBearerAuthenticateFunc;
        if (authenticate is null)
        {
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        if (token.Length == 0 || !await authenticate(session, token))
        {
            session.HttpClient.Response =
                CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        return true;
    }

    private async Task<bool> AuthenticateUserDigestAsync(SessionEventArgsBase session,
        ReadOnlyMemory<char> credentials, bool http3)
    {
        var request = session.HttpClient.Request;
        var authenticated = await AuthenticateDigestHeaderValueAsync(session, credentials.ToString(),
            request.Method, request.RequestUriString, http3);

        return authenticated;
    }

    /// <summary>
    ///     Verifies an RFC 7616 <c>Digest …</c> value against the credentials the host resolves for the
    ///     claimed user. Shared by the ordinary request pipeline and the self-served listeners
    ///     (CONNECT-UDP, MASQUE, WebTransport) so one implementation guards every entry point.
    /// </summary>
    /// <param name="session">Session whose identity is set on success; null for a header-only phase.</param>
    /// <param name="parameters">The value after the <c>Digest</c> scheme token.</param>
    /// <param name="method">Request method the client hashed.</param>
    /// <param name="fallbackUri">Request target to accept when the header omits <c>uri</c>.</param>
    /// <param name="http3">True to build a 407 for HTTP/3 on failure.</param>
    internal async Task<bool> AuthenticateDigestHeaderValueAsync(SessionEventArgsBase? session, string parameters,
        string method, string fallbackUri, bool http3 = false)
    {
        if (!DigestAuthenticationHelper.TryParseAuthorization(parameters, out var authorization))
        {
            SetDigestFailure(session, http3);
            return false;
        }

        var options = ProxyDigestAuthentication;
        var algorithm = DigestAuthenticationHelper.NormalizeAlgorithm(
            authorization.Algorithm ?? options.Algorithm);

        if (!DigestAuthenticationHelper.IsSupportedAlgorithm(algorithm) ||
            !DigestAuthenticationHelper.QopIsSupported(authorization.Qop) ||
            authorization.UserName is null ||
            authorization.Nonce is null)
        {
            SetDigestFailure(session, http3);
            return false;
        }

        // The nonce is signed with a process-local key, so a forged or foreign nonce never reaches the
        // credential callback. An expired-but-genuine nonce gets stale=true instead of a bare failure.
        if (!DigestAuthenticationHelper.TryValidateNonce(authorization.Nonce, DateTimeOffset.UtcNow,
                out _, out var expired, options.NonceLifetime))
        {
            SetDigestFailure(session, http3);
            return false;
        }

        // An expired nonce is never acceptable: honouring it would let a captured response be replayed for
        // as long as the attacker keeps the nonce. The flag only decides whether the answering 407 carries
        // stale=true so the client retries silently instead of prompting the user.
        if (expired)
        {
            SetDigestFailure(session, http3,
                options.RechallengeStaleNonce ? CreateDigestChallenge(stale: true) : null);
            return false;
        }

        var credentialsForUser = ProxyDigestAuthenticateFunc is null
            ? null
            : await ProxyDigestAuthenticateFunc(session, authorization.UserName, authorization);

        if (credentialsForUser is not { HasSecret: true })
        {
            SetDigestFailure(session, http3);
            return false;
        }

        // A stored HA1 is bound to the algorithm it was computed with, so verifying it against a
        // different challenge algorithm can never match. Rejecting that here keeps a wrong-hash
        // configuration from turning into a silent acceptance or an unexplainable 407 loop.
        var ha1 = credentialsForUser.Ha1;
        if (ha1 != null &&
            DigestAuthenticationHelper.NormalizeAlgorithm(credentialsForUser.Algorithm) != algorithm)
        {
            SetDigestFailure(session, http3);
            return false;
        }

        var uri = authorization.Uri ?? fallbackUri;
        var expected = DigestAuthenticationHelper.ComputeResponse(algorithm, authorization.UserName,
            options.Realm ?? ProxyAuthenticationRealm, method, uri, authorization.Nonce,
            authorization.ClientNonce, authorization.Qop, authorization.NonceCount,
            credentialsForUser.Password ?? string.Empty, ha1);

        if (!DigestAuthenticationHelper.FixedTimeEquals(expected, authorization.Response))
        {
            SetDigestFailure(session, http3);
            return false;
        }

        // Replay guard: a valid response replayed with an already-used nc must be refused.
        var parsedCount = DigestAuthenticationHelper.TryParseNonceCount(authorization.NonceCount);
        if (authorization.Qop != null &&
            (!parsedCount.HasValue || parsedCount.Value <= 0 ||
             !DigestAuthenticationHelper.TryAcceptNonceCount(authorization.Nonce, authorization.UserName,
                 parsedCount.Value)))
        {
            SetDigestFailure(session, http3);
            return false;
        }

        session?.SetRemoteIdentity(new GenericIdentity(authorization.UserName, DigestSchemeName));
        return true;
    }

    /// <summary>
    ///     Writes the 407 for a failed Digest leg, when a session is available to carry the response.
    ///     Header-only listeners have no session; they answer their own 407 from the caller's rejection.
    /// </summary>
    private void SetDigestFailure(SessionEventArgsBase? session, bool http3, string? continuation = null)
    {
        if (session is null) return;

        session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid,
            continuation, http3);
    }

    private string CreateDigestChallenge(bool stale)
    {
        var options = ProxyDigestAuthentication;
        var algorithm = DigestAuthenticationHelper.NormalizeAlgorithm(options.Algorithm);

        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow);
        return "Digest " + DigestAuthenticationHelper.BuildChallenge(
            options.Realm ?? ProxyAuthenticationRealm, nonce, algorithm, opaque: null, stale);
    }

    private async Task<bool> AuthenticateUserBasic(SessionEventArgsBase session,
        ReadOnlyMemory<char> authenticationType, ReadOnlyMemory<char> credentials,
        Func<SessionEventArgsBase?, string, string, Task<bool>> proxyBasicAuthenticateFunc,
        bool http3)
    {
        if (!KnownHeaders.ProxyAuthorizationBasic.Equals(authenticationType.Span))
        {
            // Return not authorized
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(credentials.ToString()));
        }
        catch (FormatException)
        {
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        var colonIndex = decoded.IndexOf(':');
        if (colonIndex == -1)
        {
            // Return not authorized
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        var username = decoded.Substring(0, colonIndex);
        var password = decoded.Substring(colonIndex + 1);
        var authenticated = await proxyBasicAuthenticateFunc(session, username, password);
        if (authenticated)
        {
            session.SetRemoteIdentity(new GenericIdentity(username, KnownHeaders.ProxyAuthorizationBasic.String));
            return true;
        }

        session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
        return false;
    }

    /// <summary>
    ///     Create an authentication required response.
    /// </summary>
    /// <param name="description">Response description.</param>
    /// <param name="continuation">The continuation.</param>
    /// <returns></returns>
    private Response CreateAuthentication407Response(string description, string? continuation = null, bool http3 = false)
    {
        var response = new Response
        {
            HttpVersion = http3 ? HttpHeader.Version30 : HttpHeader.Version11,
            StatusCode = (int)HttpStatusCode.ProxyAuthenticationRequired,
            StatusDescription = description
        };

        if (!string.IsNullOrWhiteSpace(continuation))
            return http3
                ? CreateHttp3ContinuationResponse(response, continuation)
                : CreateContinuationResponse(response, continuation);

        if (ProxyBasicAuthenticateFunc != null)
            response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, $"Basic realm=\"{ProxyAuthenticationRealm}\"");

        if (ProxyDigestAuthenticateFunc != null)
            response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, CreateDigestChallenge(stale: false));

        if (ProxyBearerAuthenticateFunc != null)
            response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, $"Bearer realm=\"{ProxyAuthenticationRealm}\"");

        if (ProxyNegotiateAuthenticateFunc != null)
        {
            // A fresh challenge always starts a fresh acceptor; the next leg continues it.
            response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate,
                string.IsNullOrWhiteSpace(ProxyNegotiateAuthentication.Package)
                    ? "Negotiate"
                    : ProxyNegotiateAuthentication.Package);
        }

        if (ProxySchemeAuthenticateFunc != null)
            foreach (var scheme in ProxyAuthenticationSchemes)
                response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, scheme);

        // HTTP/3 has no Proxy-Connection. That header is the HTTP/1.1 close signal.
        if (!http3)
            response.Headers.AddHeader(KnownHeaders.ProxyConnection, KnownHeaders.ProxyConnectionClose);

        response.Headers.FixProxyHeaders();
        return response;
    }

    private static Response CreateHttp3ContinuationResponse(Response response, string continuation)
    {
        response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, continuation);
        response.Headers.FixProxyHeaders();
        return response;
    }

    private static Response CreateContinuationResponse(Response response, string continuation)
    {
        response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, continuation);

        response.Headers.AddHeader(KnownHeaders.ProxyConnection, KnownHeaders.ConnectionKeepAlive);

        response.Headers.FixProxyHeaders();

        return response;
    }
}
