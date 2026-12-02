using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.TestKit.Shared;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     The shared wait primitive is what the rest of the suite relies on to stop flaking, so its own
///     contract is tested: it must return as soon as the condition holds, and it must fail with a
///     message that says what was being waited for and what was observed.
/// </summary>
[TestClass]
public class WaitTests
{
    [TestMethod]
    [Timeout(15_000)]
    public async Task UntilAsync_ReturnsImmediatelyWhenAlreadyTrue()
    {
        var clock = Stopwatch.StartNew();
        await Wait.UntilAsync(() => true, "an already-true condition");
        clock.Stop();

        Assert.IsTrue(
            clock.Elapsed < TimeSpan.FromSeconds(1),
            $"an already-true condition must not wait (took {clock.Elapsed.TotalMilliseconds:0} ms)");
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task UntilAsync_ReturnsAsSoonAsTheConditionFlips()
    {
        var gate = 0;
        // Flip the condition from a background task shortly after we start waiting.
        using var timer = new Timer(_ => Volatile.Write(ref gate, 1), null, 50, Timeout.Infinite);
        var clock = Stopwatch.StartNew();
        await Wait.UntilAsync(
            () => Volatile.Read(ref gate) == 1,
            "the gate opens",
            timeout: TimeSpan.FromSeconds(5));
        clock.Stop();

        Assert.AreEqual(1, Volatile.Read(ref gate));
        Assert.IsTrue(
            clock.Elapsed < TimeSpan.FromSeconds(4),
            $"should wake on the condition, not run to the deadline (took {clock.Elapsed.TotalMilliseconds:0} ms)");
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task UntilAsync_TimesOutWithTheReasonAndObservedState()
    {
        var counter = 0;
        var ex = await Assert.ThrowsExceptionAsync<TimeoutException>(() =>
            Wait.UntilAsync(
                () => counter > 0,
                "the counter increments",
                () => $"counter={counter}",
                TimeSpan.FromMilliseconds(120)));

        // The message must name what was awaited, so a red CI run is diagnosable without a rerun.
        StringAssert.Contains(ex.Message, "the counter increments", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "counter=0", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "condition", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(15_000)]
    public void Until_TimesOutWithTheReason()
    {
        var ex = Assert.ThrowsException<TimeoutException>(() =>
            Wait.Until(() => false, "something that never happens", timeout: TimeSpan.FromMilliseconds(80)));

        StringAssert.Contains(ex.Message, "something that never happens", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task UntilAsync_SurvivesAThrowingDescribe()
    {
        // A broken diagnostics lambda must not replace the timeout with an unrelated exception.
        var ex = await Assert.ThrowsExceptionAsync<TimeoutException>(() =>
            Wait.UntilAsync(
                () => false,
                "the condition",
                () => throw new InvalidOperationException("describe blew up"),
                TimeSpan.FromMilliseconds(80)));

        StringAssert.Contains(ex.Message, "the condition", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, "describe blew up", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task UntilAsync_AwaitableOverloadWaitsForAnAsyncCondition()
    {
        var attempts = 0;
        await Wait.UntilAsync(
            () => Task.FromResult(Interlocked.Increment(ref attempts) >= 3),
            "an async condition that is true on the third probe",
            timeout: TimeSpan.FromSeconds(5));

        Assert.IsTrue(attempts >= 3, $"expected at least 3 probes, saw {attempts}");
    }
}
