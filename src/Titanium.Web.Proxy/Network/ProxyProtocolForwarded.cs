using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Titanium.Web.Proxy.Network;

/// <summary>Hands a parsed PROXY client address from the accept loop to the connection.</summary>
internal static class ProxyProtocolForwarded
{
    private static int _count;
    private static readonly ConditionalWeakTable<Socket, StrongBox<IPEndPoint>> Table = new();

    private static int _headerCount;
    private static readonly ConditionalWeakTable<Socket, StrongBox<ProxyProtocolHeader>> Headers = new();

    public static void Remember(Socket socket, IPEndPoint client)
    {
        Table.Remove(socket);
        Table.Add(socket, new StrongBox<IPEndPoint>(client));
        Interlocked.Increment(ref _count);
    }

    /// <summary>
    ///     Remembers the full preamble so the session can read the TLVs (ALPN, authority, TLS state,
    ///     network namespace) without re-reading the socket. Only called when the preamble carried TLVs.
    /// </summary>
    /// <param name="socket">The client socket.</param>
    /// <param name="header">The decoded preamble.</param>
    public static void RememberHeader(Socket socket, ProxyProtocolHeader header)
    {
        Headers.Remove(socket);
        Headers.Add(socket, new StrongBox<ProxyProtocolHeader>(header));
        Interlocked.Increment(ref _headerCount);
    }

    public static bool TryTake(Socket socket, out IPEndPoint? client)
    {
        client = null;
        if (Volatile.Read(ref _count) == 0)
        {
            return false;
        }

        if (!Table.TryGetValue(socket, out var box))
        {
            return false;
        }

        Table.Remove(socket);
        Interlocked.Decrement(ref _count);
        client = box.Value;
        return client is not null;
    }

    /// <summary>
    ///     Takes the remembered preamble for a socket, or <see langword="null" /> when it carried none.
    /// </summary>
    /// <param name="socket">The client socket.</param>
    /// <param name="header">The remembered preamble.</param>
    /// <returns><see langword="true" /> when a preamble with TLVs was recorded.</returns>
    public static bool TryTakeHeader(Socket socket, out ProxyProtocolHeader? header)
    {
        header = null;
        if (Volatile.Read(ref _headerCount) == 0)
        {
            return false;
        }

        if (!Headers.TryGetValue(socket, out var box))
        {
            return false;
        }

        Headers.Remove(socket);
        Interlocked.Decrement(ref _headerCount);
        header = box.Value;
        return header is not null;
    }

    /// <summary>
    ///     Takes the remembered preamble directly from a connection, without a socket handle.
    /// </summary>
    /// <param name="connection">The client connection.</param>
    /// <returns>The preamble, or <see langword="null" />.</returns>
    public static ProxyProtocolHeader? TakeHeader(Network.Tcp.TcpClientConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var socket = connection.ClientSocket;
        return socket is not null && TryTakeHeader(socket, out var header) ? header : null;
    }
}
