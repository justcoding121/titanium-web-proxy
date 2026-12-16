using System;

namespace Titanium.Quic;

/// <summary>
/// RFC 9002 section 7.7 send pacing as one token bucket over bytes. The bucket drains at
/// <c>gain * congestion_window / smoothed_rtt</c> and holds one burst, so a window's worth of
/// packets leave spread over one round trip instead of as one queue-building burst.
/// <para>
/// The bucket is a pair of numbers, refilled from the caller's clock; nothing here allocates, keeps a
/// timer, or reads the clock itself.
/// </para>
/// <para>
/// Pacing is switched off wherever it can only cost time: before the first round-trip sample (there is no
/// rate to derive), on a path under <see cref="LanRoundTripFloor" /> (loopback and a local link answer inside
/// the timer's own granularity, so a pacing delay there is pure overhead), and while the window is at or below
/// twice the minimum (a window that narrow is already a handshake-sized flight and pacing it would only
/// serialize the packets that reopen it).
/// </para>
/// </summary>
internal sealed class QuicPacer
{
    /// <summary>
    /// A smoothed round trip at or below this is a loopback or local-link path. The connection loop resolves
    /// timeouts to <see cref="QuicLossRecovery.Granularity" />, so a pacing delay below that is not observable
    /// as a delay at all — it only turns one send into two wakeups.
    /// </summary>
    internal static readonly TimeSpan LanRoundTripFloor = TimeSpan.FromMilliseconds(2);

    /// <summary>Slow-start gain. A window that is opening should still leave as fast as the path takes it.</summary>
    internal const double SlowStartGain = 2.0;

    /// <summary>Congestion-avoidance gain from RFC 9002 section 7.7.</summary>
    internal const double CongestionAvoidanceGain = 1.25;

    /// <summary>One burst of full-size datagrams, the allowance a bucket may accumulate while it is idle.</summary>
    internal const int BurstPackets = 10;

    /// <summary>
    /// The burst allowed for one smoothed round trip after a loss. A loss means the path is dropping, and a sender that
    /// keeps offering a ten-datagram burst into it only deepens the queue the loss came from; a two-datagram burst leaves
    /// room for the retransmission and for the probe that reopens the window without refilling the same queue.
    /// </summary>
    internal const int LossRecoveryBurstPackets = 2;

    private const double CapacityBytes = BurstPackets * (double)QuicNewReno.MaxDatagramSize;

    private const double LossCapacityBytes = LossRecoveryBurstPackets * (double)QuicNewReno.MaxDatagramSize;

    // A window of one or two datagrams would derive a rate under one datagram per round trip and stall the
    // connection on the bucket instead of the window. The floor keeps the rate at least one datagram.
    private const double MinimumRateBytesPerSecond = QuicNewReno.MaxDatagramSize;

    private double _tokens = CapacityBytes;

    private DateTimeOffset? _lastRefill;

    private DateTimeOffset? _nextSend;

    /// <summary>
    /// The moment the loss-recovery burst runs out, or <see langword="null" /> when the bucket is at its steady burst.
    /// </summary>
    private DateTimeOffset? _lossBurstUntil;

    /// <summary>True once a refill has run, so <see cref="OnSent" /> knows the bucket is live.</summary>
    private bool _active;

    /// <summary>When a packet the bucket refused may be sent, or <see langword="null" /> when nothing is paced out.</summary>
    internal DateTimeOffset? NextSend => _nextSend;

    /// <summary>
    /// Drops the refusal deadline. A connection with nothing staged is not waiting on tokens, and a deadline left over
    /// from the last refusal would only wake an empty drain.
    /// </summary>
    internal void ClearPending() => _nextSend = null;

    /// <summary>
    /// Narrows the burst for one smoothed round trip after a packet is declared lost. The bucket keeps its rate, so the
    /// same window still leaves over the same round trip; only the part that could leave at once is cut from ten
    /// datagrams to two. Without this a loss on a shallow-queue path is followed by the same burst that caused it.
    /// </summary>
    internal void NoteLoss(DateTimeOffset now, TimeSpan smoothedRoundTrip)
    {
        DateTimeOffset until = now + (smoothedRoundTrip > TimeSpan.Zero ? smoothedRoundTrip : QuicLossRecovery.Granularity);
        if (_lossBurstUntil is DateTimeOffset held && held > until)
        {
            until = held;
        }

        _lossBurstUntil = until;
        if (_tokens > LossCapacityBytes)
        {
            _tokens = LossCapacityBytes;
        }
    }

    /// <summary>True while the loss-recovery burst is in force. Test hook.</summary>
    internal bool LossBurstActive(DateTimeOffset now) => _lossBurstUntil is DateTimeOffset until && now < until;

    /// <summary>The burst cap in bytes at <paramref name="now"/>: two datagrams after a loss, ten otherwise.</summary>
    private double Capacity(DateTimeOffset now) => LossBurstActive(now) ? LossCapacityBytes : CapacityBytes;

    /// <summary>Bytes the bucket currently holds. Test hook.</summary>
    internal double Tokens => _tokens;

    /// <summary>
    /// True when a path, a window, and a round-trip sample make pacing meaningful. False is the whole bypass
    /// set: no sample yet, a LAN-grade round trip, or a window that is no wider than two minimum windows.
    /// </summary>
    internal static bool Required(TimeSpan smoothedRoundTrip, bool haveSample, long congestionWindow,
        long minimumWindow) =>
        haveSample
        && smoothedRoundTrip >= LanRoundTripFloor
        && congestionWindow > 2 * minimumWindow;

    /// <summary>
    /// Refills the bucket to <paramref name="now" /> and reports whether <paramref name="bytes" /> may go now.
    /// A refusal records the time the deficit clears in <see cref="NextSend" />; the connection loop wakes on it.
    /// </summary>
    internal bool Allows(DateTimeOffset now, int bytes, TimeSpan smoothedRoundTrip, bool haveSample,
        long congestionWindow, long minimumWindow, bool slowStart)
    {
        if (bytes <= 0)
        {
            return true;
        }

        if (!Required(smoothedRoundTrip, haveSample, congestionWindow, minimumWindow))
        {
            Bypass(now);
            return true;
        }

        var rate = Rate(smoothedRoundTrip, congestionWindow, slowStart);
        Refill(now, rate);
        if (_tokens >= bytes)
        {
            _nextSend = null;
            return true;
        }

        // The deficit is at most one datagram: the caller checks before adding, so the bucket never goes far
        // negative and this delay stays a fraction of a round trip rather than a full one.
        var delay = TimeSpan.FromSeconds((bytes - _tokens) / rate);
        if (delay < QuicLossRecovery.Granularity)
        {
            // Below the loop's own resolution the wait would be spent on a wakeup that observes nothing.
            _nextSend = null;
            return true;
        }

        _nextSend = now + delay;
        return false;
    }

    /// <summary>
    /// Takes <paramref name="bytes" /> out of the bucket for a packet that just left. Called from the send
    /// path, which is the only place that knows a packet really went out.
    /// </summary>
    internal void OnSent(int bytes, DateTimeOffset sent)
    {
        if (!_active || bytes <= 0)
        {
            return;
        }

        // A retransmit reports the time it was sealed, which can be behind the last refill.
        if (_lastRefill is DateTimeOffset last && sent > last)
        {
            _lastRefill = sent;
        }

        _tokens -= bytes;
        if (_tokens < 0)
        {
            // One packet of debt at most; the next refill repays it before anything else may leave.
            _tokens = -CapacityBytes < _tokens ? _tokens : -CapacityBytes;
        }
    }

    private void Bypass(DateTimeOffset now)
    {
        _nextSend = null;
        _active = false;
        _lastRefill = now;
        if (_tokens < CapacityBytes)
        {
            // Time spent unpaced is time the path was carrying packets, so the bucket opens full again.
            _tokens = CapacityBytes;
        }
    }

    private void Refill(DateTimeOffset now, double rate)
    {
        if (_lastRefill is not DateTimeOffset last)
        {
            _lastRefill = now;
            _active = true;
            return;
        }

        _active = true;
        if (now <= last)
        {
            return;
        }

        double capacity = Capacity(now);
        _tokens += (now - last).TotalSeconds * rate;
        if (_tokens > capacity)
        {
            _tokens = capacity;
        }

        _lastRefill = now;
    }

    private static double Rate(TimeSpan smoothedRoundTrip, long congestionWindow, bool slowStart)
    {
        // Only reached once Required has accepted the path, so the round trip is at least LanRoundTripFloor.
        var seconds = smoothedRoundTrip.TotalSeconds;
        var gain = slowStart ? SlowStartGain : CongestionAvoidanceGain;
        var rate = gain * congestionWindow / seconds;
        return rate > MinimumRateBytesPerSecond ? rate : MinimumRateBytesPerSecond;
    }
}
