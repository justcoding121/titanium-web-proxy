using System;
using System.Net.Security;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     How the proxy obtains an origin credential for a client whose identity was authenticated at the
///     proxy, i.e. which Active Directory delegation the origin hop is allowed to use.
/// </summary>
public enum KerberosDelegationMode
{
    /// <summary>
    ///     No delegation. The origin hop authenticates as the proxy's own process identity (the historical
    ///     behavior), unless <see cref="ProxyServer.WinAuthCredentialsProvider" /> supplies credentials.
    /// </summary>
    None = 0,

    /// <summary>
    ///     Constrained delegation (S4U2Proxy / RBCD): the downstream client is authenticated with
    ///     <c>Proxy-Authorization: Negotiate</c> and the origin token is acquired by impersonating that
    ///     authenticated identity, so the origin sees the client — not the proxy. Requires a service
    ///     account whose <c>msDS-AllowedToDelegateTo</c> (or resource-based
    ///     <c>msDS-AllowedToActOnBehalfOfOtherIdentity</c>) names the origin SPN.
    /// </summary>
    ConstrainedDelegation = 1,

    /// <summary>
    ///     Protocol transition (S4U2Self + S4U2Proxy): the client is known to the proxy by name only
    ///     (mTLS certificate SAN, Basic, Bearer, or an NTLM identity), and the proxy asks the directory
    ///     for a service ticket on that client's behalf before delegating to the origin. Needs the
    ///     "Trust this user for delegation to any service" / protocol-transition right on the service
    ///     account.
    /// </summary>
    ProtocolTransition = 2
}

/// <summary>
///     Everything an <see cref="IUpstreamImpersonationProvider" /> needs to produce an origin
///     authorization token for one handshake leg.
///     <para>
///         Deliberately transport-neutral: it carries the origin SPN and channel binding the provider
///         must bind into the token, the downstream identity when one was authenticated, and the UPN when
///         only a name is known. It never carries a password.
///     </para>
/// </summary>
public sealed class UpstreamImpersonationContext
{
    /// <summary>Service principal name of the origin, e.g. <c>HTTP/intranet.contoso.com</c>.</summary>
    public string TargetSpn { get; init; } = string.Empty;

    /// <summary>Origin host the token is for, as it appeared in the request.</summary>
    public string? OriginHost { get; init; }

    /// <summary>Origin port the token is for.</summary>
    public int OriginPort { get; init; }

    /// <summary>Challenge scheme being answered: <c>Negotiate</c>, <c>NTLM</c>, or <c>Kerberos</c>.</summary>
    public string Scheme { get; init; } = "Negotiate";

    /// <summary>
    ///     Endpoint channel binding (<c>tls-server-end-point</c>) of the origin TLS hop, when the
    ///     connection is TLS and the platform exposed one. The provider must set this on the outbound
    ///     negotiation options whenever the origin enforces extended protection.
    /// </summary>
    public ChannelBinding? ChannelBinding { get; init; }

    /// <summary>
    ///     Identity the downstream client proved to the proxy, when one was negotiated. On Windows this is
    ///     normally a <see cref="WindowsIdentity" />, whose token can be impersonated.
    /// </summary>
    public IIdentity? ClientIdentity { get; init; }

    /// <summary>
    ///     Client user principal name resolved for protocol transition, when the identity alone cannot be
    ///     impersonated (a certificate SAN, Basic user, or Bearer subject).
    /// </summary>
    public string? ClientUpn { get; init; }

    /// <summary>Delegation mode the operator configured.</summary>
    public KerberosDelegationMode Mode { get; init; }

    /// <summary>Session the handshake belongs to, for diagnostics and custom policies.</summary>
    public SessionEventArgsBase? Session { get; init; }
}

/// <summary>
///     Acquires an origin <c>Authorization</c> token under an impersonated client identity. Implement this
///     to plug in a platform other than Windows (for example a GSSAPI S4U2Proxy path or a keytab-based
///     S4U2Self/S4U2Proxy implementation).
///     <para>
///         The returned value is the base64 token only; the caller prefixes the challenge scheme.
///         Returning <see langword="null" /> means "no token", which the caller reports as an
///         authentication failure rather than retrying.
///     </para>
/// </summary>
public interface IUpstreamImpersonationProvider
{
    /// <summary>
    ///     True when this provider can actually perform the configured delegation on the current host.
    ///     A provider that reports <see langword="false" /> produces a
    ///     <see cref="AuthDiagnosticKind.DelegationUnavailable" /> diagnostic instead of being called.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    ///     Produces the next origin token for <paramref name="context" />.
    /// </summary>
    /// <param name="context">Origin SPN, channel binding, and client identity for this leg.</param>
    /// <param name="serverChallenge">
    ///     Challenge token the origin sent, or <see langword="null" /> for the first leg.
    /// </param>
    /// <param name="cancellationToken">Cancellation for the exchange.</param>
    /// <returns>The base64 token, or <see langword="null" /> when no token could be produced.</returns>
    ValueTask<string?> AcquireAuthorizationTokenAsync(UpstreamImpersonationContext context,
        byte[]? serverChallenge, CancellationToken cancellationToken);
}

/// <summary>
///     Delegate-backed <see cref="IUpstreamImpersonationProvider" />: the lightweight adapter used for
///     custom platforms, tests, and hosts that already hold a client credential elsewhere.
/// </summary>
public sealed class DelegateUpstreamImpersonationProvider : IUpstreamImpersonationProvider
{
    private readonly Func<UpstreamImpersonationContext, byte[]?, CancellationToken, ValueTask<string?>> acquire;
    private readonly Func<bool>? isAvailable;

    /// <summary>
    ///     Creates a provider from an acquisition delegate.
    /// </summary>
    /// <param name="acquire">
    ///     Produces the base64 origin token. Required.
    /// </param>
    /// <param name="isAvailable">
    ///     Optional availability probe; when omitted the provider always reports available.
    /// </param>
    public DelegateUpstreamImpersonationProvider(
        Func<UpstreamImpersonationContext, byte[]?, CancellationToken, ValueTask<string?>> acquire,
        Func<bool>? isAvailable = null)
    {
        this.acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
        this.isAvailable = isAvailable;
    }

    /// <inheritdoc />
    public bool IsAvailable => isAvailable?.Invoke() ?? true;

    /// <inheritdoc />
    public ValueTask<string?> AcquireAuthorizationTokenAsync(UpstreamImpersonationContext context,
        byte[]? serverChallenge, CancellationToken cancellationToken)
    {
        return acquire(context, serverChallenge, cancellationToken);
    }
}
