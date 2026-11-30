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
/// One transfer seals <c>datagrams</c> datagrams of <c>size</c> bytes, sends them with the batch send the managed
/// connection uses (one <c>sendmmsg</c> with a segmentation control message on Linux, one send per datagram on
/// Windows), receives them the way the managed listener does
/// (<see cref="UdpSocketTransport.ReceiveAsync(Memory{byte}, CancellationToken)"/> followed by a
/// <see cref="UdpSocketTransport.ReceiveQueued(int)"/> drain), and opens each one. The peer echoes what it received, so
/// one transfer is the wire volume and the AEAD count of one 64 KiB bulk transfer with the framing, the
/// acknowledgements, the stream bookkeeping, and the wake-ups removed.
/// </para>
/// <para>
/// Datagrams leave in flights of <see cref="FlightDatagrams"/>, which is the shape the real cell has: one
/// <c>WriteAsync</c> of 8 KiB stages about seven datagrams and then flushes. A single 67 KB burst is not the shape the
/// managed path sends, and on Windows the default receive buffer drops it. A transfer that does not complete inside
/// <see cref="TransferBudget"/> fails loudly instead of hanging.
/// </para>
/// </summary>
internal static class QuicFloorProbe
{
    private const int TagSize = 16;

    private const int SequenceSize = 8;

    private const int ReceiveSlice = 65536;

    private const int MaxDrain = 32;

    private const int FlightDatagrams = 8;

    private static readonly TimeSpan TransferBudget = TimeSpan.FromSeconds(60);

    // The shapes measured on the wire in Phase B1. The managed arm sends 56 datagrams of 1200 bytes for one 64 KiB
    // transfer. The platform stack sends 1472-byte segments in one GSO call (about 48 data datagrams per transfer,
    // largest datagram 1476), so 48 of 1472 is its measured shape.
    private static readonly (int Datagrams, int Size)[] Shapes = [(56, 1200), (48, 1472)];

    internal static void Run(int seconds, int warmup)
    {
        foreach ((int datagrams, int size) in Shapes)
        {
            RunOne(datagrams, size, seconds, warmup);
        }
    }

    private static void Seal(AesGcm key, byte[] flight, int index, int size, int plaintext, long sequence)
    {
        Span<byte> datagram = flight.AsSpan(index * size, size);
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
    /// Takes up to <paramref name="wanted"/> datagrams that are already queued, one wake plus one batch drain, and opens
    /// each into <paramref name="opened"/>. Returns how many it took. Datagrams that have not arrived yet are not waited
    /// for, so the caller decides when a transfer is short.
    /// </summary>
    private static int Drain(UdpSocketTransport transport, byte[] receive, byte[] opened, AesGcm key, int wanted, int plaintext)
    {
        int queued = transport.ReceiveQueued(wanted);
        if (queued > 0)
        {
            try
            {
                for (int i = 0; i < queued; i++)
                {
                    Open(key, transport.QueuedDatagram(i), plaintext, opened);
                }
            }
            finally
            {
                transport.ReleaseQueued();
            }

            return queued;
        }

        UdpReceived first = transport.ReceiveAsync(receive, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Open(key, receive.AsSpan(0, first.Count), plaintext, opened);
        int got = 1;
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
        using var key = new AesGcm(new byte[32], TagSize);
        using var stop = new CancellationTokenSource();
        using var server = new UdpSocketTransport();
        using var client = new UdpSocketTransport();
        IPEndPoint serverEndPoint = server.LocalEndpoint;
        IPEndPoint clientEndPoint = client.LocalEndpoint;

        // Flights are sealed in place, so a send allocates nothing after the first call.
        byte[] clientFlight = GC.AllocateUninitializedArray<byte>(FlightDatagrams * size);
        byte[] serverFlight = GC.AllocateUninitializedArray<byte>(FlightDatagrams * size);
        byte[] clientReceive = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        byte[] serverReceive = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        byte[] clientOpen = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        byte[] serverOpen = GC.AllocateUninitializedArray<byte>(ReceiveSlice);
        var clientViews = new ReadOnlyMemory<byte>[FlightDatagrams];
        var serverViews = new ReadOnlyMemory<byte>[FlightDatagrams];
        for (int i = 0; i < FlightDatagrams; i++)
        {
            clientViews[i] = clientFlight.AsMemory(i * size, size);
            serverViews[i] = serverFlight.AsMemory(i * size, size);
        }

        long echoSequence = 0;
        Task echo = Task.Run(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    int taken = Drain(server, serverReceive, serverOpen, key, FlightDatagrams, plaintext);
                    for (int i = 0; i < taken; i++)
                    {
                        Seal(key, serverFlight, i, size, plaintext, Interlocked.Increment(ref echoSequence));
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
            int sent = 0;
            int received = 0;
            while (received < datagrams)
            {
                if (sent < datagrams)
                {
                    int flight = Math.Min(FlightDatagrams, datagrams - sent);
                    for (int i = 0; i < flight; i++)
                    {
                        Seal(key, clientFlight, i, size, plaintext, ++sendSequence);
                    }

                    client.SendBatchAsync(clientViews.AsMemory(0, flight), serverEndPoint, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                    sent += flight;
                }

                int got = Drain(client, clientReceive, clientOpen, key, datagrams - received, plaintext);
                if (got == 0)
                {
                    throw new TimeoutException($"The floor probe stopped receiving at {received} of {datagrams} datagrams of {size} bytes.");
                }

                received += got;
            }
        }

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
            $"quic-floor datagrams={datagrams} size={size} flight={FlightDatagrams} bytes-on-the-wire-per-transfer={2 * datagrams * size} transfers={count} "
            + $"us-per-transfer={perTransfer:F1} ns-per-datagram={(count == 0 ? 0 : perTransfer * 1000 / (2 * datagrams)):F0} "
            + $"all-thread-bytes-per-transfer={(count == 0 ? 0 : allocated / count)} gen0-collections={collections}");
        stop.Cancel();
        try
        {
            echo.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }
}
