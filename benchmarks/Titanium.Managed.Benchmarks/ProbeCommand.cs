using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Managed.Benchmarks;

internal static class ProbeCommand
{
    public static void Run(string[] args)
    {
        string kind = args.Length > 0 ? args[0] : "all";
        if (kind is "ladder")
        {
            PrintLadder();
            return;
        }

        if (kind is "quic")
        {
            PrintQuic();
            return;
        }

        if (kind is "quic-loop")
        {
            StackKind stack = args.Length > 1 && string.Equals(args[1], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
            bool bulk = args.Length > 2 && string.Equals(args[2], "bulk", StringComparison.OrdinalIgnoreCase);
            int seconds = args.Length > 3 && int.TryParse(args[3], out int parsedSeconds) ? parsedSeconds : 10;
            int warmup = args.Length > 4 && int.TryParse(args[4], out int parsedWarmup) ? parsedWarmup : 200;
            int maxOperations = args.Length > 5 && int.TryParse(args[5], out int parsedMax) ? parsedMax : int.MaxValue;
            PrintQuicLoop(stack, bulk, seconds, warmup, maxOperations);
            return;
        }

        if (kind is "quic-cell")
        {
            StackKind stack = args.Length > 1 && string.Equals(args[1], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
            int seconds = args.Length > 2 && int.TryParse(args[2], out int parsedCellSeconds) ? parsedCellSeconds : 10;
            int warmup = args.Length > 3 && int.TryParse(args[3], out int parsedCellWarmup) ? parsedCellWarmup : 20;
            int pause = args.Length > 4 && int.TryParse(args[4], out int parsedCellPause) ? parsedCellPause : 0;
            int gap = args.Length > 5 && int.TryParse(args[5], out int parsedCellGap) ? parsedCellGap : 0;
            QuicCellProbe.Run(stack, seconds, warmup, pause, gap);
            return;
        }

        if (kind is "quic-churn")
        {
            QuicChurnProbe.Run(args[1..]);
            return;
        }

        if (kind is "quic-handshake")
        {
            StackKind stack = args.Length > 1 && string.Equals(args[1], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
            int seconds = args.Length > 2 && int.TryParse(args[2], out int parsedHandshakeSeconds) ? parsedHandshakeSeconds : 5;
            string certificateKind = args.Length > 3 ? args[3] : "ecdsa";
            PrintQuicHandshakeLoop(stack, seconds, certificateKind);
            return;
        }

        if (kind is "handshake-crypto")
        {
            HandshakeCryptoProbe.Run(args[1..]);
            return;
        }

        if (kind is "gcm-micro")
        {
            GcmMicroProbe.Run(args[1..]);
            return;
        }

        if (kind is "quic-floor")
        {
            int seconds = args.Length > 1 && int.TryParse(args[1], out int parsedFloorSeconds) ? parsedFloorSeconds : 5;
            int warmup = args.Length > 2 && int.TryParse(args[2], out int parsedFloorWarmup) ? parsedFloorWarmup : 500;
            int flight = args.Length > 3 && int.TryParse(args[3], out int parsedFlight) ? parsedFlight : 8;
            QuicFloorProbe.Run(seconds, warmup, flight);
            return;
        }

        if (kind is "quic-trace")
        {
            int transfers = args.Length > 1 && int.TryParse(args[1], out int parsedTransfers) ? parsedTransfers : 2000;
            int warmup = args.Length > 2 && int.TryParse(args[2], out int parsedTraceWarmup) ? parsedTraceWarmup : 3000;
            bool timeline = args.Length > 3 && string.Equals(args[3], "timeline", StringComparison.OrdinalIgnoreCase);
            int idle = args.Length > 4 && int.TryParse(args[4], out int parsedIdle) ? parsedIdle : 0;
            bool collect = args.Length > 5 && string.Equals(args[5], "gc", StringComparison.OrdinalIgnoreCase);
            QuicTraceProbe.Run(transfers, warmup, timeline, idle, collect);
            return;
        }

        if (kind is "bulk")
        {
            StackKind stack = args.Length > 1 && string.Equals(args[1], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
            TransportKind transport = args.Length > 2 && string.Equals(args[2], "memory", StringComparison.OrdinalIgnoreCase) ? TransportKind.Memory : TransportKind.Loopback;
            int chunk = args.Length > 3 && int.TryParse(args[3], out int parsedChunk) ? parsedChunk : 64 * 1024;
            int iterations = args.Length > 4 && int.TryParse(args[4], out int parsedIterations) ? parsedIterations : 4;
            PrintBulk(stack, transport, chunk, iterations);
            return;
        }

        if (kind is "handshake-cold")
        {
            StackKind stack = args.Length > 1 && string.Equals(args[1], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
            TransportKind transport = args.Length > 2 && string.Equals(args[2], "loopback", StringComparison.OrdinalIgnoreCase) ? TransportKind.Loopback : TransportKind.Memory;
            int blocks = args.Length > 3 && int.TryParse(args[3], out int parsedBlocks) ? parsedBlocks : 12;
            PrintHandshakeCold(stack, transport, blocks);
            return;
        }

        if (kind is "handshake-loop")
        {
            StackKind stack = args.Length > 1 && string.Equals(args[1], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
            TransportKind transport = args.Length > 2 && string.Equals(args[2], "loopback", StringComparison.OrdinalIgnoreCase) ? TransportKind.Loopback : TransportKind.Memory;
            int seconds = args.Length > 3 && int.TryParse(args[3], out int parsedSeconds) ? parsedSeconds : 10;
            PrintHandshakeLoop(stack, transport, seconds);
            return;
        }

        if (kind is "machine" or "all")
        {
            PrintMachine();
        }

        if (kind is "alloc" or "all")
        {
            PrintAllocations();
        }

        if (kind is "rsa" or "all")
        {
            PrintRsa();
        }

        if (kind is "resume" or "all")
        {
            PrintResume();
        }

        if (kind is "idle" or "all")
        {
            int count = args.Length > 1 && int.TryParse(args[1], out int parsed) ? parsed : 50_000;
            PrintIdle(count);
        }

        if (kind is "storm" or "all")
        {
            int count = args.Length > 1 && int.TryParse(args[1], out int parsed) ? parsed : 10_000;
            PrintStorm(count);
        }
    }

    private static void PrintQuicLoop(StackKind stack, bool bulk, int seconds, int warmup, int maxOperations)
    {
        Titanium.Quic.QuicPathCounters.Enabled = true;
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        using var stop = new CancellationTokenSource();
        QuicBenchHarness.Opened opened = QuicBenchHarness.Open(stack, certificate).GetAwaiter().GetResult();
        Task? echo = bulk ? null : QuicBenchHarness.Echo(opened, stop.Token);
        byte[] payload = new byte[QuicBenchHarness.SmallBytes];
        byte[] chunk = new byte[QuicBenchHarness.ChunkBytes];
        // BenchmarkDotNet runs 50 exchanges inside one async method, so continuations stay on pool threads. One blocking wait per exchange would add a main-thread wake that the cell does not have.
        int perCall = bulk ? 1 : 50;
        async Task SmallBatch()
        {
            for (int i = 0; i < perCall; i++)
            {
                await QuicBenchHarness.Exchange(opened, payload).ConfigureAwait(false);
            }
        }

        void One()
        {
            if (bulk)
            {
                QuicBenchHarness.Transfer(opened, chunk, QuicBenchHarness.RepeatedBulkBytes).GetAwaiter().GetResult();
            }
            else
            {
                SmallBatch().GetAwaiter().GetResult();
            }
        }

        for (int i = 0; i < warmup; i += perCall)
        {
            One();
        }

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        long totalBefore = GC.GetTotalAllocatedBytes();
        int gcBefore = GC.CollectionCount(0);
        Titanium.Quic.QuicPathCounters.Snapshot countersBefore = Titanium.Quic.QuicPathCounters.Read();
        long poolItemsBefore = ThreadPool.CompletedWorkItemCount;
        var watch = Stopwatch.StartNew();
        int count = 0;
        var blocks = new System.Text.StringBuilder();
        double blockStart = 0;
        while (watch.Elapsed.TotalSeconds < seconds && count < maxOperations)
        {
            One();
            count += perCall;
            if (count % 200 == 0 && count <= 4000)
            {
                double now = watch.Elapsed.TotalMicroseconds;
                blocks.Append($" {(now - blockStart) / 200:F0}");
                blockStart = now;
            }
        }

        watch.Stop();
        Titanium.Quic.QuicPathCounters.Snapshot counters = Titanium.Quic.QuicPathCounters.Read().Since(countersBefore);
        long poolItems = ThreadPool.CompletedWorkItemCount - poolItemsBefore;
        Console.WriteLine($"quic-loop blocks-of-200-us:{blocks}");
        if (stack == StackKind.Managed)
        {
            // Per operation: a 64 KiB transfer on the bulk cell, one 100-byte exchange on the small cell.
            double perOp = count;
            long listenerWakes = Math.Max(1, counters.ListenerWakes);
            long clientWakes = Math.Max(1, counters.ClientWakes);
            Console.WriteLine(
                $"quic-loop counters per-op: listener-datagrams={counters.ListenerDatagrams / perOp:F1} listener-wakes={counters.ListenerWakes / perOp:F1} listener-datagrams-per-wake={(double)counters.ListenerDatagrams / listenerWakes:F2} "
                + $"client-datagrams={counters.ClientDatagrams / perOp:F1} client-wakes={counters.ClientWakes / perOp:F1} client-datagrams-per-wake={(double)counters.ClientDatagrams / clientWakes:F2} "
                + $"ack-only-sent={counters.AckOnlyDatagrams / perOp:F1} reader-notifies={counters.ReaderNotifies / perOp:F1} reader-wakeups={counters.ReaderResumes / perOp:F1} "
                + $"send-syscalls={counters.SendCalls / perOp:F1} sent-datagrams={counters.SentDatagrams / perOp:F1} threadpool-items={poolItems / perOp:F1} "
                + $"receive-from={counters.ReceiveFromReads / perOp:F1} receive-from-stop={counters.ReceiveFromStops / perOp:F1}");
        }
        else
        {
            Console.WriteLine($"quic-loop counters per-op: threadpool-items={poolItems / (double)count:F1}");
        }

        Console.WriteLine($"quic-loop stack={stack} cell={(bulk ? "bulk-64KiB" : "small-100")} count={count} us-per-op={watch.Elapsed.TotalMicroseconds / count:F1} caller-thread-bytes-per-op={(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / count} all-thread-bytes-per-op={(GC.GetTotalAllocatedBytes() - totalBefore) / count} gen0-collections={GC.CollectionCount(0) - gcBefore}");
        stop.Cancel();
        opened.DisposeAsync().AsTask().GetAwaiter().GetResult();
        echo?.GetAwaiter().GetResult();
    }

    // Repeats the benchmark's QUIC handshake (connect, then close) for a fixed time after a warm-up of 50, the same shape as the 100-byte and bulk loops.
    // The optional certificate kind is a diagnostic only: "ecdsa" is the harness default, "rsa" swaps in the RSA 2048 certificate. The harness is not changed.
    private static void PrintQuicHandshakeLoop(StackKind stack, int seconds, string certificateKind = "ecdsa")
    {
        Titanium.Quic.QuicPathCounters.Enabled = stack == StackKind.Managed;
        using X509Certificate2 certificate = string.Equals(certificateKind, "rsa", StringComparison.OrdinalIgnoreCase) ? TlsBenchHarness.CreateRsa() : TlsBenchHarness.CreateEcdsa();
        for (int i = 0; i < 50; i++)
        {
            QuicBenchHarness.Handshake(stack, certificate).GetAwaiter().GetResult();
        }

        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        TimeSpan userBefore = process.UserProcessorTime;
        TimeSpan kernelBefore = process.PrivilegedProcessorTime;
        long totalBefore = GC.GetTotalAllocatedBytes();
        long poolBefore = ThreadPool.CompletedWorkItemCount;
        Titanium.Quic.QuicPathCounters.Snapshot countersBefore = Titanium.Quic.QuicPathCounters.Read();
        System.Net.NetworkInformation.NetworkInterface? loopback = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback);
        long loopbackBytesBefore = loopback?.GetIPv4Statistics().BytesSent ?? 0;
        System.Net.NetworkInformation.UdpStatistics udpBefore = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetUdpIPv4Statistics();
        var watch = Stopwatch.StartNew();
        int count = 0;
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            QuicBenchHarness.Handshake(stack, certificate).GetAwaiter().GetResult();
            count++;
        }

        watch.Stop();
        System.Net.NetworkInformation.UdpStatistics udpAfter = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetUdpIPv4Statistics();
        long loopbackBytes = (loopback?.GetIPv4Statistics().BytesSent ?? 0) - loopbackBytesBefore;
        process.Refresh();
        TimeSpan user = process.UserProcessorTime - userBefore;
        TimeSpan kernel = process.PrivilegedProcessorTime - kernelBefore;
        long poolItems = ThreadPool.CompletedWorkItemCount - poolBefore;
        Titanium.Quic.QuicPathCounters.Snapshot counters = Titanium.Quic.QuicPathCounters.Read().Since(countersBefore);
        double wall = watch.Elapsed.TotalMicroseconds / count;
        Console.WriteLine($"quic-handshake stack={stack} cert={certificateKind} count={count} us-per-handshake={wall:F1} all-thread-bytes-per-handshake={(GC.GetTotalAllocatedBytes() - totalBefore) / count}");
        Console.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"quic-handshake cpu-us-per-handshake={(user + kernel).TotalMicroseconds / count:F1} user={user.TotalMicroseconds / count:F1} kernel={kernel.TotalMicroseconds / count:F1} cpu-share-of-wall={(user + kernel).TotalMicroseconds / count / wall:P0} "
            + $"threadpool-items-per-handshake={poolItems / (double)count:F1}"));
        Console.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"quic-handshake udp (system-wide IPv4) per-handshake: datagrams-sent={(udpAfter.DatagramsSent - udpBefore.DatagramsSent) / (double)count:F2} datagrams-received={(udpAfter.DatagramsReceived - udpBefore.DatagramsReceived) / (double)count:F2} loopback-interface-bytes-sent={loopbackBytes / (double)count:F0}"));
        if (stack == StackKind.Managed)
        {
            Console.WriteLine(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"quic-handshake counters per-handshake: listener-datagrams={counters.ListenerDatagrams / (double)count:F2} listener-wakes={counters.ListenerWakes / (double)count:F2} client-datagrams={counters.ClientDatagrams / (double)count:F2} "
                + $"client-wakes={counters.ClientWakes / (double)count:F2} ack-only-sent={counters.AckOnlyDatagrams / (double)count:F2} send-syscalls={counters.SendCalls / (double)count:F2} sent-datagrams={counters.SentDatagrams / (double)count:F2} "
                + $"receive-from={counters.ReceiveFromReads / (double)count:F2} receive-from-stop={counters.ReceiveFromStops / (double)count:F2}"));
        }
    }

    private static void PrintBulk(StackKind stack, TransportKind transport, int chunk, int iterations)
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        using OpenedConnection connection = TlsBenchHarness.Open(stack, transport, certificate, gear: null);
        var chunkBuffer = new byte[chunk];
        var readBuffer = new byte[64 * 1024];
        var line = new System.Text.StringBuilder();
        for (int i = 0; i < iterations; i++)
        {
            var watch = Stopwatch.StartNew();
            TlsBenchHarness.Transfer(connection.Client, connection.Server, chunkBuffer, readBuffer, TlsBenchHarness.BulkBytes);
            watch.Stop();
            line.Append($" {watch.Elapsed.TotalMilliseconds:F0}");
        }

        Console.WriteLine($"bulk stack={stack} transport={transport} chunk={chunk} ms-per-256MiB:{line}");
    }

    private static void PrintHandshakeCold(StackKind stack, TransportKind transport, int blocks)
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        var line = new System.Text.StringBuilder();
        for (int block = 0; block < blocks; block++)
        {
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
            {
                using OpenedConnection connection = TlsBenchHarness.Open(stack, transport, certificate, gear: null);
            }

            watch.Stop();
            line.Append($" {watch.Elapsed.TotalMicroseconds / 20:F0}");
        }

        Console.WriteLine($"handshake-cold stack={stack} transport={transport} us-per-handshake-by-block-of-20:{line}");
    }

    private static void PrintHandshakeLoop(StackKind stack, TransportKind transport, int seconds)
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        for (int i = 0; i < 200; i++)
        {
            using OpenedConnection warm = TlsBenchHarness.Open(stack, transport, certificate, gear: null);
        }

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        int count = 0;
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            using OpenedConnection connection = TlsBenchHarness.Open(stack, transport, certificate, gear: null);
            count++;
        }

        watch.Stop();
        Console.WriteLine($"handshake-loop stack={stack} transport={transport} count={count} us-per-handshake={watch.Elapsed.TotalMicroseconds / count:F1} client-thread-bytes-per-handshake={(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / count}");
    }

    private static void PrintLadder()
    {
        Span<byte> scalar = stackalloc byte[32];
        Span<byte> point = stackalloc byte[32];
        Span<byte> output = stackalloc byte[32];
        RandomNumberGenerator.Fill(scalar);
        point[0] = 9;
        X25519.ScalarMult(scalar, point, output);
        var warmup = Stopwatch.StartNew();
        while (warmup.ElapsedMilliseconds < 1500)
        {
            X25519.ScalarMult(scalar, point, output);
        }

        var watch = Stopwatch.StartNew();
        const int count = 2000;
        for (int i = 0; i < count; i++)
        {
            X25519.ScalarMult(scalar, point, output);
        }

        watch.Stop();
        Console.WriteLine($"ladder calls={count} us-per-call={watch.Elapsed.TotalMicroseconds / count:F0} first={output[0]}");
    }

    private static void PrintQuic()
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        var watch = Stopwatch.StartNew();
        QuicBenchHarness.Handshake(StackKind.Managed, certificate).GetAwaiter().GetResult();
        watch.Stop();
        Console.WriteLine($"managed handshake ms={watch.Elapsed.TotalMilliseconds:F1}");
        watch.Restart();
        using var stop = new CancellationTokenSource();
        QuicBenchHarness.Opened opened = QuicBenchHarness.Open(StackKind.Managed, certificate).GetAwaiter().GetResult();
        Task echo = QuicBenchHarness.Echo(opened, stop.Token);
        byte[] payload = new byte[QuicBenchHarness.SmallBytes];
        for (int i = 0; i < 50; i++)
        {
            QuicBenchHarness.Exchange(opened, payload).GetAwaiter().GetResult();
        }

        stop.Cancel();
        opened.DisposeAsync().AsTask().GetAwaiter().GetResult();
        echo.GetAwaiter().GetResult();
        watch.Stop();
        Console.WriteLine($"managed small-50 ms={watch.Elapsed.TotalMilliseconds:F1}");
        watch.Restart();
        QuicBenchHarness.Opened bulk = QuicBenchHarness.Open(StackKind.Managed, certificate).GetAwaiter().GetResult();
        QuicBenchHarness.Transfer(bulk, new byte[QuicBenchHarness.ChunkBytes], QuicBenchHarness.BulkBytes).GetAwaiter().GetResult();
        bulk.DisposeAsync().AsTask().GetAwaiter().GetResult();
        watch.Stop();
        Console.WriteLine($"managed bulk-1MiB ms={watch.Elapsed.TotalMilliseconds:F1}");
        if (!QuicBenchHarness.PlatformListenerAllowed)
        {
            return;
        }

        watch.Restart();
        QuicBenchHarness.Handshake(StackKind.Platform, certificate).GetAwaiter().GetResult();
        watch.Stop();
        Console.WriteLine($"platform handshake ms={watch.Elapsed.TotalMilliseconds:F1}");
        watch.Restart();
        using var platformStop = new CancellationTokenSource();
        QuicBenchHarness.Opened platform = QuicBenchHarness.Open(StackKind.Platform, certificate).GetAwaiter().GetResult();
        Task platformEcho = QuicBenchHarness.Echo(platform, platformStop.Token);
        for (int i = 0; i < 50; i++)
        {
            QuicBenchHarness.Exchange(platform, payload).GetAwaiter().GetResult();
        }

        platformStop.Cancel();
        platform.DisposeAsync().AsTask().GetAwaiter().GetResult();
        platformEcho.GetAwaiter().GetResult();
        watch.Stop();
        Console.WriteLine($"platform small-50 ms={watch.Elapsed.TotalMilliseconds:F1}");
        watch.Restart();
        QuicBenchHarness.Opened platformBulk = QuicBenchHarness.Open(StackKind.Platform, certificate).GetAwaiter().GetResult();
        QuicBenchHarness.Transfer(platformBulk, new byte[QuicBenchHarness.ChunkBytes], QuicBenchHarness.BulkBytes).GetAwaiter().GetResult();
        platformBulk.DisposeAsync().AsTask().GetAwaiter().GetResult();
        watch.Stop();
        Console.WriteLine($"platform bulk-1MiB ms={watch.Elapsed.TotalMilliseconds:F1}");
    }

    private static void PrintMachine()
    {
        Console.WriteLine($"machine os={Environment.OSVersion} processors={Environment.ProcessorCount} sdk-runtime={Environment.Version} 64bit={Environment.Is64BitProcess}");
        Console.WriteLine($"power={ReadPowerPlan()}");
    }

    private static void PrintAllocations()
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        var payload = new byte[16 * 1024];
        foreach (TransportKind transport in new[] { TransportKind.Memory, TransportKind.Loopback })
        {
            foreach (StackKind stack in new[] { StackKind.Platform, StackKind.Managed })
            {
                PrintOneAllocation(certificate, payload, transport, stack);
            }
        }
    }

    private static void PrintOneAllocation(X509Certificate2 certificate, byte[] payload, TransportKind transport, StackKind stack)
    {
            using OpenedConnection connection = TlsBenchHarness.Open(stack, transport, certificate, gear: null);
            var echo = new Thread(() =>
            {
                var buffer = new byte[16 * 1024];
                try
                {
                    while (true)
                    {
                        int count = connection.Server.Read(buffer, 0, buffer.Length);
                        if (count == 0)
                        {
                            return;
                        }

                        connection.Server.Write(buffer, 0, count);
                    }
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (TimeoutException)
                {
                }
            })
            {
                IsBackground = true,
            };
            echo.Start();
            connection.Client.Write(payload);
            ReadFull(connection.Client, payload);
            long beforeWrite = GC.GetAllocatedBytesForCurrentThread();
            connection.Client.Write(payload);
            long writeBytes = GC.GetAllocatedBytesForCurrentThread() - beforeWrite;
            long beforeRead = GC.GetAllocatedBytesForCurrentThread();
            ReadFull(connection.Client, payload);
            long readBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRead;
            Console.WriteLine($"alloc transport={transport} stack={stack} write={writeBytes} read={readBytes}");
            connection.Dispose();
            echo.Join();
    }

    private static void PrintRsa()
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateRsa();
        try
        {
            using OpenedConnection connection = TlsBenchHarness.Open(StackKind.Managed, TransportKind.Memory, certificate, gear: null);
            Console.WriteLine("rsa managed-to-managed=completed");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"rsa managed-to-managed=failed {ex.GetType().Name}: {ex.Message}");
        }

        long platform = TimeOne(StackKind.Platform, certificate);
        Console.WriteLine($"rsa platform-full-handshake-us={platform}");
    }

    private static void PrintResume()
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        using var gear = new SessionGear();
        using (OpenedConnection primed = TlsBenchHarness.Open(StackKind.Managed, TransportKind.Memory, certificate, gear))
        {
            TlsBenchHarness.Exchange(primed.Client, primed.Server, new byte[1]);
        }

        using OpenedConnection resumed = TlsBenchHarness.Open(StackKind.Managed, TransportKind.Memory, certificate, gear);
        Console.WriteLine($"resume managed={resumed.Resumed}");
    }

    private static void PrintIdle(int count)
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        foreach (StackKind stack in new[] { StackKind.Platform, StackKind.Managed })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
            long workingBefore = Process.GetCurrentProcess().WorkingSet64;
            var held = new List<OpenedConnection>(count);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    held.Add(TlsBenchHarness.Open(stack, TransportKind.Memory, certificate, gear: null));
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                long memoryAfter = GC.GetTotalMemory(forceFullCollection: true);
                long workingAfter = Process.GetCurrentProcess().WorkingSet64;
                Console.WriteLine($"idle stack={stack} count={count} gc-bytes-per-connection={(memoryAfter - memoryBefore) / count} working-set-delta={workingAfter - workingBefore}");
            }
            finally
            {
                foreach (OpenedConnection connection in held)
                {
                    connection.Dispose();
                }
            }
        }
    }

    private static void PrintStorm(int count)
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        foreach (StackKind stack in new[] { StackKind.Platform, StackKind.Managed })
        {
            using OpenedConnection quiet = TlsBenchHarness.Open(stack, TransportKind.Memory, certificate, gear: null);
            var payload = new byte[100];
            var latencies = new long[32];
            Exception? stormError = null;
            int started = 0;
            var gate = new ManualResetEventSlim(false);
            var threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                threads[i] = new Thread(() =>
                {
                    gate.Wait();
                    try
                    {
                        using OpenedConnection connection = TlsBenchHarness.Open(stack, TransportKind.Memory, certificate, gear: null);
                        Interlocked.Increment(ref started);
                    }
                    catch (Exception ex)
                    {
                        stormError ??= ex;
                    }
                });
                threads[i].IsBackground = true;
                threads[i].Start();
            }

            gate.Set();
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < latencies.Length; i++)
            {
                long start = watch.ElapsedTicks;
                TlsBenchHarness.Exchange(quiet.Client, quiet.Server, payload);
                latencies[i] = watch.ElapsedTicks - start;
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            Array.Sort(latencies);
            long p99 = latencies[(int)(latencies.Length * 0.99)];
            double us = p99 * 1_000_000.0 / Stopwatch.Frequency;
            Console.WriteLine($"storm stack={stack} requested={count} completed={Volatile.Read(ref started)} quiet-p99-us={us:F0} error={(stormError is null ? "none" : stormError.GetType().Name)}");
        }
    }

    private static void ReadFull(Stream source, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = source.Read(buffer, read, buffer.Length - read);
            if (count == 0)
            {
                throw new EndOfStreamException("The exchange ended early.");
            }

            read += count;
        }
    }

    private static long TimeOne(StackKind stack, X509Certificate2 certificate)
    {
        var watch = Stopwatch.StartNew();
        using OpenedConnection connection = TlsBenchHarness.Open(stack, TransportKind.Memory, certificate, gear: null);
        return (long)(watch.Elapsed.TotalMicroseconds);
    }

    private static string ReadPowerPlan()
    {
        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = "powercfg",
                Arguments = "/getactivescheme",
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            process.Start();
            string text = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return text.Length == 0 ? "unknown" : text;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }
}
