using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Shard-local inline HTTP/1 reactor for an eligible plain reverse-proxy listener on Darwin.
///     <para>
///         Each shard owns an <c>SO_REUSEPORT</c> listener and one <c>kevent</c> loop, so a relayed exchange costs no
///         thread-pool hop. Readability is registered once per descriptor and only toggled when the relay genuinely
///         cannot consume a side; a writable signal is armed <c>EV_ONESHOT</c> only after a <c>send</c> actually
///         returned <c>EAGAIN</c>, and the kernel removes it on delivery. A steady keep-alive exchange therefore
///         issues no <c>kevent</c> change at all.
///     </para>
///     <para>
///         The relay itself is <see cref="H1InlineConnection" />, the same state machine the Linux shard drives, so
///         framing, keep-alive, chunked and backpressure behaviour cannot drift between the two hosts.
///     </para>
/// </summary>
internal sealed class MacH1InlineReactor
{
    private readonly MacH1InlineEndpoint _endpoint;
    private readonly Shard[] _shards;
    private int _stop;

    /// <summary>
    ///     Exchanges the inline path relayed end to end, and connections it refused and handed to the session path.
    ///     Both are process-wide because the shards are; a test uses them to tell which path served a request instead
    ///     of inferring it from timing. The storage is the shared counter block, so a host reports one number whichever
    ///     backend is running.
    /// </summary>
    internal static long Exchanges => Volatile.Read(ref H1InlineCounters.Exchanges);

    internal static long Handoffs => Volatile.Read(ref H1InlineCounters.Handoffs);

    /// <summary>
    ///     True while a pair on this reactor owes a response. Shared storage with the Linux reactor, so a drain asks the
    ///     same question whichever backend is running.
    /// </summary>
    internal static bool HasInFlightExchange => Volatile.Read(ref H1InlineCounters.InFlightExchanges) > 0;

    /// <summary>
    ///     Waits for the responses already in flight, then reports whether they finished. A drain uses this instead of
    ///     the connection count because an idle keep-alive connection owes nothing and must not burn the deadline.
    /// </summary>
    internal static Task<bool> BeginInlineDrainAndAwaitQuiescence(TimeSpan timeout) =>
        ProxyServer.BeginInlineDrainAndAwaitQuiescence(timeout);

    /// <summary>Shard threads that are currently running, so a stop can be shown to have joined them.</summary>
    internal static int RunningThreads => Volatile.Read(ref H1InlineCounters.RunningThreads);

    private MacH1InlineReactor(ProxyServer server, MacH1InlineEndpoint endpoint, int shardCount)
    {
        Server = server;
        _endpoint = endpoint;
        _target = new H1InlineRelayTarget(endpoint.Lane, endpoint.EndPoint, endpoint.TryDialOrigin);
        _shards = new Shard[shardCount];
        for (var i = 0; i < shardCount; i++)
        {
            _shards[i] = new Shard(this, i);
        }
    }

    /// <summary>
    ///     The relay target every shard serves: the lane to reproduce, the endpoint whose admission counters it holds,
    ///     and the Darwin origin dial. Built once, because a listener's lane cannot change while it lives.
    /// </summary>
    private readonly H1InlineRelayTarget _target;

    internal ProxyServer Server { get; }

    internal MacH1InlineEndpoint EndPoint => _endpoint;

    internal int ShardCount => _shards.Length;

    /// <summary>The largest shard count this reactor will start, whatever the host reports.</summary>
    internal const int MaxShards = 8;

    /// <summary>
    ///     Same override the Linux reactor uses, so a shard count can be measured against a real workload on either
    ///     host. It is not a benchmark-only shortcut: the default is the shipped policy and the hot path never reads it.
    /// </summary>
    internal const string ShardCountEnvironmentVariable = "TITANIUM_INLINE_SHARDS";

    internal static void ResetCounters()
    {
        H1InlineCounters.Reset();
    }

    /// <summary>
    ///     Shard count for this host: the physical core count, capped at <see cref="MaxShards" />. An SMT sibling pair
    ///     shares one core's caches, so a shard per logical processor would put two shards on the same silicon.
    /// </summary>
    internal static int RecommendedShardCount()
    {
        if (Environment.GetEnvironmentVariable(ShardCountEnvironmentVariable) is { Length: > 0 } configured
            && int.TryParse(configured, out var forced)
            && forced > 0)
        {
            return Math.Clamp(forced, 1, 256);
        }

        return Math.Clamp(ShardCountFor(Environment.ProcessorCount, MacKqueueInterop.PhysicalCoreCount()), 1, MaxShards);
    }

    /// <summary>
    ///     The shard count implied by the two processor counts. Split out so a test can assert the policy for an SMT
    ///     host, a host that reports no physical count, and an impossible count, without owning such a host.
    /// </summary>
    internal static int ShardCountFor(int logical, int physical)
    {
        if (logical <= 0)
        {
            return 1;
        }

        return physical > 0 ? Math.Min(logical, physical) : logical;
    }

    /// <summary>Starts one shard per recommended processor slot. Returns null when the bind fails.</summary>
    internal static MacH1InlineReactor? TryStart(ProxyServer server, MacH1InlineEndpoint endpoint, int shardCount)
    {
        if (!OperatingSystem.IsMacOS() || shardCount <= 0)
        {
            return null;
        }

        var reactor = new MacH1InlineReactor(server, endpoint, shardCount);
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
                // An ephemeral port is resolved by the first bind; every other shard reuses that exact port, or the
                // listener would appear on N different ports instead of one.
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
    ///     Closes every shard's listening socket so the reactor takes no new connections while the ones it already
    ///     serves keep running. The shards are woken so this happens immediately rather than on the next client.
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

    /// <summary>
    ///     One shard's kernel objects and connections. Everything a shard touches runs on its own thread, so the
    ///     connection table needs no lock.
    /// </summary>
    internal sealed class Shard : IH1InlineKernel
    {
        /// <summary>Event slots one wait may report.</summary>
        internal const int WaitSlots = 128;

        /// <summary>
        ///     Safety deadline for a wait. A stop or a drain arrives through the wake event, so this only bounds how
        ///     long a silent shard can sit before it re-reads server state.
        /// </summary>
        internal const int WaitMilliseconds = 500;

        private readonly Dictionary<int, H1InlineConnection> _connections = new(256);
        private readonly MacH1InlineReactor _reactor;
        private readonly int _index;
        private readonly MacKevent[] _events = new MacKevent[WaitSlots];

        private int _listener = -1;
        private int _queue = -1;
        private Thread? _thread;

        internal Shard(MacH1InlineReactor reactor, int index)
        {
            _reactor = reactor;
            _index = index;
        }

        internal int BoundPort { get; private set; }

        /// <inheritdoc />
        public bool WriteInterestIsOneShot => true;

        /// <summary>
        ///     Only <c>MSG_DONTWAIT</c>: Darwin suppresses a broken pipe with <c>SO_NOSIGPIPE</c> on the socket rather
        ///     than with a <c>send</c> flag, and both listeners and dialed descriptors carry that option.
        /// </summary>
        public int SendFlags => MacKqueueInterop.MsgDontWait;

        public int PeekFlags => MacKqueueInterop.MsgDontWait | MacKqueueInterop.MsgPeek;

        public int RecvFlags => MacKqueueInterop.MsgDontWait;

        internal bool TryBind()
        {
            var listener = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
            if (listener < 0)
            {
                return false;
            }

            MacKqueueInterop.SetSocketOption(listener, MacKqueueInterop.SolSocket, MacKqueueInterop.SoReuseAddr, 1);
            MacKqueueInterop.SetSocketOption(listener, MacKqueueInterop.SolSocket, MacKqueueInterop.SoReusePort, 1);
            MacKqueueInterop.SetSocketOption(listener, MacKqueueInterop.SolSocket, MacKqueueInterop.SoNoSigPipe, 1);

            var address = _reactor._endpoint.ListenAddress;
            if (MacKqueueInterop.Bind(listener, ref address[0], MacKqueueInterop.SockAddrInBytes) != 0
                || MacKqueueInterop.Listen(listener, 4096) != 0
                || !TryCreateQueue(listener))
            {
                MacKqueueInterop.Close(listener);
                return false;
            }

            // Non-blocking is what lets one readable report drain the whole backlog without a blocking accept.
            SetNonBlocking(listener);
            _listener = listener;

            // An ephemeral bind (port 0) resolves here; the reactor then pins every other shard to this port.
            BoundPort = MacKqueueInterop.ReadBoundPort(listener);
            return true;
        }

        /// <summary>
        ///     Sets non-blocking on the listener. Delegated to the interop, which uses <c>ioctl(FIONBIO)</c>: Darwin's
        ///     variadic <c>fcntl</c> silently fails to apply the flag through a fixed-arity import on arm64.
        /// </summary>
        private static void SetNonBlocking(int descriptor) => MacKqueueInterop.SetNonBlocking(descriptor);

        /// <summary>Creates this shard's queue and registers the wake event and the listener on it.</summary>
        private bool TryCreateQueue(int listener)
        {
            var queue = MacKqueueInterop.Kqueue();
            if (queue < 0)
            {
                return false;
            }

            // The wake event is registered first so a stop cannot race a shard that is already accepting.
            if (MacKqueueInterop.AddWake(queue) != 0 || MacKqueueInterop.AddRead(queue, listener) != 0)
            {
                MacKqueueInterop.Close(queue);
                return false;
            }

            _queue = queue;
            return true;
        }

        internal void StartThread()
        {
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "titanium-mac-inline-h1-" + _index.ToString(System.Globalization.CultureInfo.InvariantCulture),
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

        /// <summary>Signals the shard's wake event so a stop or a drain is seen without waiting for client traffic.</summary>
        internal void Wake()
        {
            var queue = _queue;
            if (queue >= 0)
            {
                MacKqueueInterop.TriggerWake(queue);
            }
        }

        /// <summary>
        ///     Closes this shard's listening socket so it takes no new connections, leaving the connections it already
        ///     serves untouched. Closing is deliberate: during a handover a successor process is listening on the same
        ///     port, and closing hands new clients to it instead of swallowing them here.
        ///     <para>
        ///         Connections already sitting in the accept backlog are a separate matter. A socket closed with unread
        ///         data still queued is aborted rather than finished, so Darwin answers each one with a reset. The shard
        ///         drains and half-closes whatever it already queued, through the same refusal the Linux shard runs, so a
        ///         client that connected just before the drain reads an empty response and a FIN.
        ///     </para>
        /// </summary>
        internal void CloseListenerForDrain()
        {
            var listener = _listener;
            if (listener < 0)
            {
                return;
            }

            // Detach before closing so a later event for this descriptor number cannot make the shard accept on a
            // recycled one.
            _listener = -1;
            DrainAcceptBacklog(listener);
            MacKqueueInterop.Close(listener);
        }

        /// <summary>
        ///     Accepts and refuses whatever the kernel already queued, so each client reads a FIN rather than a reset.
        ///     The quiet-window read and the orderly shutdown live in <see cref="H1InlineDrain" />, shared with Linux so
        ///     the two hosts cannot refuse differently.
        /// </summary>
        private static void DrainAcceptBacklog(int listener) =>
            H1InlineDrain.RefuseBacklog(H1InlineDrain.PlatformAbi(listener), H1InlineDrain.QuietWindow);

        /// <summary>
        ///     This host's refusal calls over one listening descriptor. Exposed so a test can drive the real
        ///     <c>accept</c>/<c>recv</c>/<c>shutdown</c>/<c>SO_LINGER</c> sequence against a genuinely queued client,
        ///     rather than only through the shared decision with fake descriptors.
        /// </summary>
        internal static H1InlineDrainAbi CreateDrainAbi(int listener)
        {
            var sink = new byte[H1InlineDrain.SinkBytes];
            return new H1InlineDrainAbi(
                accept: () =>
                {
                    var client = MacKqueueInterop.Accept(listener, 0, 0);
                    // Darwin's accept does not inherit the listener's non-blocking flag the way Linux's
                    // accept4(O_NONBLOCK) does, so the refused descriptor is made non-blocking here. Without this the
                    // shared refusal would be draining a blocking descriptor on one host and a non-blocking one on the
                    // other, and the quiet-window read would then mean something different on each.
                    if (client >= 0)
                    {
                        MacKqueueInterop.SetNonBlocking(client);
                    }

                    return client;
                },
                receive: client => (int)MacKqueueInterop.Recv(client, ref MemoryMarshal.GetArrayDataReference(sink),
                    (nuint)sink.Length, MacKqueueInterop.MsgDontWait),
                shutdownWrite: client => MacKqueueInterop.Shutdown(client, MacKqueueInterop.ShutWr),
                close: client => _ = MacKqueueInterop.Close(client),
                setLinger: MacKqueueInterop.SetLinger);
        }

        private void Loop()
        {
            try
            {
                while (Volatile.Read(ref _reactor._stop) == 0)
                {
                    var count = WaitForEvents();
                    for (var i = 0; i < count; i++)
                    {
                        DispatchGuarded(in _events[i]);
                    }
                }
            }
            catch (Exception)
            {
                // A shard must never die with its listener still bound: SO_REUSEPORT keeps handing this shard new
                // connections, and with no thread accepting them each client would wait until its own timeout. The
                // cleanup below closes the listener, so the kernel sends those clients to a live shard instead.
            }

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

        private int WaitForEvents()
        {
            var timeout = new MacTimespec
            {
                Seconds = WaitMilliseconds / 1000,
                Nanoseconds = (nint)((WaitMilliseconds % 1000) * 1_000_000),
            };
            // The events array is contiguous blittable memory, so a reference to its first element is the base the
            // kernel writes `ready` records into; nothing is copied and no pointer is taken in this file.
            var ready = MacKqueueInterop.KeventWait(_queue, 0, 0,
                ref MemoryMarshal.GetArrayDataReference(_events), _events.Length, ref timeout);
            if (ready > 0)
            {
                return ready;
            }

            // A deadline with nothing ready, or an interrupted wait, is ordinary; any other error is retried rather
            // than spun on, because the shard cannot rebuild its queue without losing every connection on it.
            return 0;
        }

        internal void CloseResources()
        {
            if (_queue >= 0)
            {
                // Closing the queue drops every filter on it, so neither the listener nor a connection needs an
                // explicit unregister.
                MacKqueueInterop.Close(_queue);
                _queue = -1;
            }

            if (_listener >= 0)
            {
                MacKqueueInterop.Close(_listener);
                _listener = -1;
            }
        }

        /// <summary>
        ///     Runs one event, turning a per-connection failure into that connection closing. A malformed request must
        ///     cost one client, never the whole shard.
        /// </summary>
        private void DispatchGuarded(in MacKevent entry)
        {
            try
            {
                Dispatch(entry);
            }
            catch (Exception)
            {
                var descriptor = (int)entry.Ident;
                if (_connections.TryGetValue(descriptor, out var connection))
                {
                    Detach(connection, connection.Client, connection.Origin);
                    connection.Close();
                }
            }
        }

        private void Dispatch(in MacKevent entry)
        {
            if (entry.Filter == MacKqueueInterop.FilterUser)
            {
                // A wake is also how a drain reaches a shard that has no traffic: without this the listener would stay
                // open until the next client arrived, which is exactly the client a drain must not take.
                if (_reactor.Server.IsDrainingNewConnections)
                {
                    CloseListenerForDrain();
                }

                return;
            }

            var descriptor = (int)entry.Ident;
            if (_listener >= 0 && descriptor == _listener)
            {
                AcceptAll();
                return;
            }

            if (_connections.TryGetValue(descriptor, out var connection))
            {
                connection.OnEvent(descriptor, ToReady(entry));
            }
        }

        /// <summary>
        ///     Translates a returned <c>kevent</c> into the readiness the shared relay understands. <c>EV_EOF</c> is a
        ///     half-close or a full close; it is reported as readability when the filter is a read, so the relay's own
        ///     zero-byte read decides what it means, and as a close otherwise.
        /// </summary>
        private static H1InlineReady ToReady(in MacKevent entry)
        {
            var ready = entry.Filter switch
            {
                MacKqueueInterop.FilterRead => H1InlineReady.Read,
                MacKqueueInterop.FilterWrite => H1InlineReady.Write,
                _ => H1InlineReady.None,
            };

            if ((entry.Flags & (MacKqueueInterop.FlagEof | MacKqueueInterop.FlagError)) != 0
                && entry.Filter != MacKqueueInterop.FilterRead)
            {
                ready |= H1InlineReady.Closed;
            }

            return ready;
        }

        private void AcceptAll()
        {
            while (true)
            {
                // A draining server must stop taking new connections, and it must not swallow them either: during a
                // handover another process is already listening on the same port through SO_REUSEPORT, and accepting
                // then closing would steal a connection the successor would have served.
                if (_reactor.Server.IsDrainingNewConnections)
                {
                    CloseListenerForDrain();
                    return;
                }

                var client = MacKqueueInterop.Accept(_listener, 0, 0);
                if (client < 0)
                {
                    return;
                }

                if (!_reactor.Server.TryAdmitInlineClient(_reactor._endpoint.EndPoint))
                {
                    MacKqueueInterop.Close(client);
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

                MacKqueueInterop.PrepareDescriptor(client);
                var connection = new H1InlineConnection(this, _reactor.Server, _reactor._target, client);
                _connections[client] = connection;
                if (!connection.Register())
                {
                    _connections.Remove(client);
                    connection.Close();
                }
            }
        }

        /// <inheritdoc />
        public bool RegisterRead(int descriptor) => MacKqueueInterop.AddRead(_queue, descriptor) == 0;

        /// <inheritdoc />
        public void PrepareDescriptor(int descriptor) => MacKqueueInterop.PrepareDescriptor(descriptor);

        /// <inheritdoc />
        /// <remarks>
        ///     Readability is already registered, so it is enabled or disabled rather than re-added. A writable signal is
        ///     added one-shot, which is idempotent in effect: after the kernel delivers and removes it, the relay's own
        ///     interest recompute adds it again only if the write is still blocked. A delete for a filter the kernel
        ///     already removed reports <c>ENOENT</c>, which is the desired end state and therefore not an error.
        /// </remarks>
        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted)
        {
            var queue = _queue;
            if (queue < 0)
            {
                return false;
            }

            if (MacKqueueInterop.SetReadEnabled(queue, descriptor, readEnabled) != 0
                && Marshal.GetLastPInvokeError() != MacKqueueInterop.NoEntry)
            {
                return false;
            }

            return !writeWanted || MacKqueueInterop.AddWrite(queue, descriptor) == 0;
        }

        /// <inheritdoc />
        public void Detach(H1InlineConnection connection, int client, int origin)
        {
            if (client >= 0)
            {
                _connections.Remove(client);
                // A filter the kernel already holds survives the close and a descriptor number is reused immediately, so
                // the event would arrive here for a descriptor the session path now owns. Deleting it first is what
                // makes a handoff safe.
                Release(client);
            }

            if (origin >= 0)
            {
                _connections.Remove(origin);
                Release(origin);
            }
        }

        /// <inheritdoc />
        public void Release(int descriptor) => MacKqueueInterop.Remove(_queue, descriptor);

        /// <inheritdoc />
        public void ShutdownWrite(int descriptor) => MacKqueueInterop.Shutdown(descriptor, MacKqueueInterop.ShutWr);

        /// <summary>
        ///     Re-keys a connection that dialed a replacement origin descriptor, so a later event for the new
        ///     descriptor resolves to this connection.
        /// </summary>
        public void Attach(H1InlineConnection connection, int client, int origin)
        {
            _connections[client] = connection;
            _connections[origin] = connection;
        }

        /// <inheritdoc />
        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags) =>
            H1InlineLibcIo.Recv(descriptor, buffer, flags);

        /// <inheritdoc />
        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags) =>
            H1InlineLibcIo.Send(descriptor, buffer, flags);

        /// <inheritdoc />
        public int Close(int descriptor) => MacKqueueInterop.Close(descriptor);
    }
}
