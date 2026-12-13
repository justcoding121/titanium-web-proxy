using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.ProxySocket;
using Titanium.Web.Proxy.ProxySocket.Authentication;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>An established upstream SOCKS tunnel plus the endpoint the server reported.</summary>
internal sealed class SocksTunnel
{
    internal SocksTunnel(Stream stream, IPEndPoint? boundEndPoint, NegotiateAuthentication? gssapiContext)
    {
        Stream = stream;
        BoundEndPoint = boundEndPoint;
        GssapiContext = gssapiContext;
    }

    internal Stream Stream { get; }

    /// <summary>The <c>BND.ADDR</c>/<c>BND.PORT</c> the server replied with, when it sent one.</summary>
    internal IPEndPoint? BoundEndPoint { get; }

    /// <summary>
    ///     The GSS-API context a RFC 1961 greeting produced, or null when another method authenticated.
    ///     Ownership passes to the caller, which disposes it with the tunnel.
    /// </summary>
    internal NegotiateAuthentication? GssapiContext { get; }
}

/// <summary>
///     Upstream SOCKS client that speaks the same protocols as the downstream listener: RFC 1928 CONNECT,
///     BIND, and UDP ASSOCIATE, RFC 1929 username/password, SOCKS4/SOCKS4a, and RFC 1961 GSS-API.
///     <para>
///         It works on an already-connected <see cref="Stream" />, so the same code drives a direct
///         connection, a tunnel that another hop established (SOCKS or HTTP <c>CONNECT</c> chaining), or a
///         test's in-memory stream.
///     </para>
/// </summary>
internal static class SocksUpstreamClient
{
    /// <summary>CONNECTs to <paramref name="host" />:<paramref name="port" /> through the SOCKS server.</summary>
    internal static Task<SocksTunnel> ConnectAsync(Stream stream, IExternalProxy proxy, string host, int port,
        CancellationToken cancellationToken)
    {
        return NegotiateAsync(stream, proxy, SocksCommand.Connect, host, port, cancellationToken);
    }

    /// <summary>
    ///     Runs one upstream SOCKS request. The returned tunnel carries the bound endpoint the server named,
    ///     which BIND and UDP ASSOCIATE callers need; the stream is the one to relay on.
    /// </summary>
    internal static async Task<SocksTunnel> NegotiateAsync(Stream stream, IExternalProxy proxy, byte command,
        string host, int port, CancellationToken cancellationToken)
    {
        if (proxy.ProxyType == ExternalProxyType.Socks4)
        {
            var userId = proxy.UserName ?? string.Empty;
            if (Encoding.ASCII.GetByteCount(userId) > 255)
                throw new ProxyException("SOCKS4 USERID exceeds the 255-octet field.");

            await stream.WriteAsync(SocksFrames.BuildSocks4Request(command, host, port, userId), cancellationToken)
                .ConfigureAwait(false);
            var (ok, code, bound) = await SocksFrames.ReadSocks4ReplyAsync(stream, cancellationToken)
                .ConfigureAwait(false);
            if (!ok) throw new ProxyException("SOCKS4 server closed the connection before replying.");
            if (code != SocksReplies.Socks4Granted)
                throw new ProxyException($"SOCKS4 request rejected with reply code {code}.");

            return new SocksTunnel(stream, bound, null);
        }

        var context = await GreetSocks5Async(stream, proxy, cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(SocksFrames.BuildSocks5Request(command, host, port), cancellationToken)
                .ConfigureAwait(false);
            var (ok, code, bound) = await SocksFrames.ReadSocks5ReplyAsync(stream, cancellationToken)
                .ConfigureAwait(false);
            if (!ok) throw new ProxyException("SOCKS5 server closed the connection before replying.");
            if (code != Socks5Reply.Succeeded)
                throw new ProxyException(code);

            return new SocksTunnel(stream, bound, context);
        }
        catch
        {
            context?.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Performs the RFC 1928 §3 greeting and the selected subnegotiation. Returns the GSS-API context when
    ///     one authenticated, so the caller owns its lifetime.
    /// </summary>
    private static async Task<NegotiateAuthentication?> GreetSocks5Async(Stream stream, IExternalProxy proxy,
        CancellationToken cancellationToken)
    {
        var useGssapi = proxy.UseDefaultCredentials;
        var userName = proxy.UserName ?? string.Empty;
        var password = proxy.Password ?? string.Empty;
        var useCredentials = !useGssapi && (userName.Length > 0 || password.Length > 0);

        // Offer only what can actually be completed: offering no-authentication beside credentials lets a
        // server skip them, and offering credentials that are missing fails later with a confusing reply.
        var methods = new List<byte>(3);
        if (useGssapi) methods.Add(Socks5AuthMethod.Gssapi);
        if (useCredentials) methods.Add(Socks5AuthMethod.UserPassword);
        if (methods.Count == 0) methods.Add(Socks5AuthMethod.None);

        var greeting = new byte[2 + methods.Count];
        greeting[0] = 5;
        greeting[1] = (byte)methods.Count;
        methods.CopyTo(greeting, 2);
        await stream.WriteAsync(greeting, cancellationToken).ConfigureAwait(false);

        var reply = new byte[2];
        if (!await SocksIo.ReadExactAsync(stream, reply, 0, 2, cancellationToken).ConfigureAwait(false))
            throw new ProxyException("SOCKS5 server closed the connection during the greeting.");
        if (reply[0] != 5) throw new ProxyException("SOCKS5 method reply has an unexpected version.");

        var selected = reply[1];
        if (selected == 0xFF)
            throw new ProxyException("SOCKS5 server accepted none of the offered authentication methods.");

        if (!methods.Contains(selected))
            throw new ProxyException($"SOCKS5 server selected authentication method 0x{selected:X2}, which was not offered.");

        switch (selected)
        {
            case Socks5AuthMethod.None:
                return null;
            case Socks5AuthMethod.UserPassword:
                await AuthenticateUserPasswordAsync(stream, userName, password, cancellationToken)
                    .ConfigureAwait(false);
                return null;
            case Socks5AuthMethod.Gssapi:
                return await AuthenticateGssapiAsync(stream, proxy, cancellationToken).ConfigureAwait(false);
            default:
                throw new ProxyException($"SOCKS5 server selected unsupported method 0x{selected:X2}.");
        }
    }

    private static async Task AuthenticateUserPasswordAsync(Stream stream, string userName, string password,
        CancellationToken cancellationToken)
    {
        var userBytes = Encoding.UTF8.GetBytes(userName);
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        if (userBytes.Length > 255 || passwordBytes.Length > 255)
            throw new ProxyException("SOCKS5 username/password exceeds the RFC 1929 255-octet field.");

        var frame = new byte[3 + userBytes.Length + passwordBytes.Length];
        frame[0] = 1;
        frame[1] = (byte)userBytes.Length;
        userBytes.CopyTo(frame, 2);
        frame[2 + userBytes.Length] = (byte)passwordBytes.Length;
        passwordBytes.CopyTo(frame, 3 + userBytes.Length);
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);

        var reply = new byte[2];
        if (!await SocksIo.ReadExactAsync(stream, reply, 0, 2, cancellationToken).ConfigureAwait(false))
            throw new ProxyException("SOCKS5 server closed the connection during authentication.");
        if (reply[0] != 1) throw new ProxyException("SOCKS5 authentication reply has an unexpected version.");
        if (reply[1] != 0) throw new ProxyException("SOCKS5 username/password combination not accepted.");
    }

    private static Task<NegotiateAuthentication?> AuthenticateGssapiAsync(Stream stream, IExternalProxy proxy,
        CancellationToken cancellationToken)
    {
        var targetName = string.IsNullOrWhiteSpace(proxy.TargetSpn)
            ? AuthGssapi.DefaultTargetName(proxy.HostName)
            : proxy.TargetSpn!;

        var options = new NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = targetName,
            Credential = CredentialCache.DefaultNetworkCredentials,
            RequiredProtectionLevel = ProtectionLevel.None,
            AllowedImpersonationLevel = System.Security.Principal.TokenImpersonationLevel.Identification
        };

        return SocksGssapi.AuthenticateClientAsync(stream, options, cancellationToken)!;
    }

    /// <summary>
    ///     Opens a control connection to the SOCKS server, runs UDP ASSOCIATE, and returns a helper bound to
    ///     the datagram relay the server named. The control connection's lifetime is the associate's lifetime.
    /// </summary>
    internal static async Task<Socks5UdpAssociateClient> UdpAssociateAsync(Socket controlSocket, Stream stream,
        IExternalProxy proxy, IPEndPoint clientUdpEndPoint, CancellationToken cancellationToken)
    {
        var tunnel = await NegotiateAsync(stream, proxy, SocksCommand.UdpAssociate,
            clientUdpEndPoint.Address.ToString(), clientUdpEndPoint.Port, cancellationToken).ConfigureAwait(false);

        var relay = tunnel.BoundEndPoint
                    ?? throw new ProxyException("SOCKS5 UDP ASSOCIATE did not return a relay endpoint.");

        return new Socks5UdpAssociateClient(controlSocket, stream, relay);
    }

    /// <summary>
    ///     Opens a BIND request through a SOCKS server on an already-connected stream and waits for the
    ///     server's second reply, which names the peer that connected.
    /// </summary>
    internal static async Task<SocksTunnel> BindAsync(Stream stream, IExternalProxy proxy, string host, int port,
        CancellationToken cancellationToken)
    {
        var tunnel = await NegotiateAsync(stream, proxy, SocksCommand.Bind, host, port, cancellationToken)
            .ConfigureAwait(false);

        // Both protocols answer a BIND twice: the first reply grants the request and names the port the
        // server listens on, the second arrives once the expected peer has connected.
        if (proxy.ProxyType == ExternalProxyType.Socks4)
        {
            var (ok, code, peer) = await SocksFrames.ReadSocks4ReplyAsync(stream, cancellationToken)
                .ConfigureAwait(false);
            if (!ok || code != SocksReplies.Socks4Granted)
            {
                tunnel.GssapiContext?.Dispose();
                throw new ProxyException("SOCKS4 BIND was not granted.");
            }

            return new SocksTunnel(stream, peer ?? tunnel.BoundEndPoint, tunnel.GssapiContext);
        }

        var (replyOk, replyCode, second) = await SocksFrames.ReadSocks5ReplyAsync(stream, cancellationToken)
            .ConfigureAwait(false);
        if (!replyOk || replyCode != Socks5Reply.Succeeded)
        {
            tunnel.GssapiContext?.Dispose();
            throw new ProxyException(replyCode);
        }

        return new SocksTunnel(stream, second ?? tunnel.BoundEndPoint, tunnel.GssapiContext);
    }
}
