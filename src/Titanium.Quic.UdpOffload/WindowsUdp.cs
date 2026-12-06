using System;
using System.Net;
using System.Net.Sockets;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Windows UDP send offload. <c>UDP_SEND_MSG_SIZE</c> asks the stack to cut one large send into datagrams of the set size, so a run of equal-sized datagrams
/// costs one system call. It is a socket option, set through <see cref="Socket.SetRawSocketOption"/> with no native import.
/// </summary>
internal static class WindowsUdp
{
    /// <summary>IPPROTO_UDP.</summary>
    internal const int ProtocolUdp = 17;

    /// <summary>UDP_SEND_MSG_SIZE from ws2ipdef.h. A value of zero turns the cutting off.</summary>
    internal const int UdpSendMessageSize = 2;

    /// <summary>The most bytes one cut send may carry: the largest IPv4 UDP payload.</summary>
    internal const int MaximumSendBytes = 65507;

    /// <summary>Sets the size each piece of a large send is cut to on <paramref name="socket"/>. Zero turns it off. Returns false when the socket refuses it.</summary>
    internal static bool TrySetSegmentSize(Socket socket, int size)
    {
        try
        {
            Span<byte> value = stackalloc byte[4];
            BitConverter.TryWriteBytes(value, size);
            socket.SetRawSocketOption(ProtocolUdp, UdpSendMessageSize, value);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    // A fresh pair, so a socket that carries traffic never sees the option unless the transport asks for it. One send of 19 bytes with a piece size of 8 must
    // arrive as 8, 8, and 3, and after the size is set back to zero a send of the same bytes must arrive whole.
    internal static bool Probe()
    {
        try
        {
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var target = (IPEndPoint)receiver.LocalEndPoint!;
            var data = new byte[19];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(i + 1);
            }

            if (!TrySetSegmentSize(sender, 8))
            {
                return false;
            }

            sender.SendTo(data, target);
            var buffer = new byte[64];
            int[] expected = [8, 8, 3];
            int offset = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                if (!receiver.Poll(200_000, SelectMode.SelectRead))
                {
                    return false;
                }

                int got = receiver.Receive(buffer);
                if (got != expected[i] || !buffer.AsSpan(0, got).SequenceEqual(data.AsSpan(offset, got)))
                {
                    return false;
                }

                offset += got;
            }

            if (!TrySetSegmentSize(sender, 0))
            {
                return false;
            }

            sender.SendTo(data, target);
            return receiver.Poll(200_000, SelectMode.SelectRead) && receiver.Receive(buffer) == data.Length && !receiver.Poll(1_000, SelectMode.SelectRead);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
