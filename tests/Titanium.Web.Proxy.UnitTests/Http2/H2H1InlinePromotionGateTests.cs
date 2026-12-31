using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H2H1InlinePromotionGateTests
{
    private static H2H1InlinePromotionGate CreateGate(bool originIsHttp1 = true, Func<long>? clock = null,
        long ttl = H2H1InlinePromotionGate.DefaultPromotionTtlMicroseconds,
        long cooldown = H2H1InlinePromotionGate.DefaultRepromotionCooldownMicroseconds,
        int healthyToDemote = H2H1InlinePromotionGate.DefaultHealthyStreamsToDemote,
        int consecutiveSlow = H2H1InlinePromotionGate.DefaultConsecutiveSlowStreamsToPromote) =>
        new(originIsHttp1, promotionTtlMicroseconds: ttl, repromotionCooldownMicroseconds: cooldown,
            consecutiveSlowStreamsToPromote: consecutiveSlow, healthyStreamsToDemote: healthyToDemote,
            nowMicroseconds: clock);

    [TestMethod]
    public void NewGate_StartsUnpromoted()
    {
        var gate = CreateGate();

        Assert.IsTrue(gate.Eligible);
        Assert.IsFalse(gate.IsPromoted);
    }

    [TestMethod]
    public void ClientWindowStall_PromotesOnce()
    {
        var gate = CreateGate();

        Assert.IsTrue(gate.ObserveClientWindowStall(), "the first stall transitions the gate to promoted");
        Assert.IsTrue(gate.IsPromoted);
        Assert.IsFalse(gate.ObserveClientWindowStall(), "an already promoted gate does not report a second transition");
    }

    [TestMethod]
    public void ClientWriteLatency_PromotesOnlyOverThreshold()
    {
        var gate = CreateGate();

        Assert.IsFalse(gate.ObserveClientWriteLatency(
            H2H1InlinePromotionGate.DefaultClientWriteLatencyThresholdMicroseconds - 1));
        Assert.IsFalse(gate.IsPromoted, "write latency below the threshold is not a promotion signal");

        Assert.IsTrue(gate.ObserveClientWriteLatency(
            H2H1InlinePromotionGate.DefaultClientWriteLatencyThresholdMicroseconds));
        Assert.IsTrue(gate.IsPromoted, "write latency at or over the threshold promotes the gate");
    }

    [TestMethod]
    public void ConsecutiveSlowStreams_PromoteOnlyAfterThreshold()
    {
        var gate = CreateGate();
        var slow = H2H1InlinePromotionGate.DefaultSlowStreamThresholdMicroseconds;

        Assert.IsFalse(gate.ObserveStreamCompletion(slow));
        Assert.IsFalse(gate.IsPromoted, "one slow stream does not promote the gate");

        gate.ObserveStreamCompletion(0);
        gate.ObserveStreamCompletion(slow);
        Assert.IsFalse(gate.IsPromoted, "a healthy stream breaks the consecutive slow streak");

        Assert.IsTrue(gate.ObserveStreamCompletion(slow));
        Assert.IsTrue(gate.IsPromoted, "two consecutive slow streams promote the gate");
    }

    [TestMethod]
    public void HealthyStreak_DemotesWithCooldown()
    {
        long clock = 0;
        var gate = CreateGate(clock: () => clock, cooldown: 1_000, healthyToDemote: 2);

        Assert.IsTrue(gate.ObserveClientWindowStall());
        Assert.IsFalse(gate.ObserveStreamCompletion(0));
        Assert.IsTrue(gate.IsPromoted, "one healthy stream must not demote a promoted gate");
        gate.ObserveStreamCompletion(0);
        Assert.IsFalse(gate.IsPromoted, "the healthy streak demotes the gate");

        Assert.IsFalse(gate.ObserveClientWindowStall(), "the cooldown blocks immediate re-promotion");
        clock = 999;
        Assert.IsFalse(gate.ObserveClientWindowStall(), "re-promotion is still blocked inside the cooldown");
        clock = 1_000;
        Assert.IsTrue(gate.ObserveClientWindowStall(), "re-promotion works once the cooldown has elapsed");
        Assert.IsTrue(gate.IsPromoted);
    }

    [TestMethod]
    public void SlowStreamOnPromotedGate_RefreshesTtlAndDecaysWhenIdle()
    {
        long clock = 0;
        var gate = CreateGate(clock: () => clock, ttl: 1_000, cooldown: 0);
        var slow = H2H1InlinePromotionGate.DefaultSlowStreamThresholdMicroseconds;

        gate.ObserveClientWindowStall();
        clock = 800;
        gate.ObserveStreamCompletion(slow);
        clock = 1_000;
        Assert.IsTrue(gate.IsPromoted, "a slow stream on the promoted lane refreshes the TTL");

        clock = 1_800;
        Assert.IsFalse(gate.IsPromoted, "the gate decays to current once the TTL has elapsed with no slow signal");
    }

    [TestMethod]
    public void H2UpstreamGate_IsNeverPromoted()
    {
        var gate = CreateGate(originIsHttp1: false);
        var slow = H2H1InlinePromotionGate.DefaultSlowStreamThresholdMicroseconds;

        Assert.IsFalse(gate.ObserveClientWindowStall());
        Assert.IsFalse(gate.ObserveClientWriteLatency(1_000_000));
        Assert.IsFalse(gate.ObserveStreamCompletion(slow));
        Assert.IsFalse(gate.ObserveStreamCompletion(slow));
        Assert.IsFalse(gate.IsPromoted);
        Assert.IsFalse(H2H1InlinePromotionGate.Disabled.ObserveClientWindowStall());
        Assert.IsFalse(H2H1InlinePromotionGate.Disabled.IsPromoted);
    }

    [TestMethod]
    public void Constructor_RejectsInvalidThresholds()
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotionGate(true, promotionTtlMicroseconds: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotionGate(true, repromotionCooldownMicroseconds: -1));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotionGate(true, clientWriteLatencyThresholdMicroseconds: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotionGate(true, slowStreamThresholdMicroseconds: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotionGate(true, consecutiveSlowStreamsToPromote: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotionGate(true, healthyStreamsToDemote: 0));
    }
}
