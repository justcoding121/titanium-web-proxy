using System;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Titanium.Quic;

public sealed partial class ManagedQuicListener
{
    // Per placed connection. Small responses need room for a burst, not the 4 MiB listener window.
    private const int PlacedReceiveBufferBytes = 1024 * 1024;

    private const int PlacedSendBufferBytes = 256 * 1024;

    internal OneThreadLoop? PickLeastLoadedLoop()
    {
        OneThreadLoop[]? loops = _oneThreadLoops;
        if (loops is null || loops.Length == 0)
        {
            return null;
        }

        OneThreadLoop? best = null;
        int bestCount = int.MaxValue;
        for (int i = 0; i < loops.Length; i++)
        {
            OneThreadLoop? loop = loops[i];
            if (loop is null)
            {
                continue;
            }

            int count = loop.LiveConnections;
            if (count < bestCount)
            {
                bestCount = count;
                best = loop;
            }
        }

        return best;
    }

    internal bool TryPeekTracked(ReadOnlySpan<byte> datagram, out Tracked? tracked)
    {
        tracked = null;
        if (!TryDestination(datagram, out ReadOnlySpan<byte> id, out Tracked? known, out _))
        {
            return false;
        }

        if (known is not null)
        {
            tracked = known;
            return true;
        }

        Span<char> hex = id.Length <= 128 ? stackalloc char[id.Length * 2] : new char[id.Length * 2];
        Convert.TryToHexString(id, hex, out int hexLength);
        if (_connections.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(hex[..hexLength], out Tracked? found))
        {
            tracked = found;
            return true;
        }

        return false;
    }

    internal void OpenPlacedSocket(Tracked tracked, OneThreadLoop loop)
    {
        if (!H3OneThreadGate.PlaceEnabled || tracked.Removed || tracked.Session.IsDisposed)
        {
            return;
        }

        if (tracked.PlacedSocket is not null)
        {
            return;
        }

        IPEndPoint remote = tracked.Session.RemoteEndPoint;
        UdpSocketTransport socket;
        try
        {
            socket = new UdpSocketTransport(LocalEndPoint, PlacedReceiveBufferBytes, PlacedSendBufferBytes);
            socket.Socket.Blocking = false;
            socket.Socket.Connect(remote);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("h3-one-thread place open: " + ex.GetType().Name + " " + ex.Message);
            try { File.AppendAllText("/tmp/h3-loop-crash.txt", "place open: " + ex + Environment.NewLine); } catch (IOException) { }
            return;
        }

        tracked.PlacedSocket = socket;
        tracked.PlacedPeer = remote;
        int fd = (int)socket.Socket.Handle;
        loop.Register(fd, _ => loop.DrainPlaced(tracked));
        loop.NotePlaced();
        loop.DrainPlaced(tracked);
    }

    internal static bool TryGetTracked(ManagedQuicConnection connection, out Tracked? tracked) =>
        ConnectionTracked.TryGetValue(connection, out tracked);

    internal static OneThreadLoop PlaceAfterHandshake(ManagedQuicConnection connection, OneThreadLoop current)
    {
        if (!H3OneThreadGate.PlaceEnabled || !TryGetTracked(connection, out Tracked? tracked) || tracked is null)
        {
            return current;
        }

        return tracked.Owner.PlaceAfterHandshakeCore(connection, current, tracked);
    }

    private OneThreadLoop PlaceAfterHandshakeCore(ManagedQuicConnection connection, OneThreadLoop current, Tracked tracked)
    {
        OneThreadLoop chosen = PickLeastLoadedLoop() ?? current;
        if (!ReferenceEquals(chosen, current))
        {
            chosen.ReserveConnection();
            tracked.HomeLoop = chosen;
            BindConnection(connection, chosen);
            if (ReferenceEquals(H3OneThreadGate.CurrentLoop, current))
            {
                current.RemoveOwned(tracked);
            }
            else
            {
                current.Post(() => current.RemoveOwned(tracked));
            }

            chosen.Post(() =>
            {
                chosen.AddOwned(tracked);
                chosen.OpenPlacedIfNeeded(tracked);
            });
        }
        else if (ReferenceEquals(H3OneThreadGate.CurrentLoop, chosen))
        {
            chosen.OpenPlacedIfNeeded(tracked);
        }
        else
        {
            chosen.Post(() => chosen.OpenPlacedIfNeeded(tracked));
        }

        return chosen;
    }

    internal static void ClosePlacedSocket(Tracked tracked)
    {
        UdpSocketTransport? socket = tracked.PlacedSocket;
        if (socket is null)
        {
            return;
        }

        tracked.PlacedSocket = null;
        tracked.PlacedPeer = null;
        try
        {
            int fd = (int)socket.Socket.Handle;
            tracked.HomeLoop?.Unregister(fd);
        }
        catch (ObjectDisposedException)
        {
        }

        socket.Dispose();
        tracked.HomeLoop?.NoteUnplaced();
    }

    internal void HandlePlacedDatagram(Tracked tracked, ReadOnlySpan<byte> datagram, IPEndPoint remote)
    {
        if (tracked.Session.IsDisposed || tracked.Removed)
        {
            return;
        }

        IPEndPoint? placed = tracked.PlacedPeer;
        if (placed is not null && !remote.Equals(placed) && tracked.PlacedSocket is not null)
        {
            try
            {
                tracked.PlacedSocket.Socket.Connect(remote);
                tracked.PlacedPeer = remote;
                tracked.Session.SetRemote(remote);
            }
            catch (SocketException)
            {
            }
        }

        tracked.Session.SetRemote(remote);
        PathInfo path = tracked.Session.CurrentPath();
        tracked.Session.Handle(datagram, path, TimeProvider.System.GetUtcNow(), holdAcknowledgement: true);
        _ = CompleteAsync(tracked);
        OneThreadAfterConnection?.Invoke(tracked.Connection);
    }
}
