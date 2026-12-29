using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

#pragma warning disable CA1416 // QuicException and QuicStreamType are the BCL types. The tests run on Windows, Linux, and macOS.

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class PeerStreamAcceptResumeTests
{
    [TestMethod]
    public async Task InlineAcceptResumesOnTheCompletingThreadWithoutTheLock()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        Task<ulong> wait = pair.Server.SessionForTest.WaitPeerStreamAsync(CancellationToken.None).AsTask();
        Assert.IsFalse(wait.IsCompleted);

        int resumeThread = 0;
        bool gateHeld = true;
        var done = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        wait.GetAwaiter().OnCompleted(() =>
        {
            resumeThread = Environment.CurrentManagedThreadId;
            gateHeld = pair.Server.SessionForTest.IsGateHeldByCurrentThread;
            done.TrySetResult(wait.GetAwaiter().GetResult());
        });

        int completeThread = Environment.CurrentManagedThreadId;
        Assert.IsTrue(pair.Server.SessionForTest.CompletePeerAcceptForTest(4));
        ulong id = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(4UL, id);
        Assert.AreEqual(completeThread, resumeThread);
        Assert.IsFalse(gateHeld);
    }

    [TestMethod]
    public async Task ListenerFlushResumesTheAcceptAsynchronously()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        Task<ulong> wait = pair.Server.SessionForTest.WaitPeerStreamAsync(CancellationToken.None).AsTask();
        Assert.IsFalse(wait.IsCompleted);

        int resumeThread = 0;
        bool resumedDuringFlush = false;
        bool flushReturned = false;
        int flushThread = Environment.CurrentManagedThreadId;
        var done = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        wait.GetAwaiter().OnCompleted(() =>
        {
            // The pool thread may run before the flush returns. Only a resume on the flushing thread itself is inline.
            resumedDuringFlush = Environment.CurrentManagedThreadId == flushThread && !Volatile.Read(ref flushReturned);
            resumeThread = Environment.CurrentManagedThreadId;
            done.TrySetResult(wait.GetAwaiter().GetResult());
        });

        Assert.IsTrue(pair.Server.SessionForTest.CompletePeerAcceptForTest(8, resumeInline: false));
        Volatile.Write(ref flushReturned, true);
        ulong id = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(8UL, id);
        Assert.AreNotEqual(0, resumeThread);
        Assert.IsFalse(resumedDuringFlush, "A listener flush must not resume the accept on the flushing thread.");
    }

    [TestMethod]
    public async Task CancelledAcceptStillThrowsAndDoesNotHoldTheLock()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        using var cancel = new CancellationTokenSource();
        Task<ulong> wait = pair.Server.SessionForTest.WaitPeerStreamAsync(cancel.Token).AsTask();
        Assert.IsFalse(wait.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(pair.Server.SessionForTest.IsGateHeldByCurrentThread);
    }

    [TestMethod]
    public async Task ConnectionCloseFailsTheParkedAccept()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        Task<ManagedQuicStream> wait = pair.Server.AcceptPeerInitiatedStreamAsync(CancellationToken.None).AsTask();
        await Task.Delay(30);
        pair.Server.SessionForTest.Close(0);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await wait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public async Task SeveralStreamsOpenedTogetherAreAcceptedWithoutAStuckWait()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        const int count = 8;
        for (int i = 0; i < count; i++)
        {
            ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await outbound.WriteAsync(new byte[] { (byte)i }, cancel.Token);
        }

        for (int i = 0; i < count; i++)
        {
            ManagedQuicStream inbound = await pair.Server.AcceptPeerInitiatedStreamAsync(cancel.Token)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            byte[] buf = new byte[1];
            int n = await inbound.ReadAsync(buf, cancel.Token);
            Assert.AreEqual(1, n);
        }
    }

    [TestMethod]
    public async Task BlockedInlineAcceptOnOneConnectionDoesNotStopAnother()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await using ManagedQuicConnection clientA = await ConnectAsync(listener, cancel.Token);
        await using ManagedQuicConnection serverA = await listener.AcceptConnectionAsync(cancel.Token);
        await using ManagedQuicConnection clientB = await ConnectAsync(listener, cancel.Token);
        await using ManagedQuicConnection serverB = await listener.AcceptConnectionAsync(cancel.Token);

        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        Task<ulong> waitA = serverA.SessionForTest.WaitPeerStreamAsync(cancel.Token).AsTask();
        waitA.GetAwaiter().OnCompleted(() =>
        {
            entered.Set();
            release.Wait(cancel.Token);
            _ = waitA.GetAwaiter().GetResult();
        });

        ManagedQuicStream streamA = await clientA.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await streamA.WriteAsync("a"u8.ToArray(), cancel.Token);
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));

        ManagedQuicStream streamB = await clientB.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await streamB.WriteAsync("b"u8.ToArray(), cancel.Token);
        ManagedQuicStream inboundB = await serverB.AcceptPeerInitiatedStreamAsync(cancel.Token)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        byte[] got = new byte[1];
        Assert.AreEqual(1, await inboundB.ReadAsync(got, cancel.Token));
        Assert.AreEqual((byte)'b', got[0]);

        release.Set();
    }

    [TestMethod]
    public async Task ManyStreamsOnOneConnectionDoNotDelayAnotherConnection()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await using ManagedQuicConnection clientA = await ConnectAsync(listener, cancel.Token);
        await using ManagedQuicConnection serverA = await listener.AcceptConnectionAsync(cancel.Token);
        await using ManagedQuicConnection clientB = await ConnectAsync(listener, cancel.Token);
        await using ManagedQuicConnection serverB = await listener.AcceptConnectionAsync(cancel.Token);

        var hold = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        Task<ulong> waitA = serverA.SessionForTest.WaitPeerStreamAsync(cancel.Token).AsTask();
        waitA.GetAwaiter().OnCompleted(() =>
        {
            entered.Set();
            hold.Wait(cancel.Token);
            _ = waitA.GetAwaiter().GetResult();
        });

        for (int i = 0; i < 8; i++)
        {
            ManagedQuicStream outbound = await clientA.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await outbound.WriteAsync(new byte[] { (byte)i }, cancel.Token);
        }

        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));

        ManagedQuicStream streamB = await clientB.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await streamB.WriteAsync("b"u8.ToArray(), cancel.Token);
        ManagedQuicStream inboundB = await serverB.AcceptPeerInitiatedStreamAsync(cancel.Token)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        byte[] got = new byte[1];
        Assert.AreEqual(1, await inboundB.ReadAsync(got, cancel.Token));
        hold.Set();
    }

    [TestMethod]
    public async Task CancelledAcceptAfterDequeuePutsTheStreamIdBack()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        using var cancel = new CancellationTokenSource();
        Task<ulong> wait = pair.Server.SessionForTest.WaitPeerStreamAsync(cancel.Token).AsTask();
        Assert.IsFalse(wait.IsCompleted);

        pair.Server.SessionForTest.AfterPeerAcceptDequeueForTest = () => cancel.Cancel();
        try
        {
            Assert.IsTrue(pair.Server.SessionForTest.CompletePeerAcceptForTest(12));
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                async () => await wait.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            pair.Server.SessionForTest.AfterPeerAcceptDequeueForTest = null;
        }

        ulong id = await pair.Server.SessionForTest.WaitPeerStreamAsync(CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(12UL, id);
    }

    [TestMethod]
    public async Task ClosedWakeStillFlushesAParkedAccept()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        ValueTask<ulong> wait = pair.Server.SessionForTest.WaitPeerStreamAsync(CancellationToken.None);
        Assert.IsFalse(wait.IsCompleted);
        pair.Server.SessionForTest.Dispose();

        var wakes = new System.Collections.Generic.List<ManagedQuicStream>();
        byte[]? spare = null;
        PathInfo path = pair.Server.SessionForTest.CurrentPath();
        await pair.Server.SessionForTest.HandleClientWake(
            ReadOnlySpan<byte>.Empty, 0, in path, DateTimeOffset.UtcNow, wakes, ref spare);
        await Assert.ThrowsExactlyAsync<QuicException>(
            async () => await wait.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ListenerTimeoutWakeDoesNotResumeABulkReadOnTheCallingThread()
    {
        await using SessionPair pair = await SessionPair.StartAsync();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(one, cancel.Token));
        inbound.InlineBulkReadContinuation = true;

        byte[] buffer = new byte[2048];
        ValueTask<int> read = inbound.ReadAsync(buffer, cancel.Token);
        Assert.IsFalse(read.IsCompleted, "the bulk read parks until the connection notifies");

        int continuationThread = -1;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        read.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            continuationThread = Environment.CurrentManagedThreadId;
            try
            {
                _ = read.ConfigureAwait(false).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }

            done.TrySetResult(true);
        });

        int wakeThread = -1;
        var wake = new Thread(() =>
        {
            wakeThread = Environment.CurrentManagedThreadId;
            pair.Server.SessionForTest.Close(0);
            pair.Listener.TimeoutTickForTest(DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        })
        {
            IsBackground = true,
        };
        wake.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreNotEqual(
            wakeThread,
            continuationThread,
            "the listener timeout pass must not run the bulk read continuation on its calling thread");
    }

    private static async Task<ManagedQuicListener> ListenAsync(X509Certificate2 certificate) =>
        await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

    private static async Task<ManagedQuicConnection> ConnectAsync(ManagedQuicListener listener, CancellationToken cancellationToken) =>
        await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancellationToken);

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class SessionPair : IAsyncDisposable
    {
        private readonly X509Certificate2 _certificate;
        private readonly ManagedQuicListener _listener;

        private SessionPair(X509Certificate2 certificate, ManagedQuicListener listener, ManagedQuicConnection client, ManagedQuicConnection server)
        {
            _certificate = certificate;
            _listener = listener;
            Client = client;
            Server = server;
        }

        internal ManagedQuicConnection Client { get; }

        internal ManagedQuicConnection Server { get; }

        internal ManagedQuicListener Listener => _listener;

        internal static async Task<SessionPair> StartAsync()
        {
            X509Certificate2 certificate = Certificate();
            ManagedQuicListener listener = await ListenAsync(certificate);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            ManagedQuicConnection client = await ConnectAsync(listener, cancel.Token);
            ManagedQuicConnection server = await accepted;
            return new SessionPair(certificate, listener, client, server);
        }

        public async ValueTask DisposeAsync()
        {
            try { await Client.DisposeAsync(); } catch (ObjectDisposedException) { }
            try { await Server.DisposeAsync(); } catch (ObjectDisposedException) { }
            try { await _listener.DisposeAsync(); } catch (ObjectDisposedException) { }
            _certificate.Dispose();
        }
    }
}

#pragma warning restore CA1416
