using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Network.Socks;

namespace Titanium.Web.Proxy.ProxySocket.Authentication;

/// <summary>
///     RFC 1961 GSS-API authentication (<c>0x01</c>) for the upstream SOCKS5 client, backed by
///     <see cref="NegotiateAuthentication" />.
///     <para>
///         The framing lives in <see cref="SocksGssapi" />, which the downstream acceptor also uses, so both
///         directions agree on the wire format by construction. The exchange runs as a task and reports back
///         through the APM callback the rest of this socket code already uses.
///     </para>
/// </summary>
internal sealed class AuthGssapi : AuthMethod
{
    private readonly string targetName;

    /// <summary>
    ///     Initializes a new instance of the <see cref="AuthGssapi" /> class.
    /// </summary>
    /// <param name="server">The socket connection with the SOCKS server.</param>
    /// <param name="package">Provider package, or null for <c>Negotiate</c>.</param>
    /// <param name="targetName">Service principal name to authenticate; <c>rcmd/&lt;host&gt;</c> by default.</param>
    public AuthGssapi(Socket server, string? package, string targetName) : base(server)
    {
        this.targetName = targetName;
        Package = package;
    }

    /// <summary>Package the provider is asked for. Null keeps <c>Negotiate</c>.</summary>
    public string? Package { get; }

    /// <inheritdoc />
    public override void BeginAuthenticate(HandShakeComplete callback)
    {
        CallBack = callback;
        _ = AuthenticateAsync();
    }

    private async Task AuthenticateAsync()
    {
        try
        {
            var options = new NegotiateAuthenticationClientOptions
            {
                Package = string.IsNullOrWhiteSpace(Package) ? "Negotiate" : Package!,
                TargetName = targetName,
                Credential = CredentialCache.DefaultNetworkCredentials,
                RequiredProtectionLevel = ProtectionLevel.None,
                AllowedImpersonationLevel = System.Security.Principal.TokenImpersonationLevel.Identification
            };

            // The stream does not own the socket: the handler keeps using it for the SOCKS request and the
            // tunnel afterwards.
            await using var stream = new NetworkStream(Server, ownsSocket: false);
            using var context = await SocksGssapi.AuthenticateClientAsync(stream, options, CancellationToken.None)
                .ConfigureAwait(false);

            CallBack(null);
        }
        catch (Exception ex) when (ex is ProxyException or System.Security.Authentication.AuthenticationException
                                       or PlatformNotSupportedException or NotSupportedException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception
                                       or SocketException or ObjectDisposedException or System.IO.IOException)
        {
            CallBack(ex);
        }
    }

    /// <summary>The RFC 1961 service principal name for a SOCKS server, unless a caller overrode it.</summary>
    internal static string DefaultTargetName(string host)
    {
        // An address literal is not a Kerberos name, so the provider is given the neutral local form.
        var target = IPAddress.TryParse(host, out _) ? "localhost" : host;
        return "rcmd/" + target.ToLowerInvariant();
    }
}
