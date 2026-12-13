using System;
using System.Net.Security;
using System.Security.Principal;

namespace Titanium.Web.Proxy.Network.WinAuth.Security;

/// <summary>
///     Status of authenticated session
/// </summary>
internal sealed class State : IDisposable
{
    /// <summary>
    ///     States during Windows Authentication
    /// </summary>
    public enum WinAuthState
    {
        Unauthorized,
        InitialToken,
        FinalToken,
        Authorized
    }

    private NegotiateAuthentication? authentication;

    /// <summary>
    ///     Current state of the authentication process
    /// </summary>
    internal WinAuthState AuthState;

    /// <summary>
    ///     Timestamp needed to calculate validity of the authenticated session
    /// </summary>
    internal DateTime LastSeen;

    /// <summary>
    ///     The negotiated client context. Null once the negotiation reached a terminal state or this
    ///     state was disposed; every challenge leg up to that point must use the same instance, because
    ///     a multi-round exchange carries per-connection context that a fresh instance cannot resume.
    /// </summary>
    internal NegotiateAuthentication? Authentication => authentication;

    /// <summary>
    ///     Identity the peer authenticated, captured eagerly because <see cref="NegotiateAuthentication" />
    ///     can no longer report it once the context is released.
    /// </summary>
    internal IIdentity? RemoteIdentity { get; private set; }

    internal State()
    {
        LastSeen = DateTime.UtcNow;
        AuthState = WinAuthState.Unauthorized;
    }

    internal void SetAuthentication(NegotiateAuthentication value)
    {
        authentication = value;
        LastSeen = DateTime.UtcNow;
    }

    /// <summary>
    ///     Records the peer identity (if one is reported) so it survives the context disposal below.
    /// </summary>
    internal void CaptureRemoteIdentity()
    {
        if (authentication == null) return;

        try
        {
            if (authentication.IsAuthenticated) RemoteIdentity = authentication.RemoteIdentity;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException
                                       or PlatformNotSupportedException)
        {
            // Some platform providers do not expose an identity (or drop the context as soon as the
            // exchange completes). Authentication itself already succeeded; the identity is optional.
        }
    }

    internal void ResetHandles()
    {
        authentication?.Dispose();
        authentication = null;
        AuthState = WinAuthState.Unauthorized;
    }

    internal void UpdatePresence()
    {
        LastSeen = DateTime.UtcNow;
    }

    /// <summary>
    ///     Releases the negotiated client context. Safe to call once the negotiation reached a terminal
    ///     state (<see cref="WinAuthState.Authorized" /> or a failed round); do not call while a multi-round
    ///     negotiation is still in progress, since the next leg needs the same context.
    /// </summary>
    public void Dispose()
    {
        authentication?.Dispose();
        authentication = null;
    }
}
