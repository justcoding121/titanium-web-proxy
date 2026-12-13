using System;
using System.Net;
using System.Net.Sockets;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>RFC 1928 §6 reply codes.</summary>
internal static class Socks5Reply
{
    internal const byte Succeeded = 0x00;
    internal const byte GeneralFailure = 0x01;
    internal const byte ConnectionNotAllowed = 0x02;
    internal const byte NetworkUnreachable = 0x03;
    internal const byte HostUnreachable = 0x04;
    internal const byte ConnectionRefused = 0x05;
    internal const byte TtlExpired = 0x06;
    internal const byte CommandNotSupported = 0x07;
    internal const byte AddressTypeNotSupported = 0x08;

    /// <summary>
    ///     Maps a socket failure onto the RFC 1928 reply that best describes it, so a client learns why a
    ///     request failed instead of watching the tunnel disappear.
    /// </summary>
    internal static byte FromSocketError(SocketError error)
    {
        return error switch
        {
            SocketError.ConnectionRefused => ConnectionRefused,
            SocketError.ConnectionReset => ConnectionRefused,
            SocketError.HostUnreachable => HostUnreachable,
            SocketError.HostDown => HostUnreachable,
            SocketError.HostNotFound => HostUnreachable,
            SocketError.NoData => HostUnreachable,
            SocketError.NetworkUnreachable => NetworkUnreachable,
            SocketError.NetworkDown => NetworkUnreachable,
            SocketError.TimedOut => TtlExpired,
            SocketError.AddressFamilyNotSupported => AddressTypeNotSupported,
            _ => GeneralFailure
        };
    }

    /// <summary>Maps any connect failure (socket, timeout, cancellation) onto an RFC 1928 reply.</summary>
    internal static byte FromException(Exception exception)
    {
        return exception switch
        {
            SocketException socketException => FromSocketError(socketException.SocketErrorCode),
            OperationCanceledException or TimeoutException => TtlExpired,
            _ => GeneralFailure
        };
    }
}

/// <summary>Builds the SOCKS4/SOCKS5 reply frames each protocol uses to answer a request.</summary>
internal static class SocksReplies
{
    /// <summary>SOCKS4 reply code for a granted request.</summary>
    internal const byte Socks4Granted = 90;

    /// <summary>SOCKS4 reply code for a rejected or failed request.</summary>
    internal const byte Socks4Rejected = 91;

    /// <summary>
    ///     Builds an RFC 1928 reply from a bound endpoint. A null endpoint is encoded as
    ///     <c>0.0.0.0:0</c>, which is the form a failure reply carries.
    /// </summary>
    internal static byte[] BuildSocks5(byte reply, IPEndPoint? bound)
    {
        var address = bound?.Address ?? IPAddress.Any;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        var frame = new byte[4 + bytes.Length + 2];
        frame[0] = 5;
        frame[1] = reply;
        frame[2] = 0;
        frame[3] = bytes.Length == 16 ? (byte)4 : (byte)1;
        bytes.CopyTo(frame, 4);
        var port = bound?.Port ?? 0;
        frame[^2] = (byte)(port >> 8);
        frame[^1] = (byte)port;
        return frame;
    }

    /// <summary>Builds the fixed 8-byte SOCKS4 reply (<c>VN=0, CD, DSTPORT, DSTIP</c>).</summary>
    internal static byte[] BuildSocks4(byte code, IPEndPoint? bound)
    {
        var frame = new byte[8];
        frame[0] = 0;
        frame[1] = code;
        var address = bound?.Address ?? IPAddress.Any;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.AddressFamily == AddressFamily.InterNetworkV6
            ? new byte[] { 0, 0, 0, 0 }
            : address.GetAddressBytes();
        var port = bound?.Port ?? 0;
        frame[2] = (byte)(port >> 8);
        frame[3] = (byte)port;
        bytes.CopyTo(frame, 4);
        return frame;
    }
}
