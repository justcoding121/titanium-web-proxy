using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.TestKit.Shared;

/// <summary>
///     The one place a test should wait for a background effect to become observable.
/// </summary>
/// <remarks>
///     <para>
///         Almost every flake in this suite has the same shape: the test asserts on a signal that a
///         background task, timer, socket or process sets shortly after the call under test returns.
///         Hand-written <c>while (requests == 0 &amp;&amp; clock &lt; deadline) await Task.Delay(1);</c>
///         loops look equivalent to polling but differ in ways that produce intermittent reds:
///     </para>
///     <list type="bullet">
///         <item>
///             They poll one signal and assert on a different one. A single product update often
///             publishes several signals, one after another (for example a counter then a histogram).
///             Waiting for the first and asserting the second races the gap between them. This is
///             exactly the bug that failed <c>LiteRequest_IsCountedOnce_AndTheActiveGaugeReturns</c>
///             with <c>Expected:&lt;1&gt; Actual:&lt;0&gt;</c> on both attempt and retry.
///         </item>
///         <item>
///             Their timeout is a wall-clock constant. A loaded CI runner takes longer than a
///             developer machine to schedule the continuation, so the same test is green locally
///             and red under <c>integration (2)</c>.
///         </item>
///         <item>
///             When they do fail they report nothing useful: no value seen, no deadline, no hint
///             that the condition never became true rather than the assertion being wrong.
///         </item>
///     </list>
///     <para>
///         <see cref="Until" /> fixes all three. It polls a single predicate that should express
///         everything the subsequent asserts need, backs off instead of spinning, and on timeout
///         throws with the elapsed time and every condition that was still false. Use
///         <see cref="UntilAsync" /> from <c>async</c> tests and <see cref="Until" /> from sync
///         ones. Prefer one combined predicate over several sequential waits: combine the signals
///         with <c>&amp;&amp;</c> inside the predicate.
///     </para>
///     <para>
///         Do not use this to wait for something that should have happened before the call
///         returned. If an operation is specified to be synchronous, waiting hides the regression
///         the test exists to catch; assert immediately instead.
///     </para>
/// </remarks>
public static class Wait
{
    /// <summary>
    ///     Generous enough for a heavily loaded CI runner, short enough that a genuinely stuck
    ///     test fails well inside the 300 s per-test timeout and names the condition.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>First retry delay. Kept tiny so fast conditions still settle quickly.</summary>
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(1);

    /// <summary>Retry delay ceiling, so a slow condition does not burn a core polling.</summary>
    private static readonly TimeSpan MaxInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Blocks until <paramref name="condition" /> is true, then returns.</summary>
    /// <param name="condition">Everything the following asserts depend on.</param>
    /// <param name="because">What is being waited for, used in the failure message.</param>
    /// <param name="describe">
    ///     Optional dump of the current state, called only on failure so a red run explains itself.
    /// </param>
    /// <param name="timeout">Defaults to <see cref="DefaultTimeout" />.</param>
    /// <param name="caller">Filled in by the compiler; do not pass.</param>
    /// <exception cref="TimeoutException">The condition was still false at the deadline.</exception>
    public static void Until(
        Func<bool> condition,
        string because,
        Func<string>? describe = null,
        TimeSpan? timeout = null,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? caller = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? DefaultTimeout;
        var clock = Stopwatch.StartNew();
        var interval = MinInterval;
        while (true)
        {
            if (condition())
                return;
            if (clock.Elapsed >= limit)
                throw Timeout(because, caller, describe, limit);
            Thread.Sleep(interval);
            interval = NextInterval(interval);
        }
    }

    /// <summary>Async twin of <see cref="Until" />; preferred inside <c>async</c> tests.</summary>
    public static async Task UntilAsync(
        Func<bool> condition,
        string because,
        Func<string>? describe = null,
        TimeSpan? timeout = null,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? caller = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? DefaultTimeout;
        var clock = Stopwatch.StartNew();
        var interval = MinInterval;
        while (true)
        {
            if (condition())
                return;
            if (clock.Elapsed >= limit)
                throw Timeout(because, caller, describe, limit);
            await Task.Delay(interval).ConfigureAwait(false);
            interval = NextInterval(interval);
        }
    }

    /// <summary>
    ///     Async twin of <see cref="Until" /> for a condition that is itself asynchronous, such as
    ///     a process or socket probe.
    /// </summary>
    public static async Task UntilAsync(
        Func<Task<bool>> condition,
        string because,
        Func<string>? describe = null,
        TimeSpan? timeout = null,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? caller = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? DefaultTimeout;
        var clock = Stopwatch.StartNew();
        var interval = MinInterval;
        while (true)
        {
            if (await condition().ConfigureAwait(false))
                return;
            if (clock.Elapsed >= limit)
                throw Timeout(because, caller, describe, limit);
            await Task.Delay(interval).ConfigureAwait(false);
            interval = NextInterval(interval);
        }
    }

    private static TimeSpan NextInterval(TimeSpan current)
    {
        var doubled = TimeSpan.FromTicks(current.Ticks * 2);
        return doubled > MaxInterval ? MaxInterval : doubled;
    }

    private static TimeoutException Timeout(string because, string? caller, Func<string>? describe, TimeSpan limit)
    {
        var message =
            $"Waited {limit.TotalSeconds:0.###}s for: {because}." +
            $"{Environment.NewLine}  condition: {caller ?? "<unknown>"}" +
            $"{Environment.NewLine}  The condition never became true. Either the product stopped producing it," +
            $" or the timeout is too short for this machine - check which before raising the timeout.";
        if (describe is not null)
        {
            string detail;
            try
            {
                detail = describe();
            }
            catch (Exception ex)
            {
                detail = $"<describe() threw {ex.GetType().Name}: {ex.Message}>";
            }
            message += $"{Environment.NewLine}  observed: {detail}";
        }
        return new TimeoutException(message);
    }
}
