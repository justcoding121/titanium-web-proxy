using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.Network.WinAuth.Security;
using WinAuthHandler = Titanium.Web.Proxy.Network.WinAuth.WinAuthHandler;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>Key used to store the per-request auth challenge round counter in <c>HttpClient.Data</c>.</summary>
    private const string WinAuthRoundCountKey = "WinAuthRoundCount";

    private const string WwwAuthenticateHeaderName = "WWW-Authenticate";

    /// <summary>
    ///     possible header names.
    /// </summary>
    private static readonly HashSet<string> authHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WWW-Authenticate",

        // IIS 6.0 messed up names below
        "WWWAuthenticate",
        "NTLMAuthorization",
        "NegotiateAuthorization",
        "KerberosAuthorization"
    };

    private static readonly HashSet<string> proxyAuthHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Proxy-Authenticate"
    };

    /// <summary>
    ///     supported authentication schemes.
    /// </summary>
    private static readonly HashSet<string> authSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "NTLM",
        "Negotiate",
        "Kerberos"
    };

    /// <summary>
    ///     True when a header value names a connection-oriented authentication scheme
    ///     (NTLM/Negotiate/Kerberos). These schemes bind every handshake leg to one TCP connection:
    ///     the token exchange carries state that only the same socket can consume, so such a socket
    ///     must never be handed to another client.
    /// </summary>
    /// <param name="headerValue">Authorization / WWW-Authenticate (or proxy equivalent) value.</param>
    internal static bool IsConnectionOrientedAuthScheme(string? headerValue)
    {
        if (string.IsNullOrEmpty(headerValue)) return false;

        var span = headerValue.AsSpan().TrimStart();
        foreach (var scheme in authSchemes)
        {
            if (!span.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) continue;

            // Reject a longer token that merely starts with the scheme name ("NTLM-ish").
            if (span.Length == scheme.Length || span[scheme.Length] is ' ' or '\t') return true;
        }

        return false;
    }

    /// <summary>
    ///     True when the exchange carries a pass-through NTLM/Negotiate/Kerberos header in either
    ///     direction, i.e. when the origin socket is part of a connection-oriented handshake that
    ///     Titanium is relaying rather than terminating.
    /// </summary>
    /// <param name="request">Request as it will be written to the origin hop.</param>
    /// <param name="response">Origin/hop response, or <see langword="null" /> before it is read.</param>
    /// <param name="viaUpstreamProxy">
    ///     True when the socket's peer is an upstream proxy. <c>Proxy-Authorization</c> /
    ///     <c>Proxy-Authenticate</c> only describe a connection-oriented handshake on that hop; in
    ///     front of an origin they are client-facing proxy credentials (Titanium's own
    ///     <see cref="ProxySchemeAuthenticateFunc" /> handshake), which bind nothing on the origin
    ///     socket and must not cost that socket its place in the pool.
    /// </param>
    internal static bool CarriesPassThroughAuthHandshake(Request request, Response? response,
        bool viaUpstreamProxy)
    {
        if (IsConnectionOrientedAuthScheme(request.Headers.GetHeaderValueOrNull(KnownHeaders.Authorization)))
            return true;

        if (viaUpstreamProxy &&
            IsConnectionOrientedAuthScheme(request.Headers.GetHeaderValueOrNull(KnownHeaders.ProxyAuthorization)))
            return true;

        if (response == null) return false;

        foreach (var header in response.Headers.GetHeaders(WwwAuthenticateHeaderName) ?? [])
            if (IsConnectionOrientedAuthScheme(header.Value))
                return true;

        if (!viaUpstreamProxy) return false;

        foreach (var header in response.Headers.GetHeaders(KnownHeaders.ProxyAuthenticate.String) ?? [])
            if (IsConnectionOrientedAuthScheme(header.Value))
                return true;

        return false;
    }

    /// <summary>
    ///     Pins the current origin socket to the client session when the exchange is a pass-through
    ///     connection-oriented handshake. Pinning keeps every leg on one socket and marks the socket
    ///     authenticated, so a handshake abandoned half-way is closed instead of being pooled.
    /// </summary>
    /// <returns>True when the connection is (now) pinned to this session.</returns>
    internal static bool PinOriginConnectionForPassThroughAuth(SessionEventArgs args, Response? response)
    {
        if (!args.HttpClient.HasConnection) return false;

        var connection = args.HttpClient.Connection;
        if (!CarriesPassThroughAuthHandshake(args.HttpClient.Request, response,
                connection.UpStreamProxy is not null))
            return connection.IsAuthenticationPinned;

        if (!connection.IsAuthenticationPinned)
            connection.PinToClientConnection(args.ClientStream.Connection);

        return true;
    }

    /// <summary>
    ///     Resolves the Kerberos/Negotiate target SPN for an origin (401) handshake: an explicit
    ///     <see cref="WinAuthCredentials.TargetSpn" /> wins, otherwise the service-class form
    ///     <c>HTTP/{host}</c> is used. The Host header carries the port for non-default ports, and a
    ///     bare <c>example.com:8443</c> is not an SPN - SSPI rejects it, which failed the handshake
    ///     on every origin using a non-default port.
    /// </summary>
    internal static string ResolveOriginTargetSpn(Request request, WinAuthCredentials? credentials)
    {
        // An explicit override is passed through verbatim: the operator owns the exact SPN form.
        if (!string.IsNullOrWhiteSpace(credentials?.TargetSpn)) return credentials!.TargetSpn!;

        var (host, _) = request.GetOriginHostPort(443);
        if (host.Length == 0) host = request.Host ?? string.Empty;

        // The authority parser strips an IP-literal's brackets, but an SPN for an IPv6 origin must
        // keep them ("HTTP/[::1]"), otherwise the address is ambiguous with the service separator.
        if (host.Length > 0 && host[0] != '[' && host.Contains(':')) host = "[" + host + "]";

        return "HTTP/" + host;
    }

    /// <summary>
    ///     Handle windows NTLM/Kerberos authentication.
    ///     Note: NTLM/Kerberos cannot do a man in middle operation
    ///     we do for HTTPS requests.
    ///     As such we will be sending local credentials of current
    ///     User to server to authenticate requests.
    ///     To disable this set ProxyServer.EnableWinAuth to false.
    /// </summary>
    private async Task Handle401UnAuthorized(SessionEventArgs args) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        string? headerName = null;
        HttpHeader? authHeader = null;

        var response = args.HttpClient.Response;

        // check in non-unique headers first
        var header = response.Headers.NonUniqueHeaders.FirstOrDefault(x => authHeaderNames.Contains(x.Key));

        if (!header.Equals(new KeyValuePair<string, IReadOnlyList<HttpHeader>>())) headerName = header.Key;

        if (headerName != null)
            authHeader = response.Headers.NonUniqueHeaders[headerName]
                .FirstOrDefault(
                    x => authSchemes.Any(y => x.Value.StartsWith(y, StringComparison.OrdinalIgnoreCase)));

        // check in unique headers
        if (authHeader == null)
        {
            headerName = null;

            // check in non-unique headers first
            var uHeader = response.Headers.Headers.FirstOrDefault(x => authHeaderNames.Contains(x.Key));

            if (!uHeader.Equals(new KeyValuePair<string, HttpHeader>())) headerName = uHeader.Key;

            if (headerName != null)
                authHeader = authSchemes.Any(x => response.Headers.Headers[headerName].Value
                    .StartsWith(x, StringComparison.OrdinalIgnoreCase))
                    ? response.Headers.Headers[headerName]
                    : null;
        }

        if (authHeader != null)
        {
            // Bound the total number of auth challenge rounds to prevent infinite retry loops when
            // credentials are persistently rejected or the server continuously re-challenges after the
            // connection is marked authenticated.  ValidateWinAuthState catches most state-machine
            // violations, but allowing Authorized→re-challenge cycles (per its own comment) means a
            // misbehaving server could still loop unboundedly without this additional cap.
            var currentRound = args.HttpClient.Data.TryGetValueAs(WinAuthRoundCountKey, out int storedRound)
                ? storedRound
                : 0;
            var maxAuthRounds = ResourceLimits.MaxAuthChallengeRounds;
            var maxTokenBytes = ResourceLimits.MaxWinAuthTokenBytes;
            if (currentRound >= maxAuthRounds)
            {
                ProxyLog.LimitExceeded(logger, LimitId.AuthChallengeRounds, PolicyMode.Enforce,
                    currentRound, maxAuthRounds, "401");
                await RewriteUnauthorizedResponse(args);
                return;
            }

            args.HttpClient.Data[WinAuthRoundCountKey] = currentRound + 1;

            if (!TryParseAuthChallenge(authHeader.Value, out var scheme, out var challengeToken))
            {
                // Unsupported or malformed challenge: answer with the auth failure page rather than
                // attempting a handshake whose scheme could not be identified.
                await RewriteUnauthorizedResponse(args);
                return;
            }

            // A value that is exactly a scheme name is an initial challenge (no token); a value that
            // carries a token is a continuation of an already-started handshake. The expected prior
            // state follows from that: nothing/authorized before a fresh context, an acquired
            // initial context before a continuation.
            var expectedAuthState = challengeToken == null
                ? State.WinAuthState.Unauthorized
                : State.WinAuthState.InitialToken;

            if (!WinAuthEndPoint.ValidateContinuationState(args.HttpClient.Data, expectedAuthState))
            {
                // Invalid state, create proper error message to client
                await RewriteUnauthorizedResponse(args);
                return;
            }

            ProxyMetrics.AuthRoundCompleted(scheme);

            var request = args.HttpClient.Request;

            // clear any existing headers to avoid confusing bad servers
            request.Headers.RemoveHeader(KnownHeaders.Authorization);

            WinAuthCredentials? credentials = null;
            if (WinAuthCredentialsProvider != null)
                credentials = await WinAuthCredentialsProvider(args);

            // Kerberos/Negotiate need the service-class SPN (HTTP/host), never the bare
            // "host:port" Host header value; an explicit TargetSpn overrides both.
            var targetName = ResolveOriginTargetSpn(request, credentials);

            // initial value will match exactly any of the schemes (no token): start the context.
            if (challengeToken == null)
            {
                // Acquiring an initial token stores a NEW context under the state key, which throws
                // if one is already there. A misbehaving origin re-challenging an already-authorized
                // connection leaves exactly that behind, so drop the stale context and re-authenticate
                // instead of failing the session with an argument exception.
                WinAuthEndPoint.ResetAuthState(args.HttpClient.Data);

                var clientToken = WinAuthHandler.GetInitialAuthToken(targetName, scheme, args.HttpClient.Data,
                    credentials, channelBinding: null);

                EnforceTokenSize(clientToken, maxTokenBytes, args.HttpClient.Data);

                var auth = string.Concat(scheme, clientToken);

                // replace existing authorization header if any
                request.Headers.SetOrAddHeaderValue(KnownHeaders.Authorization, auth);

                // don't need to send body for Authorization request
                if (request.HasBody) request.ContentLength = 0;
            }
            else
            {
                var clientToken = WinAuthHandler.GetFinalAuthToken(targetName, challengeToken,
                    args.HttpClient.Data);

                EnforceTokenSize(clientToken, maxTokenBytes, args.HttpClient.Data);

                var auth = string.Concat(scheme, clientToken);

                // there will be an existing header from initial client request 
                request.Headers.SetOrAddHeaderValue(KnownHeaders.Authorization, auth);

                // send body for final auth request
                if (request.OriginalHasBody) request.ContentLength = request.Body.Length;
            }

            // The platform provider may report the identity it authenticated. Capture it so a
            // delegation policy can read it from the session after the handshake completes.
            args.SetRemoteIdentity(WinAuthHandler.GetRemoteIdentity(args.HttpClient.Data));

            // Every leg - including the very first challenge - makes this socket part of a
            // connection-oriented handshake. Pin it now so a failure on any later leg closes it
            // instead of returning a half-handshaken socket to the shared pool.
            args.HttpClient.Connection.PinToClientConnection(args.ClientStream.Connection);

            // Need to revisit this.
            // Should we cache all Set-Cookie headers from server during auth process
            // and send it to client after auth?

            // Let ResponseHandler send the updated request
            args.ReRequest = true;
        }
    }

    /// <summary>
    ///     Handles NTLM/Kerberos/Digest authentication challenges from an upstream proxy.
    /// </summary>
    private async Task Handle407ProxyAuthorization(SessionEventArgs args) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        if (!args.HttpClient.HasConnection) return;

        var upstreamProxy = args.HttpClient.Connection.UpStreamProxy;
        if (upstreamProxy == null) return;

        // A Digest challenge is answered from configured user name/password credentials; a Negotiate
        // challenge from the process identity or from WinAuthCredentialsProvider. Either way the
        // proxy has to own credentials for this hop, otherwise there is nothing to answer with.
        var useDefaultCredentials = upstreamProxy.UseDefaultCredentials;
        if (!useDefaultCredentials && !UpstreamDigestClient.HasDigestCredentials(upstreamProxy)) return;

        var response = args.HttpClient.Response;
        var authHeaders = response.Headers.GetHeaders(KnownHeaders.ProxyAuthenticate.String);
        if (authHeaders == null) return;

        // A Digest challenge is answered from configured user name/password credentials. It is not
        // connection-oriented, so it is handled before the Negotiate state machine below and needs no
        // round tracking against the origin socket: the response header is simply recomputed.
        if (!useDefaultCredentials && TryHandleUpstreamDigestChallenge(args, upstreamProxy, authHeaders)) return;

        if (!useDefaultCredentials) return;

        // Take the first header that names a supported scheme; the parsing below also rejects a
        // scheme-like token ("Negotiate-x") and reports whether a challenge token came with it.
        string? scheme = null;
        string? challengeToken = null;
        foreach (var header in authHeaders)
        {
            if (TryParseAuthChallenge(header.Value, out var parsedScheme, out var parsedToken))
            {
                scheme = parsedScheme;
                challengeToken = parsedToken;
                break;
            }
        }

        if (scheme == null) return;

        // Apply the same per-request round cap as Handle401UnAuthorized — see MaxAuthChallengeRounds.
        var currentRound407 = args.HttpClient.Data.TryGetValueAs(WinAuthRoundCountKey, out int stored407)
            ? stored407
            : 0;
        var maxAuthRounds = ResourceLimits.MaxAuthChallengeRounds;
        if (currentRound407 >= maxAuthRounds)
        {
            ProxyLog.LimitExceeded(logger, LimitId.AuthChallengeRounds, PolicyMode.Enforce,
                currentRound407, maxAuthRounds, "407");
            await RewriteUnauthorizedResponse(args);
            return;
        }

        args.HttpClient.Data[WinAuthRoundCountKey] = currentRound407 + 1;

        // A value that is exactly a scheme name is an initial challenge (no token); a value carrying
        // a token continues a handshake already in progress. The expected prior state follows: no
        // context before a fresh one, an acquired initial context before a continuation.
        var expectedAuthState = challengeToken == null
            ? State.WinAuthState.Unauthorized
            : State.WinAuthState.InitialToken;

        var connection = args.HttpClient.Connection;

        // The peer announced it is closing this socket along with the 407. Writing the next
        // handshake leg into it cannot work, and draining a closing socket either throws or blocks
        // until the FIN lands - so drop it here and let the retry open a fresh connection.
        var restartHandshake = ChallengeClosesConnection(response);
        if (restartHandshake)
        {
            // The negotiation context was built against a socket that is now gone, so it can never
            // complete. Dropping it makes the retry start a clean initial-token exchange on the new
            // socket (and keeps a second initial-token acquisition from colliding with the stale state).
            WinAuthEndPoint.ResetAuthState(args.HttpClient.Data);

            args.HttpClient.OriginSocketUnusableAfterAuthChallenge = true;
            args.HttpClient.ClearConnection();
            await TcpConnectionFactory.Release(connection, true);
        }
        else if (UpstreamProxyWinAuthTokenGenerator == null &&
                 !WinAuthEndPoint.ValidateContinuationState(args.HttpClient.Data, expectedAuthState))
        {
            await RewriteUnauthorizedResponse(args);
            return;
        }
        else
        {
            // Any further continuation leg is only valid on this same socket: pin it to the session
            // so a mid-handshake failure disposes it instead of pooling it.
            connection.PinToClientConnection(args.ClientStream.Connection);
        }

        ProxyMetrics.AuthRoundCompleted(scheme);

        var request = args.HttpClient.Request;
        request.Headers.RemoveHeader(KnownHeaders.ProxyAuthorization);

        // A restart forces the initial leg even when the challenge carried a token: the context that
        // token belongs to was discarded with the socket, so replaying it would fail the handshake.
        var carriesServerToken = !restartHandshake && challengeToken != null;

        // The upstream 407 path resolves credentials through the same provider as an origin 401, so an
        // operator configures one callback for both hops.
        WinAuthCredentials? credentials = null;
        if (WinAuthCredentialsProvider != null) credentials = await WinAuthCredentialsProvider(args);

        var clientToken = GenerateUpstreamProxyWinAuthToken(upstreamProxy, scheme,
            carriesServerToken ? challengeToken : null, args.HttpClient.Data, credentials);
        if (string.IsNullOrEmpty(clientToken))
        {
            await RewriteUnauthorizedResponse(args);
            return;
        }

        request.Headers.SetOrAddHeaderValue(KnownHeaders.ProxyAuthorization,
            string.Concat(scheme, clientToken));

        args.SetRemoteIdentity(WinAuthHandler.GetRemoteIdentity(args.HttpClient.Data));

        if (carriesServerToken)
        {
            if (request.OriginalHasBody) request.ContentLength = request.Body.Length;
            connection.IsWinAuthenticated = true;
        }
        else if (request.HasBody)
        {
            request.ContentLength = 0;
        }

        args.ReRequest = true;
    }

    /// <summary>
    ///     Answers an upstream <c>407 Proxy-Authenticate: Digest</c> challenge from configured user
    ///     name/password credentials. Unlike Negotiate this needs no per-socket context, so a single
    ///     recomputed header is enough; returns false when no Digest challenge was present.
    /// </summary>
    private bool TryHandleUpstreamDigestChallenge(SessionEventArgs args, IExternalProxy upstreamProxy,
        List<HttpHeader> authHeaders)
    {
        string? challengeParameters = null;
        foreach (var header in authHeaders)
        {
            var value = header.Value.AsSpan().TrimStart();
            if (!value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase)) continue;

            // Reject a longer token that merely starts with the scheme name ("Digestish").
            if (value.Length > 6 && !char.IsWhiteSpace(value[6])) continue;

            challengeParameters = value.Length == 6 ? string.Empty : value[6..].Trim().ToString();
            break;
        }

        if (challengeParameters == null) return false;

        var request = args.HttpClient.Request;

        // CONNECT digests cover the authority; a plain HTTP request digests the absolute-form target,
        // which is exactly what the upstream proxy will see on the wire.
        var uri = request.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase)
            ? request.Authority.GetString()
            : request.Url;

        if (!UpstreamDigestClient.TryCreateAuthorization(upstreamProxy, challengeParameters, request.Method, uri,
                args.HttpClient.Data))
            return false;

        request.Headers.RemoveHeader(KnownHeaders.ProxyAuthorization);
        request.Headers.SetOrAddHeaderValue(KnownHeaders.ProxyAuthorization,
            "Digest " + UpstreamDigestClient.CurrentHeaderValue(args.HttpClient.Data));

        // A Digest leg that carries the final response hash can be sent with the body; the first leg
        // is a fresh request against a challenge, so it must not replay a consumed body.
        if (args.HttpClient.OriginSocketUnusableAfterAuthChallenge) return true;
        if (request.HasBody && request.ContentLength > request.Body.Length) request.ContentLength = 0;

        ProxyMetrics.AuthRoundCompleted("Digest");
        args.ReRequest = true;
        return true;
    }

    /// <summary>
    ///     Rejects a negotiation token that exceeds <c>MaxWinAuthTokenBytes</c>. The platform provider
    ///     decides how many bytes an exchange needs, so the limit has to be enforced on its output rather
    ///     than on an allocation the proxy controls.
    /// </summary>
    internal static void EnforceTokenSize(string token, int maxTokenBytes, InternalDataStore data)
    {
        if (maxTokenBytes <= 0) return;

        // A base64 token carries 4 characters per 3 bytes; compare the decoded length so the cap
        // means the same thing for every caller regardless of encoding overhead.
        var decodedLength = token.Length / 4 * 3;
        if (decodedLength <= maxTokenBytes) return;

        WinAuthEndPoint.ResetAuthState(data);
        throw new InvalidOperationException(
            $"The authentication token exceeded the {maxTokenBytes}-byte limit (MaxWinAuthTokenBytes).");
    }

    /// <summary>
    ///     True when the response tells us the peer is closing the connection
    ///     (<c>Connection: close</c> or <c>Proxy-Connection: close</c>), so the socket it arrived on
    ///     cannot carry another authentication leg.
    /// </summary>
    internal static bool ChallengeClosesConnection(Response response)
    {
        foreach (var headerName in ConnectionCloseHeaderNames)
        {
            foreach (var header in response.Headers.GetHeaders(headerName) ?? [])
            {
                if (header.Value.EqualsIgnoreCase(KnownHeaders.ConnectionClose.String)) return true;

                // "Connection: keep-alive, close" is legitimate; scan the token list.
                foreach (var token in header.Value.Split(','))
                    if (token.Trim().Equals(KnownHeaders.ConnectionClose.String, StringComparison.OrdinalIgnoreCase))
                        return true;
            }
        }

        return false;
    }

    private static readonly string[] ConnectionCloseHeaderNames =
    {
        KnownHeaders.Connection.String,
        KnownHeaders.ProxyConnection.String
    };

    /// <summary>
    ///     Splits a challenge/authorization value into its scheme and optional token, validating both
    ///     the scheme boundary (a longer token merely starting with the scheme name is not that
    ///     scheme) and that a continuation actually carries a token. Previously each caller re-derived
    ///     this with a bare <c>StartsWith</c>, so a malformed value could select a scheme with an
    ///     empty token or throw from a LINQ <c>First</c> with no match.
    /// </summary>
    /// <param name="headerValue">An <c>Authorization</c>/<c>WWW-Authenticate</c>-style value.</param>
    /// <param name="scheme">The scheme name exactly as configured in <see cref="authSchemes" />.</param>
    /// <param name="token">The challenge token; <see langword="null" /> for an initial challenge.</param>
    /// <returns><see langword="true" /> when the value names a supported scheme.</returns>
    internal static bool TryParseAuthChallenge(string headerValue,
        [NotNullWhen(true)] out string? scheme, out string? token)
    {
        scheme = null;
        token = null;

        var trimmed = headerValue.AsSpan().Trim();
        foreach (var candidate in authSchemes)
        {
            if (!trimmed.StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) continue;

            // A longer token that merely begins with the scheme name ("Negotiatex") is a different scheme.
            if (trimmed.Length > candidate.Length && trimmed[candidate.Length] is not (' ' or '\t'))
                continue;

            scheme = candidate;
            if (trimmed.Length == candidate.Length) return true;

            var remainder = trimmed.Slice(candidate.Length).Trim();
            if (remainder.Length > 0) token = remainder.ToString();

            return true;
        }

        return false;
    }

    /// <summary>
    ///     Rewrites the response body for failed authentication
    /// </summary>
    /// <param name="args"></param>
    /// <returns></returns>
    private static async Task RewriteUnauthorizedResponse(SessionEventArgs args)
    {
        var response = args.HttpClient.Response;

        // Strip authentication headers to avoid credentials prompt in client web browser
        foreach (var authHeaderName in authHeaderNames) response.Headers.RemoveHeader(authHeaderName);
        foreach (var proxyAuthHeaderName in proxyAuthHeaderNames) response.Headers.RemoveHeader(proxyAuthHeaderName);

        // Add custom div to body to clarify that the proxy (not the client browser) failed authentication
        var authErrorMessage =
            "<div class=\"inserted-by-proxy\"><h2>NTLM authentication through Titanium.Web.Proxy (" +
            args.ClientLocalEndPoint +
            ") failed. Please check credentials.</h2></div>";
        var originalErrorMessage =
            "<div class=\"inserted-by-proxy\"><h3>Response from remote web server below.</h3></div><br/>";

        // A 407 challenge is normally sent with an empty (or absent) body. Reading such a body
        // throws BodyNotFoundException, which escaped this method and left the client with an
        // aborted session instead of the authentication-failure page.
        var body = response.HasBody
            ? await args.GetResponseBodyAsString(args.CancellationTokenSource.Token)
            : string.Empty;

        var idx = body.IndexOfIgnoreCase("<body>");
        if (idx >= 0)
        {
            var bodyPos = idx + "<body>".Length;
            body = body.Insert(bodyPos, authErrorMessage + originalErrorMessage);
        }
        else
        {
            // Cannot parse response body, replace it
            body =
                "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\" \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-strict.dtd\">" +
                "<html xmlns=\"http://www.w3.org/1999/xhtml\">" +
                "<body>" +
                authErrorMessage +
                "</body>" +
                "</html>";
        }

        args.SetResponseBodyString(body);
    }
}