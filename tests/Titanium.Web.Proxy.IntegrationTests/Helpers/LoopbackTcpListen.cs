using System;
using System.Net;
using System.Net.Sockets;

namespace Titanium.Web.Proxy.IntegrationTests.Helpers;

/// <summary>
///     TCP listeners on <c>127.0.0.1</c> and <c>::1</c> at one port.
///     The parameterless port factory binds every interface, and Windows Firewall prompts for that.
/// </summary>
internal static class LoopbackTcpListen
{
    public static TcpListener[] Start()
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            // Probe random ports instead of bind(0): the OS allocates ephemeral ports sequentially,
            // so a UDP exclusion range or a leftover UDP socket can make every sequential candidate
            // unusable when a test needs TCP and UDP (QUIC or a blackhole) on the same port.
            var port = Random.Shared.Next(49152, 65536);
            if (!IsLoopbackUdpPortFree(port))
                continue;

            var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
            try
            {
                v6.Start();
            }
            catch (SocketException)
            {
                v6.Stop();
                continue;
            }

            var v4 = new TcpListener(IPAddress.Loopback, port);
            try
            {
                v4.Start();
                return new[] { v6, v4 };
            }
            catch (SocketException)
            {
                v6.Stop();
                v4.Stop();
            }
        }

        throw new InvalidOperationException("Could not bind 127.0.0.1 and ::1 to the same port.");
    }

    private static bool IsLoopbackUdpPortFree(int port)
    {
        return CanBindUdp(IPAddress.Loopback, port)
               && (!Socket.OSSupportsIPv6 || CanBindUdp(IPAddress.IPv6Loopback, port));
    }

    private static bool CanBindUdp(IPAddress address, int port)
    {
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(address, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
