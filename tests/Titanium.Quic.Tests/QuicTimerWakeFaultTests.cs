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

        await WaitUntilQuiet(serverA.SessionForTest, listener, "serverA", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        await WaitUntilQuiet(serverB.SessionForTest, listener, "serverB", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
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
            Assert.IsFalse(serverB.SessionForTest.FastClosed, DumpSession(serverB.SessionForTest) + " clientB " + DumpSession(clientB.SessionForTest));
            // The receive loop may serve a due deadline before the timer does, so only the total is asserted.
            Assert.IsTrue(listener.TimeoutPassesForTest > 0);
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
        await WaitUntilQuiet(serverA.SessionForTest, listener, "serverA", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        await WaitUntilQuiet(serverB.SessionForTest, listener, "serverB", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        await WaitUntilQuiet(clientA.SessionForTest, listener, "clientA", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        await WaitUntilQuiet(clientB.SessionForTest, listener, "clientB", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        DateTimeOffset parkLimit = DateTimeOffset.UtcNow.AddSeconds(3);
        while ((listener.ReceiveWaitForTest is not (1 or 2)
                || serverA.SessionForTest.NextTimeoutTicksFast() != 0
                || serverB.SessionForTest.NextTimeoutTicksFast() != 0)
            && DateTimeOffset.UtcNow < parkLimit)
        {
            await Task.Delay(10, cancel.Token);
        }

        // 1 or 2 both mean the shard is inside a receive wait. A wait armed for a deadline that has already cleared
        // stays 2 until that wait ends; the receive is still posted, so a datagram still wakes the loop.
        Assert.IsTrue(listener.ReceiveWaitForTest is 1 or 2, "the listener loop was not waiting without a deadline " + DumpListener(listener, serverA.SessionForTest, serverB.SessionForTest) + " cA{" + DumpSession(clientA.SessionForTest) + "} cB{" + DumpSession(clientB.SessionForTest) + "}");
        Assert.AreEqual(0, serverA.SessionForTest.NextTimeoutTicksFast(), DumpListener(listener, serverA.SessionForTest, serverB.SessionForTest));
        Assert.AreEqual(0, serverB.SessionForTest.NextTimeoutTicksFast(), DumpListener(listener, serverA.SessionForTest, serverB.SessionForTest));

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
            DateTimeOffset closeLimit = DateTimeOffset.UtcNow.AddSeconds(3);
            while (!serverA.SessionForTest.FastClosed && DateTimeOffset.UtcNow < closeLimit)
            {
                await Task.Delay(10, cancel.Token);
            }

            Assert.IsTrue(serverA.SessionForTest.FastClosed, DumpSession(serverA.SessionForTest) + " " + DumpListener(listener, serverA.SessionForTest, serverB.SessionForTest));
            Assert.IsFalse(serverB.SessionForTest.FastClosed, DumpSession(serverB.SessionForTest) + " clientB " + DumpSession(clientB.SessionForTest));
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

            Assert.IsFalse(client.SessionForTest.FastClosed, DumpSession(client.SessionForTest));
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
        Assert.IsFalse(client.SessionForTest.FastClosed, DumpSession(client.SessionForTest));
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
    [Timeout(20000)]
    public async Task ATimeoutFaultWhereClosingThrowsStillWakesReadsAndLeavesTheOtherTimerRunning()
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
        await WaitUntilQuiet(serverA.SessionForTest, listener, "serverA", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        await WaitUntilQuiet(serverB.SessionForTest, listener, "serverB", [clientA.SessionForTest, clientB.SessionForTest, serverA.SessionForTest, serverB.SessionForTest], cancel.Token);
        await WaitUntilParked(listener, serverA.SessionForTest, serverB.SessionForTest, cancel.Token);

        var holdA = new SemaphoreSlim(0, 1);
        var holdB = new SemaphoreSlim(0, 1);
        clientA.SessionForTest.HoldForTest = holdA;
        clientB.SessionForTest.HoldForTest = holdB;
        try
        {
            serverA.SessionForTest.FaultNextTimeoutForTest = true;
            serverA.SessionForTest.SetNextTimeoutObserver(_ =>
                throw new InvalidOperationException("injected close fault"));
            serverA.SessionForTest.SetNextTimeoutTicksForTest(1);
            await inboundB.WriteAsync(new byte[] { 2 }, cancel.Token);

            DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!serverA.SessionForTest.FastClosed && DateTimeOffset.UtcNow < limit)
            {
                await Task.Delay(20, cancel.Token);
            }

            Assert.IsTrue(serverA.SessionForTest.FastClosed, serverA.SessionForTest.CloseDiagnostics());
            await AssertReadEndsWithinFiveSeconds(parked, cancel.Token);
            IPEndPoint serverBDestination = clientB.LocalEndPoint;
            int sentB = listenerTransport.DatagramsSentTo(serverBDestination);
            DateTimeOffset probeLimit = DateTimeOffset.UtcNow.AddSeconds(5);
            while (listenerTransport.DatagramsSentTo(serverBDestination) <= sentB && DateTimeOffset.UtcNow < probeLimit)
            {
                await Task.Delay(20, cancel.Token);
            }

            Assert.IsTrue(listenerTransport.DatagramsSentTo(serverBDestination) > sentB, "the other connection's timer must still fire");
            Assert.IsFalse(serverB.SessionForTest.FastClosed, DumpSession(serverB.SessionForTest) + " clientB " + DumpSession(clientB.SessionForTest));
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
    public async Task ATimeoutFaultDuringHandshakeFailsThePendingAccept()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        var serverReady = new TaskCompletionSource<ManagedQuicConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IPEndPoint local = new(IPAddress.Loopback, 0);
        IUdpPacketTransport inner = UdpTransports.Open(local, 4 * 1024 * 1024, useIoUring: false, 1024 * 1024);
        if (inner is UdpSocketTransport socketTransport)
        {
            socketTransport.EnableReceiveOffload();
        }

        var transport = new FaultOnceTransport(inner);
        await using ManagedQuicListener listener = ManagedQuicListener.CreateForTest(
            transport,
            async (connection, _, _) =>
            {
                serverReady.TrySetResult(connection);
                await releaseCallback.Task.ConfigureAwait(false);
                return ServerOptions(certificate);
            },
            TimeSpan.FromSeconds(30));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<(ManagedQuicConnection Connection, FaultOnceTransport Transport)> connecting =
            ConnectWithFaultTransport(listener, cancel.Token);
        try
        {
            // The handshake callback is the seam that exposes the server connection before the handshake completes.
            ManagedQuicConnection server = await serverReady.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(server.HandshakeCompleted, "the callback runs before the handshake completes");
            object tracked = FindTracked(listener, server.SessionForTest);
            server.SessionForTest.FaultNextTimeoutForTest = true;
            server.SessionForTest.Close(0);
            listener.NoteNextTimeoutForTest(tracked, DateTimeOffset.UtcNow.UtcTicks);

            Task finished = await Task.WhenAny(accepted, Task.Delay(TimeSpan.FromSeconds(5), cancel.Token));
            Assert.AreSame(accepted, finished, "the pending accept did not fail");
            try
            {
                _ = await accepted;
                Assert.Fail("the faulted handshake connection must not be accepted");
            }
            catch (QuicException exception)
            {
                Assert.AreEqual(QuicError.InternalError, exception.QuicError);
            }
        }
        finally
        {
            releaseCallback.TrySetResult(true);
            cancel.Cancel();
            try
            {
                var connected = await connecting;
                await connected.Connection.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }
    }

    private sealed class CancelSignalTransport : IUdpPacketTransport
    {
        private readonly Action _onCancel;

        internal CancelSignalTransport(Action onCancel) => _onCancel = onCancel;

        internal ManualResetEventSlim ReceiveStarted { get; } = new(false);

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 0);

        public int MaximumDatagramSize => 1200;

        public int PathProbeLimit => 0;

        public int ReceiveBufferBytes => 0;

        public int SendBufferBytes => 0;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var waiting = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
            ReceiveStarted.Set();
            cancellationToken.Register(() =>
            {
                _onCancel();
                waiting.TrySetCanceled(cancellationToken);
            });
            return new ValueTask<UdpReceived>(waiting.Task);
        }

        public int ReceiveQueued(int limit) => 0;

        public ReadOnlySpan<byte> QueuedDatagram(int index) => default;

        public IPEndPoint QueuedRemote(int index) => LocalEndpoint;

        public void ReleaseQueued()
        {
        }

        public void Dispose()
        {
        }
    }

    private static object FindTracked(ManagedQuicListener listener, QuicConnectionSession session)
    {
        System.Collections.IEnumerable connections = (System.Collections.IEnumerable)typeof(ManagedQuicListener)
            .GetField("_connections", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(listener)!;
        System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        foreach (object entry in connections)
        {
            object? tracked = entry.GetType().GetProperty("Value", flags)?.GetValue(entry);
            if (tracked is null
                || !ReferenceEquals(
                    tracked.GetType().GetProperty("Session", flags)?.GetValue(tracked),
                    session))
            {
                continue;
            }

            return tracked;
        }

        throw new AssertFailedException("The listener does not track the session.");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task APostedSocketFaultIsLeftForLossRecovery()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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

        client.SessionForTest.Send((ulong)outbound.Id, new byte[] { 2 });
        connected.Transport.FailNextSend();
        client.SessionForTest.PostedFlushForTest();
        Assert.IsFalse(client.SessionForTest.FastClosed, DumpSession(client.SessionForTest));

        byte[] got = new byte[1];
        Task<int> read = inbound.ReadAsync(got, cancel.Token).AsTask();
        Task finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10), cancel.Token));
        Assert.AreSame(read, finished, "the socket fault must be recovered by loss recovery");
        Assert.AreEqual(1, await read);
        Assert.AreEqual(2, got[0]);
        Assert.IsFalse(client.SessionForTest.FastClosed, DumpSession(client.SessionForTest));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APathMtuProbeThatIsNotAcknowledgedIsProbedAgainOnTimeout()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        var listened = ListenWithTransport(certificate);
        await using ManagedQuicListener listener = listened.Listener;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        await Handshake(client, server, cancel.Token);
        await WaitUntilQuiet(server.SessionForTest, cancel.Token);
        await WaitUntilQuiet(client.SessionForTest, cancel.Token);

        var hold = new SemaphoreSlim(0, 1);
        client.SessionForTest.HoldForTest = hold;
        try
        {
            IPEndPoint destination = client.LocalEndPoint;
            int sentBefore = listened.Transport.DatagramsSentTo(destination);
            server.SessionForTest.RestartPathMtuProbeForTest();
            DateTimeOffset probeLimit = DateTimeOffset.UtcNow.AddSeconds(2);
            while (listened.Transport.DatagramsSentTo(destination) <= sentBefore && DateTimeOffset.UtcNow < probeLimit)
            {
                await Task.Delay(5, cancel.Token);
            }

            Assert.IsTrue(listened.Transport.DatagramsSentTo(destination) > sentBefore, "the path-MTU probe was not sent");
            Assert.IsTrue(server.SessionForTest.NextTimeout() is DateTimeOffset, "the probe did not arm a deadline");
            int sentProbe = listened.Transport.DatagramsSentTo(destination);
            DateTimeOffset ptoLimit = DateTimeOffset.UtcNow.AddSeconds(3);
            while (listened.Transport.DatagramsSentTo(destination) <= sentProbe && DateTimeOffset.UtcNow < ptoLimit)
            {
                await Task.Delay(5, cancel.Token);
            }

            Assert.IsTrue(
                listened.Transport.DatagramsSentTo(destination) > sentProbe,
                "a timeout with only a path-MTU probe in flight sent nothing " + DumpSession(server.SessionForTest));
            Assert.IsFalse(server.SessionForTest.FastClosed, DumpSession(server.SessionForTest));
        }
        finally
        {
            client.SessionForTest.HoldForTest = null;
            hold.Release();
            hold.Dispose();
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task PublishingADeadlineAfterCloseWithoutAWakeArmsNothing()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await listener.DisposeAsync();
        Assert.IsTrue(listener.WakeClosedForTest);
        Assert.IsFalse(listener.WakeCreatedForTest);
        listener.ArmWakeForTest(DateTimeOffset.UtcNow.AddSeconds(1).UtcTicks);
        Assert.IsFalse(listener.WakeCreatedForTest);
        Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ConcurrentDeadlinePublicationsAndCloseNeverArmAfterClose()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        for (int round = 0; round < 60; round++)
        {
            ManagedQuicListener listener = await Listen(certificate, cancel.Token);
            long due = DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks;
            int start = 0;
            var threads = new Thread[6];
            for (int i = 0; i < 5; i++)
            {
                threads[i] = new Thread(() =>
                {
                    while (Volatile.Read(ref start) == 0)
                    {
                        Thread.Yield();
                    }

                    listener.ArmWakeForTest(due);
                })
                {
                    IsBackground = true,
                };
            }

            threads[5] = new Thread(() =>
            {
                while (Volatile.Read(ref start) == 0)
                {
                    Thread.Yield();
                }

                listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
            })
            {
                IsBackground = true,
            };
            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            Volatile.Write(ref start, 1);
            foreach (Thread thread in threads)
            {
                Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "a publisher or the close did not finish");
            }

            Assert.IsTrue(listener.WakeClosedForTest);
            Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest);
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DeadlinePublishedAsTheListenerBeginsClosingNeverArmsAfterClose()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        for (int round = 0; round < 100; round++)
        {
            int start = 0;
            int ready = 0;
            int spin = round * 20;
            var transport = new CancelSignalTransport(() =>
            {
                Volatile.Write(ref start, 1);
                while (Volatile.Read(ref ready) < 5)
                {
                    Thread.SpinWait(10);
                }
            });
            ManagedQuicListener listener = ManagedQuicListener.CreateForTest(
                transport,
                (_, _, _) => ValueTask.FromResult(ServerOptions(certificate)),
                TimeSpan.FromSeconds(10));
            Assert.IsTrue(transport.ReceiveStarted.Wait(TimeSpan.FromSeconds(5)), "the listener loop did not enter receive");
            long due = DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks;
            var threads = new Thread[6];
            for (int i = 0; i < 5; i++)
            {
                threads[i] = new Thread(() =>
                {
                    while (Volatile.Read(ref start) == 0)
                    {
                        Thread.Yield();
                    }

                    Interlocked.Increment(ref ready);
                    Thread.SpinWait(spin);
                    listener.ArmWakeForTest(due);
                })
                {
                    IsBackground = true,
                };
            }

            threads[5] = new Thread(() => listener.DisposeAsync().AsTask().GetAwaiter().GetResult())
            {
                IsBackground = true,
            };
            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            foreach (Thread thread in threads)
            {
                Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "a publisher or the close did not finish");
            }

            Assert.IsTrue(listener.WakeClosedForTest);
            Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest, "round=" + round + " wakeArmed=" + listener.WakeArmedForTest + " created=" + listener.WakeCreatedForTest + " closed=" + listener.WakeClosedForTest + listener.WakeDumpForTest());
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ATimeoutFaultOutsideAConnectionKeepsTheWakeCallbackAlive()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        byte[] id = [1, 2, 3, 4, 5, 6, 7, 8];
        object tracked = listener.AddConnectionForTest(id);
        long before = listener.TimeoutPassesForTest;
        listener.NoteNextTimeoutForTest(tracked, DateTimeOffset.UtcNow.UtcTicks);

        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(10);
        while (listener.TimeoutPassesForTest == before && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(listener.TimeoutPassesForTest > before, "the timeout pass did not run");
        Assert.IsTrue(listener.RemoveConnectionForTest(id, tracked));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ADeadlineInstalledAfterCloseReadsTheWakeStillDisposesIt()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using X509Certificate2 certificate = Certificate();
        var transport = new CancelSignalTransport(() => { });
        ManagedQuicListener listener = ManagedQuicListener.CreateForTest(
            transport,
            (_, _, _) => ValueTask.FromResult(ServerOptions(certificate)),
            TimeSpan.FromSeconds(10));
        Assert.IsTrue(transport.ReceiveStarted.Wait(TimeSpan.FromSeconds(5)), "the listener loop did not enter receive");
        var installed = new ManualResetEventSlim(false);
        var closedRead = new ManualResetEventSlim(false);
        listener.BeforeWakeInstallForTest = () =>
        {
            installed.Set();
            Assert.IsTrue(closedRead.Wait(TimeSpan.FromSeconds(5)), "the close did not read the wake");
        };
        listener.AfterCloseWakeReadForTest = () =>
        {
            closedRead.Set();
            Assert.IsTrue(installed.Wait(TimeSpan.FromSeconds(5)), "the publisher did not reach the install");
        };
        long due = DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks;
        var publisher = new Thread(() => listener.ArmWakeForTest(due)) { IsBackground = true };
        publisher.Start();
        Assert.IsTrue(installed.Wait(TimeSpan.FromSeconds(5)), "the publisher did not pause before install");
        var closer = new Thread(() => listener.DisposeAsync().AsTask().GetAwaiter().GetResult()) { IsBackground = true };
        closer.Start();
        Assert.IsTrue(publisher.Join(TimeSpan.FromSeconds(10)), "the publisher did not finish");
        Assert.IsTrue(closer.Join(TimeSpan.FromSeconds(10)), "the close did not finish");
        Assert.IsTrue(listener.WakeClosedForTest);
        Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest, listener.WakeDumpForTest());
        installed.Dispose();
        closedRead.Dispose();
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ADeadlinePublishedAfterTheListenerHasClosedNeverArms()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using X509Certificate2 certificate = Certificate();
        var transport = new CancelSignalTransport(() => { });
        ManagedQuicListener listener = ManagedQuicListener.CreateForTest(
            transport,
            (_, _, _) => ValueTask.FromResult(ServerOptions(certificate)),
            TimeSpan.FromSeconds(10));
        Assert.IsTrue(transport.ReceiveStarted.Wait(TimeSpan.FromSeconds(5)), "the listener loop did not enter receive");
        var paused = new ManualResetEventSlim(false);
        var resume = new ManualResetEventSlim(false);
        listener.BeforeWakeInstallForTest = () =>
        {
            paused.Set();
            Assert.IsTrue(resume.Wait(TimeSpan.FromSeconds(5)), "the close did not finish");
        };
        long due = DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks;
        var publisher = new Thread(() => listener.ArmWakeForTest(due)) { IsBackground = true };
        publisher.Start();
        Assert.IsTrue(paused.Wait(TimeSpan.FromSeconds(5)), "the publisher did not pause before install");
        listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
        resume.Set();
        Assert.IsTrue(publisher.Join(TimeSpan.FromSeconds(10)), "the publisher did not finish");
        Assert.IsTrue(listener.WakeClosedForTest);
        Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest, listener.WakeDumpForTest());
        paused.Dispose();
        resume.Dispose();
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

    private static Task WaitUntilQuiet(QuicConnectionSession session, CancellationToken cancellationToken) =>
        WaitUntilQuiet(session, null, "?", [], cancellationToken);

    private static Task WaitUntilQuiet(
        QuicConnectionSession session,
        ManagedQuicListener? listener,
        string name,
        QuicConnectionSession[] peers,
        CancellationToken cancellationToken) =>
        WaitUntilQuietCore(session, listener, name, peers, cancellationToken);

    private static async Task WaitUntilQuietCore(
        QuicConnectionSession session,
        ManagedQuicListener? listener,
        string name,
        QuicConnectionSession[] peers,
        CancellationToken cancellationToken)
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

        string peerDump = "";
        for (int i = 0; i < peers.Length; i++)
        {
            peerDump += " p" + i + "{" + DumpSession(peers[i]) + " ticks=" + peers[i].NextTimeoutTicksFast() + "}";
        }

        throw new AssertFailedException(
            "The connection did not go quiet. name=" + name
            + " next=" + (session.NextTimeout()?.ToString("o") ?? "none")
            + " ticks=" + session.NextTimeoutTicksFast()
            + " " + DumpSession(session)
            + peerDump
            + (listener is null ? "" : " listener{" + DumpListener(listener) + listener.WakeDumpForTest() + "}"));
    }

    private static string DumpSession(QuicConnectionSession session) =>
        session.CloseDiagnostics()
        + " ticks=" + session.NextTimeoutTicksFast()
        + " wait=" + session.ReceiveWaitForTest;

    private static string DumpListener(ManagedQuicListener listener, QuicConnectionSession? a = null, QuicConnectionSession? b = null) =>
        "recvWait=" + listener.ReceiveWaitForTest
        + " delay=" + listener.NextDelayForTest(DateTimeOffset.UtcNow)
        + " cached=" + listener.EarliestDeadlineTicksForTest
        + " dirty=" + listener.DeadlineDirtyForTest
        + " wakeArmed=" + listener.WakeArmedForTest
        + (a is null ? "" : " A{" + DumpSession(a) + "}")
        + (b is null ? "" : " B{" + DumpSession(b) + "}");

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
            "The listener was not parked. " + DumpListener(listener, serverA, serverB));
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
            + " ticks=" + session.NextTimeoutTicksFast()
            + " " + DumpSession(session));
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
            core.StartClient(QuicConnectionSession.PathOf(transport.LocalEndpoint, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId, new QuicConnectionSession.TransportParameterOptions(16, 16, 0, 0)), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = QuicConnectionSession.ProtocolNames(null) });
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
