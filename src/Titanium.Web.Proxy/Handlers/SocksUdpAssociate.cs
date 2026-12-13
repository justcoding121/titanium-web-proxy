using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Socks;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>
    ///     SOCKS5 UDP ASSOCIATE (RFC 1928). The TCP connection is the control channel.
    ///     Closing it tears the relay down. This is not <c>UdpRelayListener</c>.
    /// </summary>
    private async Task RunSocks5UdpAssociateAsync(System.IO.Stream control, TcpClientConnection client,
        IPAddress? requestedClient, SocksProxyEndPoint endPoint, CancellationToken cancellationToken)
    {
        var local = client.LocalEndPoint as IPEndPoint;
        var remote = client.RemoteEndPoint as IPEndPoint;

        // Bind on the same interface the control connection arrived on, so the relay is not exposed on
        // every interface. A dual-mode IPv6 socket additionally accepts the other family, which a client
        // that reached us over IPv4 and then resolved its target to an IPv6 literal needs.
        var family = local?.Address.AddressFamily ?? AddressFamily.InterNetwork;
        var bindAddress = ResolveUdpBindAddress(local?.Address, family);
        using var relay = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        if (family == AddressFamily.InterNetworkV6)
        {
            try
            {
                relay.DualMode = true;
            }
            catch (Exception ex) when (ex is SocketException or NotSupportedException or PlatformNotSupportedException)
            {
                // A host without dual-stack support still relays on the family it bound.
            }
        }

        relay.Bind(new IPEndPoint(bindAddress, 0));
        var bound = (IPEndPoint)relay.LocalEndPoint!;

        // Advertise the interface address the client actually reached (never a wildcard, which a client
        // cannot send to), so this works behind the port-forwarding setup a SOCKS listener is often behind.
        var advertised = new IPEndPoint(bindAddress, bound.Port);
        await control.WriteAsync(SocksReplies.BuildSocks5(Socks5Reply.Succeeded, advertised), cancellationToken)
            .ConfigureAwait(false);

        var expected = requestedClient ?? remote?.Address;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watch = WatchSocksControlAsync(control, relay, stop);
        try
        {
            await RelaySocksUdpAsync(relay, expected, endPoint, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The control connection closed or the relay socket was torn down.
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                relay.Close();
            }
            catch (Exception)
            {
                // Closing the socket unblocks the receive loop.
            }

            try
            {
                await watch.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The control read ends when the client disconnects.
            }
        }
    }

    private static async Task WatchSocksControlAsync(System.IO.Stream control, Socket relay, CancellationTokenSource stop)
    {
        var one = new byte[1];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var read = await control.ReadAsync(one, stop.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            // The control connection is gone.
        }

        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            relay.Close();
        }
        catch (Exception)
        {
            // The relay loop observes the closed socket.
        }
    }

    private async Task RelaySocksUdpAsync(Socket relay, IPAddress? expectedClient, SocksProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65535);
        var outbound = ArrayPool<byte>.Shared.Rent(65535);
        Dictionary<string, InjectedQuicMitm>? quic = UseManagedQuicStack && endPoint.DecryptSsl
            ? new Dictionary<string, InjectedQuicMitm>(StringComparer.Ordinal)
            : null;
        IPEndPoint? client = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await ReceiveSocksDatagramAsync(relay, buffer, cancellationToken).ConfigureAwait(false);
                if (received is null)
                {
                    continue;
                }

                client = await DispatchSocksDatagramAsync(
                    relay, expectedClient, client,
                    new SocksDatagram { Buffer = buffer, Outbound = outbound, Quic = quic, EndPoint = endPoint, Received = received.Value },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (quic is not null)
            {
                foreach (InjectedQuicMitm listener in quic.Values)
                {
                    await listener.DisposeAsync().ConfigureAwait(false);
                }
            }

            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(outbound);
        }
    }

    private static async Task<SocketReceiveFromResult?> ReceiveSocksDatagramAsync(
        Socket relay, byte[] buffer, CancellationToken cancellationToken)
    {
        EndPoint remote = relay.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        try
        {
            return await relay.ReceiveFromAsync(buffer.AsMemory(0, 65535), SocketFlags.None, remote, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
        {
            return null;
        }
    }

    private readonly struct SocksDatagram
    {
        internal byte[] Buffer { get; init; }

        internal byte[] Outbound { get; init; }

        internal Dictionary<string, InjectedQuicMitm>? Quic { get; init; }

        internal SocksProxyEndPoint EndPoint { get; init; }

        internal SocketReceiveFromResult Received { get; init; }
    }

    private async Task<IPEndPoint?> DispatchSocksDatagramAsync(
        Socket relay, IPAddress? expectedClient, IPEndPoint? client, SocksDatagram datagram, CancellationToken cancellationToken)
    {
        byte[] buffer = datagram.Buffer;
        byte[] outbound = datagram.Outbound;
        Dictionary<string, InjectedQuicMitm>? quic = datagram.Quic;
        SocketReceiveFromResult received = datagram.Received;
        if (received.RemoteEndPoint is not IPEndPoint from)
        {
            return client;
        }

        if (client is null)
        {
            if (expectedClient is not null && !from.Address.Equals(expectedClient))
            {
                return null;
            }

            client = from;
        }

        if (from.Equals(client))
        {
            await SendClientSocksDatagramAsync(relay, from, buffer, outbound, quic, datagram.EndPoint, received.ReceivedBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await SendTargetSocksReplyAsync(relay, outbound, buffer, received.ReceivedBytes, from, client, cancellationToken)
                .ConfigureAwait(false);
        }

        return client;
    }

    private async Task SendClientSocksDatagramAsync(
        Socket relay, IPEndPoint client, byte[] buffer, byte[] outbound, Dictionary<string, InjectedQuicMitm>? quic,
        SocksProxyEndPoint endPoint, int receivedBytes, CancellationToken cancellationToken)
    {
        if (!TryParseSocksUdp(buffer.AsSpan(0, receivedBytes), out var host, out var port, out var headerLength))
        {
            return;
        }

        var payloadLength = receivedBytes - headerLength;

        // A domain target can resolve to several addresses. Trying only the first one drops a datagram
        // whenever the preferred answer is a dead family (a common dual-stack shape), so each answer is
        // attempted in turn until one is accepted by the socket.
        if (IPAddress.TryParse(host, out var literal))
        {
            await SendSocksUdpToTargetAsync(relay, client, literal, port, host, buffer, outbound, quic, endPoint,
                headerLength, payloadLength, cancellationToken).ConfigureAwait(false);
            return;
        }

        IPAddress[] resolved;
        try
        {
            resolved = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return;
        }

        if (resolved.Length == 0)
        {
            return;
        }

        for (var i = 0; i < resolved.Length; i++)
        {
            var handled = await SendSocksUdpToTargetAsync(relay, client, resolved[i], port, host, buffer, outbound,
                quic, endPoint, headerLength, payloadLength, cancellationToken,
                lastCandidate: i == resolved.Length - 1).ConfigureAwait(false);
            if (handled)
            {
                return;
            }
        }
    }

    /// <summary>
    ///     Relays one SOCKS5 UDP datagram to a single resolved target address. Returns <see langword="false" />
    ///     only when the send failed on an address-family mismatch the caller could retry with another answer;
    ///     a destination-policy rejection counts as handled because no other answer may reach it either.
    /// </summary>
    private async Task<bool> SendSocksUdpToTargetAsync(
        Socket relay, IPEndPoint client, IPAddress targetAddress, int port, string host, byte[] buffer,
        byte[] outbound, Dictionary<string, InjectedQuicMitm>? quic, SocksProxyEndPoint endPoint,
        int headerLength, int payloadLength, CancellationToken cancellationToken,
        bool lastCandidate = true)
    {
        // Same server-wide destination policy as SOCKS CONNECT: a hardened profile must not be
        // bypassed by sending UDP to a private or loopback address.
        if (IsUdpDestinationBlocked(targetAddress))
        {
            return true;
        }

        var relayAddress = targetAddress;
        if (relay.AddressFamily == AddressFamily.InterNetworkV6 &&
            targetAddress.AddressFamily == AddressFamily.InterNetwork)
        {
            // A dual-mode IPv6 socket addresses IPv4 peers through the mapped form.
            relayAddress = targetAddress.MapToIPv6();
        }

        var target = new IPEndPoint(targetAddress, port);
        var key = target.ToString();
        var connectionStarted = quic is not null && quic.ContainsKey(key);
        var relayTarget = new IPEndPoint(relayAddress, port);

        if (quic is not null
            && !IsConnectUdpHostExcluded(host)
            && QuicDatagramShape.Owns(buffer.AsSpan(headerLength, payloadLength), connectionStarted))
        {
            await InjectSocksQuicAsync(
                relay, client, target, host,
                new SocksQuicPayload
                {
                    Buffer = buffer,
                    Outbound = outbound,
                    Quic = quic,
                    EndPoint = endPoint,
                    HeaderLength = headerLength,
                    PayloadLength = payloadLength,
                },
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        try
        {
            await relay.SendToAsync(buffer.AsMemory(headerLength, payloadLength), SocketFlags.None,
                relayTarget, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SocketException ex) when (!lastCandidate && ex.SocketErrorCode is SocketError.AddressFamilyNotSupported
                                             or SocketError.AddressNotAvailable or SocketError.NetworkUnreachable
                                             or SocketError.HostUnreachable)
        {
            return false;
        }
    }

    /// <summary>
    ///     Chooses the address a UDP ASSOCIATE relay binds to. The accepted socket's local address is the
    ///     interface the client reached, which is exactly what the reply should advertise; a wildcard or
    ///     missing value falls back to the family's loopback so a reply never names <c>0.0.0.0</c>.
    /// </summary>
    internal static IPAddress ResolveUdpBindAddress(IPAddress? localAddress, AddressFamily family)
    {
        var loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;

        if (localAddress is null) return loopback;
        if (localAddress.Equals(IPAddress.Any) || localAddress.Equals(IPAddress.IPv6Any)) return loopback;
        if (localAddress.IsIPv4MappedToIPv6) localAddress = localAddress.MapToIPv4();

        return localAddress.AddressFamily == family ? localAddress : loopback;
    }


    private readonly struct SocksQuicPayload
    {
        internal byte[] Buffer { get; init; }

        internal byte[] Outbound { get; init; }

        internal Dictionary<string, InjectedQuicMitm> Quic { get; init; }

        internal SocksProxyEndPoint EndPoint { get; init; }

        internal int HeaderLength { get; init; }

        internal int PayloadLength { get; init; }
    }

    private async Task InjectSocksQuicAsync(
        Socket relay, IPEndPoint client, IPEndPoint target, string host, SocksQuicPayload payload, CancellationToken cancellationToken)
    {
        byte[] buffer = payload.Buffer;
        byte[] outbound = payload.Outbound;
        Dictionary<string, InjectedQuicMitm> quic = payload.Quic;
        int headerLength = payload.HeaderLength;
        int payloadLength = payload.PayloadLength;
        string key = target.ToString();
        if (!quic.TryGetValue(key, out InjectedQuicMitm? mitm))
        {
            mitm = new InjectedQuicMitm(
                this,
                payload.EndPoint,
                target,
                host,
                target.Port,
                AllowManagedStackUnderFips,
                (datagram, _, token) => SendSocksQuicReplyAsync(relay, outbound, datagram, target, client, token));
            quic.Add(key, mitm);
        }

        await mitm.Listener.HandleDatagramAsync(buffer.AsMemory(headerLength, payloadLength), client, cancellationToken)
            .ConfigureAwait(false);
        await mitm.Listener.DriveAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<ManagedQuicServerConnectionOptions> SocksQuicOptionsAsync(
        string host, SslClientHelloInfo hello, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string certHost = string.IsNullOrEmpty(hello.ServerName) ? host : hello.ServerName;
        var cert = await CertificateManager.CreateServerCertificate(certHost).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"CertificateManager could not produce a certificate for '{certHost}'.");
        return new ManagedQuicServerConnectionOptions
        {
            AllowManagedStackUnderFips = AllowManagedStackUnderFips,
            MaxDatagramFrameSize = ManagedQuicDatagram.MaxFrameSize,
            ServerAuthenticationOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SupportedServerSslProtocols,
                CertificateRevocationCheckMode = CheckCertificateRevocation,
                ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
            },
        };
    }

    private static async ValueTask SendSocksQuicReplyAsync(
        Socket relay, byte[] outbound, ReadOnlyMemory<byte> datagram, IPEndPoint target, IPEndPoint client,
        CancellationToken cancellationToken)
    {
        int wrapped = WriteSocksUdp(outbound, target, datagram.Span);
        if (wrapped <= 0)
        {
            return;
        }

        await relay.SendToAsync(outbound.AsMemory(0, wrapped), SocketFlags.None, client, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task SendTargetSocksReplyAsync(
        Socket relay, byte[] outbound, byte[] buffer, int receivedBytes, IPEndPoint from, IPEndPoint client,
        CancellationToken cancellationToken)
    {
        var wrapped = WriteSocksUdp(outbound, from, buffer.AsSpan(0, receivedBytes));
        if (wrapped <= 0)
        {
            return;
        }

        await relay.SendToAsync(outbound.AsMemory(0, wrapped), SocketFlags.None, client, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool TryParseSocksUdp(ReadOnlySpan<byte> packet, out string host, out int port, out int headerLength)
    {
        host = string.Empty;
        port = 0;
        headerLength = 0;
        if (packet.Length < 4 || packet[2] != 0)
        {
            return false;
        }

        switch (packet[3])
        {
            case 1 when packet.Length >= 10:
                host = new IPAddress(packet.Slice(4, 4)).ToString();
                port = (packet[8] << 8) + packet[9];
                headerLength = 10;
                return port > 0;
            case 4 when packet.Length >= 22:
                host = new IPAddress(packet.Slice(4, 16)).ToString();
                port = (packet[20] << 8) + packet[21];
                headerLength = 22;
                return port > 0;
            case 3 when packet.Length >= 5:
                var nameLength = packet[4];
                if (packet.Length < 5 + nameLength + 2 || nameLength == 0)
                {
                    return false;
                }

                host = Encoding.ASCII.GetString(packet.Slice(5, nameLength));
                port = (packet[5 + nameLength] << 8) + packet[6 + nameLength];
                headerLength = 7 + nameLength;
                return port > 0;
            default:
                return false;
        }
    }

    internal static int WriteSocksUdp(Span<byte> destination, IPEndPoint from, ReadOnlySpan<byte> payload)
    {
        var address = from.Address.GetAddressBytes();
        var header = 4 + address.Length + 2;
        if (destination.Length < header + payload.Length)
        {
            return 0;
        }

        destination[0] = 0;
        destination[1] = 0;
        destination[2] = 0;
        destination[3] = from.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)4 : (byte)1;
        address.CopyTo(destination[4..]);
        destination[4 + address.Length] = (byte)(from.Port >> 8);
        destination[5 + address.Length] = (byte)from.Port;
        payload.CopyTo(destination[header..]);
        return header + payload.Length;
    }
}
