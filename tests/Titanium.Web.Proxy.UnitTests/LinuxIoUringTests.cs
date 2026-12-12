using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxIoUringTests
{
    [TestMethod]
    public void Abi_MatchesTheVerifiedKernel()
    {
        string[] published =
        [
            "425", "426", "427", "120", "64", "16", "40", "16", "16",
            "0", "9", "10", "14", "26", "27", "2", "32", "1", "2",
        ];
        int[] actual =
        [
            LinuxIoUringNative.SetupNumber,
            LinuxIoUringNative.EnterNumber,
            LinuxIoUringNative.RegisterNumber,
            LinuxIoUringNative.ParamsBytes,
            LinuxIoUringNative.SqeBytes,
            LinuxIoUringNative.CqeBytes,
            LinuxIoUringNative.BufRegBytes,
            LinuxIoUringNative.BufBytes,
            LinuxIoUringNative.RecvMsgOutBytes,
            LinuxIoUringNative.OpNop,
            LinuxIoUringNative.OpSendMsg,
            LinuxIoUringNative.OpRecvMsg,
            LinuxIoUringNative.OpAsyncCancel,
            LinuxIoUringNative.OpSend,
            LinuxIoUringNative.OpRecv,
            LinuxIoUringNative.RecvMultishot,
            LinuxIoUringNative.SqeBufferSelect,
            (int)LinuxIoUringNative.CqeBuffer,
            (int)LinuxIoUringNative.CqeMore,
        ];
        Assert.AreEqual(published.Length, actual.Length);
        for (int i = 0; i < published.Length; i++)
        {
            Assert.AreEqual(int.Parse(published[i], System.Globalization.CultureInfo.InvariantCulture), actual[i]);
        }
        Assert.IsTrue(LinuxIoUringNative.IsSetupMiss(LinuxIoUringNative.Eperm));
        Assert.IsTrue(LinuxIoUringNative.IsSetupMiss(LinuxIoUringNative.Enosys));
        Assert.IsTrue(LinuxIoUringNative.IsSetupMiss(LinuxIoUringNative.Einval));
        Assert.IsTrue(LinuxIoUringNative.IsSetupMiss(LinuxIoUringNative.Enomem));
    }

    [TestMethod]
    public void SimulatedSeccomp_DoesNotThrowAndSkipsSetup()
    {
        Assert.AreEqual(1, LinuxIoUringProbe.RunIsolated(LinuxIoUringNative.Eperm));
        Assert.AreEqual(38, LinuxIoUringProbe.RunIsolated(LinuxIoUringNative.Enosys));
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        int before = LinuxIoUringProbe.CountDescriptors();
        Assert.AreEqual(LinuxIoUringNative.Eperm, LinuxIoUringProbe.RunIsolated(LinuxIoUringNative.Eperm));
        Assert.AreEqual(before, LinuxIoUringProbe.CountDescriptors());
    }

    [TestMethod]
    public void Selection_StaysOffUnlessTheVariableIsOne()
    {
        bool requested = string.Equals(Environment.GetEnvironmentVariable("TITANIUM_IO_URING"), "1", StringComparison.Ordinal);
        if (!OperatingSystem.IsLinux())
        {
            Assert.IsFalse(LinuxIoUringProbe.IsEnvRequested());
            Assert.IsFalse(LinuxIoUringEngine.IsSelected);
            return;
        }

        Assert.AreEqual(requested, LinuxIoUringProbe.IsEnvRequested());
        if (!requested)
        {
            Assert.IsFalse(LinuxIoUringEngine.IsSelected);
        }
    }

    [TestMethod]
    [Timeout(180000)]
    public void Factory_FallsBackWhenSeccompIsSimulated()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The fallback process runs on Linux.");
            return;
        }

        AssertChild(LinuxIoUringNative.Eperm);
        AssertChild(LinuxIoUringNative.Enosys);
        AssertChild(LinuxIoUringNative.Einval);
        AssertChild(LinuxIoUringNative.Enomem);
    }

    [TestMethod]
    public void SimulatedSeccomp_UsesTheFallbackTransport()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux only.");
            return;
        }

        string? raw = Environment.GetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE");
        if (raw != "1" && raw != "38" && raw != "22" && raw != "12")
        {
            Assert.Inconclusive("Started by Factory_FallsBackWhenSeccompIsSimulated.");
            return;
        }

        Assert.IsFalse(LinuxIoUringEngine.IsSelected);
        var (client, server) = Pair();
        using Stream stream = TcpTransportFactory.CreateTcpTransport(client, ownsSocket: true);
        server.Dispose();
        Assert.IsFalse(stream is LinuxIoUringStream);
        if (LinuxEpollEngine.IsEnabled)
        {
            Assert.IsInstanceOfType<LinuxEpollStream>(stream);
        }

        Assert.IsInstanceOfType<ISyscallTransport>(stream);
    }

    [TestMethod]
    [Timeout(60000)]
    public void Probe_AcceptsTheKernelWhenEnabled()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the probe.");
            return;
        }

        int before = LinuxIoUringProbe.CountDescriptors();
        Assert.AreEqual(0, LinuxIoUringProbe.RunIsolated(0), "probe errno");
        Assert.AreEqual(before, LinuxIoUringProbe.CountDescriptors(), "probe descriptor leak");
        Assert.IsTrue(LinuxIoUringEngine.IsSelected);
    }

    [TestMethod]
    [Timeout(120000)]
    public async Task KeepAliveAndStream_RoundTrip()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the stream.");
            return;
        }

        (Socket clientSocket, Socket serverSocket) = Pair();
        await using var client = new LinuxIoUringStream(clientSocket, ownsSocket: true);
        await using var server = new LinuxIoUringStream(serverSocket, ownsSocket: true);
        byte[] ping = [1, 2, 3, 4, 5, 6, 7, 8];
        for (int i = 0; i < 32; i++)
        {
            ping[0] = (byte)i;
            await client.WriteAsync(ping);
            byte[] got = await ReadExactAsync(server, ping.Length);
            CollectionAssert.AreEqual(ping, got);
        }

        byte[] bulk = new byte[2 * 1024 * 1024];
        for (int i = 0; i < bulk.Length; i++)
        {
            bulk[i] = (byte)(i * 17);
        }

        await client.WriteAsync(bulk);
        byte[] echoed = await ReadExactAsync(server, bulk.Length);
        CollectionAssert.AreEqual(bulk, echoed);
    }

    [TestMethod]
    [Timeout(30000)]
    public void SyncReadWriteAndAShortReadTimesOut()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the stream.");
            return;
        }

        (Socket clientSocket, Socket serverSocket) = Pair();
        using var client = new LinuxIoUringStream(clientSocket, ownsSocket: true);
        using var server = new LinuxIoUringStream(serverSocket, ownsSocket: true);
        Assert.AreEqual(0, client.Read(Span<byte>.Empty));
        client.Write(ReadOnlySpan<byte>.Empty);
        byte[] payload = [4, 5, 6, 7, 8, 9];
        client.Write(payload);
        byte[] got = new byte[payload.Length];
        int filled = 0;
        while (filled < got.Length)
        {
            int read = server.Read(got, filled, got.Length - filled);
            Assert.AreNotEqual(0, read);
            filled += read;
        }

        CollectionAssert.AreEqual(payload, got);
        server.ReadTimeout = 150;
        IOException error = Assert.Throws<IOException>(() => server.Read(new byte[4]));
        Assert.IsInstanceOfType<SocketException>(error.InnerException);
        client.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => client.Write(payload));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AStalledSendAndACanceledWriteUseTheQueuedPath()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the ring.");
            return;
        }

        (Socket clientSocket, Socket serverSocket) = Pair();
        clientSocket.SendBufferSize = 1024;
        serverSocket.ReceiveBufferSize = 1024;
        await using var client = new LinuxIoUringStream(clientSocket, ownsSocket: true);
        await using var server = new LinuxIoUringStream(serverSocket, ownsSocket: true);
        await client.WriteAsync(ReadOnlyMemory<byte>.Empty);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await client.WriteAsync(new byte[] { 1 }, canceled.Token);
            Assert.Fail("a canceled write completed");
        }
        catch (OperationCanceledException)
        {
        }

        byte[] payload = new byte[256 * 1024];
        payload[0] = 9;
        Task write = client.WriteAsync(payload).AsTask();
        byte[] got = new byte[payload.Length];
        int filled = 0;
        while (filled < got.Length)
        {
            int read = await server.ReadAsync(got.AsMemory(filled));
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        await write;
        Assert.AreEqual(payload.Length, filled);
        Assert.AreEqual(9, got[0]);
        serverSocket.Shutdown(SocketShutdown.Send);
        Assert.AreEqual(0, await client.ReadAsync(new byte[8]));
    }

    [TestMethod]
    [Timeout(20000)]
    public void TicketsCompleteAndAbandonWithoutAKernelCompletion()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the ring.");
            return;
        }

        using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(4, 4096);
        Assert.IsNotNull(shard);
        LinuxIoUringEngine.Ticket submitted = shard!.CreateTicket();
        Assert.IsTrue(submitted.TrySubmit());
        Assert.IsFalse(submitted.TrySubmit());
        submitted.Advance(3);
        submitted.Complete(8);

        LinuxIoUringEngine.Ticket broken = shard.CreateTicket();
        broken.TrySubmit();
        broken.Complete(0);
        LinuxIoUringEngine.Ticket errno = shard.CreateTicket();
        errno.Complete(-32);
        LinuxIoUringEngine.Ticket abandoned = shard.CreateTicket();
        abandoned.Cancel();

        var signal = new LinuxIoUringEngine.IoSignal();
        Assert.IsTrue(signal.Succeed(4));
        Assert.IsFalse(signal.Succeed(5));
        Assert.AreEqual(4, signal.GetResult(signal.Version));
        var failed = new LinuxIoUringEngine.IoSignal();
        Assert.IsTrue(failed.Fail(new IOException("closed")));
        Assert.Throws<IOException>(() => failed.GetResult(failed.Version));
    }

    [TestMethod]
    [Timeout(180000)]
    public async Task Multishot_RecyclesASixtyFourBufferRing()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the ring.");
            return;
        }

        using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(64, 8192);
        Assert.IsNotNull(shard);
        (Socket clientSocket, Socket serverSocket) = Pair();
        await using var client = new LinuxIoUringStream(clientSocket, ownsSocket: true, shard!.Register);
        await using var server = new LinuxIoUringStream(serverSocket, ownsSocket: true, shard.Register);
        byte[] payload = new byte[64];
        const int rounds = 5000;
        for (int i = 0; i < rounds; i++)
        {
            payload[0] = (byte)i;
            payload[1] = (byte)(i >> 8);
            await client.WriteAsync(payload);
            byte[] got = await ReadExactAsync(server, payload.Length);
            Assert.AreEqual(payload[0], got[0], "round " + i);
            Assert.AreEqual(payload[1], got[1], "round " + i);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Cancellation_CompletesTheParkedRead()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run cancellation.");
            return;
        }

        (Socket clientSocket, Socket serverSocket) = Pair();
        await using var client = new LinuxIoUringStream(clientSocket, ownsSocket: true);
        using var server = serverSocket;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
        {
            byte[] buffer = new byte[16];
            _ = await client.ReadAsync(buffer, cancel.Token);
        });
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Dispose_ReleasesTheSocketDescriptor()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to check descriptors.");
            return;
        }

        (Socket warmClient, Socket warmServer) = Pair();
        await using (var warm = new LinuxIoUringStream(warmClient, ownsSocket: true))
        {
            await using var peer = new LinuxIoUringStream(warmServer, ownsSocket: true);
            await warm.WriteAsync(new byte[] { 9 });
            _ = await ReadExactAsync(peer, 1);
        }

        int before = LinuxIoUringProbe.CountDescriptors();
        (Socket clientSocket, Socket serverSocket) = Pair();
        var client = new LinuxIoUringStream(clientSocket, ownsSocket: true);
        var server = new LinuxIoUringStream(serverSocket, ownsSocket: true);
        await client.WriteAsync(new byte[] { 4, 5 });
        _ = await ReadExactAsync(server, 2);
        await client.DisposeAsync();
        server.Dispose();
        Assert.AreEqual(before, LinuxIoUringProbe.CountDescriptors());
    }

    private static void AssertChild(int errno)
    {
        string assemblyDir = Path.GetDirectoryName(typeof(LinuxIoUringTests).Assembly.Location)!;
        string project = Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "Titanium.Web.Proxy.UnitTests.csproj"));
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = "test \"" + project + "\" -c Release --no-build --nologo --filter FullyQualifiedName~SimulatedSeccomp_UsesTheFallbackTransport",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["TITANIUM_IO_URING"] = "1";
        start.Environment["TITANIUM_IO_URING_SIMULATE"] = errno.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, output);
        StringAssert.Contains(output, "Passed!");
        Assert.IsFalse(output.Contains("Inconclusive", StringComparison.Ordinal), output);
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int length)
    {
        byte[] buffer = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(filled));
            if (read == 0)
            {
                Assert.Fail("The peer closed after " + filled + " of " + length + " bytes.");
            }

            filled += read;
        }

        return buffer;
    }

    [TestMethod]
    [Timeout(20000)]
    public void SyncSurfaceRejectsSeekAndADeclinedRingFallsBack()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The io_uring stream is a Linux transport.");
            return;
        }

        (Socket client, Socket server) = Pair();
        using (server)
        using (var declined = new LinuxIoUringStream(client, ownsSocket: true, static _ => null))
        {
            AssertSurface(declined);
            server.Send(new byte[] { 4, 5 });
            var got = new byte[2];
            Assert.AreEqual(2, declined.Read(got, 0, 2));
            CollectionAssert.AreEqual(new byte[] { 4, 5 }, got);
            declined.Write(new byte[] { 9 }, 0, 1);
            declined.Dispose();
            declined.Dispose();
            Assert.IsFalse(declined.CanRead);
            Assert.IsFalse(declined.CanWrite);
            Assert.ThrowsExactly<ObjectDisposedException>(() => declined.Read(got, 0, 1));
            Assert.ThrowsExactly<ObjectDisposedException>(() => declined.Write(got, 0, 1));
            Assert.ThrowsExactly<ObjectDisposedException>(() => _ = declined.ReadTimeout);
            Assert.ThrowsExactly<ObjectDisposedException>(() => declined.ShutdownSend());
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsExactly<TaskCanceledException>(() => declined.FlushAsync(canceled.Token).GetAwaiter().GetResult());
        }

        if (!LinuxIoUringProbe.IsEnvRequested() || !LinuxIoUringEngine.IsSelected)
        {
            return;
        }

        (Socket ringClient, Socket ringServer) = Pair();
        using (ringServer)
        using (var ring = new LinuxIoUringStream(ringClient, ownsSocket: true, shards: 2, buffers: 8))
        {
            ring.ReadTimeout = 2000;
            ring.WriteTimeout = 2000;
            Assert.AreEqual(2000, ring.ReadTimeout);
            Assert.AreEqual(2000, ring.WriteTimeout);
            ringServer.Send(new byte[] { 1 });
            Assert.AreEqual(1, ring.Read(new byte[1]));
            ring.Write(new byte[] { 2 });
            var echoed = new byte[1];
            Assert.AreEqual(1, ringServer.Receive(echoed));
            Assert.AreEqual(2, echoed[0]);
        }
    }

    private static void AssertSurface(Stream stream)
    {
        Assert.IsTrue(stream.CanRead);
        Assert.IsTrue(stream.CanWrite);
        Assert.IsFalse(stream.CanSeek);
        Assert.IsTrue(stream.CanTimeout);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Length);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Position);
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Position = 0);
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsExactly<NotSupportedException>(() => stream.SetLength(1));
        stream.Flush();
        stream.FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.AreEqual(0, stream.Read(Array.Empty<byte>(), 0, 0));
        stream.Write(Array.Empty<byte>(), 0, 0);
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        stream.Write(ReadOnlySpan<byte>.Empty);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.IsTrue(stream.ReadAsync(new byte[1], 0, 1, canceled.Token).IsCanceled);
        Assert.IsTrue(stream.WriteAsync(new byte[1], 0, 1, canceled.Token).IsCanceled);
        Assert.AreEqual(0, stream.ReadAsync(Memory<byte>.Empty).AsTask().GetAwaiter().GetResult());
        stream.WriteAsync(ReadOnlyMemory<byte>.Empty).AsTask().GetAwaiter().GetResult();
        Assert.ThrowsExactly<ArgumentNullException>(() => stream.Read(null!, 0, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => stream.Read(new byte[1], -1, 0));
        Assert.Throws<ArgumentException>(() => stream.Read(new byte[1], 0, 2));
    }

    [TestMethod]
    [Timeout(15000)]
    public void Dispose_HandsAnOwnedSocketToTheRegistrationAndKeepsABorrowedOne()
    {
        using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        shard.AttachRingForTests(ring);
        (Socket ownedClient, Socket ownedServer) = Pair();
        using (ownedServer)
        {
            LinuxIoUringEngine.Registration ownedRegistration = Adopt(shard, ownedClient);
            ownedRegistration.SendProbeForTests = static buffer => buffer.Length;
            using (var stream = new LinuxIoUringStream(ownedClient, ownsSocket: true, _ => ownedRegistration))
            {
                stream.Write(new byte[] { 1, 2 }, 0, 2);
                Assert.IsFalse(ownedClient.SafeHandle.IsClosed);
            }

            Assert.IsTrue(ownedClient.SafeHandle.IsClosed);
            Assert.AreEqual(1, ownedRegistration.FinalizedForTests);
        }

        (Socket borrowedClient, Socket borrowedServer) = Pair();
        using (borrowedServer)
        using (borrowedClient)
        {
            LinuxIoUringEngine.Registration borrowed = Adopt(shard, borrowedClient);
            borrowed.SendProbeForTests = static buffer => buffer.Length;
            using (var stream = new LinuxIoUringStream(borrowedClient, ownsSocket: false, _ => borrowed))
            {
                stream.Write(new byte[] { 3 }, 0, 1);
            }

            Assert.IsFalse(borrowedClient.SafeHandle.IsClosed);
        }

        (Socket unbound, Socket unboundPeer) = Pair();
        using (unboundPeer)
        using (var stream = new LinuxIoUringStream(unbound, ownsSocket: true, _ => null))
        {
            Assert.IsFalse(unbound.SafeHandle.IsClosed);
        }

        Assert.IsTrue(unbound.SafeHandle.IsClosed);

        (Socket borrowedUnbound, Socket borrowedUnboundPeer) = Pair();
        using (borrowedUnboundPeer)
        using (borrowedUnbound)
        using (var stream = new LinuxIoUringStream(borrowedUnbound, ownsSocket: false, _ => null))
        {
            stream.Dispose();
            Assert.IsFalse(borrowedUnbound.SafeHandle.IsClosed);
        }
    }

    private static LinuxIoUringEngine.Registration Adopt(LinuxIoUringEngine.Shard shard, Socket socket)
    {
        bool added = false;
        SafeSocketHandle handle = socket.SafeHandle;
        handle.DangerousAddRef(ref added);
        Assert.IsTrue(added);
        Assert.IsTrue(shard.Adopt((int)socket.Handle.ToInt64(), handle, out LinuxIoUringEngine.Registration? registration));
        return registration!;
    }

    private static (Socket Client, Socket Server) Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        client.Connect(listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.NoDelay = true;
        return (client, server);
    }
}
