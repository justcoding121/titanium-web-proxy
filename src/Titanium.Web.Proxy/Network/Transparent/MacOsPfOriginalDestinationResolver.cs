using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Network.Transparent;

/// <summary>
///     macOS original-destination resolver built on the packet filter's NAT lookup ioctl.
///     <para>
///         macOS has no <c>SO_ORIGINAL_DST</c>. A transparent redirect is expressed as a pf <c>rdr</c>
///         rule instead, and the pre-NAT destination is recovered by asking pf itself: open
///         <c>/dev/pf</c> and issue <c>DIOCNATLOOK</c> with the post-NAT 5-tuple (<c>saddr</c>,
///         <c>s_port</c>, <c>daddr</c>, <c>d_port</c>, <c>proto</c>). The reply fills in the redirect
///         address fields, which are the original destination.
///     </para>
///     <para>
///         Opening <c>/dev/pf</c> requires <c>root</c>. When the process is unprivileged the open fails
///         with <c>EACCES</c>/<c>EPERM</c>, and this resolver returns <see langword="null" /> so the
///         listener falls back to its <c>ForwardHost</c> - the documented behavior, not an error. The
///         struct encoding and decoding are pure and unit-tested; only the ioctl itself is platform-bound.
///     </para>
/// </summary>
public sealed class MacOsPfOriginalDestinationResolver : IOriginalDestinationResolver,
    ISocketOriginalDestinationResolver
{
    /// <summary>Path to the packet filter device.</summary>
    public const string PfDevicePath = "/dev/pf";

    /// <summary>
    ///     <c>DIOCNATLOOK</c>: <c>_IOWR('D', 23, struct pfioc_natlook)</c>, as defined in
    ///     <c>&lt;net/pfvar.h&gt;</c>. Encoded here so the constant is derived, not copied blind.
    /// </summary>
    public static uint DiocNatLook => MakeIoctlWriteRead('D', 23, NatLookStructSize);

    /// <summary>Size of the <c>pfioc_natlook</c> request/reply buffer.</summary>
    public const int NatLookStructSize = 0x54;

    // Offsets inside struct pfioc_natlook, from <net/pfvar.h>. Each pf_addr is 16 bytes and holds an
    // IPv4 address in its first four bytes or an IPv6 address in all sixteen.
    private const int SaddrOffset = 0;
    private const int DaddrOffset = 16;
    private const int RsaddrOffset = 32;
    private const int RdaddrOffset = 48;
    private const int RdomainOffset = 64;
    private const int SidxOffset = 66;
    private const int DidxOffset = 68;
    private const int AfOffset = 70;
    private const int ProtoOffset = 71;
    private const int DirectionOffset = 72;
    private const int SPortOffset = 76;
    private const int DPortOffset = 78;

    /// <summary>The <c>PF_OUT</c> direction value.</summary>
    public const byte DirectionOut = 2;

    private readonly Func<Socket, (string hostName, int port)?> reader;

    /// <summary>Creates the resolver over the real packet filter device.</summary>
    public MacOsPfOriginalDestinationResolver()
        : this(ReadFromSocket)
    {
    }

    /// <summary>Creates the resolver over a supplied reader, so the contract is testable.</summary>
    /// <param name="reader">Returns the original destination for a socket, or <see langword="null" />.</param>
    internal MacOsPfOriginalDestinationResolver(Func<Socket, (string hostName, int port)?> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        this.reader = reader;
    }

    /// <summary>
    ///     True when this process can read the packet filter's NAT state, which needs <c>root</c>.
    /// </summary>
    /// <returns><see langword="true" /> when <c>/dev/pf</c> can be opened for the lookup.</returns>
    public static bool HasNatLookPrivilege()
    {
        if (!OperatingSystem.IsMacOS()) return false;

        var fd = NativeMethods.Open(PfDevicePath, 2 /* O_RDWR */);
        if (fd < 0) return false;
        _ = NativeMethods.Close(fd);
        return true;
    }

    /// <inheritdoc />
    public ValueTask<(string hostName, int port)?> ResolveAsync(IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint, string? sniHostName, CancellationToken cancellationToken)
    {
        _ = sniHostName;
        cancellationToken.ThrowIfCancellationRequested();
        _ = localEndPoint;
        _ = remoteEndPoint;

        // Endpoints alone are enough to build an outbound-direction NAT lookup, but the reply carries no
        // information beyond the redirect target, and pf also needs the exact socket's protocol. The
        // socket-aware overload is preferred; this one reports "unknown" so the caller uses its fallback.
        return new ValueTask<(string hostName, int port)?>(result: null);
    }

    /// <inheritdoc />
    public (string hostName, int port)? ResolveFromSocket(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return reader(socket);
    }

    /// <summary>
    ///     Performs the <c>DIOCNATLOOK</c> round trip for one accepted socket.
    /// </summary>
    /// <param name="socket">The accepted client socket.</param>
    /// <returns>The original destination, or <see langword="null" /> when pf declined or is unavailable.</returns>
    public static (string hostName, int port)? ReadFromSocket(Socket socket)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        if (socket.LocalEndPoint is not IPEndPoint local) return null;
        if (socket.RemoteEndPoint is not IPEndPoint remote) return null;

        var protocol = socket.ProtocolType == ProtocolType.Tcp ? (byte)6 : (byte)17;

        // A redirected connection's local endpoint is the proxy; the NAT state keyed by the client's
        // 5-tuple is what maps back to the origin. Query with the client's address as source and the
        // proxy's port as destination, which is the post-rdr tuple pf recorded.
        var request = BuildNatLookRequest(remote.Address, remote.Port, local.Address, local.Port, protocol);

        var fd = NativeMethods.Open(PfDevicePath, 2 /* O_RDWR */);
        if (fd < 0) return null;

        try
        {
            var handle = Marshal.AllocHGlobal(request.Length);
            try
            {
                Marshal.Copy(request, 0, handle, request.Length);
                if (NativeMethods.Ioctl(fd, DiocNatLook, handle) < 0) return null;

                var reply = new byte[request.Length];
                Marshal.Copy(handle, reply, 0, reply.Length);
                return TryParseNatLookResult(reply);
            }
            finally
            {
                Marshal.FreeHGlobal(handle);
            }
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            _ = NativeMethods.Close(fd);
        }
    }

    /// <summary>
    ///     Encodes a <c>pfioc_natlook</c> request. Pure, so the layout is asserted by unit tests rather
    ///     than discovered in production.
    /// </summary>
    /// <param name="sourceAddress">The client address.</param>
    /// <param name="sourcePort">The client port.</param>
    /// <param name="destinationAddress">The local (proxy) address.</param>
    /// <param name="destinationPort">The local (proxy) port.</param>
    /// <param name="protocol">6 for TCP, 17 for UDP.</param>
    /// <returns>The 84-byte request buffer.</returns>
    public static byte[] BuildNatLookRequest(IPAddress sourceAddress, int sourcePort,
        IPAddress destinationAddress, int destinationPort, byte protocol)
    {
        ArgumentNullException.ThrowIfNull(sourceAddress);
        ArgumentNullException.ThrowIfNull(destinationAddress);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourcePort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sourcePort, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(destinationPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(destinationPort, 65535);

        var buffer = new byte[NatLookStructSize];
        WriteAddress(buffer, SaddrOffset, sourceAddress);
        WriteAddress(buffer, DaddrOffset, destinationAddress);

        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(SidxOffset), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(DidxOffset), 0);
        buffer[AfOffset] = (byte)(sourceAddress.AddressFamily == AddressFamily.InterNetwork ? 2 : 30);
        buffer[ProtoOffset] = protocol;
        buffer[DirectionOffset] = DirectionOut;

        // pf stores ports in network order.
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(SPortOffset), (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(DPortOffset), (ushort)destinationPort);
        return buffer;
    }

    /// <summary>
    ///     Decodes the reply of a <c>DIOCNATLOOK</c> call: the redirect address fields hold the original
    ///     destination. Pure.
    /// </summary>
    /// <param name="reply">The mutated request buffer.</param>
    /// <returns>The original destination, or <see langword="null" /> when the reply names no address.</returns>
    public static (string hostName, int port)? TryParseNatLookResult(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < NatLookStructSize) return null;

        var family = reply[AfOffset] == 2
            ? AddressFamily.InterNetwork
            : reply[AfOffset] is 30 or 10
                ? AddressFamily.InterNetworkV6
                : AddressFamily.Unknown;

        var port = BinaryPrimitives.ReadUInt16BigEndian(reply[SPortOffset..]);
        if (port is < 1 or > 65535) port = BinaryPrimitives.ReadUInt16BigEndian(reply[DPortOffset..]);
        if (port is < 1 or > 65535) return null;

        // Prefer the redirect source address (the origin), then the redirect destination address.
        var address = ReadAddress(reply, RsaddrOffset, family) ?? ReadAddress(reply, RdaddrOffset, family);
        if (address is null) return null;

        return (address.ToString(), port);
    }

    private static void WriteAddress(Span<byte> buffer, int offset, IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var bytes = normalized.GetAddressBytes();
        buffer.Slice(offset, bytes.Length).Clear();
        bytes.CopyTo(buffer.Slice(offset, bytes.Length));
    }

    private static IPAddress? ReadAddress(ReadOnlySpan<byte> buffer, int offset, AddressFamily family)
    {
        switch (family)
        {
            case AddressFamily.InterNetwork:
            {
                var bytes = buffer.Slice(offset, 4).ToArray();
                var address = new IPAddress(bytes);
                return address.Equals(IPAddress.Any) ? null : address;
            }

            case AddressFamily.InterNetworkV6:
            {
                var bytes = buffer.Slice(offset, 16).ToArray();
                var address = new IPAddress(bytes);
                return address.Equals(IPAddress.IPv6Any) ? null : address;
            }

            default:
                return null;
        }
    }

    /// <summary>Derives a BSD <c>_IOWR</c> control code, matching the <c>sys/ioccom.h</c> macros.</summary>
    private static uint MakeIoctlWriteRead(char group, int number, int size) =>
        0xC0000000u | ((uint)(size & 0x1FFF) << 16) | ((uint)(byte)group << 8) | (uint)(number & 0xFF);

    private static class NativeMethods
    {
        [DllImport("libc", SetLastError = true, EntryPoint = "open")]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", SetLastError = true, EntryPoint = "close")]
        internal static extern int Close(int fd);

        [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
        internal static extern int Ioctl(int fd, uint request, IntPtr argument);
    }
}
