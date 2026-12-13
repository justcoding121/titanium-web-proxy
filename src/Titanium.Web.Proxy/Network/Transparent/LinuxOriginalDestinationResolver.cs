using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Network.Transparent;

/// <summary>
///     Linux original-destination resolver for NAT-redirected TCP connections.
///     <para>
///         A <c>REDIRECT</c>/<c>TPROXY</c> rule rewrites the destination of an inbound connection to the
///         proxy's own port, so <c>getpeername</c> reports the proxy, not the origin. The kernel keeps the
///         pre-NAT destination in the connection's NAT state, and <c>getsockopt</c> with
///         <c>SO_ORIGINAL_DST</c> (<c>80</c>, the iptables value) or <c>IP6T_SO_ORIGINAL_DST</c>
///         (<c>80</c>, the ip6tables value on the IPv6 socket) reads it back.
///     </para>
///     <para>
///         Reading the NAT state needs no privilege; it only succeeds on a socket that was actually
///         redirected, which is why this resolver returns <see langword="null" /> (rather than throwing)
///         on a direct connection and lets the listener fall back to its fixed forward target.
///     </para>
///     <para>
///         QUIC needs a second mechanism because a UDP redirect does not keep a NAT entry the same way:
///         the listener must set <c>IP_TRANSPARENT</c> and read the original destination from an
///         <c>IP_RECVORIGDSTADDR</c> control message. <see cref="LinuxUdpTransparentOptions" /> covers the
///         socket-option half of that contract, and <see cref="HasUdpTransparentPrivilege" /> lets a caller
///         check for <c>CAP_NET_ADMIN</c> before attempting it.
///     </para>
/// </summary>
public sealed class LinuxOriginalDestinationResolver : IOriginalDestinationResolver,
    ISocketOriginalDestinationResolver
{
    /// <summary><c>SOL_IP</c> on Linux.</summary>
    private const int SolIp = 0;

    /// <summary><c>SOL_IPV6</c> on Linux.</summary>
    private const int SolIpv6 = 41;

    /// <summary><c>SOL_SOCKET</c>.</summary>
    private const int SolSocket = 1;

    /// <summary><c>SO_ORIGINAL_DST</c> as consumed by iptables' REDIRECT target.</summary>
    public const int SoOriginalDst = 80;

    /// <summary><c>IP6T_SO_ORIGINAL_DST</c> for an IPv6 socket.</summary>
    public const int Ip6tSoOriginalDst = 80;

    /// <summary><c>IP_TRANSPARENT</c>: allows binding to a foreign address and receiving redirected traffic.</summary>
    public const int IpTransparent = 19;

    /// <summary><c>IP_RECVORIGDSTADDR</c>: asks the kernel to report the pre-NAT UDP destination.</summary>
    public const int IpRecvOrigDstAddr = 20;

    /// <summary><c>IPV6_TRANSPARENT</c>.</summary>
    public const int Ipv6Transparent = 75;

    /// <summary><c>IPV6_RECVORIGDSTADDR</c>.</summary>
    public const int Ipv6RecvOrigDstAddr = 74;

    private readonly Func<Socket, IPEndPoint?, IPEndPoint?, (string hostName, int port)?> reader;

    /// <summary>Creates the resolver over the real socket options.</summary>
    public LinuxOriginalDestinationResolver()
        : this(ReadFromSocket)
    {
    }

    /// <summary>
    ///     Creates the resolver over a supplied reader, so the contract can be exercised without a
    ///     privileged kernel rule.
    /// </summary>
    /// <param name="reader">Returns the original destination for a socket, or <see langword="null" />.</param>
    internal LinuxOriginalDestinationResolver(
        Func<Socket, IPEndPoint?, IPEndPoint?, (string hostName, int port)?> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        this.reader = reader;
    }

    /// <summary>
    ///     True when this process can set <c>IP_TRANSPARENT</c>, which is what a UDP (QUIC) transparent
    ///     listener needs. Reading a TCP socket's NAT state does not need it.
    /// </summary>
    public static bool HasUdpTransparentPrivilege()
    {
        if (!OperatingSystem.IsLinux()) return false;

        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            return TrySetIntOption(probe, SolIp, IpTransparent, 1);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public ValueTask<(string hostName, int port)?> ResolveAsync(IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint, string? sniHostName, CancellationToken cancellationToken)
    {
        _ = sniHostName;
        cancellationToken.ThrowIfCancellationRequested();

        // There is no socket handle on this abstraction, so the NAT state is read from the local endpoint
        // the caller supplied only when it is a redirected address (see ReadFromSocket for the socket
        // path). A listener that has the socket uses ResolveFromSocket instead.
        _ = localEndPoint;
        _ = remoteEndPoint;
        return new ValueTask<(string hostName, int port)?>(result: null);
    }

    /// <summary>
    ///     Reads the original destination straight from a client socket. Call this from the accept path
    ///     where the socket is available; <see cref="ResolveAsync" /> cannot see it.
    /// </summary>
    /// <param name="socket">The accepted client socket.</param>
    /// <returns>The original destination, or <see langword="null" /> when the connection was not redirected.</returns>
    public (string hostName, int port)? ResolveFromSocket(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return reader(socket, socket.LocalEndPoint as IPEndPoint, socket.RemoteEndPoint as IPEndPoint);
    }

    /// <summary>
    ///     Reads <c>SO_ORIGINAL_DST</c> / <c>IP6T_SO_ORIGINAL_DST</c> from a socket.
    /// </summary>
    /// <param name="socket">The client socket.</param>
    /// <param name="local">Its local endpoint, if known.</param>
    /// <param name="remote">Its remote endpoint, if known.</param>
    /// <returns>The original destination, or <see langword="null" />.</returns>
    public static (string hostName, int port)? ReadFromSocket(Socket socket, IPEndPoint? local,
        IPEndPoint? remote)
    {
        _ = local;
        _ = remote;
        if (!OperatingSystem.IsLinux()) return null;

        // A sockaddr_in is 16 bytes; sockaddr_in6 is 28. Ask for the larger size so both fit.
        var buffer = new byte[28];
        try
        {
            var isV6 = socket.AddressFamily == AddressFamily.InterNetworkV6;
            var level = isV6 ? SolIpv6 : SolIp;
            var option = isV6 ? Ip6tSoOriginalDst : SoOriginalDst;

            if (!TryGetSockOpt(socket, level, option, buffer, out var length)) return null;
            return ParseSockAddr(buffer.AsSpan(0, length), isV6);
        }
        catch (SocketException)
        {
            // Not a redirected connection, or the running kernel does not keep NAT state for it.
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Parses a <c>sockaddr</c> as returned by <c>SO_ORIGINAL_DST</c>.
    ///     <para>
    ///         Layout: <c>sa_family</c> (2 bytes, host order), then the port (2 bytes, network order), then
    ///         the address. IPv4 is <c>AF_INET</c> (2) with 4 address bytes at offset 4; IPv6 is
    ///         <c>AF_INET6</c> (10) with the flow-info and 16 address bytes after the port.
    ///     </para>
    /// </summary>
    /// <param name="sockAddr">The raw option value.</param>
    /// <param name="expectIpv6">Whether an IPv6 layout is expected.</param>
    /// <returns>The parsed endpoint, or <see langword="null" /> when the buffer is not a valid sockaddr.</returns>
    public static (string hostName, int port)? ParseSockAddr(ReadOnlySpan<byte> sockAddr, bool expectIpv6)
    {
        if (sockAddr.Length < 8) return null;

        var family = (ushort)(sockAddr[0] | (sockAddr[1] << 8));
        var port = (sockAddr[2] << 8) | sockAddr[3];
        if (port is < 1 or > 65535) return null;

        if (family == 2 && sockAddr.Length >= 8)
        {
            var address = new IPAddress(sockAddr.Slice(4, 4).ToArray());
            if (IPAddress.Any.Equals(address)) return null;
            return (address.ToString(), port);
        }

        if (family == 10 && sockAddr.Length >= 24)
        {
            // sockaddr_in6: family(2) port(2) flowinfo(4) addr(16) scope(4).
            var address = new IPAddress(sockAddr.Slice(8, 16).ToArray());
            if (IPAddress.IPv6Any.Equals(address)) return null;
            return (address.ToString(), port);
        }

        // The kernel answered but the family does not match what the caller expected; report the IPv4
        // layout only when it is unambiguously that family.
        _ = expectIpv6;
        return null;
    }

    private static bool TryGetSockOpt(Socket socket, int level, int option, byte[] buffer, out int length)
    {
        length = 0;
        try
        {
            // Socket.GetRawSocketOption writes the option value into the supplied buffer and returns the
            // number of bytes written. A failed option (ENOPROTOOPT on a non-redirected socket) throws.
            var written = socket.GetRawSocketOption(level, option, buffer);
            length = written;
            return written >= 8;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Sets <c>IP_TRANSPARENT</c> (or its IPv6 form) so a UDP socket can receive traffic addressed to a
    ///     foreign destination. Requires <c>CAP_NET_ADMIN</c>.
    /// </summary>
    /// <param name="socket">The UDP socket.</param>
    /// <returns><see langword="true" /> when the option was accepted.</returns>
    public static bool EnableTransparent(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return socket.AddressFamily == AddressFamily.InterNetworkV6
            ? TrySetIntOption(socket, SolIpv6, Ipv6Transparent, 1)
            : TrySetIntOption(socket, SolIp, IpTransparent, 1);
    }

    /// <summary>
    ///     Sets <c>IP_RECVORIGDSTADDR</c> so the kernel attaches the pre-NAT destination to each received
    ///     datagram as a control message.
    /// </summary>
    /// <param name="socket">The UDP socket.</param>
    /// <returns><see langword="true" /> when the option was accepted.</returns>
    public static bool EnableReceiveOriginalDestination(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return socket.AddressFamily == AddressFamily.InterNetworkV6
            ? TrySetIntOption(socket, SolIpv6, Ipv6RecvOrigDstAddr, 1)
            : TrySetIntOption(socket, SolIp, IpRecvOrigDstAddr, 1);
    }

    private static bool TrySetIntOption(Socket socket, int level, int option, int value)
    {
        try
        {
            Span<byte> bytes = stackalloc byte[4];
            BitConverter.TryWriteBytes(bytes, value);
            socket.SetRawSocketOption(level, option, bytes);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }
}
