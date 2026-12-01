using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Net.Uring;

[assembly: DoNotParallelize]

namespace Titanium.Net.Uring.Tests;

[TestClass]
public sealed class UringEngineTests
{
    private string? _saved;

    private string? _savedRings;

    [TestInitialize]
    public void Setup()
    {
        _saved = Environment.GetEnvironmentVariable(UringEngine.EnvironmentVariable);
        _savedRings = Environment.GetEnvironmentVariable(UringEngine.RingCountVariable);
        UringEngine.ResetForTests();
    }

    [TestCleanup]
    public void Cleanup()
    {
        UringEngine.ResetForTests();
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, _saved);
        Environment.SetEnvironmentVariable(UringEngine.RingCountVariable, _savedRings);
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("io_uring is Linux only.");
        }
    }

    private static void TurnOn(string? rings = null)
    {
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "1");
        Environment.SetEnvironmentVariable(UringEngine.RingCountVariable, rings);
        UringEngine.ResetForTests();
        if (!UringEngine.IsEnabled)
        {
            Assert.Inconclusive("The kernel did not accept the engine: " + UringEngine.DisabledReason);
        }
    }

    private static async Task<(Socket Client, Socket Server, Socket Listener)> PairAsync(CancellationToken token)
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(16);
        var endpoint = (IPEndPoint)listener.LocalEndPoint!;
        ValueTask<Socket> accepting = UringEngine.AcceptAsync(listener, token);
        Socket client = await UringEngine.ConnectAsync(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), endpoint.Address, endpoint.Port, token);
        Socket server = await accepting;
        return (client, server, listener);
    }

    [TestMethod]
    public void OffByDefaultAndWhenZero()
    {
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, null);
        UringEngine.ResetForTests();
        Assert.IsFalse(UringEngine.IsEnabled);
        Assert.IsNull(UringEngine.DisabledReason);
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "0");
        UringEngine.ResetForTests();
        Assert.IsFalse(UringEngine.IsEnabled);
    }

    [TestMethod]
    public void OtherPlatformsStayOnThePortablePath()
    {
        if (OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("This case is for platforms that are not Linux.");
        }

        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "1");
        UringEngine.ResetForTests();
        Assert.IsFalse(UringEngine.IsEnabled);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Assert.IsNull(UringEngine.TryCreateStream(socket, ownsSocket: false));
    }

    [TestMethod]
    public void ProbeRefusesWhenTheRingCannotBeCreated()
    {
        RequireLinux();
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "1");
        UringEngine.ResetForTests();
        UringEngine.SimulateRingFailure = true;
        Assert.IsFalse(UringEngine.IsEnabled);
        StringAssert.Contains(UringEngine.DisabledReason, "io_uring_setup");
        Assert.AreEqual(0, UringEngine.RingCount);
    }

    [TestMethod]
    public void ProbeRefusesWhenTheRegisteredBufferCannotBePinned()
    {
        RequireLinux();
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "1");
        UringEngine.ResetForTests();
        UringEngine.SimulateRegisterFailure = true;
        Assert.IsFalse(UringEngine.IsEnabled);
        StringAssert.Contains(UringEngine.DisabledReason, "pinned");
    }

    [TestMethod]
    public void ProbeRefusesWhenTheLoopbackProbeFails()
    {
        RequireLinux();
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "1");
        UringEngine.ResetForTests();
        UringEngine.SimulateProbeFailure = true;
        Assert.IsFalse(UringEngine.IsEnabled);
        Assert.IsNotNull(UringEngine.DisabledReason);
    }

    [TestMethod]
    public async Task RefusedProbeFallsBackToTheFrameworkSocketPath()
    {
        RequireLinux();
        Environment.SetEnvironmentVariable(UringEngine.EnvironmentVariable, "1");
        UringEngine.ResetForTests();
        UringEngine.SimulateRingFailure = true;
        Assert.IsFalse(UringEngine.IsEnabled);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        Task connecting = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using Socket accepted = await listener.AcceptSocketAsync();
        await connecting;

        // With the engine refused the proxy gets no ring stream and builds the stream it always built.
        Assert.IsNull(UringEngine.TryCreateStream(accepted, ownsSocket: false));
        Assert.IsNull(UringEngine.TryWaitReadable(accepted, CancellationToken.None));
        await using var portable = new NetworkStream(accepted, ownsSocket: false);
        await client.GetStream().WriteAsync(new byte[] { 7, 8, 9 });
        byte[] buffer = new byte[8];
        Assert.AreEqual(3, await portable.ReadAsync(buffer));
        Assert.AreEqual(9, buffer[2]);
    }

    [TestMethod]
    public async Task BytesCrossTheRingBothWays()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            Stream cs = UringEngine.TryCreateStream(client, ownsSocket: true)!;
            Stream ss = UringEngine.TryCreateStream(server, ownsSocket: true)!;
            Assert.IsInstanceOfType<NetworkStream>(cs);
            byte[] hello = [1, 2, 3, 4, 5];
            await cs.WriteAsync(hello, cancel.Token);
            byte[] buffer = new byte[64];
            int read = await ss.ReadAsync(buffer, cancel.Token);
            CollectionAssert.AreEqual(hello, buffer.AsSpan(0, read).ToArray());
            await ss.WriteAsync(new byte[] { 9, 9 }, cancel.Token);
            read = await cs.ReadAsync(buffer, cancel.Token);
            Assert.AreEqual(2, read);
            await cs.DisposeAsync();
            await ss.DisposeAsync();
            UringEngine.StopListening(listener);
        }
    }

    [TestMethod]
    public async Task ALargeWriteArrivesInOrderAndWhole()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            Stream cs = UringEngine.TryCreateStream(client, ownsSocket: true)!;
            Stream ss = UringEngine.TryCreateStream(server, ownsSocket: true)!;
            byte[] payload = new byte[3 * 1024 * 1024 + 123];
            new Random(5).NextBytes(payload);
            Task writer = Task.Run(async () =>
            {
                // Mixed sizes: small slots, large slots, and the pinned overflow, queued back to back.
                int offset = 0;
                int[] sizes = [1, 100, 4096, 4097, 30000, 32768, 32769, 300000];
                int turn = 0;
                while (offset < payload.Length)
                {
                    int size = Math.Min(sizes[turn++ % sizes.Length], payload.Length - offset);
                    await cs.WriteAsync(payload.AsMemory(offset, size), cancel.Token);
                    offset += size;
                }
            });
            byte[] received = new byte[payload.Length];
            int total = 0;
            while (total < received.Length)
            {
                int read = await ss.ReadAsync(received.AsMemory(total), cancel.Token);
                Assert.IsTrue(read > 0, "The stream ended early.");
                total += read;
            }

            await writer;
            Assert.IsTrue(payload.AsSpan().SequenceEqual(received));
            await cs.DisposeAsync();
            await ss.DisposeAsync();
            UringEngine.StopListening(listener);
        }
    }

    [TestMethod]
    public async Task ManyConnectionsEchoConcurrently()
    {
        RequireLinux();
        TurnOn("2");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(128);
        var endpoint = (IPEndPoint)listener.LocalEndPoint!;
        Task serve = Task.Run(async () =>
        {
            for (int i = 0; i < 64; i++)
            {
                Socket accepted = await UringEngine.AcceptAsync(listener, cancel.Token);
                _ = EchoAsync(UringEngine.TryCreateStream(accepted, ownsSocket: true)!, cancel.Token);
            }
        });

        Task[] clients = new Task[64];
        for (int i = 0; i < clients.Length; i++)
        {
            int id = i;
            clients[i] = Task.Run(async () =>
            {
                using var raw = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await raw.ConnectAsync(endpoint, cancel.Token);
                await using var stream = new NetworkStream(raw, ownsSocket: false);
                byte[] message = new byte[200 + id];
                new Random(id).NextBytes(message);
                byte[] back = new byte[message.Length];
                for (int round = 0; round < 20; round++)
                {
                    await stream.WriteAsync(message, cancel.Token);
                    int total = 0;
                    while (total < back.Length)
                    {
                        int read = await stream.ReadAsync(back.AsMemory(total), cancel.Token);
                        Assert.IsTrue(read > 0);
                        total += read;
                    }

                    CollectionAssert.AreEqual(message, back);
                }
            });
        }

        await Task.WhenAll(clients);
        await serve;
        UringEngine.StopListening(listener);
    }

    private static async Task EchoAsync(Stream stream, CancellationToken token)
    {
        byte[] buffer = new byte[4096];
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, token);
                if (read == 0)
                {
                    break;
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), token);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away.
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ACancelledReadEndsWithoutTouchingTheNextOne()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            Stream cs = UringEngine.TryCreateStream(client, ownsSocket: true)!;
            Stream ss = UringEngine.TryCreateStream(server, ownsSocket: true)!;
            using var stop = new CancellationTokenSource();
            ValueTask<int> pending = cs.ReadAsync(new byte[16], stop.Token);
            await Task.Delay(50);
            Assert.IsFalse(pending.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await pending);

            // The same connection reads normally afterwards.
            await ss.WriteAsync(new byte[] { 4, 2 }, cancel.Token);
            byte[] buffer = new byte[16];
            int read = await cs.ReadAsync(buffer, cancel.Token);
            Assert.AreEqual(2, read);
            Assert.AreEqual(2, buffer[1]);
            await cs.DisposeAsync();
            await ss.DisposeAsync();
            UringEngine.StopListening(listener);
        }
    }

    [TestMethod]
    public async Task WritesQueuedBeforeDisposeReachThePeerBeforeTheClose()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            Stream cs = UringEngine.TryCreateStream(client, ownsSocket: true)!;
            byte[] payload = new byte[100_000];
            new Random(11).NextBytes(payload);
            await cs.WriteAsync(payload, cancel.Token);
            await cs.DisposeAsync();

            using var plain = new NetworkStream(server, ownsSocket: true);
            byte[] received = new byte[payload.Length];
            int total = 0;
            while (total < received.Length)
            {
                int read = await plain.ReadAsync(received.AsMemory(total), cancel.Token);
                Assert.IsTrue(read > 0, "The peer saw the close before all the bytes.");
                total += read;
            }

            Assert.IsTrue(payload.AsSpan().SequenceEqual(received));
            Assert.AreEqual(0, await plain.ReadAsync(new byte[4], cancel.Token));
            UringEngine.StopListening(listener);
        }
    }

    [TestMethod]
    public async Task StoppingTheAcceptFreesThePort()
    {
        RequireLinux();
        TurnOn();
        var first = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        first.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        first.Listen(8);
        int port = ((IPEndPoint)first.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource();
        ValueTask<Socket> accepting = UringEngine.AcceptAsync(first, stop.Token);
        await Task.Delay(100);
        stop.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await accepting);
        first.Dispose();

        // The kernel has let go of the listening socket, so the port binds again at once.
        using var second = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        second.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        second.Bind(new IPEndPoint(IPAddress.Loopback, port));
        second.Listen(1);
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await probe.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port));
        Assert.IsTrue(probe.Connected);
    }

    [TestMethod]
    public async Task ReadinessWaitDoesNotTakeBytes()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            Task<int>? wait = UringEngine.TryWaitReadable(server, cancel.Token);
            Assert.IsNotNull(wait);
            await Task.Delay(30);
            Assert.IsFalse(wait.IsCompleted);
            Stream cs = UringEngine.TryCreateStream(client, ownsSocket: true)!;
            await cs.WriteAsync(new byte[] { 1, 2, 3 }, cancel.Token);
            Assert.AreEqual(0, await wait);
            Stream ss = UringEngine.TryCreateStream(server, ownsSocket: true)!;
            byte[] buffer = new byte[8];
            Assert.AreEqual(3, await ss.ReadAsync(buffer, cancel.Token));
            await cs.DisposeAsync();
            await ss.DisposeAsync();
            UringEngine.StopListening(listener);
        }
    }

    [TestMethod]
    public async Task APeerThatDoesNotReadHoldsTheWriterBack()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            try
            {
                Stream cs = UringEngine.TryCreateStream(client, ownsSocket: true)!;
                byte[] block = new byte[64 * 1024];
                long written = 0;
                Task writer = Task.Run(async () =>
                {
                    for (int i = 0; i < 1024; i++)
                    {
                        await cs.WriteAsync(block, cancel.Token);
                        Interlocked.Add(ref written, block.Length);
                    }
                });

                // Nothing reads the server side, so the writer must stall long before 64 MiB, at the socket buffers plus the engine's bounded queue.
                await Task.Delay(1500);
                Assert.IsFalse(writer.IsCompleted, "The writer finished 64 MiB into a peer that read nothing.");
                Assert.IsTrue(Interlocked.Read(ref written) < 32L * 1024 * 1024, "The writer got " + written + " bytes ahead of a peer that read nothing.");

                // A peer that starts to read lets it run to the end.
                using var plain = new NetworkStream(server, ownsSocket: true);
                byte[] sink = new byte[128 * 1024];
                long total = 0;
                while (total < 64L * 1024 * 1024)
                {
                    int read = await plain.ReadAsync(sink, cancel.Token);
                    Assert.IsTrue(read > 0);
                    total += read;
                }

                await writer;
                await cs.DisposeAsync();
            }
            finally
            {
                UringEngine.StopListening(listener);
            }
        }
    }

    [TestMethod]
    public async Task ASocketTheOwnerClosesWithoutTellingTheEngineIsReleased()
    {
        RequireLinux();
        TurnOn();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (Socket client, Socket server, Socket listener) = await PairAsync(cancel.Token);
        using (listener)
        {
            try
            {
                Stream ss = UringEngine.TryCreateStream(server, ownsSocket: false)!;
                ValueTask<int> pending = ss.ReadAsync(new byte[8], cancel.Token);
                await Task.Delay(30);
                server.Close();

                // The sweep ends the read and lets the descriptor go, so the peer sees the close.
                Task ended = Task.Run(async () =>
                {
                    try
                    {
                        await pending;
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException or IOException)
                    {
                        // Expected.
                    }
                });
                Assert.AreSame(ended, await Task.WhenAny(ended, Task.Delay(3000)));
                using var plain = new NetworkStream(client, ownsSocket: true);
                try
                {
                    // The framework's own close of a socket with an operation in flight may be an orderly end or a reset; either one shows the peer it is closed.
                    Assert.AreEqual(0, await plain.ReadAsync(new byte[4], cancel.Token));
                }
                catch (IOException)
                {
                    // A reset is a close the peer can see.
                }
            }
            finally
            {
                UringEngine.StopListening(listener);
            }
        }
    }
}
