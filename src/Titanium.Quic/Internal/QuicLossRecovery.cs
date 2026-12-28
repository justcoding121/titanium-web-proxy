using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Titanium.Quic;

internal readonly struct QuicRetransmit
{
    internal QuicPacketKind Kind { get; init; }

    internal QuicPlaintextSpans? Payload { get; init; }

    /// <summary>
    /// True when <see cref="Payload"/> is a span list the flight no longer names, so it may be released once the
    /// retransmission has sealed it. A declared-lost packet leaves the flight before its copy is listed, so nothing else
    /// refers to the list; a probe copies the payload of a packet that is still in flight and must not release it here,
    /// because the acknowledgement that later removes that packet is what releases the list.
    /// </summary>
    internal bool ReleaseAfterSeal { get; init; }

    internal bool Compact { get; init; }

    internal QuicCompactSentRecord Record { get; init; }
}

/// <summary>
/// Retransmission copies of non-STREAM payloads (Initial, Handshake, and control frames). The 1-RTT STREAM path keeps its
/// retransmission copy as a span list instead, so it never copies the payload here.
/// </summary>
internal static class QuicPayloadCopies
{
    /// <summary>Largest payload copied into a pooled buffer. Above this the copy is an exact array so it never reaches the large-object heap.</summary>
    internal const int MaxPooledPayloadBytes = 65536;

    internal static byte[] Copy(QuicBufferCache buffers, ReadOnlySpan<byte> payload, out bool pooled)
    {
        if (payload.IsEmpty)
        {
            pooled = false;
            return Array.Empty<byte>();
        }

        if (payload.Length > MaxPooledPayloadBytes)
        {
            pooled = false;
            return payload.ToArray();
        }

        byte[] rented = buffers.Rent(payload.Length);
        payload.CopyTo(rented);
        pooled = true;
        return rented;
    }
}

/// <summary>
/// RFC 9002 loss detection on one clock. The caller supplies time and sends the payloads this class returns.
/// </summary>
internal sealed class QuicLossRecovery
{
    internal static readonly TimeSpan InitialRtt = TimeSpan.FromMilliseconds(333);

    internal static readonly TimeSpan Granularity = TimeSpan.FromMilliseconds(1);

    internal static readonly TimeSpan MaxAckDelay = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Lower bound on the peer's advertised <c>max_ack_delay</c> that recovery will use. RFC 9000 section 18.2 allows a peer
    /// to advertise <c>0</c>, which would remove the acknowledgement-delay allowance from the probe timeout entirely and
    /// leave the timer with no room for the acknowledgement that is already in flight.
    /// </summary>
    internal static readonly TimeSpan MinPeerMaxAckDelay = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Upper bound on the peer's advertised <c>max_ack_delay</c> that recovery will use. The transport parameter is valid up
    /// to <c>2^14 - 1</c> ms, and a peer that advertises a multi-second value would otherwise make the probe timeout and the
    /// persistent-congestion window that spans three of them seconds long.
    /// </summary>
    internal static readonly TimeSpan MaxPeerMaxAckDelay = TimeSpan.FromMilliseconds(100);

    private readonly ICongestionController _controller;

    // The connection's buffer slab. A released payload copy goes back here rather than to the shared pool.
    private readonly QuicBufferCache _buffers;

    private readonly QuicNumberRanges[] _sent = [new(), new(), new(), new()];

    private readonly List<Flight>[] _flight = [[], [], [], []];

    private readonly QuicCompactSentRing _compact = new();

    // True while each space's flight is in ascending packet-number order, which lets the ack and loss scans stop at
    // the first packet above the acknowledged range and bulk-copy the survivor tail. A packet sent with a lower number
    // than the previous one (a PMTU probe can do this) clears the flag for that space until the flight empties.
    private readonly bool[] _flightAscending = [true, true, true, true];

    // The send times of the most recently acknowledged packets, read only by the persistent-congestion check. A fixed
    // ring keeps the newest entries without a List growth or a periodic scan over the flight.
    private const int AckedSendTimesCapacity = 256;

    private readonly DateTimeOffset[] _ackedSendTimes = new DateTimeOffset[AckedSendTimesCapacity];

    private int _ackedSendTimesHead;

    private int _ackedSendTimesCount;

    // Scratch lists for one acknowledgement. The loss detector is driven by one caller at a time, and none of these is
    // held across a call, so each is cleared and reused instead of allocated (with a growing array) for every ACK.
    private readonly List<Flight> _lostScratch = [];

    private readonly List<Flight> _congestionScratch = [];

    private readonly DateTimeOffset?[] _lossTime = new DateTimeOffset?[4];

    private readonly DateTimeOffset?[] _lastAckEliciting = new DateTimeOffset?[4];

    private readonly ulong?[] _largestAcked = new ulong?[4];

    // Peak bytes in flight over the current round trip. A pause by the pacer or a slow acknowledgement does not look
    // like an unused window because the peak is kept over the whole round trip, not sampled at one acknowledgement.
    private long _roundPeak;

    private DateTimeOffset _roundStart = DateTimeOffset.MinValue;

    private TimeSpan _smoothed = InitialRtt;

    private TimeSpan _rttvar = TimeSpan.FromTicks(InitialRtt.Ticks / 2);

    private TimeSpan _latest = InitialRtt;

    private TimeSpan _minRtt = InitialRtt;

    private bool _hasSample;

    private DateTimeOffset? _firstSample;

    private int _ptoCount;

    // The peer's advertised max_ack_delay, clamped to a range recovery can act on. RFC 9000 section 18.2 lets a peer
    // advertise anything under 2^14 ms, and both ends of that range break the timers: zero removes the allowance for an
    // acknowledgement that is already in flight, and a multi-second value stretches the probe timeout and the
    // persistent-congestion window that spans three of them.
    private TimeSpan _peerMaxAckDelay = MaxAckDelay;

    private int _sendBatchDepth;

    private bool _batchArmDirty;

    private DateTimeOffset _batchArmNow;

    internal QuicLossRecovery(ICongestionController controller, QuicBufferCache buffers)
    {
        _controller = controller;
        _buffers = buffers;
    }

    /// <summary>A loss detector with a slab of its own, for a test that drives it without a connection.</summary>
    internal QuicLossRecovery(ICongestionController controller)
        : this(controller, new QuicBufferCache())
    {
    }

    internal ICongestionController Controller => _controller;

    /// <summary>The peer's advertised <c>max_ack_delay</c>, already clamped to the range recovery can act on.</summary>
    internal TimeSpan PeerMaxAckDelay => _peerMaxAckDelay;

    /// <summary>
    /// Takes the peer's advertised <c>max_ack_delay</c>. The transport parameter itself is parsed and rejected exactly as
    /// RFC 9000 section 18.2 defines it; only the value recovery consumes is bounded. A peer advertising <c>0</c> removes
    /// the allowance for an acknowledgement already in flight, and a peer advertising seconds stretches the probe timeout
    /// and the persistent-congestion window that spans three of them, so both ends are clamped.
    /// </summary>
    internal void SetPeerMaxAckDelay(TimeSpan advertised)
    {
        if (advertised < MinPeerMaxAckDelay)
        {
            _peerMaxAckDelay = MinPeerMaxAckDelay;
            return;
        }

        _peerMaxAckDelay = advertised > MaxPeerMaxAckDelay ? MaxPeerMaxAckDelay : advertised;
    }

    /// <summary>The controller's type name, for a test that asserts which one a connection chose.</summary>
    internal string ControllerName => _controller.GetType().Name;

    internal bool HandshakeConfirmed { get; set; }

    internal ulong? LargestAcked(QuicPacketKind kind) => _largestAcked[Space(kind)];

    internal int PtoCount => _ptoCount;

    internal int DeclaredLost { get; private set; }

    internal int InFlight
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _flight.Length; i++)
            {
                count += _flight[i].Count;
            }

            return count;
        }
    }

    /// <summary>Live compact records, for a test that asserts the ring returns to idle.</summary>
    internal int LiveCompactRecords => _compact.Count;

    internal int CompactRingCapacity => _compact.Capacity;

    internal DateTimeOffset? Timeout { get; private set; }

    internal TimeSpan SmoothedRtt => _smoothed;

    /// <summary>The smallest round-trip sample seen, which describes the path without the load of either endpoint.</summary>
    internal TimeSpan MinRtt => _minRtt;

    /// <summary>True once an acknowledgement has produced a round-trip sample. Send pacing has no rate before that.</summary>
    internal bool HasRoundTripSample => _hasSample;

    internal long CongestionWindow => _controller.CongestionWindow;

    internal long BytesInFlight => _controller.BytesInFlight;

    internal TimeSpan CurrentProbeTimeout() => PtoPeriod(HandshakeConfirmed);

    /// <summary>
    /// The interval a loss has to straddle to count as persistent congestion, for a test that asserts the peer's advertised
    /// acknowledgement delay cannot stretch it.
    /// </summary>
    internal TimeSpan PersistentCongestionDurationForTest => PersistentDuration();

    internal List<ulong> AckedPmtu { get; } = [];

    internal List<ulong> LostPmtu { get; } = [];

    // A gap above a CRYPTO buffer's cap closes the connection, so Initial and Handshake flight stays inside that cap.
    // Application data is bounded by the stream and connection windows the peer advertised, and by the cap below.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Allows(long bytes, QuicPacketKind kind = QuicPacketKind.OneRtt)
    {
        long window = _controller.CongestionWindow;
        long cap = kind == QuicPacketKind.OneRtt ? QuicFlow.OneRttFlightCap : QuicFlow.ReassemblyCap;
        if (window > cap)
        {
            window = cap;
        }

        return _controller.BytesInFlight + bytes <= window;
    }

    /// <summary>
    /// How many bytes one 1-RTT packet may still carry inside the congestion window, given the bytes the caller has already
    /// staged and not sent. A packet that is filled to this bound is the last one the window has room for; zero means nothing
    /// more may be staged this pass.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal long StagingRoom(QuicPacketKind kind = QuicPacketKind.OneRtt)
    {
        long window = _controller.CongestionWindow;
        long cap = kind == QuicPacketKind.OneRtt ? QuicFlow.OneRttFlightCap : QuicFlow.ReassemblyCap;
        if (window > cap)
        {
            window = cap;
        }

        long room = window - _controller.BytesInFlight;
        return room < 0 ? 0 : room;
    }

    internal readonly struct SentTail
    {
        internal readonly bool Pmtu;

        internal readonly bool Unreliable;

        internal SentTail(bool pmtu, bool unreliable = false)
        {
            Pmtu = pmtu;
            Unreliable = unreliable;
        }

        internal static SentTail Plain => new(false, false);
    }

    internal void OnPacketSent(QuicPacketKind kind, ulong number, int bytes, DateTimeOffset sent, QuicPlaintextSpans? payload, bool pmtu = false)
        => OnPacketSent(kind, number, bytes, sent, payload, new SentTail(pmtu, false));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void OnPacketSent(QuicPacketKind kind, ulong number, int bytes, DateTimeOffset sent, QuicPlaintextSpans? payload, SentTail tail)
    {
        bool pmtu = tail.Pmtu;
        bool unreliable = tail.Unreliable;
        int space = Space(kind);
        _sent[space].Add(number);
        if (bytes == 0)
        {
            payload?.Release(_buffers);
            return;
        }

        List<Flight> flight = _flight[space];
        if (flight.Count > 0 && number <= flight[^1].Number)
        {
            _flightAscending[space] = false;
        }

        AppendFlight(flight, new Flight
        {
            Number = number,
            Sent = sent,
            Bytes = bytes,
            Kind = kind,
            Payload = payload,
            Pmtu = pmtu,
            Unreliable = unreliable,
        });
        if (!pmtu)
        {
            _lastAckEliciting[space] = sent;
            _controller.OnSent(bytes);
        }

        if (_roundStart == DateTimeOffset.MinValue)
        {
            _roundStart = sent;
        }

        long flightBytes = _controller.BytesInFlight;
        if (flightBytes > _roundPeak)
        {
            _roundPeak = flightBytes;
        }

        Arm(sent);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal void OnCompactPacketSent(ulong number, int bytes, DateTimeOffset sent, QuicCompactSentRecord record, bool pmtu, bool unreliable)
    {
        _ = unreliable;
        int space = 2;
        _sent[space].Add(number);
        if (bytes == 0)
        {
            record.Buffer?.ReleaseRange(record.Offset, record.Length);
            return;
        }

        record.Number = number;
        if (pmtu)
        {
            record.Flags |= QuicCompactSentRecord.FlagPmtu;
        }

        _compact.Add(in record);

        List<Flight> flight = _flight[space];
        if (flight.Count > 0 && number <= flight[^1].Number)
        {
            _flightAscending[space] = false;
        }

        AppendCompactFlight(flight, number, sent, bytes, pmtu);
        if (!pmtu)
        {
            _lastAckEliciting[space] = sent;
            _controller.OnSent(bytes);
        }

        if (_roundStart == DateTimeOffset.MinValue)
        {
            _roundStart = sent;
        }

        long flightBytes = _controller.BytesInFlight;
        if (flightBytes > _roundPeak)
        {
            _roundPeak = flightBytes;
        }

        Arm(sent);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool OnAck(QuicPacketKind kind, ulong largest, TimeSpan ackDelay, ReadOnlySpan<QuicAckRange> ranges, int rangeCount, DateTimeOffset now, bool grow = true)
    {
        int space = Space(kind);
        if (rangeCount < 1 || AcksUnsent(space, largest, ranges, rangeCount))
        {
            return false;
        }

        if (_largestAcked[space] is null || largest > _largestAcked[space])
        {
            _largestAcked[space] = largest;
        }

        ClearPending();
        AckedSummary acked = default;
        RemoveAcked(space, largest, ranges, rangeCount, ref acked);
        if (!acked.Any)
        {
            Arm(now);
            return true;
        }

        // RemoveAcked walks the flight forward, so the last acknowledged packet it saw is the largest one.
        if (acked.LastNumber == largest)
        {
            _latest = now - acked.LastSent;
            UpdateRtt(ackDelay, now);
        }

        if (space == 2)
        {
            _compact.Acknowledge(largest, ranges, rangeCount);
        }

        // Losses first, as in RFC 9002 A.7: the controller cuts its window from the bytes in flight, and those must still
        // hold what this acknowledgement covers. Taken afterwards, a cut leaves almost nothing of the window.
        DeclareLost(space, now);
        bool roundEnded = acked.Any && acked.LastSent > _roundStart;
        long flightBeforeAck = _controller.BytesInFlight;
        long peak = _roundPeak;
        if (acked.Bytes > 0)
        {
            // RFC 9002 section 7.8: a window that was not used must not grow. The decision uses the peak from before
            // this acknowledgement removes its bytes, and keeping the byte count inside both controllers keeps their
            // slow-start and avoidance paths aligned.
            bool used = _controller.CongestionWindow < 2 * peak;
            _controller.OnAcked(acked.Bytes, acked.LastSent, now, grow && used);
        }

        if (roundEnded)
        {
            _roundStart = now;
            _roundPeak = flightBeforeAck;
        }

        _ptoCount = 0;
        Arm(now);
        return true;
    }

    // One acknowledgement's worth of removed packets, accumulated in place during the flight scan so no Flight struct
    // is copied out of the list (and no GC write barrier runs for its Payload reference).
    private struct AckedSummary
    {
        internal int Bytes;

        internal ulong LastNumber;

        internal DateTimeOffset LastSent;

        internal bool Any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProcessAcked(in Flight packet, ref AckedSummary acked)
    {
        if (!packet.Compact)
        {
            ReleasePayload(in packet);
        }

        acked.Any = true;
        acked.LastNumber = packet.Number;
        acked.LastSent = packet.Sent;
        if (packet.Pmtu)
        {
            AckedPmtu.Add(packet.Number);
            return;
        }

        RecordAckedSendTime(packet.Sent);
        acked.Bytes += packet.Bytes;
    }

    // The send times of acknowledged packets are read only by the persistent-congestion check, which asks whether an
    // acknowledged packet was sent between the earliest and the latest of the packets just declared lost. Those packets are in
    // flight now or are sent later, so no send time older than the oldest packet still in flight can ever fall between them.
    // A fixed ring of the newest entries bounds the memory and removes the periodic scan over the flight.
    private void RecordAckedSendTime(DateTimeOffset sent)
    {
        _ackedSendTimes[_ackedSendTimesHead] = sent;
        _ackedSendTimesHead = (_ackedSendTimesHead + 1) & (AckedSendTimesCapacity - 1);
        if (_ackedSendTimesCount < AckedSendTimesCapacity)
        {
            _ackedSendTimesCount++;
        }
    }

    /// <summary>
    /// Returns an acknowledged packet's payload copy to the pool. The caller clears the retransmit list before this runs,
    /// so no queued retransmission still names the copy.
    /// </summary>
    private void ReleasePayload(in Flight packet)
    {
        QuicPlaintextSpans? payload = packet.Payload;
        if (payload is null)
        {
            return;
        }

        payload.Release(_buffers);
    }

    internal bool DatagramProbePending { get; set; }

    internal void OnTimeout(DateTimeOffset now)
    {
        ClearPending();
        DatagramProbePending = false;
        if (HandshakeConfirmed)
        {
            // The peer has dropped Initial and Handshake keys, so another copy only fills the window.
            DiscardInitial();
            DiscardHandshake();
        }

        if (EarliestLoss() is int space)
        {
            DeclareLost(space, now);
            AddFinalFrame(space);
            Arm(now);
            return;
        }

        // A lost Handshake packet must be resent even while an Initial packet is still in flight.
        for (int probe = 0; probe < _flight.Length; probe++)
        {
            if (HandshakeConfirmed && probe <= 1)
            {
                continue;
            }

            if (Oldest(probe) is not Flight packet)
            {
                continue;
            }

            if (packet.Unreliable)
            {
                DatagramProbePending = true;
            }
            else if (packet.Compact)
            {
                if (_compact.TryGet(packet.Number, out QuicCompactSentRecord probeRecord))
                {
                    Pending.Add(new QuicRetransmit { Kind = packet.Kind, Compact = true, Record = probeRecord });
                }
            }
            else
            {
                Pending.Add(new QuicRetransmit { Kind = packet.Kind, Payload = packet.Payload });
            }

            AddFinalFrame(probe);
            _lastAckEliciting[probe] = now;
        }

        _ptoCount++;
        Arm(now);
    }

    internal List<QuicRetransmit> Pending { get; } = [];

    /// <summary>
    /// Drops the queued retransmissions. A payload the flight no longer names is released here, because the
    /// retransmission that would have sealed it is being abandoned.
    /// </summary>
    private void ClearPending()
    {
        for (int i = 0; i < Pending.Count; i++)
        {
            QuicRetransmit entry = Pending[i];
            if (entry.ReleaseAfterSeal)
            {
                if (entry.Compact)
                {
                    entry.Record.Buffer?.ReleaseRange(entry.Record.Offset, entry.Record.Length);
                }
                else
                {
                    entry.Payload?.Release(_buffers);
                }
            }
        }

        Pending.Clear();
    }

    internal void DiscardInitial() => Discard(0);

    internal void DiscardHandshake() => Discard(1);

    private void Discard(int space)
    {
        int bytes = 0;
        foreach (Flight packet in _flight[space])
        {
            bytes += packet.Bytes;
        }

        _flight[space].Clear();
        _flightAscending[space] = true;
        _lossTime[space] = null;
        _lastAckEliciting[space] = null;
        if (bytes > 0)
        {
            _controller.OnDiscarded(bytes);
        }

        if (InFlight == 0)
        {
            Timeout = null;
        }
    }

    private void DeclareLost(int space, DateTimeOffset now)
    {
        if (_largestAcked[space] is not ulong largest)
        {
            return;
        }

        // Every packet still in flight was sent after the largest acknowledged number, so none can be
        // declared lost by this acknowledgement. Skipping the scan keeps the common in-order ACK from
        // walking the flight a second time after RemoveAcked.
        List<Flight> flight = _flight[space];
        if (flight.Count == 0 || flight[0].Number > largest)
        {
            _lossTime[space] = null;
            return;
        }

        TimeSpan delay = LossDelay();
        List<Flight> lost = _lostScratch;
        DateTimeOffset? next = CollectLost(space, largest, now - delay, delay, lost);
        _lossTime[space] = next;
        if (lost.Count == 0)
        {
            return;
        }

        PublishLost(lost, now);
    }

    private DateTimeOffset? CollectLost(int space, ulong largest, DateTimeOffset lostBefore, TimeSpan delay, List<Flight> lost)
    {
        DateTimeOffset? next = null;
        lost.Clear();
        List<Flight> flight = _flight[space];
        bool ascending = _flightAscending[space];
        int count = flight.Count;
        int limit = ascending ? UpperBound(CollectionsMarshal.AsSpan(flight), count, largest) : count;
        int write = 0;
        int read = 0;
        for (; read < limit; read++)
        {
            Flight packet = flight[read];

            if (MarkLost(packet, largest, lostBefore, delay, ref next))
            {
                lost.Add(packet);
                continue;
            }

            if (write != read)
            {
                flight[write] = packet;
            }

            write++;
        }

        CompactSurvivorTail(flight, read, write, count);
        MarkAscendingIfEmpty(space, flight);

        return next;
    }

    private static int LowerBound(ReadOnlySpan<Flight> packets, int count, ulong number)
    {
        int lo = 0;
        int hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (packets[mid].Number < number)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static int UpperBound(ReadOnlySpan<Flight> packets, int count, ulong number)
    {
        int lo = 0;
        int hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (packets[mid].Number <= number)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static bool MarkLost(Flight packet, ulong largest, DateTimeOffset lostBefore, TimeSpan delay, ref DateTimeOffset? next)
    {
        if (packet.Number > largest)
        {
            return false;
        }

        bool byTime = packet.Sent <= lostBefore;
        bool byCount = largest >= packet.Number + 3;
        if (byTime || byCount)
        {
            return true;
        }

        DateTimeOffset due = packet.Sent + delay;
        if (next is null || due < next)
        {
            next = due;
        }

        return false;
    }

    private void PublishLost(List<Flight> lost, DateTimeOffset now)
    {
        DeclaredLost += lost.Count;
        List<Flight> congestion = _congestionScratch;
        congestion.Clear();
        DateTimeOffset newest = default;
        int bytes = 0;
        foreach (Flight packet in lost)
        {
            if (packet.Pmtu)
            {
                LostPmtu.Add(packet.Number);
                continue;
            }

            bytes += packet.Bytes;
            if (congestion.Count == 0 || packet.Sent > newest)
            {
                newest = packet.Sent;
            }

            congestion.Add(packet);
            if (packet.Unreliable)
            {
                // RFC 9221 section 5: the loss still counts, and the DATAGRAM frame is not sent again.
                packet.Payload?.Release(_buffers);
            }
            else if (packet.Compact)
            {
                if (_compact.TryTake(packet.Number, out QuicCompactSentRecord lostRecord))
                {
                    Pending.Add(new QuicRetransmit
                    {
                        Kind = packet.Kind,
                        Compact = true,
                        Record = lostRecord,
                        ReleaseAfterSeal = true,
                    });
                }
            }
            else
            {
                // CollectLost already removed the packet from the flight, so nothing else names this copy any more. A
                // slab copy is handed back once the retransmission seals it instead of waiting for the collector, which
                // on a lossy bulk transfer allocated a fresh copy per lost packet and held every one until a gen-2 GC.
                Pending.Add(new QuicRetransmit
                {
                    Kind = packet.Kind,
                    Payload = packet.Payload,
                    ReleaseAfterSeal = true,
                });
            }
        }

        if (bytes > 0)
        {
            _controller.OnLost(bytes, newest, now, InPersistentCongestion(congestion));
        }

        lost.Clear();
        congestion.Clear();
    }

    private bool InPersistentCongestion(List<Flight> lost)
    {
        if (_firstSample is not DateTimeOffset sample)
        {
            return false;
        }

        if (!TryCongestionSpan(lost, sample, out DateTimeOffset start, out DateTimeOffset end))
        {
            return false;
        }

        return NoAckInSpan(start, end);
    }

    private static bool TryCongestionSpan(List<Flight> lost, DateTimeOffset sample, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;
        int count = 0;
        for (int i = 0; i < lost.Count; i++)
        {
            Flight packet = lost[i];
            if (packet.Sent <= sample)
            {
                continue;
            }

            count++;
            if (earliest is null || packet.Sent < earliest)
            {
                earliest = packet.Sent;
            }

            if (latest is null || packet.Sent > latest)
            {
                latest = packet.Sent;
            }
        }

        if (count < 2)
        {
            return false;
        }

        start = earliest.GetValueOrDefault();
        end = latest.GetValueOrDefault();
        return true;
    }

    private bool NoAckInSpan(DateTimeOffset start, DateTimeOffset end)
    {
        if (end - start <= PersistentDuration())
        {
            return false;
        }

        for (int i = 0; i < _ackedSendTimesCount; i++)
        {
            DateTimeOffset acked = _ackedSendTimes[i];
            if (acked > start && acked < end)
            {
                return false;
            }
        }

        return true;
    }

    private TimeSpan PersistentDuration()
    {
        long pto = _smoothed.Ticks + Math.Max(4 * _rttvar.Ticks, Granularity.Ticks) + _peerMaxAckDelay.Ticks;
        return TimeSpan.FromTicks(pto * 3);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void UpdateRtt(TimeSpan ackDelay, DateTimeOffset now)
    {
        if (!_hasSample)
        {
            _minRtt = _latest;
            _smoothed = _latest;
            _rttvar = TimeSpan.FromTicks(_latest.Ticks / 2);
            _firstSample = now;
            _hasSample = true;
            return;
        }

        if (_latest < _minRtt)
        {
            _minRtt = _latest;
        }

        if (HandshakeConfirmed && ackDelay > _peerMaxAckDelay)
        {
            // RFC 9002 section 5.3 caps the delay a sample may subtract at the peer's max_ack_delay. The value is the
            // clamped one, so a peer advertising seconds cannot hide a real round trip behind its acknowledgement delay.
            ackDelay = _peerMaxAckDelay;
        }
        else if (!HandshakeConfirmed)
        {
            ackDelay = TimeSpan.Zero;
        }

        TimeSpan adjusted = _latest;
        if (_latest >= _minRtt + ackDelay)
        {
            adjusted = _latest - ackDelay;
        }

        long variance = _rttvar.Ticks * 3 / 4;
        long delta = _smoothed.Ticks - adjusted.Ticks;
        if (delta < 0)
        {
            delta = -delta;
        }

        _rttvar = TimeSpan.FromTicks(variance + (delta / 4));
        _smoothed = TimeSpan.FromTicks((_smoothed.Ticks * 7 / 8) + (adjusted.Ticks / 8));
    }

    /// <summary>Starts a send batch so <see cref="Arm"/> runs once when the batch ends instead of once per packet.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BeginSendBatch() => _sendBatchDepth++;

    /// <summary>Ends a send batch and arms the timer once if any packet in the batch changed it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void EndSendBatch()
    {
        if (_sendBatchDepth == 0)
        {
            return;
        }

        _sendBatchDepth--;
        if (_sendBatchDepth == 0 && _batchArmDirty)
        {
            _batchArmDirty = false;
            Arm(_batchArmNow);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendFlight(List<Flight> flight, Flight entry)
    {
        int count = flight.Count;
        if ((uint)count < (uint)flight.Capacity)
        {
            CollectionsMarshal.SetCount(flight, count + 1);
            CollectionsMarshal.AsSpan(flight)[count] = entry;
            return;
        }

        flight.Add(entry);
    }

    // Compact 1-RTT packets keep their STREAM bytes in the compact ring, so the flight slot never names a payload
    // list. Writing the blittable fields in place skips the reference store a full Flight copy would make.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendCompactFlight(List<Flight> flight, ulong number, DateTimeOffset sent, int bytes, bool pmtu)
    {
        int count = flight.Count;
        if ((uint)count >= (uint)flight.Capacity)
        {
            flight.Add(new Flight
            {
                Number = number,
                Sent = sent,
                Bytes = bytes,
                Kind = QuicPacketKind.OneRtt,
                Compact = true,
                Pmtu = pmtu,
            });
            return;
        }

        CollectionsMarshal.SetCount(flight, count + 1);
        ref Flight slot = ref CollectionsMarshal.AsSpan(flight)[count];
        slot.Number = number;
        slot.Sent = sent;
        slot.Bytes = bytes;
        slot.Kind = QuicPacketKind.OneRtt;
        slot.Compact = true;
        slot.Pmtu = pmtu;
        slot.Unreliable = false;
        if (slot.Payload is not null)
        {
            slot.Payload = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Arm(DateTimeOffset now)
    {
        if (_sendBatchDepth > 0)
        {
            _batchArmDirty = true;
            _batchArmNow = now;
            return;
        }

        _ = now;
        DateTimeOffset? soonest = null;
        for (int i = 0; i < _lossTime.Length; i++)
        {
            if (_lossTime[i] is DateTimeOffset due && (soonest is null || due < soonest))
            {
                soonest = due;
            }
        }

        Timeout = soonest ?? EarliestPto();
    }

    private DateTimeOffset? EarliestPto()
    {
        DateTimeOffset? pto = null;
        for (int i = 0; i < _flight.Length; i++)
        {
            if (_flight[i].Count == 0 || _lastAckEliciting[i] is not DateTimeOffset sent)
            {
                continue;
            }

            bool application = i == 2 && HandshakeConfirmed;
            DateTimeOffset due = sent + PtoPeriod(application);
            if (pto is null || due < pto)
            {
                pto = due;
            }
        }

        return pto;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private TimeSpan PtoPeriod(bool includeAckDelay)
    {
        long duration = _smoothed.Ticks + Math.Max(4 * _rttvar.Ticks, Granularity.Ticks);
        if (includeAckDelay)
        {
            // RFC 9002 section 6.2.1 allows one acknowledgement delay on top of the probe timeout. The value is the peer's
            // advertised max_ack_delay, clamped, so a peer cannot stretch the probe timeout by advertising seconds.
            duration += _peerMaxAckDelay.Ticks;
        }

        int shift = _ptoCount > 16 ? 16 : _ptoCount;
        return TimeSpan.FromTicks(duration << shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private TimeSpan LossDelay()
    {
        long larger = Math.Max(_latest.Ticks, _smoothed.Ticks);
        long scaled = larger * 9 / 8;
        if (scaled < Granularity.Ticks)
        {
            scaled = Granularity.Ticks;
        }

        return TimeSpan.FromTicks(scaled);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int? EarliestLoss()
    {
        int? space = null;
        DateTimeOffset? soonest = null;
        for (int i = 0; i < _lossTime.Length; i++)
        {
            if (_lossTime[i] is DateTimeOffset due && (soonest is null || due < soonest))
            {
                soonest = due;
                space = i;
            }
        }

        return space;
    }

    internal bool TryOldestPayload(int space, out QuicPacketKind kind, out QuicPlaintextSpans? payload)
    {
        if (Oldest(space) is not Flight packet || packet.Payload is null)
        {
            kind = default;
            payload = null;
            return false;
        }

        kind = packet.Kind;
        payload = packet.Payload;
        return true;
    }

    private void AddFinalFrame(int space)
    {
        // A keepalive sent after the file becomes the newest packet. The final frame sits
        // in the middle of the flight and would otherwise wait there until the peer gives up.
        ulong? oldest = Oldest(space)?.Number;
        foreach (Flight packet in _flight[space])
        {
            if (packet.Pmtu || packet.Unreliable || packet.Number == oldest)
            {
                continue;
            }

            if (packet.Compact)
            {
                if (_compact.TryGet(packet.Number, out QuicCompactSentRecord finalRecord) && finalRecord.Fin)
                {
                    Pending.Add(new QuicRetransmit { Kind = packet.Kind, Compact = true, Record = finalRecord });
                    return;
                }

                continue;
            }

            if (!IsFinalStream(packet.Payload))
            {
                continue;
            }

            Pending.Add(new QuicRetransmit { Kind = packet.Kind, Payload = packet.Payload });
            return;
        }
    }

    private static bool IsFinalStream(QuicPlaintextSpans? payload)
    {
        if (payload is null || payload.TotalLength == 0)
        {
            return false;
        }

        ReadOnlySpan<QuicPlaintextSpan> spans = payload.Spans;
        if (spans.Length == 0)
        {
            return false;
        }

        byte first = spans[0].AsSpan()[0];
        return (first & 0xF8) == 0x08 && (first & 0x01) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Flight? Oldest(int space)
    {
        Flight? oldest = null;
        foreach (Flight packet in _flight[space])
        {
            if (packet.Pmtu)
            {
                continue;
            }

            if (oldest is null || packet.Number < oldest.Value.Number)
            {
                oldest = packet;
            }
        }

        return oldest;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool AcksUnsent(int space, ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount)
    {
        if (!_sent[space].ContainsAll(largest, largest))
        {
            return true;
        }

        ulong end = largest;
        ulong start = largest - ranges[0].Length;
        if (start <= end && !_sent[space].ContainsAll(start, end))
        {
            return true;
        }

        ulong smallest = start;
        for (int i = 1; i < rangeCount; i++)
        {
            if (ranges[i].Gap + 2 > smallest)
            {
                return true;
            }

            ulong rangeEnd = smallest - ranges[i].Gap - 2;
            if (ranges[i].Length > rangeEnd)
            {
                return true;
            }

            ulong rangeStart = rangeEnd - ranges[i].Length;
            if (!_sent[space].ContainsAll(rangeStart, rangeEnd))
            {
                return true;
            }

            smallest = rangeStart;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RemoveAcked(int space, ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount, ref AckedSummary acked)
    {
        List<Flight> flight = _flight[space];
        if (flight.Count == 0)
        {
            return;
        }

        bool ascending = _flightAscending[space];
        ulong firstStart = largest - ranges[0].Length;
        if (ascending && rangeCount <= QuicFrameReader.MaxAckRanges)
        {
            RemoveAckedAscending(flight, largest, ranges, rangeCount, ref acked);
            return;
        }

        if (rangeCount == 1)
        {
            // Non-ascending common case: single contiguous ACK range [firstStart..largest].
            int count = flight.Count;
            int write = 0;
            for (int read = 0; read < count; read++)
            {
                Flight packet = flight[read];
                if (packet.Number >= firstStart && packet.Number <= largest)
                {
                    ProcessAcked(in packet, ref acked);
                    continue;
                }

                if (write != read)
                {
                    flight[write] = packet;
                }

                write++;
            }

            CompactSurvivorTail(flight, count, write, count);
            MarkAscendingIfEmpty(space, flight);

            return;
        }

        ulong smallest = firstStart;
        for (int i = 1; i < rangeCount; i++)
        {
            ulong rangeEnd = smallest - ranges[i].Gap - 2;
            smallest = rangeEnd - ranges[i].Length;
        }

        CompactAcked(flight, smallest, ranges, rangeCount, ref acked, ascending: false);
        MarkAscendingIfEmpty(space, flight);
    }

    // Ascending flight: every acknowledged range is found by binary search and the survivors between and after the
    // ranges are compacted down once. Ranges arrive newest first; walking them from the last one up processes the
    // acknowledged packets in ascending number order, as the whole-flight scan did.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RemoveAckedAscending(
        List<Flight> flight,
        ulong largest,
        ReadOnlySpan<QuicAckRange> ranges,
        int rangeCount,
        ref AckedSummary acked)
    {
        Span<Flight> packets = CollectionsMarshal.AsSpan(flight);
        int count = packets.Length;
        Span<ulong> starts = stackalloc ulong[rangeCount];
        Span<ulong> ends = stackalloc ulong[rangeCount];
        ulong end = largest;
        ulong start = 0;
        for (int i = 0; i < rangeCount; i++)
        {
            if (i > 0)
            {
                end = start - ranges[i].Gap - 2;
            }

            start = end - ranges[i].Length;
            starts[i] = start;
            ends[i] = end;
        }

        int write = 0;
        int previous = 0;
        for (int i = rangeCount - 1; i >= 0; i--)
        {
            int lo = LowerBound(packets, count, starts[i]);
            int hi = UpperBound(packets, count, ends[i]);
            for (int k = lo; k < hi; k++)
            {
                ProcessAcked(in packets[k], ref acked);
            }

            int gap = lo - previous;
            if (gap > 0)
            {
                if (write != previous)
                {
                    packets.Slice(previous, gap).CopyTo(packets.Slice(write));
                }

                write += gap;
            }

            previous = hi;
        }

        int tail = count - previous;
        if (tail > 0)
        {
            if (write != previous)
            {
                packets.Slice(previous, tail).CopyTo(packets.Slice(write));
            }

            write += tail;
        }

        if (write < count)
        {
            flight.RemoveRange(write, count - write);
        }
    }

    // One forward pass. Survivors stay in packet-number order and acknowledged packets are processed in place as they
    // are found. The flight is ascending and the ACK ranges are descending, so the range cursor walks upward once as the
    // flight advances instead of re-scanning every range for every packet.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void CompactAcked(
        List<Flight> flight,
        ulong smallest,
        ReadOnlySpan<QuicAckRange> ranges,
        int rangeCount,
        ref AckedSummary acked,
        bool ascending)
    {
        int range = rangeCount - 1;
        ulong rangeStart = smallest;
        ulong rangeEnd = rangeStart + ranges[range].Length;
        int count = flight.Count;
        int write = 0;
        int read = 0;
        for (; read < count; read++)
        {
            Flight packet = flight[read];
            ulong number = packet.Number;
            while (range >= 0 && number > rangeEnd)
            {
                if (range == 0)
                {
                    range = -1;
                    break;
                }

                // Move up to the next higher range: its end is this range's start plus the gap and the two
                // numbers the gap excludes (RFC 9000 section 19.3.1).
                ulong nextStart = rangeEnd + ranges[range].Gap + 2;
                range--;
                rangeStart = nextStart;
                rangeEnd = rangeStart + ranges[range].Length;
            }

            if (ascending && range < 0)
            {
                // Every remaining packet is above the highest range, so none of them is acknowledged.
                break;
            }

            bool isAcked = range >= 0 && number >= rangeStart && number <= rangeEnd;
            if (isAcked)
            {
                ProcessAcked(in packet, ref acked);
                continue;
            }

            if (write != read)
            {
                flight[write] = packet;
            }

            write++;
        }

        CompactSurvivorTail(flight, read, write, count);
    }

    // Moves the untouched ascending survivor tail down over the holes the scan left and trims the list. The tail is
    // already in packet-number order, so one span copy replaces a per-packet move.
    private static void CompactSurvivorTail(List<Flight> flight, int read, int write, int count)
    {
        if (read < count)
        {
            if (write != read)
            {
                CollectionsMarshal.AsSpan(flight).Slice(read, count - read).CopyTo(CollectionsMarshal.AsSpan(flight).Slice(write));
            }

            write += count - read;
        }

        if (write < count)
        {
            flight.RemoveRange(write, count - write);
        }
    }

    // An empty flight is trivially ascending again, so the next packet sent re-arms the early-exit scan.
    private void MarkAscendingIfEmpty(int space, List<Flight> flight)
    {
        if (flight.Count == 0)
        {
            _flightAscending[space] = true;
        }
    }

    private static int Space(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.Handshake)
        {
            return 1;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            return 2;
        }

        if (kind == QuicPacketKind.ZeroRtt)
        {
            return 3;
        }

        return 0;
    }

    private struct Flight
    {
        internal ulong Number;

        internal DateTimeOffset Sent;

        internal int Bytes;

        internal QuicPacketKind Kind;

        internal QuicPlaintextSpans? Payload;

        internal bool Pmtu;

        internal bool Unreliable;

        internal bool Compact;
    }

    /// <summary>
    /// Releases every remaining in-flight payload and compact record. Called once when the connection closes so each
    /// stream range and header buffer returns exactly once.
    /// </summary>
    internal void ReleaseRemaining()
    {
        ClearPending();
        for (int space = 0; space < _flight.Length; space++)
        {
            List<Flight> flight = _flight[space];
            for (int i = 0; i < flight.Count; i++)
            {
                Flight packet = flight[i];
                if (!packet.Compact)
                {
                    ReleasePayload(in packet);
                }
            }

            flight.Clear();
            _flightAscending[space] = true;
        }

        _compact.ReleaseAll();
    }
}
