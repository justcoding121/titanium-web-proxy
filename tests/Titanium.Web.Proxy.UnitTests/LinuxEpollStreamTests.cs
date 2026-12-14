using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Network.Tcp;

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
        bool probe = !disabled && LinuxIoUringProbe.TryProbeTcp();
        bool reactor = probe && LinuxIoUringEngine.EnsureStarted();
        var chosen = TcpTransportFactory.SelectAuto(
            disabled, probe, reactor, LinuxEpollEngine.IsEnabled, Environment.ProcessorCount);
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
        var probe = (IPendingByteSource)stream;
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
    public void ReactorResume_DefersOnTheReactorAndRefusesOffIt()
    {
        Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
        Assert.IsFalse(LinuxEpollEngine.ReactorResume.TryDefer(new RecordingPending()));

        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        LinuxEpollEngine.ReactorResume.Enter(trampoline);
        try
        {
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.OnReactor);
            var first = new RecordingPending();
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(first));
            Assert.AreEqual(1, trampoline.Count);
            Assert.IsNull(first.Thread);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }

        Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
        Assert.IsFalse(LinuxEpollEngine.ReactorResume.TryDefer(new RecordingPending()));
    }

    [TestMethod]
    public void ReactorResume_DrainRunsDeferredCompletionsInOrderOnTheReactor()
    {
        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        var order = new List<int>();
        var first = new RecordingPending(order, 1);
        var second = new RecordingPending(order, 2);
        LinuxEpollEngine.ReactorResume.Enter(trampoline);
        try
        {
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(first));
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(second));
            LinuxEpollEngine.ReactorResume.Drain();

            CollectionAssert.AreEqual(new[] { 1, 2 }, order);
            Assert.AreEqual(0, trampoline.Count);
            Assert.IsTrue(first.SawReactor);
            Assert.IsTrue(second.SawReactor);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }
    }

    [TestMethod]
    public void ReactorResume_DrainRunsWorkEnqueuedFromACompletionWithoutRecursing()
    {
        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        var order = new List<int>();
        var nested = new RecordingPending(order, 3);
        var outer = new RecordingPending(order, 1) { OnComplete = () => LinuxEpollEngine.ReactorResume.TryDefer(nested) };
        LinuxEpollEngine.ReactorResume.Enter(trampoline);
        try
        {
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(outer));
            LinuxEpollEngine.ReactorResume.Drain();
            CollectionAssert.AreEqual(new[] { 1, 3 }, order);
            Assert.AreEqual(0, trampoline.Count);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }
    }

    [TestMethod]
    public void ReactorResume_TrampolineCompactsAndGrowsWithoutLosingOrder()
    {
        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        var order = new List<int>();
        LinuxEpollEngine.ReactorResume.Enter(trampoline);
        try
        {
            // Head advance past the tail forces a compaction, then the tail refills to capacity.
            for (int i = 0; i < 40; i++)
            {
                Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(new RecordingPending(order, i)));
            }

            for (int i = 0; i < 20; i++)
            {
                LinuxEpollEngine.ReactorResume.Drain();
                Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(new RecordingPending(order, 100 + i)));
            }

            LinuxEpollEngine.ReactorResume.Drain();
            Assert.AreEqual(60, order.Count);
            for (int i = 0; i < 40; i++)
            {
                Assert.AreEqual(i, order[i]);
            }

            for (int i = 0; i < 20; i++)
            {
                Assert.AreEqual(100 + i, order[40 + i]);
            }

            Assert.AreEqual(0, trampoline.Count);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }
    }

    [TestMethod]
    public void ReactorResume_TrampolineClearDropsQueuedWork()
    {
        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        var order = new List<int>();
        LinuxEpollEngine.ReactorResume.Enter(trampoline);
        try
        {
            Assert.IsTrue(LinuxEpollEngine.ReactorResume.TryDefer(new RecordingPending(order, 7)));
            trampoline.Clear();
            Assert.AreEqual(0, trampoline.Count);
            LinuxEpollEngine.ReactorResume.Drain();
            Assert.AreEqual(0, order.Count);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }
    }

    [TestMethod]
    public void ReactorResume_DrainOffTheReactorDoesNothing()
    {
        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        var order = new List<int>();
        trampoline.Enqueue(new RecordingPending(order, 1));
        LinuxEpollEngine.ReactorResume.Drain();
        Assert.AreEqual(0, order.Count);
        Assert.AreEqual(1, trampoline.Count);
    }

    private sealed class RecordingPending : LinuxEpollEngine.ReactorResume.IPending
    {
        private readonly List<int>? _order;
        private readonly int _id;

        internal RecordingPending()
        {
        }

        internal RecordingPending(List<int> order, int id)
        {
            _order = order;
            _id = id;
        }

        internal Thread? Thread { get; private set; }

        internal bool SawReactor { get; private set; }

        internal Action? OnComplete { get; init; }

        public void CompleteDeferred()
        {
            Thread = System.Threading.Thread.CurrentThread;
            SawReactor = LinuxEpollEngine.ReactorResume.OnReactor;
            _order?.Add(_id);
            OnComplete?.Invoke();
        }
    }

    [TestMethod]
    public void ReactorResume_PublishStaysAsynchronousSoAShardNeverRunsCallerWork()
    {
        PublishAndCheck(11, null);
        PublishAndCheck(0, new InvalidOperationException("off-reactor"));

        var trampoline = new LinuxEpollEngine.ReactorResume.Trampoline();
        LinuxEpollEngine.ReactorResume.Enter(trampoline);
        try
        {
            // Even on the reactor, Publish is the fallback for work that was not deferred, so it must
            // hand the continuation off rather than run it on the shard inside the caller's frame.
            PublishAndCheck(13, null);
            PublishAndCheck(0, new InvalidOperationException("on-reactor"));
            Assert.AreEqual(0, trampoline.Count);
        }
        finally
        {
            LinuxEpollEngine.ReactorResume.Leave();
        }

        Assert.IsFalse(LinuxEpollEngine.ReactorResume.OnReactor);
    }

    private static void PublishAndCheck(int result, Exception? error)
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

        Assert.IsInstanceOfType(caught, typeof(InvalidOperationException));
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
        int expected = LinuxEpollEngine.ResolveShardCount(Environment.ProcessorCount);
        Assert.AreEqual(expected, LinuxEpollEngine.ReactorCount);
        Assert.IsTrue(LinuxEpollEngine.ReactorCount is >= 1 and <= 6);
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
