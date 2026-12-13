using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Process-lifetime cache of hosts that failed origin TLS under MITM. Approximate LRU:
///     last-access is updated on bypass hit and on record only — not on every CONNECT miss.
/// </summary>
internal sealed class DecryptBypassCache
{
    private readonly ConcurrentDictionary<string, Entry> cache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Threading.Lock writeGate = new();

    private TimeSpan ttl = TimeSpan.FromMinutes(30);
    private int maxEntries = 256;
    private int strikeThreshold = 2;

    internal TimeSpan Ttl
    {
        get => ttl;
        set => ttl = value <= TimeSpan.Zero ? TimeSpan.FromMinutes(30) : value;
    }

    internal int MaxEntries
    {
        get => maxEntries;
        set => maxEntries = value < 1 ? 1 : value;
    }

    internal int StrikeThreshold
    {
        get => strikeThreshold;
        set => strikeThreshold = value < 1 ? 1 : value;
    }

    internal int Count => cache.Count;

    /// <summary>
    ///     Returns true when decrypt should be skipped. Updates last-access only on a bypass hit.
    /// </summary>
    internal bool ShouldBypass(string? host)
    {
        if (!IsBypassActive(host))
            return false;

        var key = Normalize(host!);
        if (cache.TryGetValue(key, out var entry))
            entry.LastAccessUtc = DateTime.UtcNow;
        return true;
    }

    /// <summary>
    ///     Whether bypass is active without mutating last-access (for newly-active event gating).
    /// </summary>
    internal bool IsBypassActive(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var key = Normalize(host);
        // Same gate as writers: BypassActive/ExpiresAtUtc are plain fields, so a lock-free read
        // can observe a torn entry under concurrent MarkBypassed/RecordFailure/Evict.
        lock (writeGate)
        {
            if (!cache.TryGetValue(key, out var entry))
                return false;

            return entry.ExpiresAtUtc > DateTime.UtcNow && entry.BypassActive;
        }
    }

    /// <summary>
    ///     Records an origin TLS handshake failure. When strikes reach the threshold, bypass becomes active.
    ///     Returns true when bypass is (now) active.
    /// </summary>
    internal bool RecordFailure(string? host) => RecordFailure(host, out _);

    /// <summary>
    ///     Same as <see cref="RecordFailure(string?)" />, and reports whether this call is the one that turned
    ///     bypass on. Two connections to one host often fail in the same millisecond; callers that log or raise an
    ///     event on activation must act on this result, not on a separate <see cref="IsBypassActive" /> read.
    /// </summary>
    internal bool RecordFailure(string? host, out bool becameActive) =>
        RecordFailure(host, DecryptFailureBypassReason.Unknown, out becameActive);

    /// <summary>
    ///     Records a classified origin failure. The reason is stored for the UI so an operator can tell an
    ///     origin TLS rejection from a bot-management HTTP block.
    /// </summary>
    internal bool RecordFailure(string? host, DecryptFailureBypassReason reason, out bool becameActive)
    {
        becameActive = false;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var key = Normalize(host);
        var now = DateTime.UtcNow;
        bool active;
        // Mutated in place under one lock: ConcurrentDictionary.AddOrUpdate may run its update delegate more
        // than once under contention, which double-counted strikes on a shared mutable entry.
        lock (writeGate)
        {
            if (!cache.TryGetValue(key, out var entry))
            {
                entry = new Entry { LearnedAtUtc = now };
                cache[key] = entry;
            }

            var wasActive = entry.ExpiresAtUtc > now && entry.BypassActive;
            if (entry.ExpiresAtUtc <= now)
            {
                entry.Strikes = 1;
                entry.LearnedAtUtc = now;
                entry.BypassActive = 1 >= StrikeThreshold;
                entry.Reason = reason;
            }
            else
            {
                entry.Strikes++;
                if (entry.Strikes >= StrikeThreshold)
                    entry.BypassActive = true;
                entry.Reason = PreferReason(entry.Reason, reason);
            }

            entry.ExpiresAtUtc = now.Add(Ttl);
            entry.LastAccessUtc = now;
            active = entry.BypassActive;
            becameActive = active && !wasActive;
        }

        EvictIfOverCapacity(protectKey: key);
        return active;
    }

    /// <summary>
    ///     Keeps the most specific reason when one host is learned by more than one path: a
    ///     <see cref="DecryptFailureBypassReason.Unknown" /> first strike must not overwrite the real cause,
    ///     and a concrete reason is kept over <see cref="DecryptFailureBypassReason.Unknown" />.
    /// </summary>
    private static DecryptFailureBypassReason PreferReason(DecryptFailureBypassReason existing,
        DecryptFailureBypassReason incoming)
    {
        if (existing == DecryptFailureBypassReason.Unknown)
            return incoming;
        return incoming == DecryptFailureBypassReason.Unknown ? existing : incoming;
    }

    /// <summary>
    ///     Forces bypass for a host (same-CONNECT opaque fallback after an awaited probe failure).
    ///     Returns true when this call turned bypass on, false when it was already active.
    /// </summary>
    internal bool MarkBypassed(string? host) =>
        MarkBypassed(host, DecryptFailureBypassReason.Unknown, out _);

    /// <summary>
    ///     Forces bypass for a host and records why it was learned. Returns true when this call turned bypass on.
    /// </summary>
    internal bool MarkBypassed(string? host, DecryptFailureBypassReason reason) =>
        MarkBypassed(host, reason, out _);

    /// <summary>
    ///     Forces bypass for a host and reports whether this call turned it on (used to gate the log line and
    ///     the <c>DecryptFailureBypassChanged</c> event exactly once).
    /// </summary>
    internal bool MarkBypassed(string? host, DecryptFailureBypassReason reason, out bool becameActive)
    {
        becameActive = false;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var key = Normalize(host);
        var now = DateTime.UtcNow;
        lock (writeGate)
        {
            if (!cache.TryGetValue(key, out var entry))
            {
                entry = new Entry { LearnedAtUtc = now };
                cache[key] = entry;
            }

            becameActive = !(entry.ExpiresAtUtc > now && entry.BypassActive);
            entry.Strikes = Math.Max(entry.Strikes, Math.Max(StrikeThreshold, 1));
            entry.BypassActive = true;
            entry.ExpiresAtUtc = now.Add(Ttl);
            entry.LastAccessUtc = now;
            entry.Reason = PreferReason(entry.Reason, reason);
            if (entry.LearnedAtUtc == default || becameActive)
                entry.LearnedAtUtc = now;
        }

        EvictIfOverCapacity(protectKey: key);
        return becameActive;
    }

    internal bool Remove(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        return cache.TryRemove(Normalize(host), out _);
    }

    internal void Clear() => cache.Clear();

    internal IReadOnlyList<DecryptFailureBypassEntry> Snapshot()
    {
        var now = DateTime.UtcNow;
        return cache
            .Where(kv => kv.Value.ExpiresAtUtc > now)
            .OrderByDescending(kv => kv.Value.LastAccessUtc)
            .Select(kv => new DecryptFailureBypassEntry(
                kv.Key,
                kv.Value.Strikes,
                kv.Value.LearnedAtUtc,
                kv.Value.ExpiresAtUtc,
                kv.Value.BypassActive,
                kv.Value.Reason))
            .ToList();
    }

    internal void TrimExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var key in cache.Keys)
            if (cache.TryGetValue(key, out var entry) && entry.ExpiresAtUtc <= now)
                cache.TryRemove(key, out _);
    }

    private void EvictIfOverCapacity(string? protectKey = null)
    {
        lock (writeGate)
        {
            var over = cache.Count - MaxEntries;
            if (over <= 0)
                return;

            var now = DateTime.UtcNow;
            foreach (var key in cache.Keys)
                if (cache.TryGetValue(key, out var entry) && entry.ExpiresAtUtc <= now)
                    cache.TryRemove(key, out _);

            over = cache.Count - MaxEntries;
            if (over <= 0)
                return;

            var victims = cache
                .Where(kv => protectKey is null ||
                             !string.Equals(kv.Key, protectKey, StringComparison.OrdinalIgnoreCase))
                .OrderBy(kv => kv.Value.LastAccessUtc)
                .Take(over)
                .Select(kv => kv.Key)
                .ToList();

            foreach (var key in victims)
                cache.TryRemove(key, out _);
        }
    }

    internal static string Normalize(string host)
    {
        host = host.Trim();
        // Strip brackets / port from host:port or [ipv6]:port
        if (host.StartsWith('[') && host.Contains(']'))
        {
            var end = host.IndexOf(']');
            host = host.Substring(1, end - 1);
        }
        else
        {
            var colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon && int.TryParse(host.AsSpan(colon + 1), out _))
                host = host.Substring(0, colon);
        }

        return host.Trim().ToLowerInvariant();
    }

    private sealed class Entry
    {
        internal int Strikes;
        internal DateTime LearnedAtUtc;
        internal DateTime ExpiresAtUtc;
        internal DateTime LastAccessUtc;
        internal bool BypassActive;
        internal DecryptFailureBypassReason Reason;
    }
}
