using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using ProxyServer = Titanium.Web.Proxy.ProxyServer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.TestKit.Shared;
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
    [DoNotParallelize]
    [Timeout(60000)]
    public void Probe_AcceptsTheKernelWhenEnabled()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the probe.");
            return;
        }

        // /proc/self/fd is process-wide. A sibling test's private ring is one io_uring fd plus one
        // eventfd, so the count is only compared after this probe's own sockets have closed.
        //
        // The runtime also creates its console self-pipe pair lazily, on the first console interaction
        // (libSystem.Native SystemNative_Pipe <- System.Console). That is a one-time runtime cost, not a
        // probe descriptor, but MSTest writes from another thread and the pair can otherwise land inside
        // the measured window and read as a +2 probe leak. Warm it before the baseline.
        WarmConsoleSelfPipe();

        // The baseline is a SETTLED sample, not one read. Descriptors another test already gave up can still be
        // closing (a socket whose safe handle a finalizer is releasing), and a single read taken during that drain is
        // either too high or too low depending on when the collector ran. That is what made this test red on a loaded
        // runner with descriptors=188 baseline=195: nothing leaked, the process just shed seven descriptors between
        // the two samples.
        int? settled = null;
        Wait.Until(
            () =>
            {
                int current = LinuxIoUringProbe.CountDescriptors();
                bool stable = settled == current;
                settled = current;
                return stable;
            },
            "the descriptor count settled before the probe baseline",
            () => "descriptors=" + LinuxIoUringProbe.CountDescriptors(),
            TimeSpan.FromSeconds(5));
        int before = settled ?? LinuxIoUringProbe.CountDescriptors();
        Assert.AreEqual(0, LinuxIoUringProbe.RunIsolated(0), "probe errno");

        // The probe must not leave a descriptor behind, so the count may not be HIGHER than the settled baseline. The
        // probe opens a ring, an eventfd, and two sockets and closes all of them before it returns, so a leak shows up
        // as a surplus here. Unrelated descriptors may still leave the process, which is why this is a bound and not
        // an equality.
        Wait.Until(
            () => LinuxIoUringProbe.CountDescriptors() <= before,
            "probe descriptor leak",
            () => "descriptors=" + LinuxIoUringProbe.CountDescriptors() + " baseline=" + before,
            TimeSpan.FromMilliseconds(500));
        int afterFirst = LinuxIoUringProbe.CountDescriptors();
        Assert.IsTrue(afterFirst <= before, "probe descriptor leak: descriptors=" + afterFirst + " baseline=" + before);

        // The probe is idempotent: its ring and eventfd are closed before it returns, so a second run neither opens
        // nor leaks a descriptor. This also proves the first run's count was stable.
        Assert.AreEqual(0, LinuxIoUringProbe.RunIsolated(0), "second probe errno");
        int afterSecond = LinuxIoUringProbe.CountDescriptors();
        Assert.IsTrue(afterSecond <= afterFirst, "the probe leaked a descriptor: descriptors=" + afterSecond + " after the first probe=" + afterFirst);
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
    [DoNotParallelize]
    [Timeout(30000)]
    public async Task Dispose_ReleasesTheSocketDescriptor()
    {
        if (!LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to check descriptors.");
            return;
        }

        // One private shard, started before the baseline, so a later connection cannot open a
        // second ring and eventfd in the shared engine during the measured window.
        using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(8, 4096);
        Assert.IsNotNull(shard);
        (Socket warmClient, Socket warmServer) = Pair();
        await using (var warm = new LinuxIoUringStream(warmClient, ownsSocket: true, shard!.Register))
        {
            await using var peer = new LinuxIoUringStream(warmServer, ownsSocket: true, shard.Register);
            await warm.WriteAsync(new byte[] { 9 });
            _ = await ReadExactAsync(peer, 1);
        }

        // Dispose returns before the reactor reaps the cancel completion, so a
        // warm-up socket can still be in /proc/self/fd for a few microseconds.
        // The first sample always fails; the next one, after a short sleep, is the baseline.
        int? observed = null;
        Wait.Until(
            () =>
            {
                int current = LinuxIoUringProbe.CountDescriptors();
                bool stable = observed == current;
                observed = current;
                return stable;
            },
            "warm-up socket descriptors have finished closing",
            () => "descriptors=" + LinuxIoUringProbe.CountDescriptors(),
            TimeSpan.FromMilliseconds(500));
        int before = observed ?? LinuxIoUringProbe.CountDescriptors();
        (Socket clientSocket, Socket serverSocket) = Pair();
        int clientFd = (int)clientSocket.Handle.ToInt64();
        int serverFd = (int)serverSocket.Handle.ToInt64();
        string clientInode = SocketLink(clientFd);
        string serverInode = SocketLink(serverFd);
        var client = new LinuxIoUringStream(clientSocket, ownsSocket: true, shard.Register);
        var server = new LinuxIoUringStream(serverSocket, ownsSocket: true, shard.Register);
        await client.WriteAsync(new byte[] { 4, 5 });
        _ = await ReadExactAsync(server, 2);
        await client.DisposeAsync();
        server.Dispose();
        Wait.Until(
            () => !DescriptorShows(clientFd, clientInode)
                && !DescriptorShows(serverFd, serverInode)
                && LinuxIoUringProbe.CountDescriptors() == before,
            "dispose released both socket descriptors",
            () => "descriptors=" + LinuxIoUringProbe.CountDescriptors() + " baseline=" + before
                + " client=" + SocketLink(clientFd) + " server=" + SocketLink(serverFd),
            TimeSpan.FromMilliseconds(500));
        Assert.IsFalse(DescriptorShows(clientFd, clientInode), "client socket inode still open");
        Assert.IsFalse(DescriptorShows(serverFd, serverInode), "server socket inode still open");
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

    [TestMethod]
    [Timeout(15000)]
    public void ReleaseRegistrationForHandoff_ReleasesRegistrationWithoutClosingTheSocket()
    {
        using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        shard.AttachRingForTests(ring);
        (Socket client, Socket server) = Pair();
        using (server)
        using (client)
        {
            LinuxIoUringEngine.Registration registration = Adopt(shard, client);
            registration.SendProbeForTests = static buffer => buffer.Length;
            var stream = new LinuxIoUringStream(client, ownsSocket: true, _ => registration);
            stream.Write(new byte[] { 1, 2 }, 0, 2);
            stream.ReleaseRegistrationForHandoff(out byte[] buffered);
            Assert.AreEqual(0, buffered.Length);
            Assert.IsFalse(client.SafeHandle.IsClosed, "handoff must not close the socket");
            Assert.AreEqual(1, registration.FinalizedForTests);
            // A second release is a no-op and still leaves the socket open.
            stream.ReleaseRegistrationForHandoff(out _);
            Assert.IsFalse(client.SafeHandle.IsClosed);
            stream.Dispose();
            Assert.IsFalse(client.SafeHandle.IsClosed, "dispose after handoff must not close the socket");
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void DisposeForHandoff_CapturesHeldBytesInFifoOrderAndWaitsForFinalize()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeTcp())
        {
            Assert.Inconclusive("io_uring TCP is not available.");
            return;
        }

        IoUringRing? ring = IoUringRing.TryCreate(8, 8, 4096, 1, out int errno);
        Assert.IsNotNull(ring, "errno " + errno);
        using (ring)
        using (var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true))
        {
            shard.AttachRingForTests(ring);
            (Socket client, Socket server) = Pair();
            using (server)
            using (client)
            {
                LinuxIoUringEngine.Registration registration = Adopt(shard, client);
                registration.SendProbeForTests = static buffer => buffer.Length;
                shard.RequestArm(registration);
                Assert.IsTrue(shard.DrainForTests());
                Assert.AreEqual(1, registration.InFlightForTests);

                // Consume one held entry so the ring head advances past zero.
                byte[] first = [1, 2, 3, 4];
                ring.WriteBufferForTests(0, first);
                shard.DeliverForTests(registration.ArmedRecvUserDataForTests, first.Length,
                    LinuxIoUringNative.CqeBuffer | LinuxIoUringNative.CqeMore);
                byte[] consumed = new byte[first.Length];
                Assert.AreEqual(first.Length, registration.Read(consumed, CancellationToken.None));
                CollectionAssert.AreEqual(first, consumed);

                // Fill the ring from head 1 so the capture wraps past the end of the array.
                byte[][] held = new byte[8][];
                for (int i = 0; i < held.Length; i++)
                {
                    held[i] = [(byte)(10 + i), (byte)(20 + i), (byte)(30 + i)];
                    ring.WriteBufferForTests((ushort)i, held[i]);
                    shard.DeliverForTests(registration.ArmedRecvUserDataForTests, held[i].Length,
                        LinuxIoUringNative.CqeBuffer | LinuxIoUringNative.CqeMore
                        | ((uint)i << LinuxIoUringNative.CqeBufferShift));
                }

                int closed = 0;
                registration.ObserveCloseForTests(step =>
                {
                    if (step == 2)
                    {
                        Volatile.Write(ref closed, 1);
                    }
                });

                byte[]? buffered = null;
                Exception? failure = null;
                var disposer = new Thread(() =>
                {
                    try
                    {
                        buffered = registration.DisposeForHandoff();
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                });
                disposer.IsBackground = true;
                disposer.Start();

                // Let WaitForFinalize enter its wait loop before the cancel completion retires the flight.
                Assert.IsTrue(SpinWait.SpinUntil(() => registration.IsDisposed, TimeSpan.FromSeconds(2)));
                System.Threading.Tasks.Task.Delay(120).GetAwaiter().GetResult();

                LinuxIoUringNative.Unpack(registration.ArmedRecvUserDataForTests, out _, out int generation, out int id);
                ulong cancelUserData = LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancelRecv, generation, id);
                shard.DeliverForTests(cancelUserData, 0, 0);

                Assert.IsTrue(disposer.Join(TimeSpan.FromSeconds(5)),
                    "DisposeForHandoff must return after the cancel retires");
                Assert.IsNull(failure);
                Assert.AreEqual(1, registration.FinalizedForTests);
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref closed) == 1, TimeSpan.FromSeconds(2)));

                byte[] expected = new byte[held.Length * held[0].Length];
                int written = 0;
                for (int i = 0; i < held.Length; i++)
                {
                    held[i].CopyTo(expected, written);
                    written += held[i].Length;
                }

                CollectionAssert.AreEqual(expected, buffered);
            }
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void DisposeForHandoff_StoppedShardFinalizesInsteadOfHanging()
    {
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        (Socket client, Socket server) = Pair();
        using (server)
        using (client)
        {
            using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
            shard.AttachRingForTests(ring);
            LinuxIoUringEngine.Registration registration = Adopt(shard, client);
            registration.SendProbeForTests = static buffer => buffer.Length;
            shard.RequestArm(registration);
            Assert.IsTrue(shard.DrainForTests());
            Assert.AreEqual(1, registration.InFlightForTests);

            Exception? failure = null;
            var disposer = new Thread(() =>
            {
                try
                {
                    registration.DisposeForHandoff();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            disposer.IsBackground = true;
            disposer.Start();

            // Wait until DisposeCore has passed its IsStopped check and the thread is parked in
            // WaitForFinalize, then stop the shard without finalizing the registration.
            Assert.IsTrue(SpinWait.SpinUntil(
                () => (disposer.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(2)),
                "DisposeForHandoff must reach WaitForFinalize");
            shard.MarkStoppedForTests();

            Assert.IsTrue(disposer.Join(TimeSpan.FromSeconds(1)),
                "a stopped shard must finalize the waiter instead of hanging");
            Assert.IsNull(failure);
            Assert.AreEqual(1, registration.FinalizedForTests);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void DisposeForHandoff_BoundedDeadlineReturnsWhenFlightNeverRetires()
    {
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        (Socket client, Socket server) = Pair();
        using (server)
        using (client)
        {
            using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
            shard.AttachRingForTests(ring);
            LinuxIoUringEngine.Registration registration = Adopt(shard, client);
            registration.SendProbeForTests = static buffer => buffer.Length;
            registration.FinalizeDeadlineMilliseconds = 200;
            shard.RequestArm(registration);
            Assert.IsTrue(shard.DrainForTests());
            Assert.AreEqual(1, registration.InFlightForTests);

            Exception? failure = null;
            var disposer = new Thread(() =>
            {
                try
                {
                    registration.DisposeForHandoff();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            disposer.IsBackground = true;
            disposer.Start();

            Assert.IsTrue(disposer.Join(TimeSpan.FromSeconds(3)),
                "WaitForFinalize must return at its bounded deadline when the flight never retires");
            Assert.IsNull(failure);
            Assert.AreEqual(0, registration.FinalizedForTests);
        }
    }

    [TestMethod]
    public void RingSetup_WakesABlockedReactorWithoutCooperativeTaskRun()
    {
        Assert.AreEqual(LinuxIoUringNative.SetupSingleIssuer, IoUringRing.RingSetupFlags);
        Assert.AreEqual(0u, IoUringRing.RingSetupFlags & LinuxIoUringNative.SetupCoopTaskrun);
        (long seconds, long nanoseconds) = IoUringRing.IdleEnterTimeout();
        Assert.AreEqual(0L, seconds);
        Assert.IsTrue(nanoseconds > 0 && nanoseconds <= 100_000_000);
    }

    [TestMethod]
    [Timeout(15000)]
    public void CloseClientSocket_DefersWhileTheRegistrationHoldsTheHandle()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        shard.AttachRingForTests(ring);
        (Socket peer, Socket owned) = Pair();
        using (peer)
        {
            LinuxIoUringEngine.Registration registration = Adopt(shard, owned);
            registration.SendProbeForTests = static buffer => buffer.Length;
            var stream = new LinuxIoUringStream(owned, ownsSocket: true, _ => registration);
            stream.Write(new byte[] { 1 }, 0, 1);
            shard.RequestArm(registration);
            Assert.IsTrue(shard.DrainForTests());
            Assert.AreEqual(1, registration.InFlightForTests);
            int release = 0;
            int dispose = 0;
            registration.ObserveCloseForTests(step =>
            {
                if (step == 1)
                {
                    Volatile.Write(ref release, 1);
                }
                else
                {
                    Volatile.Write(ref dispose, release == 1 ? 2 : -1);
                }
            });

            var connection = new TcpClientConnection(proxy, owned);
            typeof(TcpClientConnection).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(connection, stream);
            var started = Stopwatch.StartNew();
            connection.Dispose();
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
            Assert.IsFalse(owned.SafeHandle.IsClosed);
            Assert.AreEqual(0, Volatile.Read(ref release));
            registration.Dispose(owned);
            Assert.IsFalse(owned.SafeHandle.IsClosed);

            shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Ecanceled, 0);
            Assert.IsTrue(SpinWait.SpinUntil(() => owned.SafeHandle.IsClosed && Volatile.Read(ref dispose) == 2, TimeSpan.FromSeconds(2)));
            Assert.AreEqual(1, Volatile.Read(ref release));
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task IoUring_MultiConnectionBulkReadsShareTheBufferRingWithoutStalling()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeTcp())
        {
            Assert.Inconclusive("io_uring TCP is not available.");
            return;
        }

        using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(4, 4096);
        Assert.IsNotNull(shard);
        var sockets = new System.Collections.Generic.List<Socket>();
        var streams = new System.Collections.Generic.List<Stream>();
        try
        {
            // One connection reads one small chunk and then stops reading while its peer pushes more
            // data. Its receive must not stay armed and drain the shard's four provided buffers.
            (Socket slowClientSocket, Socket slowServerSocket) = Pair();
            sockets.Add(slowClientSocket);
            sockets.Add(slowServerSocket);
            var slowServer = new LinuxIoUringStream(slowServerSocket, ownsSocket: true, shard!.Register);
            streams.Add(slowServer);
            slowClientSocket.Send(new byte[3000]);
            Assert.AreEqual(1000, (await ReadExactAsync(slowServer, 1000).WaitAsync(TimeSpan.FromSeconds(5))).Length);
            slowClientSocket.Send(new byte[16 * 1024]);
            await Task.Delay(100);

            // Peers share the same shard ring. Each streams 32 KiB; all must finish even though the
            // slow connection still holds one buffer tail and never reads again.
            const int peers = 5;
            const int payload = 32 * 1024;
            Task[] tasks = new Task[peers];
            for (int i = 0; i < peers; i++)
            {
                (Socket clientSocket, Socket serverSocket) = Pair();
                sockets.Add(clientSocket);
                sockets.Add(serverSocket);
                var server = new LinuxIoUringStream(serverSocket, ownsSocket: true, shard!.Register);
                streams.Add(server);
                byte[] request = new byte[4];
                request[0] = (byte)i;
                tasks[i] = RunPeerBulkAsync(clientSocket, server, request, payload);
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            foreach (Stream stream in streams)
            {
                stream.Dispose();
            }

            foreach (Socket socket in sockets)
            {
                socket.Dispose();
            }
        }
    }

    private static async Task RunPeerBulkAsync(Socket client, Stream server, byte[] header, int payload)
    {
        Task send = Task.Run(() =>
        {
            client.Send(header);
            byte[] data = new byte[payload];
            for (int sent = 0; sent < data.Length; sent += 4096)
            {
                client.Send(data, sent, Math.Min(4096, data.Length - sent), SocketFlags.None);
            }
        });
        byte[] got = await ReadExactAsync(server, header.Length + payload);
        await send;
        Assert.AreEqual(header[0], got[0]);
    }

    [TestMethod]
    [Timeout(15000)]
    public void CloseWithoutAStream_ClosesTheSocketImmediately()
    {
        using var proxy = new ProxyServer(false, false, false);
        (Socket peer, Socket owned) = Pair();
        using (peer)
        {
            var connection = new TcpClientConnection(proxy, owned);
            var started = Stopwatch.StartNew();
            connection.Dispose();
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
            Assert.IsTrue(owned.SafeHandle.IsClosed);
            connection.CloseGracefully();
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void CloseGracefully_LeavesTheSocketWithTheRegistration()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        shard.AttachRingForTests(ring);
        (Socket peer, Socket owned) = Pair();
        using (peer)
        {
            LinuxIoUringEngine.Registration registration = Adopt(shard, owned);
            registration.SendProbeForTests = static buffer => buffer.Length;
            var stream = new LinuxIoUringStream(owned, ownsSocket: false, _ => registration);
            stream.Write(new byte[] { 1 }, 0, 1);
            shard.RequestArm(registration);
            Assert.IsTrue(shard.DrainForTests());
            stream.Dispose();
            Assert.IsFalse(owned.SafeHandle.IsClosed);
            var connection = new TcpClientConnection(proxy, owned);
            typeof(TcpClientConnection).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(connection, stream);
            var started = Stopwatch.StartNew();
            connection.CloseGracefully();
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
            Assert.IsFalse(owned.SafeHandle.IsClosed);
            shard.DeliverForTests(registration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Ecanceled, 0);
            Assert.IsTrue(SpinWait.SpinUntil(() => owned.SafeHandle.IsClosed, TimeSpan.FromSeconds(2)));
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void ServerCloseAndTlsWalk_SkipSocketDisposeWhileTheHandleIsHeld()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var shard = new LinuxIoUringEngine.Shard(0, 8, 4096, true);
        using IoUringRing ring = IoUringRing.CreateLocalForTests();
        shard.AttachRingForTests(ring);
        (Socket peer, Socket owned) = Pair();
        using (peer)
        {
            LinuxIoUringEngine.Registration registration = Adopt(shard, owned);
            int release = 0;
            int dispose = 0;
            registration.ObserveCloseForTests(step =>
            {
                if (step == 1)
                {
                    Volatile.Write(ref release, 1);
                }
                else
                {
                    Volatile.Write(ref dispose, release == 1 ? 2 : -1);
                }
            });
            registration.SendProbeForTests = static buffer => buffer.Length;
            var stream = new LinuxIoUringStream(owned, ownsSocket: true, _ => registration);
            stream.Write(new byte[] { 1 }, 0, 1);
            using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
            Assert.IsFalse(LinuxIoUringStream.TryTakeSocketClose(new MemoryStream()));
            Assert.IsTrue(LinuxIoUringStream.TryTakeSocketClose(tls));
            Assert.IsTrue(owned.SafeHandle.IsClosed);
            Assert.AreEqual(2, Volatile.Read(ref dispose));
            registration.Dispose(owned);

            (Socket managedPeer, Socket managedOwned) = Pair();
            using (managedPeer)
            {
                LinuxIoUringEngine.Registration managedRegistration = Adopt(shard, managedOwned);
                managedRegistration.SendProbeForTests = static buffer => buffer.Length;
                var managedTransport = new LinuxIoUringStream(managedOwned, ownsSocket: true, _ => managedRegistration);
                managedTransport.Write(new byte[] { 1 }, 0, 1);
                using var managedTls = new TlsStream(managedTransport, leaveInnerStreamOpen: true);
                Assert.IsTrue(LinuxIoUringStream.TryTakeSocketClose(managedTls));
                Assert.IsTrue(managedOwned.SafeHandle.IsClosed);
            }

            (Socket serverPeer, Socket serverOwned) = Pair();
            using (serverPeer)
            {
                LinuxIoUringEngine.Registration serverRegistration = Adopt(shard, serverOwned);
                serverRegistration.SendProbeForTests = static buffer => buffer.Length;
                var serverStream = new LinuxIoUringStream(serverOwned, ownsSocket: true, _ => serverRegistration);
                serverStream.Write(new byte[] { 1 }, 0, 1);
                shard.RequestArm(serverRegistration);
                Assert.IsTrue(shard.DrainForTests());
                var http = new HttpServerStream(proxy, serverStream, proxy.BufferPool, CancellationToken.None);
                var server = new TcpServerConnection(proxy, serverOwned, http, "origin.test", 80, false, default, new Version(1, 1), null, null, "uring");
                var started = Stopwatch.StartNew();
                server.CloseTransport();
                Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
                Assert.IsFalse(serverOwned.SafeHandle.IsClosed);
                shard.DeliverForTests(serverRegistration.ArmedRecvUserDataForTests, -LinuxIoUringNative.Ecanceled, 0);
                Assert.IsTrue(SpinWait.SpinUntil(() => serverOwned.SafeHandle.IsClosed, TimeSpan.FromSeconds(2)));
                server.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void LateHandoff_ClosesASocketTheDisposedStreamNeverOwned()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var stream = new LinuxIoUringStream(socket, ownsSocket: false, _ => null);
        stream.Dispose();
        Assert.IsFalse(socket.SafeHandle.IsClosed);
        Assert.IsTrue(stream.TryTakeSocketClose());
        Assert.IsTrue(socket.SafeHandle.IsClosed);
    }

    [TestMethod]
    [Timeout(15000)]
    public void CloseAfterTheSocketIsGone_ReturnsImmediately()
    {
        using var proxy = new ProxyServer(false, false, false);
        (Socket peer, Socket owned) = Pair();
        using (peer)
        {
            var connection = new TcpClientConnection(proxy, owned);
            owned.Close();
            var started = Stopwatch.StartNew();
            connection.Dispose();
            Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1));
        }

        using var datagram = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var datagramConnection = new TcpClientConnection(proxy, datagram);
        var datagramStarted = Stopwatch.StartNew();
        datagramConnection.Dispose();
        Assert.IsTrue(datagramStarted.Elapsed < TimeSpan.FromSeconds(1));
        Assert.IsTrue(datagram.SafeHandle.IsClosed);

        using var failing = new CloseThrowsSocket();
        var http = new HttpServerStream(proxy, Stream.Null, proxy.BufferPool, CancellationToken.None);
        var server = new TcpServerConnection(proxy, failing, http, "origin.test", 80, false, default, new Version(1, 1), null, null, "plain");
        var serverStarted = Stopwatch.StartNew();
        server.CloseTransport();
        Assert.IsTrue(serverStarted.Elapsed < TimeSpan.FromSeconds(1));
        Assert.IsTrue(failing.SafeHandle.IsClosed);
        server.Dispose();
    }

    private sealed class CloseThrowsSocket : Socket
    {
        private int _threw;

        public CloseThrowsSocket()
            : base(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref _threw, 1) == 0)
            {
                throw new SocketException((int)SocketError.Shutdown);
            }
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

    /// <summary>
    ///     Creates the runtime's console self-pipe pair before a descriptor count is taken.
    ///     .NET opens it lazily on the first console interaction (<c>SystemNative_Pipe</c> behind
    ///     <c>System.Console</c>). It is process-wide state, so letting a concurrent MSTest write create it
    ///     inside the measured window reads as a leaked pair.
    /// </summary>
    private static void WarmConsoleSelfPipe()
    {
        Console.Out.Flush();
        Console.Error.Flush();
        _ = Console.Out;
        _ = Console.Error;
        _ = Console.IsOutputRedirected;
    }

    private static string SocketLink(int descriptor)
    {
        string path = "/proc/self/fd/" + descriptor.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: false)?.ToString() ?? string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>True while <paramref name="descriptor"/> still names the same socket inode.</summary>
    private static bool DescriptorShows(int descriptor, string inode)
    {
        if (inode.Length == 0)
        {
            return false;
        }

        return string.Equals(SocketLink(descriptor), inode, StringComparison.Ordinal);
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
