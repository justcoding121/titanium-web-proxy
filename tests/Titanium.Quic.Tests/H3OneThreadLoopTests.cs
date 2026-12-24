#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The HTTP/3 one-thread loop: ownership, mixed-mode send, deadlines, isolation, and fallback.
/// Linux-only cases are inconclusive elsewhere so they are skipped, not passed.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3OneThreadLoopTests
{
    [TestCleanup]
    public void Cleanup()
    {
        H3OneThreadGate.ResetForTest();
        H3OneThreadGate.FailStartForTest = false;
        ManagedQuicListener.ThrowOnNextFinishForTest = false;
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SwitchOffKeepsTodaysListener()
    {
        H3OneThreadGate.ResetForTest();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Assert.IsFalse(listener.OneThreadActiveForTest, "the switch is off, so today's receive loops run");
        Assert.AreEqual(ManagedQuicListener.ShardCountForTest, listener.OneThreadLoopCountForTest == 0
            ? ManagedQuicListener.ShardCountForTest
            : listener.OneThreadLoopCountForTest);
        await EchoOnce(listener);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SwitchOffShardCountMatchesToday()
    {
        H3OneThreadGate.ResetForTest();
        int before = ManagedQuicListener.ShardCountForTest;
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Assert.IsFalse(listener.OneThreadActiveForTest);
        Assert.AreEqual(before, ManagedQuicListener.ShardCountForTest);
        if (!OperatingSystem.IsLinux())
        {
            Assert.AreEqual(1, before);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task OwnedConnectionStaysOnItsLoop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        int callbackThread = 0;
        await using ManagedQuicListener listener = await Listen(certificate, () => callbackThread = Environment.CurrentManagedThreadId);
        Assert.IsTrue(listener.OneThreadActiveForTest);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop? loop = ManagedQuicListener.LoopForTest(pair.Server);
        Assert.IsNotNull(loop, "the accepted connection is bound to the loop that received it");
        Assert.AreNotEqual(0, loop.ThreadIdForTest);
        Assert.AreNotEqual(loop.ThreadIdForTest, Environment.CurrentManagedThreadId, "the test thread is not the loop");
        Assert.AreNotEqual(loop.ThreadIdForTest, callbackThread, "the certificate callback does not run on the loop");
        await EchoOnce(pair);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task PostsFromManyThreadsAreNotLost()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        const int workers = 8;
        const int each = 20;
        var tasks = new Task[workers];
        int completed = 0;
        for (int i = 0; i < workers; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                for (int n = 0; n < each; n++)
                {
                    await pair.Server.PingAsync();
                    Interlocked.Increment(ref completed);
                }
            });
        }

        await Task.WhenAll(tasks);
        Assert.AreEqual(workers * each, completed, "every posted ping finished");
        Assert.IsTrue(pair.Server.SessionForTest.OffLoopFlushPostsForTest > 0, "off-loop writers posted to the loop");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EarlierDeadlineFromAnotherThreadShortensTheWait()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        ManagedQuicListener.OneThreadLoop loop = ManagedQuicListener.LoopForTest(pair.Server)!;
        await Task.Delay(50);
        int wakesBefore = loop.WakeCountForTest;
        long due = DateTime.UtcNow.AddMilliseconds(200).Ticks;
        listener.ArmOwnedDeadlineForTest(pair.Server, due);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (loop.WakeCountForTest <= wakesBefore && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(loop.WakeCountForTest > wakesBefore, "an earlier deadline woke the loop instead of waiting out the previous timeout");
        Assert.IsTrue(loop.LastWaitTimeoutMsForTest <= 250, "the next wait is bounded by the earlier deadline, last wait " + loop.LastWaitTimeoutMsForTest);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task HeavyConnectionDoesNotHoldALightNeighbour()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.AdvertisedBidirectionalStreams = 64;
        await using Pair heavy = await Connect(listener);
        await using Pair light = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task flood = Flood(heavy, cancel.Token);
        var started = DateTime.UtcNow;
        await EchoOnce(light);
        TimeSpan lightElapsed = DateTime.UtcNow - started;
        cancel.Cancel();
        try
        {
            await flood;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsTrue(lightElapsed < TimeSpan.FromSeconds(5), "the light connection finished while the heavy one was busy, took " + lightElapsed);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ExceptionOnOneConnectionClosesOnlyThatConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair first = await Connect(listener);
        ManagedQuicListener.ThrowOnNextFinishForTest = true;
        try
        {
            await first.Client.PingAsync();
        }
        catch (Exception)
        {
            // The faulted connection is closed. The ping may fail.
        }

        await Task.Delay(50);
        await using Pair second = await Connect(listener);
        await EchoOnce(second);
        Assert.IsTrue(listener.OneThreadActiveForTest, "the loop stayed up after one connection faulted");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task StartFailureFallsBackToTodaysPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop starts only on Linux.");
        }

        H3OneThreadGate.EnableForTest();
        H3OneThreadGate.FailStartForTest = true;
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        Assert.IsFalse(listener.OneThreadActiveForTest, "a failed loop start falls back to today's receive loops");
        await EchoOnce(listener);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ShutdownDuringTrafficIsBounded()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate);
        Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource();
        Task traffic = Flood(pair, cancel.Token);
        var started = DateTime.UtcNow;
        await listener.DisposeAsync();
        cancel.Cancel();
        try
        {
            await traffic;
        }
        catch (Exception)
        {
        }

        try
        {
            await pair.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
            // The listener already disposed the accepted connection.
        }

        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(8), "shutdown joined the loop without hanging");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task MixedModeServesSeveralStreamsOnOneConnection()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.AdvertisedBidirectionalStreams = 16;
        await using Pair pair = await Connect(listener);
        var work = new List<Task>();
        for (int i = 0; i < 4; i++)
        {
            work.Add(EchoStream(pair, (byte)(i + 1)));
        }

        await Task.WhenAll(work);
        await pair.Server.PingAsync();
        Assert.IsTrue(pair.Server.SessionForTest.OffLoopFlushPostsForTest > 0, "stream writes from the test thread posted to the loop");
    }

    private static void RequireLinuxLoop()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop runs only on Linux.");
        }

        H3OneThreadGate.EnableForTest();
    }

    private static async Task<ManagedQuicListener> Listen(X509Certificate2 certificate, Action? onCallback = null)
    {
        return await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) =>
            {
                onCallback?.Invoke();
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
    }

    private static async Task EchoOnce(ManagedQuicListener listener)
    {
        await using Pair pair = await Connect(listener);
        await EchoOnce(pair);
    }

    private static async Task EchoOnce(Pair pair)
    {
        await EchoStream(pair, 7);
    }

    private static async Task EchoStream(Pair pair, byte value)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new[] { value }, completeWrites: true, cancel.Token);
        ManagedQuicStream inbound = await accept;
        var buffer = new byte[1];
        int read = await inbound.ReadAsync(buffer, cancel.Token);
        Assert.AreEqual(1, read);
        Assert.AreEqual(value, buffer[0]);
        await inbound.WriteAsync(new[] { value }, completeWrites: true, cancel.Token);
        int back = await outbound.ReadAsync(buffer, cancel.Token);
        Assert.AreEqual(1, back);
        Assert.AreEqual(value, buffer[0]);
    }

    private static async Task Flood(Pair pair, CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancellationToken).AsTask();
        ManagedQuicStream inbound = await accept;
        var payload = new byte[1024];
        var sink = new byte[1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await stream.WriteAsync(payload, cancellationToken);
                int read = await inbound.ReadAsync(sink, cancellationToken);
                if (read <= 0)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (QuicException)
        {
        }
    }

    private static async Task<Pair> Connect(ManagedQuicListener listener)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        ManagedQuicConnection server = await accepted;
        return new Pair(client, server);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class Pair : IAsyncDisposable
    {
        internal Pair(ManagedQuicConnection client, ManagedQuicConnection server)
        {
            Client = client;
            Server = server;
        }

        internal ManagedQuicConnection Client { get; }

        internal ManagedQuicConnection Server { get; }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }
}
