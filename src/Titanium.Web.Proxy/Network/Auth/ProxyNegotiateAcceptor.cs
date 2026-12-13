using System;
using System.Net.Security;
using System.Security.Principal;
using System.Threading;

namespace Titanium.Web.Proxy.Network.Auth;

/// <summary>The outcome of one downstream Negotiate handshake leg.</summary>
internal enum ProxyNegotiateLeg
{
    /// <summary>The client is authenticated; the identity is available.</summary>
    Completed,

    /// <summary>The acceptor produced a challenge the client must answer before it can complete.</summary>
    Continue,

    /// <summary>The leg failed (bad token, rejected credential, or a provider error).</summary>
    Failed
}

/// <summary>
///     Per-connection downstream server-side negotiation state for
///     <c>Proxy-Authorization: Negotiate/NTLM/Kerberos</c>.
///     <para>
///         A connection-oriented handshake binds every leg to one client connection, so exactly one
///         acceptor exists per <see cref="Network.Tcp.TcpClientConnection.Id" />. It is disposed the moment
///         the handshake completes, fails, or the connection closes: a
///         <see cref="NegotiateAuthentication" /> instance owns a platform security context, and leaving
///         one behind leaks a provider handle for the life of the process.
///     </para>
/// </summary>
internal sealed class ProxyNegotiateAcceptor : IDisposable
{
    private readonly NegotiateAuthentication authentication;
    private int rounds;
    private int disposed;

    internal ProxyNegotiateAcceptor(NegotiateAuthenticationServerOptions options)
    {
        authentication = new NegotiateAuthentication(options);
    }

    /// <summary>Identity the client proved once the handshake completed; null until then.</summary>
    internal IIdentity? RemoteIdentity { get; private set; }

    internal int Rounds => Volatile.Read(ref rounds);

    /// <summary>
    ///     Advances the handshake with the client token and reports what the caller must do next.
    ///     <paramref name="challengeBlob" /> carries the acceptor's token for a
    ///     <see cref="ProxyNegotiateLeg.Continue" /> leg (and may be empty for the final token of a
    ///     <see cref="ProxyNegotiateLeg.Completed" /> leg that still owes the client one).
    /// </summary>
    internal ProxyNegotiateLeg Accept(ReadOnlySpan<byte> clientToken, out byte[]? challengeBlob)
    {
        challengeBlob = null;

        Interlocked.Increment(ref rounds);

        try
        {
            challengeBlob = authentication.GetOutgoingBlob(clientToken, out var statusCode);

            // Only a Completed status means the peer proved an identity. Some providers also set
            // IsAuthenticated alongside a terminal failure (an invalid token, or UnknownCredentials
            // when the acceptor cannot validate), so the status is what decides the leg.
            if (statusCode == NegotiateAuthenticationStatusCode.Completed)
            {
                CaptureIdentity();
                return ProxyNegotiateLeg.Completed;
            }

            // A non-terminal status that still carries a token is a continuation the client can answer.
            // An empty blob would leave the client with nothing to send, which is a stalled handshake
            // rather than a continuation.
            if (statusCode == NegotiateAuthenticationStatusCode.ContinueNeeded &&
                challengeBlob is { Length: > 0 })
                return ProxyNegotiateLeg.Continue;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException
                                       or System.Security.Authentication.AuthenticationException
                                       or System.ComponentModel.Win32Exception
                                       or InvalidOperationException
                                       or NotSupportedException)
        {
            // The provider or package is unavailable on this host (or rejected the token outright).
            // That is an authentication failure, not a proxy defect.
        }

        return ProxyNegotiateLeg.Failed;
    }

    private void CaptureIdentity()
    {
        try
        {
            RemoteIdentity = authentication.RemoteIdentity;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException
                                       or PlatformNotSupportedException)
        {
            // Some providers drop the context as soon as the exchange completes. Authentication still
            // succeeded; only the identity name is unavailable.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        authentication.Dispose();
    }
}
