using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Titanium.Quic;

/// <summary>
/// Connection IDs this endpoint has issued and the ones its peer has issued.
/// Reset tokens are compared without an early exit.
/// </summary>
internal sealed class QuicIdentity
{
    internal const ulong ConnectionIdLimitError = 0x09;

    internal const int ActiveLimit = 8;

    private readonly List<Issued> _issued = [];

    private readonly List<Peer> _peers = [];

    private readonly List<byte[]> _used = [];

    private readonly List<byte[]> _ownedExtra = [];

    private byte[]? _lastMarkedId;

    private ulong _retirePriorTo;

    private int _shardCount;

    private int _shardIndex;

    private byte _shardMask;

    internal static byte StampShardByte(byte randomByte, int shardIndex, int shardCount, byte mask)
    {
        int buckets = 256 / shardCount;
        int raw = (randomByte % buckets) * shardCount + shardIndex;
        return (byte)(raw ^ mask);
    }

    internal void ConfigureShardRouting(int shardIndex, int shardCount, byte mask)
    {
        _shardIndex = shardIndex;
        _shardCount = shardCount;
        _shardMask = mask;
    }

    internal void StampIfConfigured(Span<byte> id)
    {
        if (_shardCount > 1 && id.Length > 0)
        {
            id[0] = StampShardByte(id[0], _shardIndex, _shardCount, _shardMask);
        }
    }

    internal void AddOwnedExtra(ReadOnlySpan<byte> id)
    {
        if (!id.IsEmpty)
        {
            _ownedExtra.Add(id.ToArray());
        }
    }

    internal int IssuedActive
    {
        get
        {
            int count = 0;
            foreach (Issued issued in _issued)
            {
                if (!issued.Retired)
                {
                    count++;
                }
            }

            return count;
        }
    }

    internal int PeerActive
    {
        get
        {
            int count = 0;
            foreach (Peer peer in _peers)
            {
                if (!peer.Retired && !peer.ResetOnly)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>
    /// The destination connection ID to send to. A spare ID is not the one the path is already
    /// routing, so the target stays on the lowest live sequence until <c>retire_prior_to</c> moves it.
    /// Sending on the highest sequence before that uses an ID the peer has not armed, and the peer
    /// answers with a stateless reset.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal byte[]? ActivePeer()
    {
        Peer? chosen = null;
        foreach (Peer peer in _peers)
        {
            if (peer.Retired || peer.ResetOnly)
            {
                continue;
            }

            if (chosen is null || peer.Sequence < chosen.Value.Sequence)
            {
                chosen = peer;
            }
        }

        return chosen?.Id;
    }

    internal void AddIssued(ReadOnlySpan<byte> id)
    {
        _issued.Add(new Issued { Sequence = (ulong)_issued.Count, Id = id.ToArray() });
    }

    internal void AddPeer(ReadOnlySpan<byte> id)
    {
        if (id.IsEmpty || FindPeer(id) is not null)
        {
            return;
        }

        _peers.Add(new Peer { Sequence = (ulong)_peers.Count, Id = id.ToArray() });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Owns(ReadOnlySpan<byte> id)
    {
        foreach (Issued issued in _issued)
        {
            if (!issued.Retired && issued.Id.AsSpan().SequenceEqual(id))
            {
                return true;
            }
        }

        foreach (byte[] extra in _ownedExtra)
        {
            if (extra.AsSpan().SequenceEqual(id))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal byte[]? LongestOwnedPrefix(ReadOnlySpan<byte> datagram)
    {
        byte[]? match = null;
        foreach (Issued issued in _issued)
        {
            if (issued.Retired || !MatchesPrefix(datagram, issued.Id))
            {
                continue;
            }

            if (match is null || issued.Id.Length > match.Length)
            {
                match = issued.Id;
            }
        }

        foreach (byte[] extra in _ownedExtra)
        {
            if (!MatchesPrefix(datagram, extra))
            {
                continue;
            }

            if (match is null || extra.Length > match.Length)
            {
                match = extra;
            }
        }

        return match;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesPrefix(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> id) =>
        datagram.Length >= id.Length && datagram[..id.Length].SequenceEqual(id);

    internal (ulong Sequence, byte[] Id, byte[] Token) Issue()
    {
        byte[] id = new byte[8];
        byte[] token = new byte[16];
        RandomNumberGenerator.Fill(id);
        StampIfConfigured(id);
        RandomNumberGenerator.Fill(token);
        ulong sequence = (ulong)_issued.Count;
        _issued.Add(new Issued { Sequence = sequence, Id = id });
        return (sequence, id, token);
    }

    internal bool TryRetire(ulong sequence, out ulong error)
    {
        error = 0;
        Issued? found = null;
        ulong highest = 0;
        bool any = false;
        foreach (Issued issued in _issued)
        {
            any = true;
            if (issued.Sequence > highest)
            {
                highest = issued.Sequence;
            }

            if (issued.Sequence == sequence)
            {
                found = issued;
            }
        }

        if (!any || sequence > highest || found is null)
        {
            error = QuicFrameReader.ProtocolViolation;
            return false;
        }

        if (found.Retired)
        {
            return true;
        }

        if (IssuedActive <= 1)
        {
            error = QuicFrameReader.ProtocolViolation;
            return false;
        }

        found.Retired = true;
        RetireReset(found.Id);
        return true;
    }

    internal bool TryAddPeer(ulong sequence, ulong retirePriorTo, ReadOnlySpan<byte> id, ReadOnlySpan<byte> token, List<ulong> retire, out ulong error)
    {
        error = 0;
        if (retirePriorTo > _retirePriorTo)
        {
            _retirePriorTo = retirePriorTo;
        }

        RetireSuperseded(retire);
        if (TryMatchPeer(sequence, id, token, out error))
        {
            return error == 0;
        }

        return AddPeer(sequence, id, token, retire, out error);
    }

    private void RetireSuperseded(List<ulong> retire)
    {
        for (int i = 0; i < _peers.Count; i++)
        {
            Peer peer = _peers[i];
            if (peer.Retired || peer.Sequence >= _retirePriorTo)
            {
                continue;
            }

            peer.Retired = true;
            _peers[i] = peer;
            RetireReset(peer.Id);
            retire.Add(peer.Sequence);
        }
    }

    private bool TryMatchPeer(ulong sequence, ReadOnlySpan<byte> id, ReadOnlySpan<byte> token, out ulong error)
    {
        error = 0;
        for (int i = 0; i < _peers.Count; i++)
        {
            Peer peer = _peers[i];
            if (peer.Sequence != sequence)
            {
                continue;
            }

            bool sameId = peer.Id.AsSpan().SequenceEqual(id);
            if (!sameId || (peer.Token is not null && !peer.Token.AsSpan().SequenceEqual(token)))
            {
                error = QuicFrameReader.ProtocolViolation;
                return true;
            }

            if (peer.Token is null)
            {
                peer.Token = token.ToArray();
                _peers[i] = peer;
            }

            return true;
        }

        return false;
    }

    private bool AddPeer(ulong sequence, ReadOnlySpan<byte> id, ReadOnlySpan<byte> token, List<ulong> retire, out ulong error)
    {
        error = 0;
        var added = new Peer
        {
            Sequence = sequence,
            Id = id.ToArray(),
            Token = token.ToArray(),
            Retired = sequence < _retirePriorTo,
        };
        _peers.Add(added);
        if (added.Retired)
        {
            retire.Add(sequence);
        }

        if (PeerActive > ActiveLimit)
        {
            _peers.RemoveAt(_peers.Count - 1);
            error = ConnectionIdLimitError;
            return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkUsed(byte[] connectionId)
    {
        if (ReferenceEquals(connectionId, _lastMarkedId))
        {
            return;
        }

        MarkUsed(connectionId.AsSpan());
        if (connectionId.Length > 0)
        {
            _lastMarkedId = connectionId;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void MarkUsed(ReadOnlySpan<byte> connectionId)
    {
        if (connectionId.IsEmpty || Used(connectionId))
        {
            return;
        }

        _used.Add(connectionId.ToArray());
    }

    internal void RememberResetToken(ReadOnlySpan<byte> connectionId, ReadOnlySpan<byte> token)
    {
        if (connectionId.IsEmpty || token.Length != 16)
        {
            return;
        }

        for (int i = 0; i < _peers.Count; i++)
        {
            if (!_peers[i].Id.AsSpan().SequenceEqual(connectionId))
            {
                continue;
            }

            if (_peers[i].Token is not null)
            {
                return;
            }

            Peer peer = _peers[i];
            peer.Token = token.ToArray();
            _peers[i] = peer;
            return;
        }

        // The token belongs to a connection ID this endpoint chose, not one the
        // peer asked us to send to. Keep it for reset checks only.
        _peers.Add(new Peer
        {
            Sequence = ulong.MaxValue,
            Id = connectionId.ToArray(),
            Token = token.ToArray(),
            ResetOnly = true,
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool MatchesReset(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 21)
        {
            return false;
        }

        ReadOnlySpan<byte> tail = datagram[^16..];
        bool match = false;
        foreach (Peer peer in _peers)
        {
            if (peer.Token is null || peer.Retired || !Used(peer.Id))
            {
                continue;
            }

            match |= CryptographicOperations.FixedTimeEquals(peer.Token, tail);
        }

        return match;
    }

    /// <summary>True when <paramref name="id"/> is a peer connection ID that has been retired.</summary>
    internal bool IsRetiredPeer(ReadOnlySpan<byte> id)
    {
        foreach (Peer peer in _peers)
        {
            if (peer.Id.AsSpan().SequenceEqual(id))
            {
                return peer.Retired;
            }
        }

        return false;
    }

    private void RetireReset(byte[] id)
    {
        for (int i = 0; i < _peers.Count; i++)
        {
            if (_peers[i].Id.AsSpan().SequenceEqual(id))
            {
                Peer peer = _peers[i];
                peer.Retired = true;
                _peers[i] = peer;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Used(ReadOnlySpan<byte> connectionId)
    {
        foreach (byte[] used in _used)
        {
            if (used.AsSpan().SequenceEqual(connectionId))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Peer? FindPeer(ReadOnlySpan<byte> id)
    {
        foreach (Peer peer in _peers)
        {
            if (peer.Id.AsSpan().SequenceEqual(id))
            {
                return peer;
            }
        }

        return null;
    }

    private sealed class Issued
    {
        internal ulong Sequence;

        internal byte[] Id = [];

        internal bool Retired;
    }

    private struct Peer
    {
        internal ulong Sequence;

        internal byte[] Id;

        internal byte[]? Token;

        internal bool Retired;

        internal bool ResetOnly;
    }
}
