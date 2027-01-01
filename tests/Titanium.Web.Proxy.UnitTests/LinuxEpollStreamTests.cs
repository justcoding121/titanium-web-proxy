using System;
using System.IO;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxEpollStreamTests
{
    [TestMethod]
    public void UdpOffload_DoesNotReferenceHigherLayers()
    {
        var names = typeof(LinuxEpollEngine).Assembly.GetReferencedAssemblies().Select(static item => item.Name).ToArray();
        CollectionAssert.DoesNotContain(names, "Titanium.Tls");
        CollectionAssert.DoesNotContain(names, "Titanium.Quic");
        CollectionAssert.DoesNotContain(names, "Titanium.Web.Proxy");
    }

    /// <summary>
    ///     The record layout the reactor hands to <c>epoll_wait</c>. Linux declares <c>struct epoll_event</c> with
    ///     <c>EPOLL_PACKED</c> only on x86_64 (12 bytes, <c>data</c> at 4); every other architecture keeps natural
    ///     alignment (16 bytes, <c>data</c> at 8). Reading the wrong stride scrambles every entry after the first.
    /// </summary>
    [TestMethod]
    public void EpollEventRecord_MatchesTheKernelAbi()
    {
        bool x64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                   == System.Runtime.InteropServices.Architecture.X64;
        Assert.AreEqual(x64 ? 12 : 16, LinuxEpollNative.EventStride);
        Assert.AreEqual(x64 ? 4 : 8, LinuxEpollNative.DataOffset);

        // The two layouts Linux can produce, laid out by the same rules the header uses.
        Assert.AreEqual(12, Marshal.SizeOf<PackedEventRecord>());
        Assert.AreEqual(4, (int)Marshal.OffsetOf<PackedEventRecord>(nameof(PackedEventRecord.Data)));
        Assert.AreEqual(16, Marshal.SizeOf<AlignedEventRecord>());
        Assert.AreEqual(8, (int)Marshal.OffsetOf<AlignedEventRecord>(nameof(AlignedEventRecord.Data)));

        // The stride in use must be the one the kernel on this architecture actually produces.
        Assert.AreEqual(
            x64 ? Marshal.SizeOf<PackedEventRecord>() : Marshal.SizeOf<AlignedEventRecord>(),
            LinuxEpollNative.EventStride);
        Assert.AreEqual(
            x64 ? (int)Marshal.OffsetOf<PackedEventRecord>(nameof(PackedEventRecord.Data))
                : (int)Marshal.OffsetOf<AlignedEventRecord>(nameof(AlignedEventRecord.Data)),
            LinuxEpollNative.DataOffset);
    }

    [TestMethod]
    public void EpollEventRecord_WritesAndReadsBackAtTheDeclaredStride()
    {
        const uint events = LinuxEpollNative.EpollIn | LinuxEpollNative.EpollEt;
        const ulong data = 0x0000_0002_0000_0009UL;
        Span<byte> slot = stackalloc byte[LinuxEpollNative.EventStride];
        LinuxEpollNative.WriteEvent(slot, events, data);
        Assert.AreEqual(events, LinuxEpollNative.ReadEvents(slot));
        Assert.AreEqual(data, LinuxEpollNative.ReadData(slot));
    }

    [TestMethod]
    public void EpollEventRecord_ConsecutiveEntriesDoNotOverlap()
    {
        // A 16-byte stride over 12-byte records makes entry N+1 start inside entry N.
        byte[] buffer = new byte[LinuxEpollNative.EventStride * 4];
        for (int i = 0; i < 4; i++)
        {
            LinuxEpollNative.WriteEvent(
                buffer.AsSpan(i * LinuxEpollNative.EventStride), (uint)(0x10 + i), (ulong)(0x1000 + i));
        }

        for (int i = 0; i < 4; i++)
        {
            ReadOnlySpan<byte> slot = buffer.AsSpan(i * LinuxEpollNative.EventStride);
            Assert.AreEqual((uint)(0x10 + i), LinuxEpollNative.ReadEvents(slot), "events " + i);
            Assert.AreEqual((ulong)(0x1000 + i), LinuxEpollNative.ReadData(slot), "data " + i);
        }
    }

    /// <summary>x86_64: <c>__attribute__((packed))</c>, so 12 bytes with <c>data</c> at offset 4.</summary>
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    private struct PackedEventRecord
    {
        public uint Events;
        public ulong Data;
    }

    /// <summary>arm64 and the rest: natural alignment, so 16 bytes with <c>data</c> at offset 8.</summary>
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct AlignedEventRecord
    {
        public uint Events;
        public ulong Data;
    }

    [TestMethod]
    public void Factory_UsesNetworkStreamOffLinux()
    {
        if (OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The off-Linux transport is covered on Windows and macOS.");
            return;
        }

        var (client, server) = Pair();
        using var stream = TcpTransportFactory.CreateTcpTransport(client, ownsSocket: true);
        server.Dispose();
        Assert.IsInstanceOfType<NetworkStream>(stream);
        Assert.IsFalse(stream is ISyscallTransport);
    }

    [TestMethod]
    [Timeout(20000)]
    public void Factory_OnLinux_ReturnsEpollStream()
    {
        RequireLinux();
        var (client, server) = Pair();
        bool disabled = LinuxIoUringProbe.IsEnvDisabled();
        bool requested = LinuxIoUringProbe.IsEnvRequested();
        bool probe = !disabled && requested && LinuxIoUringProbe.TryProbeTcp();
        bool reactor = probe && LinuxIoUringEngine.EnsureStarted();
        var chosen = TcpTransportFactory.SelectAuto(
            disabled, requested, probe, reactor, LinuxEpollEngine.IsEnabled);
        using var stream = TcpTransportFactory.CreateTcpTransport(client, ownsSocket: true);
        server.Dispose();
        switch (chosen)
        {
            case Titanium.Web.Proxy.LinuxTransportMode.IoUring:
                Assert.IsInstanceOfType<LinuxIoUringStream>(stream);
                break;
            case Titanium.Web.Proxy.LinuxTransportMode.Epoll:
                Assert.IsInstanceOfType<LinuxEpollStream>(stream);
                break;
            default:
                Assert.IsInstanceOfType<NetworkStream>(stream);
                break;
        }

        if (stream is not NetworkStream)
        {
            Assert.IsInstanceOfType<ISyscallTransport>(stream);
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public void ExplicitEpoll_ReturnsEpollStream()
    {
        RequireLinux();
        var (client, server) = Pair();
        using var stream = TcpTransportFactory.CreateTcpTransport(
            client, ownsSocket: true, Titanium.Web.Proxy.LinuxTransportMode.Epoll);
        server.Dispose();
        Assert.IsInstanceOfType<LinuxEpollStream>(stream);
        Assert.IsInstanceOfType<ISyscallTransport>(stream);
        Assert.IsInstanceOfType<IPendingByteSource>(stream);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task Epoll_HasPendingBytesTracksBytesQueuedOnTheSocket()
    {
        RequireLinux();
        var (client, server) = Pair();
        await using var stream = new LinuxEpollStream(client, ownsSocket: true);
        await using var peer = new NetworkStream(server, ownsSocket: true);
        Assert.IsFalse(((IPendingByteSource)stream).HasPendingBytes());
        await peer.WriteAsync(new byte[] { 1, 2, 3, 4 });
        Assert.IsTrue(((IPendingByteSource)stream).HasPendingBytes());
        var buffer = new byte[4];
        int read = await stream.ReadAsync(buffer);
        Assert.AreEqual(4, read);
        Assert.IsFalse(((IPendingByteSource)stream).HasPendingBytes());
        await stream.DisposeAsync();
        Assert.IsFalse(((IPendingByteSource)stream).HasPendingBytes());
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task IoUring_HasPendingBytesTracksBytesQueuedOnTheSocket()
    {
        RequireLinux();
        var (client, server) = Pair();
        await using var stream = new LinuxIoUringStream(client, ownsSocket: true);
        await using var peer = new NetworkStream(server, ownsSocket: true);
        var probe = stream;
        Assert.IsFalse(probe.HasPendingBytes());
        await peer.WriteAsync(new byte[] { 9, 8, 7 });
        Assert.IsTrue(probe.HasPendingBytes());
        await stream.DisposeAsync();
        Assert.IsFalse(probe.HasPendingBytes());
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task EpollTlsBulkReadDecryptsEveryQueuedRecord()
    {
        RequireLinux();
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var clientTcp = new TcpClient();
        await clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using TcpClient serverTcp = await listener.AcceptTcpClientAsync();
        listener.Stop();
        await using var clientInner = new LinuxEpollStream(clientTcp.Client, ownsSocket: true);
        await using var serverInner = new LinuxEpollStream(serverTcp.Client, ownsSocket: true);
        await using var client = new TlsStream(clientInner, leaveInnerStreamOpen: true);
        await using var server = new TlsStream(serverInner, leaveInnerStreamOpen: true);
        Task serverAuth = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = SslProtocols.Tls13,
        });
        await client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        });
        await serverAuth;

        byte[] first = new byte[12000];
        byte[] second = new byte[12000];
        first[0] = 1;
        second[0] = 2;
        await client.WriteAsync(first);
        await client.WriteAsync(second);
        var got = new byte[first.Length + second.Length];
        int read = await server.ReadAsync(got);
        Assert.AreEqual(got.Length, read, "both records should arrive in one read");
        Assert.AreEqual(1, got[0]);
        Assert.AreEqual(2, got[first.Length]);
    }

    [TestMethod]
    [Timeout(20000)]
    public void KillSwitchProbe_ReturnsNetworkStream()
    {
        RequireLinux();
        if (!string.Equals(Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL"), "0", StringComparison.Ordinal))
        {
            Assert.Inconclusive("Runs in a fresh process with the kill switch set.");
            return;
        }

        var (client, server) = Pair();
        using var stream = TcpTransportFactory.CreateTcpTransport(client, ownsSocket: true);
        server.Dispose();
        Assert.IsInstanceOfType<NetworkStream>(stream);
    }

    [TestMethod]
    [Timeout(120000)]
    public void KillSwitch_LatchesOffAndFallsBackToNetworkStream()
    {
        RequireLinux();
        Assert.IsTrue(LinuxEpollEngine.EnabledFor(null));
        Assert.IsTrue(LinuxEpollEngine.EnabledFor("1"));
        Assert.IsFalse(LinuxEpollEngine.EnabledFor("0"));
        Assert.IsTrue(LinuxEpollEngine.IsEnabled);

        string assemblyDir = Path.GetDirectoryName(typeof(LinuxEpollStreamTests).Assembly.Location)!;
        string project = Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "Titanium.Web.Proxy.UnitTests.csproj"));
        var start = new ProcessStartInfo
        {
            FileName = FindDotNet(),
            Arguments = "test \"" + project + "\" -c Release --no-build --nologo --filter FullyQualifiedName~KillSwitchProbe_ReturnsNetworkStream",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["TITANIUM_LINUX_EPOLL"] = "0";
        start.Environment["TITANIUM_IO_URING"] = "0";
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, output);
        Assert.IsTrue(LinuxEpollEngine.IsEnabled);
    }

    [TestMethod]
    public void ReactorResume_CapsInlineDepthAndStaysOffTheCallerThread()
    {
        Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
        Assert.IsFalse(LinuxEpollEngine.ReactorResume.Begin(out _));

        LinuxEpollEngine.ReactorResume.Enter();
        try
        {
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.OnReactor);
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.Begin(out int first));
            Assert.AreEqual(0, first);
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.Begin(out int second));
            Assert.AreEqual(1, second);
            Assert.IsFalse(LinuxEpollEngine.ReactorResume.Begin(out int blocked));
            Assert.AreEqual(LinuxEpollEngine.ReactorResume.MaxDepth, blocked);
            LinuxEpollEngine.ReactorResume.End(1);
            LinuxEpollEngine.ReactorResume.End(0);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }

        Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
        Assert.IsFalse(LinuxEpollEngine.ReactorResume.Begin(out _));
    }

    [TestMethod]
    public void ReactorResume_PublishSetsResultAndExceptionOnAndOffTheReactor()
    {
        PublishAndCheck(11, null, onReactor: false);
        PublishAndCheck(0, new InvalidOperationException("off-reactor"), onReactor: false);

        LinuxEpollEngine.ReactorResume.Enter();
        try
        {
            PublishAndCheck(13, null, onReactor: true);
            PublishAndCheck(0, new InvalidOperationException("on-reactor"), onReactor: true);
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.Begin(out int depth));
            Assert.AreEqual(0, depth);
            LinuxEpollEngine.ReactorResume.End(depth);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }

        Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
    }

    private static void PublishAndCheck(int result, Exception? error, bool onReactor)
    {
        var core = new ManualResetValueTaskSourceCore<int> { RunContinuationsAsynchronously = true };
        var box = new PublishBox();
        short version = core.Version;
        core.OnCompleted(
            static state =>
            {
                var captured = (PublishBox)state!;
                captured.SawReactor = LinuxEpollEngine.ReactorResume.OnReactor;
                captured.Ran = true;
            },
            box,
            version,
            ValueTaskSourceOnCompletedFlags.None);

        LinuxEpollEngine.ReactorResume.Publish(ref core, result, error);
        if (onReactor)
        {
            Assert.IsTrue(box.Ran);
            Assert.IsTrue(box.SawReactor);
        }
        else
        {
            Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
        }

        if (error == null)
        {
            Assert.AreEqual(result, core.GetResult(version));
            return;
        }

        InvalidOperationException thrown = Assert.ThrowsExactly<InvalidOperationException>(() => core.GetResult(version));
        Assert.AreEqual(error.Message, thrown.Message);
    }

    private sealed class PublishBox
    {
        internal bool SawReactor;
        internal bool Ran;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ParkedReadResumesOnTheEpollReactor()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        byte[] buffer = new byte[8];
        Task<int> pending = pair.Client.ReadAsync(buffer).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(pending.IsCompleted, "The read completed before the peer wrote.");

        string? resumed = null;
        Task observed = pending.ContinueWith(
            task => resumed = Thread.CurrentThread.Name,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        await pair.Server.WriteAsync(new byte[] { 4, 5 });
        await observed;

        Assert.AreEqual(2, pending.Result);
        Assert.IsNotNull(resumed);
        StringAssert.StartsWith(resumed, "titanium-epoll-");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ParkedWriteResumesOnTheEpollReactor()
    {
        RequireLinux();
        (Socket client, Socket server) = Pair();
        client.SendBufferSize = 4 * 1024;
        await using var clientStream = EpollOf(client);
        await using var serverStream = EpollOf(server);
        byte[] blob = new byte[512 * 1024];
        Task write = clientStream.WriteAsync(blob).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(write.IsCompleted, "The send buffer absorbed the whole write.");

        string? resumed = null;
        Task observed = write.ContinueWith(
            _ => resumed = Thread.CurrentThread.Name,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        byte[] sink = new byte[64 * 1024];
        while (!write.IsCompleted)
        {
            int n = await serverStream.ReadAsync(sink);
            if (n == 0)
            {
                break;
            }
        }

        await write;
        await observed;
        Assert.IsNotNull(resumed);
        StringAssert.StartsWith(resumed, "titanium-epoll-");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task SyncReadOnTheReactorFailsInsteadOfDeadlocking()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        byte[] buffer = new byte[4];
        Task<int> pending = pair.Client.ReadAsync(buffer).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(pending.IsCompleted);

        Exception? caught = null;
        Task observed = pending.ContinueWith(
            task =>
            {
                try
                {
                    Assert.AreEqual(1, task.Result);
                    int read = pair.Client.Read(new byte[4]);
                    throw new AssertFailedException("Synchronous read returned " + read + " on the reactor.");
                }
                catch (Exception ex)
                {
                    caught = ex;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        await pair.Server.WriteAsync(new byte[] { 9 });
        await observed;

        Assert.IsInstanceOfType<InvalidOperationException>(caught);
        StringAssert.Contains(caught!.Message, "reactor thread");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task KeepAliveRequestResponse()
    {
        RequireLinux();
        await WarmAsync();
        long modifies = LinuxEpollEngine.ModifyCount;
        long adds = LinuxEpollEngine.AddCount;
        await using var pair = await OpenAsync();
        byte[] request = "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
        byte[] response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray();
        for (int i = 0; i < 20; i++)
        {
            await pair.Client.WriteAsync(request);
            await ReadExactly(pair.Server, request.Length);
            await pair.Server.WriteAsync(response);
            byte[] got = await ReadExactly(pair.Client, response.Length);
            CollectionAssert.AreEqual(response, got);
        }

        Assert.AreEqual(modifies, LinuxEpollEngine.ModifyCount);
        Assert.AreEqual(adds + 2, LinuxEpollEngine.AddCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task StreamingTwoMegabytesFullAndPartialBuffers()
    {
        RequireLinux();
        byte[] payload = new byte[2 * 1024 * 1024];
        Random.Shared.NextBytes(payload);
        await using (var pair = await OpenAsync())
        {
            await pair.Server.WriteAsync(payload);
            byte[] got = await ReadExactly(pair.Client, payload.Length, 64 * 1024);
            CollectionAssert.AreEqual(payload, got);
        }

        await using (var pair = await OpenAsync())
        {
            await pair.Server.WriteAsync(payload);
            byte[] got = await ReadExactly(pair.Client, payload.Length, 100);
            CollectionAssert.AreEqual(payload, got);
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ShortReadWaitsForTheNextEdge()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        await pair.Server.WriteAsync(new byte[] { 1, 2, 3, 4, 5 });
        byte[] first = new byte[4096];
        int firstCount = await pair.Client.ReadAsync(first);
        Assert.AreEqual(5, firstCount);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, first[..5]);
        byte[] second = new byte[16];
        Task<int> pending = pair.Client.ReadAsync(second).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(pending.IsCompleted);
        await pair.Server.WriteAsync(new byte[] { 9 });
        int n = await pending;
        Assert.AreEqual(1, n);
        Assert.AreEqual(9, second[0]);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ShortReadThenPeerCloseReturnsEof()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        await pair.Server.WriteAsync(new byte[] { 1, 2, 3, 4, 5 });
        pair.ServerSocket.Shutdown(SocketShutdown.Send);
        byte[] first = new byte[4096];
        int firstCount = await pair.Client.ReadAsync(first);
        Assert.AreEqual(5, firstCount);
        byte[] second = new byte[16];
        Task<int> pending = pair.Client.ReadAsync(second).AsTask();
        Task finished = await Task.WhenAny(pending, Task.Delay(2000));
        Assert.AreSame(pending, finished);
        Assert.AreEqual(0, await pending);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task BidirectionalConcurrentEcho()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        await Task.WhenAll(Echo(pair.Client, pair.Server, 1), Echo(pair.Server, pair.Client, 2));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task CancellationDuringReadCompletes()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        using var cancel = new CancellationTokenSource();
        Task<int> pending = pair.Client.ReadAsync(new byte[32], cancel.Token).AsTask();
        await Task.Delay(40);
        cancel.Cancel();
        Task finished = await Task.WhenAny(pending, Task.Delay(3000));
        Assert.AreSame(pending, finished);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task DisposeDuringReadReleasesDescriptors()
    {
        RequireLinux();
        await WarmAsync();
        int before = StableFdCount();
        var (client, server) = Pair();
        var stream = EpollOf(client);
        Task<int> pending = stream.ReadAsync(new byte[32]).AsTask();
        await Task.Delay(40);
        stream.Dispose();
        server.Dispose();
        Task finished = await Task.WhenAny(pending, Task.Delay(3000));
        Assert.AreSame(pending, finished);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await pending);
        Assert.AreEqual(0, StableFdCount() - before);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task DisposeAsyncDuringReadReleasesDescriptors()
    {
        RequireLinux();
        await WarmAsync();
        int before = StableFdCount();
        var (client, server) = Pair();
        var stream = EpollOf(client);
        Task<int> pending = stream.ReadAsync(new byte[32]).AsTask();
        await Task.Delay(40);
        await stream.DisposeAsync();
        server.Dispose();
        Task finished = await Task.WhenAny(pending, Task.Delay(3000));
        Assert.AreSame(pending, finished);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await pending);
        Assert.AreEqual(0, StableFdCount() - before);
    }

    [TestMethod]
    [Timeout(15000)]
    public void SyncReadAndWriteHonorTimeout()
    {
        RequireLinux();
        var (client, server) = Pair();
        using var clientStream = EpollOf(client);
        using var serverStream = EpollOf(server);
        byte[] payload = [7, 8, 9, 10];
        clientStream.Write(payload);
        byte[] got = new byte[payload.Length];
        ReadExactlySync(serverStream, got);
        CollectionAssert.AreEqual(payload, got);

        serverStream.ReadTimeout = 200;
        IOException error = Assert.Throws<IOException>(() => serverStream.Read(new byte[8]));
        Assert.IsInstanceOfType<SocketException>(error.InnerException);
        Assert.AreEqual(SocketError.TimedOut, ((SocketException)error.InnerException).SocketErrorCode);
    }

    [TestMethod]
    [Timeout(20000)]
    public void AFullSendBufferParksTheWriteUntilThePeerReads()
    {
        RequireLinux();
        if (LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("This test uses the epoll stream.");
            return;
        }

        (Socket clientSocket, Socket serverSocket) = Pair();
        clientSocket.SendBufferSize = 1024;
        serverSocket.ReceiveBufferSize = 1024;
        using var client = EpollOf(clientSocket);
        using var server = EpollOf(serverSocket);
        byte[] payload = new byte[256 * 1024];
        payload[1] = 3;
        Task write = Task.Run(() => client.Write(payload));
        byte[] got = new byte[payload.Length];
        int filled = 0;
        while (filled < got.Length)
        {
            int read = server.Read(got, filled, Math.Min(4096, got.Length - filled));
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        Assert.IsTrue(write.Wait(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(payload.Length, filled);
        Assert.AreEqual(3, got[1]);
        client.Write(ReadOnlySpan<byte>.Empty);
        serverSocket.Shutdown(SocketShutdown.Send);
        Assert.AreEqual(0, client.Read(new byte[4]));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task EmptyReadAndWriteAndEof()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        Assert.AreEqual(0, await pair.Client.ReadAsync(Memory<byte>.Empty));
        await pair.Client.WriteAsync(ReadOnlyMemory<byte>.Empty);
        pair.ServerSocket.Shutdown(SocketShutdown.Send);
        byte[] buffer = new byte[8];
        Assert.AreEqual(0, await pair.Client.ReadAsync(buffer));
        Assert.AreEqual(0, await pair.Client.ReadAsync(buffer));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ConcurrentConnectionsRoundTrip()
    {
        RequireLinux();
        const int connections = 32;
        Task[] work = new Task[connections];
        for (int i = 0; i < connections; i++)
        {
            byte marker = (byte)(i + 1);
            work[i] = RoundTrip(marker);
        }

        await Task.WhenAll(work);
    }

    private static async Task RoundTrip(byte marker)
    {
        await using var pair = await OpenAsync();
        for (int i = 0; i < 20; i++)
        {
            byte[] message = new byte[1024];
            Array.Fill(message, marker);
            await pair.Client.WriteAsync(message);
            byte[] got = await ReadExactly(pair.Server, message.Length);
            CollectionAssert.AreEqual(message, got);
        }
    }

    private static async Task Echo(Stream from, Stream to, byte marker)
    {
        byte[] message = new byte[8192];
        Array.Fill(message, marker);
        Task write = from.WriteAsync(message).AsTask();
        byte[] got = await ReadExactly(to, message.Length);
        await write;
        CollectionAssert.AreEqual(message, got);
    }

    private static async Task WarmAsync()
    {
        await using var pair = await OpenAsync();
        await pair.Client.WriteAsync(new byte[] { 1 });
        await ReadExactly(pair.Server, 1);
    }

    [TestMethod]
    [Timeout(20000)]
    public void SyncSurfaceAndADisposedSocketFallBack()
    {
        RequireLinux();
        (Socket client, Socket server) = Pair();
        using (server)
        using (var stream = new LinuxEpollStream(client, ownsSocket: false))
        {
            Assert.IsTrue(stream.CanRead);
            Assert.IsTrue(stream.CanWrite);
            Assert.IsFalse(stream.CanSeek);
            Assert.IsTrue(stream.CanTimeout);
            Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Length);
            Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Position);
            Assert.ThrowsExactly<NotSupportedException>(() => stream.Position = 1);
            Assert.ThrowsExactly<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
            Assert.ThrowsExactly<NotSupportedException>(() => stream.SetLength(1));
            stream.Flush();
            stream.FlushAsync().GetAwaiter().GetResult();
            stream.ReadTimeout = 2000;
            stream.WriteTimeout = 2000;
            Assert.AreEqual(2000, stream.ReadTimeout);
            Assert.AreEqual(2000, stream.WriteTimeout);
            Assert.AreEqual(0, stream.Read(Array.Empty<byte>(), 0, 0));
            stream.Write(Array.Empty<byte>(), 0, 0);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.IsTrue(stream.ReadAsync(new byte[1], 0, 1, canceled.Token).IsCanceled);
            Assert.IsTrue(stream.WriteAsync(new byte[1], 0, 1, canceled.Token).IsCanceled);
            Assert.IsTrue(stream.FlushAsync(canceled.Token).IsCanceled);
            server.Send(new byte[] { 6 });
            var got = new byte[1];
            Assert.AreEqual(1, stream.Read(got, 0, 1));
            Assert.AreEqual(6, got[0]);
            stream.Write(new byte[] { 8 }, 0, 1);
            Assert.AreEqual(1, server.Receive(got));
            Assert.AreEqual(8, got[0]);
            stream.ShutdownSend();
            stream.Dispose();
            stream.Dispose();
            Assert.IsFalse(stream.CanRead);
            Assert.ThrowsExactly<ObjectDisposedException>(() => stream.Read(got, 0, 1));
            Assert.ThrowsExactly<ObjectDisposedException>(() => stream.Write(got, 0, 1));
            Assert.ThrowsExactly<ObjectDisposedException>(() => _ = stream.ReadTimeout);
            Assert.ThrowsExactly<ObjectDisposedException>(() => stream.ShutdownSend());
        }

        client.Dispose();
        var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closed.Dispose();
        using var fallen = new LinuxEpollStream(closed, ownsSocket: false);
        Assert.Throws<IOException>(() => fallen.Read(new byte[1], 0, 1));
    }

    [TestMethod]
    public void ReactorCount_ScalesWithCoresAndStaysInRange()
    {
        int expected = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        Assert.AreEqual(expected, LinuxEpollEngine.ReactorCount);
        Assert.IsTrue(LinuxEpollEngine.ReactorCount is >= 2 and <= 6);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ShortReadDoesNotStallTheNextPayload()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        await pair.Server.WriteAsync(new byte[] { 1, 2, 3 });
        byte[] wide = new byte[64];
        int first = await pair.Client.ReadAsync(wide);
        Assert.AreEqual(3, first);
        await pair.Server.WriteAsync(new byte[] { 4, 5 });
        int second = await pair.Client.ReadAsync(wide.AsMemory(0, 8));
        Assert.AreEqual(2, second);
        Assert.AreEqual(4, wide[0]);
        Assert.AreEqual(5, wide[1]);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task FullBufferReadDoesNotStrandTheTail()
    {
        RequireLinux();
        await using var pair = await OpenAsync();
        byte[] payload = { 1, 2, 3, 4, 5, 6, 7, 8 };
        await pair.Server.WriteAsync(payload);
        await Task.Delay(30);
        byte[] head = new byte[4];
        Assert.AreEqual(4, await pair.Client.ReadAsync(head));
        byte[] tail = new byte[4];
        Task<int> pending = pair.Client.ReadAsync(tail).AsTask();
        Task finished = await Task.WhenAny(pending, Task.Delay(2000));
        Assert.AreSame(pending, finished, "a full recv must leave the unread tail readable");
        Assert.AreEqual(4, await pending);
        CollectionAssert.AreEqual(new byte[] { 5, 6, 7, 8 }, tail);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task CloseFromReadContinuation_ReleasesRegistrationAndDisposesSocketOffTheReactor()
    {
        RequireLinux();
        using var proxy = new ProxyServer(false, false, false);
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);
        using var client = new RecordingDisposeSocket();
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        using var server = listener.Accept();
        var stream = EpollOf(client);
        var connection = new TcpClientConnection(proxy, client);
        typeof(TcpClientConnection).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, stream);

        bool tornDownDuringDispose = false;
        client.OnDispose = () => tornDownDuringDispose = !stream.CanRead;

        Task<int> pending = stream.ReadAsync(new byte[8]).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(pending.IsCompleted, "the read must park until the peer writes.");

        string? reactorThread = null;
        Task continuation = pending.ContinueWith(
            task =>
            {
                Assert.AreEqual(1, task.Result);
                reactorThread = Thread.CurrentThread.Name;
                var started = Stopwatch.StartNew();
                connection.CloseGracefully();
                Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(1),
                    "closing must not wait for the registration on the reactor.");
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        server.Send(new byte[] { 7 });
        await continuation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsNotNull(reactorThread);
        StringAssert.StartsWith(reactorThread, "titanium-epoll-");
        Assert.IsFalse(stream.CanRead, "the close must tear down the stream registration.");
        Assert.IsTrue(SpinWait.SpinUntil(() => client.SafeHandle.IsClosed, TimeSpan.FromSeconds(5)),
            "the deferred socket dispose must complete.");
        Assert.IsTrue(tornDownDuringDispose, "the registration must be released before socket dispose.");
        Assert.IsNotNull(client.DisposeThreadName);
        Assert.IsFalse(client.DisposeThreadName!.StartsWith("titanium-epoll-", StringComparison.Ordinal),
            "socket dispose must run off the reactor thread.");
        connection.Dispose();
        await stream.DisposeAsync();
    }

    [TestMethod]
    [Timeout(15000)]
    public void TryTakeSocketClose_WalksTlsAndManagedWrappers()
    {
        RequireLinux();
        var (client, server) = Pair();
        using (server)
        {
            var stream = new LinuxEpollStream(client, ownsSocket: true);
            using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
            Assert.IsFalse(LinuxEpollStream.TryTakeSocketClose(new MemoryStream()));
            Assert.IsTrue(LinuxEpollStream.TryTakeSocketClose(tls));
            Assert.IsTrue(client.SafeHandle.IsClosed);
        }

        var (managedClient, managedServer) = Pair();
        using (managedServer)
        {
            var transport = new LinuxEpollStream(managedClient, ownsSocket: true);
            using var managed = new TlsStream(transport, leaveInnerStreamOpen: true);
            Assert.IsTrue(LinuxEpollStream.TryTakeSocketClose(managed));
            Assert.IsTrue(managedClient.SafeHandle.IsClosed);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void FindOwner_WalksNestedPeekHttpStream()
    {
        RequireLinux();
        var (client, server) = Pair();
        using (server)
        {
            using var transport = new LinuxEpollStream(client, ownsSocket: true);
            using var peek = new HttpStream(new ProxyServer(), transport, new DefaultBufferPool(),
                CancellationToken.None, leaveOpen: true);
            using var tls = new TlsStream(peek, leaveInnerStreamOpen: true);
            using var outer = new HttpStream(new ProxyServer(), tls, new DefaultBufferPool(),
                CancellationToken.None, leaveOpen: true);

            Assert.AreSame(transport, LinuxEpollStream.FindOwner(outer));
            Assert.AreSame(transport, LinuxEpollStream.FindOwner(tls));
            Assert.IsNull(LinuxEpollStream.FindOwner(new MemoryStream()));
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void LateHandoff_ClosesASocketTheDisposedStreamNeverOwned()
    {
        RequireLinux();
        var (client, server) = Pair();
        using (server)
        {
            var stream = new LinuxEpollStream(client, ownsSocket: false);
            stream.Dispose();
            Assert.IsFalse(client.SafeHandle.IsClosed);
            Assert.IsTrue(stream.TryTakeSocketClose());
            Assert.IsTrue(client.SafeHandle.IsClosed);
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public void TrySetLinger_IsIgnoredOnceTheStreamClaimsTheSocket()
    {
        RequireLinux();
        var (client, server) = Pair();
        using (server)
        {
            var stream = new LinuxEpollStream(client, ownsSocket: true);
            Assert.IsTrue(stream.TrySetLinger(new LingerOption(true, 0)));
            LingerOption? linger = client.LingerState;
            Assert.IsNotNull(linger);
            Assert.IsTrue(linger.Enabled);
            Assert.AreEqual(0, linger.LingerTime);
            stream.Dispose();
            Assert.IsFalse(stream.TrySetLinger(new LingerOption(false, 0)));
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task RapidPeerCloseReturnsEof()
    {
        RequireLinux();
        for (int i = 0; i < 20; i++)
        {
            var (client, server) = Pair();
            await using var stream = EpollOf(client);
            server.Dispose();
            Assert.AreEqual(0, await stream.ReadAsync(new byte[16]));
        }
    }

    private static LinuxEpollStream EpollOf(Socket socket) =>
        (LinuxEpollStream)TcpTransportFactory.CreateTcpTransport(
            socket, ownsSocket: true, Titanium.Web.Proxy.LinuxTransportMode.Epoll);

    private static async Task<Connected> OpenAsync()
    {
        var (client, server) = Pair();
        var clientStream = EpollOf(client);
        var serverStream = EpollOf(server);
        await Task.Yield();
        return new Connected(clientStream, serverStream, server);
    }

    private static async Task<byte[]> ReadExactly(Stream stream, int length, int chunk = 0)
    {
        byte[] buffer = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int size = chunk <= 0 ? length - offset : Math.Min(chunk, length - offset);
            int read = await stream.ReadAsync(buffer.AsMemory(offset, size));
            if (read == 0)
            {
                throw new IOException("The peer closed the socket before the expected bytes arrived.");
            }

            offset += read;
        }

        return buffer;
    }

    private static void ReadExactlySync(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read == 0)
            {
                throw new IOException("The peer closed the socket before the expected bytes arrived.");
            }

            offset += read;
        }
    }

    private static (Socket Client, Socket Server) Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(64);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        Socket server = listener.Accept();
        client.NoDelay = true;
        server.NoDelay = true;
        return (client, server);
    }

    private sealed class RecordingDisposeSocket : Socket
    {
        private int _recorded;

        internal RecordingDisposeSocket()
            : base(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
        }

        internal string? DisposeThreadName { get; private set; }

        internal Action? OnDispose { get; set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _recorded, 1) == 0)
            {
                DisposeThreadName = Thread.CurrentThread.Name;
                OnDispose?.Invoke();
            }

            base.Dispose(disposing);
        }
    }

    private static int StableFdCount()
    {
        int first = CountFds();
        int second = CountFds();
        return Math.Min(first, second);
    }

    private static int CountFds()
    {
        int count = 0;
        foreach (string _ in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            count++;
        }

        return count;
    }

    private static string FindDotNet()
    {
        string file = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            string rooted = Path.Combine(root, file);
            if (File.Exists(rooted))
            {
                return rooted;
            }
        }

        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", file);
        return File.Exists(local) ? local : file;
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux epoll transport is exercised on Linux.");
        }
    }

    private sealed class Connected : IAsyncDisposable
    {
        internal Connected(LinuxEpollStream client, LinuxEpollStream server, Socket serverSocket)
        {
            Client = client;
            Server = server;
            ServerSocket = serverSocket;
        }

        internal LinuxEpollStream Client { get; }

        internal LinuxEpollStream Server { get; }

        internal Socket ServerSocket { get; }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }
}
