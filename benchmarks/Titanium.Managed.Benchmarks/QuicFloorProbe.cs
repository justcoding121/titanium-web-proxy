using System;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// The floor under the managed QUIC bulk cell: the same socket path a managed connection uses, plus AES-GCM, and
/// nothing else. No QUIC framing, no loss recovery, no streams, no flow control, no acknowledgement policy.
/// <para>
/// One transfer seals <c>datagrams</c> datagrams of <c>size</c> bytes and sends each with the batch send the managed
/// connection uses (one <c>sendmmsg</c> with a segmentation control message on Linux, one send per datagram on Windows).
/// The peer opens what it received and echoes it back, and the sending side reads and opens the echo the way the managed
/// listener does (<see cref="UdpSocketTransport.ReceiveAsync(Memory{byte}, CancellationToken)"/> followed by a
/// <see cref="UdpSocketTransport.ReceiveQueued(int)"/> drain). That is the wire volume and the AEAD count of one 64 KiB
/// bulk transfer plus its echo, with the framing, the acknowledgements, the stream bookkeeping, and the reader wake-ups
/// removed.
/// </para>
/// <para>
/// The two directions overlap, as they do in the real cell, which is why this is a floor and not an estimate. At most
/// <see cref="Window"/> datagrams are left unanswered: a burst larger than the default receive buffer would be dropped
/// on Windows, and a dropped datagram would turn the measurement into a timeout instead of a number.
/// </para>
/// </summary>
internal static class QuicFloorProbe
{
    private const int TagSize = 16;

    private const int SequenceSize = 8;

    private const int ReceiveSlice = 65536;

    // Half the window is drained at a time, so a wake always has an echo to read and never more than a buffer holds.
    private const int Window = 16;

    private static readonly TimeSpan TransferBudget = TimeSpan.FromSeconds(30);

    // The shapes measured on the wire in Phase B1. The managed arm sends 56 datagrams of 1200 bytes for one 64 KiB
    // transfer. The platform stack sends 1472-byte GSO segments (about 48 data datagrams per transfer, largest datagram
    // 1476), so 48 of 1472 is its measured shape.
    private static readonly (int Datagrams, int Size)[] Shapes = [(56, 1200), (48, 1472)];

    internal static void Run(int seconds, int warmup)
    {
        foreach ((int datagrams, int size) in Shapes)
        {
            RunOne(datagrams, size, seconds, warmup);
        }
    }

    private static void Seal(AesGcm key, Span<byte> datagram, int plaintext, long sequence)
    {
        BitConverter.TryWriteBytes(datagram, sequence);
        Span<byte> nonce = stackalloc byte[12];
        BitConverter.TryWriteBytes(nonce[4..], sequence);
        Span<byte> body = datagram.Slice(SequenceSize, plaintext);
        key.Encrypt(nonce, body, body, datagram[^TagSize..], default);
    }

    private static void Open(AesGcm key, ReadOnlySpan<byte> datagram, int plaintext, Span<byte> opened)
    {
        long sequence = BitConverter.ToInt64(datagram);
        Span<byte> nonce = stackalloc byte[12];
        BitConverter.TryWriteBytes(nonce[4..], sequence);
        key.Decrypt(nonce, datagram.Slice(SequenceSize, plaintext), datagram[^TagSize..], opened.Slice(0, plaintext), default);
    }

    /// <summary>
    /// Opens up to <paramref name="wanted"/> datagrams that have arrived. When none are queued this waits for one if
    /// <paramref name="block"/> is set, and otherwise returns 0 at once. Returns how many were opened.
    /// </summary>
    private static int Drain(UdpSocketTransport transport, byte[] receive, byte[] opened, AesGcm key, int plaintext, int wanted, bool block, CancellationToken cancellationToken)
    {
        int got = 0;
        int queued = transport.ReceiveQueued(wanted);
        if (queued > 0)
        {
            try
            {
                for (int i = 0; i < queued; i++)
                {
                    Open(key, transport.QueuedDatagram(i), plaintext, opened);
                    got++;
                }
            }
            finally
            {
                transport.ReleaseQueued();
            }
        }
        else if (block)
        {
            UdpReceived first;
            try
            {
                first = transport.ReceiveAsync(receive, cancellationToken).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return 0;
            }

            Open(key, receive.AsSpan(0, first.Count), plaintext, opened);
            got = 1;
        }

        while (got < wanted)
        {
            int more = transport.ReceiveQueued(wanted - got);
            if (more <= 0)
            {
                break;
            }

            try
            {
                for (int i = 0; i < more; i++)
                {
                    Open(key, transport.QueuedDatagram(i), plaintext, opened);
                }
            }
            finally
            {
                transport.ReleaseQueued();
            }

            got += more;
        }

        return got;
    }

    private static void RunOne(int datagrams, int size, int seconds, int warmup)
    {
        int plaintext = size - SequenceSize - TagSize;
        // Four instances, one per direction per side, so no cipher is entered by two threads at once. That is the shape
        // the managed protector has: one cipher per direction.
        using var clientSeal = new AesGcm(new byte[32], TagSize);
        using var serverOpenKey = new AesGcm(new byte[32], TagSize);
        using var serverSeal = new AesGcm(new byte[32], TagSize);
        using var clientOpenKey = new AesGcm(new byte[32], TagSize);
        using var client = new UdpSocketTransport();
        using var server = new UdpSocketTransport();
        IPEndPoint serverEndPoint = server.LocalEndpoint;
        IPEndPoint clientEndPoint = client.LocalEndpoint;

        byte[] clientFlight = GC.AllocateUninitializedArray<byte>(datagrams * size);
        byte[] serverFlight = GC.AllocateUninitializedArray<byte>(Window * size);
        byte[] clientReceive = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        byte[] serverReceive = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        byte[] clientOpened = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        byte[] serverOpened = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        var clientViews = new ReadOnlyMemory<byte>[1];
        var serverViews = new ReadOnlyMemory<byte>[Window];
        for (int i = 0; i < Window; i++)
        {
            serverViews[i] = serverFlight.AsMemory(i * size, size);
        }

        long echoSequence = 0;
        using var stop = new CancellationTokenSource();
        Task peer = Task.Run(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    int taken = Drain(server, serverReceive, serverOpened, serverOpenKey, plaintext, Window, block: true, stop.Token);
                    if (taken == 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < taken; i++)
                    {
                        Seal(serverSeal, serverFlight.AsSpan(i * size, size), plaintext, Interlocked.Increment(ref echoSequence));
                    }

                    server.SendBatchAsync(serverViews.AsMemory(0, taken), clientEndPoint, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
            }
        });

        long sendSequence = 0;
        void One()
        {
            using var budget = new CancellationTokenSource(TransferBudget);
            int received = 0;
            for (int sent = 0; sent < datagrams; sent++)
            {
                Seal(clientSeal, clientFlight.AsSpan(sent * size, size), plaintext, ++sendSequence);
                clientViews[0] = clientFlight.AsMemory(sent * size, size);
                client.SendBatchAsync(clientViews, serverEndPoint, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                if ((sent + 1) % (Window / 2) == 0)
                {
                    received += Drain(client, clientReceive, clientOpened, clientOpenKey, plaintext, datagrams - received, block: false, budget.Token);
                }

                if (sent - received >= Window)
                {
                    received += Drain(client, clientReceive, clientOpened, clientOpenKey, plaintext, datagrams - received, block: true, budget.Token);
                }
            }

            while (received < datagrams)
            {
                int got = Drain(client, clientReceive, clientOpened, clientOpenKey, plaintext, datagrams - received, block: true, budget.Token);
                if (got == 0)
                {
                    throw new TimeoutException($"The floor probe received {received} of {datagrams} datagrams of {size} bytes within {TransferBudget.TotalSeconds:F0} seconds.");
                }

                received += got;
            }
        }

        // Warm the send path, the cipher, and the peer before the measurement.
        for (int i = 0; i < warmup; i++)
        {
            One();
        }

        long allocatedBefore = GC.GetTotalAllocatedBytes();
        int gcBefore = GC.CollectionCount(0);
        var watch = Stopwatch.StartNew();
        int count = 0;
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            One();
            count++;
        }

        watch.Stop();
        long allocated = GC.GetTotalAllocatedBytes() - allocatedBefore;
        int collections = GC.CollectionCount(0) - gcBefore;
        double perTransfer = count == 0 ? double.NaN : watch.Elapsed.TotalMicroseconds / count;
        Console.WriteLine(
            $"quic-floor datagrams={datagrams} size={size} window={Window} bytes-on-the-wire-per-transfer={2 * datagrams * size} transfers={count} "
            + $"us-per-transfer={perTransfer:F1} ns-per-datagram={(count == 0 ? 0 : perTransfer * 1000 / (2 * datagrams)):F0} "
            + $"all-thread-bytes-per-transfer={(count == 0 ? 0 : allocated / count)} gen0-collections={collections}");
        stop.Cancel();
        try
        {
            peer.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }
}
