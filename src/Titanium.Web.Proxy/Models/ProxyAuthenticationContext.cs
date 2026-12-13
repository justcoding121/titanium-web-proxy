using System.Security.Principal;

namespace Titanium.Web.Proxy.Models;

public enum ProxyAuthenticationResult
{
    /// <summary>
    ///     Indicates the authentication request was successful
    /// </summary>
    Success,

    /// <summary>
    ///     Indicates the authentication request failed
    /// </summary>
    Failure,

    /// <summary>
    ///     Indicates that this stage of the authentication request succeeded
    ///     And a second pass of the handshake needs to occur
    /// </summary>
    ContinuationNeeded
}

/// <summary>
///     A context container for authentication flows
/// </summary>
public class ProxyAuthenticationContext
{
    /// <summary>
    ///     The result of the current authentication request
    /// </summary>
    public ProxyAuthenticationResult Result { get; set; }

    /// <summary>
    ///     An optional continuation token to return to the caller if set
    /// </summary>
    public string? Continuation { get; set; }

    /// <summary>
    ///     The authenticated caller identity, when the scheme produced one (Negotiate/NTLM/Kerberos).
    ///     Populated by the built-in acceptor and by a <c>ProxySchemeAuthenticateFunc</c> implementation
    ///     that negotiated one; <see langword="null" /> for password schemes.
    ///     <para>
    ///         Exposed on the session as <see cref="EventArguments.SessionEventArgsBase.RemoteIdentity" />
    ///         once authentication succeeds, which is what a delegation policy in Phase 3 keys off.
    ///     </para>
    /// </summary>
    public IIdentity? RemoteIdentity { get; set; }

    /// <summary>
    ///     When true, the previous challenge's nonce was valid but expired, so the 407 should carry
    ///     <c>stale=true</c> and the client can retry without prompting the user again.
    /// </summary>
    public bool StaleNonce { get; set; }

    public static ProxyAuthenticationContext Failed()
    {
        return new ProxyAuthenticationContext
        {
            Result = ProxyAuthenticationResult.Failure,
            Continuation = null
        };
    }

    public static ProxyAuthenticationContext Succeeded()
    {
        return new ProxyAuthenticationContext
        {
            Result = ProxyAuthenticationResult.Success,
            Continuation = null
        };
    }

    /// <summary>
    ///     A successful result that also carries the identity the scheme authenticated.
    /// </summary>
    public static ProxyAuthenticationContext Succeeded(IIdentity identity)
    {
        return new ProxyAuthenticationContext
        {
            Result = ProxyAuthenticationResult.Success,
            Continuation = null,
            RemoteIdentity = identity
        };
    }

    /// <summary>
    ///     A continuation result: <paramref name="continuation" /> is written verbatim as the
    ///     <c>Proxy-Authenticate</c> value for the 407, so the client can send its next leg.
    /// </summary>
    public static ProxyAuthenticationContext NeedContinuation(string continuation)
    {
        return new ProxyAuthenticationContext
        {
            Result = ProxyAuthenticationResult.ContinuationNeeded,
            Continuation = continuation
        };
    }
}