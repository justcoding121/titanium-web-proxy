using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>One raw <c>Win32_PerfRawData_PerfProc_Process</c> read of <c>lsass</c>.</summary>
internal readonly record struct LsassRawSample(long CpuTime100ns, long Timestamp100ns);

/// <summary>Net lsass CPU for a measure window, above the pre-run idle baseline, in busy cores.</summary>
internal readonly record struct LsassCpuSample(double NetBusyCores);

/// <summary>
/// Unelevated Windows sampler for <c>lsass.exe</c> CPU through the PDH <c>Process(lsass)\% Processor Time</c>
/// counter (the <c>Win32_PerfRawData_PerfProc_Process</c> raw values), so a Windows proxy CPU figure can be
/// read together with the LSASS CPU that TLS work adds. No-op (null) on other platforms.
/// </summary>
internal sealed class LsassCpuSampler : IDisposable
{
    private const string CounterPath = @"\Process(lsass)\% Processor Time";
    private const uint PdhMoreData = 0x800007D2;

    private nint _query;
    private nint _counter;
    private bool _disposed;

    private LsassCpuSampler(nint query, nint counter)
    {
        _query = query;
        _counter = counter;
    }

    public static LsassCpuSampler? TryCreate()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            if (PdhOpenQueryW(null, 0, out var query) != 0)
                return null;
            if (PdhAddEnglishCounterW(query, CounterPath, 0, out var counter) != 0)
            {
                PdhCloseQuery(query);
                return null;
            }

            // Prime the query so the next raw read has valid data.
            _ = PdhCollectQueryData(query);
            return new LsassCpuSampler(query, counter);
        }
        catch
        {
            return null;
        }
    }

    public LsassRawSample? Capture()
    {
        if (_disposed || _query == 0 || _counter == 0)
            return null;

        try
        {
            var status = PdhCollectQueryData(_query);
            if (status != 0 && status != PdhMoreData)
                return null;

            var raw = new PdhRawCounter();
            status = PdhGetRawCounterValue(_counter, out _, ref raw);
            if (status != 0 && status != PdhMoreData)
                return null;

            return new LsassRawSample(raw.FirstValue, raw.SecondValue);
        }
        catch
        {
            return null;
        }
    }

    public double MeasureIdleBaselineBusyCores(TimeSpan duration)
    {
        var before = Capture();
        if (before is null)
            return 0;
        Thread.Sleep(duration);
        var after = Capture();
        return before is { } b && after is { } a
            ? BusyCores(b, a) ?? 0
            : 0;
    }

    public static double? BusyCores(LsassRawSample before, LsassRawSample after)
    {
        var cpuDelta = after.CpuTime100ns - before.CpuTime100ns;
        var timeDelta = after.Timestamp100ns - before.Timestamp100ns;
        if (cpuDelta < 0 || timeDelta <= 0)
            return null;
        return (double)cpuDelta / timeDelta;
    }

    public static LsassCpuSample? FromWindow(LsassRawSample before, LsassRawSample after,
        double baselineBusyCores)
    {
        if (BusyCores(before, after) is not { } busy)
            return null;
        var net = busy - Math.Max(0, baselineBusyCores);
        if (double.IsNaN(net) || double.IsInfinity(net))
            return null;
        return new LsassCpuSample(Math.Max(0, net));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_query != 0)
        {
            try { PdhCloseQuery(_query); }
            catch { /* best effort */ }
        }
        _query = 0;
        _counter = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhRawCounter
    {
        public uint CStatus;
        public long TimeStamp;
        public long FirstValue;
        public long SecondValue;
        public uint MultiCount;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath,
        nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetRawCounterValue(nint hCounter, out uint lpdwType,
        ref PdhRawCounter pRawValue);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint hQuery);
}
