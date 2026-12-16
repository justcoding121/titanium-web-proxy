using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// RFC 9002 section 7.7 send pacing. The bucket spreads one window over a round trip so a lossy path is not handed a
/// whole window it can drop at once, and it stands down wherever a pacing delay would only cost time: before the first
/// round-trip sample, on a loopback-grade path, and at a handshake-sized window.
/// </summary>
[TestClass]
public sealed class QuicPacerTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const long Minimum = 2400;

    private const int Datagram = QuicNewReno.MaxDatagramSize;

    private static readonly TimeSpan WanRoundTrip = TimeSpan.FromMilliseconds(200);

    // A window wide enough that pacing is required: anything above 2 * Minimum.
    private const long WideWindow = 60 * Datagram;

    [TestMethod]
    public void PacingIsNotRequiredBeforeASampleOnALanPathOrAtAHandshakeWindow()
    {
        Assert.IsFalse(QuicPacer.Required(WanRoundTrip, haveSample: false, WideWindow, Minimum),
            "no round-trip sample yet means there is no rate to derive");
        Assert.IsFalse(QuicPacer.Required(TimeSpan.FromMilliseconds(1), haveSample: true, WideWindow, Minimum),
            "a loopback or local-link round trip is under the floor pacing would waste a timer on");
        Assert.IsFalse(QuicPacer.Required(TimeSpan.Zero, haveSample: true, WideWindow, Minimum));
        Assert.IsTrue(QuicPacer.Required(QuicPacer.LanRoundTripFloor, haveSample: true, WideWindow, Minimum),
            "the floor itself is a path a pacing delay can be observed on, so pacing applies from there up");
        Assert.IsFalse(QuicPacer.Required(WanRoundTrip, haveSample: true, 2 * Minimum, Minimum),
            "a window of two datagrams is a handshake flight; pacing it would only serialize the packets that reopen it");
        Assert.IsFalse(QuicPacer.Required(WanRoundTrip, haveSample: true, Minimum, Minimum));
        Assert.IsTrue(QuicPacer.Required(WanRoundTrip, haveSample: true, (2 * Minimum) + 1, Minimum),
            "one byte past two minimum windows is already a flight pacing can spread");
        Assert.IsTrue(QuicPacer.Required(WanRoundTrip, haveSample: true, WideWindow, Minimum),
            "a wide window over a wide-area round trip is exactly the case pacing exists for");
    }

    [TestMethod]
    public void TheLanBypassSendsWithoutSpendingTokens()
    {
        var pacer = new QuicPacer();
        var now = Now;

        // The bucket starts full, so the burst allowance leaves on the first pass and the bypass keeps it that way.
        for (int packet = 0; packet < QuicPacer.BurstPackets * 4; packet++)
        {
            Assert.IsTrue(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: false, WideWindow, Minimum, slowStart: true),
                "packet " + packet + " must leave before the first round-trip sample");
        }

        Assert.IsNull(pacer.NextSend, "an unpaced packet never publishes a deadline");
        Assert.AreEqual(QuicPacer.BurstPackets * (double)Datagram, pacer.Tokens, 1e-6,
            "time spent unpaced leaves the bucket full for the first paced pass");
    }

    [TestMethod]
    public void ASlowStartBurstIsSpentAndThenHeldUntilTheBucketRefills()
    {
        var pacer = new QuicPacer();
        var now = Now;

        // One burst leaves at once: the allowance is what a paced sender may put on the wire before it waits.
        for (int packet = 0; packet < QuicPacer.BurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: true),
                "packet " + packet + " of the opening burst");
            pacer.OnSent(Datagram, now);
        }

        Assert.IsFalse(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: true),
            "the eleventh packet has no token and must wait");
        Assert.IsNotNull(pacer.NextSend, "a withheld packet publishes the time its tokens return");
        Assert.IsTrue(pacer.NextSend > now, "the deadline is in the future");

        // A slow start runs at gain 2.0, so the deficit of one datagram refills in less than half a round trip.
        var wait = pacer.NextSend!.Value - now;
        var expected = TimeSpan.FromSeconds(Datagram / (QuicPacer.SlowStartGain * WideWindow / WanRoundTrip.TotalSeconds));
        Assert.IsTrue(wait <= expected + TimeSpan.FromMilliseconds(1),
            "a slow-start wait of " + wait.TotalMilliseconds + " ms must not exceed the gain-2.0 deficit " + expected.TotalMilliseconds + " ms");
        Assert.IsTrue(wait >= TimeSpan.FromMilliseconds(1), "a wait below the loop's own resolution is not a wait");

        Assert.IsTrue(
            pacer.Allows(pacer.NextSend!.Value, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: true),
            "the packet leaves as soon as the published deadline arrives");
        Assert.IsNull(pacer.NextSend, "a packet that left clears the deadline");
    }

    [TestMethod]
    public void CongestionAvoidanceWaitsLongerThanASlowStartForTheSameDeficit()
    {
        var slowStartWait = DeficitWait(slowStart: true);
        var avoidanceWait = DeficitWait(slowStart: false);

        // Gain 1.25 against 2.0 is a ratio of 1.6 on the same window and round trip.
        var ratio = avoidanceWait.TotalMilliseconds / slowStartWait.TotalMilliseconds;
        Assert.AreEqual(QuicPacer.SlowStartGain / QuicPacer.CongestionAvoidanceGain, ratio, 0.1,
            "congestion avoidance probes at the RFC's 1.25 gain, a slow start opens at 2.0");
        Assert.IsTrue(avoidanceWait > slowStartWait);
    }

    [TestMethod]
    public void TheBucketRefillsAtTheRateAndNeverExceedsOneBurst()
    {
        var pacer = new QuicPacer();
        var now = Now;

        for (int packet = 0; packet < QuicPacer.BurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
            pacer.OnSent(Datagram, now);
        }

        Assert.IsFalse(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));

        // A whole round trip of idle time refills the bucket, and it stops at the burst allowance rather than banking more.
        var later = now + WanRoundTrip * 8;
        Assert.IsTrue(pacer.Allows(later, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
        Assert.AreEqual(QuicPacer.BurstPackets * (double)Datagram, pacer.Tokens, 1.0,
            "a long idle refills to one burst and no further");
    }

    [TestMethod]
    public void ABypassedPathOpensTheBucketAgain()
    {
        var pacer = new QuicPacer();
        var now = Now;

        for (int packet = 0; packet < QuicPacer.BurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
            pacer.OnSent(Datagram, now);
        }

        Assert.IsFalse(pacer.Allows(now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));

        // A path that drops to a LAN-grade round trip stands pacing down, and the bucket is full when it comes back.
        Assert.IsTrue(pacer.Allows(now, Datagram, TimeSpan.FromMilliseconds(1), haveSample: true, WideWindow, Minimum, slowStart: false));
        Assert.IsNull(pacer.NextSend);
        Assert.AreEqual(QuicPacer.BurstPackets * (double)Datagram, pacer.Tokens, 1e-6);
    }

    [TestMethod]
    public void ClearPendingDropsADeadlineThatNoLongerApplies()
    {
        var pacer = new QuicPacer();
        for (int packet = 0; packet < QuicPacer.BurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
            pacer.OnSent(Datagram, Now);
        }

        Assert.IsFalse(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
        Assert.IsNotNull(pacer.NextSend);
        pacer.ClearPending();
        Assert.IsNull(pacer.NextSend, "a drain states its own verdict; a stale deadline would wake an empty pass");
    }

    [TestMethod]
    public void AZeroLengthPacketIsNeverHeld()
    {
        var pacer = new QuicPacer();
        Assert.IsTrue(pacer.Allows(Now, 0, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
        Assert.IsNull(pacer.NextSend);
    }

    [TestMethod]
    public void ALossNarrowsTheBurstForOneRoundTripAndThenRestoresIt()
    {
        var pacer = new QuicPacer();

        // The bucket opens full, so the first pass may spend the steady burst of ten datagrams.
        Assert.AreEqual(QuicPacer.BurstPackets * (double)Datagram, pacer.Tokens, 1e-6);
        Assert.IsFalse(pacer.LossBurstActive(Now));

        pacer.NoteLoss(Now, WanRoundTrip);
        Assert.IsTrue(pacer.LossBurstActive(Now), "the loss burst is in force from the moment the loss is declared");
        Assert.AreEqual(QuicPacer.LossRecoveryBurstPackets * (double)Datagram, pacer.Tokens, 1e-6,
            "a loss cuts the ready allowance from ten datagrams to two");

        // The rate is unchanged, so the window still leaves over one round trip; only the part that may leave at once is cut.
        int sent = 0;
        for (int packet = 0; packet < QuicPacer.LossRecoveryBurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
            pacer.OnSent(Datagram, Now);
            sent++;
        }

        Assert.IsFalse(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false),
            "the loss burst holds after two datagrams instead of ten: " + sent);

        // The next round trip restores the steady burst, and the refill can bank up to it again.
        DateTimeOffset later = Now + WanRoundTrip + TimeSpan.FromMilliseconds(1);
        Assert.IsFalse(pacer.LossBurstActive(later));
        Assert.IsTrue(pacer.Allows(later, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
        Assert.IsTrue(pacer.LossBurstActive(Now), "restoring the burst does not rewrite the earlier deadline");
    }

    [TestMethod]
    public void ASlowerRoundTripExtendsTheNarrowedBurstAndAFasterOneDoesNotShortenIt()
    {
        var pacer = new QuicPacer();
        pacer.NoteLoss(Now, WanRoundTrip);
        DateTimeOffset end = Now + WanRoundTrip;

        // A second loss inside the window keeps the later deadline, so two losses in a row do not let the burst open early.
        pacer.NoteLoss(Now + TimeSpan.FromMilliseconds(50), WanRoundTrip);
        Assert.IsTrue(pacer.LossBurstActive(end + TimeSpan.FromMilliseconds(49)));
        Assert.IsFalse(pacer.LossBurstActive(end + TimeSpan.FromMilliseconds(51)));

        // A faster round trip after that cannot pull the deadline back in.
        pacer.NoteLoss(Now + TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(pacer.LossBurstActive(end + TimeSpan.FromMilliseconds(49)));

        // A zero round trip still holds the burst for one timer granularity rather than expiring at once.
        var instant = new QuicPacer();
        instant.NoteLoss(Now, TimeSpan.Zero);
        Assert.IsTrue(instant.LossBurstActive(Now));
        Assert.IsFalse(instant.LossBurstActive(Now + QuicLossRecovery.Granularity + TimeSpan.FromTicks(1)));
    }

    [TestMethod]
    public void ADebtIsRepaidBeforeTheNextPacketLeaves()
    {
        var pacer = new QuicPacer();

        // The callers check before they spend, so the bucket never runs far negative. A single oversized send is still
        // capped, and the debt it leaves is repaid by the next refill rather than growing without bound.
        for (int packet = 0; packet < QuicPacer.BurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false));
            pacer.OnSent(Datagram, Now);
        }

        pacer.OnSent(Datagram * 40, Now);
        Assert.IsTrue(pacer.Tokens >= -(QuicPacer.BurstPackets * (double)Datagram), "a debt is bounded by one burst");
        Assert.IsFalse(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart: false),
            "a connection in debt sends nothing until the bucket catches up");
    }

    private static TimeSpan DeficitWait(bool slowStart)
    {
        var pacer = new QuicPacer();
        for (int packet = 0; packet < QuicPacer.BurstPackets; packet++)
        {
            Assert.IsTrue(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart));
            pacer.OnSent(Datagram, Now);
        }

        Assert.IsFalse(pacer.Allows(Now, Datagram, WanRoundTrip, haveSample: true, WideWindow, Minimum, slowStart));
        return pacer.NextSend!.Value - Now;
    }
}
