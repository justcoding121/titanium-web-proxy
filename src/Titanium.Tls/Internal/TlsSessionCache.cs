using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Titanium.Tls;

internal sealed class TlsResumptionTicket
{
    internal readonly struct TicketMaterial
    {
        internal byte[] Ticket { get; init; }

        internal uint Lifetime { get; init; }

        internal uint AgeAdd { get; init; }

        internal byte[] Nonce { get; init; }

        internal byte[] Psk { get; init; }

        internal ushort Cipher { get; init; }

        internal long IssuedUnixSeconds { get; init; }

        internal uint MaxEarlyData { get; init; }
    }

    internal TlsResumptionTicket(TicketMaterial material)
    {
        Ticket = material.Ticket;
        LifetimeSeconds = material.Lifetime;
        AgeAdd = material.AgeAdd;
        Nonce = material.Nonce;
        Psk = material.Psk;
        CipherSuite = material.Cipher;
        IssuedUnixSeconds = material.IssuedUnixSeconds;
        MaxEarlyData = material.MaxEarlyData;
    }

    internal byte[] Ticket { get; }

    internal uint LifetimeSeconds { get; }

    internal uint AgeAdd { get; }

    internal byte[] Nonce { get; }

    internal byte[] Psk { get; }

    internal ushort CipherSuite { get; }

    internal long IssuedUnixSeconds { get; }

    /// <summary>Bytes of 0-RTT the ticket allows. Zero means the client must not offer early data.</summary>
    internal uint MaxEarlyData { get; }

    internal void Clear()
    {
        CryptographicOperations.ZeroMemory(Psk);
    }
}

internal interface ITlsSessionCache
{
    bool TryGet(string serverName, string profileName, long nowUnixSeconds, out TlsResumptionTicket ticket);

    void Store(string serverName, string profileName, TlsResumptionTicket ticket);

    void Forget(string serverName, string profileName);
}

/// <summary>Bounded in-memory tickets, keyed by server name and profile name.</summary>
/// <remarks>
///     The cache holds the resumption PSK for every entry, so disposing it wipes each one. A handler owns its
///     cache for its own lifetime and releases it with the handler, which keeps a ticket secret from outliving
///     the client that could present it.
/// </remarks>
internal sealed class MemoryTlsSessionCache : ITlsSessionCache, IDisposable
{
    internal const int Capacity = 32;

    internal int QueuedKeys
    {
        get
        {
            lock (_gate) return _order.Count;
        }
    }

    private readonly Dictionary<string, TlsResumptionTicket> _items = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly System.Threading.Lock _gate = new();
    private bool _disposed;

    public bool TryGet(string serverName, string profileName, long nowUnixSeconds, out TlsResumptionTicket ticket)
    {
        string key = Key(serverName, profileName);
        lock (_gate)
        {
            ticket = null!;
            if (_disposed || !_items.TryGetValue(key, out TlsResumptionTicket? found))
            {
                return false;
            }

            if (found.LifetimeSeconds == 0 || nowUnixSeconds > found.IssuedUnixSeconds + found.LifetimeSeconds)
            {
                found.Clear();
                _items.Remove(key);
                return false;
            }

            ticket = found;
            return true;
        }
    }

    public void Store(string serverName, string profileName, TlsResumptionTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        string key = Key(serverName, profileName);
        lock (_gate)
        {
            if (_disposed)
            {
                // A handshake that finished after its handler went away has nowhere to keep the ticket.
                ticket.Clear();
                return;
            }

            if (_items.TryGetValue(key, out TlsResumptionTicket? previous))
            {
                previous.Clear();
            }
            else
            {
                _order.Enqueue(key);
            }

            _items[key] = ticket;
            while (_items.Count > Capacity && _order.TryDequeue(out string? old))
            {
                if (_items.Remove(old, out TlsResumptionTicket? evicted))
                {
                    evicted.Clear();
                }
            }
        }
    }

    public void Forget(string serverName, string profileName)
    {
        string key = Key(serverName, profileName);
        lock (_gate)
        {
            if (_items.Remove(key, out TlsResumptionTicket? evicted))
            {
                evicted.Clear();
            }
        }
    }

    /// <summary>Wipes every stored resumption secret. A later <see cref="TryGet"/> misses.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (TlsResumptionTicket ticket in _items.Values)
            {
                ticket.Clear();
            }

            _items.Clear();
            _order.Clear();
        }
    }

    private static string Key(string serverName, string profileName)
    {
        return serverName + "\n" + profileName;
    }
}
