#pragma warning disable CA1416
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Quic;

/// <summary>
///     Shares origin QUIC connections for one cache key. A cold authority uses one connection.
///     Further connections are dialed only when every live connection is past its soft stream cap
///     or the peer's bidirectional stream credit is exhausted, and never beyond
///     <see cref="Options.ProxyResourceLimits.MaxOriginQuicConnectionsPerAuthority" />.
///     <para>
///         Callers obtain a connection with <see cref="GetOrCreateAsync" />, which registers an
///         in-flight stream, and must pair it with <see cref="ReleaseAsync" />. A connection that
///         turns out to be unusable is retired via <see cref="InvalidateAsync" /> so that later
///         requests miss that instance only; healthy siblings stay in the pool.
///     </para>
/// </summary>
internal sealed class QuicConnectionPool : IAsyncDisposable
{
    /// <summary>
    ///     How many times <see cref="Http3.Http3OriginBridge" /> retries after finding the shared
    ///     connection unusable before giving up on HTTP/3 for the origin. More than one is worth
    ///     attempting because two requests can race to discover the same dead connection, so a retry
    ///     can occasionally pick up another connection that went stale at the same moment.
    /// </summary>
    internal const int MaxStaleConnectionRetries = 2;

    // MsQuic's negotiated idle timeout is often well under 90s; keeping dead connections that long
    // causes OpenOutboundStreamAsync to fail with "timed out from inactivity" and forces the
    // stale-retry loop on the next request. Align closer to a typical peer idle window.
    private static readonly TimeSpan IdleConnectionTimeout = TimeSpan.FromSeconds(30);

    // Idle sweep interval: keep well under IdleConnectionTimeout so a connection that goes idle while
    // its origin is never requested again (and so never hits the lazy check in GetOrCreateAsync) is
    // still proactively disposed instead of holding its UDP socket/QUIC state open indefinitely.
    private static readonly TimeSpan IdleSweepInterval = TimeSpan.FromSeconds(10);

    // How long a background warm-up may spend establishing a connection before being abandoned. The
    // request that triggered it has already been served over TCP, so this only bounds wasted work.
    private static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, OriginEntry> _pool = new();
    private readonly ConcurrentDictionary<string, byte> _warmupsInFlight = new();
    private readonly ProxyServer _proxyServer;
    private readonly IQuicConnectionFactory _factory;
    private readonly SemaphoreSlim _drainGate = new(1, 1);
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Task _cleanupTask;
    private volatile bool _draining;

    /// <summary>
    ///     Test hook. Runs after a handshake returns and before the connection is published, while
    ///     the dial lock is held. Production leaves this null.
    /// </summary>
    internal Func<string, QuicServerConnection, Task>? BeforePublishForTests { get; set; }

    internal QuicConnectionPool(ProxyServer proxyServer)
        : this(proxyServer, new QuicConnectionFactory(proxyServer))
    {
    }

    /// <summary>
    ///     Test seam: inject a fake factory so pool share/invalidate/warmup policy can be exercised
    ///     without MsQuic.
    /// </summary>
    internal QuicConnectionPool(ProxyServer proxyServer, IQuicConnectionFactory factory,
        bool startBackgroundSweep = true)
    {
        _proxyServer = proxyServer;
        _factory = factory;
        // Run on the thread pool so the first sweep (which may complete synchronously if the pool
        // starts empty) cannot block construction. Tests that drive sweeps explicitly disable the
        // background loop so its delayed first pass cannot race an explicit sweep.
        _cleanupTask = startBackgroundSweep
            ? Task.Run(ClearIdleConnectionsAsync, _cleanupCts.Token)
            : Task.CompletedTask;
    }

    /// <summary>
    ///     A drain can flip this field on another thread during the handshake. The read stays in its
    ///     own method so it is not treated as dead after the earlier drain check.
    /// </summary>
    private void NoteUnreachableUnlessDraining(string capabilityKey)
    {
        if (_draining)
        {
            return;
        }

        _proxyServer.NoteHttp3OriginUnreachable(capabilityKey);
    }

    /// <summary>
    ///     Returns a <see cref="QuicServerConnection" /> for the given origin, creating one when every
    ///     live connection is past its soft cap and the authority is under its connection cap. One
    ///     in-flight stream is already registered. The caller must pass the result to
    ///     <see cref="ReleaseAsync" /> or <see cref="InvalidateAsync" /> exactly once.
    /// </summary>
    /// <param name="connectHost">
    ///     The DNS/hostname used for the actual QUIC UDP connection. When an HTTPS/SVCB record
    ///     advertises a TargetName, this will differ from <paramref name="sniHost" />.
    /// </param>
    /// <param name="sniHost">
    ///     The TLS SNI host (origin authority). Used for certificate validation and the cache key's
    ///     security identity so different origins sharing the same connect target are not coalesced.
    ///     When <see langword="null" />, defaults to <paramref name="connectHost" />.
    /// </param>
    /// <param name="failFastHandshake">
    ///     When <see langword="true"/> (default), cap QUIC handshake at 3s for Alt-Svc/SVCB and
    ///     warmup fail-fast before TCP fallback. Pass <see langword="false"/> for Forced H3 so the
    ///     dial uses the full <see cref="ProxyServer.ConnectTimeOutSeconds"/> budget.
    /// </param>
    internal async ValueTask<QuicServerConnection> GetOrCreateAsync( // NOSONAR S107 -- Pool acquire keeps origin identity, proxy, and handshake flags explicit.
        string connectHost,
        int port,
        IPEndPoint? upStreamEndPoint,
        IExternalProxy? upStreamProxy,
        RemoteCertificateValidationCallback? remoteCertificateValidationCallback,
        CancellationToken cancellationToken,
        string? sniHost = null,
        bool failFastHandshake = true,
        string? capabilityKey = null,
        string? precomputedCacheKey = null,
        UpstreamTlsMaterial? tlsMaterial = null)
    {
        if (_draining) throw new InvalidOperationException("QuicConnectionPool is draining.");

        var effectiveSniHost = sniHost ?? connectHost;
        var cacheKey = precomputedCacheKey ?? QuicConnectionFactory.GetCacheKey(connectHost, port, effectiveSniHost,
            upStreamProxy, upStreamEndPoint, tlsMaterial?.Fingerprint);
        var entry = _pool.GetOrAdd(cacheKey, static _ => new OriginEntry());

        // Pin the dictionary entry for this whole acquire so ClearIdleConnectionsAsync cannot
        // remove it between GetOrAdd and CreationGate.WaitAsync. That TOCTOU let concurrent cold
        // callers land on different OriginEntry instances and each open their own connection.
        Interlocked.Increment(ref entry.Interest);
        try
        {
            if (TryPick(entry, out var shared)) return shared;

            return await DialAsync(
                new DialRequest
                {
                    Entry = entry,
                    ConnectHost = connectHost,
                    EffectiveSniHost = effectiveSniHost,
                    Port = port,
                    UpStreamEndPoint = upStreamEndPoint,
                    UpStreamProxy = upStreamProxy,
                    CacheKey = cacheKey,
                    RemoteCertificateValidationCallback = remoteCertificateValidationCallback,
                    FailFastHandshake = failFastHandshake,
                    CapabilityKey = capabilityKey,
                    TlsMaterial = tlsMaterial,
                },
                cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref entry.Interest);
        }
    }

    private readonly struct DialRequest
    {
        internal OriginEntry Entry { get; init; }

        internal string ConnectHost { get; init; }

        internal string EffectiveSniHost { get; init; }

        internal int Port { get; init; }

        internal IPEndPoint? UpStreamEndPoint { get; init; }

        internal IExternalProxy? UpStreamProxy { get; init; }

        internal string CacheKey { get; init; }

        internal RemoteCertificateValidationCallback? RemoteCertificateValidationCallback { get; init; }

        internal bool FailFastHandshake { get; init; }

        internal string? CapabilityKey { get; init; }

        internal UpstreamTlsMaterial? TlsMaterial { get; init; }
    }

    private async ValueTask<QuicServerConnection> DialAsync(DialRequest request, CancellationToken cancellationToken)
    {
        OriginEntry entry = request.Entry;
        string connectHost = request.ConnectHost;
        string effectiveSniHost = request.EffectiveSniHost;
        int port = request.Port;
        IPEndPoint? upStreamEndPoint = request.UpStreamEndPoint;
        IExternalProxy? upStreamProxy = request.UpStreamProxy;
        string cacheKey = request.CacheKey;
        RemoteCertificateValidationCallback? remoteCertificateValidationCallback = request.RemoteCertificateValidationCallback;
        bool failFastHandshake = request.FailFastHandshake;
        string? capabilityKey = request.CapabilityKey;
        UpstreamTlsMaterial? tlsMaterial = request.TlsMaterial;
        QuicServerConnection? spare = null;
        QuicServerConnection? discard = null;
        try
        {
            await entry.CreationGate.WaitAsync(cancellationToken);
            try
            {
                if (_draining) throw new InvalidOperationException("QuicConnectionPool is draining.");
                if (TryPick(entry, out var shared)) return shared;

                // The caller may have queued behind another handshake that has since failed. Re-check
                // before dialing: running a second doomed handshake right after the origin was marked
                // unreachable is exactly the retry the mark exists to prevent.
                if (capabilityKey != null && _proxyServer.Http3OriginCapabilityCache.IsBroken(capabilityKey))
                    throw new OperationCanceledException("QUIC creation skipped: origin marked unreachable.");

                QuicServerConnection created;
                try
                {
                    created = await _factory.CreateAsync(
                        connectHost, effectiveSniHost, port, upStreamEndPoint, upStreamProxy,
                        cacheKey, remoteCertificateValidationCallback, cancellationToken,
                        failFastHandshake, tlsMaterial);
                }
                catch (Exception ex) when (capabilityKey != null
                                           && ex is not (OperationCanceledException or ObjectDisposedException
                                               or InvalidOperationException))
                {
                    // Re-read after the await. A drain can start while the handshake is in flight, and the
                    // check before the dial does not cover that. Mark while still holding CreationGate.
                    NoteUnreachableUnlessDraining(capabilityKey);
                    throw;
                }

                if (_draining)
                {
                    discard = created;
                    throw new InvalidOperationException("QuicConnectionPool is draining.");
                }

                if (!created.TryAcquireStream())
                {
                    discard = created;
                    throw new InvalidOperationException("QUIC connection closed before its first stream could be registered.");
                }

                if (BeforePublishForTests != null)
                    await BeforePublishForTests(cacheKey, created);

                return Publish(entry, created, effectiveSniHost, port, out spare);
            }
            finally
            {
                entry.CreationGate.Release();
            }
        }
        finally
        {
            if (discard != null)
            {
                try { await discard.DisposeAsync(); } catch { /* best effort */ }
            }

            if (spare != null)
                await DisposeSpareAsync(spare);
        }
    }

    /// <summary>
    ///     True when a usable shared connection already exists for the origin, i.e. the next
    ///     <see cref="GetOrCreateAsync" /> will not pay a handshake. A cold origin is where racing the
    ///     TCP path against QUIC is worth doing.
    /// </summary>
    internal bool HasLiveConnection(string connectHost, int port, IPEndPoint? upStreamEndPoint,
        IExternalProxy? upStreamProxy, string? sniHost = null)
    {
        var cacheKey = QuicConnectionFactory.GetCacheKey(connectHost, port, sniHost ?? connectHost,
            upStreamProxy, upStreamEndPoint);
        return HasLiveConnection(cacheKey);
    }

    internal bool HasLiveConnection(string cacheKey)
    {
        if (!_pool.TryGetValue(cacheKey, out var entry)) return false;
        lock (entry.MembersLock)
        {
            foreach (var member in entry.Members)
            {
                if (!member.IsClosed) return true;
            }
        }

        return false;
    }

    /// <summary>How many non-closed members the authority currently holds. Test hook.</summary>
    internal int LiveConnectionCountForTests(string cacheKey)
    {
        if (!_pool.TryGetValue(cacheKey, out var entry)) return 0;
        lock (entry.MembersLock)
        {
            var live = 0;
            foreach (var member in entry.Members)
            {
                if (!member.IsClosed) live++;
            }

            return live;
        }
    }

    /// <summary>Inserts a connection that already exists, as if a racer published it. Test hook.</summary>
    internal void AddLiveMemberForTests(string cacheKey, QuicServerConnection connection)
    {
        var entry = _pool.GetOrAdd(cacheKey, static _ => new OriginEntry());
        lock (entry.MembersLock)
            entry.Members.Add(connection);
    }

    /// <summary>Runs one idle-eviction pass. Test hook.</summary>
    internal Task SweepIdleForTests() => SweepOnceAsync(CancellationToken.None);

    /// <summary>
    ///     Releases a stream previously registered by <see cref="GetOrCreateAsync" />. The connection
    ///     stays shared and available to other requests; only a retired connection whose last stream
    ///     has now finished is disposed.
    /// </summary>
    internal static ValueTask ReleaseAsync(QuicServerConnection connection)
    {
        var remaining = connection.ReleaseStream();
        if (connection.IsClosed && remaining <= 0)
            return connection.DisposeAsync();
        if (remaining <= 0)
            connection.TrimIdle();

        return default;
    }

    /// <summary>
    ///     Retires one connection that has proven unusable and releases the caller's stream. Sibling
    ///     members of the same authority stay pooled. The connection is disposed once the streams
    ///     still running on it have finished.
    /// </summary>
    internal async ValueTask InvalidateAsync(QuicServerConnection connection)
    {
        var clearWarm = true;
        if (_pool.TryGetValue(connection.CacheKey, out var entry))
        {
            lock (entry.MembersLock)
            {
                entry.Members.Remove(connection);
                clearWarm = !HasOpenMember(entry);
            }
        }

        Retire(connection, clearWarm);
        await ReleaseAsync(connection);
    }

    /// <summary>
    ///     Starts establishing a connection to an origin in the background, so a later Auto-mode
    ///     CONNECT that already selected HTTP/3 from the capability cache can reuse it instead of
    ///     paying for the handshake on that request. Returns immediately; at most one warm-up per
    ///     origin runs at a time. Failures are silent — the next CONNECT still takes HTTP/3 and
    ///     handshakes on demand (or stays on TCP if QUIC cannot be established).
    /// </summary>
    /// <param name="capabilityKey">
    ///     Capability-cache key (<c>host:originPort</c>) to mark unreachable when the handshake fails.
    ///     Without it a blackholed UDP path is only discovered by the first real request, which then
    ///     pays the whole handshake timeout on the critical path.
    /// </param>
    internal void BeginWarmup(string connectHost, int port, string sniHost, IPEndPoint? upStreamEndPoint,
        string? capabilityKey = null)
    {
        if (_draining) return;

        if (_proxyServer.Http3WarmOrigins.IsWarm(sniHost, port)) return;

        var originKey = OriginKey(sniHost, port);
        if (!_warmupsInFlight.TryAdd(originKey, 0)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(WarmupTimeout);
                var connection = await GetOrCreateAsync(
                    connectHost, port, upStreamEndPoint, null, null, timeout.Token, sniHost,
                    capabilityKey: capabilityKey);

                // The warm-up wanted the connection established, not used; hand the stream straight
                // back so the connection counts as idle and stays available to real requests.
                await ReleaseAsync(connection);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException
                                           or InvalidOperationException)
            {
                // Shutdown / drain, not a verdict on the origin.
            }
            catch
            {
                // Unreachable over QUIC (UDP blocked, handshake timeout, ...). Remember it so the next
                // CONNECT / request stays on TCP instead of re-running this handshake in the foreground.
                if (capabilityKey != null && !_draining)
                    _proxyServer.NoteHttp3OriginUnreachable(capabilityKey);
            }
            finally
            {
                _warmupsInFlight.TryRemove(originKey, out _);
            }
        }, _cleanupCts.Token);
    }

    private void Retire(QuicServerConnection connection, bool clearWarm)
    {
        connection.TryScheduleDisposal();
        if (clearWarm)
            _proxyServer.Http3WarmOrigins.Clear(connection.HostName, connection.Port);
    }

    private static string OriginKey(string sniHost, int port) => $"{sniHost}:{port}";

    /// <summary>
    ///     Removes and disposes all pooled connections. Called during proxy stop.
    /// </summary>
    public async ValueTask DrainAsync()
    {
        await _drainGate.WaitAsync(_cleanupCts.Token);
        try
        {
            _draining = true;
            foreach (var key in _pool.Keys)
            {
                if (!_pool.TryRemove(key, out var entry)) continue;

                QuicServerConnection[] snapshot;
                lock (entry.MembersLock)
                {
                    snapshot = entry.Members.ToArray();
                    entry.Members.Clear();
                }

                foreach (var connection in snapshot)
                {
                    Retire(connection, clearWarm: true);
                    try { await connection.DisposeAsync(); } catch { /* best effort */ }
                }
            }
        }
        finally
        {
            _drainGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cleanupCts.CancelAsync();
        try { await _cleanupTask; } catch { /* best effort */ }

        // Drain while the CTS is still alive so WaitAsync can observe the token; dispose after.
        try { await DrainAsync(); } catch (OperationCanceledException) { /* shutting down */ }
        _cleanupCts.Dispose();
        _drainGate.Dispose();
    }

    private int MaxConnections() =>
        Math.Max(1, _proxyServer.ResourceLimits.EffectiveMaxOriginQuicConnectionsPerAuthority());

    private int SoftCap(int maxConns)
    {
        var streams = _proxyServer.ResourceLimits.MaxConcurrentStreamsPerConnection;
        return Math.Max(1, streams / Math.Max(1, maxConns * 4));
    }

    /// <summary>
    ///     Picks a member that is under the soft cap, or the least-loaded member when the authority
    ///     is already at its connection cap. Returns <see langword="false" /> when the caller should dial.
    /// </summary>
    private bool TryPick(OriginEntry entry, out QuicServerConnection connection)
    {
        var maxConns = MaxConnections();
        var soft = SoftCap(maxConns);
        List<QuicServerConnection>? doomed = null;
        var picked = false;
        connection = null!;
        lock (entry.MembersLock)
        {
            doomed = RemoveClosed(entry);
            var live = entry.Members.Count;
            if (live != 0)
            {
                var start = entry.RrIndex % live;
                if (start < 0) start = 0;
                picked = TryPickMember(entry, live, start, soft, out connection);

                if (!picked && live >= maxConns)
                    picked = TryAcquireLeastLoaded(entry, ref doomed, out connection);
            }
        }

        AbandonClosed(entry, doomed);
        return picked;
    }

    private static bool TryPickMember(OriginEntry entry, int live, int start, int soft, out QuicServerConnection connection)
    {
        for (var n = 0; n < live; n++)
        {
            var index = start + n;
            if (index >= live) index -= live;
            var member = entry.Members[index];
            if (member.InFlightStreams >= soft || member.ApproachesPeerStreamLimit)
                continue;
            if (!member.TryAcquireStream())
                continue;

            entry.RrIndex = index + 1 == live ? 0 : index + 1;
            connection = member;
            return true;
        }

        connection = null!;
        return false;
    }

    private QuicServerConnection Publish(OriginEntry entry, QuicServerConnection created, string sniHost, int port,
        out QuicServerConnection? spare)
    {
        var maxConns = MaxConnections();
        List<QuicServerConnection>? doomed;
        QuicServerConnection result;
        lock (entry.MembersLock)
        {
            doomed = RemoveClosed(entry);
            spare = null;
            if (entry.Members.Count >= maxConns && TryAcquireLeastLoaded(entry, ref doomed, out var least))
            {
                spare = created;
                result = least;
            }
            else
            {
                entry.Members.Add(created);
                result = created;
            }
        }

        AbandonClosed(entry, doomed);
        if (spare == null)
            _proxyServer.Http3WarmOrigins.Mark(sniHost, port);
        return result;
    }

    // Caller holds MembersLock. Closed members with no streams are returned so the caller can dispose
    // them after releasing the lock.
    private static List<QuicServerConnection>? RemoveClosed(OriginEntry entry)
    {
        List<QuicServerConnection>? doomed = null;
        for (var i = entry.Members.Count - 1; i >= 0; i--)
        {
            var member = entry.Members[i];
            if (!member.IsClosed) continue;
            entry.Members.RemoveAt(i);
            if (member.InFlightStreams > 0) continue;
            doomed ??= new List<QuicServerConnection>();
            doomed.Add(member);
        }

        return doomed;
    }

    // Caller holds MembersLock.
    private static bool TryAcquireLeastLoaded(OriginEntry entry, ref List<QuicServerConnection>? doomed,
        out QuicServerConnection connection)
    {
        while (entry.Members.Count > 0)
        {
            var bestIndex = 0;
            var bestLoad = entry.Members[0].InFlightStreams;
            for (var i = 1; i < entry.Members.Count; i++)
            {
                var load = entry.Members[i].InFlightStreams;
                if (load < bestLoad)
                {
                    bestLoad = load;
                    bestIndex = i;
                }
            }

            var best = entry.Members[bestIndex];
            if (best.TryAcquireStream())
            {
                connection = best;
                return true;
            }

            entry.Members.RemoveAt(bestIndex);
            if (best.InFlightStreams <= 0)
            {
                doomed ??= new List<QuicServerConnection>();
                doomed.Add(best);
            }
        }

        connection = null!;
        return false;
    }

    private static bool HasOpenMember(OriginEntry entry)
    {
        foreach (var member in entry.Members)
        {
            if (!member.IsClosed) return true;
        }

        return false;
    }

    private void AbandonClosed(OriginEntry entry, List<QuicServerConnection>? doomed)
    {
        if (doomed == null || doomed.Count == 0) return;

        var host = doomed[0].HostName;
        var port = doomed[0].Port;
        foreach (var member in doomed)
        {
            if (member.InFlightStreams > 0)
            {
                lock (entry.MembersLock)
                {
                    if (!entry.Members.Contains(member))
                        entry.Members.Add(member);
                }

                continue;
            }

            member.TryScheduleDisposal();
            _ = member.DisposeAsync().AsTask();
        }

        bool anyLive;
        lock (entry.MembersLock)
            anyLive = HasOpenMember(entry);
        if (!anyLive)
            _proxyServer.Http3WarmOrigins.Clear(host, port);
    }

    private static async ValueTask DisposeSpareAsync(QuicServerConnection spare)
    {
        // The spare was acquired so it could be published. Nothing else can see it.
        if (spare.InFlightStreams > 0)
            spare.ReleaseStream();
        if (spare.InFlightStreams > 0)
            return;

        spare.TryScheduleDisposal();
        try { await spare.DisposeAsync(); } catch { /* best effort */ }
    }

    /// <summary>
    ///     Periodically disposes shared connections that have gone idle or closed (without waiting for
    ///     a future <see cref="GetOrCreateAsync" /> call against that same origin, which may never
    ///     come) and removes entries left empty afterward so <see cref="_pool" /> does not grow one
    ///     entry per distinct origin ever contacted for the lifetime of the proxy. Empty-entry removal
    ///     observes <see cref="OriginEntry.Interest" /> so it cannot race concurrent acquires.
    /// </summary>
    private async Task ClearIdleConnectionsAsync() // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        while (!_cleanupCts.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(_cleanupCts.Token);
            }
            catch
            {
                // Best-effort background sweep — never let a transient failure kill the loop.
            }

            try
            {
                await Task.Delay(IdleSweepInterval, _cleanupCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var (key, entry) in _pool)
        {
            var retiring = new List<QuicServerConnection>();
            TakeIdleMembers(entry, retiring);
            foreach (var member in retiring)
            {
                if (member.InFlightStreams > 0)
                {
                    lock (entry.MembersLock)
                    {
                        if (!entry.Members.Contains(member))
                            entry.Members.Add(member);
                    }

                    continue;
                }

                bool clearWarm;
                lock (entry.MembersLock)
                    clearWarm = !HasOpenMember(entry);
                Retire(member, clearWarm);
                try { await member.DisposeAsync(); } catch { /* best effort */ }
            }

            // Drop empty entries only when no GetOrCreateAsync caller still holds Interest.
            // Taking CreationGate alone is not enough: a caller can already have GetOrAdd'd
            // this entry and not yet reached WaitAsync, which used to let the sweep remove
            // the entry and force a second handshake for concurrent cold acquires.
            if (Volatile.Read(ref entry.Interest) != 0) continue;
            if (!await entry.CreationGate.WaitAsync(0, cancellationToken)) continue;
            try
            {
                if (Volatile.Read(ref entry.Interest) != 0) continue;
                bool empty;
                lock (entry.MembersLock)
                    empty = entry.Members.Count == 0;
                if (empty)
                {
                    ((ICollection<KeyValuePair<string, OriginEntry>>)_pool)
                        .Remove(new KeyValuePair<string, OriginEntry>(key, entry));
                }
            }
            finally
            {
                entry.CreationGate.Release();
            }
        }
    }

    private static void TakeIdleMembers(OriginEntry entry, List<QuicServerConnection> retiring)
    {
        lock (entry.MembersLock)
        {
            if (entry.Members.Count == 0) return;

            var now = DateTime.UtcNow;
            var idle = new List<QuicServerConnection>();
            foreach (var member in entry.Members)
            {
                // A connection with streams in flight is busy, however long ago it was created.
                if (member.InFlightStreams > 0) continue;
                if (member.IsClosed || now - member.LastAccess >= IdleConnectionTimeout)
                    idle.Add(member);
            }

            if (idle.Count == 0) return;

            var startedAboveOne = entry.Members.Count > 1;
            var newest = entry.Members[0];
            for (var i = 1; i < entry.Members.Count; i++)
            {
                if (entry.Members[i].LastAccess > newest.LastAccess)
                    newest = entry.Members[i];
            }

            RetireIdle(entry, idle, retiring, newest, startedAboveOne);
        }
    }

    private static void RetireIdle(OriginEntry entry, List<QuicServerConnection> idle, List<QuicServerConnection> retiring,
        QuicServerConnection newest, bool startedAboveOne)
    {
        foreach (var member in idle)
        {
            if (!entry.Members.Contains(member)) continue;
            if (entry.Members.Count > 1)
            {
                // Keep the single newest warm connection; retire the other idle members.
                if (ReferenceEquals(member, newest)) continue;
                entry.Members.Remove(member);
                retiring.Add(member);
                continue;
            }

            // N -> 1 already happened in this pass. The survivor waits for a later sweep.
            if (startedAboveOne) break;

            entry.Members.Remove(member);
            retiring.Add(member);
            break;
        }
    }

    /// <summary>
    ///     The shared connections for one origin, plus the gate that keeps concurrent dials
    ///     single-flight. <see cref="MembersLock" /> is never held across
    ///     <see cref="IQuicConnectionFactory.CreateAsync" /> or
    ///     <see cref="QuicServerConnection.DisposeAsync" />.
    /// </summary>
    private sealed class OriginEntry
    {
        internal readonly SemaphoreSlim CreationGate = new(1, 1);
        internal readonly object MembersLock = new();
        internal readonly List<QuicServerConnection> Members = new();

        /// <summary>
        ///     Number of <see cref="GetOrCreateAsync" /> callers currently using this entry. Prevents the
        ///     idle sweep from removing the entry out from under a caller that has not yet taken
        ///     <see cref="CreationGate" />.
        /// </summary>
        internal int Interest;

        /// <summary>Round-robin start index for the next under-cap pick.</summary>
        internal int RrIndex;
    }
}
#pragma warning restore CA1416
