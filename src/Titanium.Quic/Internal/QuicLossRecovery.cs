using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

internal readonly struct QuicRetransmit
{
    internal QuicPacketKind Kind { get; init; }

    internal byte[] Payload { get; init; }

    /// <summary>Bytes of <see cref="Payload"/> that belong to the packet. A pooled buffer is longer than its payload.</summary>
    internal int Length { get; init; }

    /// <summary>
    /// True when <see cref="Payload"/> is a slab copy the flight no longer names, so it may go back to the pool once the
    /// retransmission has sealed it. A declared-lost packet leaves the flight before its copy is listed, so nothing else
    /// refers to the buffer; a probe copies the payload of a packet that is still in flight and must not release it here,
    /// because the acknowledgement that later removes that packet is what returns the copy.
    /// </summary>
    internal bool ReleaseAfterSeal { get; init; }
}

/// <summary>
/// Retransmission copies of 1-RTT payloads. A copy comes from the connection's own buffer slab when the packet is staged and goes
/// back (cleared over the used prefix, because it holds plaintext) when the packet is acknowledged or never sent.
/// A copy that a lost packet or a probe hands to the retransmit list is not returned; the garbage collector takes it.
/// </summary>
internal static class QuicPayloadCopies
{
    internal static byte[] Copy(QuicBufferCache buffers, ReadOnlySpan<byte> payload, bool pool, out bool pooled)
    {
        if (!pool || payload.IsEmpty)
        {
            pooled = false;
            return payload.ToArray();
        }

        byte[] rented = buffers.Rent(payload.Length);
        payload.CopyTo(rented);
        pooled = true;
        return rented;
    }

    internal static void Release(QuicBufferCache buffers, byte[]? copy, int length, bool pooled)
    {
        if (!pooled || copy is null)
        {
            return;
        }

        System.Security.Cryptography.CryptographicOperations.ZeroMemory(copy.AsSpan(0, length));
        buffers.Return(copy);
    }
}

/// <summary>
/// RFC 9002 loss detection on one clock. The caller supplies time and sends the payloads this class returns.
/// </summary>
internal sealed class QuicLossRecovery
{
    internal static readonly TimeSpan InitialRtt = TimeSpan.FromMilliseconds(333);

    internal static readonly TimeSpan Granularity = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The <c>max_ack_delay</c> this endpoint advertises, and the value a probe timeout is widened by until the peer's own
    /// transport parameter is known. 25 ms is the RFC 9000 default and a ceiling for a peer that says nothing.
    /// </summary>
    internal static readonly TimeSpan MaxAckDelay = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Lost packets a persistent-congestion window must hold (RFC 9002 section 7.6.2 asks for two ack-eliciting packets
    /// separated by more than the persistent period; three is the stricter count this endpoint requires so that a short
    /// reordering burst on a lossy link cannot collapse the window).
    /// </summary>
    internal const int PersistentCongestionLostPackets = 3;

    private readonly ICongestionController _controller;

    /// <summary>
    /// The peer's <c>max_ack_delay</c>, in this endpoint's clock. Every probe timeout and the persistent-congestion period
    /// are widened by the delay the peer is allowed to hold an acknowledgement, so a peer that advertises 2 ms is probed
    /// sooner than one that advertises 25 ms. A value the peer did not send stays at <see cref="MaxAckDelay"/>.
    /// </summary>
    internal TimeSpan PeerMaxAckDelay { get; set; } = MaxAckDelay;

    // The connection's buffer slab. A released payload copy goes back here rather than to the shared pool.
    private readonly QuicBufferCache _buffers;

    private readonly QuicNumberRanges[] _sent = [new(), new(), new(), new()];

    private readonly List<Flight>[] _flight = [[], [], [], []];

    private readonly List<DateTimeOffset> _ackedSendTimes = [];

    // Scratch lists for one acknowledgement. The loss detector is driven by one caller at a time, and none of these is
    // held across a call, so each is cleared and reused instead of allocated (with a growing array) for every ACK.
    private readonly List<Flight> _newlyAcked = [];

    private readonly List<Flight> _lostScratch = [];

    private readonly List<Flight> _congestionScratch = [];

    private readonly DateTimeOffset?[] _lossTime = new DateTimeOffset?[4];

    private readonly DateTimeOffset?[] _lastAckEliciting = new DateTimeOffset?[4];

    private readonly ulong?[] _largestAcked = new ulong?[4];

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

    /// <summary>True once an acknowledgement has produced a round-trip sample. Send pacing has no rate before that.</summary>
    internal bool HasRoundTripSample => _hasSample;

    internal long CongestionWindow => _controller.CongestionWindow;

    internal long BytesInFlight => _controller.BytesInFlight;

    internal TimeSpan CurrentProbeTimeout() => PtoPeriod(HandshakeConfirmed);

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
        internal readonly int PayloadLength;
        internal readonly bool Pooled;

        internal readonly bool Unreliable;

        internal SentTail(bool pmtu, int payloadLength, bool pooled, bool unreliable = false)
        {
            Pmtu = pmtu;
            PayloadLength = payloadLength;
            Pooled = pooled;
            Unreliable = unreliable;
        }

        internal static SentTail Plain => new(false, -1, false);
    }

    internal void OnPacketSent(QuicPacketKind kind, ulong number, int bytes, DateTimeOffset sent, byte[] payload, bool pmtu = false)
        => OnPacketSent(kind, number, bytes, sent, payload, new SentTail(pmtu, -1, false));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void OnPacketSent(QuicPacketKind kind, ulong number, int bytes, DateTimeOffset sent, byte[] payload, SentTail tail)
    {
        bool pmtu = tail.Pmtu;
        int payloadLength = tail.PayloadLength;
        bool pooled = tail.Pooled;
        bool unreliable = tail.Unreliable;
        int space = Space(kind);
        _sent[space].Add(number);
        int length = payloadLength < 0 ? payload.Length : payloadLength;
        if (bytes == 0)
        {
            QuicPayloadCopies.Release(_buffers, payload, length, pooled);
            return;
        }

        _flight[space].Add(new Flight
        {
            Number = number,
            Sent = sent,
            Bytes = bytes,
            Kind = kind,
            Payload = payload,
            PayloadLength = length,
            Pooled = pooled,
            Pmtu = pmtu,
            Unreliable = unreliable,
        });
        if (!pmtu)
        {
            _lastAckEliciting[space] = sent;
            _controller.OnSent(bytes);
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

        Pending.Clear();
        List<Flight> newly = _newlyAcked;
        newly.Clear();
        RemoveAcked(space, largest, ranges, rangeCount, newly);
        if (newly.Count == 0)
        {
            Arm(now);
            return true;
        }

        // RemoveAcked walks the flight forward. The flight is already in packet-number order, so newly is too.
        if (newly[^1].Number == largest)
        {
            _latest = now - newly[^1].Sent;
            UpdateRtt(ackDelay, now);
        }

        foreach (Flight packet in newly)
        {
            ReleasePayload(in packet);
            if (packet.Pmtu)
            {
                AckedPmtu.Add(packet.Number);
                continue;
            }

            _ackedSendTimes.Add(packet.Sent);
            _controller.OnAcked(packet.Bytes, packet.Sent, now, grow);
        }

        DeclareLost(space, now);
        PruneAckedSendTimes();
        newly.Clear();
        _ptoCount = 0;
        Arm(now);
        return true;
    }

    // The send times of acknowledged packets are read only by the persistent-congestion check, which asks whether an
    // acknowledged packet was sent between the earliest and the latest of the packets just declared lost. Those packets are in
    // flight now or are sent later, so no send time older than the oldest packet still in flight can ever fall between them.
    // Without this trim the list grew by one entry per acknowledged packet for the life of the connection. The scan over the
    // packets in flight is paid once the list passes AckedSendTimesLimit, not on every acknowledgement (a first version that
    // scanned from 32 entries read +1.7% on bulk time).
    private const int AckedSendTimesLimit = 256;

    private void PruneAckedSendTimes()
    {
        if (_ackedSendTimes.Count <= AckedSendTimesLimit)
        {
            return;
        }

        DateTimeOffset? oldest = null;
        for (int space = 0; space < _flight.Length; space++)
        {
            List<Flight> flight = _flight[space];
            for (int i = 0; i < flight.Count; i++)
            {
                if (oldest is null || flight[i].Sent < oldest)
                {
                    oldest = flight[i].Sent;
                }
            }
        }

        if (oldest is not DateTimeOffset floor)
        {
            _ackedSendTimes.Clear();
            return;
        }

        int kept = 0;
        for (int i = 0; i < _ackedSendTimes.Count; i++)
        {
            if (_ackedSendTimes[i] >= floor)
            {
                _ackedSendTimes[kept++] = _ackedSendTimes[i];
            }
        }

        _ackedSendTimes.RemoveRange(kept, _ackedSendTimes.Count - kept);
    }

    /// <summary>
    /// Returns an acknowledged packet's payload copy to the pool. A copy that the retransmit list still names stays out of the pool:
    /// a list from an earlier timeout or loss is replayed by the next acknowledgement that clears nothing.
    /// </summary>
    private void ReleasePayload(in Flight packet)
    {
        if (!packet.Pooled)
        {
            return;
        }

        for (int i = 0; i < Pending.Count; i++)
        {
            if (ReferenceEquals(Pending[i].Payload, packet.Payload))
            {
                return;
            }
        }

        QuicPayloadCopies.Release(_buffers, packet.Payload, packet.PayloadLength, pooled: true);
    }

    internal bool DatagramProbePending { get; set; }

    internal void OnTimeout(DateTimeOffset now)
    {
        Pending.Clear();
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
            else
            {
                Pending.Add(new QuicRetransmit { Kind = packet.Kind, Payload = packet.Payload, Length = packet.PayloadLength });
            }

            AddFinalFrame(probe);
            _lastAckEliciting[probe] = now;
        }

        _ptoCount++;
        Arm(now);
    }

    internal List<QuicRetransmit> Pending { get; } = [];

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
        Pending.Clear();
        if (_largestAcked[space] is not ulong largest)
        {
            return;
        }

        TimeSpan delay = LossDelay();
        List<Flight> lost = _lostScratch;
        DateTimeOffset? next = CollectLost(space, largest, now, now - delay, delay, lost);
        _lossTime[space] = next;
        if (lost.Count == 0)
        {
            return;
        }

        PublishLost(lost, now);
    }

    private DateTimeOffset? CollectLost(int space, ulong largest, DateTimeOffset now, DateTimeOffset lostBefore, TimeSpan delay, List<Flight> lost)
    {
        DateTimeOffset? next = null;
        lost.Clear();
        // A packet three numbers behind the largest acknowledgement is declared lost once it has also been in flight for
        // half the loss delay. Waiting the whole delay there turns an early reordering into a full round trip of a stall,
        // and declaring it on the count alone declares a packet that a reordered ACK was about to cover.
        DateTimeOffset reorderBefore = now - TimeSpan.FromTicks(delay.Ticks / 2);
        List<Flight> flight = _flight[space];
        int write = 0;
        for (int read = 0; read < flight.Count; read++)
        {
            Flight packet = flight[read];
            if (MarkLost(packet, largest, lostBefore, reorderBefore, delay, ref next))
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

        if (write < flight.Count)
        {
            flight.RemoveRange(write, flight.Count - write);
        }

        return next;
    }

    private static bool MarkLost(Flight packet, ulong largest, DateTimeOffset lostBefore, DateTimeOffset reorderBefore, TimeSpan delay, ref DateTimeOffset? next)
    {
        if (packet.Number > largest)
        {
            return false;
        }

        if (packet.Sent <= lostBefore)
        {
            // RFC 9002 section 6.1.1: a packet older than the loss delay behind the largest acknowledgement is lost.
            return true;
        }

        // Reorder-aware count threshold: three or more later packets acknowledged, and the packet itself out of flight
        // for at least half the loss delay.
        bool enoughLater = largest >= packet.Number + 3;
        if (enoughLater && packet.Sent <= reorderBefore)
        {
            return true;
        }

        // The earliest moment this packet can still be declared lost: the half delay while the count threshold already
        // holds, otherwise the full delay.
        long wait = enoughLater ? delay.Ticks / 2 : delay.Ticks;
        DateTimeOffset due = packet.Sent + TimeSpan.FromTicks(wait);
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
                QuicPayloadCopies.Release(_buffers, packet.Payload, packet.PayloadLength, packet.Pooled);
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
                    Length = packet.PayloadLength,
                    ReleaseAfterSeal = packet.Pooled,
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

        if (count < PersistentCongestionLostPackets)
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

        for (int i = 0; i < _ackedSendTimes.Count; i++)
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
        long pto = _smoothed.Ticks + Math.Max(4 * _rttvar.Ticks, Granularity.Ticks) + AcknowledgmentDelay.Ticks;
        return TimeSpan.FromTicks(pto * 3);
    }

    /// <summary>
    /// The delay a peer may hold an acknowledgement before this endpoint considers it late: its own <c>max_ack_delay</c>
    /// until the peer's transport parameter arrives, then the peer's value.
    /// </summary>
    private TimeSpan AcknowledgmentDelay => PeerMaxAckDelay;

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

        if (HandshakeConfirmed && ackDelay > AcknowledgmentDelay)
        {
            ackDelay = AcknowledgmentDelay;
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
        if (EarliestLoss() is int)
        {
            DateTimeOffset? soonest = null;
            for (int i = 0; i < _lossTime.Length; i++)
            {
                if (_lossTime[i] is DateTimeOffset due && (soonest is null || due < soonest))
                {
                    soonest = due;
                }
            }

            Timeout = soonest;
            return;
        }

        Timeout = EarliestPto();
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
            duration += AcknowledgmentDelay.Ticks;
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

    internal bool TryOldestPayload(int space, out QuicPacketKind kind, out byte[] payload, out int length)
    {
        if (Oldest(space) is not Flight packet || packet.PayloadLength == 0)
        {
            kind = default;
            payload = [];
            length = 0;
            return false;
        }

        kind = packet.Kind;
        payload = packet.Payload;
        length = packet.PayloadLength;
        return true;
    }

    private void AddFinalFrame(int space)
    {
        // A keepalive sent after the file becomes the newest packet. The final frame sits
        // in the middle of the flight and would otherwise wait there until the peer gives up.
        ulong? oldest = Oldest(space)?.Number;
        foreach (Flight packet in _flight[space])
        {
            if (packet.Pmtu || packet.Unreliable || packet.Number == oldest || !IsFinalStream(packet.Payload, packet.PayloadLength))
            {
                continue;
            }

            Pending.Add(new QuicRetransmit { Kind = packet.Kind, Payload = packet.Payload, Length = packet.PayloadLength });
            return;
        }
    }

    private static bool IsFinalStream(byte[] payload, int length) =>
        length > 0 && (payload[0] & 0xF8) == 0x08 && (payload[0] & 0x01) != 0;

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
    private void RemoveAcked(int space, ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount, List<Flight> newly)
    {
        List<Flight> flight = _flight[space];
        if (flight.Count == 0)
        {
            return;
        }

        ulong firstStart = largest - ranges[0].Length;
        if (rangeCount == 1)
        {
            // Common case: single contiguous ACK range [firstStart..largest]. Two comparisons per flight packet, zero allocation.
            int write = 0;
            for (int read = 0; read < flight.Count; read++)
            {
                Flight packet = flight[read];
                if (packet.Number >= firstStart && packet.Number <= largest)
                {
                    newly.Add(packet);
                    continue;
                }

                if (write != read)
                {
                    flight[write] = packet;
                }

                write++;
            }

            if (write < flight.Count)
            {
                flight.RemoveRange(write, flight.Count - write);
            }

            return;
        }

        ulong smallest = firstStart;
        for (int i = 1; i < rangeCount; i++)
        {
            ulong rangeEnd = smallest - ranges[i].Gap - 2;
            smallest = rangeEnd - ranges[i].Length;
        }

        CompactAcked(flight, largest, firstStart, smallest, ranges, rangeCount, newly);
    }

    // One forward pass. Survivors stay in packet-number order and acknowledged packets are appended in that same order.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CompactAcked(
        List<Flight> flight,
        ulong largest,
        ulong firstStart,
        ulong smallest,
        ReadOnlySpan<QuicAckRange> ranges,
        int rangeCount,
        List<Flight> newly)
    {
        int write = 0;
        for (int read = 0; read < flight.Count; read++)
        {
            Flight packet = flight[read];
            ulong number = packet.Number;
            bool acked = number <= largest
                && number >= smallest
                && (number >= firstStart || Covers(firstStart, ranges, rangeCount, number));
            if (acked)
            {
                newly.Add(packet);
                continue;
            }

            if (write != read)
            {
                flight[write] = packet;
            }

            write++;
        }

        if (write < flight.Count)
        {
            flight.RemoveRange(write, flight.Count - write);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool Covers(ulong firstStart, ReadOnlySpan<QuicAckRange> ranges, int rangeCount, ulong number)
    {
        ulong smallest = firstStart;
        for (int i = 1; i < rangeCount; i++)
        {
            ulong rangeEnd = smallest - ranges[i].Gap - 2;
            if (number > rangeEnd)
            {
                // ACK ranges are strictly descending, so once number exceeds rangeEnd no later range can cover it.
                return false;
            }

            ulong rangeStart = rangeEnd - ranges[i].Length;
            if (number >= rangeStart)
            {
                return true;
            }

            smallest = rangeStart;
        }

        return false;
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

        internal byte[] Payload;

        internal int PayloadLength;

        internal bool Pooled;

        internal bool Pmtu;

        internal bool Unreliable;
    }
}
