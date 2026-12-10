using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// Single-use register of tickets already accepted for TLS 1.3 0-RTT.
/// A second presentation of the same ticket rejects 0-RTT. The handshake still completes at 1-RTT.
/// </summary>
/// <remarks>
/// <para>
/// Each entry is the SHA-256 of the ticket identity and lives until the expiry the caller passes,
/// which for tickets this stack issues is the ticket lifetime (six hours).
/// </para>
/// <para>
/// The register holds at most <see cref="Capacity"/> unexpired tickets. When it is full, further
/// 0-RTT is rejected and the handshake falls back to 1-RTT. That failure is closed: a full register
/// never accepts early data it cannot remember.
/// </para>
/// <para>
/// The register is process-local. A restart forgets it, so one replay of a ticket that has not yet
/// expired can be accepted after a restart. It also does not bind the application bytes: a new ticket
/// can carry the same request. Callers that speak HTTP apply <see cref="TlsEarlyData"/>.
/// </para>
/// </remarks>
public sealed class EarlyDataAntiReplay
{
    /// <summary>The most unexpired tickets the register holds.</summary>
    public const int Capacity = 4096;

    private readonly Dictionary<TicketKey, long> _entries = new();

    private readonly System.Threading.Lock _gate = new();

    /// <summary>
    /// Records <paramref name="ticketIdentity"/> until <paramref name="expiresUnixSeconds"/>.
    /// Returns false when that ticket was already admitted, is already expired, or the register is full.
    /// </summary>
    /// <param name="ticketIdentity">The ticket ciphertext the client presented.</param>
    /// <param name="nowUnixSeconds">The current time, in seconds since the Unix epoch.</param>
    /// <param name="expiresUnixSeconds">When this ticket stops being eligible. Entries at or before <paramref name="nowUnixSeconds"/> are dropped.</param>
    /// <returns>True when this is the first acceptance of the ticket inside the window.</returns>
    public bool TryAdmit(ReadOnlySpan<byte> ticketIdentity, long nowUnixSeconds, long expiresUnixSeconds)
    {
        if (ticketIdentity.IsEmpty || expiresUnixSeconds <= nowUnixSeconds)
        {
            return false;
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(ticketIdentity, hash);
        var key = new TicketKey(hash);
        lock (_gate)
        {
            Prune(nowUnixSeconds);
            if (_entries.ContainsKey(key) || _entries.Count >= Capacity)
            {
                return false;
            }

            _entries.Add(key, expiresUnixSeconds);
            return true;
        }
    }

    private void Prune(long nowUnixSeconds)
    {
        List<TicketKey>? expired = null;
        foreach (KeyValuePair<TicketKey, long> entry in _entries)
        {
            if (entry.Value <= nowUnixSeconds)
            {
                expired ??= [];
                expired.Add(entry.Key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (TicketKey key in expired)
        {
            _entries.Remove(key);
        }
    }

    private readonly struct TicketKey : IEquatable<TicketKey>
    {
        private readonly ulong _a;
        private readonly ulong _b;
        private readonly ulong _c;
        private readonly ulong _d;

        internal TicketKey(ReadOnlySpan<byte> hash)
        {
            _a = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash);
            _b = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]);
            _c = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash[16..]);
            _d = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash[24..]);
        }

        public bool Equals(TicketKey other) => _a == other._a && _b == other._b && _c == other._c && _d == other._d;

        public override bool Equals(object? obj) => obj is TicketKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);
    }
}
