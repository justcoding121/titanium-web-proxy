using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.ProxySocket;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>Command octets shared by both SOCKS versions.</summary>
internal static class SocksCommand
{
    internal const byte Connect = 0x01;
    internal const byte Bind = 0x02;
    internal const byte UdpAssociate = 0x03;
}

/// <summary>
///     Builds and parses SOCKS4/SOCKS5 request and reply frames for the upstream client. The downstream
///     listener reads the same formats, so both directions share one definition of the wire layout.
/// </summary>
internal static class SocksFrames
{
    /// <summary>
    ///     Builds a SOCKS4 request. A non-literal host is sent in the SOCKS4a form (<c>0.0.0.1</c> plus a
    ///     NUL-terminated domain), which is what lets a SOCKS4 client ask the server to resolve the name.
    /// </summary>
    internal static byte[] BuildSocks4Request(byte command, string host, int port, string userId)
    {
        var user = Encoding.ASCII.GetBytes(userId ?? string.Empty);
        var domain = IPAddress.TryParse(host, out _) ? null : Encoding.ASCII.GetBytes(host);
        var length = 9 + user.Length + (domain is null ? 0 : domain.Length + 1);
        var frame = new byte[length];
        frame[0] = 4;
        frame[1] = command;
        frame[2] = (byte)(port >> 8);
        frame[3] = (byte)port;

        if (domain is null)
        {
            IPAddress.Parse(host).GetAddressBytes().CopyTo(frame, 4);
        }
        else
        {
            // SOCKS4a: 0.0.0.x with a non-zero x means "resolve the domain that follows USERID".
            frame[7] = 1;
        }

        user.CopyTo(frame, 8);
        if (domain is not null) domain.CopyTo(frame, 9 + user.Length);
        return frame;
    }

    /// <summary>Builds a SOCKS5 request, using the domain form for a non-literal host.</summary>
    internal static byte[] BuildSocks5Request(byte command, string host, int port)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            var bytes = address.GetAddressBytes();
            var frame = new byte[4 + bytes.Length + 2];
            frame[0] = 5;
            frame[1] = command;
            frame[3] = bytes.Length == 16 ? (byte)4 : (byte)1;
            bytes.CopyTo(frame, 4);
            frame[^2] = (byte)(port >> 8);
            frame[^1] = (byte)port;
            return frame;
        }

        var name = Encoding.ASCII.GetBytes(host);
        if (name.Length > 255)
            throw new ProxyException("SOCKS5 target host name exceeds the 255-octet domain field.");

        var request = new byte[4 + 1 + name.Length + 2];
        request[0] = 5;
        request[1] = command;
        request[3] = 3;
        request[4] = (byte)name.Length;
        name.CopyTo(request, 5);
        request[^2] = (byte)(port >> 8);
        request[^1] = (byte)port;
        return request;
    }

    /// <summary>Reads a SOCKS4 reply (8 bytes) and returns the reply code and the bound endpoint.</summary>
    internal static async Task<(bool Ok, byte Code, IPEndPoint? Bound)> ReadSocks4ReplyAsync(Stream stream,
        CancellationToken cancellationToken)
    {
        var frame = new byte[8];
        if (!await SocksIo.ReadExactAsync(stream, frame, 0, frame.Length, cancellationToken).ConfigureAwait(false))
            return (false, 0, null);

        var code = frame[1];
        var port = (frame[2] << 8) | frame[3];
        var address = new IPAddress(frame.AsSpan(4, 4));
        if (code != SocksReplies.Socks4Granted) return (true, code, null);

        return (true, code, new IPEndPoint(address, port));
    }

    /// <summary>
    ///     Reads a SOCKS5 reply, consuming the whole <c>BND.ADDR</c>/<c>BND.PORT</c> tail so the stream stays
    ///     framed for the payload that follows. Returns the reply code and the bound endpoint.
    /// </summary>
    internal static async Task<(bool Ok, byte Code, IPEndPoint? Bound)> ReadSocks5ReplyAsync(Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await SocksIo.ReadExactAsync(stream, header, 0, header.Length, cancellationToken).ConfigureAwait(false))
            return (false, 0, null);

        if (header[0] != 5) throw new ProxyException("SOCKS5 reply has an unexpected version.");

        var code = header[1];
        switch (header[3])
        {
            case 1:
            {
                var tail = new byte[6];
                if (!await SocksIo.ReadExactAsync(stream, tail, 0, tail.Length, cancellationToken)
                        .ConfigureAwait(false))
                    return (false, code, null);

                return (true, code, new IPEndPoint(new IPAddress(tail.AsSpan(0, 4)), (tail[4] << 8) | tail[5]));
            }
            case 4:
            {
                var tail = new byte[18];
                if (!await SocksIo.ReadExactAsync(stream, tail, 0, tail.Length, cancellationToken)
                        .ConfigureAwait(false))
                    return (false, code, null);

                return (true, code, new IPEndPoint(new IPAddress(tail.AsSpan(0, 16)), (tail[16] << 8) | tail[17]));
            }
            case 3:
            {
                var lengthByte = await SocksIo.ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
                if (lengthByte is null) return (false, code, null);

                var tail = new byte[lengthByte.Value + 2];
                if (!await SocksIo.ReadExactAsync(stream, tail, 0, tail.Length, cancellationToken)
                        .ConfigureAwait(false))
                    return (false, code, null);

                return (true, code, null);
            }
            default:
                throw new ProtocolViolationException("SOCKS5 reply names an unsupported address type.");
        }
    }
}
