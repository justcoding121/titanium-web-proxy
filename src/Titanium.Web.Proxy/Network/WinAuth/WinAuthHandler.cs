using System;
using System.Net;
using System.Net.Security;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Principal;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.WinAuth.Security;

namespace Titanium.Web.Proxy.Network.WinAuth;

/// <summary>
///     A handler for NTLM/Kerberos challenge response, used for both origin 401 (<c>Authorization</c>)
///     and upstream proxy 407 (<c>Proxy-Authorization</c>) authentication.
///     <para>
///         Backed by <see cref="NegotiateAuthentication" />, so the same code runs on Windows (SSPI),
///         Linux (GSSAPI), and macOS (GSS.framework). Credentials come from
///         <see cref="ProxyServer.WinAuthCredentialsProvider" /> when it is configured, and otherwise
///         from the process/logon identity.
///     </para>
/// </summary>
internal static class WinAuthHandler
{
    /// <summary>
    ///     Get the initial client token for a server 401 challenge.
    ///     When <paramref name="credentials" /> is null, the process identity is used.
    /// </summary>
    /// <returns>The token prefixed with a space, ready to concatenate after the scheme name.</returns>
    internal static string GetInitialAuthToken(string serverHostname, string authScheme, InternalDataStore data,
        WinAuthCredentials? credentials = null, ChannelBinding? channelBinding = null)
    {
        var tokenBytes = WinAuthEndPoint.AcquireInitialSecurityToken(serverHostname, authScheme, data,
            ToNetworkCredential(credentials), channelBinding);

        if (tokenBytes == null)
            throw new InvalidOperationException("Failed to acquire the initial authentication token.");

        return string.Concat(" ", Convert.ToBase64String(tokenBytes));
    }

    /// <summary>
    ///     Get the final token given the server challenge token.
    /// </summary>
    internal static string GetFinalAuthToken(string serverHostname, string serverToken, InternalDataStore data)
    {
        var tokenBytes = WinAuthEndPoint.AcquireFinalSecurityToken(ToToken(serverToken), data);
        if (tokenBytes == null)
            throw new InvalidOperationException("Failed to acquire the final authentication token.");

        return string.Concat(" ", Convert.ToBase64String(tokenBytes));
    }

    /// <summary>
    ///     Get the initial authentication token for an upstream proxy 407 challenge.
    /// </summary>
    internal static string GetInitialProxyAuthToken(string proxyHostname, string authScheme,
        InternalDataStore data, WinAuthCredentials? credentials = null, ChannelBinding? channelBinding = null)
    {
        var tokenBytes = WinAuthEndPoint.AcquireInitialSecurityToken(proxyHostname, authScheme, data,
            ToNetworkCredential(credentials), channelBinding);

        if (tokenBytes == null)
            throw new InvalidOperationException("Failed to acquire the initial proxy authentication token.");

        return string.Concat(" ", Convert.ToBase64String(tokenBytes));
    }

    /// <summary>
    ///     Get the response token for an upstream proxy challenge.
    /// </summary>
    internal static string GetFinalProxyAuthToken(string proxyHostname, string serverToken,
        InternalDataStore data)
    {
        var tokenBytes = WinAuthEndPoint.AcquireFinalSecurityToken(ToToken(serverToken), data);
        if (tokenBytes == null)
            throw new InvalidOperationException("Failed to acquire the final proxy authentication token.");

        return string.Concat(" ", Convert.ToBase64String(tokenBytes));
    }

    /// <summary>
    ///     Maps the public credential model onto <see cref="NetworkCredential" />. An empty domain becomes
    ///     <see langword="null" /> so the platform provider uses the local/default realm instead of a
    ///     literal empty domain.
    /// </summary>
    internal static NetworkCredential? ToNetworkCredential(WinAuthCredentials? credentials)
    {
        if (credentials == null) return null;

        return new NetworkCredential(credentials.UserName, credentials.Password,
            string.IsNullOrEmpty(credentials.Domain) ? null : credentials.Domain);
    }

    private static byte[] ToToken(string serverToken)
    {
        try
        {
            return Convert.FromBase64String(serverToken);
        }
        catch (FormatException ex)
        {
            throw new FormatException("The peer authentication challenge token is not valid base64.", ex);
        }
    }

    /// <summary>
    ///     Resolves the identity the peer authenticated for this session, if the platform reported one.
    /// </summary>
    internal static IIdentity? GetRemoteIdentity(InternalDataStore data)
    {
        return WinAuthEndPoint.GetRemoteIdentity(data);
    }

    /// <summary>
    ///     Releases any stored negotiation context. Called when a session ends or a handshake restarts so
    ///     the platform provider never keeps a handle for a session that can no longer use it.
    /// </summary>
    internal static void ReleaseState(InternalDataStore data)
    {
        WinAuthEndPoint.ResetAuthState(data);
    }
}
