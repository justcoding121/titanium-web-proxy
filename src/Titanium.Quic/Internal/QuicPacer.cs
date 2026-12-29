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
/// rate to derive), on a path whose minimum round trip is under <see cref="LanRoundTripFloor" /> (loopback and a
/// local link answer inside the timer's own granularity, so a pacing delay there is pure overhead; the smoothed
/// round trip rises with machine load but the minimum describes the path), and while the window is at or below
/// twice the minimum (a window that narrow is already a handshake-sized flight and pacing it would only
/// serialize the packets that reopen it).
/// </para>
/// </summary>
internal sealed class QuicPacer
{
    /// <summary>
    /// A minimum round trip below this is a loopback or local-link path. The connection loop resolves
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

    private const double CapacityBytes = BurstPackets * (double)QuicNewReno.MaxDatagramSize;

    // A window of one or two datagrams would derive a rate under one datagram per round trip and stall the
    // connection on the bucket instead of the window. The floor keeps the rate at least one datagram.
    private const double MinimumRateBytesPerSecond = QuicNewReno.MaxDatagramSize;

    /// <summary>Congestion window, its minimum, and slow-start state that decide the pacing rate.</summary>
    internal readonly struct Window
    {
        internal readonly long CongestionWindow;
        internal readonly long MinimumWindow;
        internal readonly bool SlowStart;

        internal Window(long congestionWindow, long minimumWindow, bool slowStart)
        {
            CongestionWindow = congestionWindow;
            MinimumWindow = minimumWindow;
            SlowStart = slowStart;
        }
    }

    private double _tokens = CapacityBytes;

    private DateTimeOffset? _lastRefill;

    private DateTimeOffset? _nextSend;

    /// <summary>True once a refill has run, so <see cref="OnSent" /> knows the bucket is live.</summary>
    private bool _active;

    /// <summary>True from a refusal until the next refill: the time in between was spent waiting for this bucket.</summary>
    private bool _held;

    /// <summary>When a packet the bucket refused may be sent, or <see langword="null" /> when nothing is paced out.</summary>
    internal DateTimeOffset? NextSend => _nextSend;

    /// <summary>
    /// Drops the refusal deadline. A connection with nothing staged is not waiting on tokens, and a deadline left over
    /// from the last refusal would only wake an empty drain.
    /// </summary>
    internal void ClearPending() => _nextSend = null;

    /// <summary>Bytes the bucket currently holds. Test hook.</summary>
    internal double Tokens => _tokens;

    /// <summary>
    /// True when a path, a window, and a round-trip sample make pacing meaningful. False is the whole bypass
    /// set: no sample yet, a minimum round trip under the LAN floor, or a window that is no wider than two
    /// minimum windows. The smoothed round trip is the rate's denominator; the minimum decides whether the path is local.
    /// </summary>
    internal static bool Required(TimeSpan smoothedRoundTrip, TimeSpan minRoundTrip, bool haveSample,
        long congestionWindow, long minimumWindow) =>
        haveSample
        && minRoundTrip >= LanRoundTripFloor
        && congestionWindow > 2 * minimumWindow;

    /// <summary>
    /// Refills the bucket to <paramref name="now" /> and reports whether <paramref name="bytes" /> may go now.
    /// A refusal records the time the deficit clears in <see cref="NextSend" />; the connection loop wakes on it.
    /// The rate uses <paramref name="smoothedRoundTrip" />; <paramref name="minRoundTrip" /> decides whether the path is local.
    /// </summary>
    internal bool Allows(DateTimeOffset now, int bytes, TimeSpan smoothedRoundTrip, TimeSpan minRoundTrip,
        bool haveSample, in Window window)
    {
        if (bytes <= 0)
        {
            return true;
        }

        if (!Required(smoothedRoundTrip, minRoundTrip, haveSample, window.CongestionWindow, window.MinimumWindow))
        {
            Bypass(now);
            return true;
        }

        var rate = Rate(smoothedRoundTrip, window.CongestionWindow, window.SlowStart);
        Refill(now, rate, window.CongestionWindow);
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
        _held = true;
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
        _held = false;
        _active = false;
        _lastRefill = now;
        if (_tokens < CapacityBytes)
        {
            // Time spent unpaced is time the path was carrying packets, so the bucket opens full again.
            _tokens = CapacityBytes;
        }
    }

    private void Refill(DateTimeOffset now, double rate, long congestionWindow)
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

        // The burst limit is for idle time. A connection the bucket held back keeps what it earned while it waited, up to
        // half a window: a busy machine wakes it late, and cutting that credit would make every late wake-up lower the rate.
        double capacity = _held ? Math.Max(CapacityBytes, congestionWindow / 2.0) : CapacityBytes;
        _held = false;
        _tokens += (now - last).TotalSeconds * rate;
        if (_tokens > capacity)
        {
            _tokens = capacity;
        }

        _lastRefill = now;
    }

    private static double Rate(TimeSpan smoothedRoundTrip, long congestionWindow, bool slowStart)
    {
        // Required compares the minimum round trip, which UpdateRtt never lets above the smoothed one, so an accepted
        // path has a positive smoothed round trip. Guard a directly-passed zero so the rate can never divide by zero.
        var seconds = smoothedRoundTrip.TotalSeconds;
        if (seconds <= 0)
        {
            return MinimumRateBytesPerSecond;
        }

        var gain = slowStart ? SlowStartGain : CongestionAvoidanceGain;
        var rate = gain * congestionWindow / seconds;
        return rate > MinimumRateBytesPerSecond ? rate : MinimumRateBytesPerSecond;
    }
}
