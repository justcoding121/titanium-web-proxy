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
    ///     Detects the signature of an extended-protection (EPA/CBT) failure on a pass-through MITM
    ///     exchange: with <see cref="ProxyServer.EnableWinAuth" /> off the proxy relays the client's
    ///     NTLM/Negotiate token untouched, so an HTTPS origin that bound its challenge to its own TLS
    ///     endpoint rejects a token carrying a different (or no) channel binding and simply challenges again.
    ///     <para>
    ///         Nothing here can fix the token — it was minted by the client against a different endpoint — so
    ///         the exchange is flagged on <see cref="HttpWebClient.SuspectedChannelBindingMismatch" /> and
    ///         reported through <see cref="ProxyServer.AuthDiagnostic" /> instead of being retried.
    ///     </para>
    ///     Only a token-bearing client Authorization header counts: a bare scheme name is the client's
    ///     first probe, and a 401 for that is a normal start of a handshake rather than a rejection.
    /// </summary>
    /// <returns>True when the exchange matches the mismatch signature.</returns>
    internal bool DetectMitmChannelBindingMismatch(SessionEventArgs args)
    {
        var httpClient = args.HttpClient;
        if (httpClient.SuspectedChannelBindingMismatch) return true;

        // Terminating the handshake ourselves means the token was minted with our own binding, so a
        // rejection is a credential problem rather than a binding mismatch.
        if (args.EnableWinAuth) return false;

        // Only a TLS origin has an endpoint to bind to, and only a tunnel that we decrypted exposes both
        // directions of the handshake to us.
        if (!httpClient.Request.IsHttps) return false;

        var response = httpClient.HasResponse ? httpClient.Response : null;
        if (response is not { StatusCode: 401 }) return false;

        if (!TryParseAuthChallenge(
                httpClient.Request.Headers.GetHeaderValueOrNull(KnownHeaders.Authorization) ?? string.Empty,
                out var requestScheme, out var clientToken))
            return false;

        // A token-less Authorization value is the initial probe, not a rejected token.
        if (string.IsNullOrEmpty(clientToken)) return false;

        var originScheme = FindConnectionBoundChallengeScheme(response);
        if (originScheme == null) return false;

        httpClient.SuspectedChannelBindingMismatch = true;

        var host = httpClient.Request.Host ?? httpClient.Request.Authority.GetString();
        RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.ChannelBindingMismatch, host,
            $"The {requestScheme} token relayed to this HTTPS origin was rejected with a fresh " +
            $"{originScheme} challenge. The origin most likely enforces extended protection: its challenge is " +
            "bound to its own TLS endpoint, and a pass-through token cannot carry that binding. Terminate " +
            "the handshake at the proxy (EnableWinAuth) with channel binding enabled, or exclude the host " +
            "from decryption.")
        {
            Scheme = originScheme,
            StatusCode = 401,
            Session = args
        });

        return true;
    }

    /// <summary>
    ///     Returns the first <c>NTLM</c>/<c>Negotiate</c>/<c>Kerberos</c> challenge scheme announced in the
    ///     response, checking <c>WWW-Authenticate</c> and — for an upstream-proxy <c>407</c> —
    ///     <c>Proxy-Authenticate</c>, or <see langword="null" /> when neither carries one.
    /// </summary>
    internal static string? FindConnectionBoundChallengeScheme(Response response)
    {
        var scheme = FindConnectionBoundChallengeScheme(response, authHeaderNames);
        return scheme ?? FindConnectionBoundChallengeScheme(response, proxyAuthHeaderNames);
    }

    private static string? FindConnectionBoundChallengeScheme(Response response, HashSet<string> headerNames)
    {
        foreach (var headerName in headerNames)
        {
            foreach (var header in response.Headers.GetHeaders(headerName) ?? [])
            {
                foreach (var candidate in authSchemes)
                {
                    var value = header.Value.AsSpan().TrimStart();
                    if (!value.StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) continue;
                    if (value.Length > candidate.Length && value[candidate.Length] is not (' ' or '\t')) continue;
                    return candidate;
                }
            }
        }

        return null;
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
        if (!string.IsNullOrWhiteSpace(credentials?.TargetSpn)) return credentials.TargetSpn;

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

            ProxyMetrics.AuthRoundCompleted(scheme);

            var request = args.HttpClient.Request;

            // clear any existing headers to avoid confusing bad servers
            request.Headers.RemoveHeader(KnownHeaders.Authorization);

            // Active Directory delegation (S4U2Proxy / RBCD, or S4U2Self protocol transition) replaces the
            // proxy's own identity with the client's on the origin hop, and keeps its own per-session
            // negotiation context — so it neither needs nor may be gated by the process-identity state
            // machine below. A delegation denial is terminal, so it is reported and the handshake is
            // stopped instead of being retried.
            if (KerberosDelegationMode != KerberosDelegationMode.None)
            {
                // Drop any process-identity context left on this session; the delegated provider owns the
                // negotiation for this hop from here on.
                WinAuthEndPoint.ResetAuthState(args.HttpClient.Data);

                var delegatedTarget = ResolveOriginTargetSpn(request, await ResolveWinAuthCredentialsAsync(args));
                await TryHandleDelegatedOriginAuthAsync(args, request, delegatedTarget, scheme, challengeToken,
                    maxTokenBytes).ConfigureAwait(false);
                return;
            }

            if (!WinAuthEndPoint.ValidateContinuationState(args.HttpClient.Data, expectedAuthState))
            {
                // Invalid state, create proper error message to client
                await RewriteUnauthorizedResponse(args);
                return;
            }

            WinAuthCredentials? credentials = await ResolveWinAuthCredentialsAsync(args);

            // Kerberos/Negotiate need the service-class SPN (HTTP/host), never the bare
            // "host:port" Host header value; an explicit TargetSpn overrides both.
            var targetName = ResolveOriginTargetSpn(request, credentials);

            // Extended protection: when this hop is TLS, bind the token we mint to the origin's own
            // endpoint. Without it an origin that enforces EPA/CBT rejects every token we produce.
            var channelBinding = EnableWinAuthChannelBinding ? ResolveOriginChannelBinding(args) : null;

            // initial value will match exactly any of the schemes (no token): start the context.
            if (challengeToken == null)
            {
                // Acquiring an initial token stores a NEW context under the state key, which throws
                // if one is already there. A misbehaving origin re-challenging an already-authorized
                // connection leaves exactly that behind, so drop the stale context and re-authenticate
                // instead of failing the session with an argument exception.
                WinAuthEndPoint.ResetAuthState(args.HttpClient.Data);

                var clientToken = GenerateOriginWinAuthToken(args, targetName, scheme, null, credentials,
                    channelBinding);

                EnforceTokenSize(clientToken, maxTokenBytes, args.HttpClient.Data);

                var auth = string.Concat(scheme, clientToken);

                // replace existing authorization header if any
                request.Headers.SetOrAddHeaderValue(KnownHeaders.Authorization, auth);

                // don't need to send body for Authorization request
                if (request.HasBody) request.ContentLength = 0;
            }
            else
            {
                var clientToken = GenerateOriginWinAuthToken(args, targetName, scheme, challengeToken,
                    credentials, channelBinding);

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
    ///     Produces the origin token for one process-identity negotiation leg, honoring the internal test
    ///     override so the surrounding state machine (round cap, pinning, binding resolution) can be
    ///     exercised without a live directory. The returned value carries its leading space, ready to be
    ///     concatenated after the scheme name.
    /// </summary>
    private string GenerateOriginWinAuthToken(SessionEventArgs args, string targetName, string scheme,
        string? challengeToken, WinAuthCredentials? credentials,
        System.Security.Authentication.ExtendedProtection.ChannelBinding? channelBinding)
    {
        if (OriginWinAuthTokenGenerator != null)
            return OriginWinAuthTokenGenerator(args, scheme, challengeToken, args.HttpClient.Data, channelBinding)!;

        return challengeToken == null
            ? WinAuthHandler.GetInitialAuthToken(targetName, scheme, args.HttpClient.Data, credentials, channelBinding)
            : WinAuthHandler.GetFinalAuthToken(targetName, challengeToken, args.HttpClient.Data);
    }

    /// <summary>
    ///     Returns the origin TLS endpoint channel binding for this session's hop, when the connection is
    ///     TLS and the binding was captured at handshake time. A cleartext hop has nothing to bind to.
    ///     <para>
    ///         When the hop is TLS but no binding was captured, extended protection cannot work on it. That
    ///         is reported once per connection through <see cref="AuthDiagnostic" /> — every further
    ///         re-authentication on the same socket would raise the identical condition.
    ///     </para>
    /// </summary>
    internal System.Security.Authentication.ExtendedProtection.ChannelBinding? ResolveOriginChannelBinding(
        SessionEventArgs args)
    {
        if (!args.HttpClient.HasConnection) return null;

        var connection = args.HttpClient.Connection;
        if (!connection.IsHttps) return null;

        if (connection.OriginChannelBinding is { } binding) return binding;

        if (!connection.ChannelBindingUnavailableReported)
        {
            connection.ChannelBindingUnavailableReported = true;

            var host = args.HttpClient.Request.Host ?? args.HttpClient.Request.Authority.GetString();
            RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.ChannelBindingUnavailable, host,
                "The origin TLS handshake exposed no endpoint channel binding, so this re-authentication " +
                "cannot carry extended protection and an origin that enforces it will reject the token. " +
                "This is expected for the managed TLS stack; disable EnableWinAuthChannelBinding to silence " +
                "the diagnostic where nothing enforces EPA/CBT.")
            {
                StatusCode = 401,
                Session = args
            });
        }

        return null;
    }

    /// <summary>
    ///     Acquires the origin token under the client's identity when a Kerberos delegation mode is
    ///     configured, writing the <c>Authorization</c> header and staging the re-request on success.
    ///     <para>
    ///         This owns the whole leg: on every path it either stages a re-request or answers with the
    ///         authentication-failure page, because a delegated handshake has its own per-session context and
    ///         must not fall through to the process-identity state machine.
    ///     </para>
    /// </summary>
    private async Task TryHandleDelegatedOriginAuthAsync(SessionEventArgs args, Request request,
        string targetName, string scheme, string? challengeToken, int maxTokenBytes)
    {
        // The caller only reaches here when KerberosDelegationMode is not None, and
        // ResolveUpstreamImpersonationProvider always yields a provider in that case.
        var provider = ResolveUpstreamImpersonationProvider()
                       ?? throw new InvalidOperationException(
                           "A Kerberos delegation mode is configured but no provider could be resolved.");

        var originHost = request.Host ?? request.Authority.GetString();
        var (_, originPort) = request.GetOriginHostPort(request.IsHttps ? 443 : 80);

        if (!provider.IsAvailable)
        {
            // Nothing to retry: the host cannot perform the configured delegation. Reporting it and
            // stopping is far clearer than emitting 401s that no client action can resolve.
            RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.DelegationUnavailable, originHost,
                $"Kerberos delegation mode '{KerberosDelegationMode}' is configured but the provider " +
                $"'{provider.GetType().Name}' reports it is unavailable on this host. Configure a custom " +
                "IUpstreamImpersonationProvider for this platform, or set KerberosDelegationMode to None.")
            {
                Scheme = scheme,
                StatusCode = 401,
                Session = args
            });

            await RewriteUnauthorizedResponse(args);
            return;
        }

        var context = new UpstreamImpersonationContext
        {
            TargetSpn = targetName,
            OriginHost = originHost,
            OriginPort = originPort,
            Scheme = scheme,
            ChannelBinding = EnableWinAuthChannelBinding ? ResolveOriginChannelBinding(args) : null,
            ClientIdentity = args.RemoteIdentity,
            ClientUpn = ClientUpnResolverFunc?.Invoke(args),
            Mode = KerberosDelegationMode,
            Session = args
        };

        byte[]? serverChallenge = null;
        if (challengeToken != null)
        {
            try
            {
                serverChallenge = Convert.FromBase64String(challengeToken);
            }
            catch (FormatException)
            {
                // A malformed challenge cannot be answered under any identity.
                await RewriteUnauthorizedResponse(args);
                return;
            }
        }

        string? token;
        try
        {
            token = await provider.AcquireAuthorizationTokenAsync(context, serverChallenge, args.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A directory denial is terminal — no further leg, credential change, or retry can succeed — so
            // the handshake stops here instead of looping on 401. Any other provider failure (unavailable
            // platform, missing S4U2Self logon, no usable identity) is reported as unavailable for the same
            // reason: retrying the same call cannot produce a token.
            if (Network.WinAuth.KerberosDelegationFailure.IsDelegationDenial(ex)
                || Network.WinAuth.KerberosDelegationFailure.LooksLikeDelegationDenialText(ex.Message))
            {
                ReportDelegationDenied(args, scheme, originHost, ex);
            }
            else
            {
                RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.DelegationUnavailable, originHost,
                    $"The delegation provider '{provider.GetType().Name}' could not produce an origin token " +
                    $"({ex.GetType().Name}: {ex.Message}). Kerberos delegation needs an authenticated " +
                    "downstream identity (constrained delegation) or a resolvable client UPN (protocol " +
                    "transition), plus a service account trusted for the origin SPN.")
                {
                    Scheme = scheme,
                    StatusCode = 401,
                    NativeStatus = Network.WinAuth.KerberosDelegationFailure.TryGetNativeStatus(ex),
                    Session = args
                });
            }

            await RewriteUnauthorizedResponse(args);
            return;
        }

        if (string.IsNullOrEmpty(token))
        {
            // A provider that produces nothing has nothing to retry with; the standard failure page is
            // what the client needs to see.
            await RewriteUnauthorizedResponse(args);
            return;
        }

        EnforceTokenSize(token, maxTokenBytes, args.HttpClient.Data);

        // The provider returns the bare token; the header carries the scheme followed by one space.
        request.Headers.SetOrAddHeaderValue(KnownHeaders.Authorization, string.Concat(scheme, " ", token));

        // Only the initial leg omits the body; a continuation replays it, exactly like the
        // process-identity path above.
        if (challengeToken == null)
        {
            if (request.HasBody) request.ContentLength = 0;
        }
        else if (request.OriginalHasBody)
        {
            request.ContentLength = request.Body.Length;
        }

        args.SetRemoteIdentity(WinAuthHandler.GetRemoteIdentity(args.HttpClient.Data) ?? args.RemoteIdentity);

        // A delegated socket carries a per-client Kerberos context on the origin hop, so it must never be
        // handed to another client: pin it and mark it authenticated, which is what keeps
        // TcpConnectionFactory.Release from pooling it.
        args.HttpClient.Connection.PinToClientConnection(args.ClientStream.Connection);

        args.ReRequest = true;
    }

    /// <summary>
    ///     Resolves the optional <see cref="WinAuthCredentialsProvider" /> result for this leg.
    /// </summary>
    private async Task<WinAuthCredentials?> ResolveWinAuthCredentialsAsync(SessionEventArgs args)
    {
        if (WinAuthCredentialsProvider == null) return null;
        return await WinAuthCredentialsProvider(args).ConfigureAwait(false);
    }

    /// <summary>
    ///     Reports a refused delegation with the native status behind it, so an operator can map it onto the
    ///     exact directory policy (missing <c>AllowedToDelegateTo</c>/RBCD, protocol-transition right,
    ///     Protected Users, and so on).
    /// </summary>
    private void ReportDelegationDenied(SessionEventArgs args, string scheme, string? originHost, Exception ex)
    {
        var nativeStatus = Network.WinAuth.KerberosDelegationFailure.TryGetNativeStatus(ex);

        RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.DelegationDenied, originHost,
            $"The directory refused to delegate the client identity to this origin under mode " +
            $"'{KerberosDelegationMode}' ({ex.GetType().Name}: {ex.Message}). Check that the service account " +
            "is trusted for delegation to the origin SPN (or that the origin grants RBCD), that protocol " +
            "transition is permitted when required, and that the client account is not in Protected Users " +
            "or flagged sensitive-and-cannot-be-delegated.")
        {
            Scheme = scheme,
            StatusCode = 401,
            NativeStatus = nativeStatus,
            Session = args
        });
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
    private static bool TryHandleUpstreamDigestChallenge(SessionEventArgs args, IExternalProxy upstreamProxy,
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