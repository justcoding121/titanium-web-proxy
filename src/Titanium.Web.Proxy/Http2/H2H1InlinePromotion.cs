using System;
using System.Diagnostics;
using System.Threading;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Which origin path a single H2-to-H1.x connection is served on.
/// </summary>
internal enum H2H1InlinePromotionPath
{
    /// <summary>The connection is served on the current fast path.</summary>
    Current = 0,

    /// <summary>The connection is promoted to the inline origin-pool path.</summary>
    Inline = 1
}

/// <summary>
///     Connection-level promotion state between the current H2-to-H1.x fast path and the inline origin-pool
///     path. Every new connection starts on <see cref="H2H1InlinePromotionPath.Current" />. It is promoted only
///     after client-side write backpressure (an H2 flow-control window stall or an async socket write latency
///     over the threshold) or a streak of slow stream completions, and hysteresis keeps the connection from
///     flapping back and forth. An H2 origin target is never promoted, and a connection that is promoted does
///     not demote on a single healthy stream nor re-promote until the cooldown has elapsed.
/// </summary>
internal sealed class H2H1InlinePromotion
{
    internal const long DefaultClientWriteLatencyThresholdMicroseconds = 1_500;
    internal const long DefaultSlowStreamThresholdMicroseconds = 20_000;
    internal const int DefaultConsecutiveSlowStreamsToPromote = 2;
    internal const int DefaultHealthyStreamsToDemote = 4;
    internal const long DefaultRepromotionCooldownMicroseconds = 2_000_000;

    /// <summary>Shared never-promoted state, used where the lane is not an H1.x origin target.</summary>
    internal static readonly H2H1InlinePromotion Disabled = new(originIsHttp1: false);

    private readonly bool eligible;
    private readonly long clientWriteLatencyThresholdMicroseconds;
    private readonly long slowStreamThresholdMicroseconds;
    private readonly int consecutiveSlowStreamsToPromote;
    private readonly int healthyStreamsToDemote;
    private readonly long repromotionCooldownMicroseconds;
    private readonly Func<long> nowMicroseconds;
    private int promoted;
    private int slowStreak;
    private int healthyStreak;
    private long lastDemotionMicroseconds = long.MinValue;

    internal H2H1InlinePromotion(
        bool originIsHttp1,
        long clientWriteLatencyThresholdMicroseconds = DefaultClientWriteLatencyThresholdMicroseconds,
        long slowStreamThresholdMicroseconds = DefaultSlowStreamThresholdMicroseconds,
        int consecutiveSlowStreamsToPromote = DefaultConsecutiveSlowStreamsToPromote,
        int healthyStreamsToDemote = DefaultHealthyStreamsToDemote,
        long repromotionCooldownMicroseconds = DefaultRepromotionCooldownMicroseconds,
        Func<long>? nowMicroseconds = null)
    {
        if (clientWriteLatencyThresholdMicroseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(clientWriteLatencyThresholdMicroseconds));
        if (slowStreamThresholdMicroseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(slowStreamThresholdMicroseconds));
        if (consecutiveSlowStreamsToPromote <= 0)
            throw new ArgumentOutOfRangeException(nameof(consecutiveSlowStreamsToPromote));
        if (healthyStreamsToDemote <= 0)
            throw new ArgumentOutOfRangeException(nameof(healthyStreamsToDemote));
        if (repromotionCooldownMicroseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(repromotionCooldownMicroseconds));

        eligible = originIsHttp1;
        this.clientWriteLatencyThresholdMicroseconds = clientWriteLatencyThresholdMicroseconds;
        this.slowStreamThresholdMicroseconds = slowStreamThresholdMicroseconds;
        this.consecutiveSlowStreamsToPromote = consecutiveSlowStreamsToPromote;
        this.healthyStreamsToDemote = healthyStreamsToDemote;
        this.repromotionCooldownMicroseconds = repromotionCooldownMicroseconds;
        this.nowMicroseconds = nowMicroseconds ?? ReadNowMicroseconds;
    }

    /// <summary>
    ///     True when the resolved origin lane targets HTTP/1.x: a cleartext origin, or a re-encrypting origin
    ///     whose upstream policy explicitly resolves HTTP/1.1 with protocol translation allowed. H2 upstreams
    ///     (including HTTP/2 preference or coupled auto mode) are never an inline promotion target.
    /// </summary>
    internal static bool OriginIsHttp1Lane(bool forwardCleartext, UpstreamHttpProtocol upstreamProtocol,
        bool allowHttpProtocolTranslation) =>
        forwardCleartext
        || (upstreamProtocol == UpstreamHttpProtocol.Http11 && allowHttpProtocolTranslation);

    internal bool Eligible => eligible;

    internal H2H1InlinePromotionPath Path => Volatile.Read(ref promoted) == 0
        ? H2H1InlinePromotionPath.Current
        : H2H1InlinePromotionPath.Inline;

    /// <summary>Cached single-load check the current fast path reads once per stream.</summary>
    internal bool IsPromoted => Volatile.Read(ref promoted) != 0;

    /// <summary>Records an H2 flow-control window stall on the client leg; backpressure promotes at once.</summary>
    internal void ObserveClientWindowStall()
    {
        if (!eligible || IsPromoted)
            return;
        Promote();
    }

    /// <summary>Records an async client socket write latency; over-threshold latency promotes at once.</summary>
    internal void ObserveClientWriteLatency(long elapsedMicroseconds)
    {
        if (!eligible || IsPromoted || elapsedMicroseconds < clientWriteLatencyThresholdMicroseconds)
            return;
        Promote();
    }

    /// <summary>
    ///     Records one completed stream with its elapsed time. Consecutive slow completions promote a connection
    ///     on the current path; on a promoted connection a healthy streak demotes it, while a slow stream resets
    ///     that healthy streak so a struggling connection is not demoted.
    /// </summary>
    internal void ObserveStreamCompletion(long elapsedMicroseconds)
    {
        if (!eligible)
            return;

        if (IsPromoted)
        {
            if (elapsedMicroseconds >= slowStreamThresholdMicroseconds)
            {
                Interlocked.Exchange(ref healthyStreak, 0);
                return;
            }

            if (Interlocked.Increment(ref healthyStreak) >= healthyStreamsToDemote)
                Demote();
            return;
        }

        if (elapsedMicroseconds < slowStreamThresholdMicroseconds)
        {
            Interlocked.Exchange(ref slowStreak, 0);
            return;
        }

        if (Interlocked.Increment(ref slowStreak) >= consecutiveSlowStreamsToPromote)
            Promote();
    }

    private void Promote()
    {
        if (lastDemotionMicroseconds != long.MinValue
            && nowMicroseconds() - lastDemotionMicroseconds < repromotionCooldownMicroseconds)
        {
            return;
        }

        Interlocked.Exchange(ref slowStreak, 0);
        Interlocked.Exchange(ref healthyStreak, 0);
        Volatile.Write(ref promoted, 1);
    }

    private void Demote()
    {
        Interlocked.Exchange(ref slowStreak, 0);
        Interlocked.Exchange(ref healthyStreak, 0);
        lastDemotionMicroseconds = nowMicroseconds();
        Volatile.Write(ref promoted, 0);
    }

    private static long ReadNowMicroseconds() =>
        (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
}
