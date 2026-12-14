using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>One network path. Amplification and validation are per path.</summary>
internal readonly struct PathInfo : IEquatable<PathInfo>
{
    private readonly ushort _localPort;

    private readonly ushort _remotePort;

    private readonly byte _localLength;

    private readonly byte _remoteLength;

    private readonly ulong _localHigh;

    private readonly ulong _localLow;

    private readonly ulong _remoteHigh;

    private readonly ulong _remoteLow;

    internal PathInfo(ReadOnlySpan<byte> localAddress, int localPort, ReadOnlySpan<byte> remoteAddress, int remotePort)
    {
        if (localAddress.Length is < 1 or > 16 || remoteAddress.Length is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(localAddress));
        }

        if ((uint)localPort > ushort.MaxValue || (uint)remotePort > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(localPort));
        }

        _localPort = (ushort)localPort;
        _remotePort = (ushort)remotePort;
        _localLength = (byte)localAddress.Length;
        _remoteLength = (byte)remoteAddress.Length;
        _localHigh = Pack(localAddress, 0);
        _localLow = Pack(localAddress, 8);
        _remoteHigh = Pack(remoteAddress, 0);
        _remoteLow = Pack(remoteAddress, 8);
    }

    public bool Equals(PathInfo other)
    {
        return _localPort == other._localPort
            && _remotePort == other._remotePort
            && _localLength == other._localLength
            && _remoteLength == other._remoteLength
            && _localHigh == other._localHigh
            && _localLow == other._localLow
            && _remoteHigh == other._remoteHigh
            && _remoteLow == other._remoteLow;
    }

    public override bool Equals(object? obj) => obj is PathInfo other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_localPort, _remotePort, _localHigh, _remoteLow);

    private static ulong Pack(ReadOnlySpan<byte> address, int offset)
    {
        ulong value = 0;
        int end = Math.Min(address.Length, offset + 8);
        for (int i = offset; i < end; i++)
        {
            value |= (ulong)address[i] << ((i - offset) * 8);
        }

        return value;
    }
}

internal readonly struct QuicConnectionId : IEquatable<QuicConnectionId>
{
    private readonly byte _length;

    private readonly ulong _first;

    private readonly ulong _second;

    private readonly uint _tail;

    internal QuicConnectionId(ReadOnlySpan<byte> bytes)
    {
        if ((uint)bytes.Length > QuicDatagramReader.MaxConnectionIdLength)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes));
        }

        _length = (byte)bytes.Length;
        _first = Pack(bytes, 0, 8);
        _second = Pack(bytes, 8, 8);
        _tail = (uint)Pack(bytes, 16, 4);
    }

    internal int Length => _length;

    internal bool Matches(ReadOnlySpan<byte> bytes)
    {
        return bytes.Length == _length && new QuicConnectionId(bytes).Equals(this);
    }

    public bool Equals(QuicConnectionId other)
    {
        return _length == other._length && _first == other._first && _second == other._second && _tail == other._tail;
    }

    public override bool Equals(object? obj) => obj is QuicConnectionId other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_length, _first, _second, _tail);

    private static ulong Pack(ReadOnlySpan<byte> bytes, int offset, int width)
    {
        ulong value = 0;
        int end = Math.Min(bytes.Length, offset + width);
        for (int i = offset; i < end; i++)
        {
            value |= (ulong)bytes[i] << ((i - offset) * 8);
        }

        return value;
    }
}

/// <summary>
/// Routes a datagram to a connection that already owns the destination connection ID.
/// An unknown ID does not allocate a connection.
/// </summary>
internal sealed class QuicConnectionTable
{
    private readonly List<QuicConnectionId> _ids = [];

    private readonly List<QuicConnectionCore> _cores = [];

    internal int Count => _cores.Count;

    internal void Add(QuicConnectionId id, QuicConnectionCore core)
    {
        _ids.Add(id);
        _cores.Add(core);
    }

    internal bool TryDispatch(DateTimeOffset now, ReadOnlySpan<byte> datagram, in PathInfo path)
    {
        if (!TryFind(datagram, out QuicConnectionCore? core) || core is null)
        {
            return false;
        }

        core.HandleDatagram(now, datagram, path);
        return true;
    }

    private bool TryFind(ReadOnlySpan<byte> datagram, out QuicConnectionCore? core)
    {
        core = null;
        if (datagram.IsEmpty)
        {
            return false;
        }

        if ((datagram[0] & 0x80) != 0)
        {
            return TryFindLong(datagram, out core);
        }

        return TryFindShort(datagram, out core);
    }

    private bool TryFindLong(ReadOnlySpan<byte> datagram, out QuicConnectionCore? core)
    {
        core = null;
        if (datagram.Length < 6)
        {
            return false;
        }

        int length = datagram[5];
        if (length > QuicDatagramReader.MaxConnectionIdLength || datagram.Length < 6 + length)
        {
            return false;
        }

        var id = new QuicConnectionId(datagram.Slice(6, length));
        for (int i = 0; i < _ids.Count; i++)
        {
            if (_ids[i].Equals(id))
            {
                core = _cores[i];
                return true;
            }
        }

        return false;
    }

    private bool TryFindShort(ReadOnlySpan<byte> datagram, out QuicConnectionCore? core)
    {
        core = null;
        int best = -1;
        for (int i = 0; i < _ids.Count; i++)
        {
            int length = _ids[i].Length;
            if (datagram.Length >= 1 + length && _ids[i].Matches(datagram.Slice(1, length)) && (best < 0 || length > _ids[best].Length))
            {
                best = i;
            }
        }

        if (best < 0)
        {
            return false;
        }

        core = _cores[best];
        return true;
    }
}

/// <summary>
/// Sans-IO connection. Time and datagrams come from the caller. There is no socket and no timer here.
/// </summary>
internal sealed partial class QuicConnectionCore
{
    private readonly List<PathState> _paths = [];

    private readonly List<Staged> _staged = [];

    // Dead prefix of _staged. Removing the front packet advances this instead of shifting the tail, which was quadratic over a flight.
    // The prefix is folded back once it reaches StagedCompactHead. A connection that always has one packet
    // queued would otherwise keep every packet it ever staged, and the backing array doubles onto the large-object heap.
    private int _stagedHead;

    // Fold the dead prefix at this depth. 64 slots stay a small-object array even after the list doubles.
    private const int StagedCompactHead = 64;

    // Trim a backing store larger than this after a fold, so a burst does not pin a large-object array for the connection's life.
    private const int StagedCapacityCeiling = 128;

    // Running O(1) summaries over _staged[_stagedHead.._staged.Count] so SelectStaged, StagedCountedBytes, and FlightInStaged
    // never degrade to O(N^2) scans when a large burst sits behind a closed congestion window.
    private int _stagedExemptCount;

    private int _stagedSharedCount;

    private long _stagedCountedBytes;

    // Ciphertext of steady-state 1-RTT STREAM packets, sealed once and handed to the socket by slice. Null until the first packet that is worth it.
    private byte[]? _flight;

    private int _flightUsed;

    // Flushes that still have slices of _flight in a send. New seals fall back to their own buffers until the count returns to zero.
    private int _flightHolds;

    // Index PreviewTransmit selected. DrainOne consumes it so the packet is not chosen twice.
    private int _prepared = -1;

    // One flight of ciphertext per connection. 64 KiB stays on the small-object heap;
    // the previous 128 KiB rent landed on the large-object heap for every bulk connection.
    internal const int FlightCapacity = 64 * 1024;

    // A 1-RTT payload at least this long is sealed into the flight buffer. The reserve is the short header (1 + destination id + a 2-byte
    // packet number) plus the payload plus the 16-byte tag, and a failed seal rewinds that offset, so the threshold does not change how much
    // room a packet needs. 64 sits under a 129-byte request (about 100 bytes of frames) and leaves a shorter control frame on its own buffer.
    private const int DirectPayloadMinimum = 64;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal DateTimeOffset? NextTimeout()
    {
        // A connection that timed out or took a stateless reset sends nothing more, so no timer can still be due.
        if (IdleTimedOut || ClosedByStatelessReset)
        {
            return null;
        }

        DateTimeOffset? soonest = _loss.Timeout;
        // A send the congestion window is refusing becomes possible when an acknowledgement arrives
        // or when loss recovery fires. Waking on the smoothed round trip only to retry it keeps a
        // sub-millisecond timer due, and the loop never waits for that acknowledgement.
        Consider(_idleDeadline, ref soonest);
        Consider(_keepAliveDeadline, ref soonest);
        Consider(AckDeadline, ref soonest);
        return soonest;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Consider(DateTimeOffset? candidate, ref DateTimeOffset? soonest)
    {
        if (candidate is null)
        {
            return;
        }

        if (soonest is null || candidate.Value < soonest.Value)
        {
            soonest = candidate;
        }
    }

    /// <summary>
    /// A server confirms the handshake when the TLS handshake completes, because completing it means the client's Finished arrived (RFC 9001, section 4.1.2).
    /// A client does not: it completes the handshake one flight earlier than the server and confirms only when HANDSHAKE_DONE arrives. Until then its
    /// Handshake packets stay in flight and are resent when lost, because the client's Finished is the one packet that lets the server finish.
    /// </summary>
    private void ConfirmServerHandshake()
    {
        if (HandshakeComplete && !_client)
        {
            _loss.HandshakeConfirmed = true;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void HandleDatagram(DateTimeOffset now, ReadOnlySpan<byte> datagram, in PathInfo path)
    {
        _now = now;
        ConfirmServerHandshake();

        AddReceived(path, datagram.Length);
        _path = path;
        _hasPath = true;
        if (_engine is not null && !IsClosed)
        {
            AcceptDatagram(datagram);
        }

        ArmKeepAlive();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool HandleTimeout(DateTimeOffset now)
    {
        _now = now;
        ConfirmServerHandshake();

        if (_idleDeadline is DateTimeOffset idle && now >= idle)
        {
            IdleTimedOut = true;
            IsClosed = true;
            _idleDeadline = null;
            _keepAliveDeadline = null;
            return true;
        }

        SendDueAcknowledgement(now);
        bool sentKeepAlive = false;
        if (KeepAliveDue(now))
        {
            SendKeepAlive();
            KeepAlivesSent++;
            _keepAliveDeadline = now + _keepAliveInterval;
            sentKeepAlive = true;
        }
        else
        {
            ArmKeepAlive();
        }

        if (_loss.Timeout is DateTimeOffset due && now >= due)
        {
            int probes = _loss.PtoCount;
            _loss.OnTimeout(now);
            // RFC 9002 section 6.2.4: a probe should carry new data when any is available, even
            // though that packet exceeds the congestion window. Retransmitting the oldest payload
            // instead leaves bytes that already have stream credit unsent, so the peer never reads
            // them and never extends the window.
            if (_loss.PtoCount == probes || !StageCongestionProbe())
            {
                if (_loss.DatagramProbePending && _loss.Pending.Count == 0)
                {
                    // RFC 9221 section 5: a lost DATAGRAM is not retransmitted. The probe is a new PING.
                    SendKeepAlive();
                }
                else
                {
                    foreach (QuicRetransmit probe in _loss.Pending)
                    {
                        Retransmit(probe.Kind, probe.Payload, probe.Length);
                    }
                }
            }

            _loss.DatagramProbePending = false;
            _loss.Pending.Clear();

            ObservePathMtu();
            return true;
        }

        return sentKeepAlive || NextTimeout() is DateTimeOffset pace && now >= pace;
    }

    internal void MarkAddressValidated(in PathInfo path)
    {
        int index = IndexOf(path);
        if (index < 0)
        {
            _paths.Add(new PathState { Path = path, Validated = true });
            return;
        }

        PathState state = _paths[index];
        state.Validated = true;
        _paths[index] = state;
    }

    internal readonly struct TransmitTail
    {
        internal readonly bool Track;
        internal readonly QuicPacketKind Kind;
        internal readonly ulong Number;
        internal readonly byte[]? Payload;
        internal readonly bool Probe;
        internal readonly bool Pmtu;
        internal readonly bool Exempt;

        internal TransmitTail(bool track, QuicPacketKind kind, ulong number, byte[]? payload, bool probe, bool pmtu, bool exempt)
        {
            Track = track;
            Kind = kind;
            Number = number;
            Payload = payload;
            Probe = probe;
            Pmtu = pmtu;
            Exempt = exempt;
        }
    }

    internal bool TryStageTransmit(in PathInfo path, ReadOnlySpan<byte> datagram, TransmitTail tail = default)
    {
        bool track = tail.Track;
        QuicPacketKind kind = tail.Kind;
        ulong number = tail.Number;
        byte[]? payload = tail.Payload;
        bool probe = tail.Probe;
        bool pmtu = tail.Pmtu;
        bool exempt = tail.Exempt;
        if (datagram.IsEmpty || datagram.Length > 65535)
        {
            return false;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(datagram.Length);
        datagram.CopyTo(rented);
        AddStaged(new Staged
        {
            Buffer = rented,
            Length = datagram.Length,
            Path = path,
            Track = track,
            Kind = kind,
            Number = number,
            Payload = payload,
            PayloadLength = payload?.Length ?? 0,
            Probe = probe,
            Pmtu = pmtu,
            Exempt = exempt,
        });
        return true;
    }

    internal readonly struct SealedPacket
    {
        internal QuicPacketKind Kind { get; init; }

        internal ulong Number { get; init; }

        internal byte[] Payload { get; init; }

        internal int PayloadLength { get; init; }

        internal bool PayloadPooled { get; init; }

        internal bool Probe { get; init; }

        internal bool Pmtu { get; init; }

        internal bool Exempt { get; init; }

        internal bool Unreliable { get; init; }

        internal int Offset { get; init; }

        internal bool Shared { get; init; }
    }

    /// <summary>
    /// Stages a sealed packet without copying it: the rented buffer that the packet was sealed into becomes the staged buffer.
    /// On true the core owns the buffer (and the payload copy when it is pooled) and returns them after the send or when the connection closes.
    /// On false the caller still owns both.
    /// </summary>
    internal bool TryStageSealed(in PathInfo path, byte[] sealedBuffer, int length, in SealedPacket sealedPacket)
    {
        QuicPacketKind kind = sealedPacket.Kind;
        ulong number = sealedPacket.Number;
        byte[] payload = sealedPacket.Payload;
        int payloadLength = sealedPacket.PayloadLength;
        bool payloadPooled = sealedPacket.PayloadPooled;
        bool probe = sealedPacket.Probe;
        bool pmtu = sealedPacket.Pmtu;
        bool exempt = sealedPacket.Exempt;
        bool unreliable = sealedPacket.Unreliable;
        int offset = sealedPacket.Offset;
        bool shared = sealedPacket.Shared;
        if (length <= 0 || length > 65535 || (uint)offset > (uint)sealedBuffer.Length || length > sealedBuffer.Length - offset)
        {
            return false;
        }

        AddStaged(new Staged
        {
            Buffer = sealedBuffer,
            Offset = offset,
            Length = length,
            Path = path,
            Track = true,
            Kind = kind,
            Number = number,
            Payload = payload,
            PayloadLength = payloadLength,
            PayloadPooled = payloadPooled,
            Probe = probe,
            Pmtu = pmtu,
            Exempt = exempt,
            Unreliable = unreliable,
            Shared = shared,
        });
        return true;
    }

    /// <summary>Returns every staged, unsent packet's buffers to the pool.</summary>
    private void ReleaseStaged()
    {
        for (int i = _stagedHead; i < _staged.Count; i++)
        {
            Staged staged = _staged[i];
            if (!staged.Shared && staged.Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(staged.Buffer);
            }

            QuicPayloadCopies.Release(staged.Payload, staged.PayloadLength, staged.PayloadPooled);
        }

        _staged.Clear();
        _stagedHead = 0;
        _stagedExemptCount = 0;
        _stagedSharedCount = 0;
        _stagedCountedBytes = 0;
        _flightUsed = 0;
        _flightHolds = 0;
        _prepared = -1;
    }

    internal void Migrate(in PathInfo path)
    {
        _path = path;
        _hasPath = true;
        if (IndexOf(path) < 0)
        {
            _paths.Add(new PathState { Path = path });
        }
    }

    internal TimeSpan SmoothedRtt => _loss.SmoothedRtt;

    /// <summary>Moves the clock forward for work the application starts between datagrams, so an acknowledgement it carries reports the time it waited.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void ObserveTime(DateTimeOffset now)
    {
        if (now > _now)
        {
            _now = now;
        }
    }

    internal long CongestionWindow => _loss.CongestionWindow;

    internal long BytesInFlight => _loss.BytesInFlight;

    internal bool IsPathValidated(in PathInfo path)
    {
        int index = IndexOf(path);
        return index >= 0 && _paths[index].Validated;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int PollTransmit(DateTimeOffset now, Span<byte> destination, out PathInfo path)
    {
        _now = now;
        path = default;
        if (ClosedByStatelessReset || IdleTimedOut)
        {
            return 0;
        }

        // Stream bytes refused by the congestion window stay queued until a later poll.
        StageReady();

        // An acknowledgement or a window update that a data packet did not carry goes out on its own, so a poll always sees every
        // frame that is due. Both queues are empty on the steady path and this is a no-op.
        FlushPending();

        if (!PreviewTransmit(destination.Length, out _, out _))
        {
            return 0;
        }

        return EmitPrepared(destination.Length, destination, allowAlias: false, out path, out _, out _);
    }

    /// <summary>True when a drain would have a datagram to send. Called before any buffer is rented.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool HasPendingTransmit()
    {
        return _stagedHead < _staged.Count || _flow.HasReady() || _controlLength > 0 || _applicationAckQueued;
    }

    /// <summary>One clock reading and one pass over ready stream bytes for a whole drain.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void PrepareTransmit(DateTimeOffset now)
    {
        _now = now;
        if (ClosedByStatelessReset || IdleTimedOut)
        {
            return;
        }

        StageReady();

        // An acknowledgement, a window update or a stream-count update that nothing else carried goes out here, as one packet each.
        // The queues are empty and this is a no-op on the steady path, where the update rode the data packet StageReady filled.
        FlushPending();
    }

    /// <summary>Selects the packet the drain will emit. False when this drain should stop.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool PreviewTransmit(int budget, out bool shared, out int length)
    {
        shared = false;
        length = 0;
        _prepared = -1;
        if (ClosedByStatelessReset || IdleTimedOut)
        {
            return false;
        }

        int chosen = SelectStaged(budget, data: true);
        if (chosen < 0)
        {
            chosen = SelectStaged(budget, data: false);
        }

        if (chosen < 0)
        {
            return false;
        }

        Staged staged = _staged[chosen];
        if (!Fits(staged.Path, staged.Length, out _))
        {
            return false;
        }

        _prepared = chosen;
        shared = staged.Shared;
        length = staged.Length;
        return true;
    }

    /// <summary>Emits the packet <see cref="PreviewTransmit"/> selected. A shared packet is returned as a slice of the flight buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int DrainOne(int budget, Span<byte> copyDest, out PathInfo path, out ReadOnlyMemory<byte> slice, out bool aliased)
    {
        return EmitPrepared(budget, copyDest, allowAlias: true, out path, out slice, out aliased);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int EmitPrepared(int budget, Span<byte> copyDest, bool allowAlias, out PathInfo path, out ReadOnlyMemory<byte> slice, out bool aliased)
    {
        path = default;
        slice = default;
        aliased = false;
        int chosen = _prepared;
        _prepared = -1;
        if (chosen < _stagedHead || chosen >= _staged.Count)
        {
            return 0;
        }

        Staged staged = _staged[chosen];
        if (staged.Length > budget || !Fits(staged.Path, staged.Length, out int pathIndex))
        {
            return 0;
        }

        if (!WriteStaged(staged, allowAlias, copyDest, ref slice, ref aliased))
        {
            return 0;
        }

        RetireStaged(chosen);
        NoteSent(staged, pathIndex, out path);
        return staged.Length;
    }

    private static bool WriteStaged(Staged staged, bool allowAlias, Span<byte> copyDest, ref ReadOnlyMemory<byte> slice, ref bool aliased)
    {
        if (allowAlias && staged.Shared)
        {
            slice = staged.Buffer.AsMemory(staged.Offset, staged.Length);
            aliased = true;
            return true;
        }

        if (copyDest.Length < staged.Length)
        {
            return false;
        }

        staged.Buffer.AsSpan(staged.Offset, staged.Length).CopyTo(copyDest);
        if (!staged.Shared)
        {
            ArrayPool<byte>.Shared.Return(staged.Buffer);
        }

        return true;
    }

    private void NoteSent(Staged staged, int pathIndex, out PathInfo path)
    {
        PathState state = _paths[pathIndex];
        state.Sent += staged.Length;
        _paths[pathIndex] = state;
        path = staged.Path;
        if (staged.Exempt && !staged.Pmtu && !staged.Probe && QuicPathCounters.Enabled)
        {
            QuicPathCounters.AckOnly();
        }

        _ids.MarkUsed(DestinationId());
        if (staged.Track && staged.Payload is not null)
        {
            int accounted = staged.Exempt ? 0 : staged.Length;
            _loss.OnPacketSent(staged.Kind, staged.Number, accounted, _now, staged.Payload, new QuicLossRecovery.SentTail(staged.Pmtu, staged.PayloadLength, staged.PayloadPooled, staged.Unreliable));
            if (staged.Kind == QuicPacketKind.OneRtt)
            {
                LastSentApplication = staged.Number;
            }

            if (!staged.Pmtu && !staged.Exempt)
            {
                NoteAckElicitingSend();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void HoldFlight() => _flightHolds++;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void EndFlightSend()
    {
        if (_flightHolds > 0)
        {
            _flightHolds--;
        }

        if (_flightHolds == 0 && !FlightInStaged())
        {
            _flightUsed = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool FlightInStaged() => _stagedSharedCount > 0;

    /// <summary>True when this 1-RTT payload can be sealed into the flight buffer. Small packets stay on the per-packet buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanSealDirect(QuicPacketKind kind, int payloadLength, int minimumDatagram, bool probe, PathInfo? path, bool pmtu, bool countCongestion)
    {
        return kind == QuicPacketKind.OneRtt
            && payloadLength >= DirectPayloadMinimum
            && minimumDatagram == 0
            && !probe
            && !pmtu
            && countCongestion
            && path is null
            && _flightHolds == 0;
    }

    /// <summary>Reserves the tail of the flight buffer. The used cursor moves only after the seal succeeds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryReserveFlight(int payloadLength, out byte[] buffer, out int offset)
    {
        buffer = _flight!;
        offset = 0;
        int maxWritten = 1 + DestinationId().Length + 2 + payloadLength + 16;
        if (maxWritten > FlightCapacity)
        {
            return false;
        }

        _flight ??= ArrayPool<byte>.Shared.Rent(FlightCapacity);
        buffer = _flight;
        if (_flightUsed > buffer.Length - maxWritten)
        {
            return false;
        }

        offset = _flightUsed;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CommitFlight(int offset, int written) => _flightUsed = offset + written;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RewindFlight(int offset) => _flightUsed = offset;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SelectStaged(int destinationLength, bool data)
    {
        if (!data && _stagedExemptCount == 0)
        {
            return -1;
        }

        for (int i = _stagedHead; i < _staged.Count; i++)
        {
            int decision = InspectStaged(_staged[i], destinationLength, data);
            if (decision != 0)
            {
                return decision < 0 ? -1 : i;
            }
        }

        return -1;
    }

    private int InspectStaged(Staged staged, int destinationLength, bool data)
    {
        bool counts = staged.Track && !staged.Probe && !staged.Exempt;
        if (data != counts)
        {
            return 0;
        }

        if (destinationLength < staged.Length || !Fits(staged.Path, staged.Length, out _))
        {
            return 0;
        }

        // DATAGRAM packets may exceed the unprobed 1200-byte ceiling. The sender already checked the datagram budget.
        if (!staged.Pmtu && !staged.Unreliable && IsPathValidated(staged.Path) && staged.Length > _mtu.Ceiling)
        {
            return 0;
        }

        if (!data)
        {
            // An ACK-only or probe packet never waits for the congestion window. Two peers
            // that both hold data behind a closed window open each other's window only
            // through ACKs, so an ACK queued behind that data would stall both directions.
            // The packet number was assigned when the packet was sealed, which can be ahead
            // of older staged data. Sending it is safe only while those older numbers stay
            // inside the peer's replay window. A wider gap is left queued until the data moves.
            if (ExemptOutrunsStagedData(staged.Number))
            {
                return 0;
            }

            return 1;
        }

        if (!_loss.Allows(staged.Length, staged.Kind))
        {
            // Data packets are emitted in FIFO order: once the head eligible data packet is blocked by
            // congestion control, no later data packet may overtake it.
            return -1;
        }

        return 1;
    }

    /// <summary>
    /// True when sending <paramref name="number"/> now would place it at least
    /// <see cref="QuicPacketReplayWindow.Span"/> ahead of an older staged data packet.
    /// The peer would then drop that data as too old.
    /// </summary>
    private bool ExemptOutrunsStagedData(ulong number)
    {
        for (int i = _stagedHead; i < _staged.Count; i++)
        {
            Staged staged = _staged[i];
            if (staged.Buffer is null || !staged.Track || staged.Probe || staged.Exempt)
            {
                continue;
            }

            if (number < staged.Number)
            {
                return false;
            }

            return number - staged.Number >= (ulong)QuicPacketReplayWindow.Span;
        }

        return false;
    }

    /// <summary>Bytes of staged, unsent packets that count against the congestion window.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long StagedCountedBytes() => _stagedCountedBytes;

    internal long BytesReceived(in PathInfo path)
    {
        int index = IndexOf(path);
        return index < 0 ? 0 : _paths[index].Received;
    }

    internal long BytesSent(in PathInfo path)
    {
        int index = IndexOf(path);
        return index < 0 ? 0 : _paths[index].Sent;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AddReceived(in PathInfo path, int length)
    {
        int index = IndexOf(path);
        if (index < 0)
        {
            _paths.Add(new PathState { Path = path, Received = length });
            return;
        }

        PathState state = _paths[index];
        state.Received += length;
        _paths[index] = state;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Fits(in PathInfo path, int length, out int pathIndex)
    {
        pathIndex = IndexOf(path);
        if (pathIndex < 0)
        {
            return false;
        }

        PathState state = _paths[pathIndex];
        if (!_limitAmplification || state.Validated)
        {
            return true;
        }

        long budget = state.Received > long.MaxValue / 3 ? long.MaxValue : state.Received * 3;
        return state.Sent <= budget - length;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int IndexOf(in PathInfo path)
    {
        // Steady state is one validated path. The search is that one comparison.
        int count = _paths.Count;
        if (count == 1)
        {
            return _paths[0].Path.Equals(path) ? 0 : -1;
        }

        for (int i = 0; i < count; i++)
        {
            if (_paths[i].Path.Equals(path))
            {
                return i;
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AddStaged(Staged staged)
    {
        if (_stagedHead > 0 && _stagedHead == _staged.Count)
        {
            _staged.Clear();
            _stagedHead = 0;
        }

        _staged.Add(staged);
        bool counts = staged.Track && !staged.Probe && !staged.Exempt;
        if (!counts)
        {
            _stagedExemptCount++;
        }
        else if (!staged.Pmtu)
        {
            _stagedCountedBytes += staged.Length;
        }

        if (staged.Shared)
        {
            _stagedSharedCount++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RetireStaged(int chosen)
    {
        Staged staged = _staged[chosen];
        bool counts = staged.Track && !staged.Probe && !staged.Exempt;
        if (!counts)
        {
            _stagedExemptCount--;
        }
        else if (!staged.Pmtu)
        {
            _stagedCountedBytes -= staged.Length;
        }

        if (staged.Shared)
        {
            _stagedSharedCount--;
        }

        if (chosen == _stagedHead)
        {
            _staged[chosen] = default;
            _stagedHead++;
            if (_stagedHead == _staged.Count)
            {
                _staged.Clear();
                _stagedHead = 0;
                TrimStagedCapacity();
                return;
            }

            if (_stagedHead >= StagedCompactHead)
            {
                CompactStagedPrefix();
            }

            return;
        }

        _staged.RemoveAt(chosen);
    }

    /// <summary>
    /// Drops the retired prefix so <see cref="List{T}.Count"/> tracks packets still waiting to leave.
    /// Shifting only the live tail, and only every <see cref="StagedCompactHead"/> retires, stays off the per-packet path.
    /// </summary>
    private void CompactStagedPrefix()
    {
        // Called only while a live tail remains. An empty queue is cleared by the caller.
        _staged.RemoveRange(0, _stagedHead);
        _stagedHead = 0;
        TrimStagedCapacity();
    }

    private void TrimStagedCapacity()
    {
        if (_staged.Capacity > StagedCapacityCeiling && _staged.Count * 2 <= _staged.Capacity)
        {
            _staged.TrimExcess();
        }
    }

    private static readonly byte[] StagedMarkerForTest = new byte[1];

    internal int StagedSlotCapacityForTest => _staged.Capacity;

    internal int StagedLiveForTest => _staged.Count - _stagedHead;

    internal ulong StagedFrontNumberForTest => _staged[_stagedHead].Number;

    internal void EnqueueStagedMarkerForTest(ulong number)
    {
        AddStaged(new Staged
        {
            Buffer = StagedMarkerForTest,
            Length = 1,
            Track = true,
            Shared = true,
            Kind = QuicPacketKind.OneRtt,
            Number = number,
        });
    }

    internal void RetireStagedFrontForTest()
    {
        if (_stagedHead < _staged.Count)
        {
            RetireStaged(_stagedHead);
        }
    }

    private struct PathState
    {
        internal PathInfo Path;

        internal long Received;

        internal long Sent;

        internal bool Validated;
    }

    private struct Staged
    {
        internal byte[] Buffer;

        internal int Offset;

        internal int Length;

        internal PathInfo Path;

        internal bool Track;

        internal bool Probe;

        internal QuicPacketKind Kind;

        internal ulong Number;

        internal byte[]? Payload;

        internal int PayloadLength;

        internal bool PayloadPooled;

        internal bool Pmtu;

        internal bool Exempt;

        internal bool Unreliable;

        internal bool Shared;
    }
}
