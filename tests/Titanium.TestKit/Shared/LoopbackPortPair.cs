using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Titanium.TestKit.Shared;

internal sealed class LoopbackPortPair : IDisposable
{
    internal const int DynamicPortFloor = 49152;
    internal const int DynamicPortCeiling = 65535;
    internal const int DefaultMaxAttempts = 64;

    private TcpListener? tcp;
    private Socket? udp;

    private LoopbackPortPair(TcpListener tcp, Socket udp, int port)
    {
        this.tcp = tcp;
        this.udp = udp;
        Port = port;
    }

    public int Port { get; }

    public TcpListener Tcp => tcp ?? throw new ObjectDisposedException(nameof(LoopbackPortPair));

    public Socket Udp => udp ?? throw new ObjectDisposedException(nameof(LoopbackPortPair));

    public static LoopbackPortPair Bind(int maxAttempts = DefaultMaxAttempts)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        Exception? lastFailure = null;
        var tried = new HashSet<int>();
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            TcpListener? listener = null;
            Socket? socket = null;
            int port;
            try
            {
                if (attempt == 0)
                {
                    listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    port = ((IPEndPoint)listener.LocalEndpoint).Port;
                }
                else
                {
                    port = NextUntriedPort(tried);
                    listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                }
            }
            catch (SocketException ex)
            {
                lastFailure = ex;
                Stop(listener);
                continue;
            }

            tried.Add(port);
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return new LoopbackPortPair(listener, socket, port);
            }
            catch (SocketException ex)
            {
                lastFailure = ex;
                socket?.Dispose();
                Stop(listener);
            }
            catch
            {
                socket?.Dispose();
                Stop(listener);
                throw;
            }
        }

        throw new InvalidOperationException(
            $"Could not bind TCP and UDP on the same loopback port after {maxAttempts} attempts."
            + (lastFailure is null ? string.Empty : $" Last error: {lastFailure.Message}"),
            lastFailure);
    }

    public TcpListener DetachTcp()
    {
        var listener = Tcp;
        tcp = null;
        return listener;
    }

    public Socket DetachUdp()
    {
        var socket = Udp;
        udp = null;
        return socket;
    }

    public void Dispose()
    {
        var socket = udp;
        udp = null;
        socket?.Dispose();
        Stop(tcp);
        tcp = null;
    }

    private static int NextUntriedPort(HashSet<int> tried)
    {
        while (true)
        {
            var port = Random.Shared.Next(DynamicPortFloor, DynamicPortCeiling + 1);
            if (tried.Add(port))
                return port;
        }
    }

    private static void Stop(TcpListener? listener)
    {
        if (listener is null)
            return;

        try
        {
            listener.Stop();
        }
        catch
        {
        }
    }
}
