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
        var listened = ListenWithTransport(certificate);
        await using ManagedQuicListener listener = listened.Listener;
        FaultOnceTransport listenerTransport = listened.Transport;
        await using ManagedQuicConnection clientA = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection serverA = await listener.AcceptConnectionAsync(cancel.Token);
        await using ManagedQuicConnection clientB = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection serverB = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream inboundA = await Handshake(clientA, serverA, cancel.Token);
        ManagedQuicStream inboundB = await Handshake(clientB, serverB, cancel.Token);
        byte[] parkedBuffer = new byte[1];
        Task<int> parked = inboundA.ReadAsync(parkedBuffer, cancel.Token).AsTask();
        await WaitUntilParkedRead(inboundA, cancel.Token);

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
            await AssertReadEndsWithinFiveSeconds(parked, cancel.Token);
            IPEndPoint serverBDestination = clientB.LocalEndPoint;
            int sentB = listenerTransport.DatagramsSentTo(serverBDestination);
            DateTimeOffset probeLimit = DateTimeOffset.UtcNow.AddSeconds(3);
            while (listenerTransport.DatagramsSentTo(serverBDestination) <= sentB && DateTimeOffset.UtcNow < probeLimit)
            {
                await Task.Delay(20, cancel.Token);
            }

            Assert.IsTrue(listenerTransport.DatagramsSentTo(serverBDestination) > sentB, "the other connection's timer must still fire");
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
    public async Task ATimeoutFaultOnOneConnectionStillServesTheOtherDeadline()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        var listened = ListenWithTransport(certificate);
        await using ManagedQuicListener listener = listened.Listener;
        FaultOnceTransport listenerTransport = listened.Transport;
        await using ManagedQuicConnection clientA = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection serverA = await listener.AcceptConnectionAsync(cancel.Token);
        await using ManagedQuicConnection clientB = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection serverB = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream inboundA = await Handshake(clientA, serverA, cancel.Token);
        ManagedQuicStream inboundB = await Handshake(clientB, serverB, cancel.Token);
        await WaitUntilQuiet(serverA.SessionForTest, cancel.Token);
        await WaitUntilQuiet(serverB.SessionForTest, cancel.Token);
        await WaitUntilQuiet(clientA.SessionForTest, cancel.Token);
        await WaitUntilQuiet(clientB.SessionForTest, cancel.Token);
        DateTimeOffset parkLimit = DateTimeOffset.UtcNow.AddSeconds(3);
        while ((listener.ReceiveWaitForTest != 1
                || serverA.SessionForTest.NextTimeoutTicksFast() != 0
                || serverB.SessionForTest.NextTimeoutTicksFast() != 0)
            && DateTimeOffset.UtcNow < parkLimit)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.AreEqual(1, listener.ReceiveWaitForTest, "the listener loop was not waiting without a deadline");
        Assert.AreEqual(0, serverA.SessionForTest.NextTimeoutTicksFast());
        Assert.AreEqual(0, serverB.SessionForTest.NextTimeoutTicksFast());

        var holdA = new SemaphoreSlim(0, 1);
        var holdB = new SemaphoreSlim(0, 1);
        clientA.SessionForTest.HoldForTest = holdA;
        clientB.SessionForTest.HoldForTest = holdB;
        try
        {
            IPEndPoint destinationA = clientA.LocalEndPoint;
            IPEndPoint destinationB = clientB.LocalEndPoint;
            int sentBeforeA = listenerTransport.DatagramsSentTo(destinationA);
            int sentBeforeB = listenerTransport.DatagramsSentTo(destinationB);
            serverA.SessionForTest.FaultNextTimeoutForTest = true;
            await inboundA.WriteAsync(new byte[] { 2 }, cancel.Token);
            await inboundB.WriteAsync(new byte[] { 2 }, cancel.Token);
            DateTimeOffset waitDue = DateTimeOffset.UtcNow.AddSeconds(2);
            DateTimeOffset? dueA = serverA.SessionForTest.NextTimeout();
            DateTimeOffset? dueB = serverB.SessionForTest.NextTimeout();
            while ((dueA is null || dueB is null) && DateTimeOffset.UtcNow < waitDue)
            {
                await Task.Delay(2, cancel.Token);
                dueA = serverA.SessionForTest.NextTimeout();
                dueB = serverB.SessionForTest.NextTimeout();
            }

            Assert.IsTrue(dueA is DateTimeOffset, "the first connection did not arm a deadline");
            Assert.IsTrue(dueB is DateTimeOffset, "the second connection did not arm a deadline");
            DateTimeOffset dueNowB = dueB!.Value;
            DateTimeOffset waitSend = DateTimeOffset.UtcNow.AddSeconds(2);
            while ((listenerTransport.DatagramsSentTo(destinationA) <= sentBeforeA
                    || listenerTransport.DatagramsSentTo(destinationB) <= sentBeforeB)
                && DateTimeOffset.UtcNow < waitSend)
            {
                await Task.Delay(2, cancel.Token);
            }

            Assert.IsTrue(listenerTransport.DatagramsSentTo(destinationA) > sentBeforeA, "the first connection did not send its write");
            Assert.IsTrue(listenerTransport.DatagramsSentTo(destinationB) > sentBeforeB, "the second connection did not send its write");
            int sentB = listenerTransport.DatagramsSentTo(destinationB);
            DateTimeOffset limit = dueNowB + TimeSpan.FromSeconds(2);
            while (listenerTransport.DatagramsSentTo(destinationB) <= sentB && DateTimeOffset.UtcNow < limit)
            {
                await Task.Delay(5, cancel.Token);
            }

            Assert.IsTrue(
                listenerTransport.DatagramsSentTo(destinationB) > sentB,
                "the second connection's deadline was not served on time (due " + dueNowB.ToString("o") + ")");
            DateTimeOffset? dueBAfter = serverB.SessionForTest.NextTimeout();
            Assert.IsTrue(
                dueBAfter is DateTimeOffset && dueBAfter.Value > dueNowB + TimeSpan.FromMilliseconds(50),
                "the second connection's timer did not run (before " + dueNowB.ToString("o") + ", after " + (dueBAfter?.ToString("o") ?? "none") + ")");
            Assert.IsTrue(serverA.SessionForTest.FastClosed, serverA.SessionForTest.CloseDiagnostics());
            Assert.IsFalse(serverB.SessionForTest.FastClosed, serverB.SessionForTest.CloseDiagnostics());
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
    [Timeout(20000)]
    public async Task ATimeoutFaultWakesAParkedClientRead()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        var connected = await ConnectWithFaultTransport(listener, cancel.Token);
        await using ManagedQuicConnection client = connected.Connection;
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        await Handshake(client, server, cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        _ = await server.AcceptInboundStreamAsync(cancel.Token);
        await WaitUntilQuiet(client.SessionForTest, cancel.Token);
        await WaitUntilParkedClient(client.SessionForTest, cancel.Token);

        byte[] buffer = new byte[1];
        Task<int> parked = outbound.ReadAsync(buffer, cancel.Token).AsTask();
        await WaitUntilParkedRead(outbound, cancel.Token);

        var hold = new SemaphoreSlim(0, 1);
        server.SessionForTest.HoldForTest = hold;
        try
        {
            client.SessionForTest.FaultNextTimeoutForTest = true;
            await outbound.WriteAsync(new byte[] { 2 }, cancel.Token);
            await AssertReadEndsWithinFiveSeconds(parked, cancel.Token);
        }
        finally
        {
            server.SessionForTest.HoldForTest = null;
            hold.Release();
            hold.Dispose();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APostedFlushFaultWakesAParkedClientRead()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        var connected = await ConnectWithFaultTransport(listener, cancel.Token);
        await using ManagedQuicConnection client = connected.Connection;
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        await Handshake(client, server, cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        _ = await server.AcceptInboundStreamAsync(cancel.Token);
        await WaitUntilQuiet(client.SessionForTest, cancel.Token);
        await WaitUntilParkedClient(client.SessionForTest, cancel.Token);

        byte[] buffer = new byte[1];
        Task<int> parked = outbound.ReadAsync(buffer, cancel.Token).AsTask();
        await WaitUntilParkedRead(outbound, cancel.Token);

        client.SessionForTest.Send((ulong)outbound.Id, new byte[] { 2 });
        connected.Transport.FailNextSend(new InvalidOperationException("injected send fault"));
        client.SessionForTest.PostedFlushForTest();
        await AssertReadEndsWithinFiveSeconds(parked, cancel.Token);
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
            // 1 or 2 both mean a shard is inside a receive wait. A wait armed for a deadline that has already cleared
            // stays 2 until that wait ends.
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
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(ServerOptions(certificate)),
        }, cancellationToken).AsTask();

    private static ManagedQuicServerConnectionOptions ServerOptions(X509Certificate2 certificate) => new()
    {
        ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
    };

    private static (ManagedQuicListener Listener, FaultOnceTransport Transport) ListenWithTransport(X509Certificate2 certificate)
    {
        IPEndPoint local = new(IPAddress.Loopback, 0);
        IUdpPacketTransport inner = UdpTransports.Open(local, 4 * 1024 * 1024, useIoUring: false, 1024 * 1024);
        if (inner is UdpSocketTransport socketTransport)
        {
            socketTransport.EnableReceiveOffload();
        }

        var transport = new FaultOnceTransport(inner);
        ManagedQuicListener listener = ManagedQuicListener.CreateForTest(
            transport,
            (_, _, _) => ValueTask.FromResult(ServerOptions(certificate)),
            TimeSpan.FromSeconds(10));
        return (listener, transport);
    }

    private static async Task WaitUntilParkedRead(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < limit)
        {
            if (stream.MayTakePrePulledRead)
            {
                return;
            }

            await Task.Delay(10, cancellationToken);
        }

        throw new AssertFailedException("The read did not park.");
    }

    private static async Task AssertReadEndsWithinFiveSeconds(Task<int> read, CancellationToken cancellationToken)
    {
        Task finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
        Assert.AreSame(read, finished, "the parked read did not end within 5 seconds");
        try
        {
            Assert.AreEqual(0, await read);
        }
        catch (Exception exception) when (exception is QuicException or System.IO.IOException or ObjectDisposedException)
        {
        }
    }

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

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
