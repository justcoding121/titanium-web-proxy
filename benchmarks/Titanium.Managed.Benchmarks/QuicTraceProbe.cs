using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
#if QUIC_TRACE
using Titanium.Quic;
using Kind = Titanium.Quic.QuicTrace.TraceKind;
using TraceEvent = Titanium.Quic.QuicTrace.Event;
#endif

namespace Titanium.Managed.Benchmarks;

/// <summary>
///     <c>probe quic-trace</c>: a timeline of one managed 64 KiB transfer, taken from a preallocated Stopwatch ring that is compiled into
///     Titanium.Quic only when the build sets <c>-p:QuicTrace=true</c>. Recording allocates nothing and the normal build has no trace code.
///     Usage: <c>probe quic-trace [transfers] [warmup] [timeline|-] [idle-ms] [gc]</c>. A non-zero idle time sleeps between transfers, and <c>gc</c> runs a full
///     collection before each one, to show what a cold start costs: the BenchmarkDotNet cell runs one invocation per iteration.
/// </summary>
internal static class QuicTraceProbe
{
#if !QUIC_TRACE
    internal static void Run(int transfers, int warmup, bool timeline, int idleMilliseconds = 0, bool collect = false)
    {
        Console.WriteLine("quic-trace is compiled out. Rebuild with: dotnet run -c Release -p:QuicTrace=true -- probe quic-trace");
    }
#else
    private const int MaxTransfers = 4000;

    private static double Us(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;

    private readonly record struct Span(long Begin, long End, int Value);

    private readonly record struct Write(long Begin, long Staged, long End);

    internal static void Run(int transfers, int warmup, bool timeline, int idleMilliseconds = 0, bool collect = false)
    {
        transfers = Math.Clamp(transfers, 10, MaxTransfers);
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        QuicBenchHarness.Opened opened = QuicBenchHarness.Open(StackKind.Managed, certificate).GetAwaiter().GetResult();
        byte[] chunk = new byte[QuicBenchHarness.ChunkBytes];
        for (int i = 0; i < warmup; i++)
        {
            QuicBenchHarness.Transfer(opened, chunk, QuicBenchHarness.RepeatedBulkBytes).GetAwaiter().GetResult();
        }

        // The ring and the analysis buffer are allocated before the first recorded transfer.
        var events = new QuicTrace.Event[QuicTrace.Capacity];
        QuicTrace.Reset();
        long allocatedBefore = GC.GetTotalAllocatedBytes();
        QuicTrace.Enabled = true;
        long busyTicks = 0;
        for (int i = 0; i < transfers; i++)
        {
            if (collect)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            if (idleMilliseconds > 0)
            {
                System.Threading.Thread.Sleep(idleMilliseconds);
            }

            long transferStart = Stopwatch.GetTimestamp();
            QuicTrace.Record(Kind.TransferBegin, 0, i);
            QuicBenchHarness.Transfer(opened, chunk, QuicBenchHarness.RepeatedBulkBytes).GetAwaiter().GetResult();
            QuicTrace.Record(Kind.TransferEnd, 0, i);
            busyTicks += Stopwatch.GetTimestamp() - transferStart;
        }

        QuicTrace.Enabled = false;
        long allocated = GC.GetTotalAllocatedBytes() - allocatedBefore;
        int count = QuicTrace.CopyTo(events);
        bool overflowed = QuicTrace.Overflowed;
        opened.DisposeAsync().AsTask().GetAwaiter().GetResult();

        Console.WriteLine($"quic-trace stack=Managed cell=bulk-64KiB transfers={transfers} warmup={warmup} events={count} events-per-transfer={(double)count / transfers:F1} idle-ms={idleMilliseconds} gc={collect} us-per-transfer-with-trace={Us(busyTicks) / transfers:F1} all-thread-bytes-per-transfer={allocated / transfers} ring-overflowed={overflowed}");
        Analyze(events, count, timeline);
    }

    private static int FirstTag(TraceEvent[] events, int count, Kind kind)
    {
        for (int i = 0; i < count; i++)
        {
            if (events[i].Kind == kind)
            {
                return events[i].Tag;
            }
        }

        return -1;
    }

    private static void Analyze(TraceEvent[] events, int count, bool timeline)
    {
        Array.Sort(events, 0, count, Comparer<TraceEvent>.Create((a, b) => a.Timestamp.CompareTo(b.Timestamp)));

        int clientPort = 0;
        int serverPort = 0;
        for (int i = 0; i < count && (clientPort == 0 || serverPort == 0); i++)
        {
            if (events[i].Kind == Kind.WriteBegin && clientPort == 0)
            {
                clientPort = events[i].Tag;
            }
            else if (events[i].Kind == Kind.ReadReturn && serverPort == 0)
            {
                serverPort = events[i].Tag;
            }
        }

        // A bulk handoff completes the read without the ReadReturn site. The server port is the other end of a wake.
        if (serverPort == 0 && clientPort != 0)
        {
            for (int i = 0; i < count; i++)
            {
                if ((events[i].Kind == Kind.RecvWake || events[i].Kind == Kind.SendBegin) && events[i].Tag != clientPort && events[i].Tag != 0)
                {
                    serverPort = events[i].Tag;
                    break;
                }
            }
        }

        if (clientPort == 0 || serverPort == 0)
        {
            var counts = new int[22];
            for (int i = 0; i < count; i++)
            {
                int kind = (int)events[i].Kind;
                if ((uint)kind < (uint)counts.Length)
                {
                    counts[kind]++;
                }
            }

            Console.WriteLine(
                "quic-trace: no write or read was recorded."
                + " write-begin=" + counts[(int)Kind.WriteBegin]
                + " read-return=" + counts[(int)Kind.ReadReturn]
                + " recv-wake=" + counts[(int)Kind.RecvWake]
                + " send-begin=" + counts[(int)Kind.SendBegin]
                + " first-write-tag=" + FirstTag(events, count, Kind.WriteBegin)
                + " first-read-tag=" + FirstTag(events, count, Kind.ReadReturn));
            return;
        }

        // One pass over the whole ring pairs each begin with its end, so a span that starts in a transfer is whole even when its end is later.
        var windows = new List<(long Begin, long End)>();
        var writes = new List<Write>();
        var clientSends = new List<Span>();
        var serverSends = new List<Span>();
        var clientPasses = new List<Span>();
        var serverPasses = new List<Span>();
        var serverBatches = new List<Span>();
        long batchBegin = -1;
        var readerActive = new List<Span>();
        var serverWakes = new List<long>();
        var clientWakes = new List<long>();
        var notifies = new List<long>();
        var resumeGaps = new List<Span>();
        long windowBegin = -1;
        long writeBegin = -1;
        long writeStaged = -1;
        var openClientSends = new Queue<(long Begin, int Count)>();
        var openServerSends = new Queue<(long Begin, int Count)>();
        long clientPassBegin = -1;
        long serverPassBegin = -1;
        long readActiveBegin = -1;
        long pendingNotify = -1;
        for (int i = 0; i < count; i++)
        {
            TraceEvent e = events[i];
            bool client = e.Tag == clientPort;
            bool server = e.Tag == serverPort;
            switch (e.Kind)
            {
                case Kind.TransferBegin:
                    windowBegin = e.Timestamp;
                    break;
                case Kind.TransferEnd:
                    if (windowBegin >= 0)
                    {
                        windows.Add((windowBegin, e.Timestamp));
                    }

                    windowBegin = -1;
                    break;
                case Kind.WriteBegin:
                    writeBegin = e.Timestamp;
                    break;
                case Kind.WriteStaged:
                    writeStaged = e.Timestamp;
                    break;
                case Kind.WriteEnd:
                    if (writeBegin >= 0 && writeStaged >= writeBegin)
                    {
                        writes.Add(new Write(writeBegin, writeStaged, e.Timestamp));
                    }

                    writeBegin = -1;
                    break;
                case Kind.SendBegin:
                    (client ? openClientSends : openServerSends).Enqueue((e.Timestamp, e.Value));
                    break;
                case Kind.SendEnd:
                    Queue<(long Begin, int Count)> open = client ? openClientSends : openServerSends;
                    if (open.Count > 0)
                    {
                        (long begin, int datagrams) = open.Dequeue();
                        (client ? clientSends : serverSends).Add(new Span(begin, e.Timestamp, datagrams));
                    }

                    break;
                case Kind.RecvWake:
                    if (client)
                    {
                        clientPassBegin = e.Timestamp;
                        clientWakes.Add(e.Timestamp);
                    }
                    else if (server)
                    {
                        serverPassBegin = e.Timestamp;
                        serverWakes.Add(e.Timestamp);
                    }

                    break;
                case Kind.RecvBatchBegin:
                    batchBegin = e.Timestamp;
                    break;
                case Kind.RecvBatchEnd:
                    if (batchBegin >= 0)
                    {
                        serverBatches.Add(new Span(batchBegin, e.Timestamp, e.Value));
                        batchBegin = -1;
                    }

                    break;
                case Kind.RecvPassEnd:
                    if (client && clientPassBegin >= 0)
                    {
                        clientPasses.Add(new Span(clientPassBegin, e.Timestamp, e.Value));
                        clientPassBegin = -1;
                    }
                    else if (server && serverPassBegin >= 0)
                    {
                        serverPasses.Add(new Span(serverPassBegin, e.Timestamp, e.Value));
                        serverPassBegin = -1;
                    }

                    break;
                case Kind.ReadEnter:
                    if (server)
                    {
                        readActiveBegin = e.Timestamp;
                        pendingNotify = -1;
                    }

                    break;
                case Kind.ReadResume:
                    if (server)
                    {
                        if (pendingNotify >= 0)
                        {
                            resumeGaps.Add(new Span(pendingNotify, e.Timestamp, 0));
                        }

                        readActiveBegin = e.Timestamp;
                        pendingNotify = -1;
                    }

                    break;
                case Kind.ReadWait:
                case Kind.ReadReturn:
                    if (server && readActiveBegin >= 0)
                    {
                        readerActive.Add(new Span(readActiveBegin, e.Timestamp, 0));
                        readActiveBegin = -1;
                    }

                    break;
                case Kind.Notify:
                    if (server)
                    {
                        notifies.Add(e.Timestamp);
                        if (pendingNotify < 0)
                        {
                            pendingNotify = e.Timestamp;
                        }
                    }

                    break;
            }
        }

        var metrics = new Dictionary<string, List<double>>();
        var order = new List<string>();
        void Add(string name, double value)
        {
            if (!metrics.TryGetValue(name, out List<double>? list))
            {
                list = new List<double>();
                metrics[name] = list;
                order.Add(name);
            }

            list.Add(value);
        }

        int used = 0;
        foreach ((long begin, long end) in windows)
        {
            List<Write> w = writes.FindAll(x => x.Begin >= begin && x.End <= end);
            if (w.Count != 8)
            {
                continue;
            }

            used++;
            List<Span> cs = Within(clientSends, begin, end);
            List<Span> ss = Within(serverSends, begin, end);
            List<Span> cp = Within(clientPasses, begin, end);
            List<Span> sp = Within(serverPasses, begin, end);
            List<Span> ra = Within(readerActive, begin, end);
            List<long> sw = serverWakes.FindAll(x => x >= begin && x <= end);
            List<long> cw = clientWakes.FindAll(x => x >= begin && x <= end);

            Add("transfer wall", Us(end - begin));
            Add("  start to first write", Us(w[0].Begin - begin));
            Add("  first write begin to last write end", Us(w[7].End - w[0].Begin));
            Add("  last write end to reader done", Us(end - w[7].End));

            double writeTotal = 0;
            foreach (Write x in w)
            {
                writeTotal += Us(x.End - x.Begin);
            }

            double clientLoop = Sum(cp);
            double clientSyscall = Sum(cs);
            Add("SENDER busy (writes + ack loop)", writeTotal + clientLoop);
            Add("  sender WriteAsync time (8 calls)", writeTotal);
            Add("  sender ack-loop passes", clientLoop);
            Add("  sender send syscall time (inside the writes and the ack loop)", clientSyscall);
            Add("  sender send calls", cs.Count);
            Add("  sender datagrams sent", Datagrams(cs));

            double readerTotal = Sum(ra);
            double serverLoop = Sum(sp);
            Add("RECEIVER busy (listener passes + reads)", serverLoop + readerTotal);
            Add("  receiver listener passes", serverLoop);
            Add("  receiver ReadAsync active time", readerTotal);
            Add("  receiver send syscall time (ACKs, inside the passes)", Sum(ss));
            List<Span> sb = Within(serverBatches, begin, end).FindAll(x => x.Value > 0);
            Add("  receiver batch-read (recvmmsg) time inside the passes", Sum(sb));
            Add("  receiver batch reads that returned datagrams", sb.Count);
            Add("  receiver listener wakes", sw.Count);
            Add("  receiver datagrams per listener wake", sp.Count == 0 ? 0 : (double)Datagrams(sp) / sp.Count);

            for (int i = 0; i < 8; i++)
            {
                long syscalls = 0;
                foreach (Span s in cs)
                {
                    if (s.Begin >= w[i].Staged && s.End <= w[i].End)
                    {
                        syscalls += s.End - s.Begin;
                    }
                }

                double flush = Us(w[i].End - w[i].Staged);
                Add($"flush {i + 1}: stage copy (Send)", Us(w[i].Staged - w[i].Begin));
                Add($"flush {i + 1}: FlushAsync total", flush);
                Add($"flush {i + 1}: stall (flush minus its syscalls)", flush - Us(syscalls));
                if (i < 7)
                {
                    Add($"gap {i + 1}->{i + 2}: between WriteAsync calls", Us(w[i + 1].Begin - w[i].End));
                }
            }

            double s2rBegin = 0;
            double s2rEnd = 0;
            int paired = 0;
            foreach (long wake in sw)
            {
                int idx = cs.FindLastIndex(x => x.Begin <= wake);
                if (idx >= 0)
                {
                    s2rBegin += Us(wake - cs[idx].Begin);
                    s2rEnd += Us(wake - cs[idx].End);
                    paired++;
                }
            }

            if (paired > 0)
            {
                Add("send-to-receive gap, wake minus send start (mean)", s2rBegin / paired);
                Add("send-to-receive gap, wake minus send syscall return (mean, negative = woke before the send returned)", s2rEnd / paired);
            }

            int first = cs.Count > 0 ? sw.FindIndex(x => x >= cs[0].Begin) : -1;
            if (first >= 0)
            {
                Add("send-to-receive gap, first wake minus first send start", Us(sw[first] - cs[0].Begin));
            }

            List<Span> gaps = Within(resumeGaps, begin, end, byEnd: true);
            double gapSum = 0;
            double gapMax = 0;
            foreach (Span g in gaps)
            {
                double us = Us(g.End - g.Begin);
                gapSum += us;
                gapMax = Math.Max(gapMax, us);
            }

            Add("reader notifications", notifies.FindAll(x => x >= begin && x <= end).Count);
            Add("reader wake-ups", gaps.Count);
            if (gaps.Count > 0)
            {
                Add("signal-to-read gap, Notify to ReadAsync resume (mean)", gapSum / gaps.Count);
                Add("signal-to-read gap (max)", gapMax);
            }

            Add("ACK datagrams sent by the receiver", Datagrams(ss));
            Add("ACK round trips (client wakes)", cw.Count);
            double ackOneWay = 0;
            int ackPaired = 0;
            foreach (Span s in ss)
            {
                int idx = cw.FindIndex(x => x >= s.Begin);
                if (idx >= 0)
                {
                    ackOneWay += Us(cw[idx] - s.Begin);
                    ackPaired++;
                }
            }

            if (ackPaired > 0)
            {
                Add("ACK one way, receiver send start to client wake (mean)", ackOneWay / ackPaired);
            }

            double rtt = 0;
            double rttMax = 0;
            int rttPaired = 0;
            foreach (long wake in cw)
            {
                int idx = cs.FindLastIndex(x => x.Begin <= wake);
                if (idx >= 0)
                {
                    double us = Us(wake - cs[idx].Begin);
                    rtt += us;
                    rttMax = Math.Max(rttMax, us);
                    rttPaired++;
                }
            }

            if (rttPaired > 0)
            {
                Add("ACK round trip, latest client send start to client wake (mean)", rtt / rttPaired);
                Add("ACK round trip (max)", rttMax);
            }
        }

        Console.WriteLine($"quic-trace analysed {used} of {windows.Count} transfers (client port {clientPort}, receiver port {serverPort}); microseconds unless a count");
        Console.WriteLine($"{"metric",-100} {"mean",9} {"p50",9} {"p90",9} {"max",9}");
        foreach (string name in order)
        {
            List<double> list = metrics[name];
            list.Sort();
            double mean = 0;
            foreach (double v in list)
            {
                mean += v;
            }

            mean /= list.Count;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name,-100} {mean,9:F1} {list[list.Count / 2],9:F1} {list[(int)(list.Count * 0.9)],9:F1} {list[^1],9:F1}"));
        }

        if (timeline && windows.Count > 0)
        {
            PrintTimeline(events, count, windows, clientPort, serverPort);
        }
    }

    private static List<Span> Within(List<Span> spans, long begin, long end, bool byEnd = false)
    {
        return spans.FindAll(x => byEnd ? x.End >= begin && x.End <= end : x.Begin >= begin && x.Begin <= end);
    }

    private static double Sum(List<Span> spans)
    {
        double total = 0;
        foreach (Span s in spans)
        {
            total += Us(s.End - s.Begin);
        }

        return total;
    }

    private static long Datagrams(List<Span> spans)
    {
        long total = 0;
        foreach (Span s in spans)
        {
            total += s.Value;
        }

        return total;
    }

    private static void PrintTimeline(TraceEvent[] events, int count, List<(long Begin, long End)> windows, int clientPort, int serverPort)
    {
        var walls = new List<(long Wall, int Index)>();
        for (int i = 0; i < windows.Count; i++)
        {
            walls.Add((windows[i].End - windows[i].Begin, i));
        }

        walls.Sort();
        (long begin, long end) = windows[walls[walls.Count / 2].Index];
        var text = new StringBuilder();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"quic-trace timeline of the median transfer ({Us(end - begin):F1} us), C = sender, S = receiver, time from transfer start in us"));
        for (int i = 0; i < count; i++)
        {
            TraceEvent e = events[i];
            if (e.Timestamp < begin || e.Timestamp > end)
            {
                continue;
            }

            string who = e.Tag == clientPort ? "C" : e.Tag == serverPort ? "S" : "-";
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{Us(e.Timestamp - begin),9:F1}  {who}  {e.Kind,-12} {e.Value}"));
        }

        Console.Write(text.ToString());
    }
#endif
}
