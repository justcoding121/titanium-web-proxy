using System;
using System.Threading;
using Titanium.Quic;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Throwaway watchdog: dump QUIC state when no HTTP/3 request has finished for 1 s.
///     Started only when TWP_STALL_TRACE=1.
/// </summary>
internal static class Http3StallTrace
{
    private static int _started;

    internal static long SessionCompletions;

    internal static void NoteSessionCompleted()
    {
        if (QuicStallTrace.Enabled)
        {
            Interlocked.Increment(ref SessionCompletions);
        }
    }

    internal static void StartIfRequested()
    {
        if (!QuicStallTrace.Enabled)
        {
            return;
        }

        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        var thread = new Thread(Watch)
        {
            IsBackground = true,
            Name = "twp-stall-trace"
        };
        thread.Start();
    }

    private static void Watch()
    {
        long lastProgress = Progress();
        long lastMove = Environment.TickCount64;
        bool sawTraffic = false;
        while (true)
        {
            Thread.Sleep(200);
            long nowProgress = Progress();
            long now = Environment.TickCount64;
            if (nowProgress != lastProgress)
            {
                lastProgress = nowProgress;
                lastMove = now;
                if (nowProgress > 0)
                {
                    sawTraffic = true;
                }

                continue;
            }

            if (!sawTraffic)
            {
                continue;
            }

            long idleMs = now - lastMove;
            if (idleMs < 1000)
            {
                continue;
            }

            lastMove = now;
            QuicStallTrace.WriteDump(
                "stall completions=" + H3FlatRequestRunner.Completions
                + " exchanges=" + H3SessionlessDispatch.Exchanges
                + " sessions=" + Volatile.Read(ref SessionCompletions)
                + " handoffs=" + H3FlatRequestRunner.Handoffs
                + " idleMs=" + idleMs);
        }
    }

    private static long Progress() =>
        Volatile.Read(ref H3FlatRequestRunner.Completions)
        + Volatile.Read(ref H3SessionlessDispatch.Exchanges)
        + Volatile.Read(ref SessionCompletions);
}
