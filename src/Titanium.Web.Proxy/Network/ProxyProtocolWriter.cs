using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Titanium.Web.Proxy.Network;

/// <summary>Builds the PROXY protocol header a relay writes ahead of the client's bytes.</summary>
internal static class ProxyProtocolWriter
{
    private static ReadOnlySpan<byte> V2Signature => [0x0d, 0x0a, 0x0d, 0x0a, 0x00, 0x0d, 0x0a, 0x51, 0x55, 0x49, 0x54, 0x0a];

    /// <summary>
    ///     The longest legal v1 line: <c>PROXY TCP6 </c>, two full IPv6 literals, two ports, and CRLF.
    /// </summary>
    public const int MaxV1LineLength = 107;

    /// <summary>
    ///     A v2 PROXY header for a TCP connection from <paramref name="source" /> to <paramref name="destination" />.
    ///     Without both addresses the header is a LOCAL command, which tells the receiver to use the real socket peer.
    /// </summary>
    public static byte[] BuildV2(IPEndPoint? source, IPEndPoint? destination)
    {
        if (source is null || destination is null)
        {
            return BuildLocal();
        }

        var src = Normalize(source.Address);
        var dst = Normalize(destination.Address);
        var v4 = src.AddressFamily == AddressFamily.InterNetwork && dst.AddressFamily == AddressFamily.InterNetwork;
        if (!v4)
        {
            // Mixed families are carried as IPv6 so neither address is lost.
            src = ToV6(src);
            dst = ToV6(dst);
        }

        var addressLength = v4 ? 4 : 16;
        var length = (addressLength * 2) + 4;
        var header = new byte[16 + length];
        V2Signature.CopyTo(header);
        header[12] = 0x21; // version 2, PROXY
        header[13] = v4 ? (byte)0x11 : (byte)0x21; // TCP over IPv4 / IPv6
        header[14] = (byte)(length >> 8);
        header[15] = (byte)length;
        var offset = 16;
        src.TryWriteBytes(header.AsSpan(offset, addressLength), out _);
        offset += addressLength;
        dst.TryWriteBytes(header.AsSpan(offset, addressLength), out _);
        offset += addressLength;
        header[offset++] = (byte)(source.Port >> 8);
        header[offset++] = (byte)source.Port;
        header[offset++] = (byte)(destination.Port >> 8);
        header[offset] = (byte)destination.Port;
        return header;
    }

    /// <summary>
    ///     A v1 PROXY header, the human-readable form a load balancer or CDN frontend expects on a
    ///     cleartext TCP hop: <c>PROXY TCP4 192.0.2.1 198.51.100.2 56324 443\r\n</c>.
    ///     <para>
    ///         The family token is derived from the addresses, not guessed: two IPv4 endpoints produce
    ///         <c>TCP4</c>, and anything else produces <c>TCP6</c> with both addresses rendered as IPv6
    ///         (an IPv4 endpoint is mapped) so the receiver always sees two addresses of one family.
    ///         Without both endpoints the header is <c>PROXY UNKNOWN\r\n</c>, the v1 way of saying "use the
    ///         real socket peer", which is what the specification requires for an unknown source.
    ///     </para>
    /// </summary>
    /// <param name="source">The client endpoint, or <see langword="null" /> when unknown.</param>
    /// <param name="destination">The proxy endpoint, or <see langword="null" /> when unknown.</param>
    /// <returns>The ASCII header including the trailing CRLF.</returns>
    public static byte[] BuildV1(IPEndPoint? source, IPEndPoint? destination)
    {
        if (source is null || destination is null) return "PROXY UNKNOWN\r\n"u8.ToArray();

        var src = Normalize(source.Address);
        var dst = Normalize(destination.Address);
        var v4 = src.AddressFamily == AddressFamily.InterNetwork && dst.AddressFamily == AddressFamily.InterNetwork;
        if (!v4)
        {
            src = ToV6(src);
            dst = ToV6(dst);
        }

        var line = string.Concat(
            v4 ? "PROXY TCP4 " : "PROXY TCP6 ",
            src.ToString(),
            " ",
            dst.ToString(),
            " ",
            source.Port.ToString(CultureInfo.InvariantCulture),
            " ",
            destination.Port.ToString(CultureInfo.InvariantCulture),
            "\r\n");

        // A compliant receiver rejects a longer line; the only way to exceed the bound with valid
        // input is a full-length IPv6 pair, which is 107 bytes exactly. Guard anyway so a caller can
        // never emit a preamble that a strict peer drops.
        if (line.Length > MaxV1LineLength) return "PROXY UNKNOWN\r\n"u8.ToArray();

        return Encoding.ASCII.GetBytes(line);
    }

    /// <summary>
    ///     True when a v1 header can be built for these endpoints: both present, both ports in range.
    /// </summary>
    /// <param name="source">The client endpoint.</param>
    /// <param name="destination">The proxy endpoint.</param>
    /// <returns><see langword="true" /> when <see cref="BuildV1" /> would produce a TCP4/TCP6 line.</returns>
    public static bool CanWriteV1(IPEndPoint? source, IPEndPoint? destination) =>
        source is { Port: >= 1 and <= 65535 } && destination is { Port: >= 1 and <= 65535 };

    private static byte[] BuildLocal()
    {
        var header = new byte[16];
        V2Signature.CopyTo(header);
        header[12] = 0x20; // version 2, LOCAL
        return header;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress ToV6(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork ? address.MapToIPv6() : address;
}
