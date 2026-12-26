using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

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

    private readonly ICongestionController _controller;

    // The connection's buffer slab. A released payload copy goes back here rather than to the shared pool.
    private readonly QuicBufferCache _buffers;

    private readonly QuicNumberRanges[] _sent = [new(), new(), new(), new()];

    private readonly QuicSentPacketRing[] _flight = [new(), new(), new(), new()];

    // The send times of the most recently acknowledged packets, read only by the persistent-congestion check. A fixed
    // ring keeps the newest entries without a List growth or a periodic scan over the flight.
    private const int AckedSendTimesCapacity = 256;

    private readonly DateTimeOffset[] _ackedSendTimes = new DateTimeOffset[AckedSendTimesCapacity];

    private int _ackedSendTimesHead;

    private int _ackedSendTimesCount;

    // Scratch lists for one acknowledgement. The loss detector is driven by one caller at a time, and none of these is
    // held across a call, so each is cleared and reused instead of allocated (with a growing array) for every ACK.
    private readonly List<QuicSentPacket> _lostScratch = [];

    private readonly List<QuicSentPacket> _congestionScratch = [];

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

    internal DateTimeOffset? Timeout { get; private set; }

    internal TimeSpan SmoothedRtt => _smoothed;

    /// <summary>The smallest round-trip sample seen, which describes the path without the load of either endpoint.</summary>
    internal TimeSpan MinRtt => _minRtt;

    /// <summary>True once an acknowledgement has produced a round-trip sample. Send pacing has no rate before that.</summary>
    internal bool HasRoundTripSample => _hasSample;

    internal long CongestionWindow => _controller.CongestionWindow;

    internal long BytesInFlight => _controller.BytesInFlight;

    internal TimeSpan CurrentProbeTimeout() => PtoPeriod(HandshakeConfirmed);

    internal List<ulong> AckedPmtu { get; } = [];

    internal List<ulong> LostPmtu { get; } = [];

    /// <summary>Ring capacity of one packet-number space, for a test that asserts wrap and growth.</summary>
    internal int FlightCapacityForTest(QuicPacketKind kind) => _flight[Space(kind)].Capacity;

    /// <summary>Records a contiguous range of already-sent numbers, for a test that exercises large cumulative ACKs.</summary>
    internal void RecordSentRangeForTest(QuicPacketKind kind, ulong smallest, ulong largest) => _sent[Space(kind)].AddRangeForTest(smallest, largest);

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

        _flight[space].Add(new QuicSentPacket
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

        // RemoveAcked walks acknowledged numbers in ascending order, so the last packet it saw is the largest one.
        if (acked.LastNumber == largest)
        {
            _latest = now - acked.LastSent;
            UpdateRtt(ackDelay, now);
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

    // One acknowledgement's worth of removed packets, accumulated in place during the flight scan so no packet struct
    // is copied out of a list (and no GC write barrier runs for its Payload reference).
    private struct AckedSummary
    {
        internal int Bytes;

        internal ulong LastNumber;

        internal DateTimeOffset LastSent;

        internal bool Any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProcessAcked(in QuicSentPacket packet, ref AckedSummary acked)
    {
        ReleasePayload(in packet);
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
    private void ReleasePayload(in QuicSentPacket packet)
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

            if (!TryOldest(probe, out QuicSentPacket packet))
            {
                continue;
            }

            if (packet.Unreliable)
            {
                DatagramProbePending = true;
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
                entry.Payload?.Release(_buffers);
            }
        }

        Pending.Clear();
    }

    internal void DiscardInitial() => Discard(0);

    internal void DiscardHandshake() => Discard(1);

    /// <summary>
    /// Releases every in-flight payload and every queued retransmission copy. Called when the connection closes, so
    /// header buffers and stream-block references do not outlive the flight.
    /// </summary>
    internal void ReleaseAll()
    {
        ClearPending();
        for (int space = 0; space < _flight.Length; space++)
        {
            Discard(space);
        }
    }

    private void Discard(int space)
    {
        int bytes = 0;
        foreach (QuicSentPacket packet in _flight[space])
        {
            if (!packet.Pmtu)
            {
                bytes += packet.Bytes;
            }

            packet.Payload?.Release(_buffers);
        }

        _flight[space].Clear();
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
        QuicSentPacketRing flight = _flight[space];
        if (flight.Count == 0 || flight.OldestNumber > largest)
        {
            _lossTime[space] = null;
            return;
        }

        TimeSpan delay = LossDelay();
        List<QuicSentPacket> lost = _lostScratch;
        DateTimeOffset? next = CollectLost(space, largest, now - delay, delay, lost);
        _lossTime[space] = next;
        if (lost.Count == 0)
        {
            return;
        }

        PublishLost(lost, now);
    }

    private DateTimeOffset? CollectLost(int space, ulong largest, DateTimeOffset lostBefore, TimeSpan delay, List<QuicSentPacket> lost)
    {
        DateTimeOffset? next = null;
        lost.Clear();
        QuicSentPacketRing flight = _flight[space];
        ulong number = flight.OldestNumber;
        ulong end = largest < flight.NewestNumber ? largest : flight.NewestNumber;
        while (flight.Count > 0 && number <= end)
        {
            if (flight.TryGet(number, out QuicSentPacket packet) && MarkLost(packet, largest, lostBefore, delay, ref next))
            {
                lost.Add(packet);
                flight.TryRemove(number, out _);
            }

            if (number == end)
            {
                break;
            }

            number++;
        }

        return next;
    }

    private static bool MarkLost(QuicSentPacket packet, ulong largest, DateTimeOffset lostBefore, TimeSpan delay, ref DateTimeOffset? next)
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

    private void PublishLost(List<QuicSentPacket> lost, DateTimeOffset now)
    {
        DeclaredLost += lost.Count;
        List<QuicSentPacket> congestion = _congestionScratch;
        congestion.Clear();
        DateTimeOffset newest = default;
        int bytes = 0;
        foreach (QuicSentPacket packet in lost)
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

    private bool InPersistentCongestion(List<QuicSentPacket> lost)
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

    private static bool TryCongestionSpan(List<QuicSentPacket> lost, DateTimeOffset sample, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;
        int count = 0;
        for (int i = 0; i < lost.Count; i++)
        {
            QuicSentPacket packet = lost[i];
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
        long pto = _smoothed.Ticks + Math.Max(4 * _rttvar.Ticks, Granularity.Ticks) + MaxAckDelay.Ticks;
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

        if (HandshakeConfirmed && ackDelay > MaxAckDelay)
        {
            ackDelay = MaxAckDelay;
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Arm(DateTimeOffset now)
    {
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
            duration += MaxAckDelay.Ticks;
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
        if (!TryOldest(space, out QuicSentPacket packet) || packet.Payload is null)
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
        ulong? oldest = TryOldest(space, out QuicSentPacket oldestPacket) ? oldestPacket.Number : null;
        foreach (QuicSentPacket packet in _flight[space])
        {
            if (packet.Pmtu || packet.Unreliable || packet.Number == oldest || !IsFinalStream(packet.Payload))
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
    private bool TryOldest(int space, out QuicSentPacket oldest)
    {
        foreach (QuicSentPacket packet in _flight[space])
        {
            if (packet.Pmtu)
            {
                continue;
            }

            oldest = packet;
            return true;
        }

        oldest = default;
        return false;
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
        QuicSentPacketRing flight = _flight[space];
        if (flight.Count == 0)
        {
            return;
        }

        ulong[]? rented = null;
        Span<ulong> starts = rangeCount <= QuicFrameReader.MaxAckRanges
            ? stackalloc ulong[QuicFrameReader.MaxAckRanges]
            : (rented = ArrayPool<ulong>.Shared.Rent(rangeCount * 2)).AsSpan(0, rangeCount);
        Span<ulong> ends = rented is null
            ? stackalloc ulong[QuicFrameReader.MaxAckRanges]
            : rented.AsSpan(rangeCount, rangeCount);
        try
        {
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

            // Ranges arrive newest first. Walking them from the last one up processes acknowledged packets in
            // ascending number order, matching the previous whole-flight scan.
            for (int i = rangeCount - 1; i >= 0; i--)
            {
                AcknowledgeRange(flight, starts[i], ends[i], ref acked);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<ulong>.Shared.Return(rented);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AcknowledgeRange(QuicSentPacketRing flight, ulong start, ulong end, ref AckedSummary acked)
    {
        if (flight.Count == 0 || start > end)
        {
            return;
        }

        ulong lo = start > flight.OldestNumber ? start : flight.OldestNumber;
        ulong hi = end < flight.NewestNumber ? end : flight.NewestNumber;
        if (lo > hi)
        {
            return;
        }

        ulong number = lo;
        while (true)
        {
            if (flight.TryRemove(number, out QuicSentPacket packet))
            {
                ProcessAcked(in packet, ref acked);
            }

            if (number == hi || flight.Count == 0)
            {
                break;
            }

            number++;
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
}
