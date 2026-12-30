#pragma warning disable CA1416 // QuicException is the BCL name. This pool does not start the platform QUIC stack.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Quic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Http3;
using Titanium.Quic;

namespace Titanium.Net.Http;

/// <summary>
/// Keeps pooled HTTP/3 connections per authority.
/// A connection accepts up to the peer's initial stream limit (capped at the RFC-standard 100) concurrent request streams.
/// A further request opens another connection, up to <see cref="TitaniumHttpHandler.MaxConnectionsPerServer"/>, and waits asynchronously when that cap is reached.
/// A GOAWAY on the peer's control stream stops new requests on that connection and closes it once nothing is in flight.
/// The dynamic table is capped at <see cref="Http3Client.TableCapacity"/> bytes.
/// </summary>
internal sealed class Http3Pool : IDisposable
{
    internal const int StreamCap = 100;

    private readonly ConcurrentDictionary<(string Host, int Port), AuthorityBucket> _byAuthority = new();
    private readonly TaskCompletionSource _goAway = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _insert = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _settings = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    /// <summary>Completes when a peer GOAWAY has been read.</summary>
    internal Task GoAwayObserved => _goAway.Task;

    /// <summary>Completes when the peer's encoder stream has inserted one dynamic-table entry.</summary>
    internal Task EncoderInsertObserved => _insert.Task;

    /// <summary>Completes when the peer's first SETTINGS frame has been read.</summary>
    internal Task PeerSettingsObserved => _settings.Task;

    /// <summary>The number of connections still held for any authority.</summary>
    internal int ConnectionCount
    {
        get
        {
            int count = 0;
            foreach (KeyValuePair<(string Host, int Port), AuthorityBucket> pair in _byAuthority)
            {
                count += pair.Value.Entries.Count;
            }

            return count;
        }
    }

    internal async Task<HttpResponseMessage> SendAsync(
        TitaniumHttpHandler handler,
        HttpRequestMessage request,
        Uri uri,
        int port,
        CancellationToken cancellationToken)
    {
        int retries = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Entry entry = await RentAsync(handler, uri, port, cancellationToken).ConfigureAwait(false);
            Flight flight = new(entry);
            try
            {
                return await Http3Client.ExchangeAsync(
                    new Http3Client.Http3Exchange
                    {
                        Connection = entry.Connection,
                        Request = request,
                        Uri = uri,
                        Release = flight.ReleaseAsync,
                        Qpack = entry.Qpack,
                        Encoder = entry.Encoder,
                        Decompression = handler.AutomaticDecompression,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (QuicException ex) when (IsStreamLimit(ex) && retries++ < 1)
            {
                await RetireAsync(entry).ConfigureAwait(false);
                await ReleaseAsync(entry, flight).ConfigureAwait(false);
            }
            catch
            {
                await RetireAsync(entry).ConfigureAwait(false);
                await ReleaseAsync(entry, flight).ConfigureAwait(false);
                throw;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<Entry> entries = new();
        foreach (KeyValuePair<(string Host, int Port), AuthorityBucket> pair in _byAuthority)
        {
            AuthorityBucket bucket = pair.Value;
            bucket.Slow.Wait();
            try
            {
                foreach (KeyValuePair<Entry, byte> inner in bucket.Entries)
                {
                    Entry entry = inner.Key;
                    entry.Retire();
                    if (entry.TryMarkDisposed())
                    {
                        entries.Add(entry);
                    }
                }

                bucket.Entries.Clear();
            }
            finally
            {
                bucket.Slow.Release();
            }

            bucket.SignalWaiters(int.MaxValue);
            bucket.Dispose();
        }

        foreach (Entry entry in entries)
        {
            DisposeEntry(entry);
        }
    }

    private async Task<Entry> RentAsync(
        TitaniumHttpHandler handler,
        Uri uri,
        int port,
        CancellationToken cancellationToken)
    {
        AuthorityBucket bucket = _byAuthority.GetOrAdd((uri.IdnHost, port), static _ => new AuthorityBucket());
        TimeSpan lifetime = handler.PooledConnectionLifetime;
        TimeSpan idle = handler.PooledConnectionIdleTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, typeof(TitaniumHttpHandler));
            long now = Environment.TickCount64;
            if (TryAcquire(bucket, lifetime, idle, now, out Entry entry))
            {
                return entry;
            }

            Entry? rented = null;
            bool wait = false;
            List<Entry> toDispose = new();
            try
            {
                await bucket.Slow.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, typeof(TitaniumHttpHandler));
                    now = Environment.TickCount64;
                    DropExpired(bucket, lifetime, idle, now, toDispose);
                    if (TryAcquire(bucket, lifetime, idle, now, out entry))
                    {
                        rented = entry;
                    }
                    else if (CountLive(bucket) < MaxConnections(handler))
                    {
                        rented = await OpenAsync(handler, uri, port, bucket, cancellationToken).ConfigureAwait(false);
                        bucket.SignalWaiters(Volatile.Read(ref bucket.Waiters));
                    }
                    else
                    {
                        Interlocked.Increment(ref bucket.Waiters);
                        if (TryAcquire(bucket, lifetime, idle, now, out entry))
                        {
                            Interlocked.Decrement(ref bucket.Waiters);
                            rented = entry;
                        }
                        else
                        {
                            wait = true;
                        }
                    }
                }
                finally
                {
                    bucket.Slow.Release();
                }
            }
            finally
            {
                if (toDispose.Count > 0)
                {
                    await DisposeEntriesAsync(toDispose).ConfigureAwait(false);
                }
            }

            if (rented is not null)
            {
                return rented;
            }

            if (wait)
            {
                try
                {
                    await bucket.Available.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref bucket.Waiters);
                }
            }
        }
    }

    private async Task<Entry> OpenAsync(
        TitaniumHttpHandler handler,
        Uri uri,
        int port,
        AuthorityBucket bucket,
        CancellationToken cancellationToken)
    {
        (ManagedQuicConnection connection, ManagedQuicStream encoder) = await Http3Client.ConnectAsync(handler, uri, port, cancellationToken).ConfigureAwait(false);
        int streamLimit = ResolveStreamCap(connection);
        Entry entry = new(connection, encoder, new QpackContext(Http3Client.TableCapacity), bucket, streamLimit);
        entry.AcquireInitial();
        bucket.Entries.TryAdd(entry, 0);
        _ = Http3Client.WatchPeerStreamsAsync(
            connection,
            entry.Qpack,
            () => NoteGoAwayAsync(entry),
            NoteInsertAsync,
            NoteSettingsAsync,
            entry.Lifetime.Token);
        return entry;
    }

    private static int ResolveStreamCap(ManagedQuicConnection connection)
    {
        int peerLimit = connection.InitialPeerBidirectionalStreams();
        if (peerLimit <= 0)
        {
            return StreamCap;
        }

        return peerLimit < StreamCap ? peerLimit : StreamCap;
    }

    private Task NoteInsertAsync()
    {
        _insert.TrySetResult();
        return Task.CompletedTask;
    }

    private Task NoteSettingsAsync()
    {
        _settings.TrySetResult();
        return Task.CompletedTask;
    }

    private Task NoteGoAwayAsync(Entry entry)
    {
        bool dispose = false;
        if (entry.Retire() && entry.TryMarkDisposed())
        {
            entry.Bucket.Entries.TryRemove(entry, out _);
            dispose = true;
        }

        entry.Bucket.SignalCapacity();
        _goAway.TrySetResult();
        return dispose ? DisposeEntryAsync(entry) : Task.CompletedTask;
    }

    private static void DropExpired(
        AuthorityBucket bucket,
        TimeSpan lifetime,
        TimeSpan idle,
        long nowMs,
        List<Entry> toDispose)
    {
        long lifeLimitMs = ToMilliseconds(lifetime);
        long idleLimitMs = ToMilliseconds(idle);
        foreach (KeyValuePair<Entry, byte> pair in bucket.Entries)
        {
            Entry entry = pair.Key;
            if (entry.IsRetired)
            {
                if (entry.InFlight == 0 && entry.TryMarkDisposed())
                {
                    bucket.Entries.TryRemove(entry, out _);
                    toDispose.Add(entry);
                }

                continue;
            }

            if (!entry.IsExpired(nowMs, lifeLimitMs, idleLimitMs))
            {
                continue;
            }

            bool dispose = entry.Retire();
            if (dispose && entry.TryMarkDisposed())
            {
                bucket.Entries.TryRemove(entry, out _);
                toDispose.Add(entry);
            }
        }
    }

    private static bool TryAcquire(
        AuthorityBucket bucket,
        TimeSpan lifetime,
        TimeSpan idle,
        long nowMs,
        out Entry entry)
    {
        long lifeLimitMs = ToMilliseconds(lifetime);
        long idleLimitMs = ToMilliseconds(idle);
        foreach (KeyValuePair<Entry, byte> pair in bucket.Entries)
        {
            Entry candidate = pair.Key;
            if (candidate.TryAcquireStream(nowMs, lifeLimitMs, idleLimitMs))
            {
                entry = candidate;
                return true;
            }
        }

        entry = null!;
        return false;
    }

    private static int CountLive(AuthorityBucket bucket)
    {
        int live = 0;
        foreach (KeyValuePair<Entry, byte> pair in bucket.Entries)
        {
            if (!pair.Key.IsRetired)
            {
                live++;
            }
        }

        return live;
    }

    private static int MaxConnections(TitaniumHttpHandler handler)
    {
        int max = handler.MaxConnectionsPerServer;
        return max < 1 ? 1 : max;
    }

    private static long ToMilliseconds(TimeSpan limit)
    {
        if (limit <= TimeSpan.Zero || limit == Timeout.InfiniteTimeSpan)
        {
            return long.MaxValue;
        }

        double milliseconds = Math.Ceiling(limit.TotalMilliseconds);
        return milliseconds >= long.MaxValue ? long.MaxValue : (long)milliseconds;
    }

    private static Task RetireAsync(Entry entry)
    {
        bool dispose = entry.Retire() && entry.TryMarkDisposed();
        if (dispose)
        {
            entry.Bucket.Entries.TryRemove(entry, out _);
        }

        entry.Bucket.SignalCapacity();
        return dispose ? DisposeEntryAsync(entry) : Task.CompletedTask;
    }

    private static async Task ReleaseAsync(Entry entry, Flight flight)
    {
        if (!flight.TryClaim())
        {
            return;
        }

        bool dispose = entry.ReleaseStream() && entry.TryMarkDisposed();
        if (dispose)
        {
            entry.Bucket.Entries.TryRemove(entry, out _);
        }

        entry.Bucket.SignalCapacity();
        if (dispose)
        {
            await DisposeEntryAsync(entry).ConfigureAwait(false);
        }
    }

    private static async Task DisposeEntriesAsync(List<Entry> entries)
    {
        foreach (Entry entry in entries)
        {
            await DisposeEntryAsync(entry).ConfigureAwait(false);
        }
    }

    private static async Task DisposeEntryAsync(Entry entry)
    {
        try
        {
            await entry.Connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            entry.DisposeQpack();
        }
    }

    private static void DisposeEntry(Entry entry)
    {
        try
        {
            entry.Connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            entry.DisposeQpack();
        }
    }

    private static bool IsStreamLimit(QuicException exception) =>
        string.Equals(exception.Message, "The peer's stream limit is exhausted.", StringComparison.Ordinal);

    private sealed class AuthorityBucket : IDisposable
    {
        internal readonly SemaphoreSlim Slow = new(1, 1);

        internal readonly ConcurrentDictionary<Entry, byte> Entries = new();

        internal readonly SemaphoreSlim Available = new(0, int.MaxValue);

        internal int Waiters;

        public void Dispose()
        {
            Slow.Dispose();
            Available.Dispose();
        }

        internal void SignalCapacity()
        {
            if (Volatile.Read(ref Waiters) > 0)
            {
                SignalWaiters(1);
            }
        }

        internal void SignalWaiters(int count)
        {
            int waiting = Volatile.Read(ref Waiters);
            int remaining = count < waiting ? count : waiting;
            while (remaining > 0)
            {
                try
                {
                    Available.Release();
                }
                catch (SemaphoreFullException)
                {
                    break;
                }

                remaining--;
            }
        }
    }

    private sealed class Flight
    {
        private readonly Entry _entry;
        private int _released;

        internal Flight(Entry entry)
        {
            _entry = entry;
        }

        internal bool TryClaim() => Interlocked.Exchange(ref _released, 1) == 0;

        internal Task ReleaseAsync() => Http3Pool.ReleaseAsync(_entry, this);
    }

    private sealed class Entry
    {
        private const int RetiredFlag = 1 << 30;
        private const int CountMask = RetiredFlag - 1;
        private int _state;
        private int _disposed;
        private int _qpackDisposed;
        private readonly int _streamLimit;
        private readonly long _createdMs;
        private long _lastUsedMs;

        internal Entry(
            ManagedQuicConnection connection,
            ManagedQuicStream encoder,
            QpackContext qpack,
            AuthorityBucket bucket,
            int streamLimit)
        {
            Connection = connection;
            Encoder = encoder;
            Qpack = qpack;
            Bucket = bucket;
            _streamLimit = streamLimit < 1 ? 1 : streamLimit;
            _createdMs = Environment.TickCount64;
            _lastUsedMs = _createdMs;
        }

        internal ManagedQuicConnection Connection { get; }

        internal ManagedQuicStream Encoder { get; }

        internal QpackContext Qpack { get; }

        internal AuthorityBucket Bucket { get; }

        internal CancellationTokenSource Lifetime { get; } = new();

        internal int InFlight => Volatile.Read(ref _state) & CountMask;

        internal bool IsRetired => (Volatile.Read(ref _state) & RetiredFlag) != 0;

        internal void AcquireInitial()
        {
            Volatile.Write(ref _state, 1);
            Volatile.Write(ref _lastUsedMs, Environment.TickCount64);
        }

        internal bool TryAcquireStream(long nowMs, long lifeLimitMs, long idleLimitMs)
        {
            long age = nowMs - _createdMs;
            if (lifeLimitMs != long.MaxValue && age >= lifeLimitMs)
            {
                return false;
            }

            while (true)
            {
                int state = Volatile.Read(ref _state);
                if ((state & RetiredFlag) != 0)
                {
                    return false;
                }

                int inFlight = state & CountMask;
                if (inFlight >= _streamLimit)
                {
                    return false;
                }

                if (inFlight == 0
                    && idleLimitMs != long.MaxValue
                    && nowMs - Volatile.Read(ref _lastUsedMs) >= idleLimitMs)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _state, state + 1, state) == state)
                {
                    Volatile.Write(ref _lastUsedMs, nowMs);
                    return true;
                }
            }
        }

        internal bool IsExpired(long nowMs, long lifeLimitMs, long idleLimitMs)
        {
            if (lifeLimitMs != long.MaxValue && nowMs - _createdMs >= lifeLimitMs)
            {
                return true;
            }

            return InFlight == 0
                && idleLimitMs != long.MaxValue
                && nowMs - Volatile.Read(ref _lastUsedMs) >= idleLimitMs;
        }

        /// <summary>Marks the entry retired. True when it had no in-flight stream and can be disposed now.</summary>
        internal bool Retire()
        {
            while (true)
            {
                int state = Volatile.Read(ref _state);
                if ((state & RetiredFlag) != 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _state, state | RetiredFlag, state) == state)
                {
                    return (state & CountMask) == 0;
                }
            }
        }

        /// <summary>Releases one stream slot. True when the entry is retired and this was the last stream.</summary>
        internal bool ReleaseStream()
        {
            int state = Interlocked.Decrement(ref _state);
            return (state & CountMask) == 0 && (state & RetiredFlag) != 0;
        }

        internal bool TryMarkDisposed()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return false;
            }

            Lifetime.Cancel();
            return true;
        }

        internal void DisposeQpack()
        {
            if (Interlocked.Exchange(ref _qpackDisposed, 1) != 0)
            {
                return;
            }

            Lifetime.Cancel();
            ValueTask disposing = Qpack.DisposeAsync();
            if (!disposing.IsCompletedSuccessfully)
            {
                disposing.AsTask().GetAwaiter().GetResult();
            }
        }
    }
}
