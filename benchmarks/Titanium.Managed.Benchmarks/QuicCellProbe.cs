using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace Titanium.Managed.Benchmarks;

/// <summary>
///     <c>probe quic-cell [stack] [seconds] [warmup-operations] [pause-ms] [gap-ms]</c>: the fixed bulk cell as a process that can be profiled. A gap sleeps
///     between operations (untimed) the way a harness idles between invocations, so the cost of the first transfers after an idle shows. One operation is
///     <see cref="QuicBenchHarness.RepeatedTransfers"/> back-to-back 64 KiB transfers on the connection opened up front, the same call the
///     <c>Bulk64KiB</c> benchmark makes, awaited from the main thread the way BenchmarkDotNet awaits it. The probe reports time per transfer, the
///     process CPU per transfer split into user and kernel time, and each thread's CPU per transfer, so the share of the wall time that is CPU (and
///     the share of that CPU that is the kernel) is a measurement and not an inference. It changes no product code and no benchmark configuration.
/// </summary>
internal static class QuicCellProbe
{
    public static void Run(StackKind stack, int seconds, int warmupOperations, int pauseMilliseconds, int gapMilliseconds = 0)
    {
        Titanium.Quic.QuicPathCounters.Enabled = stack == StackKind.Managed;
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        QuicBenchHarness.Opened opened = QuicBenchHarness.Open(stack, certificate).GetAwaiter().GetResult();
        byte[] chunk = new byte[QuicBenchHarness.ChunkBytes];
        int perOperation = QuicBenchHarness.RepeatedTransfers;

        for (int i = 0; i < warmupOperations; i++)
        {
            QuicBenchHarness.TransferRepeated(opened, chunk, QuicBenchHarness.RepeatedBulkBytes, perOperation).GetAwaiter().GetResult();
        }

        if (pauseMilliseconds > 0)
        {
            // A pause lets a profiler attach after the warm-up, with the connection warm and idle.
            Console.WriteLine($"quic-cell: warm-up done, sleeping {pauseMilliseconds} ms");
            Console.Out.Flush();
            Thread.Sleep(pauseMilliseconds);
        }

        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        TimeSpan userBefore = process.UserProcessorTime;
        TimeSpan kernelBefore = process.PrivilegedProcessorTime;
        Dictionary<int, (TimeSpan User, TimeSpan Kernel)> threadsBefore = SnapshotThreads(process);
        long totalBefore = GC.GetTotalAllocatedBytes();
        long poolBefore = ThreadPool.CompletedWorkItemCount;
        Titanium.Quic.QuicPathCounters.Snapshot countersBefore = Titanium.Quic.QuicPathCounters.Read();
        NetworkInterface? loopback = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        long loopbackBytesBefore = loopback?.GetIPv4Statistics().BytesSent ?? 0;
        long loopbackPacketsBefore = loopback?.GetIPv4Statistics().UnicastPacketsSent ?? 0;
        UdpStatistics udpBefore = IPGlobalProperties.GetIPGlobalProperties().GetUdpIPv4Statistics();
        long udpSentBefore = udpBefore.DatagramsSent;
        long udpReceivedBefore = udpBefore.DatagramsReceived;
        var watch = Stopwatch.StartNew();
        // Flushed so a measurement script can bracket this loop. The line is the probe, not a benchmark-config change.
        Console.WriteLine("quic-cell: measure-start");
        Console.Out.Flush();
        int operations = 0;
        var perOperationMicroseconds = new List<double>();
        double busyMicroseconds = 0;
        var operationWatch = new Stopwatch();
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            // Only the operation is timed. A gap between operations (the idle a benchmark harness leaves between invocations) is not.
            operationWatch.Restart();
            QuicBenchHarness.TransferRepeated(opened, chunk, QuicBenchHarness.RepeatedBulkBytes, perOperation).GetAwaiter().GetResult();
            double elapsed = operationWatch.Elapsed.TotalMicroseconds;
            operations++;
            busyMicroseconds += elapsed;
            perOperationMicroseconds.Add(elapsed / perOperation);
            if (gapMilliseconds > 0)
            {
                Thread.Sleep(gapMilliseconds);
            }
        }

        watch.Stop();
        UdpStatistics udpAfter = IPGlobalProperties.GetIPGlobalProperties().GetUdpIPv4Statistics();
        long loopbackBytes = (loopback?.GetIPv4Statistics().BytesSent ?? 0) - loopbackBytesBefore;
        long loopbackPackets = (loopback?.GetIPv4Statistics().UnicastPacketsSent ?? 0) - loopbackPacketsBefore;
        process.Refresh();
        TimeSpan user = process.UserProcessorTime - userBefore;
        TimeSpan kernel = process.PrivilegedProcessorTime - kernelBefore;
        Dictionary<int, (TimeSpan User, TimeSpan Kernel)> threadsAfter = SnapshotThreads(process);
        long poolItems = ThreadPool.CompletedWorkItemCount - poolBefore;
        Titanium.Quic.QuicPathCounters.Snapshot counters = Titanium.Quic.QuicPathCounters.Read().Since(countersBefore);
        long transfers = (long)operations * perOperation;
        double wall = busyMicroseconds / transfers;
        double userPer = user.TotalMicroseconds / transfers;
        double kernelPer = kernel.TotalMicroseconds / transfers;
        perOperationMicroseconds.Sort();
        double p50 = perOperationMicroseconds[perOperationMicroseconds.Count / 2];
        double p95 = perOperationMicroseconds[(int)(perOperationMicroseconds.Count * 0.95)];

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"quic-cell stack={stack} operations={operations} transfers={transfers} us-per-transfer={wall:F1} op-median={p50:F1} op-p95={p95:F1} "
                + $"cpu-us-per-transfer={userPer + kernelPer:F1} user-us-per-transfer={userPer:F1} kernel-us-per-transfer={kernelPer:F1} "
                + $"cpu-share-of-wall={(userPer + kernelPer) / wall:P0} kernel-share-of-cpu={kernelPer / Math.Max(0.001, userPer + kernelPer):P1} "
                + $"threadpool-items-per-transfer={poolItems / (double)transfers:F1} all-thread-bytes-per-transfer={(GC.GetTotalAllocatedBytes() - totalBefore) / transfers}"));
        Console.Out.Flush();

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"quic-cell udp (system-wide IPv4 counters) per-transfer: datagrams-sent={(udpAfter.DatagramsSent - udpSentBefore) / (double)transfers:F1} datagrams-received={(udpAfter.DatagramsReceived - udpReceivedBefore) / (double)transfers:F1}"));
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"quic-cell loopback-interface (all traffic on it) per-transfer: bytes-sent={loopbackBytes / (double)transfers:F0} packets-sent={loopbackPackets / (double)transfers:F1} "
                + $"mean-packet-bytes={(loopbackPackets > 0 ? loopbackBytes / (double)loopbackPackets : 0):F0}"));

        if (stack == StackKind.Managed)
        {
            double perTransfer = transfers;
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"quic-cell counters per-transfer: listener-datagrams={counters.ListenerDatagrams / perTransfer:F1} listener-wakes={counters.ListenerWakes / perTransfer:F1} "
                    + $"client-datagrams={counters.ClientDatagrams / perTransfer:F1} client-wakes={counters.ClientWakes / perTransfer:F1} ack-only-sent={counters.AckOnlyDatagrams / perTransfer:F1} "
                    + $"reader-notifies={counters.ReaderNotifies / perTransfer:F1} reader-wakeups={counters.ReaderResumes / perTransfer:F1} send-syscalls={counters.SendCalls / perTransfer:F1} sent-datagrams={counters.SentDatagrams / perTransfer:F1} "
                    + $"aead-seals={counters.AeadSeals / perTransfer:F2} aead-opens={counters.AeadOpens / perTransfer:F2} "
                    + $"aead-seal-bytes={counters.AeadSealBytes / perTransfer:F0} aead-open-bytes={counters.AeadOpenBytes / perTransfer:F0} "
                    + $"aead-us={counters.AeadTicks * 1_000_000.0 / Stopwatch.Frequency / perTransfer:F2} "
                    + $"receive-from={counters.ReceiveFromReads / perTransfer:F1} receive-from-stop={counters.ReceiveFromStops / perTransfer:F1} "
                    + $"queue-schedules={counters.QueueSchedules / perTransfer:F1} send-async={counters.SendAsyncHops / perTransfer:F1} "
                    + $"recv-async={counters.RecvAsyncHops / perTransfer:F1} actor-schedules={counters.ActorSchedules / perTransfer:F1}"));
        }

        // Per-thread CPU over the window. A thread that did not exist before the window is counted from zero; a thread that ended is not listed, so the
        // process totals above are the whole figure and this list is the part that was still alive.
        var rows = new List<(int Id, double User, double Kernel)>();
        foreach ((int id, (TimeSpan threadUser, TimeSpan threadKernel)) in threadsAfter)
        {
            threadsBefore.TryGetValue(id, out (TimeSpan User, TimeSpan Kernel) before);
            rows.Add((id, (threadUser - before.User).TotalMicroseconds / transfers, (threadKernel - before.Kernel).TotalMicroseconds / transfers));
        }

        foreach ((int id, double threadUser, double threadKernel) in rows.OrderByDescending(r => r.User + r.Kernel).Take(10))
        {
            if (threadUser + threadKernel < 0.5)
            {
                break;
            }

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"quic-cell thread os-id={id} cpu-us-per-transfer={threadUser + threadKernel:F1} user={threadUser:F1} kernel={threadKernel:F1}"));
        }

        opened.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static Dictionary<int, (TimeSpan User, TimeSpan Kernel)> SnapshotThreads(Process process)
    {
        var result = new Dictionary<int, (TimeSpan User, TimeSpan Kernel)>();
        foreach (ProcessThread thread in process.Threads)
        {
            try
            {
                result[thread.Id] = (thread.UserProcessorTime, thread.PrivilegedProcessorTime);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The thread ended between the listing and the read.
            }
            finally
            {
                thread.Dispose();
            }
        }

        return result;
    }
}
