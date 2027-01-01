using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Logging;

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
    private readonly H1InlineRelayTarget _target;
    private readonly Shard[] _shards;
    private int _stop;
    private int _nextShard = -1;

    /// <summary>
    ///     Exchanges the inline path relayed end to end, and connections it refused and handed to the session path.
    ///     Both are process-wide because the shards are; they exist so a test can tell which path served a request
    ///     instead of inferring it from timing. The storage is shared with the Darwin reactor, so one number per host
    ///     describes whichever backend is running.
    /// </summary>
    internal static long Exchanges => Volatile.Read(ref H1InlineCounters.Exchanges);

    internal static long Handoffs => Volatile.Read(ref H1InlineCounters.Handoffs);

    /// <summary>Client TLS handshakes started on a shard thread, used to prove the accept path offered the socket before the handshake completed.</summary>
    internal static long HandshakesStarted => Volatile.Read(ref H1InlineCounters.HandshakesStarted);

    /// <summary>
    ///     True while a pair on this reactor owes a response. Shared storage with the Darwin reactor, so a drain asks
    ///     the same question whichever backend is running.
    /// </summary>
    internal static bool HasInFlightExchange => Volatile.Read(ref H1InlineCounters.InFlightExchanges) > 0;

    /// <summary>
    ///     Waits for the responses already in flight, then reports whether they finished. A drain uses this instead of
    ///     the connection count because an idle keep-alive connection owes nothing and must not burn the deadline.
    /// </summary>
    internal static Task<bool> BeginInlineDrainAndAwaitQuiescence(TimeSpan timeout) =>
        ProxyServer.BeginInlineDrainAndAwaitQuiescence(timeout);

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
        _target = new H1InlineRelayTarget(endpoint.Lane, endpoint.EndPoint, endpoint.TryDialOrigin,
            endpoint.RouteTable, static fd => LinuxEpollNative.Close(fd));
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
        if (!reactor.BindShards())
        {
            return null;
        }

        foreach (var shard in reactor._shards)
        {
            shard.StartThread();
        }

        return reactor;
    }

    /// <summary>
    ///     Starts a reactor that owns no listener: the session path accepts and completes the TLS handshake,
    ///     then hands each detached connection to a shard through its intake queue.
    /// </summary>
    internal static H1InlineReactor? TryStartHandoffOnly(ProxyServer server, H1InlineEndpoint endpoint, int shardCount)
    {
        if (!OperatingSystem.IsLinux() || shardCount <= 0)
        {
            return null;
        }

        var reactor = new H1InlineReactor(server, endpoint, shardCount);
        for (var i = 0; i < reactor._shards.Length; i++)
        {
            if (!reactor._shards[i].TryCreateHandoffOnly())
            {
                for (var j = 0; j <= i; j++)
                {
                    reactor._shards[j].CloseResources();
                }

                return null;
            }
        }

        foreach (var shard in reactor._shards)
        {
            shard.StartThread();
        }

        return reactor;
    }

    /// <summary>Hands a detached TLS connection to a shard by round-robin.</summary>
    internal bool OfferTls(int client, H1InlineTlsHandoff handoff)
    {
        var next = (uint)Interlocked.Increment(ref _nextShard);
        var shard = _shards[(int)(next % (uint)_shards.Length)];
        return shard.Offer(new H1InlineIntake(client, handoff));
    }

    /// <summary>
    ///     Hands an accepted client descriptor to a shard so the server TLS handshake runs on the shard loop. Returns
    ///     false when this listener must keep the session path's handshake.
    /// </summary>
    internal bool TryOfferClientHandshake(int client)
    {
        if (!OperatingSystem.IsLinux() || !Server.CanRunShardClientHandshake(_endpoint.EndPoint))
        {
            return false;
        }

        var next = (uint)Interlocked.Increment(ref _nextShard);
        var shard = _shards[(int)(next % (uint)_shards.Length)];
        return shard.OfferHandshake(client);
    }

    /// <summary>
    ///     Binds every shard, releasing the ones already bound when one fails. An ephemeral port (port 0) is resolved
    ///     by the first bind and then pinned for the rest, or the listener would appear on N different ports.
    /// </summary>
    private bool BindShards()
    {
        for (var i = 0; i < _shards.Length; i++)
        {
            if (!_shards[i].TryBind())
            {
                for (var j = 0; j < i; j++)
                {
                    _shards[j].CloseResources();
                }

                return false;
            }

            if (i == 0)
            {
                _endpoint.AdoptPort(_shards[0].BoundPort);
            }
        }

        return true;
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

        _target.DrainIdleOrigins();
    }

    /// <summary>One <c>epoll</c> shard: its listener, its wake eventfd, and the connections it serves.</summary>
    internal sealed class Shard : IH1InlineHandshakeSink
    {
        private readonly Dictionary<int, H1InlineConnection> _connections = new(256);
        private readonly Dictionary<int, H1InlineHandshakeConnection> _handshakes = new(256);
        private readonly ConcurrentQueue<H1InlineIntake> _intake = new();
        private readonly ConcurrentQueue<int> _handshakeIntake = new();
        private readonly ConcurrentQueue<H1InlineOriginTlsIntake> _originIntake = new();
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
            _events = new byte[LinuxEpollNative.WaitSlots * LinuxEpollNative.EventStride];
        }

        /// <summary>
        ///     This shard's descriptor operations as the shared relay sees them. Created once per shard, because it only
        ///     forwards to this shard's own kernel objects.
        /// </summary>
        internal IH1InlineKernel Kernel { get; }

        /// <summary>The lane, endpoint, and origin dial this shard relays for, shared across shards.</summary>
        internal H1InlineRelayTarget Target => _reactor._target;

        internal int BoundPort { get; private set; }

        internal bool TryBind()
        {
            var listener = H1InlineNative.Socket(H1InlineNative.AfInet, H1InlineNative.SockStream, 0);
            if (listener < 0)
            {
                return false;
            }

            if (!ApplyListenerOptions(listener, _reactor._endpoint.ListenAddress))
            {
                LinuxEpollNative.Close(listener);
                return false;
            }

            if (!CreateEpollSet(listener, out var epoll, out var wake))
            {
                LinuxEpollNative.Close(listener);
                return false;
            }

            _listener = listener;
            _epoll = epoll;
            _wake = wake;

            // An ephemeral bind (port 0) resolves here; the reactor then pins every other shard to this port.
            BoundPort = H1InlineNative.BoundPort(listener);
            return true;
        }

        /// <summary>Creates the epoll set and wake event without a listener, for a handoff-only shard.</summary>
        internal bool TryCreateHandoffOnly()
        {
            var epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
            if (epoll < 0)
            {
                return false;
            }

            var wake = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
            if (wake < 0 || !RegisterOnNewSet(epoll, wake))
            {
                CloseEpollSet(epoll, wake);
                return false;
            }

            _epoll = epoll;
            _wake = wake;
            return true;
        }

        /// <summary>Queues a handed-off connection and wakes the shard to start it.</summary>
        internal bool Offer(H1InlineIntake intake)
        {
            if (_wake < 0)
            {
                return false;
            }

            _intake.Enqueue(intake);
            Wake();
            return true;
        }

<<<<<<< HEAD
        /// <summary>Queues an accepted client socket whose server TLS handshake runs on this shard.</summary>
        internal bool OfferHandshake(int client)
        {
            if (_wake < 0)
            {
                return false;
            }

            _handshakeIntake.Enqueue(client);
            Wake();
            return true;
        }

        /// <summary>Queues an origin-TLS handoff produced off the shard thread and wakes the shard to attach it.</summary>
=======
        /// <summary>Queues an origin-TLS handoff for this shard to attach and wakes it; the origin connect and handshake run non-blockingly on the shard.</summary>
>>>>>>> origin/perf/shard-origin-tls-inline
        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff)
        {
            if (_wake < 0)
            {
                return false;
            }

            _originIntake.Enqueue(new H1InlineOriginTlsIntake(connection, originFd, handoff));
            Wake();
            return true;
        }

        /// <summary>Reuse-port, bind, listen, and non-blocking on the listening descriptor.</summary>
        private static bool ApplyListenerOptions(int listener, byte[] listenAddress)
        {
            var one = 1;
            H1InlineNative.SetSockOpt(listener, H1InlineNative.SolSocket, H1InlineNative.SoReuseAddr, ref one, sizeof(int));
            H1InlineNative.SetSockOpt(listener, H1InlineNative.SolSocket, H1InlineNative.SoReusePort, ref one, sizeof(int));
            if (H1InlineNative.Bind(listener, listenAddress, H1InlineNative.SockAddrInBytes) != 0
                || H1InlineNative.Listen(listener, 4096) != 0)
            {
                return false;
            }

            var flags = H1InlineNative.Fcntl(listener, H1InlineNative.FGetFl, 0);
            if (flags >= 0)
            {
                H1InlineNative.Fcntl(listener, H1InlineNative.FSetFl, flags | H1InlineNative.ONonBlock);
            }

            return true;
        }

        /// <summary>
        ///     Creates the epoll set and arms the wake event and the listener on it.
        ///     <para>
        ///         Each registration uses its own descriptor as the event data. Dispatch compares that data against the
        ///         listener and wake descriptors, so a sentinel there would never match and accept would never run.
        ///         Level-triggered, matching the connection descriptors: an accept backlog stays readable until drained.
        ///     </para>
        /// </summary>
        private static bool CreateEpollSet(int listener, out int epoll, out int wake)
        {
            epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
            if (epoll < 0)
            {
                wake = -1;
                return false;
            }

            wake = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
            if (wake < 0 || !RegisterOnNewSet(epoll, wake) || !RegisterOnNewSet(epoll, listener))
            {
                CloseEpollSet(epoll, wake);
                return false;
            }

            return true;
        }

        private static bool RegisterOnNewSet(int epoll, int descriptor) =>
            LinuxEpollNative.Control(epoll, LinuxEpollNative.EpollCtlAdd, descriptor,
                (uint)LinuxEpollNative.EpollIn, (ulong)descriptor) == 0;

        private static void CloseEpollSet(int epoll, int wake)
        {
            if (wake >= 0)
            {
                LinuxEpollNative.Close(wake);
            }

            LinuxEpollNative.Close(epoll);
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

        /// <summary>How long <c>Stop()</c> waits for a shard thread to exit before giving up on it.</summary>
        internal const int JoinTimeoutMilliseconds = 5000;

        internal void JoinThread()
        {
            var thread = _thread;
            if (thread is null || thread == Thread.CurrentThread)
            {
                return;
            }

            if (!thread.Join(JoinTimeoutMilliseconds))
            {
                // A shard that will not exit must not hang Stop() and leak the caller's thread too. The shard is a
                // background thread, so the process can still exit; report the wedge so it is visible.
                ProxyDiagnostics.ReportWarning(_reactor.Server.Logger,
                    $"Inline H1 shard {_index} did not exit within {JoinTimeoutMilliseconds} ms during stop.");
            }
        }

        internal void Wake()
        {
            var wake = _wake;
            if (wake < 0)
            {
                return;
            }

            Span<byte> value = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(value, 1);
            H1InlineNative.Write(wake, value);
        }

        /// <summary>
        ///     Closes this shard's listening socket so it takes no new connections, leaving the connections it already
        ///     serves untouched. Closing is deliberate: during a handover a successor process is listening on the same
        ///     port, and closing hands new clients to it instead of swallowing them here.
        ///     <para>
        ///         Connections already sitting in the accept backlog are a separate matter. A socket closed with unread
        ///         data still queued is aborted rather than finished, so Linux answers each one with a reset. The session
        ///         path drains an accepted socket before closing it for exactly that reason; the shard has to do the same
        ///         for whatever it already queued, or a client that connected just before the drain sees a reset instead
        ///         of the empty close an orderly shutdown should produce.
        ///     </para>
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
            DrainAcceptBacklog(listener);
            LinuxEpollNative.Close(listener);
        }

        /// <summary>
        ///     Accepts and refuses whatever the kernel already queued, so each client reads a FIN rather than a reset.
        ///     The quiet-window read and the orderly shutdown live in <see cref="H1InlineDrain" />, shared with Darwin so
        ///     the two hosts cannot refuse differently. Best effort: a failure here only costs the one client that was
        ///     about to be refused anyway.
        /// </summary>
        private static void DrainAcceptBacklog(int listener) =>
            H1InlineDrain.RefuseBacklog(H1InlineDrain.PlatformAbi(listener), H1InlineDrain.QuietWindow);

        /// <summary>
        ///     This host's refusal calls over one listening descriptor. Exposed so a test can drive the real
        ///     <c>accept4</c>/<c>recv</c>/<c>shutdown</c>/<c>SO_LINGER</c> sequence against a genuinely queued client,
        ///     rather than only through the shared decision with fake descriptors.
        /// </summary>
        internal static H1InlineDrainAbi CreateDrainAbi(int listener)
        {
            var sink = new byte[H1InlineDrain.SinkBytes];
            return new H1InlineDrainAbi(
                accept: () =>
                {
                    Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
                    var length = H1InlineNative.SockAddrInBytes;
                    return H1InlineNative.Accept4(listener, address, ref length, H1InlineNative.ONonBlock);
                },
                receive: client => (int)H1InlineNative.Recv(client, sink, LinuxEpollNative.MsgDontWait),
                shutdownWrite: client => H1InlineNative.Shutdown(client, H1InlineNative.ShutWr),
                close: client => _ = LinuxEpollNative.Close(client),
                setLinger: SetLinger);
        }

        /// <summary>Sets <c>SO_LINGER</c> on a descriptor, for the close paths that must not reset a peer.</summary>
        internal static bool SetLinger(int descriptor, int seconds)
        {
            // struct linger { int l_onoff; int l_linger; } — a graceful close waits up to the given seconds for the
            // peer to take what was already written instead of discarding it.
            Span<int> option = stackalloc int[2];
            option[0] = 1;
            option[1] = seconds;
            return H1InlineNative.SetSockOpt(descriptor, H1InlineNative.SolSocket, H1InlineNative.SoLinger,
                ref option[0], sizeof(int) * 2) == 0;
        }

        private const int TunnelDrainPollMilliseconds = 1000;

        private void Loop()
        {
            try
            {
                while (Volatile.Read(ref _reactor._stop) == 0)
                {
                    var timeout = H1InlineCounters.TunnelDrains > 0 || H1InlineCounters.OriginHandshakes > 0
                        ? TunnelDrainPollMilliseconds
                        : -1;
                    var count = H1InlineNative.EpollWait(_epoll, _events, LinuxEpollNative.WaitSlots, timeout);
                    if (count <= 0)
                    {
                        // EINTR is ordinary; any other error is retried rather than spinning harder, because the
                        // shard has no way to re-create its epoll set without losing every connection on it.
                        if (count == 0)
                        {
                            SweepTunnelDrains();
                            SweepOriginHandshakeDeadlines();
                        }

                        continue;
                    }

                    DispatchAll(count);
                    SweepTunnelDrains();
                    SweepOriginHandshakeDeadlines();
                }
            }
            catch (Exception)
            {
                // A shard must never die with its listener still bound: SO_REUSEPORT keeps handing this shard new
                // connections, and with no thread accepting them each client would wait until its own timeout.
                // Leaving the loop closes the listener in the cleanup below, so the kernel sends those clients to
                // a live shard instead of into a black hole.
            }

            foreach (var handshake in new List<H1InlineHandshakeConnection>(_handshakes.Values))
            {
                handshake.Close();
            }

            _handshakes.Clear();

            foreach (var connection in new List<H1InlineConnection>(_connections.Values))
            {
                // A shutdown sweep is what a stop after a drain deadline reaches, so the pairs it closes get the same
                // orderly FIN a drain gives them: a client that is mid-request reads an empty response rather than a
                // reset, which is the difference between "the server stopped" and "the connection broke".
                connection.ShutdownGracefully();
            }

            _connections.Clear();
            CloseResources();
            Interlocked.Decrement(ref H1InlineCounters.RunningThreads);
        }

        private void SweepTunnelDrains()
        {
            if (H1InlineCounters.TunnelDrains == 0)
            {
                return;
            }

            foreach (var connection in new List<H1InlineConnection>(_connections.Values))
            {
                connection.CheckTunnelDrainDeadline();
            }
        }

        private void SweepOriginHandshakeDeadlines()
        {
            if (H1InlineCounters.OriginHandshakes == 0)
            {
                return;
            }

            foreach (var connection in new List<H1InlineConnection>(_connections.Values))
            {
                connection.CheckOriginHandshakeDeadline();
            }
        }

        private void DispatchAll(int count)
        {
            var stride = LinuxEpollNative.EventStride;
            for (var i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> slot = _events.AsSpan(i * stride, stride);
                DispatchGuarded((int)LinuxEpollNative.ReadData(slot), LinuxEpollNative.ReadEvents(slot));
            }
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
                else if (_handshakes.TryGetValue(descriptor, out var handshake))
                {
                    handshake.Close();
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

            while (_intake.TryDequeue(out var stranded))
            {
                stranded.Handoff?.DisposeKeys();
                LinuxEpollNative.Close(stranded.Client);
            }

            while (_handshakeIntake.TryDequeue(out var strandedHandshake))
            {
                LinuxEpollNative.Close(strandedHandshake);
                _reactor.Server.AdoptInlineAdmission();
                _reactor.Server.ReleaseInlineClient(_reactor._endpoint.EndPoint);
            }

            while (_originIntake.TryDequeue(out var strandedOrigin))
            {
                strandedOrigin.Handoff?.DisposeKeys();
                if (strandedOrigin.Origin >= 0)
                {
                    LinuxEpollNative.Close(strandedOrigin.Origin);
                }
            }
        }

        private void Dispatch(int descriptor, uint mask)
        {
            if (descriptor == _wake)
            {
                DrainWake();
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
                return;
            }

            if (_handshakes.TryGetValue(descriptor, out var handshake))
            {
                handshake.OnEvent(descriptor, ToReady(mask));
            }
        }

        public void HandshakeCompleted(int client, H1InlineTlsHandoff handoff)
        {
            _handshakes.Remove(client);
            if (!_reactor._endpoint.LaneStillApplies())
            {
                _reactor.Server.QueueInlineTlsHandOff(_reactor._endpoint.EndPoint, client, handoff,
                    H1InlineHandoffReason.RequiresRewrite);
                ProxyServer.TransferInlineAdmissionToSessionPath(_reactor.Server);
                return;
            }

            StartConnection(client, handoff);
        }

        public void HandshakeClosed(int client, H1InlineHandshakeConnection connection)
        {
            if (_handshakes.TryGetValue(client, out var existing) && ReferenceEquals(existing, connection))
            {
                _handshakes.Remove(client);
            }
        }

        /// <summary>
        ///     Empties the eventfd, then honours a drain that is waiting on a shard with no traffic: without this the
        ///     listener would stay open until the next client arrived, which is exactly the client a drain must not take.
        /// </summary>
        private void DrainWake()
        {
            DrainEventFd();
            DrainIntake();
            DrainHandshakeIntake();
            DrainOriginIntake();
            if (_reactor.Server.IsDrainingNewConnections)
            {
                CloseListenerForDrain();
            }
        }

        /// <summary>
        ///     Attaches origin-TLS handoffs queued for this shard; the origin connect and handshake run non-blockingly on
        ///     the shard thread. A null handoff is a failed dial, so the connection hands its untouched client back to the session path.
        /// </summary>
        private void DrainOriginIntake()
        {
            while (_originIntake.TryDequeue(out var intake))
            {
                if (intake.Handoff is null)
                {
                    intake.Connection.OnOriginTlsDialFailed();
                    continue;
                }

                intake.Connection.AttachOriginTls(intake.Origin, intake.Handoff);
            }
        }

        private void DrainHandshakeIntake()
        {
            while (_handshakeIntake.TryDequeue(out int client))
            {
                if (!_reactor._endpoint.LaneStillApplies())
                {
                    _reactor.Server.QueueInlineHandOff(_reactor._endpoint.EndPoint, client,
                        H1InlineHandoffReason.RequiresRewrite);
                    continue;
                }

                TlsServerHandshake handshake;
                try
                {
                    handshake = _reactor.Server.CreateShardClientHandshake(_reactor._endpoint.EndPoint);
                }
                catch (Exception)
                {
                    LinuxEpollNative.Close(client);
                    _reactor.Server.AdoptInlineAdmission();
                    _reactor.Server.ReleaseInlineClient(_reactor._endpoint.EndPoint);
                    continue;
                }

                _reactor.Server.AdoptInlineAdmission();
                H1InlineNative.PrepareDescriptor(client);
                var connection = new H1InlineHandshakeConnection(Kernel, _reactor.Server, Target, this, client,
                    handshake);
                _handshakes[client] = connection;
                Interlocked.Increment(ref H1InlineCounters.HandshakesStarted);
                if (!connection.Register())
                {
                    continue;
                }
            }
        }

        private void DrainIntake()
        {
            while (_intake.TryDequeue(out var intake))
            {
                if (!_reactor.Server.TryAdmitInlineClient(_reactor._endpoint.EndPoint))
                {
                    intake.Handoff?.DisposeKeys();
                    LinuxEpollNative.Close(intake.Client);
                    continue;
                }

                if (!_reactor._endpoint.LaneStillApplies())
                {
                    if (intake.Handoff is not null)
                    {
                        ProxyServer.TransferInlineAdmissionToSessionPath(_reactor.Server);
                        _reactor.Server.QueueInlineTlsHandOff(_reactor._endpoint.EndPoint, intake.Client,
                            intake.Handoff, H1InlineHandoffReason.RequiresRewrite);
                    }
                    else
                    {
                        LinuxEpollNative.Close(intake.Client);
                        _reactor.Server.ReleaseInlineClient(_reactor._endpoint.EndPoint);
                    }

                    continue;
                }

                StartConnection(intake.Client, intake.Handoff);
            }
        }

        /// <summary>
        ///     Empties the eventfd counter. Each successful read consumes one 8-byte value; the non-blocking read that
        ///     finds the counter empty fails with <c>EAGAIN</c>, which is what ends this.
        /// </summary>
        private void DrainEventFd()
        {
            Span<byte> sink = stackalloc byte[8];
            int read;
            do
            {
                read = (int)H1InlineNative.Read(_wake, sink);
            }
            while (read > 0);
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

        private void AcceptAll()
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

                if (!TryAcceptOne())
                {
                    return;
                }
            }
        }

        /// <summary>Accepts one client and starts its connection. False ends the accept loop for this event.</summary>
        private bool TryAcceptOne()
        {
            Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
            var length = H1InlineNative.SockAddrInBytes;
            var client = H1InlineNative.Accept4(_listener, address, ref length, H1InlineNative.ONonBlock);
            if (client < 0)
            {
                return false;
            }

            if (!_reactor.Server.TryAdmitInlineClient(_reactor._endpoint.EndPoint))
            {
                LinuxEpollNative.Close(client);
                return true;
            }

            // Configuration can change after the listener starts, so confirm the lane still describes this listener
            // before relaying anything. A listener that now needs a rewrite hands the connection over.
            if (!_reactor._endpoint.LaneStillApplies())
            {
                _reactor.Server.QueueInlineHandOff(_reactor._endpoint.EndPoint, client,
                    H1InlineHandoffReason.RequiresRewrite);
                return true;
            }

            StartConnection(client);
            return true;
        }

        private void StartConnection(int client, H1InlineTlsHandoff? handoff = null)
        {
            if (handoff is not null && handoff.Ciphertext.Length > H1InlineConnection.ReadBufferBytes)
            {
                _reactor.Server.QueueInlineTlsHandOff(_reactor._endpoint.EndPoint, client, handoff,
                    H1InlineHandoffReason.BodyTooLarge);
                ProxyServer.TransferInlineAdmissionToSessionPath(_reactor.Server);
                return;
            }

            H1InlineNative.PrepareDescriptor(client);
            var connection = new H1InlineConnection(Kernel, _reactor.Server, Target, client, handoff);
            _connections[client] = connection;
            if (!connection.Register())
            {
                _connections.Remove(client);
                connection.Close();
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

        /// <summary>
        ///     Removes one descriptor from this shard's <c>epoll</c> set without closing it, for a descriptor that is
        ///     leaving the shard — a handed-off client, or an origin dialled fresh. <c>ENOENT</c> and <c>EINVAL</c> both
        ///     mean the kernel has no such entry, which is the state this call wants, so neither is a failure.
        /// </summary>
        internal void ReleaseDescriptor(int descriptor)
        {
            if (descriptor < 0 || _epoll < 0)
            {
                return;
            }

            if (LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, descriptor, 0, 0) == 0)
            {
                return;
            }

            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            if (error is 0 or H1InlineNative.Enoent or H1InlineNative.Einval)
            {
                return;
            }

            // Any other errno describes a descriptor this set never owned. There is nothing left to undo, and throwing
            // here would take the shard thread down for a condition the caller cannot act on.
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
    }
}
