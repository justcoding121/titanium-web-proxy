using System;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>Bytes in flight and the congestion window. Loss recovery calls this; it does not keep a timer.</summary>
internal interface ICongestionController
{
    long CongestionWindow { get; }

    long BytesInFlight { get; }

    long MinimumWindow { get; }

    /// <summary>
    /// True while the window is still under the slow-start threshold. Send pacing takes its gain from this: a slow
    /// start opens the window as fast as the path will take it, congestion avoidance only probes for headroom.
    /// </summary>
    bool InSlowStart { get; }

    void OnSent(int bytes);

    void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now, bool grow);

    void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now, bool persistentCongestion);

    void OnDiscarded(int bytes);
}

/// <summary>NewReno from RFC 9002 section 7 and Appendix B.</summary>
internal sealed class QuicNewReno : ICongestionController
{
    internal const int MaxDatagramSize = 1200;

    private const long InitialWindowBytes = 12000;

    private const long MinimumWindowBytes = 2 * MaxDatagramSize;

    private DateTimeOffset? _recoveryStart;

    internal QuicNewReno()
    {
        CongestionWindow = InitialWindowBytes;
        SlowStartThreshold = long.MaxValue;
    }

    public long CongestionWindow { get; private set; }

    public long BytesInFlight { get; private set; }

    public long MinimumWindow => MinimumWindowBytes;

    public bool InSlowStart => CongestionWindow < SlowStartThreshold;

    private long SlowStartThreshold { get; set; }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void OnSent(int bytes)
    {
        BytesInFlight += bytes;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now, bool grow)
    {
        _ = now;
        BytesInFlight -= bytes;
        if (BytesInFlight < 0)
        {
            BytesInFlight = 0;
        }

        if (!grow)
        {
            return;
        }

        if (_recoveryStart is DateTimeOffset start && sent <= start)
        {
            return;
        }

        if (CongestionWindow < SlowStartThreshold)
        {
            CongestionWindow += bytes;
            return;
        }

        CongestionWindow += MaxDatagramSize * (long)bytes / CongestionWindow;
    }

    public void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now, bool persistentCongestion)
    {
        BytesInFlight -= bytes;
        if (BytesInFlight < 0)
        {
            BytesInFlight = 0;
        }

        if (persistentCongestion)
        {
            CongestionWindow = MinimumWindowBytes;
            _recoveryStart = null;
            return;
        }

        if (_recoveryStart is DateTimeOffset start && sent <= start)
        {
            return;
        }

        _recoveryStart = now;
        SlowStartThreshold = CongestionWindow / 2;
        CongestionWindow = Math.Max(SlowStartThreshold, MinimumWindowBytes);
    }

    public void OnDiscarded(int bytes)
    {
        BytesInFlight -= bytes;
        if (BytesInFlight < 0)
        {
            BytesInFlight = 0;
        }
    }
}

/// <summary>
/// CUBIC from RFC 9438. The window is in bytes and one segment is <see cref="QuicNewReno.MaxDatagramSize"/>.
/// Slow start follows Reno. Fast convergence stays off because a connection is one flow.
/// This is the controller a connection uses unless the caller passes another in: it keeps <c>beta 0.7</c> of its congestion
/// window on a loss and then grows back through the cubic curve, which is what a lossy path needs, while its slow start and its
/// behaviour on a lossless path are the same as NewReno's.
/// </summary>
internal sealed class QuicCubic : ICongestionController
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

    private double _k;

    private bool _alphaIsReno;

    internal QuicCubic()
    {
        CongestionWindow = InitialWindowBytes;
        SlowStartThreshold = long.MaxValue;
    }

    public long CongestionWindow { get; private set; }

    public long BytesInFlight { get; private set; }

    public long MinimumWindow => MinimumWindowBytes;

    public bool InSlowStart => CongestionWindow < SlowStartThreshold;

    private long SlowStartThreshold { get; set; }

    /// <summary>
    /// The slow-start threshold, for a test that asserts the multiplicative decrease took the congestion window rather
    /// than the bytes still in flight.
    /// </summary>
    internal long SlowStartThresholdBytes => SlowStartThreshold;

    /// <summary>
    /// The window the last reduction started from, for a test that asserts the cubic curve grows back toward it.
    /// </summary>
    internal long WindowMaxBytes => (long)Math.Round(_wMax);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void OnSent(int bytes)
    {
        BytesInFlight += bytes;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now, bool grow)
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

        if (!grow || (_recoveryStart is DateTimeOffset start && sent <= start))
        {
            Exclude(now);
            return;
        }

        if (CongestionWindow < SlowStartThreshold)
        {
            _cwnd += bytes;
            Publish();
            _lastAck = now;
            return;
        }

        Avoid(bytes, now);
    }

    public void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now, bool persistentCongestion)
    {
        BytesInFlight -= bytes;
        if (BytesInFlight < 0)
        {
            BytesInFlight = 0;
        }

        double reduced = _cwnd * Beta;
        if (reduced < MinimumWindowBytes)
        {
            reduced = MinimumWindowBytes;
        }

        if (persistentCongestion)
        {
            // RFC 9002 section 7.6 collapses the window to the minimum. The threshold keeps the multiplicative-decrease
            // value of the window this connection had, so slow start re-probes the path from the collapsed window.
            _cwnd = MinimumWindowBytes;
            SlowStartThreshold = (long)Math.Round(reduced);
            _wMax = _cwnd;
            _kZero = true;
            BeginAvoidance(now);
            _recoveryStart = null;
            Publish();
            return;
        }

        if (_recoveryStart is DateTimeOffset start && sent <= start)
        {
            return;
        }

        _recoveryStart = now;
        // RFC 9438 section 4.6: the multiplicative decrease applies to the congestion window, not to the bytes still in
        // flight. The acknowledgements that reveal a deferred loss usually drain the flight first, so a decrease based on
        // what was left dropped the window and the threshold to the two-segment minimum on a single lost packet.
        _wMax = _cwnd;
        _cwndPrior = _cwnd;
        _kZero = false;
        _cwnd = reduced;
        SlowStartThreshold = (long)Math.Round(reduced);
        _alphaIsReno = false;
        BeginAvoidance(now);
        Publish();
    }

    public void OnDiscarded(int bytes)
    {
        BytesInFlight -= bytes;
        if (BytesInFlight < 0)
        {
            BytesInFlight = 0;
        }
    }

    private void BeginAvoidance(DateTimeOffset now)
    {
        _epoch = now;
        _lastAck = now;
        _cwndEpoch = _cwnd;
        _wEst = _cwnd;
        _k = ComputeK();
    }

    // k depends only on the epoch's window and the loss-reduction target, so it is computed once per epoch instead of
    // once per acknowledged packet (Math.Cbrt was a measurable share of the congestion-control cost).
    private double ComputeK()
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

        double k = _k;

        double wMaxSeg = _wMax / smss;
        // A cube is two multiplies; Math.Pow(x, 3) routes through the libm pow path and was a measurable share of
        // the congestion-control cost on the bulk body arm. The product is the same value (and slightly more accurate).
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
