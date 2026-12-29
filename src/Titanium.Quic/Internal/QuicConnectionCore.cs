using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    // Every buffer the send path holds: the sealed datagram of each staged packet, the retransmission copy of each 1-RTT
    // payload, and the joined acknowledgement-plus-payload buffer. One slab per connection, touched only under the connection
    // gate, so the send path never rents from the shared array pool and never allocates once a slot exists.
    private readonly QuicBufferCache _buffers = new();

    internal QuicBufferCache Buffers => _buffers;

    // Power-of-two ring. Steady state (one packet queued, or any depth up to the buffer length) only
    // advances the head. The buffer grows when it is full and returns to the initial size only after
    // the queue drains from a burst larger than StagedRingShrinkAbove, so a busy connection does not
    // reallocate or copy on the send path and does not keep a large-object array.
    private Staged[] _staged = new Staged[StagedRingInitial];

    private int _stagedHead;

    private int _stagedCount;

    /// <summary>Test hook. How many packets are staged and not yet emitted.</summary>
    internal int StagedCountForTest => _stagedCount;

    private const int StagedRingInitial = 128;

    private const int StagedRingShrinkAbove = 256;

    // Running O(1) summaries over the live ring so SelectStaged, StagedCountedBytes, and FlightInStaged
    // never degrade to O(N^2) scans when a large burst sits behind a closed congestion window.
    private int _stagedExemptCount;

    private int _stagedSharedCount;

    private long _stagedCountedBytes;

    // Ciphertext of steady-state 1-RTT STREAM packets, sealed once and handed to the socket by slice. Null until the first packet that is worth it.
    private byte[]? _flight;

    private int _flightUsed;

    // Flushes that still have slices of _flight in a send. New seals fall back to their own buffers until the count returns to zero.
    private int _flightHolds;

    // Staged packet buffers handed out as send slices by DrainOne. The caller returns them here once the socket send
    // that named them finishes, so a non-shared packet does not need a second copy into a drain buffer.
    private readonly List<byte[]> _drainedOwned = [];

    // Index PreviewTransmit selected. DrainOne consumes it so the packet is not chosen twice.
    private int _prepared = -1;

    // RFC 9002 section 7.7 send pacing. It refuses a data packet whose tokens are not there yet and publishes the
    // time they will be; the connection loop wakes on that deadline and drains again.
    private readonly QuicPacer _pacer = new();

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
        // Idle discard waits until the handshake completes. A short advertised timeout, raised only to three
        // probe timeouts, can otherwise expire while the peer's Finished is still in flight; the handshake
        // timeout is what ends a handshake that never finishes.
        if (HandshakeComplete)
        {
            Consider(_idleDeadline, ref soonest);
        }

        Consider(_keepAliveDeadline, ref soonest);
        Consider(AckDeadline, ref soonest);
        // A packet the pacer withheld becomes sendable when its tokens are back, and the loop must wake for it.
        Consider(_pacer.NextSend, ref soonest);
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
    internal void HandleDatagram(DateTimeOffset now, ReadOnlySpan<byte> datagram, in PathInfo path, int knownCidLength = 0)
    {
        _now = now;
        ConfirmServerHandshake();

        AddReceived(path, datagram.Length);
        _path = path;
        _hasPath = true;
        bool handshakeCompleteBefore = HandshakeComplete;
        _locateCidLength = knownCidLength;
        try
        {
            if (_engine is not null && !IsClosed)
            {
                AcceptDatagram(datagram);
            }
        }
        finally
        {
            _locateCidLength = 0;
        }

        // The packet that completes the handshake restarts the idle clock from this moment, so a deadline armed
        // while the handshake was still open cannot fire on the first tick after completion. Other datagrams
        // already re-arm it per processed packet.
        if (!handshakeCompleteBefore && HandshakeComplete)
        {
            ArmIdle(_now);
        }

        if (!_deferIdleArm)
        {
            ArmKeepAlive();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool HandleTimeout(DateTimeOffset now)
    {
        _now = now;
        ConfirmServerHandshake();
        if (TryIdleTimeout(now))
        {
            return true;
        }

        SendDueAcknowledgement(now);
        bool sentKeepAlive = SendKeepAliveIfDue(now);
        if (_loss.Timeout is DateTimeOffset due && now >= due)
        {
            HandleLossTimeout(now);
            return true;
        }

        return sentKeepAlive || NextTimeout() is DateTimeOffset pace && now >= pace;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryIdleTimeout(DateTimeOffset now)
    {
        if (!HandshakeComplete || _idleDeadline is not DateTimeOffset idle || now < idle)
        {
            return false;
        }

        IdleTimedOut = true;
        IsClosed = true;
        _idleDeadline = null;
        _keepAliveDeadline = null;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SendKeepAliveIfDue(DateTimeOffset now)
    {
        if (!KeepAliveDue(now))
        {
            ArmKeepAlive();
            return false;
        }

        SendKeepAlive();
        KeepAlivesSent++;
        _keepAliveDeadline = now + _keepAliveInterval;
        return true;
    }

    private void HandleLossTimeout(DateTimeOffset now)
    {
        int probes = _loss.PtoCount;
        _loss.OnTimeout(now);
        // RFC 9002 section 6.2.4: a probe should carry new data when any is available, even
        // though that packet exceeds the congestion window. Retransmitting the oldest payload
        // instead leaves bytes that already have stream credit unsent, so the peer never reads
        // them and never extends the window.
        if (_loss.PtoCount == probes || !StageCongestionProbe())
        {
            if (_loss.Pending.Count == 0 && (_loss.DatagramProbePending || PathMtuProbeInFlight))
            {
                // RFC 9221 section 5: a lost DATAGRAM is not retransmitted. The probe is a new PING.
                // A path-MTU probe is likewise left in flight and skipped by loss recovery's oldest-packet
                // scan, so a timeout with only that probe outstanding must still send an ack-eliciting PING.
                SendKeepAlive();
            }
            else
            {
                RetransmitPendingProbes();
            }
        }

        _loss.DatagramProbePending = false;
        _loss.Pending.Clear();
        ObservePathMtu();
    }

    private void RetransmitPendingProbes()
    {
        foreach (QuicRetransmit probe in _loss.Pending)
        {
            if (probe.Compact)
            {
                QuicCompactSentRecord probeRecord = probe.Record;
                RetransmitCompact(in probeRecord);
                if (probe.ReleaseAfterSeal)
                {
                    probe.Record.Buffer?.ReleaseRange(probe.Record.Offset, probe.Record.Length);
                }
            }
            else
            {
                Retransmit(probe.Kind, probe.Payload!);
                if (probe.ReleaseAfterSeal)
                {
                    probe.Payload!.Release(_buffers);
                }
            }
        }
    }

    internal void MarkAddressValidated(in PathInfo path)
    {
        int index = IndexOf(path);
        if (index < 0)
        {
            _paths.Add(new PathState { Path = path, Validated = true });
            return;
        }

        CollectionsMarshal.AsSpan(_paths)[index].Validated = true;
    }

    internal readonly struct TransmitTail
    {
        internal readonly bool Track;
        internal readonly QuicPacketKind Kind;
        internal readonly ulong Number;
        internal readonly QuicPlaintextSpans? Payload;
        internal readonly bool Probe;
        internal readonly bool Pmtu;
        internal readonly bool Exempt;

        internal TransmitTail(bool track, QuicPacketKind kind, ulong number, QuicPlaintextSpans? payload, bool probe, bool pmtu, bool exempt)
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
        QuicPlaintextSpans? payload = tail.Payload;
        bool probe = tail.Probe;
        bool pmtu = tail.Pmtu;
        bool exempt = tail.Exempt;
        if (datagram.IsEmpty || datagram.Length > 65535)
        {
            return false;
        }

        byte[] rented = _buffers.Rent(datagram.Length);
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

        internal QuicPlaintextSpans? Payload { get; init; }

        internal bool Compact { get; init; }

        internal QuicCompactSentRecord Record { get; init; }

        internal bool Probe { get; init; }

        internal bool Pmtu { get; init; }

        internal bool Exempt { get; init; }

        internal bool Unreliable { get; init; }

        internal int Offset { get; init; }

        internal bool Shared { get; init; }

        internal byte[]? DestinationId { get; init; }

        internal bool KeyPhase { get; init; }
    }

    /// <summary>Fields for one compact 1-RTT STREAM send whose sealed buffer is already staged.</summary>
    internal readonly struct CompactSealedInfo
    {
        internal readonly ulong Number;
        internal readonly bool Pmtu;
        internal readonly bool Shared;
        internal readonly byte[] DestinationId;
        internal readonly bool KeyPhase;

        internal CompactSealedInfo(ulong number, bool pmtu, bool shared, byte[] destinationId, bool keyPhase)
        {
            Number = number;
            Pmtu = pmtu;
            Shared = shared;
            DestinationId = destinationId;
            KeyPhase = keyPhase;
        }
    }

    /// <summary>
    /// Stages a sealed packet without copying it: the rented buffer that the packet was sealed into becomes the staged buffer.
    /// On true the core owns the buffer (and the payload copy when it is pooled) and returns them after the send or when the connection closes.
    /// On false the caller still owns both.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool TryStageSealed(in PathInfo path, byte[] sealedBuffer, int length, in SealedPacket sealedPacket)
    {
        int offset = sealedPacket.Offset;
        if (length <= 0 || length > 65535 || (uint)offset > (uint)sealedBuffer.Length || length > sealedBuffer.Length - offset)
        {
            return false;
        }

        StageSealedSlot(in path, sealedBuffer, length, in sealedPacket);
        return true;
    }

    /// <summary>Stages one compact 1-RTT STREAM packet from the compact send path's record.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool TryStageCompactSealed(
        in PathInfo path,
        byte[] sealedBuffer,
        int offset,
        int length,
        in QuicCompactSentRecord record,
        in CompactSealedInfo info)
    {
        if (length <= 0 || length > 65535 || (uint)offset > (uint)sealedBuffer.Length || length > sealedBuffer.Length - offset)
        {
            return false;
        }

        StageSealedSlot(
            in path,
            sealedBuffer,
            length,
            new SealedPacket
            {
                Kind = QuicPacketKind.OneRtt,
                Number = info.Number,
                Payload = null,
                Compact = true,
                Record = record,
                Probe = false,
                Pmtu = info.Pmtu,
                Exempt = false,
                Unreliable = false,
                Offset = offset,
                Shared = info.Shared,
                DestinationId = info.DestinationId,
                KeyPhase = info.KeyPhase,
            });
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private void StageSealedSlot(
        in PathInfo path,
        byte[] sealedBuffer,
        int length,
        in SealedPacket packet)
    {
        if (_stagedCount == _staged.Length)
        {
            GrowStaged();
        }

        ref Staged slot = ref _staged[StagedSlot(_stagedCount)];
        if (!ReferenceEquals(slot.Buffer, sealedBuffer))
        {
            slot.Buffer = sealedBuffer;
        }

        slot.Offset = packet.Offset;
        slot.Length = length;
        int pathIndex = IndexOf(in path);
        if (slot.PathIndex != pathIndex || !slot.Path.Equals(path))
        {
            slot.Path = path;
            slot.PathIndex = pathIndex;
        }

        slot.Track = true;
        slot.Probe = packet.Probe;
        slot.Kind = packet.Kind;
        slot.Number = packet.Number;
        if (!ReferenceEquals(slot.Payload, packet.Payload))
        {
            slot.Payload = packet.Payload;
        }

        slot.Compact = packet.Compact;
        QuicCompactSentRecord record = packet.Record;
        slot.Record.Number = record.Number;
        slot.Record.StreamId = record.StreamId;
        if (!ReferenceEquals(slot.Record.Buffer, record.Buffer))
        {
            slot.Record.Buffer = record.Buffer;
        }

        slot.Record.Offset = record.Offset;
        slot.Record.Length = record.Length;
        slot.Record.Flags = record.Flags;
        slot.Pmtu = packet.Pmtu;
        slot.Exempt = packet.Exempt;
        slot.Unreliable = packet.Unreliable;
        slot.Shared = packet.Shared;
        if (!ReferenceEquals(slot.DestinationId, packet.DestinationId))
        {
            slot.DestinationId = packet.DestinationId;
        }

        slot.KeyPhase = packet.KeyPhase;
        _stagedCount++;
        bool counts = !packet.Probe && !packet.Exempt;
        if (!counts)
        {
            _stagedExemptCount++;
        }
        else if (!packet.Pmtu)
        {
            _stagedCountedBytes += length;
        }

        if (packet.Shared)
        {
            _stagedSharedCount++;
        }
    }

    /// <summary>Returns every staged, unsent packet's buffers to the pool.</summary>
    private void ReleaseStaged()
    {
        for (int i = 0; i < _stagedCount; i++)
        {
            ref readonly Staged staged = ref _staged[StagedSlot(i)];
            if (!staged.Shared && staged.Buffer is not null)
            {
                _buffers.Return(staged.Buffer);
            }

            staged.Payload?.Release(_buffers);
            if (staged.Compact)
            {
                staged.Record.Buffer?.ReleaseRange(staged.Record.Offset, staged.Record.Length);
            }
        }

        _staged = new Staged[StagedRingInitial];
        _stagedHead = 0;
        _stagedCount = 0;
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

    /// <summary>The peer's advertised <c>max_ack_delay</c> as recovery consumes it, clamped, for a test that asserts the bound.</summary>
    internal TimeSpan PeerMaxAckDelay => _loss.PeerMaxAckDelay;

    /// <summary>The probe timeout recovery would arm now, for a test that asserts the peer's delay cannot stretch it.</summary>
    internal TimeSpan CurrentProbeTimeout => _loss.CurrentProbeTimeout();

    internal TimeSpan MinRtt => _loss.MinRtt;

    /// <summary>True once an acknowledgement has given a round-trip sample. Send pacing has no rate before that.</summary>
    internal bool HasRoundTripSample => _loss.HasRoundTripSample;

    /// <summary>Test hook. When the pacing bucket will admit the next withheld packet, or null when nothing is held back.</summary>
    internal DateTimeOffset? PacerNextSendForTest => _pacer.NextSend;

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

    /// <summary>The controller's floor, so a test can judge the pacing guard without reaching through loss recovery.</summary>
    internal long MinimumWindow => _loss.Controller.MinimumWindow;

    internal long BytesInFlight => _loss.BytesInFlight;

    /// <summary>Packets loss recovery has declared lost on this connection. Zero means the path has never shown loss.</summary>
    internal int DeclaredLost => _loss.DeclaredLost;

    /// <summary>The congestion controller this connection chose, named for a test that asserts the default.</summary>
    internal string CongestionControllerName => _loss.ControllerName;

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
        if (_flow.HasReady() || _controlLength > 0 || _applicationAckQueued)
        {
            return true;
        }

        if (_stagedCount == 0)
        {
            return false;
        }

        // A staged ACK-only or probe packet is never paced, so it can still leave. Data the bucket is holding cannot go
        // before its deadline, and reporting it as pending would buy a pool turn per packet for a delay the loop must
        // instead spend waiting.
        return _stagedExemptCount > 0 || !PacerHolds;
    }

    /// <summary>True while the pacing bucket is holding the staged data until its deadline.</summary>
    private bool PacerHolds => _pacer.NextSend is DateTimeOffset due && due > _now;

    /// <summary>Starts deferring per-packet loss timer re-arming for one drain batch.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BeginSendBatch() => _loss.BeginSendBatch();

    /// <summary>Arms the loss timer once for the packets drained since <see cref="BeginSendBatch"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EndSendBatch() => _loss.EndSendBatch();

    /// <summary>One clock reading and one pass over ready stream bytes for a whole drain.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void PrepareTransmit(DateTimeOffset now)
    {
        _now = now;
        // Each drain states its own pacing verdict. A deadline left from a previous drain would keep the loop waking on a
        // packet that this drain already sent or that nothing staged.
        _pacer.ClearPending();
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

        ref readonly Staged staged = ref _staged[chosen];
        if (!FitsAt(ResolvePathIndex(in staged), staged.Length))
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
        if (!StagedContains(chosen))
        {
            return 0;
        }

        ref readonly Staged staged = ref _staged[chosen];
        int pathIndex = ResolvePathIndex(in staged);
        if (staged.Length > budget || !FitsAt(pathIndex, staged.Length))
        {
            return 0;
        }

        if (!WriteStaged(in staged, allowAlias, copyDest, ref slice, ref aliased))
        {
            return 0;
        }

        int length = staged.Length;
        NoteSent(in staged, pathIndex, out path);
        RetireStaged(chosen);
        return length;
    }

    private bool WriteStaged(in Staged staged, bool allowAlias, Span<byte> copyDest, ref ReadOnlyMemory<byte> slice, ref bool aliased)
    {
        if (allowAlias)
        {
            slice = staged.Buffer.AsMemory(staged.Offset, staged.Length);
            aliased = true;
            if (!staged.Shared)
            {
                _drainedOwned.Add(staged.Buffer);
            }

            return true;
        }

        if (copyDest.Length < staged.Length)
        {
            return false;
        }

        staged.Buffer.AsSpan(staged.Offset, staged.Length).CopyTo(copyDest);
        if (!staged.Shared)
        {
            _buffers.Return(staged.Buffer);
        }

        return true;
    }

    /// <summary>Returns every staged packet buffer aliased by DrainOne since the previous call.</summary>
    internal void ReleaseDrainedOwned()
    {
        for (int i = 0; i < _drainedOwned.Count; i++)
        {
            _buffers.Return(_drainedOwned[i]);
        }

        _drainedOwned.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private void NoteSent(in Staged staged, int pathIndex, out PathInfo path)
    {
        CollectionsMarshal.AsSpan(_paths)[pathIndex].Sent += staged.Length;
        path = staged.Path;
        if (staged.Exempt && !staged.Pmtu && !staged.Probe && QuicPathCounters.Enabled)
        {
            QuicPathCounters.AckOnly();
        }

        byte[]? destinationId = staged.DestinationId;
        _ids.MarkUsed(destinationId ?? DestinationId());
        if (staged.Track && staged.Compact)
        {
            NoteCompactSent(in staged);
            return;
        }

        if (staged.Track && staged.Payload is not null)
        {
            NotePayloadSent(in staged);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NoteCompactSent(in Staged staged)
    {
        int accounted = staged.Exempt ? 0 : staged.Length;
        _loss.OnCompactPacketSent(staged.Number, accounted, _now, staged.Record, staged.Pmtu, staged.Unreliable);
        if (staged.Kind == QuicPacketKind.OneRtt)
        {
            LastSentApplication = staged.Number;
        }

        if (!staged.Pmtu && !staged.Exempt)
        {
            NoteAckElicitingSend();
            _pacer.OnSent(staged.Length, _now);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NotePayloadSent(in Staged staged)
    {
        int accounted = staged.Exempt ? 0 : staged.Length;
        _loss.OnPacketSent(staged.Kind, staged.Number, accounted, _now, staged.Payload, new QuicLossRecovery.SentTail(staged.Pmtu, staged.Unreliable));
        if (staged.Kind == QuicPacketKind.OneRtt)
        {
            LastSentApplication = staged.Number;
        }

        if (!staged.Pmtu && !staged.Exempt)
        {
            NoteAckElicitingSend();
            // The bucket pays for every packet that counts against the window, so the next one waits its turn.
            _pacer.OnSent(staged.Length, _now);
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

        // Steady 1-RTT STREAM drains have no ACK-only packets in the ring, so the head is the next data packet.
        // A head that does not fit the remaining drain budget still falls through: a later, smaller packet may fit.
        if (data && _stagedExemptCount == 0 && _stagedCount > 0)
        {
            int head = _stagedHead;
            int decision = InspectStaged(in _staged[head], destinationLength, data: true);
            if (decision != 0)
            {
                return decision < 0 ? -1 : head;
            }
        }

        for (int i = 0; i < _stagedCount; i++)
        {
            int physical = StagedSlot(i);
            int decision = InspectStaged(in _staged[physical], destinationLength, data);
            if (decision != 0)
            {
                return decision < 0 ? -1 : physical;
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int InspectStaged(in Staged staged, int destinationLength, bool data)
    {
        bool counts = staged.Track && !staged.Probe && !staged.Exempt;
        if (data != counts)
        {
            return 0;
        }

        int pathIndex = ResolvePathIndex(in staged);
        if (destinationLength < staged.Length || !FitsAt(pathIndex, staged.Length))
        {
            return 0;
        }

        // DATAGRAM packets may exceed the unprobed 1200-byte ceiling. The sender already checked the datagram budget.
        if (!staged.Pmtu && !staged.Unreliable && pathIndex >= 0 && _paths[pathIndex].Validated && staged.Length > _mtu.Ceiling)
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

        // RFC 9002 section 7.7: a window's worth of packets leaves spread over one round trip, not as one
        // queue-building burst, so a lossy path does not see a whole window dropped at once. The pacer
        // bypasses itself on a local path, before the first round-trip sample, and at a handshake-sized window.
        var window = new QuicPacer.Window(_loss.CongestionWindow, _loss.Controller.MinimumWindow, _loss.Controller.InSlowStart);
        if (!_pacer.Allows(_now, staged.Length, _loss.SmoothedRtt, _loss.MinRtt, _loss.HasRoundTripSample, in window))
        {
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
        for (int i = 0; i < _stagedCount; i++)
        {
            ref readonly Staged staged = ref _staged[StagedSlot(i)];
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
        // Steady-state 1-RTT datagrams stay on the one path already stored at index 0.
        if (_paths.Count == 1 && _paths[0].Path.Equals(path))
        {
            CollectionsMarshal.AsSpan(_paths)[0].Received += length;
            return;
        }

        int index = IndexOf(path);
        if (index < 0)
        {
            _paths.Add(new PathState { Path = path, Received = length });
            return;
        }

        CollectionsMarshal.AsSpan(_paths)[index].Received += length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ResolvePathIndex(in Staged staged)
    {
        int index = staged.PathIndex;
        if ((uint)index < (uint)_paths.Count)
        {
            return index;
        }

        return IndexOf(staged.Path);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool FitsAt(int pathIndex, int length)
    {
        if ((uint)pathIndex >= (uint)_paths.Count)
        {
            return false;
        }

        ref readonly PathState state = ref CollectionsMarshal.AsSpan(_paths)[pathIndex];
        if (!_limitAmplification || state.Validated)
        {
            return true;
        }

        long budget = state.Received > long.MaxValue / 3 ? long.MaxValue : state.Received * 3;
        return state.Sent <= budget - length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int IndexOf(in PathInfo path)
    {
        // Steady state is one validated path. The search is that one comparison.
        int count = _paths.Count;
        if (count == 1)
        {
            return _paths[0].Path.Equals(path) ? 0 : -1;
        }

        if (_hasPath && count > 0 && _paths[0].Path.Equals(path))
        {
            return 0;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int StagedSlot(int logical) => (_stagedHead + logical) & (_staged.Length - 1);

    private bool StagedContains(int physical)
    {
        if ((uint)physical >= (uint)_staged.Length || _stagedCount == 0)
        {
            return false;
        }

        int logical = (physical - _stagedHead) & (_staged.Length - 1);
        return logical < _stagedCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private void AddStaged(in Staged staged)
    {
        if (_stagedCount == _staged.Length)
        {
            GrowStaged();
        }

        ref Staged slot = ref _staged[StagedSlot(_stagedCount)];
        if (!ReferenceEquals(slot.Buffer, staged.Buffer))
        {
            slot.Buffer = staged.Buffer;
        }

        slot.Offset = staged.Offset;
        slot.Length = staged.Length;
        slot.Path = staged.Path;
        slot.PathIndex = IndexOf(staged.Path);
        slot.Track = staged.Track;
        slot.Probe = staged.Probe;
        slot.Kind = staged.Kind;
        slot.Number = staged.Number;
        if (!ReferenceEquals(slot.Payload, staged.Payload))
        {
            slot.Payload = staged.Payload;
        }

        slot.Compact = staged.Compact;
        slot.Record.Number = staged.Record.Number;
        slot.Record.StreamId = staged.Record.StreamId;
        if (!ReferenceEquals(slot.Record.Buffer, staged.Record.Buffer))
        {
            slot.Record.Buffer = staged.Record.Buffer;
        }

        slot.Record.Offset = staged.Record.Offset;
        slot.Record.Length = staged.Record.Length;
        slot.Record.Flags = staged.Record.Flags;
        slot.Pmtu = staged.Pmtu;
        slot.Exempt = staged.Exempt;
        slot.Unreliable = staged.Unreliable;
        slot.Shared = staged.Shared;
        if (!ReferenceEquals(slot.DestinationId, staged.DestinationId))
        {
            slot.DestinationId = staged.DestinationId;
        }

        slot.KeyPhase = staged.KeyPhase;
        _stagedCount++;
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

    private void GrowStaged()
    {
        var grown = new Staged[_staged.Length << 1];
        for (int i = 0; i < _stagedCount; i++)
        {
            grown[i] = _staged[StagedSlot(i)];
        }

        _staged = grown;
        _stagedHead = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RetireStaged(int chosen)
    {
        ref readonly Staged staged = ref _staged[chosen];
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

        int logical = (chosen - _stagedHead) & (_staged.Length - 1);
        if (logical == 0)
        {
            ClearStagedSlot(_stagedHead);
            _stagedHead = (_stagedHead + 1) & (_staged.Length - 1);
        }
        else
        {
            for (int i = logical; i < _stagedCount - 1; i++)
            {
                _staged[StagedSlot(i)] = _staged[StagedSlot(i + 1)];
            }

            ClearStagedSlot(StagedSlot(_stagedCount - 1));
        }

        _stagedCount--;
        if (_stagedCount == 0)
        {
            _stagedHead = 0;
            if (_staged.Length > StagedRingShrinkAbove)
            {
                _staged = new Staged[StagedRingInitial];
            }
        }
    }

    // Drop only the references a later occupant must not inherit. Shared flight buffers and the
    // connection destination id stay put so the next compact packet can skip those write barriers.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearStagedSlot(int physical)
    {
        ref Staged slot = ref _staged[physical];
        if (!slot.Shared && slot.Buffer is not null)
        {
            slot.Buffer = null!;
        }

        if (slot.Payload is not null)
        {
            slot.Payload = null;
        }

        if (slot.Record.Buffer is not null)
        {
            slot.Record.Buffer = null;
        }

        slot.Length = 0;
        slot.Number = 0;
        slot.Track = false;
        slot.Compact = false;
    }

    private static readonly byte[] StagedMarkerForTest = new byte[1];

    internal int StagedSlotCapacityForTest => _staged.Length;

    internal int StagedLiveForTest => _stagedCount;

    internal ulong StagedFrontNumberForTest => _staged[_stagedHead].Number;

    internal ulong StagedLogicalNumberForTest(int logical) => _staged[StagedSlot(logical)].Number;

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
        if (_stagedCount > 0)
        {
            RetireStaged(_stagedHead);
        }
    }

    internal void RetireStagedLogicalForTest(int logical) => RetireStaged(StagedSlot(logical));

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

        internal int PathIndex;

        internal bool Track;

        internal bool Probe;

        internal QuicPacketKind Kind;

        internal ulong Number;

        internal QuicPlaintextSpans? Payload;

        internal bool Compact;

        internal QuicCompactSentRecord Record;

        internal bool Pmtu;

        internal bool Exempt;

        internal bool Unreliable;

        internal bool Shared;

        internal byte[]? DestinationId;

        internal bool KeyPhase;
    }
}
