#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class QuicTimerWakeFaultTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task ATimeoutFaultClosesThatConnectionAndLeavesTheOtherTimerRunning()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection clientA = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection serverA = await listener.AcceptConnectionAsync(cancel.Token);
        await using ManagedQuicConnection clientB = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection serverB = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream inboundA = await Handshake(clientA, serverA, cancel.Token);
        ManagedQuicStream inboundB = await Handshake(clientB, serverB, cancel.Token);

        await WaitUntilQuiet(serverA.SessionForTest, cancel.Token);
        await WaitUntilQuiet(serverB.SessionForTest, cancel.Token);
        await WaitUntilParked(listener, serverA.SessionForTest, serverB.SessionForTest, cancel.Token);

        var holdA = new SemaphoreSlim(0, 1);
        var holdB = new SemaphoreSlim(0, 1);
        clientA.SessionForTest.HoldForTest = holdA;
        clientB.SessionForTest.HoldForTest = holdB;
        try
        {
            serverA.SessionForTest.FaultNextTimeoutForTest = true;
            await inboundA.WriteAsync(new byte[] { 2 }, cancel.Token);
            await inboundB.WriteAsync(new byte[] { 2 }, cancel.Token);

            DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
            while (!serverA.SessionForTest.FastClosed && DateTimeOffset.UtcNow < limit)
            {
                await Task.Delay(20, cancel.Token);
            }

            Assert.IsTrue(serverA.SessionForTest.FastClosed, serverA.SessionForTest.CloseDiagnostics());
            int sentB = serverB.SessionForTest.DatagramsSentForTest;
            DateTimeOffset probeLimit = DateTimeOffset.UtcNow.AddSeconds(3);
            while (serverB.SessionForTest.DatagramsSentForTest <= sentB && DateTimeOffset.UtcNow < probeLimit)
            {
                await Task.Delay(20, cancel.Token);
            }

            Assert.IsTrue(serverB.SessionForTest.DatagramsSentForTest > sentB, "the other connection's timer must still fire");
            Assert.IsFalse(serverB.SessionForTest.FastClosed, serverB.SessionForTest.CloseDiagnostics());
            Assert.IsTrue(listener.TimeoutPassesForTest > 0);
            Assert.IsTrue(listener.WakeTimeoutPassesForTest > 0);
            _ = listener.TimeoutPassesNothingDueForTest;
        }
        finally
        {
            clientA.SessionForTest.HoldForTest = null;
            clientB.SessionForTest.HoldForTest = null;
            holdA.Release();
            holdB.Release();
            holdA.Dispose();
            holdB.Dispose();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AClientSendFaultLeavesTheConnectionOpenForLossRecovery()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        var connected = await ConnectWithFaultTransport(listener, cancel.Token);
        await using ManagedQuicConnection client = connected.Connection;
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        await Handshake(client, server, cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        await WaitUntilQuiet(client.SessionForTest, cancel.Token);
        await WaitUntilParkedClient(client.SessionForTest, cancel.Token);

        var hold = new SemaphoreSlim(0, 1);
        server.SessionForTest.HoldForTest = hold;
        try
        {
            connected.Transport.FailNextSend();
            try
            {
                await outbound.WriteAsync(new byte[] { 2 }, cancel.Token);
            }
            catch (Exception exception) when (exception is SocketException or QuicException or System.IO.IOException)
            {
                // An awaited flush may observe the send error. The connection stays open.
            }

            Assert.IsFalse(client.SessionForTest.FastClosed, client.SessionForTest.CloseDiagnostics());
        }
        finally
        {
            server.SessionForTest.HoldForTest = null;
            hold.Release();
            hold.Dispose();
        }

        byte[] got = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(got, cancel.Token));
        Assert.AreEqual(2, got[0]);
        Assert.IsFalse(client.SessionForTest.FastClosed, client.SessionForTest.CloseDiagnostics());
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task DisposeDoesNotLetALaterDeadlineCreateATimer()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.ArmWakeForTest(DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks);
        Assert.IsTrue(listener.WakeCreatedForTest);
        await listener.DisposeAsync();
        Assert.IsTrue(listener.WakeClosedForTest);
        listener.ArmWakeForTest(DateTimeOffset.UtcNow.AddSeconds(1).UtcTicks);
        Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest);
    }

    private static async Task<ManagedQuicStream> Handshake(ManagedQuicConnection client, ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        await outbound.WriteAsync(new byte[] { 1 }, cancellationToken);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(one, cancellationToken));
        return inbound;
    }

    private static async Task WaitUntilQuiet(QuicConnectionSession session, CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < limit)
        {
            if (session.NextTimeout() is null && session.NextTimeoutTicksFast() == 0)
            {
                return;
            }

            await Task.Delay(20, cancellationToken);
        }

        throw new AssertFailedException(
            "The connection did not go quiet. next="
            + (session.NextTimeout()?.ToString("o") ?? "none")
            + " ticks=" + session.NextTimeoutTicksFast());
    }

    private static async Task WaitUntilParked(
        ManagedQuicListener listener,
        QuicConnectionSession serverA,
        QuicConnectionSession serverB,
        CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < limit)
        {
            // 1 or 2 both mean a shard is inside a receive wait. Linux shards share this field, and a wait armed
            // for a deadline that has already cleared stays 2 until that wait ends.
            int wait = listener.ReceiveWaitForTest;
            if ((wait == 1 || wait == 2)
                && serverA.NextTimeoutTicksFast() == 0
                && serverB.NextTimeoutTicksFast() == 0)
            {
                return;
            }

            await Task.Delay(10, cancellationToken);
        }

        throw new AssertFailedException(
            "The listener was not parked. wait=" + listener.ReceiveWaitForTest
            + " delay=" + listener.NextDelayForTest(DateTimeOffset.UtcNow)
            + " ticksA=" + serverA.NextTimeoutTicksFast()
            + " ticksB=" + serverB.NextTimeoutTicksFast());
    }

    private static async Task WaitUntilParkedClient(QuicConnectionSession session, CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < limit)
        {
            int wait = session.ReceiveWaitForTest;
            if ((wait == 1 || wait == 2) && session.NextTimeoutTicksFast() == 0)
            {
                return;
            }

            await Task.Delay(10, cancellationToken);
        }

        throw new AssertFailedException(
            "The client loop was not parked. wait=" + session.ReceiveWaitForTest
            + " ticks=" + session.NextTimeoutTicksFast());
    }

    private static Task<ManagedQuicListener> Listen(X509Certificate2 certificate, CancellationToken cancellationToken) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancellationToken).AsTask();

    private static Task<ManagedQuicConnection> Connect(ManagedQuicListener listener, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            IdleTimeout = TimeSpan.Zero,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancellationToken).AsTask();

    private static async Task<(ManagedQuicConnection Connection, FaultOnceTransport Transport)> ConnectWithFaultTransport(
        ManagedQuicListener listener,
        CancellationToken cancellationToken)
    {
        IPEndPoint remote = listener.LocalEndPoint;
        IPEndPoint local = new(IPAddress.Loopback, 0);
        IUdpPacketTransport inner = UdpTransports.Open(local, 4 * 1024 * 1024, useIoUring: false, 512 * 1024);
        if (inner is UdpSocketTransport socketTransport)
        {
            socketTransport.EnableReceiveOffload();
        }

        var transport = new FaultOnceTransport(inner);
        var core = new QuicConnectionCore();
        var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: true);
        try
        {
            core.UseServerCertificateValidation(QuicTestCertificates.Accept);
            core.UseRevocationMode(X509RevocationMode.NoCheck);
            byte[] localId = QuicConnectionSession.NewConnectionId();
            core.StartClient(
                QuicConnectionSession.PathOf(transport.LocalEndpoint, remote),
                localId,
                QuicConnectionSession.NewConnectionId(),
                QuicConnectionSession.Parameters(client: true, localId, 16, 16, 0, 0),
                default,
                "localhost",
                QuicConnectionSession.ProtocolNames(null));
            session.StartClientLoop();
            var connection = new ManagedQuicConnection(session);
            await session.Handshake.WaitAsync(cancellationToken).ConfigureAwait(false);
            return (connection, transport);
        }
        catch
        {
            await session.StopAsync().ConfigureAwait(false);
            session.Dispose();
            throw;
        }
    }

    private sealed class FaultOnceTransport : IUdpPacketTransport, IBatchReceiveUdpTransport
    {
        private readonly IUdpPacketTransport _inner;

        private readonly IBatchReceiveUdpTransport? _batch;

        private int _failNextSend;

        public FaultOnceTransport(IUdpPacketTransport inner)
        {
            _inner = inner;
            _batch = inner as IBatchReceiveUdpTransport;
        }

        public IPEndPoint LocalEndpoint => _inner.LocalEndpoint;

        public int MaximumDatagramSize => _inner.MaximumDatagramSize;

        public bool DatagramPending => _inner.DatagramPending;

        public int ReceiveBufferBytes => _inner.ReceiveBufferBytes;

        public int SendBufferBytes => _inner.SendBufferBytes;

        public int PathProbeLimit => _inner.PathProbeLimit;

        public bool HasBufferedDatagrams => _batch?.HasBufferedDatagrams ?? false;

        public void FailNextSend() => Volatile.Write(ref _failNextSend, 1);

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            ThrowIfFaultArmed();
            return _inner.SendAsync(datagram, destination, cancellationToken);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            ThrowIfFaultArmed();
            return _inner.SendBatchAsync(datagrams, destination, cancellationToken);
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            _inner.ReceiveAsync(buffer, cancellationToken);

        public int ReceiveQueued(int limit) => _inner.ReceiveQueued(limit);

        public void ReleaseQueued() => _inner.ReleaseQueued();

        public ReadOnlySpan<byte> QueuedDatagram(int index) => _inner.QueuedDatagram(index);

        public IPEndPoint QueuedRemote(int index) => _inner.QueuedRemote(index);

        public void Dispose() => _inner.Dispose();

        private void ThrowIfFaultArmed()
        {
            if (Interlocked.Exchange(ref _failNextSend, 0) != 0)
            {
                throw new SocketException((int)SocketError.NetworkUnreachable);
            }
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
