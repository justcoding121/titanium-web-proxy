using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Sockets;

namespace Titanium.Web.Proxy.Network;

/// <summary>Parses a PROXY protocol v1 or v2 preamble, including the v2 TLV block.</summary>
public static class ProxyProtocolReader
{
    private static ReadOnlySpan<byte> V2Signature => [0x0d, 0x0a, 0x0d, 0x0a, 0x00, 0x0d, 0x0a, 0x51, 0x55, 0x49, 0x54, 0x0a];

    /// <summary>
    ///     Parses a preamble and returns the client endpoint v1/v2 reported.
    ///     <para>
    ///         This overload keeps the original contract: it reports only the client address, which is all
    ///         the accept loop needs to attribute a connection. Use <see cref="TryParseHeader" /> when the
    ///         TLVs (ALPN, authority, TLS state, network namespace) are also required.
    ///     </para>
    /// </summary>
    /// <param name="buffer">The buffer starting at the preamble.</param>
    /// <param name="client">The client endpoint, or <see langword="null" /> for LOCAL/UNKNOWN.</param>
    /// <param name="consumed">The number of bytes the preamble occupied.</param>
    /// <returns><see langword="true" /> when a complete, well-formed preamble was parsed.</returns>
    public static bool TryParse(ReadOnlySpan<byte> buffer, out IPEndPoint? client, out int consumed)
    {
        if (!TryParseHeader(buffer, out var header, out consumed))
        {
            client = null;
            return false;
        }

        client = header.Source;
        return true;
    }

    /// <summary>
    ///     Parses a preamble into its full form, including the v2 TLV block.
    /// </summary>
    /// <param name="buffer">The buffer starting at the preamble.</param>
    /// <param name="header">The decoded preamble.</param>
    /// <param name="consumed">The number of bytes the preamble occupied.</param>
    /// <returns><see langword="true" /> when a complete, well-formed preamble was parsed.</returns>
    public static bool TryParseHeader(ReadOnlySpan<byte> buffer, out ProxyProtocolHeader header, out int consumed)
    {
        header = Empty;
        consumed = 0;

        if (buffer.Length >= 16 && buffer.StartsWith(V2Signature))
            return TryParseV2(buffer, out header, out consumed);

        if (buffer.Length >= 6 && buffer.StartsWith("PROXY "u8))
            return TryParseV1(buffer, out header, out consumed);

        return false;
    }

    /// <summary>
    ///     Reads exactly the preamble and nothing after it, so the first application bytes (for example a TLS
    ///     ClientHello) stay in the socket. Returns false for a malformed or truncated preamble.
    /// </summary>
    public static async ValueTask<bool> TryReadAsync(Socket socket, CancellationToken cancellationToken, IPEndPoint? client = null)
    {
        _ = client;
        var buffer = new byte[536];
        if (!await ReadExactAsync(socket, buffer, 0, 6, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var total = 6;
        if (buffer.AsSpan(0, 6).SequenceEqual("PROXY "u8))
        {
            total = await ReadProxyV1LineAsync(socket, buffer, total, cancellationToken).ConfigureAwait(false);
            if (total < 0)
            {
                return false;
            }
        }
        else
        {
            total = await ReadProxyV2Async(socket, buffer, total, cancellationToken).ConfigureAwait(false);
            if (total < 0)
            {
                return false;
            }
        }

        if (!TryParseHeader(buffer.AsSpan(0, total), out var parsed, out var consumed) || consumed != total)
        {
            return false;
        }

        if (parsed.Source is not null)
        {
            ProxyProtocolForwarded.Remember(socket, parsed.Source);
        }

        if (parsed.Tlvs.Count > 0)
        {
            ProxyProtocolForwarded.RememberHeader(socket, parsed);
        }

        return true;
    }

    private static async ValueTask<int> ReadProxyV1LineAsync(
        Socket socket, byte[] buffer, int total, CancellationToken cancellationToken)
    {
        // v1 is one line of at most 107 bytes ending in CRLF. Read one byte at a time so nothing past it is consumed.
        while (total < 107)
        {
            if (!await ReadExactAsync(socket, buffer, total, 1, cancellationToken).ConfigureAwait(false))
            {
                return -1;
            }

            total++;
            if (buffer[total - 1] == (byte)'\n')
            {
                break;
            }
        }

        return total;
    }

    private static async ValueTask<int> ReadProxyV2Async(
        Socket socket, byte[] buffer, int total, CancellationToken cancellationToken)
    {
        if (!await ReadExactAsync(socket, buffer, total, 10, cancellationToken).ConfigureAwait(false))
        {
            return -1;
        }

        total = 16;
        if (!buffer.AsSpan(0, 12).SequenceEqual(V2Signature))
        {
            return -1;
        }

        var length = (buffer[14] << 8) | buffer[15];
        if (length > buffer.Length - 16 ||
            !await ReadExactAsync(socket, buffer, 16, length, cancellationToken).ConfigureAwait(false))
        {
            return -1;
        }

        return total + length;
    }

    private static async ValueTask<bool> ReadExactAsync(Socket socket, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var done = 0;
        while (done < count)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(offset + done, count - done), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            done += n;
        }

        return true;
    }

    private static bool TryParseV1(ReadOnlySpan<byte> buffer, out ProxyProtocolHeader header, out int consumed)
    {
        header = Empty;
        consumed = 0;
        var end = buffer.IndexOf("\r\n"u8);
        if (end < 0)
        {
            return false;
        }

        consumed = end + 2;
        var line = Encoding.ASCII.GetString(buffer[..end]);
        var parts = line.Split(' ');
        if (parts.Length < 2)
        {
            return false;
        }

        if (parts[1] == "UNKNOWN")
        {
            header = new ProxyProtocolHeader(false, false, null, null,
                ProxyProtocolAddressFamily.Unspecified, ProxyProtocolTransport.Unspecified);
            return true;
        }

        if (parts.Length < 6 || !IPAddress.TryParse(parts[2], out var address) ||
            !IPAddress.TryParse(parts[3], out var destinationAddress) ||
            !int.TryParse(parts[4], out var port) || !int.TryParse(parts[5], out var destinationPort))
        {
            return false;
        }

        var family = address.AddressFamily == AddressFamily.InterNetwork
            ? ProxyProtocolAddressFamily.IPv4
            : ProxyProtocolAddressFamily.IPv6;

        header = new ProxyProtocolHeader(false, true, new IPEndPoint(address, port),
            new IPEndPoint(destinationAddress, destinationPort), family, ProxyProtocolTransport.Stream);
        return true;
    }

    private static bool TryParseV2(ReadOnlySpan<byte> buffer, out ProxyProtocolHeader header, out int consumed)
    {
        header = Empty;
        consumed = 0;
        if (buffer.Length < 16)
        {
            return false;
        }

        var length = (buffer[14] << 8) | buffer[15];
        if (buffer.Length < 16 + length)
        {
            return false;
        }

        consumed = 16 + length;

        var command = buffer[12] & 0x0F;
        var familyProtocol = buffer[13];
        var family = (familyProtocol >> 4) switch
        {
            0x1 => ProxyProtocolAddressFamily.IPv4,
            0x2 => ProxyProtocolAddressFamily.IPv6,
            0x3 => ProxyProtocolAddressFamily.Unix,
            _ => ProxyProtocolAddressFamily.Unspecified,
        };

        var transport = (familyProtocol & 0x0F) switch
        {
            0x1 => ProxyProtocolTransport.Stream,
            0x2 => ProxyProtocolTransport.Datagram,
            _ => ProxyProtocolTransport.Unspecified,
        };

        // Command 0x0 is LOCAL: the preamble deliberately carries no connection information.
        var isProxyCommand = command == 0x1;
        var payload = buffer.Slice(16, length);

        IPEndPoint? source = null;
        IPEndPoint? destination = null;
        var addressLength = 0;

        if (isProxyCommand)
        {
            if (family == ProxyProtocolAddressFamily.IPv4 && length >= 12)
            {
                var address = new IPAddress(payload.Slice(0, 4));
                var destinationAddress = new IPAddress(payload.Slice(4, 4));
                var port = (payload[8] << 8) | payload[9];
                var destinationPort = (payload[10] << 8) | payload[11];
                source = new IPEndPoint(address, port);
                destination = new IPEndPoint(destinationAddress, destinationPort);
                addressLength = 12;
            }
            else if (family == ProxyProtocolAddressFamily.IPv6 && length >= 36)
            {
                var address = new IPAddress(payload.Slice(0, 16));
                var destinationAddress = new IPAddress(payload.Slice(16, 16));
                var port = (payload[32] << 8) | payload[33];
                var destinationPort = (payload[34] << 8) | payload[35];
                source = new IPEndPoint(address, port);
                destination = new IPEndPoint(destinationAddress, destinationPort);
                addressLength = 36;
            }
        }

        var tlvs = ParseTlvs(payload[addressLength..]);
        header = new ProxyProtocolHeader(true, isProxyCommand, source, destination, family, transport, tlvs);
        return true;
    }

    /// <summary>
    ///     Parses the type-length-value block that follows the addresses. A truncated or malformed
    ///     trailing entry ends the block without failing the preamble: the addresses are the part a
    ///     caller cannot do without, and every major implementation tolerates a trailing unknown TLV.
    /// </summary>
    /// <param name="block">The TLV block.</param>
    /// <returns>The parsed TLVs, in wire order.</returns>
    public static IReadOnlyList<ProxyProtocolTlv> ParseTlvs(ReadOnlySpan<byte> block)
    {
        var tlvs = new List<ProxyProtocolTlv>();
        var offset = 0;
        while (offset + 3 <= block.Length)
        {
            var type = block[offset];
            var valueLength = (block[offset + 1] << 8) | block[offset + 2];
            offset += 3;

            if (valueLength < 0 || offset + valueLength > block.Length) break;

            tlvs.Add(new ProxyProtocolTlv(type, block.Slice(offset, valueLength).ToArray()));
            offset += valueLength;
        }

        return tlvs;
    }

    private static ProxyProtocolHeader Empty { get; } = new(false, false, null, null,
        ProxyProtocolAddressFamily.Unspecified, ProxyProtocolTransport.Unspecified);
}
