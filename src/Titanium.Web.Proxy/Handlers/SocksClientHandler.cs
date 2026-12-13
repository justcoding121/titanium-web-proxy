using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.Network.Socks;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>RFC 1928 §4 encodes a domain-name target length in a single octet.</summary>
    internal const int MaxSocksDomainLength = 255;

    /// <summary>SOCKS4 has no length field for USERID, so the reader caps it at the same octet bound.</summary>
    internal const int MaxSocksUserIdLength = 255;

    /// <summary>
    ///     Handles an inbound SOCKS4/SOCKS4a/SOCKS5 client on a <see cref="SocksProxyEndPoint" />.
    ///     The greeting, authentication, and request are read under the endpoint's handshake timeout; the
    ///     relay that follows is not bounded by it.
    /// </summary>
    /// <param name="endPoint">The SOCKS endpoint.</param>
    /// <param name="clientConnection">The client connection.</param>
    private async Task HandleClient(SocksProxyEndPoint endPoint, TcpClientConnection clientConnection)
    {
        var cancellationTokenSource = RentSessionCancellation();
        var cancellationToken = cancellationTokenSource.Token;
        RegisterSessionCancellation(cancellationTokenSource);

        // The accept thread arms a zero-byte receive so the handshake can start early. A client that never
        // sends anything must still be released, so the wait for that pending receive is itself inside the
        // handshake deadline - awaiting it unbounded would let a silent peer hold the listener forever.
        var timeout = endPoint.EffectiveHandshakeTimeout;
        var stream = clientConnection.GetStream();

        SocksRequest? request;
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            handshake.CancelAfter(timeout);
            try
            {
                await AwaitPendingClientHelloAsync(clientConnection).AsTask().WaitAsync(timeout, cancellationToken)
                    .ConfigureAwait(false);
                request = await TryReadSocksRequestAsync(endPoint, clientConnection, stream, handshake.Token)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                request = null;
            }
        }

        if (request is null)
        {
            ReturnSessionCancellation(cancellationTokenSource);
            return;
        }

        if (request.Kind == SocksRequestKind.Connect)
        {
            // Ownership of the session token source passes to the shared interception pipeline, which
            // returns it to the pool when the session ends.
            await HandleClient(endPoint, clientConnection, request.Port, cancellationTokenSource,
                cancellationToken, request.Host).ConfigureAwait(false);
            return;
        }

        try
        {
            switch (request.Kind)
            {
                case SocksRequestKind.Bind:
                    await RunSocksBindAsync(endPoint, clientConnection, stream, request, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case SocksRequestKind.UdpAssociate:
                    await RunSocks5UdpAssociateAsync(stream, clientConnection, request.ExpectedPeer, endPoint,
                        cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            ReturnSessionCancellation(cancellationTokenSource);
        }
    }

    /// <summary>
    ///     Reads the greeting, performs authentication, and reads the request. Returns null when the client
    ///     left, spoke something other than SOCKS4/SOCKS5, or was rejected - in which case the matching
    ///     protocol error reply has already been written.
    /// </summary>
    private async Task<SocksRequest?> TryReadSocksRequestAsync(SocksProxyEndPoint endPoint,
        TcpClientConnection clientConnection, Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            var version = await SocksIo.ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
            return version switch
            {
                4 => await ReadSocks4RequestAsync(endPoint, stream, cancellationToken).ConfigureAwait(false),
                5 => await ReadSocks5RequestAsync(endPoint, clientConnection, stream, cancellationToken)
                    .ConfigureAwait(false),
                _ => null
            };
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
                                       or ObjectDisposedException)
        {
            // Handshake timeout, peer reset, or a closed stream: nothing to answer.
            return null;
        }
    }

    /// <summary>Reads a SOCKS4/SOCKS4a request, including the capped USERID and 4a domain fields.</summary>
    private async Task<SocksRequest?> ReadSocks4RequestAsync(SocksProxyEndPoint endPoint, Stream stream,
        CancellationToken cancellationToken)
    {
        // Fixed header after VN: CD(1) DSTPORT(2) DSTIP(4).
        var header = new byte[7];
        if (!await SocksIo.ReadExactAsync(stream, header, 0, header.Length, cancellationToken)
                .ConfigureAwait(false))
            return null;

        var command = header[0];
        var port = (header[1] << 8) | header[2];
        var address = new IPAddress(header.AsSpan(3, 4));

        // SOCKS4 has no password authentication, so an endpoint that requires credentials cannot grant it.
        if (HasSocksAuthenticator(endPoint))
        {
            await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        var (userIdOk, _) = await SocksIo.ReadNullTerminatedAsync(stream, MaxSocksUserIdLength, cancellationToken)
            .ConfigureAwait(false);
        if (!userIdOk)
        {
            await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        if (command is not (1 or 2))
        {
            await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        string host;
        if (IsSocks4aAddress(address))
        {
            // SOCKS4a: the client cannot resolve the name, so the domain follows the USERID NUL.
            var (domainOk, domain) = await SocksIo
                .ReadNullTerminatedAsync(stream, MaxSocksDomainLength, cancellationToken).ConfigureAwait(false);
            if (!domainOk || domain.Length == 0)
            {
                await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
                    .ConfigureAwait(false);
                return null;
            }

            host = domain;
        }
        else
        {
            host = address.ToString();
        }

        if (port == 0 && command == 1)
        {
            await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        if (command == 2)
        {
            // BIND replies carry the bound port, so they are written by the relay once it is listening.
            return SocksRequest.Bind(4, host, port, IsSocks4aAddress(address) ? null : address);
        }

        if (endPoint.VerifyConnectBeforeReply)
        {
            var failure = await VerifySocksTargetAsync(host, port, cancellationToken).ConfigureAwait(false);
            if (failure != Socks5Reply.Succeeded)
            {
                await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
                    .ConfigureAwait(false);
                return null;
            }
        }

        await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Granted,
            IsSocks4aAddress(address) ? null : new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
        return SocksRequest.Connect(4, host, port);
    }

    /// <summary>SOCKS4a is signalled by <c>0.0.0.x</c> with a non-zero fourth octet.</summary>
    internal static bool IsSocks4aAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] != 0;
    }

    /// <summary>Reads the SOCKS5 greeting, authenticates, and reads the request.</summary>
    private async Task<SocksRequest?> ReadSocks5RequestAsync(SocksProxyEndPoint endPoint,
        TcpClientConnection clientConnection, Stream stream, CancellationToken cancellationToken)
    {
        var selectedMethod = await NegotiateSocks5MethodAsync(endPoint, stream, cancellationToken)
            .ConfigureAwait(false);
        if (selectedMethod is null) return null;

        if (selectedMethod == Socks5AuthMethod.UserPassword &&
            !await AuthenticateSocks5UserPasswordAsync(endPoint, clientConnection, stream, cancellationToken)
                .ConfigureAwait(false))
            return null;

        if (selectedMethod == Socks5AuthMethod.Gssapi &&
            !await AuthenticateSocks5GssapiAsync(endPoint, clientConnection, stream, cancellationToken)
                .ConfigureAwait(false))
            return null;

        return await ReadSocks5RequestFrameAsync(endPoint, stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Selects the RFC 1928 §3 authentication method, or writes <c>0xFF</c> and returns null.</summary>
    private async Task<byte?> NegotiateSocks5MethodAsync(SocksProxyEndPoint endPoint, Stream stream,
        CancellationToken cancellationToken)
    {
        var countByte = await SocksIo.ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
        if (countByte is null or 0)
        {
            await WriteSocks5MethodAsync(stream, 0xFF, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var methods = new byte[countByte.Value];
        if (!await SocksIo.ReadExactAsync(stream, methods, 0, methods.Length, cancellationToken)
                .ConfigureAwait(false))
            return null;

        var requiresCredentials = HasSocksAuthenticator(endPoint);
        var gssapiEnabled = IsSocksGssapiEnabled(endPoint);

        byte selected = 0xFF;
        if (requiresCredentials && Array.IndexOf(methods, Socks5AuthMethod.UserPassword) >= 0)
            selected = Socks5AuthMethod.UserPassword;
        else if (gssapiEnabled && Array.IndexOf(methods, Socks5AuthMethod.Gssapi) >= 0)
            selected = Socks5AuthMethod.Gssapi;
        else if (!requiresCredentials && !gssapiEnabled && Array.IndexOf(methods, Socks5AuthMethod.None) >= 0)
            selected = Socks5AuthMethod.None;

        await WriteSocks5MethodAsync(stream, selected, cancellationToken).ConfigureAwait(false);
        return selected == 0xFF ? null : selected;
    }

    private static Task WriteSocks5MethodAsync(Stream stream, byte method, CancellationToken cancellationToken)
    {
        return stream.WriteAsync(new[] { (byte)5, method }, cancellationToken).AsTask();
    }

    /// <summary>RFC 1929 username/password subnegotiation.</summary>
    private async Task<bool> AuthenticateSocks5UserPasswordAsync(SocksProxyEndPoint endPoint,
        TcpClientConnection clientConnection, Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[2];
        if (!await SocksIo.ReadExactAsync(stream, header, 0, 2, cancellationToken).ConfigureAwait(false))
            return false;
        if (header[0] != 1) return false;

        var userNameBytes = new byte[header[1]];
        if (!await SocksIo.ReadExactAsync(stream, userNameBytes, 0, userNameBytes.Length, cancellationToken)
                .ConfigureAwait(false))
            return false;

        var lengthByte = await SocksIo.ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
        if (lengthByte is null) return false;

        var passwordBytes = new byte[lengthByte.Value];
        if (passwordBytes.Length > 0 &&
            !await SocksIo.ReadExactAsync(stream, passwordBytes, 0, passwordBytes.Length, cancellationToken)
                .ConfigureAwait(false))
            return false;

        var userName = Encoding.ASCII.GetString(userNameBytes);
        var password = Encoding.ASCII.GetString(passwordBytes);
        var success = await ValidateSocksCredentialsAsync(endPoint, clientConnection, userName, password)
            .ConfigureAwait(false);

        await stream.WriteAsync(new[] { (byte)1, success ? (byte)0 : (byte)1 }, cancellationToken)
            .ConfigureAwait(false);
        return success;
    }

    /// <summary>RFC 1961 GSS-API greeting on a <see cref="SocksProxyEndPoint" />.</summary>
    private async Task<bool> AuthenticateSocks5GssapiAsync(SocksProxyEndPoint endPoint,
        TcpClientConnection clientConnection, Stream stream, CancellationToken cancellationToken)
    {
        var package = endPoint.GssapiPackage;
        using var acceptor = CreateDownstreamNegotiateAcceptor(package);
        if (!await SocksGssapi.AcceptServerAsync(stream, acceptor, cancellationToken).ConfigureAwait(false))
            return false;

        // A SOCKS greeting has no session yet, so the provider's outcome is the authorization: an identity
        // that completed the platform handshake may use the proxy. A host that needs a per-identity policy
        // uses AuthenticateUserFunc, which owns the username/password method instead.
        clientConnection.SocksGssapiIdentity = acceptor.RemoteIdentity;
        return true;
    }

    /// <summary>Reads the RFC 1928 request and answers it, or reports what the relay must do next.</summary>
    private async Task<SocksRequest?> ReadSocks5RequestFrameAsync(SocksProxyEndPoint endPoint, Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await SocksIo.ReadExactAsync(stream, header, 0, header.Length, cancellationToken)
                .ConfigureAwait(false))
            return null;

        if (header[0] != 5)
        {
            await WriteSocks5ReplyAsync(stream, Socks5Reply.GeneralFailure, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        var command = header[1];
        var addressType = header[3];

        if (!IsSupportedSocks5AddressType(addressType))
        {
            // RFC 1928 §6: 0x08 is "address type not supported", the only reply a client can act on.
            await WriteSocks5ReplyAsync(stream, Socks5Reply.AddressTypeNotSupported, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        var (host, port, address) = await ReadSocks5TargetAsync(stream, addressType, cancellationToken)
            .ConfigureAwait(false);
        if (host is null) return null;

        if (command is not (1 or 2 or 3))
        {
            await WriteSocks5ReplyAsync(stream, Socks5Reply.CommandNotSupported, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        if (command == 3)
        {
            // The request names where the client will send its datagrams; 0.0.0.0:0 means "same host, any port".
            var requested = address is not null && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)
                ? address
                : null;
            return SocksRequest.UdpAssociate(requested);
        }

        if (command == 2)
        {
            var expected = address is not null && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)
                ? address
                : null;
            return SocksRequest.Bind(5, host, port, expected);
        }

        if (port == 0)
        {
            await WriteSocks5ReplyAsync(stream, Socks5Reply.GeneralFailure, null, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        if (endPoint.VerifyConnectBeforeReply)
        {
            var failure = await VerifySocksTargetAsync(host, port, cancellationToken).ConfigureAwait(false);
            if (failure != Socks5Reply.Succeeded)
            {
                await WriteSocks5ReplyAsync(stream, failure, null, cancellationToken).ConfigureAwait(false);
                return null;
            }
        }

        await WriteSocks5ReplyAsync(stream, Socks5Reply.Succeeded, null, cancellationToken).ConfigureAwait(false);
        return SocksRequest.Connect(5, host, port);
    }

    internal static bool IsSupportedSocks5AddressType(byte addressType)
    {
        return addressType is 1 or 3 or 4;
    }

    /// <summary>Reads <c>DST.ADDR</c>/<c>DST.PORT</c> for the given address type.</summary>
    private static async Task<(string? Host, int Port, IPAddress? Address)> ReadSocks5TargetAsync(Stream stream,
        byte addressType, CancellationToken cancellationToken)
    {
        switch (addressType)
        {
            case 1:
            {
                var buffer = new byte[6];
                if (!await SocksIo.ReadExactAsync(stream, buffer, 0, buffer.Length, cancellationToken)
                        .ConfigureAwait(false))
                    return (null, 0, null);

                var address = new IPAddress(buffer.AsSpan(0, 4));
                return (address.ToString(), (buffer[4] << 8) | buffer[5], address);
            }
            case 3:
            {
                var lengthByte = await SocksIo.ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
                if (lengthByte is null) return (null, 0, null);

                var length = lengthByte.Value;
                var buffer = new byte[length + 2];
                if (length > 0 &&
                    !await SocksIo.ReadExactAsync(stream, buffer, 0, buffer.Length, cancellationToken)
                        .ConfigureAwait(false))
                    return (null, 0, null);
                if (length == 0 && !await SocksIo.ReadExactAsync(stream, buffer, 0, 2, cancellationToken)
                        .ConfigureAwait(false))
                    return (null, 0, null);

                var host = Encoding.ASCII.GetString(buffer, 0, length);
                return (host, (buffer[length] << 8) | buffer[length + 1], null);
            }
            case 4:
            {
                var buffer = new byte[18];
                if (!await SocksIo.ReadExactAsync(stream, buffer, 0, buffer.Length, cancellationToken)
                        .ConfigureAwait(false))
                    return (null, 0, null);

                var address = new IPAddress(buffer.AsSpan(0, 16));
                return (address.ToString(), (buffer[16] << 8) | buffer[17], address);
            }
            default:
                return (null, 0, null);
        }
    }

    /// <summary>
    ///     Verifies a CONNECT target with a real TCP connect before the success reply is written, so an
    ///     unreachable target produces the matching SOCKS reply code instead of a granted connection that
    ///     closes immediately. Returns <see cref="Socks5Reply.Succeeded" /> when at least one address answered.
    /// </summary>
    private static async Task<byte> VerifySocksTargetAsync(string host, int port, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal)
                ? new[] { literal }
                : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            return Socks5Reply.FromSocketError(ex.SocketErrorCode);
        }

        if (addresses.Length == 0) return Socks5Reply.HostUnreachable;

        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
                return Socks5Reply.Succeeded;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                last = ex;
            }
            finally
            {
                socket.Dispose();
            }
        }

        return last is null ? Socks5Reply.GeneralFailure : Socks5Reply.FromException(last);
    }

    private static Task WriteSocks4ReplyAsync(Stream stream, byte code, IPEndPoint? bound,
        CancellationToken cancellationToken)
    {
        return stream.WriteAsync(SocksReplies.BuildSocks4(code, bound), cancellationToken).AsTask();
    }

    private static Task WriteSocks5ReplyAsync(Stream stream, byte code, IPEndPoint? bound,
        CancellationToken cancellationToken)
    {
        return stream.WriteAsync(SocksReplies.BuildSocks5(code, bound), cancellationToken).AsTask();
    }

    private bool HasSocksAuthenticator(SocksProxyEndPoint endPoint) =>
        endPoint.AuthenticateUserFunc != null || ProxyBasicAuthenticateFunc != null;

    /// <summary>
    ///     GSSAPI is offered when the endpoint opts in or when the host already accepts downstream
    ///     Negotiate over HTTP, which is the same trust decision expressed for the SOCKS greeting.
    /// </summary>
    private bool IsSocksGssapiEnabled(SocksProxyEndPoint endPoint) =>
        endPoint.EnableGssapiAuthentication || ProxyNegotiateAuthenticateFunc != null;

    /// <summary>
    ///     Precedence: endpoint <see cref="SocksProxyEndPoint.AuthenticateUserFunc" /> wins when set;
    ///     otherwise <see cref="ProxyBasicAuthenticateFunc" />. Username/password method is only
    ///     negotiated when at least one of these is configured.
    /// </summary>
    private async Task<bool> ValidateSocksCredentialsAsync(SocksProxyEndPoint endPoint,
        TcpClientConnection clientConnection, string userName, string password)
    {
        if (endPoint.AuthenticateUserFunc != null)
        {
            var args = new SocksAuthenticateEventArgs(this, clientConnection, endPoint, userName, password);
            return await endPoint.AuthenticateUserFunc(args).ConfigureAwait(false);
        }

        if (ProxyBasicAuthenticateFunc != null)
            return await ProxyBasicAuthenticateFunc.Invoke(null, userName, password).ConfigureAwait(false);

        // Should not reach here: method 2 is only selected when a validator is configured.
        return false;
    }

    /// <summary>
    ///     Runs a SOCKS4/SOCKS5 <c>BIND</c> request: listens on an ephemeral port, tells the client where,
    ///     waits for the expected inbound peer, tells the client who connected, then relays bytes both ways.
    /// </summary>
    private async Task RunSocksBindAsync(SocksProxyEndPoint endPoint, TcpClientConnection clientConnection,
        Stream clientStream, SocksRequest request, CancellationToken cancellationToken)
    {
        var local = clientConnection.LocalEndPoint as IPEndPoint;
        var bindAddress = ResolveBindAddress(local?.Address);
        using var listener = new Socket(bindAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(new IPEndPoint(bindAddress, 0));
            listener.Listen(1);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            await WriteSocksBindFailureAsync(clientStream, request.Version, cancellationToken).ConfigureAwait(false);
            return;
        }

        var bound = (IPEndPoint)listener.LocalEndPoint!;
        var expected = endPoint.BindRequiresExpectedAddress ? request.ExpectedPeer : null;

        // First reply: the address the client must ask its peer to connect to.
        if (!await WriteSocksBindReplyAsync(clientStream, request.Version, Socks5Reply.Succeeded, bound,
                cancellationToken).ConfigureAwait(false))
            return;

        Socket? peer = null;
        using (var acceptStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            acceptStop.CancelAfter(endPoint.EffectiveBindTimeout);
            try
            {
                while (true)
                {
                    var accepted = await listener.AcceptAsync(acceptStop.Token).ConfigureAwait(false);
                    var remote = accepted.RemoteEndPoint as IPEndPoint;
                    if (expected is not null && remote is not null && !MatchesExpectedBindPeer(remote.Address, expected))
                    {
                        // RFC 1928 lets a BIND name who may connect. A different peer is dropped and the
                        // listener keeps waiting, so a racing connection cannot steal the request.
                        accepted.Dispose();
                        continue;
                    }

                    peer = accepted;
                    break;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                await WriteSocksBindFailureAsync(clientStream, request.Version, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        using var peerSocket = peer;
        var peerEndPoint = peerSocket.RemoteEndPoint as IPEndPoint;
        if (!await WriteSocksBindReplyAsync(clientStream, request.Version, Socks5Reply.Succeeded, peerEndPoint,
                cancellationToken).ConfigureAwait(false))
            return;

        // The client now speaks to the peer; the tunnel carries whatever protocol it negotiated out of band.
        await using var peerStream = new NetworkStream(peerSocket, ownsSocket: false);
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await TcpHelper.SendRaw(clientStream, peerStream, BufferPool, null, null, relay, logger)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Writes the first or second BIND reply, using the frame each protocol version defines. Returns
    ///     <see langword="false" /> when the client already left.
    /// </summary>
    private static async Task<bool> WriteSocksBindReplyAsync(Stream stream, byte version, byte reply,
        IPEndPoint? bound, CancellationToken cancellationToken)
    {
        try
        {
            if (version == 4)
            {
                await WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Granted, bound, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await WriteSocks5ReplyAsync(stream, reply, bound, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException)
        {
            return false;
        }
    }

    private static Task WriteSocksBindFailureAsync(Stream stream, byte version, CancellationToken cancellationToken)
    {
        return version == 4
            ? WriteSocks4ReplyAsync(stream, SocksReplies.Socks4Rejected, null, cancellationToken)
            : WriteSocks5ReplyAsync(stream, Socks5Reply.GeneralFailure, null, cancellationToken);
    }

    /// <summary>
    ///     True when an inbound BIND peer is the one the client named. An IPv4-mapped IPv6 form of the same
    ///     address matches, because that is how a dual-stack listener reports an IPv4 peer.
    /// </summary>
    internal static bool MatchesExpectedBindPeer(IPAddress actual, IPAddress expected)
    {
        if (actual.IsIPv4MappedToIPv6) actual = actual.MapToIPv4();
        if (expected.IsIPv4MappedToIPv6) expected = expected.MapToIPv4();
        return actual.Equals(expected);
    }

    /// <summary>
    ///     The BIND listener binds the interface the client reached, so a deployment behind port forwarding
    ///     advertises an address the client can actually reach back. A wildcard or missing local address
    ///     falls back to the family loopback.
    /// </summary>
    internal static IPAddress ResolveBindAddress(IPAddress? localAddress)
    {
        if (localAddress is null) return IPAddress.Loopback;
        if (localAddress.Equals(IPAddress.Any)) return IPAddress.Loopback;
        if (localAddress.Equals(IPAddress.IPv6Any)) return IPAddress.IPv6Loopback;
        if (localAddress.IsIPv4MappedToIPv6) return localAddress.MapToIPv4();
        return localAddress;
    }
}
