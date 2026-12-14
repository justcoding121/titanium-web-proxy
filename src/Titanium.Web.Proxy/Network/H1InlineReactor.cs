using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Titanium.Quic.UdpOffload;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Shard-local inline HTTP/1 reactor for an eligible plain reverse-proxy listener.
///     <para>
///         Each shard owns an <c>SO_REUSEPORT</c> listener and a single <c>epoll_wait</c> loop, so a relayed exchange
///         costs no thread-pool hop. Any connection that is not a simple keep-alive exchange is handed to the
///         session path with nothing consumed.
///     </para>
/// </summary>
internal sealed class H1InlineReactor
{
    private readonly H1InlineEndpoint _endpoint;
    private readonly Shard[] _shards;
    private int _stop;

    private H1InlineReactor(ProxyServer server, H1InlineEndpoint endpoint, int shardCount)
    {
        Server = server;
        _endpoint = endpoint;
        _shards = new Shard[shardCount];
        for (var i = 0; i < shardCount; i++)
        {
            _shards[i] = new Shard(this, i);
        }
    }

    internal ProxyServer Server { get; }

    internal H1InlineEndpoint EndPoint => _endpoint;

    internal int ShardCount => _shards.Length;

    /// <summary>Starts one shard per processor. Returns null when the bind fails, so the session path keeps the port.</summary>
    internal static H1InlineReactor? TryStart(ProxyServer server, H1InlineEndpoint endpoint, int shardCount)
    {
        if (!OperatingSystem.IsLinux() || shardCount <= 0)
        {
            return null;
        }

        var reactor = new H1InlineReactor(server, endpoint, shardCount);
        for (var i = 0; i < shardCount; i++)
        {
            if (!reactor._shards[i].TryBind())
            {
                // A partial bind must not leave the port half-owned: release every shard already bound.
                for (var j = 0; j < i; j++)
                {
                    reactor._shards[j].CloseResources();
                }

                return null;
            }

            if (i == 0)
            {
                // An ephemeral port is resolved by the first bind; every other shard must reuse that exact
                // port, or the listener would appear on N different ports instead of one.
                endpoint.AdoptPort(reactor._shards[0].BoundPort);
            }
        }

        foreach (var shard in reactor._shards)
        {
            shard.StartThread();
        }

        return reactor;
    }

    internal void Stop()
    {
        if (Interlocked.Exchange(ref _stop, 1) != 0)
        {
            return;
        }

        foreach (var shard in _shards)
        {
            shard.Wake();
        }

        foreach (var shard in _shards)
        {
            shard.JoinThread();
        }
    }

    internal sealed class Shard
    {
        private readonly Dictionary<int, H1InlineConnection> _connections = new(256);
        private readonly H1InlineReactor _reactor;
        private readonly int _index;
        private readonly byte[] _events;

        private int _listener = -1;
        private int _epoll = -1;
        private int _wake = -1;
        private Thread? _thread;

        internal Shard(H1InlineReactor reactor, int index)
        {
            _reactor = reactor;
            _index = index;
            _events = GC.AllocateUninitializedArray<byte>(
                LinuxEpollNative.WaitSlots * LinuxEpollNative.EventStride, pinned: true);
        }

        internal bool TryBind()
        {
            var listener = H1InlineNative.Socket(H1InlineNative.AfInet, H1InlineNative.SockStream, 0);
            if (listener < 0)
            {
                return false;
            }

            var one = 1;
            unsafe
            {
                H1InlineNative.SetSockOpt(listener, H1InlineNative.SolSocket, H1InlineNative.SoReuseAddr, &one, sizeof(int));
                H1InlineNative.SetSockOpt(listener, H1InlineNative.SolSocket, H1InlineNative.SoReusePort, &one, sizeof(int));
            }

            Span<byte> address = stackalloc byte[16];
            _reactor._endpoint.ListenAddress.CopyTo(address);
            int bound;
            unsafe
            {
                fixed (byte* pointer = address)
                {
                    bound = H1InlineNative.Bind(listener, pointer, 16);
                }
            }

            if (bound != 0 || H1InlineNative.Listen(listener, 4096) != 0)
            {
                LinuxEpollNative.Close(listener);
                return false;
            }

            var flags = H1InlineNative.Fcntl(listener, H1InlineNative.FGetFl, 0);
            if (flags >= 0)
            {
                H1InlineNative.Fcntl(listener, H1InlineNative.FSetFl, flags | H1InlineNative.ONonBlock);
            }

            var epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
            if (epoll < 0)
            {
                LinuxEpollNative.Close(listener);
                return false;
            }

            var wake = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
            if (wake < 0)
            {
                LinuxEpollNative.Close(epoll);
                LinuxEpollNative.Close(listener);
                return false;
            }

            // Register with the descriptor itself as the event data. Dispatch compares the event data against the
            // listener/wake descriptors, so a sentinel value here would never match and accept would never run.
            // Level-triggered, matching the connection descriptors: an accept backlog stays readable until drained.
            if (LinuxEpollNative.Control(epoll, LinuxEpollNative.EpollCtlAdd, wake,
                    (uint)LinuxEpollNative.EpollIn, (ulong)wake) != 0
                || LinuxEpollNative.Control(epoll, LinuxEpollNative.EpollCtlAdd, listener,
                    (uint)LinuxEpollNative.EpollIn, (ulong)listener) != 0)
            {
                LinuxEpollNative.Close(wake);
                LinuxEpollNative.Close(epoll);
                LinuxEpollNative.Close(listener);
                return false;
            }

            _listener = listener;
            _epoll = epoll;
            _wake = wake;

            // An ephemeral bind (port 0) resolves here; the reactor then pins every other shard to this port.
            BoundPort = GetsocknamePort(listener);
            return true;
        }

        internal int BoundPort { get; private set; }

        private static unsafe int GetsocknamePort(int descriptor)
        {
            Span<byte> address = stackalloc byte[16];
            int length = 16;
            fixed (byte* pointer = address)
            {
                if (H1InlineNative.GetSockName(descriptor, pointer, &length) != 0)
                {
                    return 0;
                }
            }

            // sin_port is network byte order.
            return (address[2] << 8) | address[3];
        }

        internal void StartThread()
        {
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "titanium-inline-h1-" + _index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            _thread.Start();
        }

        internal void JoinThread()
        {
            var thread = _thread;
            if (thread is not null && thread != Thread.CurrentThread)
            {
                thread.Join();
            }
        }

        internal unsafe void Wake()
        {
            var wake = _wake;
            if (wake < 0)
            {
                return;
            }

            Span<byte> value = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(value, 1);
            fixed (byte* pointer = value)
            {
                LinuxEpollNative.Write(wake, pointer, 8);
            }
        }

        private unsafe void Loop()
        {
            fixed (byte* events = _events)
            {
                while (Volatile.Read(ref _reactor._stop) == 0)
                {
                    var count = LinuxEpollNative.EpollWait(_epoll, events, LinuxEpollNative.WaitSlots, -1);
                    if (count < 0)
                    {
                        if (Marshal.GetLastPInvokeError() == LinuxEpollNative.EIntr)
                        {
                            continue;
                        }

                        continue;
                    }

                    for (var i = 0; i < count; i++)
                    {
                        var slot = events + (i * LinuxEpollNative.EventStride);
                        var descriptor = (int)LinuxEpollNative.ReadData(slot);
                        var mask = LinuxEpollNative.ReadEvents(slot);
                        Dispatch(descriptor, mask);
                    }
                }
            }

            foreach (var connection in new List<H1InlineConnection>(_connections.Values))
            {
                connection.Close();
            }

            _connections.Clear();
            CloseResources();
        }

        internal void CloseResources()
        {
            if (_wake >= 0)
            {
                LinuxEpollNative.Close(_wake);
                _wake = -1;
            }

            if (_epoll >= 0)
            {
                LinuxEpollNative.Close(_epoll);
                _epoll = -1;
            }

            if (_listener >= 0)
            {
                LinuxEpollNative.Close(_listener);
                _listener = -1;
            }
        }

        private unsafe void Dispatch(int descriptor, uint mask)
        {
            if (descriptor == _wake)
            {
                Span<byte> sink = stackalloc byte[8];
                fixed (byte* pointer = sink)
                {
                    while (LinuxEpollNative.Read(_wake, pointer, 8) > 0)
                    {
                    }
                }

                return;
            }

            if (descriptor == _listener)
            {
                AcceptAll();
                return;
            }

            if (_connections.TryGetValue(descriptor, out var connection))
            {
                connection.OnEvent(descriptor, mask);
            }
        }

        private unsafe void AcceptAll()
        {
            while (true)
            {
                var client = H1InlineNative.Accept4(_listener, null, null, H1InlineNative.ONonBlock);
                if (client < 0)
                {
                    return;
                }

                if (!_reactor.Server.TryAdmitInlineClient(_reactor._endpoint.EndPoint))
                {
                    LinuxEpollNative.Close(client);
                    continue;
                }

                H1InlineNative.PrepareDescriptor(client);
                var origin = _reactor._endpoint.TryDialOrigin();
                if (origin < 0)
                {
                    _reactor.Server.ReleaseInlineClient(_reactor._endpoint.EndPoint);
                    LinuxEpollNative.Close(client);
                    continue;
                }

                H1InlineNative.PrepareDescriptor(origin);
                var connection = new H1InlineConnection(this, _reactor, client, origin);
                _connections[client] = connection;
                _connections[origin] = connection;
                if (!connection.Register())
                {
                    _connections.Remove(client);
                    _connections.Remove(origin);
                    connection.Close();
                }
            }
        }

        internal bool Register(int descriptor, uint events) =>
            LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, descriptor, events, (ulong)descriptor) == 0;

        internal bool Modify(int descriptor, uint events) =>
            LinuxEpollNative.Control(_epoll, 3, descriptor, events, (ulong)descriptor) == 0;

        internal void Detach(H1InlineConnection connection)
        {
            Detach(connection, connection.Client, connection.Origin);
        }

        /// <summary>
        ///     Removes both descriptors from the table and the epoll set. Takes them explicitly because a handoff
        ///     clears the connection's own fields before detaching, and a nulled descriptor would leave stale
        ///     entries behind.
        /// </summary>
        internal void Detach(H1InlineConnection connection, int client, int origin)
        {
            if (client >= 0)
            {
                _connections.Remove(client);
                LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, client, 0, 0);
            }

            if (origin >= 0)
            {
                _connections.Remove(origin);
                LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, origin, 0, 0);
            }
        }
    }
}
