using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>One decapsulated datagram relayed by a SOCKS5 UDP ASSOCIATE server.</summary>
internal sealed class SocksUdpDatagram
{
    internal SocksUdpDatagram(IPEndPoint source, byte[] payload)
    {
        Source = source;
        Payload = payload;
    }

    /// <summary>The original sender the relay reported.</summary>
    internal IPEndPoint Source { get; }

    /// <summary>The application payload, with the SOCKS header removed.</summary>
    internal byte[] Payload { get; }
}

/// <summary>
///     A UDP ASSOCIATE relay established through an upstream SOCKS5 server (RFC 1928 §7).
///     <para>
///         The TCP control connection keeps the association alive: when either side closes it, the server
///         stops relaying. Datagrams are wrapped as <c>RSV(2) FRAG(1) ATYP(1) DST.ADDR DST.PORT DATA</c>;
///         this client sends <c>FRAG = 0</c> (fragmentation is not implemented, and a server receiving
///         fragments would have to reassemble them itself) and rejects a fragmented reply rather than
///         handing a partial payload to the caller.
///     </para>
/// </summary>
internal sealed class Socks5UdpAssociateClient : IDisposable, IAsyncDisposable
{
    private readonly Socket controlSocket;

    private readonly UdpClient relay;

    private int disposed;

    internal Socks5UdpAssociateClient(Socket controlSocket, Stream controlStream, IPEndPoint relayEndPoint)
    {
        this.controlSocket = controlSocket;
        ControlStream = controlStream;
        RelayEndPoint = relayEndPoint;

        if (relayEndPoint.AddressFamily == AddressFamily.InterNetworkV6)
        {
            relay = new UdpClient(AddressFamily.InterNetworkV6);
        }
        else
        {
            relay = new UdpClient(AddressFamily.InterNetwork);
        }

        relay.Client.Bind(new IPEndPoint(
            relayEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
    }

    /// <summary>The TCP control connection; closing it ends the association.</summary>
    internal Stream ControlStream { get; }

    /// <summary>The server's datagram relay endpoint (<c>BND.ADDR:BND.PORT</c>).</summary>
    internal IPEndPoint RelayEndPoint { get; }

    /// <summary>Local endpoint the encapsulated datagrams are sent from.</summary>
    internal IPEndPoint LocalEndPoint => (IPEndPoint)relay.Client.LocalEndPoint!;

    /// <summary>
    ///     Sends <paramref name="payload" /> to <paramref name="destination" /> through the relay.
    /// </summary>
    internal async Task SendAsync(IPEndPoint destination, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        var buffer = ArrayPool<byte>.Shared.Rent(EncapsulationLength(destination) + payload.Length);
        try
        {
            var length = WriteDatagram(buffer, destination, payload.Span);
            await relay.Client.SendToAsync(buffer.AsMemory(0, length), SocketFlags.None, RelayEndPoint,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    ///     Receives one relayed datagram, decapsulates it, and reports the original sender. Returns null when
    ///     the association ended (control channel closed or the socket was disposed) or the datagram was
    ///     malformed or fragmented.
    /// </summary>
    internal async Task<SocksUdpDatagram?> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0) return null;

        var buffer = ArrayPool<byte>.Shared.Rent(65535);
        try
        {
            var result = await relay.Client
                .ReceiveFromAsync(buffer.AsMemory(0, 65535), SocketFlags.None, new IPEndPoint(IPAddress.Any, 0),
                    cancellationToken)
                .ConfigureAwait(false);

            if (!TryDecapsulate(buffer.AsSpan(0, result.ReceivedBytes), out var source, out var payloadOffset,
                    out var payloadLength))
                return null;

            return new SocksUdpDatagram(source, buffer.AsSpan(payloadOffset, payloadLength).ToArray());
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException or SocketException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    ///     Writes the RFC 1928 §7 header for <paramref name="destination" /> and copies
    ///     <paramref name="payload" /> after it. Returns the total datagram length, or 0 when the buffer is
    ///     too small.
    /// </summary>
    internal static int WriteDatagram(Span<byte> destination, IPEndPoint target, ReadOnlySpan<byte> payload)
    {
        if (destination.Length < EncapsulationLength(target) + payload.Length) return 0;

        destination[0] = 0;
        destination[1] = 0;
        destination[2] = 0; // FRAG: fragmentation is not implemented, so every datagram stands alone.

        var headerLength = WriteAddress(destination, target);
        payload.CopyTo(destination[headerLength..]);
        return headerLength + payload.Length;
    }

    /// <summary>
    ///     Parses an encapsulated datagram. Returns <see langword="false" /> for a malformed header, a
    ///     non-zero <c>FRAG</c> (which this client will not reassemble), or an unsupported address type.
    /// </summary>
    internal static bool TryDecapsulate(ReadOnlySpan<byte> datagram, out IPEndPoint source, out int payloadOffset,
        out int payloadLength)
    {
        source = new IPEndPoint(IPAddress.Any, 0);
        payloadOffset = 0;
        payloadLength = 0;
        if (datagram.Length < 4) return false;
        if (datagram[2] != 0) return false;

        switch (datagram[3])
        {
            case 1 when datagram.Length >= 10:
                source = new IPEndPoint(new IPAddress(datagram.Slice(4, 4)), (datagram[8] << 8) | datagram[9]);
                payloadOffset = 10;
                break;
            case 4 when datagram.Length >= 22:
                source = new IPEndPoint(new IPAddress(datagram.Slice(4, 16)), (datagram[20] << 8) | datagram[21]);
                payloadOffset = 22;
                break;
            case 3 when datagram.Length >= 5:
            {
                var nameLength = datagram[4];
                if (nameLength == 0 || datagram.Length < 5 + nameLength + 2) return false;

                var name = Encoding.ASCII.GetString(datagram.Slice(5, nameLength));
                if (!IPAddress.TryParse(name, out var resolved)) resolved = IPAddress.Any;
                source = new IPEndPoint(resolved, (datagram[5 + nameLength] << 8) | datagram[6 + nameLength]);
                payloadOffset = 7 + nameLength;
                break;
            }
            default:
                return false;
        }

        payloadLength = datagram.Length - payloadOffset;
        return true;
    }

    private static int EncapsulationLength(IPEndPoint destination) =>
        destination.AddressFamily == AddressFamily.InterNetworkV6 ? 22 : 10;

    private static int WriteAddress(Span<byte> destination, IPEndPoint target)
    {
        var address = target.Address;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        destination[3] = bytes.Length == 16 ? (byte)4 : (byte)1;
        bytes.CopyTo(destination[4..]);
        destination[4 + bytes.Length] = (byte)(target.Port >> 8);
        destination[5 + bytes.Length] = (byte)target.Port;
        return 6 + bytes.Length;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        relay.Dispose();
        try
        {
            controlSocket.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // The control connection was already torn down.
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
