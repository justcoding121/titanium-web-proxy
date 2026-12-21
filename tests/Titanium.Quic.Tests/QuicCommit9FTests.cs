#pragma warning disable CA1416
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class QuicCommit9FTests
{
    [TestMethod]
    public async Task PeerStreamWaitReusesOneSlotAndRejectsAStaleToken()
    {
        var wait = new PeerStreamWait();
        Assert.IsFalse(wait.IsArmed);
        Assert.IsFalse(wait.TryComplete(1));
        Assert.IsFalse(wait.TryCancel(CancellationToken.None));
        Assert.IsFalse(wait.TryFail(new InvalidOperationException("idle")));

        ValueTask<ulong> first = wait.Arm();
        Assert.IsTrue(wait.IsArmed);
        Assert.IsFalse(wait.TryComplete(9) && wait.TryComplete(8));
        Assert.AreEqual(9UL, await first);
        Assert.AreEqual(9UL, first.GetAwaiter().GetResult());

        ValueTask<ulong> second = wait.Arm();
        Assert.IsTrue(wait.TryComplete(4));
        Assert.IsFalse(wait.TryComplete(5));
        Assert.AreEqual(4UL, second.Result);
        Assert.ThrowsExactly<InvalidOperationException>(() => first.GetAwaiter().GetResult());

        using var cancel = new CancellationTokenSource();
        ValueTask<ulong> third = wait.Arm();
        cancel.Cancel();
        Assert.IsTrue(wait.TryCancel(cancel.Token));
        Assert.IsFalse(wait.IsArmed);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await third);

        ValueTask<ulong> fourth = wait.Arm();
        Assert.IsTrue(wait.TryFail(new QuicException(QuicError.ConnectionAborted, 0, "closed")));
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await fourth);

        ValueTask<ulong> fifth = wait.Arm();
        Assert.IsTrue(wait.TryComplete(11));
        Assert.AreEqual(11UL, await fifth);
    }

    [TestMethod]
    public void ListenerYieldsOnlyAfterTheFairnessCap()
    {
        Assert.IsFalse(ManagedQuicListener.YieldListenerBurst(false, ManagedQuicListener.ListenerFairnessPackets));
        Assert.IsFalse(ManagedQuicListener.YieldListenerBurst(true, 1));
        Assert.IsFalse(ManagedQuicListener.YieldListenerBurst(true, ManagedQuicListener.ListenerFairnessPackets - 1));
        Assert.IsTrue(ManagedQuicListener.YieldListenerBurst(true, ManagedQuicListener.ListenerFairnessPackets));
        Assert.IsTrue(ManagedQuicListener.YieldListenerBurst(true, ManagedQuicListener.ListenerFairnessPackets + 4));
    }

    [TestMethod]
    public void ClientYieldsOnlyAfterTheFairnessCap()
    {
        Assert.IsFalse(QuicConnectionSession.YieldClientBurst(false, QuicConnectionSession.ClientFairnessPackets));
        Assert.IsFalse(QuicConnectionSession.YieldClientBurst(true, 1));
        Assert.IsFalse(QuicConnectionSession.YieldClientBurst(true, QuicConnectionSession.ClientFairnessPackets - 1));
        Assert.IsTrue(QuicConnectionSession.YieldClientBurst(true, QuicConnectionSession.ClientFairnessPackets));
        Assert.IsTrue(QuicConnectionSession.YieldClientBurst(true, QuicConnectionSession.ClientFairnessPackets + 4));
    }

    [TestMethod]
    public async Task ClientBurstCounterAccumulatesAcrossWaitedReceives()
    {
        MethodInfo take = typeof(QuicConnectionSession).GetMethod(
            "TakeClientDatagramAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.IsNotNull(take);

        using var race = new QuicReceiveRace(CancellationToken.None);
        int burstPackets = 0;
        for (int i = 0; i < QuicConnectionSession.ClientFairnessPackets - 1; i++)
        {
            // A receive that is not already complete forces the waited branch, as on a slow workload
            // where every datagram arrives after the loop has parked.
            var pending = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receive = new ValueTask<UdpReceived>(pending.Task);
            var call = (Task)take.Invoke(null, new object[] { race, receive, 0, burstPackets, CancellationToken.None })!;
            pending.SetResult(new UdpReceived(1, new IPEndPoint(IPAddress.Loopback, 0)));
            await call;
            object loop = call.GetType().GetProperty("Result")!.GetValue(call)!;
            burstPackets = (int)loop.GetType().GetField("BurstPackets", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(loop)!;
            burstPackets += 1;
        }

        Assert.AreEqual(QuicConnectionSession.ClientFairnessPackets - 1, burstPackets);
        Assert.IsTrue(QuicConnectionSession.YieldClientBurst(true, burstPackets + 1));
    }

    [TestMethod]
    public void LinuxSendClassifiesDontWaitResults()
    {
        Assert.IsTrue(LinuxUdp.IsWouldBlock(LinuxUdp.AgainErrno));
        Assert.IsFalse(LinuxUdp.IsWouldBlock(LinuxUdp.InterruptedErrno));
        Assert.AreEqual(LinuxUdp.LinuxSendDisposition.Sent, LinuxUdp.ClassifySend(1, 0, 12, out int sent));
        Assert.AreEqual(12, sent);
        Assert.AreEqual(LinuxUdp.LinuxSendDisposition.WouldBlock, LinuxUdp.ClassifySend(-1, LinuxUdp.AgainErrno, 12, out sent));
        Assert.AreEqual(0, sent);
        Assert.AreEqual(LinuxUdp.LinuxSendDisposition.Failed, LinuxUdp.ClassifySend(-1, 9, 12, out sent));
        Assert.AreEqual(LinuxUdp.LinuxSendDisposition.Failed, LinuxUdp.ClassifySend(0, 0, 4, out _));
    }

    [TestMethod]
    public async Task LinuxSingleDatagramSendUsesDontWaitAndFallsBack()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.IsTrue(socket.Blocking);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.AreEqual(
                    LinuxUdp.LinuxSendDisposition.Unsupported,
                    LinuxUdp.TrySendOne(socket, new byte[] { 1 }, destination, out int ignored));
                Assert.AreEqual(0, ignored);
            }

            Assert.AreEqual(
                LinuxUdp.LinuxSendDisposition.Failed,
                LinuxUdp.TrySendOne(socket, ReadOnlySpan<byte>.Empty, destination, out int emptySent));
            Assert.AreEqual(0, emptySent);

            int calls = 0;
            int flags = 0;
            LinuxUdp.UseForcedErrno = true;
            LinuxUdp.ForcedErrno = LinuxUdp.InterruptedErrno;
            LinuxUdp.SendHook = seen =>
            {
                flags = seen;
                calls++;
                if (calls < 3)
                    return -1;
                return 1;
            };
            Assert.AreEqual(LinuxUdp.LinuxSendDisposition.Sent, LinuxUdp.TrySendOne(socket, new byte[] { 9, 8 }, destination, out int sent));
            Assert.AreEqual(2, sent);
            Assert.AreEqual(3, calls);
            Assert.AreEqual(LinuxUdp.MessageDontWait, flags);
            Assert.IsTrue(socket.Blocking);

            int exhausted = 0;
            LinuxUdp.ForcedErrno = LinuxUdp.InterruptedErrno;
            LinuxUdp.SendHook = _ =>
            {
                exhausted++;
                return -1;
            };
            Assert.AreEqual(LinuxUdp.LinuxSendDisposition.Failed, LinuxUdp.TrySendOne(socket, new byte[] { 7 }, destination, out int none));
            Assert.AreEqual(0, none);
            Assert.AreEqual(5, exhausted);

            LinuxUdp.ForcedErrno = LinuxUdp.AgainErrno;
            LinuxUdp.SendHook = _ => -1;
            Assert.AreEqual(LinuxUdp.LinuxSendDisposition.WouldBlock, LinuxUdp.TrySendOne(socket, new byte[] { 1 }, destination, out _));

            LinuxUdp.ForcedErrno = 9;
            Assert.AreEqual(LinuxUdp.LinuxSendDisposition.Failed, LinuxUdp.TrySendOne(socket, new byte[] { 1 }, destination, out _));
        }
        finally
        {
            ClearLinuxSendHook();
        }

        using var receiver = new UdpSocketTransport();
        using var sender = new UdpSocketTransport();
        var payload = new byte[] { 4, 5, 6 };
        try
        {
            LinuxUdp.Probe = (ReadOnlySpan<byte> datagram, IPEndPoint remote, out int nativeSent) =>
            {
                Assert.AreEqual(payload.Length, datagram.Length);
                nativeSent = datagram.Length;
                _ = remote;
                return LinuxUdp.LinuxSendDisposition.Sent;
            };
            ValueTask<int> sync = sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.IsTrue(sync.IsCompletedSuccessfully);
            Assert.AreEqual(payload.Length, sync.Result);

            LinuxUdp.Probe = (ReadOnlySpan<byte> _, IPEndPoint _, out int nativeSent) =>
            {
                nativeSent = 0;
                return LinuxUdp.LinuxSendDisposition.WouldBlock;
            };
            int fallback = await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.AreEqual(payload.Length, fallback);
            var buffer = new byte[16];
            UdpReceived got = await receiver.ReceiveAsync(buffer, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(payload.Length, got.Count);

            LinuxUdp.Probe = (ReadOnlySpan<byte> _, IPEndPoint _, out int nativeSent) =>
            {
                nativeSent = 0;
                return LinuxUdp.LinuxSendDisposition.Unsupported;
            };
            Assert.AreEqual(payload.Length, await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None));

            LinuxUdp.Probe = (ReadOnlySpan<byte> _, IPEndPoint _, out int nativeSent) =>
            {
                nativeSent = 0;
                return LinuxUdp.LinuxSendDisposition.Failed;
            };
            Assert.AreEqual(payload.Length, await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None));
        }
        finally
        {
            ClearLinuxSendHook();
        }
    }

    [TestMethod]
    public async Task ReusablePeerAcceptCoversQueueCancelCloseAndASecondWaiter()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        ManagedQuicStream queued = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        await queued.WriteAsync("q"u8.ToArray(), cancel.Token);
        var queuedDeadline = DateTime.UtcNow.AddSeconds(5);
        while (server.SessionForTest.PendingPeerCount == 0 && DateTime.UtcNow < queuedDeadline)
            await Task.Delay(20, cancel.Token);
        Assert.IsTrue(server.SessionForTest.PendingPeerCount > 0);
        ValueTask<ManagedQuicStream> immediate = server.AcceptPeerInitiatedStreamAsync(CancellationToken.None);
        Assert.IsTrue(immediate.IsCompletedSuccessfully);
        ManagedQuicStream acceptedQueue = immediate.Result;
        Assert.AreEqual(QuicStreamType.Unidirectional, acceptedQueue.Type);

        ValueTask<ManagedQuicStream> waiting = server.AcceptPeerInitiatedStreamAsync(CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);
        Assert.ThrowsExactly<InvalidOperationException>(() => server.AcceptPeerInitiatedStreamAsync(CancellationToken.None));
        using var other = new CancellationTokenSource();
        Assert.ThrowsExactly<InvalidOperationException>(() => server.AcceptPeerInitiatedStreamAsync(other.Token));
        ManagedQuicStream next = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await next.WriteAsync("n"u8.ToArray(), cancel.Token);
        ManagedQuicStream acceptedWait = await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(QuicStreamType.Bidirectional, acceptedWait.Type);

        using var distinct = new CancellationTokenSource();
        Task<ManagedQuicStream> distinctWait = server.AcceptPeerInitiatedStreamAsync(distinct.Token).AsTask();
        await Task.Delay(30, cancel.Token);
        Assert.IsFalse(distinctWait.IsCompleted);
        distinct.Cancel();
        await AssertCanceled(distinctWait);

        Task<ManagedQuicStream> stopWait = server.AcceptPeerInitiatedStreamAsync(server.SessionForTest.StopToken).AsTask();
        await Task.Delay(30, cancel.Token);
        Assert.IsFalse(stopWait.IsCompleted);
        await server.SessionForTest.StopAsync();
        await AssertCanceled(stopWait);
    }

    [TestMethod]
    public async Task ClosingTheConnectionFailsTheReusablePeerWait()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Task<ManagedQuicStream> waiting = server.AcceptPeerInitiatedStreamAsync(CancellationToken.None).AsTask();
        await Task.Delay(30, cancel.Token);
        server.SessionForTest.Close(0);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await waiting);
        _ = client;
    }

    [TestMethod]
    public async Task ClosingTheConnectionFailsADistinctTokenWaiter()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        using var distinct = new CancellationTokenSource();
        Task<ManagedQuicStream> waiting = server.AcceptPeerInitiatedStreamAsync(distinct.Token).AsTask();
        await Task.Delay(30, cancel.Token);
        server.SessionForTest.Close(0);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await waiting);
        _ = client;
    }

    private static async Task AssertCanceled(Task task)
    {
        try
        {
            await task;
            Assert.Fail("The accept wait completed.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void ClearLinuxSendHook()
    {
        LinuxUdp.Probe = null;
        LinuxUdp.SendHook = null;
        LinuxUdp.UseForcedErrno = false;
        LinuxUdp.ForcedErrno = 0;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
