using System;
using System.Diagnostics;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Connection-level promotion gate shared across the H2-to-H1.x connections of one listener. A listener
///     starts unpromoted; client-side write backpressure or a streak of slow stream completions promotes the gate,
///     and later connections are admitted into the inline origin-pool path at handshake while it is promoted.
///     Hysteresis keeps it from flapping: a healthy streak demotes it, a cooldown blocks immediate re-promotion,
///     and promotion decays after <see cref="promotionTtlMicroseconds" /> with no fresh slow signal. H2 origin
///     targets are never eligible. The gate is lightweight: a short lock around the counters, with no allocation
///     on the fast path.
/// </summary>
internal sealed class H2H1InlinePromotionGate
{
    internal const long DefaultPromotionTtlMicroseconds = 10_000_000;
    internal const long DefaultRepromotionCooldownMicroseconds = 2_000_000;
    internal const long DefaultClientWriteLatencyThresholdMicroseconds =
        H2H1InlinePromotion.DefaultClientWriteLatencyThresholdMicroseconds;
    internal const long DefaultSlowStreamThresholdMicroseconds =
        H2H1InlinePromotion.DefaultSlowStreamThresholdMicroseconds;
    internal const int DefaultConsecutiveSlowStreamsToPromote =
        H2H1InlinePromotion.DefaultConsecutiveSlowStreamsToPromote;
    internal const int DefaultHealthyStreamsToDemote = H2H1InlinePromotion.DefaultHealthyStreamsToDemote;

    /// <summary>Shared never-promoted gate, used where the lane is not an H1.x origin target.</summary>
    internal static readonly H2H1InlinePromotionGate Disabled = new(originIsHttp1: false);

    private readonly object sync = new();
    private readonly bool eligible;
    private readonly long promotionTtlMicroseconds;
    private readonly long repromotionCooldownMicroseconds;
    private readonly long clientWriteLatencyThresholdMicroseconds;
    private readonly long slowStreamThresholdMicroseconds;
    private readonly int consecutiveSlowStreamsToPromote;
    private readonly int healthyStreamsToDemote;
    private readonly Func<long> nowMicroseconds;
    private bool promoted;
    private int slowStreak;
    private int healthyStreak;
    private long lastSignalMicroseconds;
    private long lastDemotionMicroseconds = long.MinValue;

    internal H2H1InlinePromotionGate(
        bool originIsHttp1,
        long promotionTtlMicroseconds = DefaultPromotionTtlMicroseconds,
        long repromotionCooldownMicroseconds = DefaultRepromotionCooldownMicroseconds,
        long clientWriteLatencyThresholdMicroseconds = DefaultClientWriteLatencyThresholdMicroseconds,
        long slowStreamThresholdMicroseconds = DefaultSlowStreamThresholdMicroseconds,
        int consecutiveSlowStreamsToPromote = DefaultConsecutiveSlowStreamsToPromote,
        int healthyStreamsToDemote = DefaultHealthyStreamsToDemote,
        Func<long>? nowMicroseconds = null)
    {
        if (promotionTtlMicroseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(promotionTtlMicroseconds));
        if (repromotionCooldownMicroseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(repromotionCooldownMicroseconds));
        if (clientWriteLatencyThresholdMicroseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(clientWriteLatencyThresholdMicroseconds));
        if (slowStreamThresholdMicroseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(slowStreamThresholdMicroseconds));
        if (consecutiveSlowStreamsToPromote <= 0)
            throw new ArgumentOutOfRangeException(nameof(consecutiveSlowStreamsToPromote));
        if (healthyStreamsToDemote <= 0)
            throw new ArgumentOutOfRangeException(nameof(healthyStreamsToDemote));

        eligible = originIsHttp1;
        this.promotionTtlMicroseconds = promotionTtlMicroseconds;
        this.repromotionCooldownMicroseconds = repromotionCooldownMicroseconds;
        this.clientWriteLatencyThresholdMicroseconds = clientWriteLatencyThresholdMicroseconds;
        this.slowStreamThresholdMicroseconds = slowStreamThresholdMicroseconds;
        this.consecutiveSlowStreamsToPromote = consecutiveSlowStreamsToPromote;
        this.healthyStreamsToDemote = healthyStreamsToDemote;
        this.nowMicroseconds = nowMicroseconds ?? ReadNowMicroseconds;
    }

    internal bool Eligible => eligible;

    internal bool IsPromoted
    {
        get
        {
            if (!eligible)
                return false;
            lock (sync)
            {
                ExpireLocked(nowMicroseconds());
                return promoted;
            }
        }
    }

    /// <summary>
    ///     Records an H2 flow-control window stall on a client leg. Returns true on the transition into the
    ///     promoted state, so the caller starts the inline reactor once.
    /// </summary>
    internal bool ObserveClientWindowStall()
    {
        if (!eligible)
            return false;
        lock (sync)
        {
            var now = nowMicroseconds();
            ExpireLocked(now);
            return PromoteLocked(now);
        }
    }

    /// <summary>Records an async client socket write latency; over-threshold latency promotes at once.</summary>
    internal bool ObserveClientWriteLatency(long elapsedMicroseconds)
    {
        if (!eligible || elapsedMicroseconds < clientWriteLatencyThresholdMicroseconds)
            return false;
        lock (sync)
        {
            var now = nowMicroseconds();
            ExpireLocked(now);
            return PromoteLocked(now);
        }
    }

    /// <summary>
    ///     Records one completed stream with its elapsed time. Consecutive slow completions promote the gate; on a
    ///     promoted gate a slow stream refreshes the TTL, while a healthy streak demotes it.
    /// </summary>
    internal bool ObserveStreamCompletion(long elapsedMicroseconds)
    {
        if (!eligible)
            return false;
        lock (sync)
        {
            var now = nowMicroseconds();
            ExpireLocked(now);
            if (promoted)
            {
                if (elapsedMicroseconds >= slowStreamThresholdMicroseconds)
                {
                    healthyStreak = 0;
                    lastSignalMicroseconds = now;
                    return false;
                }

                if (++healthyStreak >= healthyStreamsToDemote)
                    DemoteLocked(now);
                return false;
            }

            if (elapsedMicroseconds < slowStreamThresholdMicroseconds)
            {
                slowStreak = 0;
                return false;
            }

            if (++slowStreak >= consecutiveSlowStreamsToPromote)
                return PromoteLocked(now);
            return false;
        }
    }

    private void ExpireLocked(long now)
    {
        if (promoted && now - lastSignalMicroseconds >= promotionTtlMicroseconds)
            DemoteLocked(now);
    }

    private bool PromoteLocked(long now)
    {
        if (promoted)
        {
            lastSignalMicroseconds = now;
            return false;
        }

        if (lastDemotionMicroseconds != long.MinValue
            && now - lastDemotionMicroseconds < repromotionCooldownMicroseconds)
        {
            return false;
        }

        slowStreak = 0;
        healthyStreak = 0;
        promoted = true;
        lastSignalMicroseconds = now;
        return true;
    }

    private void DemoteLocked(long now)
    {
        slowStreak = 0;
        healthyStreak = 0;
        lastDemotionMicroseconds = now;
        promoted = false;
    }

    private static long ReadNowMicroseconds() =>
        (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
}
