using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Net.Http;

/// <summary>Keeps pooled managed HTTP/2 connections per HTTPS authority.</summary>
internal sealed class Http2Pool : IDisposable
{
    private readonly ConcurrentDictionary<string, Bucket> _byAuthority = new(StringComparer.Ordinal);
    private int _disposed;

    internal async Task<(Http2Connection Connection, int StreamId)> RentAsync(
        TitaniumHttpHandler handler,
        Uri uri,
        int port,
        CancellationToken cancellationToken)
    {
        string key = AuthorityKey(uri.IdnHost, port);
        Bucket bucket = _byAuthority.GetOrAdd(key, static _ => new Bucket());
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, typeof(TitaniumHttpHandler));
            List<Http2Connection> toDispose = new();
            Http2Connection? rented = null;
            int streamId = 0;
            bool wait = false;
            await bucket.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, typeof(TitaniumHttpHandler));
                long now = Environment.TickCount64;
                for (int i = bucket.Connections.Count - 1; i >= 0; i--)
                {
                    Http2Connection candidate = bucket.Connections[i];
                    bool expired = candidate.IsExpired(handler.PooledConnectionLifetime, now);
                    bool idleBucket = (candidate.IsRetired || expired) && candidate.ActiveStreams == 0;
                    if (candidate.IsClosed || idleBucket)
                    {
                        bucket.Connections.RemoveAt(i);
                        toDispose.Add(candidate);
                    }
                    else if (expired)
                    {
                        candidate.RetireConn();
                    }
                }

                foreach (Http2Connection candidate in bucket.Connections)
                {
                    if (candidate.IsRetired || candidate.IsClosed)
                    {
                        continue;
                    }

                    if (candidate.TryAcquireStream(out int id))
                    {
                        rented = candidate;
                        streamId = id;
                        break;
                    }
                }

                if (rented is null)
                {
                    int live = 0;
                    foreach (Http2Connection candidate in bucket.Connections)
                    {
                        if (!candidate.IsRetired && !candidate.IsClosed)
                        {
                            live++;
                        }
                    }

                    if (live < MaxConnections(handler))
                    {
                        Http2Connection created = await Http2Connection.ConnectAsync(
                            handler,
                            uri,
                            port,
                            bucket.SignalCapacity,
                            cancellationToken).ConfigureAwait(false);
                        bucket.Connections.Add(created);
                        if (created.TryAcquireStream(out int id))
                        {
                            rented = created;
                            streamId = id;
                        }
                        else
                        {
                            bucket.Connections.Remove(created);
                            toDispose.Add(created);
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref bucket.Waiters);
                        wait = true;
                    }
                }
            }
            finally
            {
                bucket.Gate.Release();
                foreach (Http2Connection connection in toDispose)
                {
                    connection.Dispose();
                }
            }

            if (rented is not null)
            {
                return (rented, streamId);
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

    internal void Retire(Uri? uri)
    {
        if (uri is null)
        {
            return;
        }

        int port = uri.IsDefaultPort ? 443 : uri.Port;
        if (!_byAuthority.TryGetValue(AuthorityKey(uri.IdnHost, port), out Bucket? bucket))
        {
            return;
        }

        bucket.Gate.Wait();
        try
        {
            foreach (Http2Connection connection in bucket.Connections)
            {
                connection.RetireConn();
            }
        }
        finally
        {
            bucket.Gate.Release();
        }

        bucket.SignalCapacity();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (KeyValuePair<string, Bucket> pair in _byAuthority)
        {
            Bucket bucket = pair.Value;
            List<Http2Connection> connections;
            bucket.Gate.Wait();
            try
            {
                connections = new List<Http2Connection>(bucket.Connections);
                bucket.Connections.Clear();
            }
            finally
            {
                bucket.Gate.Release();
            }

            foreach (Http2Connection connection in connections)
            {
                connection.RetireConn();
                connection.Dispose();
            }

            bucket.SignalCapacity();
        }

        foreach (KeyValuePair<string, Bucket> pair in _byAuthority)
        {
            pair.Value.Dispose();
        }

        _byAuthority.Clear();
    }

    private static int MaxConnections(TitaniumHttpHandler handler)
    {
        int max = handler.MaxConnectionsPerServer;
        return max < 1 ? 1 : max;
    }

    private static string AuthorityKey(string host, int port) =>
        host + ":" + port.ToString(CultureInfo.InvariantCulture);

    private sealed class Bucket : IDisposable
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);

        internal readonly List<Http2Connection> Connections = new();

        internal readonly SemaphoreSlim Available = new(0, int.MaxValue);

        internal int Waiters;

        internal void SignalCapacity()
        {
            int waiting = Volatile.Read(ref Waiters);
            int remaining = waiting;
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

        public void Dispose()
        {
            Gate.Dispose();
            Available.Dispose();
        }
    }
}
