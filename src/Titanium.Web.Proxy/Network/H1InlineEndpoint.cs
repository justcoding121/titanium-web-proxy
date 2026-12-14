using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Net.Sockets;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     One plain reverse-proxy listener that the inline reactor owns. It dials its own origin descriptors and
///     returns a client descriptor to the session path when a request is not a simple keep-alive exchange.
/// </summary>
internal sealed class H1InlineEndpoint
{
    private readonly TransparentBaseProxyEndPoint _endPoint;
    private readonly byte[] _originAddress = new byte[16];
    private readonly int _originPort;

    internal H1InlineEndpoint(TransparentBaseProxyEndPoint endPoint, IPAddress originAddress, int originPort)
    {
        _endPoint = endPoint;
        _originPort = originPort;
        H1InlineNative.WriteAddress(_originAddress, originAddress, originPort);

        // The listener binds the address the endpoint asked for, so 0.0.0.0 and a specific NIC both work.
        _listenAddress = new byte[16];
        H1InlineNative.WriteAddress(_listenAddress, endPoint.IpAddress, endPoint.Port);
    }

    private readonly byte[] _listenAddress;

    internal byte[] ListenAddress => _listenAddress;

    /// <summary>
    ///     Adopts the port the first shard actually bound, so an ephemeral listener (port 0) is one port for
    ///     every shard rather than one per shard.
    /// </summary>
    internal void AdoptPort(int port)
    {
        if (port <= 0 || port == _endPoint.Port)
        {
            return;
        }

        _endPoint.Port = port;
        H1InlineNative.WriteAddress(_listenAddress, _endPoint.IpAddress, port);
    }

    internal TransparentBaseProxyEndPoint EndPoint => _endPoint;

    internal int Port => _endPoint.Port;

    /// <summary>
    ///     True when this listener can run without user code: a cleartext transparent reverse listener with a
    ///     fixed literal-address forward target, no callback, and no policy the session path owns.
    /// </summary>
    internal static bool IsEligible(ProxyServer server, ProxyEndPoint endPoint, out string originHost, out int originPort)
    {
        originHost = string.Empty;
        originPort = 0;

        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        if (endPoint is not TransparentBaseProxyEndPoint transparent
            || transparent.DecryptSsl
            || transparent.ForwardHost is not { Length: > 0 } host)
        {
            return false;
        }

        // One eligibility implementation: the same predicate the asynchronous relay uses to decide whether this
        // connection can be relayed without the session path. Reusing it keeps the two paths from drifting apart.
        if (!H1FlatWireRelay.IsConnectionEligible(server, endPoint, null, null))
        {
            return false;
        }

        // A literal address only: the inline dial resolves it once, so a hostname would freeze DNS at start.
        if (!IPAddress.TryParse(host, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        originHost = host;
        originPort = transparent.ForwardPort ?? 80;
        return true;
    }

    /// <summary>Dials one origin descriptor for a fresh client pair. Returns -1 when the dial fails.</summary>
    internal unsafe int TryDialOrigin()
    {
        var origin = H1InlineNative.Socket(H1InlineNative.AfInet, H1InlineNative.SockStream, 0);
        if (origin < 0)
        {
            return -1;
        }

        int result;
        fixed (byte* pointer = _originAddress)
        {
            result = H1InlineNative.Connect(origin, pointer, 16);
        }

        if (result != 0)
        {
            LinuxEpollNative.Close(origin);
            return -1;
        }

        return origin;
    }
}
