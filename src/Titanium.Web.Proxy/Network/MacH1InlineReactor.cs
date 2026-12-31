using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Shard-local inline HTTP/1 reactor for an eligible plain reverse-proxy listener on Darwin.
///     <para>
///         One <em>shared</em> listener is bound for the whole reactor and one shard accepts on it, handing each
///         accepted client to a shard through a per-shard intake queue plus an <c>EVFILT_USER</c> trigger. That shape
///         exists because Darwin does not spread <c>SO_REUSEPORT</c> accepts across a listening group the way Linux
///         does: with a listener per shard the kernel converged on a single shard, so one shard relayed while the rest
///         slept, and the reactor measured less throughput than the CPU it was burning. A shared listener with an
///         explicit round-robin cannot be skewed by the kernel's own accept steering.
///     </para>
///     <para>
///         Each shard then owns one <c>kevent</c> loop and one <c>kqueue</c>, so a relayed exchange costs no thread-pool
///         hop. Readability is registered once per descriptor and only toggled when the relay genuinely cannot consume
///         a side; a writable signal is armed <c>EV_ONESHOT</c> only after a <c>send</c> actually returned
///         <c>EAGAIN</c>, and the kernel removes it on delivery. Every interest change a dispatch iteration produces is
///         collected and submitted in a single <c>kevent</c> call, and the wait itself has no deadline, so a shard with
///         no traffic sleeps in the kernel instead of waking every half second to re-read server state.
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
    ///     The next shard an accepted client is handed to. Only the accepting shard calls this, so a single atomic
    ///     increment is the whole round-robin and two clients can never claim the same slot.
    /// </summary>
    private int _nextShard = -1;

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

    /// <summary>
    ///     The reactor this process most recently started, kept so a test can read the distribution and the batching its
    ///     live shards produced. The defect this shape fixes was invisible to every counter: the reactor looked healthy
    ///     while one shard relayed everything and the rest slept, so the only way to assert the fix is to look at the
    ///     distribution itself. Never read on the hot path.
    /// </summary>
    internal static MacH1InlineReactor? LastStarted => Volatile.Read(ref lastStarted);

    private static MacH1InlineReactor? lastStarted;

    private MacH1InlineReactor(ProxyServer server, MacH1InlineEndpoint endpoint, int shardCount)
    {
        Server = server;
        _endpoint = endpoint;
        _target = new H1InlineRelayTarget(endpoint.Lane, endpoint.EndPoint, endpoint.TryDialOrigin, endpoint.RouteTable,
            static fd => MacKqueueInterop.Close(fd));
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

    /// <summary>The shard that accepts, and therefore the one that owns the shared listening socket.</summary>
    internal static int AcceptShardIndex => 0;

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

    /// <summary>
    ///     Starts the shared listener and one shard thread per recommended processor slot. Returns null when the bind
    ///     or a shard's queue fails, leaving no descriptor and no thread behind.
    /// </summary>
    internal static MacH1InlineReactor? TryStart(ProxyServer server, MacH1InlineEndpoint endpoint, int shardCount)
    {
        if (!OperatingSystem.IsMacOS() || shardCount <= 0)
        {
            return null;
        }

        var reactor = new MacH1InlineReactor(server, endpoint, shardCount);
        if (!reactor.TryBindListener(out var listener, out var boundPort))
        {
            return null;
        }

        reactor._listener = listener;
        endpoint.AdoptPort(boundPort);

        // Only the accepting shard registers the listener, because there is exactly one listener. Every shard gets its
        // own queue, its wake event, and its intake event, so a handoff and a stop are delivered the same way.
        for (var i = 0; i < shardCount; i++)
        {
            if (!reactor._shards[i].TryCreateQueue(ownsListener: i == AcceptShardIndex))
            {
                reactor.CloseResources();
                return null;
            }
        }

        foreach (var shard in reactor._shards)
        {
            shard.StartThread();
        }

        Volatile.Write(ref lastStarted, reactor);
        return reactor;
    }

    /// <summary>
    ///     Starts a reactor that owns no listener: the session path accepts and completes the TLS handshake,
    ///     then hands each detached connection to a shard through its intake queue.
    /// </summary>
    internal static MacH1InlineReactor? TryStartHandoffOnly(ProxyServer server, MacH1InlineEndpoint endpoint,
        int shardCount)
    {
        if (!OperatingSystem.IsMacOS() || shardCount <= 0)
        {
            return null;
        }

        var reactor = new MacH1InlineReactor(server, endpoint, shardCount);
        for (var i = 0; i < shardCount; i++)
        {
            if (!reactor._shards[i].TryCreateQueue(ownsListener: false))
            {
                reactor.CloseResources();
                return null;
            }
        }

        foreach (var shard in reactor._shards)
        {
            shard.StartThread();
        }

        Volatile.Write(ref lastStarted, reactor);
        return reactor;
    }

    /// <summary>Hands a detached TLS connection to a shard by round-robin.</summary>
    internal bool OfferTls(int client, H1InlineTlsHandoff handoff)
    {
        var shard = _shards[NextShardIndex()];
        return shard.Offer(new H1InlineIntake(client, handoff));
    }

    private int _listener = -1;

    /// <summary>The shared listening descriptor, or <c>-1</c> once it has been closed for a drain.</summary>
    internal int Listener => Volatile.Read(ref _listener);

    /// <summary>
    ///     Creates, binds, and listens on the one socket the whole reactor accepts from. Non-blocking is set here
    ///     because a single readable report has to drain the whole backlog without a blocking accept.
    /// </summary>
    private bool TryBindListener(out int listener, out int boundPort)
    {
        listener = -1;
        boundPort = 0;

        var socket = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
        if (socket < 0)
        {
            return false;
        }

        // Reuse-address only: the reactor binds one socket, so a reuse-port group would put back the kernel accept
        // steering this shape exists to avoid.
        MacKqueueInterop.SetSocketOption(socket, MacKqueueInterop.SolSocket, MacKqueueInterop.SoReuseAddr, 1);
        MacKqueueInterop.SetSocketOption(socket, MacKqueueInterop.SolSocket, MacKqueueInterop.SoNoSigPipe, 1);

        var address = _endpoint.ListenAddress;
        if (MacKqueueInterop.Bind(socket, ref address[0], MacKqueueInterop.SockAddrInBytes) != 0
            || MacKqueueInterop.Listen(socket, 4096) != 0
            || !MacKqueueInterop.SetNonBlocking(socket))
        {
            MacKqueueInterop.Close(socket);
            return false;
        }

        boundPort = MacKqueueInterop.ReadBoundPort(socket);
        listener = socket;
        return true;
    }

    /// <summary>
    ///     Closes the shared listening socket so the reactor takes no new connections while the ones it already serves
    ///     keep running. The shards are woken so this happens immediately rather than on the next client.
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

        // The listener outlives every shard thread, so it is closed here once they can no longer be accepting on it.
        CloseListener();
    }

    /// <summary>
    ///     Closes the shared listener and detaches it, so a later drain or stop does not close a recycled descriptor
    ///     number. Called by the accepting shard, and idempotent because the drain can arrive more than once.
    /// </summary>
    private void CloseListener()
    {
        var listener = Interlocked.Exchange(ref _listener, -1);
        if (listener < 0)
        {
            return;
        }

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

    private void CloseResources()
    {
        CloseListener();
        foreach (var shard in _shards)
        {
            shard.CloseResources();
        }

        _target.DrainIdleOrigins();
    }

    /// <summary>
    ///     Chooses the shard an accepted client belongs to: a strict round-robin over the shard array, so a steady
    ///     stream of clients lands evenly however many shards are running and whichever one happens to be busy.
    /// </summary>
    internal int NextShardIndex()
    {
        var next = (uint)Interlocked.Increment(ref _nextShard);
        return (int)(next % (uint)_shards.Length);
    }

    /// <summary>
    ///     One shard, for a test that asserts the distribution, the intake, or the batching a running reactor produced.
    ///     Never read from the hot path: the reactor's own code goes through the field.
    /// </summary>
    internal Shard ShardAt(int index) => _shards[index];

    /// <summary>
    ///     Reserves one shard slot for each processor, as <see cref="TryStart" /> does, without binding a listener. A test
    ///     uses it to exercise the round-robin and the intake policy, which is plain state and needs no Darwin host; only
    ///     the queue calls below it do.
    /// </summary>
    /// <param name="shardCount">How many shards to create.</param>
    /// <param name="reactor">The reactor, or null when the count is impossible.</param>
    /// <returns><see langword="true" /> when the shards exist.</returns>
    internal static bool TryCreateForTest(ProxyServer server, MacH1InlineEndpoint endpoint, int shardCount,
        out MacH1InlineReactor? reactor)
    {
        reactor = null;
        if (shardCount <= 0)
        {
            return false;
        }

        // Deliberately does not publish itself as the last started reactor: a test that asserts a live listener's
        // distribution reads that listener's reactor, and this helper must not shadow it.
        reactor = new MacH1InlineReactor(server, endpoint, shardCount);
        return true;
    }

    /// <summary>
    ///     One shard's kernel objects and connections. Everything a shard touches runs on its own thread, so the
    ///     connection table needs no lock; the intake queue is the one structure another thread writes.
    /// </summary>
    internal sealed class Shard : IH1InlineKernel
    {
        /// <summary>Event slots one wait may report.</summary>
        internal const int WaitSlots = 128;

        /// <summary>
        ///     Interest changes one iteration may collect before submitting them. Sized so a full wait's worth of events
        ///     fits with room for both sides of every connection; past it the shard submits early rather than growing.
        /// </summary>
        internal const int MaxPendingChanges = 512;

        /// <summary>
        ///     How long a wait is bounded while overload protection is enabled. That is the one piece of drain state a
        ///     sampler flips without waking the shards, and a shard that never re-read it would keep accepting under a
        ///     critical overload. With the feature off â€” the shipped default â€” the wait has no deadline at all.
        /// </summary>
        internal const int OverloadPollMilliseconds = 50;

        private readonly Dictionary<int, H1InlineConnection> _connections = new(256);
        private readonly MacH1InlineReactor _reactor;
        private readonly int _index;
        private readonly MacKevent[] _events = new MacKevent[WaitSlots];
        private readonly MacKevent[] _changes = new MacKevent[MaxPendingChanges];

        /// <summary>
        ///     Clients the accepting shard has handed to this one, in acceptance order. Written by the accepting thread
        ///     and drained by this shard's own thread, so it is a lock-free queue rather than the shard-local table.
        /// </summary>
        private readonly ConcurrentQueue<H1InlineIntake> _intake = new();

        /// <summary>Origin-TLS handoffs queued for this shard, drained on this shard's own thread; the origin connect and handshake run non-blockingly on the shard.</summary>
        private readonly ConcurrentQueue<H1InlineOriginTlsIntake> _originIntake = new();

        private int _pendingChanges;
        private int _listener = -1;
        private int _queue = -1;
        private Thread? _thread;

        internal Shard(MacH1InlineReactor reactor, int index)
        {
            _reactor = reactor;
            _index = index;
        }

        internal int BoundPort { get; private set; }

        /// <summary>Clients waiting in this shard's intake queue, so a test can see the handoff landed.</summary>
        internal int IntakeDepth => _intake.Count;

        /// <summary>Connections this shard has started, so a test can see the distribution the round-robin produced.</summary>
        internal int StartedConnections => Volatile.Read(ref _startedConnections);

        private int _startedConnections;

        /// <summary>
        ///     Interest changes this shard has collected, and kernel submissions they were delivered in. A test asserts the
        ///     second stays well below the first, which is what proves the batching is real rather than incidental.
        /// </summary>
        internal int InterestChanges => Volatile.Read(ref _interestChanges);

        internal int ChangeSubmissions => Volatile.Read(ref _changeSubmissions);

        private int _interestChanges;
        private int _changeSubmissions;

        /// <inheritdoc />
        public bool WriteInterestIsOneShot => true;

        /// <summary>
        ///     Only <c>MSG_DONTWAIT</c>: Darwin suppresses a broken pipe with <c>SO_NOSIGPIPE</c> on the socket rather
        ///     than with a <c>send</c> flag, and both listeners and dialed descriptors carry that option.
        /// </summary>
        public int SendFlags => MacKqueueInterop.MsgDontWait;

        public int PeekFlags => MacKqueueInterop.MsgDontWait | MacKqueueInterop.MsgPeek;

        public int RecvFlags => MacKqueueInterop.MsgDontWait;

        /// <summary>
        ///     Creates this shard's queue, its wake event, its intake event, and â€” for the accepting shard only â€” the
        ///     shared listener registration.
        /// </summary>
        /// <param name="ownsListener">True for the one shard that accepts on the reactor's shared listener.</param>
        internal bool TryCreateQueue(bool ownsListener)
        {
            var queue = MacKqueueInterop.Kqueue();
            if (queue < 0)
            {
                return false;
            }

            // Both user events are registered first so a stop or a handoff cannot race a shard that is already waiting.
            if (MacKqueueInterop.AddWake(queue) != 0 || MacKqueueInterop.AddIntake(queue) != 0)
            {
                MacKqueueInterop.Close(queue);
                return false;
            }

            if (ownsListener)
            {
                var listener = _reactor.Listener;
                if (listener < 0 || MacKqueueInterop.AddRead(queue, listener) != 0)
                {
                    MacKqueueInterop.Close(queue);
                    return false;
                }

                _listener = listener;

                // The port is read from the shared listener once, so an ephemeral bind (port 0) is one port for the
                // whole reactor rather than one per shard.
                BoundPort = MacKqueueInterop.ReadBoundPort(listener);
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

        /// <summary>Signals this shard's wake event so a stop or a drain is seen without waiting for client traffic.</summary>
        internal void Wake()
        {
            var queue = _queue;
            if (queue >= 0)
            {
                MacKqueueInterop.TriggerWake(queue);
            }
        }

        /// <summary>
        ///     Hands an accepted client to this shard: it joins the intake queue and the shard is triggered, so the
        ///     client is served on this shard's own thread. Safe from the accepting shard's thread.
        /// </summary>
        /// <returns><see langword="false" /> when the shard has no queue to wake, so the caller can refuse instead.</returns>
        internal bool Offer(int client) => Offer(new H1InlineIntake(client, null));

        internal bool Offer(H1InlineIntake intake)
        {
            var queue = _queue;
            if (queue < 0)
            {
                return false;
            }

            _intake.Enqueue(intake);
            MacKqueueInterop.TriggerIntake(queue);
            return true;
        }

        /// <summary>Queues an origin-TLS handoff for this shard to attach and triggers it; the origin connect and handshake run non-blockingly on the shard.</summary>
        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff)
        {
            var queue = _queue;
            if (queue < 0)
            {
                return false;
            }

            _originIntake.Enqueue(new H1InlineOriginTlsIntake(connection, originFd, handoff));
            MacKqueueInterop.TriggerIntake(queue);
            return true;
        }

        /// <summary>Closes the shared listener when this shard is the accepting one, leaving served pairs untouched.</summary>
        private void CloseListenerForDrain()
        {
            var listener = _listener;
            if (listener < 0)
            {
                return;
            }

            // Detach before closing so a later event for this descriptor number cannot make the shard accept on a
            // recycled one, and drop the kernel filter first because a registration survives the close.
            _listener = -1;
            MacKqueueInterop.Remove(_queue, listener);
            _reactor.CloseListener();
        }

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

                    // One submission for every interest change the iteration produced. The relay reports what a side
                    // needs and the shard decides when to ask the kernel, so a burst of exchanges costs one change
                    // call rather than one per transition.
                    FlushChanges();
                    SweepTunnelDrains();
                    SweepOriginHandshakeDeadlines();
                }
            }
            catch (Exception)
            {
                // A shard must never die with its listener still bound: a shared listener keeps handing this shard new
                // connections through the intake queue, and with no thread draining it each client would wait until its
                // own timeout. The cleanup below closes the listener, so the kernel refuses those clients instead.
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
            // The events array is contiguous blittable memory, so a reference to its first element is the base the
            // kernel writes `ready` records into; nothing is copied and no pointer is taken in this file.
            //
            // The wait normally has no deadline: a stop, a drain, and a handoff all arrive as a user event, so a silent
            // shard sleeps in the kernel instead of waking on a timer to re-read server state that has not changed.
            // Overload protection is the one state change that flips without a wake â€” a sampler decides it on another
            // thread â€” so while it is enabled the wait is bounded, which is the only case a poll is still needed for.
            // A tunnel drain deadline and an origin TLS handshake deadline are the others: both must fire even when
            // neither peer sends another byte.
            var poll = _reactor.Server.OverloadProtectionEnabled
                       || H1InlineCounters.TunnelDrains > 0
                       || H1InlineCounters.OriginHandshakes > 0;
            var ready = poll
                ? MacKqueueInterop.WaitForEvents(_queue, ref MemoryMarshal.GetArrayDataReference(_events),
                    _events.Length, OverloadPollMilliseconds)
                : MacKqueueInterop.WaitForEvents(_queue, ref MemoryMarshal.GetArrayDataReference(_events),
                    _events.Length);
            if (ready > 0)
            {
                return ready;
            }

            // An interrupted wait is ordinary. A fatal queue error cannot be recovered from in place, because rebuilding
            // the queue would drop every connection on it, so the shard returns to the wait and lets a stop end it.
            return 0;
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

        /// <summary>
        ///     Queues one interest change for the next submission. Nothing reaches the kernel until
        ///     <see cref="FlushChanges" />, which is what makes a dispatch iteration cost one change call.
        /// </summary>
        private void Queue(in MacKevent change)
        {
            if (_pendingChanges == _changes.Length)
            {
                // The batch is full: submit what is collected so the ordering the relay expects is preserved, then
                // start a new batch with this change.
                FlushChanges();
            }

            _changes[_pendingChanges++] = change;
            Interlocked.Increment(ref _interestChanges);
        }

        /// <summary>
        ///     Submits every collected change in one <c>kevent</c> call. A submission the kernel refuses with
        ///     <c>ENOENT</c> â€” a one-shot write filter that was already spent, or a filter for a descriptor that has
        ///     gone â€” is retried one at a time, so one harmless miss cannot discard the rest of the batch. Any other
        ///     error is left alone: the shard cannot repair its own queue, and dropping the connection here would turn
        ///     a kernel-level condition into a client-visible reset.
        /// </summary>
        internal void FlushPendingChanges() => FlushChanges();

        private void FlushChanges()
        {
            var count = _pendingChanges;
            if (count == 0 || _queue < 0)
            {
                _pendingChanges = 0;
                return;
            }

            _pendingChanges = 0;
            Interlocked.Increment(ref _changeSubmissions);
            if (MacKqueueInterop.Submit(_queue, ref MemoryMarshal.GetArrayDataReference(_changes), count) == 0)
            {
                return;
            }

            if (Marshal.GetLastPInvokeError() != MacKqueueInterop.NoEntry)
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                MacKqueueInterop.Submit(_queue, ref _changes[i], 1);
            }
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

            // The listener belongs to the reactor, which closes it once; only the registration here is this shard's.
            _listener = -1;

            // A client that was admitted but never dequeued is this shard's to release: it holds an admission slot and a
            // descriptor, and the shard it was handed to no longer has a thread to serve it.
            while (_intake.TryDequeue(out var stranded))
            {
                stranded.Handoff?.DisposeKeys();
                MacKqueueInterop.Close(stranded.Client);
                if (stranded.Handoff is null)
                {
                    _reactor.Server.ReleaseInlineClient(_reactor._endpoint.EndPoint);
                }
            }

            while (_originIntake.TryDequeue(out var strandedOrigin))
            {
                strandedOrigin.Handoff?.DisposeKeys();
                if (strandedOrigin.Origin >= 0)
                {
                    MacKqueueInterop.Close(strandedOrigin.Origin);
                }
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
                DispatchUserEvent((int)entry.Ident);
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
        ///     Routes a user event: an intake trigger means clients are waiting in the queue, and a wake means the
        ///     shard should re-read server state. A wake is also how a drain reaches a shard with no traffic, which is
        ///     exactly the shard a drain must not leave accepting.
        /// </summary>
        private void DispatchUserEvent(int ident)
        {
            if (ident == MacKqueueInterop.IntakeIdent)
            {
                DrainIntake();
                DrainOriginIntake();
                return;
            }

            if (ident != MacKqueueInterop.WakeIdent)
            {
                return;
            }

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

        /// <summary>A draining server drains this shard's intake and closes the listener rather than taking more.</summary>
        private void DrainIntake()
        {
            // A client that was admitted before the drain flip is still served, matching the Linux shard, where a
            // connect that already reached the listener is relayed. Only new connects are refused.
            while (_intake.TryDequeue(out var intake))
            {
                if (intake.Handoff is not null)
                {
                    if (!_reactor.Server.TryAdmitInlineClient(_reactor._endpoint.EndPoint))
                    {
                        intake.Handoff.DisposeKeys();
                        MacKqueueInterop.Close(intake.Client);
                        continue;
                    }

                    if (!_reactor._endpoint.LaneStillApplies())
                    {
                        ProxyServer.TransferInlineAdmissionToSessionPath(_reactor.Server);
                        _reactor.Server.QueueInlineTlsHandOff(_reactor._endpoint.EndPoint, intake.Client,
                            intake.Handoff, H1InlineHandoffReason.RequiresRewrite);
                        continue;
                    }
                }

                StartConnection(intake.Client, intake.Handoff);
            }

            if (_reactor.Server.IsDrainingNewConnections)
            {
                CloseListenerForDrain();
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

        /// <summary>
        ///     Accepts everything the shared listener has queued and hands each client to a shard by round-robin. The
        ///     accepting shard takes its own turn through the same queue, so a client can land here without a hop.
        /// </summary>
        private void AcceptAll()
        {
            while (true)
            {
                // A draining server must stop taking new connections, and it must not swallow them either: closing the
                // listener hands those clients to whoever is still listening, and when nobody is, the kernel refuses
                // the connect outright â€” the refusal an orderly drain should produce.
                if (_reactor.Server.IsDrainingNewConnections)
                {
                    CloseListenerForDrain();
                    return;
                }

                var listener = _listener;
                if (listener < 0)
                {
                    return;
                }

                var client = MacKqueueInterop.Accept(listener, 0, 0);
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
                var target = _reactor._shards[_reactor.NextShardIndex()];

                // The accepting shard hands off even to itself: its queue is drained by the same loop, one intake event
                // later, so accepting never waits behind a relay it could have started inline. That keeps accept latency
                // independent of whatever the round-robin happens to pick while a large response is mid-write.
                if (target.Offer(new H1InlineIntake(client, null)))
                {
                    continue;
                }

                StartConnection(client);
            }
        }

        /// <summary>Starts a relay for one already-admitted, already-prepared client on this shard's thread.</summary>
        private void StartConnection(int client, H1InlineTlsHandoff? handoff = null)
        {
            if (handoff is not null && handoff.Ciphertext.Length > H1InlineConnection.ReadBufferBytes)
            {
                ProxyServer.TransferInlineAdmissionToSessionPath(_reactor.Server);
                _reactor.Server.QueueInlineTlsHandOff(_reactor._endpoint.EndPoint, client, handoff,
                    H1InlineHandoffReason.BodyTooLarge);
                return;
            }

            Interlocked.Increment(ref _startedConnections);
            var connection = new H1InlineConnection(this, _reactor.Server, _reactor._target, client, handoff);
            _connections[client] = connection;
            if (!connection.Register())
            {
                _connections.Remove(client);
                connection.Close();
            }
        }

        /// <inheritdoc />
        public bool RegisterRead(int descriptor)
        {
            // Submitted immediately rather than batched: this runs once per accepted client and once per origin dial, and
            // the relay needs to know whether the kernel accepted the registration before it relies on it.
            var queue = _queue;
            if (queue < 0)
            {
                return false;
            }

            return MacKqueueInterop.AddRead(queue, descriptor) == 0;
        }

        /// <inheritdoc />
        public void PrepareDescriptor(int descriptor) => MacKqueueInterop.PrepareDescriptor(descriptor);

        /// <inheritdoc />
        /// <remarks>
        ///     Readability is already registered, so it is enabled or disabled rather than re-added. A writable signal is
        ///     added one-shot, which is idempotent in effect: after the kernel delivers and removes it, the relay's own
        ///     interest recompute adds it again only if the write is still blocked.
        /// </remarks>
        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted)
        {
            if (_queue < 0)
            {
                return false;
            }

            Queue(MacKqueueInterop.ReadToggle(descriptor, readEnabled));
            if (writeWanted)
            {
                Queue(MacKqueueInterop.WriteArm(descriptor));
            }

            return true;
        }

        /// <inheritdoc />
        public void Detach(H1InlineConnection connection, int client, int origin)
        {
            if (client >= 0)
            {
                _connections.Remove(client);
                // A filter the kernel already holds survives the close and a descriptor number is reused immediately, so
                // the event would arrive here for a descriptor the session path now owns. Deleting it before the close
                // is what makes a handoff safe, and the flush here is what puts the delete ahead of that close.
                Release(client);
            }

            if (origin >= 0)
            {
                _connections.Remove(origin);
                Release(origin);
            }
        }

        /// <inheritdoc />
        public void Release(int descriptor)
        {
            if (descriptor < 0 || _queue < 0)
            {
                return;
            }

            Queue(MacKqueueInterop.Delete(descriptor, MacKqueueInterop.FilterRead));
            Queue(MacKqueueInterop.Delete(descriptor, MacKqueueInterop.FilterWrite));

            // A descriptor leaves the shard only through here, and the caller closes it immediately afterwards, so the
            // deletes have to reach the kernel first.
            FlushChanges();
        }

        /// <inheritdoc />
        public void ShutdownWrite(int descriptor) => MacKqueueInterop.Shutdown(descriptor, MacKqueueInterop.ShutWr);

        /// <inheritdoc />
        /// <remarks>
        ///     Darwin expresses the same option pair through its own wrapper and its own option number, so the shared
        ///     relay's close decision stays one decision on both hosts.
        /// </remarks>
        public bool SetLinger(int descriptor, int seconds) => MacKqueueInterop.SetLinger(descriptor, seconds);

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
