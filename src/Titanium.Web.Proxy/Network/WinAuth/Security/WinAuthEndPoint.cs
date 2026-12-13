using System;
using System.Net;
using System.Net.Security;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Principal;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.WinAuth.Security;

/// <summary>
///     Outbound NTLM / Negotiate / Kerberos client negotiation.
///     <para>
///         Implemented on <see cref="NegotiateAuthentication" />, which binds to the platform provider:
///         SSPI on Windows, GSSAPI on Linux, and GSS.framework on macOS. The previous implementation
///         called <c>secur32.dll</c> directly and therefore only worked on Windows.
///     </para>
/// </summary>
internal static class WinAuthEndPoint
{
    private const string AuthStateKey = "AuthState";

    /// <summary>The <c>Negotiate</c> package name accepted by <see cref="NegotiateAuthenticationClientOptions.Package" />.</summary>
    internal const string NegotiatePackage = "Negotiate";

    /// <summary>
    ///     Acquire the initial client token to send.
    /// </summary>
    /// <param name="targetName">
    ///     Service principal name of the peer, e.g. <c>HTTP/example.com</c>. Kerberos requires the
    ///     service-class form; NTLM ignores it.
    /// </param>
    /// <param name="authScheme">Package named by the challenge: <c>Negotiate</c>, <c>NTLM</c>, or <c>Kerberos</c>.</param>
    /// <param name="data">Per-session data store that keeps the negotiated context between legs.</param>
    /// <param name="credential">Optional explicit credentials; null uses the process/logon identity.</param>
    /// <param name="channelBinding">
    ///     Optional RFC 5929 channel binding, needed for extended protection (EPA/CBT) on a TLS hop.
    /// </param>
    /// <param name="allowedImpersonationLevel">Impersonation level requested from the peer.</param>
    internal static byte[]? AcquireInitialSecurityToken(string targetName, string authScheme,
        InternalDataStore data, NetworkCredential? credential = null, ChannelBinding? channelBinding = null,
        TokenImpersonationLevel allowedImpersonationLevel = TokenImpersonationLevel.Identification)
    {
        // A credential object without a user name cannot be negotiated (the platform providers reject
        // it with an unhelpful null dereference). Treat it as unavailable, which the caller reports as
        // a clean authentication failure.
        if (credential is { UserName.Length: 0 }) return null;

        // A previous context cannot be resumed for a fresh challenge; releasing it here is what keeps
        // a re-challenged connection (or an abandoned handshake) from leaking a negotiation handle.
        ResetAuthState(data);

        var state = new State();

        try
        {
            var authentication = CreateClient(targetName, authScheme, credential, channelBinding,
                allowedImpersonationLevel);

            state.SetAuthentication(authentication);

            var token = authentication.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out var statusCode);
            if (!IsUsableStatus(authentication, statusCode) || token == null || token.Length == 0)
            {
                state.Dispose();
                return null;
            }

            state.AuthState = authentication.IsAuthenticated
                ? State.WinAuthState.FinalToken
                : State.WinAuthState.InitialToken;
            state.UpdatePresence();
            data[AuthStateKey] = state;

            return token;
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            // No usable provider, package, or credential on this platform. The caller turns a null
            // token into a clear authentication failure instead of an unhandled exception.
            state.Dispose();
            return null;
        }
    }

    /// <summary>
    ///     Acquire the next token from a peer challenge, continuing the stored context.
    /// </summary>
    internal static byte[]? AcquireFinalSecurityToken(byte[] serverChallenge, InternalDataStore data)
    {
        if (!data.TryGetValueAs(AuthStateKey, out State? state))
            throw new InvalidOperationException(
                "No authentication context is stored for this session.");

        var authentication = state!.Authentication
                             ?? throw new InvalidOperationException(
                                 "No authentication context is stored for this session.");

        try
        {
            state.UpdatePresence();

            var token = authentication.GetOutgoingBlob(serverChallenge, out var statusCode);

            // Completed means the peer accepted the last token; ContinueNeeded means a multi-leg
            // Negotiate handshake wants another round. Anything else is a failed negotiation.
            if (!IsUsableStatus(authentication, statusCode))
            {
                state.Dispose();
                return null;
            }

            state.AuthState = authentication.IsAuthenticated
                ? State.WinAuthState.Authorized
                : State.WinAuthState.FinalToken;

            if (state.AuthState == State.WinAuthState.Authorized)
            {
                // Authorized is terminal for this flow, so record the identity and release the context
                // now rather than waiting for the session to be collected.
                state.CaptureRemoteIdentity();
                state.Dispose();
            }

            return token;
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            state.Dispose();
            return null;
        }
    }

    /// <summary>
    ///     Creates the client negotiation object. Separated out so tests can assert the resulting
    ///     <see cref="NegotiateAuthentication" /> shape without starting a handshake.
    /// </summary>
    internal static NegotiateAuthentication CreateClient(string targetName, string authScheme,
        NetworkCredential? credential, ChannelBinding? channelBinding,
        TokenImpersonationLevel allowedImpersonationLevel)
    {
        return new NegotiateAuthentication(CreateClientOptions(targetName, authScheme, credential, channelBinding,
            allowedImpersonationLevel));
    }

    /// <summary>
    ///     Builds the client options for one negotiation leg. Separated from
    ///     <see cref="CreateClient" /> so the extended-protection binding (and every other option) can be
    ///     asserted directly, which <see cref="NegotiateAuthentication" /> itself does not expose.
    /// </summary>
    internal static NegotiateAuthenticationClientOptions CreateClientOptions(string targetName, string authScheme,
        NetworkCredential? credential, ChannelBinding? channelBinding,
        TokenImpersonationLevel allowedImpersonationLevel)
    {
        var options = new NegotiateAuthenticationClientOptions
        {
            Package = NormalizePackage(authScheme),
            TargetName = targetName,
            AllowedImpersonationLevel = allowedImpersonationLevel
        };

        // Null means "use the process/logon identity", which is the platform default; assigning only
        // when a credential was supplied keeps the annotation honest without an allocation.
        if (credential != null) options.Credential = credential;

        if (channelBinding != null) options.Binding = channelBinding;

        return options;
    }

    /// <summary>
    ///     Maps a challenge scheme to a <see cref="NegotiateAuthenticationClientOptions.Package" /> name.
    ///     An unknown scheme falls back to <c>Negotiate</c>; <see cref="NegotiateAuthentication" /> then
    ///     reports the package as unsupported instead of the proxy guessing a package.
    /// </summary>
    internal static string NormalizePackage(string? authScheme)
    {
        if (string.IsNullOrWhiteSpace(authScheme)) return NegotiatePackage;

        var trimmed = authScheme.Trim();
        if (trimmed.Equals("NTLM", StringComparison.OrdinalIgnoreCase)) return "NTLM";
        if (trimmed.Equals("Kerberos", StringComparison.OrdinalIgnoreCase)) return "Kerberos";
        if (trimmed.Equals(NegotiatePackage, StringComparison.OrdinalIgnoreCase)) return NegotiatePackage;

        return NegotiatePackage;
    }

    /// <summary>
    ///     True when the returned status still leaves the negotiation alive. A completed or continued
    ///     exchange both carry a usable token; a terminal failure status never does.
    ///     <para>
    ///         <see cref="NegotiateAuthenticationStatusCode.UnknownCredentials" /> is deliberately accepted:
    ///         several platform providers report it alongside <see cref="NegotiateAuthentication.IsAuthenticated" />
    ///         being true once a token has been accepted, so the authoritative signal is that property,
    ///         not the status alone.
    ///     </para>
    /// </summary>
    private static bool IsUsableStatus(NegotiateAuthentication authentication,
        NegotiateAuthenticationStatusCode statusCode)
    {
        return statusCode is NegotiateAuthenticationStatusCode.Completed
                or NegotiateAuthenticationStatusCode.ContinueNeeded
            || authentication.IsAuthenticated;
    }

    /// <summary>
    ///     True for the failure modes that mean "this platform/credential cannot negotiate" rather than
    ///     a protocol defect: an absent provider, a package the provider does not implement, or
    ///     credentials the local logon cannot supply.
    /// </summary>
    private static bool IsUnavailable(Exception ex)
    {
        return ex is PlatformNotSupportedException
            or System.Security.Authentication.AuthenticationException
            or System.ComponentModel.Win32Exception
            or NotSupportedException;
    }

    /// <summary>
    ///     Validates that the current WinAuth state of the connection matches the expectation, used to
    ///     detect failed authentication.
    /// </summary>
    internal static bool ValidateWinAuthState(InternalDataStore data, State.WinAuthState expectedAuthState)
    {
        var stateExists = data.TryGetValueAs(AuthStateKey, out State? state);

        if (expectedAuthState == State.WinAuthState.Unauthorized)
            return !stateExists ||
                   state!.AuthState == State.WinAuthState.Unauthorized ||
                   state.AuthState ==
                   State.WinAuthState.Authorized; // Server may require re-authentication on an open connection

        if (expectedAuthState == State.WinAuthState.InitialToken)
            return stateExists &&
                   (state!.AuthState == State.WinAuthState.InitialToken ||
                    state.AuthState ==
                    State.WinAuthState.Authorized); // Server may require re-authentication on an open connection

        if (expectedAuthState == State.WinAuthState.FinalToken)
            return stateExists &&
                   (state!.AuthState == State.WinAuthState.FinalToken ||
                    state.AuthState == State.WinAuthState.Authorized);

        throw new NotSupportedException("Unsupported validation of WinAuthState");
    }

    /// <summary>
    ///     Validates the stored WinAuth state for a subsequent challenge leg (the <c>&gt;2</c> round
    ///     Negotiate continuation). Unlike <see cref="ValidateWinAuthState" />'s
    ///     <see cref="State.WinAuthState.InitialToken" /> expectation this also accepts
    ///     <see cref="State.WinAuthState.FinalToken" />, which is exactly the state a multi-leg
    ///     Negotiate leaves behind after its second round: the next challenge is a further
    ///     continuation of the same context, not a fresh start.
    /// </summary>
    internal static bool ValidateContinuationState(InternalDataStore data, State.WinAuthState expectedAuthState)
    {
        if (ValidateWinAuthState(data, expectedAuthState)) return true;

        if (expectedAuthState != State.WinAuthState.InitialToken) return false;

        return data.TryGetValueAs(AuthStateKey, out State? state) &&
               state!.AuthState == State.WinAuthState.FinalToken;
    }

    /// <summary>
    ///     Discards the stored negotiation state so the next challenge leg starts a fresh initial-token
    ///     exchange, releasing the outstanding context. Used when the socket a context was negotiated on
    ///     is gone (for example an upstream proxy answered 407 with <c>Connection: close</c>): that
    ///     context can never complete, and reusing it on the replacement socket would fail the handshake.
    /// </summary>
    internal static void ResetAuthState(InternalDataStore data)
    {
        if (!data.TryGetValueAs(AuthStateKey, out State? state)) return;

        state!.Dispose();
        data.Remove(AuthStateKey);
    }

    /// <summary>
    ///     Set the AuthState to authorized and update the connection state lifetime.
    /// </summary>
    internal static void AuthenticatedResponse(InternalDataStore data)
    {
        if (!data.TryGetValueAs(AuthStateKey, out State? state)) return;

        state!.AuthState = State.WinAuthState.Authorized;
        state.CaptureRemoteIdentity();
        state.UpdatePresence();
    }

    /// <summary>The identity the peer authenticated for this session, when one was reported.</summary>
    internal static IIdentity? GetRemoteIdentity(InternalDataStore data)
    {
        return data.TryGetValueAs(AuthStateKey, out State? state) ? state!.RemoteIdentity : null;
    }
}
