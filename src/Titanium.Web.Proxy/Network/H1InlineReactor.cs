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

    /// <summary>
    ///     Exchanges the inline path relayed end to end, and connections it refused and handed to the session path.
    ///     Both are process-wide because the shards are; they exist so a test can tell which path served a request
    ///     instead of inferring it from timing. The storage is shared with the Darwin reactor, so one number per host
    ///     describes whichever backend is running.
    /// </summary>
    internal static long Exchanges => Volatile.Read(ref H1InlineCounters.Exchanges);

    internal static long Handoffs => Volatile.Read(ref H1InlineCounters.Handoffs);

    internal static void ResetCounters()
    {
        H1InlineCounters.Reset();
    }

    /// <summary>Shard threads that are currently running, so a stop can be shown to have joined them.</summary>
    internal static int RunningThreads => Volatile.Read(ref H1InlineCounters.RunningThreads);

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

    /// <summary>
    ///     Shard count for this host. One shard per logical processor is the throughput default, but an SMT sibling
    ///     pair shares one core's L1/L2 and the kernel bounces between them, so the count is capped at the physical
    ///     core count where that is known, and at <see cref="MaxShards" /> regardless. A 4-vCPU host keeps all four.
    ///     <para>
    ///         <c>TITANIUM_INLINE_SHARDS</c> overrides the result. It exists so the shard count can be measured against
    ///         a real workload instead of assumed, and it is not a benchmark-only shortcut: the default is the shipped
    ///         policy and nothing in the hot path reads it.
    ///     </para>
    /// </summary>
    internal const int MaxShards = 8;

    internal const string ShardCountEnvironmentVariable = "TITANIUM_INLINE_SHARDS";

    internal static int RecommendedShardCount()
    {
        if (Environment.GetEnvironmentVariable(ShardCountEnvironmentVariable) is { Length: > 0 } configured
            && int.TryParse(configured, out var forced)
            && forced > 0)
        {
            return Math.Clamp(forced, 1, 256);
        }

        var logical = Environment.ProcessorCount;
        if (logical <= 0)
        {
            return 1;
        }

        var physical = PhysicalCoreCount();
        var count = physical > 0 ? Math.Min(logical, physical) : logical;
        return Math.Clamp(count, 1, MaxShards);
    }

    /// <summary>
    ///     Physical (non-SMT) core count from <c>/proc/cpuinfo</c>, or <c>0</c> when it cannot be determined. One
    ///     file read at listener start, never per connection, so it costs nothing in the hot path.
    /// </summary>
    private static int PhysicalCoreCount()
    {
        try
        {
            var coresPerSocket = 0;
            var sockets = 0;
            var lastSocket = int.MinValue;
            foreach (var line in System.IO.File.ReadLines("/proc/cpuinfo"))
            {
                // "cpu cores : 6" is repeated per logical CPU; the first value describes the socket layout.
                if (coresPerSocket == 0 && line.StartsWith("cpu cores", StringComparison.Ordinal))
                {
                    coresPerSocket = ParseAfterColon(line);
                }
                else if (line.StartsWith("physical id", StringComparison.Ordinal))
                {
                    // Count distinct sockets rather than trusting a "sockets" header that not every kernel emits.
                    var id = ParseAfterColon(line);
                    if (id != lastSocket)
                    {
                        sockets = Math.Max(sockets + 1, 1);
                        lastSocket = id;
                    }
                }
            }

            if (coresPerSocket <= 0)
            {
                return 0;
            }

            var physical = Math.Max(sockets, 1) * coresPerSocket;
            return physical > 0 && physical <= Environment.ProcessorCount ? physical : 0;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static int ParseAfterColon(string line)
    {
        var separator = line.IndexOf(':');
        return separator > 0 && int.TryParse(line[(separator + 1)..].Trim(), out var value) ? value : 0;
    }

    /// <summary>Starts one shard per recommended processor slot. Returns null when the bind fails.</summary>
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

    /// <summary>
    ///     Closes every shard's listening socket so the reactor takes no new connections while the connections it
    ///     already serves keep running. Called when the server starts draining; the shards are woken so this happens
    ///     immediately rather than on the next client that happens to arrive.
    /// </summary>
    internal void BeginDrain()
    {
        foreach (var shard in _shards)
        {
            shard.Wake();
        }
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
            Kernel = new LinuxEpollKernel(this);
            Target = new H1InlineRelayTarget(reactor._endpoint.Lane, reactor._endpoint.EndPoint,
                reactor._endpoint.TryDialOrigin);
            _events = GC.AllocateUninitializedArray<byte>(
                LinuxEpollNative.WaitSlots * LinuxEpollNative.EventStride, pinned: true);
        }

        /// <summary>
        ///     This shard's descriptor operations as the shared relay sees them. Created once per shard, because it only
        ///     forwards to this shard's own kernel objects.
        /// </summary>
        internal IH1InlineKernel Kernel { get; }

        /// <summary>The lane, endpoint, and origin dial this shard relays for, built once per shard.</summary>
        internal H1InlineRelayTarget Target { get; }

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
            // Counted so a stop can be shown to have joined every shard, not merely asked them to stop.
            Interlocked.Increment(ref H1InlineCounters.RunningThreads);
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

        /// <summary>
        ///     Closes this shard's listening socket so it takes no new connections, leaving the connections it already
        ///     serves untouched. Closing is deliberate: during a handover a successor process is listening on the same
        ///     port, and closing hands new clients to it instead of swallowing them here.
        /// </summary>
        internal void CloseListenerForDrain()
        {
            var listener = _listener;
            if (listener < 0)
            {
                return;
            }

            // Detach before closing so a later event for this descriptor cannot try to accept on a recycled number.
            LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, listener, 0, 0);
            _listener = -1;
            LinuxEpollNative.Close(listener);
        }

        private unsafe void Loop()
        {
            fixed (byte* events = _events)
            {
                try
                {
                    while (Volatile.Read(ref _reactor._stop) == 0)
                    {
                        var count = LinuxEpollNative.EpollWait(_epoll, events, LinuxEpollNative.WaitSlots, -1);
                        if (count <= 0)
                        {
                            // EINTR is ordinary; any other error is retried rather than spinning harder, because the
                            // shard has no way to re-create its epoll set without losing every connection on it.
                            continue;
                        }

                        for (var i = 0; i < count; i++)
                        {
                            var slot = events + (i * LinuxEpollNative.EventStride);
                            var descriptor = (int)LinuxEpollNative.ReadData(slot);
                            var mask = LinuxEpollNative.ReadEvents(slot);
                            DispatchGuarded(descriptor, mask);
                        }
                    }
                }
                catch (Exception)
                {
                    // A shard must never die with its listener still bound: SO_REUSEPORT keeps handing this shard new
                    // connections, and with no thread accepting them each client would wait until its own timeout.
                    // Leaving the loop closes the listener in the cleanup below, so the kernel sends those clients to
                    // a live shard instead of into a black hole.
                }
            }

            foreach (var connection in new List<H1InlineConnection>(_connections.Values))
            {
                connection.Close();
            }

            _connections.Clear();
            CloseResources();
            Interlocked.Decrement(ref H1InlineCounters.RunningThreads);
        }

        /// <summary>
        ///     Runs one event, turning a per-connection failure into that connection closing. A malformed request must
        ///     cost one client, never the whole shard.
        /// </summary>
        private void DispatchGuarded(int descriptor, uint mask)
        {
            try
            {
                Dispatch(descriptor, mask);
            }
            catch (Exception)
            {
                if (_connections.TryGetValue(descriptor, out var connection))
                {
                    Detach(connection, connection.Client, connection.Origin);
                    connection.Close();
                }
            }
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

                // A wake is also how a drain reaches a shard that has no traffic: without this the listener would stay
                // open until the next client arrived, which is exactly the client a drain must not take.
                if (_reactor.Server.IsDrainingNewConnections)
                {
                    CloseListenerForDrain();
                }

                return;
            }

            if (_listener >= 0 && descriptor == _listener)
            {
                AcceptAll();
                return;
            }

            if (_connections.TryGetValue(descriptor, out var connection))
            {
                connection.OnEvent(descriptor, ToReady(mask));
            }
        }

        /// <summary>
        ///     Translates an <c>epoll</c> event word into the readiness the shared relay understands. An error or hang-up
        ///     with nothing readable is the descriptor being gone; one that still reports readability is left to the
        ///     read, which is where a half-close becomes a zero-byte result.
        /// </summary>
        private static H1InlineReady ToReady(uint mask)
        {
            var ready = H1InlineReady.None;
            if ((mask & LinuxEpollNative.EpollIn) != 0)
            {
                ready |= H1InlineReady.Read;
            }

            if ((mask & LinuxEpollNative.EpollOut) != 0)
            {
                ready |= H1InlineReady.Write;
            }

            if ((mask & (LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup)) != 0
                && (mask & LinuxEpollNative.EpollIn) == 0)
            {
                ready |= H1InlineReady.Closed;
            }

            return ready;
        }

        private unsafe void AcceptAll()
        {
            while (true)
            {
                // A draining server must stop taking new connections, but it must not swallow them either: during a
                // handover another process is already listening on the same port through SO_REUSEPORT, and accepting
                // then closing would steal a connection the successor would have served. Closing this shard's
                // listener hands those clients to whoever is still listening, and when nobody is, the kernel refuses
                // the connect outright — the refusal an orderly drain should produce.
                if (_reactor.Server.IsDrainingNewConnections)
                {
                    CloseListenerForDrain();
                    return;
                }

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

                // Configuration can change after the listener starts, so confirm the lane still describes this
                // listener before relaying anything. A listener that now needs a rewrite hands the connection over.
                if (!_reactor._endpoint.LaneStillApplies())
                {
                    _reactor.Server.QueueInlineHandOff(_reactor._endpoint.EndPoint, client,
                        H1InlineHandoffReason.RequiresRewrite);
                    continue;
                }

                H1InlineNative.PrepareDescriptor(client);
                var connection = new H1InlineConnection(Kernel, _reactor.Server, Target, client);
                _connections[client] = connection;
                if (!connection.Register())
                {
                    _connections.Remove(client);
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
        ///     Re-keys a connection that dialed a replacement origin descriptor, so a later event for the new
        ///     descriptor resolves to this connection.
        /// </summary>
        internal void Attach(H1InlineConnection connection, int client, int origin)
        {
            _connections[client] = connection;
            _connections[origin] = connection;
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
