using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCubicTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ALossKeepsSeventyPercentOfTheWindow()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(8400, cubic.CongestionWindow);
        Assert.AreEqual(8400, cubic.SlowStartThresholdBytes);

        var reno = new QuicNewReno();
        reno.OnSent(12000);
        reno.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.IsTrue(cubic.CongestionWindow > reno.CongestionWindow);
    }

    [TestMethod]
    public void TheWindowGrowsTowardTheRememberedSize()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        DateTimeOffset ack = Now + TimeSpan.FromSeconds(2);
        cubic.OnAcked(1200, ack - TimeSpan.FromMilliseconds(10), ack, grow: true);
        Assert.AreEqual(8914, cubic.CongestionWindow);
        DateTimeOffset again = ack + TimeSpan.FromSeconds(1);
        cubic.OnAcked(1200, again - TimeSpan.FromMilliseconds(50), again, grow: true);
        Assert.AreEqual(9406, cubic.CongestionWindow);
    }

    [TestMethod]
    public void PersistentCongestionUsesTheMinimumWindow()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: true);
        Assert.AreEqual(cubic.MinimumWindow, cubic.CongestionWindow);
        DateTimeOffset after = Now + TimeSpan.FromMilliseconds(5);
        cubic.OnAcked(1200, after, after, grow: true);
        Assert.AreEqual(cubic.MinimumWindow + 1200, cubic.CongestionWindow);
        cubic.OnDiscarded(20000);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(cubic.MinimumWindow + 1200, cubic.CongestionWindow);
    }

    [TestMethod]
    public void SlowStartGrowsAndASecondLossInRecoveryDoesNot()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(1000);
        cubic.OnAcked(1000, Now, Now, grow: true);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(13000, cubic.CongestionWindow);
        cubic.OnAcked(50, Now, Now, grow: false);
        Assert.AreEqual(13000, cubic.CongestionWindow);

        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(9100, cubic.CongestionWindow);
        cubic.OnLost(100, Now, Now + TimeSpan.FromMilliseconds(1), persistentCongestion: false);
        Assert.AreEqual(9100, cubic.CongestionWindow);
        cubic.OnAcked(100, Now, Now + TimeSpan.FromMilliseconds(1), grow: true);
        Assert.AreEqual(9100, cubic.CongestionWindow);
        cubic.OnLost(100000, Now, Now + TimeSpan.FromMilliseconds(2), persistentCongestion: false);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(9100, cubic.CongestionWindow);
    }

    [TestMethod]
    public void ALossAfterTheFlightDrainsReducesTheWindowAndNotTheFlight()
    {
        // RFC 9438 section 4.6 applies the multiplicative decrease to the congestion window. Loss detection is deferred: the
        // acknowledgements that reveal a long-lost packet arrive first and drain the flight, so a decrease computed from the
        // bytes still in flight collapsed the window and the threshold to the two-segment minimum after one lost packet.
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        Grow(ref cubic, 24000);
        Grow(ref cubic, 16000);
        Assert.AreEqual(64000, cubic.CongestionWindow, "the window reached 64 KiB on the lossless path");
        Assert.AreEqual(0, cubic.BytesInFlight, "every byte was acknowledged, so the flight is empty");

        // One datagram is still in flight when the earlier loss is declared. Its 1200 B are all that a flight-based decrease
        // would have had to work with.
        cubic.OnSent(1200);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);

        Assert.AreEqual(44800, cubic.CongestionWindow, "beta 0.7 of the 64 KiB window, not of the 1200 B left in flight");
        Assert.AreEqual(44800, cubic.SlowStartThresholdBytes, "the threshold follows the window");
        Assert.AreEqual(64000, cubic.WindowMaxBytes, "w_max is the window the loss reduced");
        Assert.AreNotEqual(cubic.MinimumWindow, cubic.CongestionWindow, "a single deferred loss must not collapse the window");
        Assert.IsTrue(cubic.CongestionWindow > 18 * cubic.MinimumWindow);
        Assert.IsFalse(cubic.InSlowStart, "the window at the threshold is congestion avoidance again");
    }

    [TestMethod]
    public void TheRememberedWindowFollowsTheWindowEachLossReduces()
    {
        // Fast convergence is deliberately off: a connection is one flow, so nothing else is competing for the path and the
        // remembered window is exactly the window the reduction started from (RFC 9438 section 4.6). Fast convergence would
        // have remembered 0.85 of it and given the window back more slowly than the path allows.
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        Grow(ref cubic, 24000);
        Assert.AreEqual(48000, cubic.CongestionWindow);

        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(33600, cubic.CongestionWindow, "beta 0.7 of 48 KiB");
        Assert.AreEqual(48000, cubic.WindowMaxBytes);

        DateTimeOffset later = Now + TimeSpan.FromSeconds(1);
        cubic.OnSent(48000);
        cubic.OnLost(48000, later, later, persistentCongestion: false);
        Assert.AreEqual(23520, cubic.CongestionWindow, "beta 0.7 of 33.6 KiB");
        Assert.AreEqual(33600, cubic.WindowMaxBytes, "the second loss remembers the smaller window it reduced");
        Assert.IsTrue(cubic.SlowStartThresholdBytes > cubic.MinimumWindow, "a loss from a real window never lands on the floor");
    }

    [TestMethod]
    public void ACollapsedWindowStillFloorsAtTwoSegmentsAndKeepsTheThreshold()
    {
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        Grow(ref cubic, 24000);
        Grow(ref cubic, 16000);
        cubic.OnSent(1200);

        // RFC 9002 section 7.6 drops the window to two segments on persistent congestion, and the threshold keeps the
        // multiplicative-decrease value so slow start re-probes from the floor.
        cubic.OnLost(1200, Now, Now, persistentCongestion: true);
        Assert.AreEqual(cubic.MinimumWindow, cubic.CongestionWindow);
        Assert.AreEqual(44800, cubic.SlowStartThresholdBytes);
        Assert.IsTrue(cubic.InSlowStart, "the collapsed window grows in slow start again");

        // A loss from the floor cannot reduce it further, and the threshold floors with it.
        DateTimeOffset later = Now + TimeSpan.FromSeconds(1);
        cubic.OnSent(2400);
        cubic.OnLost(2400, later, later, persistentCongestion: false);
        Assert.AreEqual(cubic.MinimumWindow, cubic.CongestionWindow);
        Assert.AreEqual(cubic.MinimumWindow, cubic.SlowStartThresholdBytes);
        Assert.IsTrue(cubic.CongestionWindow >= 2 * QuicNewReno.MaxDatagramSize);
    }

    [TestMethod]
    public void ASecondLossInsideTheSameRecoveryEpochReducesNothingAgain()
    {
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        cubic.OnSent(12000);
        DateTimeOffset first = Now + TimeSpan.FromSeconds(1);
        cubic.OnLost(1200, first, first, persistentCongestion: false);
        Assert.AreEqual(16800, cubic.CongestionWindow, "beta 0.7 of the 24 KiB window");

        // Both packets were sent before the recovery started, so this loss is part of the same congestion event.
        cubic.OnLost(1200, first - TimeSpan.FromMilliseconds(1), first + TimeSpan.FromMilliseconds(1), persistentCongestion: false);
        cubic.OnLost(1200, first, first + TimeSpan.FromMilliseconds(2), persistentCongestion: false);
        Assert.AreEqual(16800, cubic.CongestionWindow, "one congestion event, one decrease");
        Assert.AreEqual(16800, cubic.SlowStartThresholdBytes);
    }

    private static void Grow(ref QuicCubic cubic, int bytes)
    {
        cubic.OnSent(bytes);
        cubic.OnAcked(bytes, Now, Now, grow: true);
    }

    [TestMethod]
    public void WindowGrowthAfterALossMatchesAFreshComputationOfK()
    {
        AssertGrowthMatchesFreshK(secondLoss: false);
    }

    [TestMethod]
    public void WindowGrowthAfterASecondLossMatchesAFreshComputationOfK()
    {
        AssertGrowthMatchesFreshK(secondLoss: true);
    }

    private static void AssertGrowthMatchesFreshK(bool secondLoss)
    {
        var cubic = new QuicCubic();
        var reference = new FreshKCubic();
        StepSent(cubic, reference, 12000);
        DateTimeOffset lostAt = Now;
        StepLost(cubic, reference, 1200, lostAt, lostAt);

        DateTimeOffset ackAt = lostAt + TimeSpan.FromSeconds(2);
        for (int i = 0; i < 4; i++)
        {
            StepSent(cubic, reference, 1200);
            DateTimeOffset sent = ackAt - TimeSpan.FromMilliseconds(20);
            StepAcked(cubic, reference, 1200, sent, ackAt);
            Assert.AreEqual(reference.CongestionWindow, cubic.CongestionWindow, "window after ack " + i + " in the first epoch");
            ackAt += TimeSpan.FromSeconds(1);
        }

        if (!secondLoss)
        {
            return;
        }

        StepSent(cubic, reference, 8000);
        DateTimeOffset secondLost = ackAt;
        StepLost(cubic, reference, 1200, secondLost, secondLost);
        Assert.AreEqual(reference.CongestionWindow, cubic.CongestionWindow, "window immediately after the second loss");

        DateTimeOffset secondAck = secondLost + TimeSpan.FromSeconds(2);
        for (int i = 0; i < 4; i++)
        {
            StepSent(cubic, reference, 1200);
            DateTimeOffset sent = secondAck - TimeSpan.FromMilliseconds(30);
            StepAcked(cubic, reference, 1200, sent, secondAck);
            Assert.AreEqual(reference.CongestionWindow, cubic.CongestionWindow, "window after ack " + i + " in the second epoch");
            secondAck += TimeSpan.FromSeconds(1);
        }
    }

    private static void StepSent(QuicCubic cubic, FreshKCubic reference, int bytes)
    {
        cubic.OnSent(bytes);
        reference.OnSent(bytes);
    }

    private static void StepLost(QuicCubic cubic, FreshKCubic reference, int bytes, DateTimeOffset sent, DateTimeOffset now)
    {
        cubic.OnLost(bytes, sent, now, persistentCongestion: false);
        reference.OnLost(bytes, sent, now);
    }

    private static void StepAcked(QuicCubic cubic, FreshKCubic reference, int bytes, DateTimeOffset sent, DateTimeOffset now)
    {
        cubic.OnAcked(bytes, sent, now, grow: true);
        reference.OnAcked(bytes, sent, now);
    }

    /// <summary>CUBIC growth that recomputes k on every acknowledgement from the current epoch windows.</summary>
    private sealed class FreshKCubic
    {
        private const double Beta = 0.7;
        private const double CubicC = 0.4;
        private const long InitialWindowBytes = 12000;
        private const long MinimumWindowBytes = 2 * QuicNewReno.MaxDatagramSize;

        private DateTimeOffset? _recoveryStart;
        private DateTimeOffset? _epoch;
        private DateTimeOffset? _lastAck;
        private double _cwnd = InitialWindowBytes;
        private double _wMax;
        private double _cwndEpoch = InitialWindowBytes;
        private double _cwndPrior = InitialWindowBytes;
        private double _wEst = InitialWindowBytes;
        private double _srttSeconds = 0.001;
        private bool _haveRtt;
        private bool _kZero;
        private bool _alphaIsReno;
        private long _slowStartThreshold = long.MaxValue;

        internal FreshKCubic()
        {
            CongestionWindow = InitialWindowBytes;
        }

        internal long CongestionWindow { get; private set; }

        internal long BytesInFlight { get; private set; }

        internal void OnSent(int bytes) => BytesInFlight += bytes;

        internal void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now)
        {
            BytesInFlight -= bytes;
            if (BytesInFlight < 0)
            {
                BytesInFlight = 0;
            }

            if (now > sent)
            {
                double sample = (now - sent).TotalSeconds;
                _srttSeconds = _haveRtt ? ((_srttSeconds * 7.0) + sample) / 8.0 : sample;
                _haveRtt = true;
            }

            if (_recoveryStart is DateTimeOffset start && sent <= start)
            {
                Exclude(now);
                return;
            }

            if (CongestionWindow < _slowStartThreshold)
            {
                _cwnd += bytes;
                Publish();
                _lastAck = now;
                return;
            }

            Avoid(bytes, now);
        }

        internal void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now)
        {
            BytesInFlight -= bytes;
            if (BytesInFlight < 0)
            {
                BytesInFlight = 0;
            }

            if (_recoveryStart is DateTimeOffset start && sent <= start)
            {
                return;
            }

            _recoveryStart = now;
            _wMax = _cwnd;
            _cwndPrior = _cwnd;
            _kZero = false;
            double reduced = _cwnd * Beta;
            if (reduced < MinimumWindowBytes)
            {
                reduced = MinimumWindowBytes;
            }

            _slowStartThreshold = (long)Math.Round(reduced);
            _cwnd = reduced;
            _alphaIsReno = false;
            BeginAvoidance(now);
            Publish();
        }

        private void BeginAvoidance(DateTimeOffset now)
        {
            _epoch = now;
            _lastAck = now;
            _cwndEpoch = _cwnd;
            _wEst = _cwnd;
        }

        private double FreshK()
        {
            if (_kZero)
            {
                return 0;
            }

            double gap = (_wMax - _cwndEpoch) / QuicNewReno.MaxDatagramSize;
            return gap > 0 ? Math.Cbrt(gap / CubicC) : 0;
        }

        private void Exclude(DateTimeOffset now)
        {
            if (_epoch is DateTimeOffset epoch && _lastAck is DateTimeOffset last && now > last)
            {
                _epoch = epoch + (now - last);
            }

            _lastAck = now;
        }

        private void Avoid(int bytes, DateTimeOffset now)
        {
            if (_epoch is not DateTimeOffset epoch)
            {
                BeginAvoidance(now);
                epoch = now;
            }

            double elapsed = (now - epoch).TotalSeconds;
            if (elapsed < 0)
            {
                elapsed = 0;
            }

            double smss = QuicNewReno.MaxDatagramSize;
            double cwndSeg = _cwnd / smss;
            if (cwndSeg < 1)
            {
                cwndSeg = 1;
            }

            double alpha = _alphaIsReno ? 1.0 : 3.0 * (1.0 - Beta) / (1.0 + Beta);
            _wEst += alpha * bytes * smss / _cwnd;
            if (_wEst >= _cwndPrior)
            {
                _alphaIsReno = true;
            }

            double k = FreshK();
            double wMaxSeg = _wMax / smss;
            double nowDelta = elapsed - k;
            double nextDelta = elapsed + _srttSeconds - k;
            double cubicNow = (CubicC * nowDelta * nowDelta * nowDelta) + wMaxSeg;
            double cubicNext = (CubicC * nextDelta * nextDelta * nextDelta) + wMaxSeg;
            if (cubicNow < _wEst / smss)
            {
                _cwnd = _wEst;
            }
            else
            {
                double target = cubicNext;
                if (target < cwndSeg)
                {
                    target = cwndSeg;
                }
                else if (target > 1.5 * cwndSeg)
                {
                    target = 1.5 * cwndSeg;
                }

                _cwnd += bytes * (target - cwndSeg) / cwndSeg;
                if (_cwnd < _wEst)
                {
                    _cwnd = _wEst;
                }
            }

            _lastAck = now;
            Publish();
        }

        private void Publish()
        {
            long window = (long)Math.Round(_cwnd);
            if (window < MinimumWindowBytes)
            {
                window = MinimumWindowBytes;
            }

            CongestionWindow = window;
            _cwnd = window;
        }
    }
}
