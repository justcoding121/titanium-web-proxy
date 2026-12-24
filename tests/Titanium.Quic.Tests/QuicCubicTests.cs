using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCubicTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ALossKeepsSeventyPercentOfTheBytesInFlight()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(8400, cubic.CongestionWindow);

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
        Assert.AreEqual(8400, cubic.CongestionWindow);
        cubic.OnLost(100, Now, Now + TimeSpan.FromMilliseconds(1), persistentCongestion: false);
        Assert.AreEqual(8400, cubic.CongestionWindow);
        cubic.OnAcked(100, Now, Now + TimeSpan.FromMilliseconds(1), grow: true);
        Assert.AreEqual(8400, cubic.CongestionWindow);
        cubic.OnLost(100000, Now, Now + TimeSpan.FromMilliseconds(2), persistentCongestion: false);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(8400, cubic.CongestionWindow);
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
            long flight = BytesInFlight;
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
            long reduced = (long)(flight * Beta);
            if (reduced < MinimumWindowBytes)
            {
                reduced = MinimumWindowBytes;
            }

            _slowStartThreshold = reduced;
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
