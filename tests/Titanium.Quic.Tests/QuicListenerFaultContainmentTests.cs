#pragma warning disable CA1416 // The test names the BCL error type. It does not open a platform listener.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class QuicListenerFaultContainmentTests
{
    [TestMethod]
    public async Task AHandshakeFaultLeavesTheListenerAccepting()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.FaultNextHandshakeForTest = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> failedAccept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task failedConnect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await failedAccept.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        await failedConnect;
        await DrainReadyAsync(listener);
        await AssertNewClientConnects(listener, cancel.Token);
    }

    [TestMethod]
    public async Task AHandshakeDisposedFaultLeavesTheListenerAccepting()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.NextHandshakeExceptionForTest = new ObjectDisposedException("handshake");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> failedAccept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task failedConnect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await failedAccept.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        await failedConnect;
        await DrainReadyAsync(listener);
        await AssertNewClientTransfers(listener, cancel.Token);

        ManagedQuicListener disposable = await Listen(certificate);
        Task<ManagedQuicConnection> waiting = disposable.AcceptConnectionAsync().AsTask();
        await disposable.DisposeAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
    }

    [TestMethod]
    public async Task ACompleteDisposedFaultLeavesTheListenerAccepting()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.NextCompleteExceptionForTest = new ObjectDisposedException("complete");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> failedAccept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task failedConnect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await failedAccept.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        await failedConnect;
        await DrainReadyAsync(listener);
        await AssertNewClientTransfers(listener, cancel.Token);
    }

    [TestMethod]
    public async Task AStartServerDisposedFaultLeavesTheListenerAccepting()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.NextStartServerExceptionForTest = new ObjectDisposedException("start");
        using var faultCancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Task failedConnect = ConnectQuietly(listener.LocalEndPoint, faultCancel.Token);
        await failedConnect;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await DrainReadyAsync(listener);
        await AssertNewClientTransfers(listener, cancel.Token);
    }

    [TestMethod]
    public async Task AnEstablishedFaultLeavesTheOtherClientsWorking()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection secondClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;

        firstServer.SessionForTest.FaultNextHandleForTest = true;
        await PingAsync(firstClient, cancel.Token);
        await WaitClosed(firstServer, cancel.Token);
        Assert.IsTrue(firstServer.SessionForTest.IsClosed, "the faulting connection stayed open");
        await PingAsync(secondClient, cancel.Token);
        Assert.IsFalse(secondServer.SessionForTest.IsClosed, "the other established client closed");
        await AssertNewClientConnects(listener, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task ACompleteFaultClosesThatConnectionAndKeepsTheListener()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        listener.FaultNextCompleteForTest = true;
        Task<ManagedQuicConnection> failedAccept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task failedConnect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        try
        {
            await failedAccept.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        }
        catch (QuicException)
        {
        }

        await failedConnect;
        await DrainReadyAsync(listener);
        await AssertNewClientConnects(listener, cancel.Token);
    }

    [TestMethod]
    public Task AFaultedReceiveLoopFailsAPendingAccept() =>
        WithOneThreadLoopDisabled(async () =>
        {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = ListenSingle(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        listener.FaultNextPassForTest = true;
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task connect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        QuicException error = await Assert.ThrowsExactlyAsync<QuicException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        Assert.AreEqual(QuicError.InternalError, error.QuicError);
        await connect;
        try
        {
            await listener.DisposeAsync();
        }
        catch (InvalidOperationException)
        {
        }
        });

    [TestMethod]
    public async Task ATimeoutFaultLeavesTheOtherClientsWorking()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection secondClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;

        firstServer.SessionForTest.FaultNextTimeoutForTest = true;
        await WaitClosed(firstServer, cancel.Token);
        Assert.IsFalse(firstServer.SessionForTest.FaultNextTimeoutForTest, "the timeout fault hook was not cleared");
        Assert.IsTrue(firstServer.SessionForTest.IsClosed, "the timeout fault left the connection open");
        await PingAsync(secondClient, cancel.Token);
        Assert.IsFalse(secondServer.SessionForTest.IsClosed, "the other client closed after the timeout fault");
        await AssertNewClientConnects(listener, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AReleaseFaultClosesThatConnectionAndKeepsTheListener()
    {
        await AssertDrainFaultCloses(async (listener, server, client, cancel) =>
        {
            await PingAsync(client, cancel);
            server.SessionForTest.FaultNextReleaseForTest = true;
            listener.TryReleaseForTest(server);
            await Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task AnOpenReleaseDisposedFaultClosesThatConnection() =>
        AssertDrainFaultCloses((listener, server, _, _) =>
        {
            server.SessionForTest.NextReleaseExceptionForTest = new ObjectDisposedException("release");
            listener.TryReleaseForTest(server);
            Assert.IsNull(server.SessionForTest.NextReleaseExceptionForTest, "the release fault hook was not cleared");
            Assert.IsFalse(server.SessionForTest.FaultNextReleaseForTest, "the release fault hook stayed set");
            return Task.CompletedTask;
        });

    [TestMethod]
    public Task AClosingReleaseDisposedFaultEndsQuietly() =>
        AssertClosingDrainDisposedFaultEndsQuietly(path: -2);

    [TestMethod]
    public Task AnOpenFlushDrainAfterSuccessDisposedFaultClosesThatConnection() =>
        AssertOpenDrainDisposedFaultCloses(path: 3);

    [TestMethod]
    public async Task AClosingTimeoutDisposedFaultEndsQuietly()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection secondClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;
        firstServer.SessionForTest.ForceClosingForTest = true;
        firstServer.SessionForTest.NextTimeoutExceptionForTest = new ObjectDisposedException("timeout");
        Assert.IsTrue(firstServer.SessionForTest.ForceClosingForTest, "the closing test hook was not set");
        Assert.IsNotNull(firstServer.SessionForTest.NextTimeoutExceptionForTest, "the timeout fault hook was not set");
        await listener.TickTimeoutsForTest();
        Assert.IsFalse(firstServer.SessionForTest.IsClosed, "a closing timeout disposed fault closed the session as a fault");
        await PingAsync(secondClient, cancel.Token);
        await firstClient.CloseAsync(0, cancel.Token);
        await firstServer.CloseAsync(0, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AFlushFaultOnTheDrainClosesThatConnectionAndKeepsTheListener()
    {
        await AssertDrainFaultCloses(async (listener, server, client, cancel) =>
        {
            server.SessionForTest.FaultNextFlushForTest = true;
            await PingAsync(client, cancel);
        });
    }

    [TestMethod]
    public async Task APoolDrainFaultClosesThatConnectionAndKeepsTheListener()
    {
        await AssertDrainFaultCloses(async (listener, server, client, cancel) =>
        {
            await PingAsync(client, cancel);
            listener.FaultNextDrainForTest(server, preferReactor: false);
            await PingAsync(client, cancel);
        });
    }

    [TestMethod]
    public async Task AReactorDrainFaultClosesThatConnectionAndKeepsTheListener()
    {
        await AssertDrainFaultCloses(async (listener, server, client, cancel) =>
        {
            await PingAsync(client, cancel);
            listener.FaultNextDrainForTest(server, preferReactor: true);
            await PingAsync(client, cancel);
        });
    }

    [TestMethod]
    public Task AnOpenPoolDrainDisposedFaultClosesThatConnection() =>
        AssertOpenDrainDisposedFaultCloses(path: 0);

    [TestMethod]
    public Task AnOpenReactorDrainDisposedFaultClosesThatConnection() =>
        AssertOpenDrainDisposedFaultCloses(path: 1);

    [TestMethod]
    public Task AnOpenFlushDrainDisposedFaultClosesThatConnection() =>
        AssertOpenDrainDisposedFaultCloses(path: 2);

    [TestMethod]
    public Task AClosingPoolDrainDisposedFaultEndsQuietly() =>
        AssertClosingDrainDisposedFaultEndsQuietly(path: 0);

    [TestMethod]
    public Task AClosingReactorDrainDisposedFaultEndsQuietly() =>
        AssertClosingDrainDisposedFaultEndsQuietly(path: 1);

    [TestMethod]
    public Task AClosingFlushDrainDisposedFaultEndsQuietly() =>
        AssertClosingDrainDisposedFaultEndsQuietly(path: 2);

    [TestMethod]
    public async Task AnOpenStopDrainFaultClosesThatConnection()
    {
        await AssertDrainFaultCloses((listener, server, _, _) =>
        {
            listener.StopDrainForTest(server, new InvalidOperationException("injected stop-drain fault"));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task AClosingStopDrainDisposedFaultEndsQuietly()
    {
        await AssertClosingDrainDisposedFaultEndsQuietly(path: -1);
    }

    [TestMethod]
    public async Task ASendSocketFaultKeepsThatConnectionTransferring()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        var connected = await ConnectWithFaultTransport(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection client = connected.Connection;
        FaultOnceTransport clientTransport = connected.Transport;
        await using ManagedQuicConnection server = await accept;
        await using ManagedQuicStream first = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await using ManagedQuicStream second = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        clientTransport.FailNextSend(new SocketException((int)SocketError.NetworkUnreachable), minimumDatagrams: 2);
        var payload = new byte[8192];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 7) + 3);
        }

        Task<byte[]> received = ReceiveOneAsync(server, payload.Length, cancel.Token);
        await first.WriteAsync(payload, cancel.Token);
        await first.CompleteWritesAsync(cancel.Token);
        await WaitSendFaultAsync(clientTransport, cancel.Token);
        byte[] actual = await received.WaitAsync(TimeSpan.FromSeconds(15), cancel.Token);
        CollectionAssert.AreEqual(payload, actual, "the connection did not transfer its data after the failed send");
        Assert.IsFalse(client.SessionForTest.IsClosed, "the send socket fault closed the client connection");
        Assert.IsFalse(server.SessionForTest.IsClosed, "the send socket fault closed the server connection");
        await AssertNewClientConnects(listener, cancel.Token);
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ATimerFlushStillReadsWhileTheSendIsHeld()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        var connected = await ConnectWithStallTransport(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection client = connected.Connection;
        StallSendUntilReceiveTransport transport = connected.Transport;
        await using ManagedQuicConnection server = await accept;
        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        var payload = new byte[8192];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 7) + 3);
        }

        transport.FailNextSend(minimumDatagrams: 2);
        Task<byte[]> received = ReceiveOneAsync(server, payload.Length, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);
        await outbound.CompleteWritesAsync(cancel.Token);
        DateTimeOffset faultUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (transport.SendFaults == 0 && DateTimeOffset.UtcNow < faultUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(transport.SendFaults > 0, "the injected send fault was not used");
        DateTimeOffset parkedUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (client.SessionForTest.ReceiveWaitForTest == 0 && DateTimeOffset.UtcNow < parkedUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        transport.StallSendsUntilReceive();
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < giveUp)
        {
            DateTimeOffset? due = client.SessionForTest.NextTimeout();
            if (due is DateTimeOffset deadline && deadline <= DateTimeOffset.UtcNow)
            {
                break;
            }

            await Task.Delay(10, cancel.Token);
        }

        DateTimeOffset stuckUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
        DateTimeOffset? zeroSince = null;
        while (DateTimeOffset.UtcNow < stuckUntil)
        {
            if (client.SessionForTest.ReceiveWaitForTest == 0)
            {
                zeroSince ??= DateTimeOffset.UtcNow;
                if (DateTimeOffset.UtcNow - zeroSince.Value >= TimeSpan.FromMilliseconds(100))
                {
                    break;
                }
            }
            else
            {
                zeroSince = null;
            }

            await Task.Delay(10, cancel.Token);
        }

        int receivesBefore = transport.ReceiveCalls;
        WakeReceive(client.LocalEndPoint);
        DateTimeOffset readUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
        while (transport.ReceiveCalls == receivesBefore && DateTimeOffset.UtcNow < readUntil)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(transport.ReceiveCalls > receivesBefore, "the client receive loop did not read while its send was held");
        transport.ReleaseSends();
        byte[] actual = await received.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        CollectionAssert.AreEqual(payload, actual, "the client did not read while its timer flush was held on a send");
        Assert.IsFalse(client.SessionForTest.IsClosed, "the held send closed the client connection");
        Assert.IsFalse(server.SessionForTest.IsClosed, "the held send closed the server connection");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AClosingPostedFlushSocketFaultEndsQuietly()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection secondClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;
        firstClient.SessionForTest.ForceClosingForTest = true;
        firstClient.SessionForTest.NextPostedFlushExceptionForTest = new SocketException();
        firstClient.SessionForTest.PostedFlushForTest();
        Assert.IsNull(firstClient.SessionForTest.NextPostedFlushExceptionForTest, "the posted-flush fault hook was not cleared");
        Assert.IsFalse(firstClient.SessionForTest.IsClosed, "a closing posted-flush socket fault closed the session as a fault");
        await PingAsync(secondClient, cancel.Token);
        Assert.IsFalse(secondServer.SessionForTest.IsClosed, "the other client closed after the quiet posted-flush fault");
        await firstClient.CloseAsync(0, cancel.Token);
        await firstServer.CloseAsync(0, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AStartServerFaultLeavesTheListenerAccepting()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.FaultNextStartServerForTest = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task failedConnect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        await failedConnect;
        await DrainReadyAsync(listener);
        await AssertNewClientConnects(listener, cancel.Token);
    }

    [TestMethod]
    public Task AFaultedReceiveLoopFailsEveryPendingAccept() =>
        WithOneThreadLoopDisabled(async () =>
        {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = ListenSingle(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> first = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> second = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        listener.FaultNextPassForTest = true;
        Task connect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await first.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await second.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        await connect;
        try
        {
            await listener.DisposeAsync();
        }
        catch (InvalidOperationException)
        {
        }
        });

    [TestMethod]
    public async Task FaultReportsStopAtEightPerSecond()
    {
        using var sink = new FaultSink();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        for (int i = 0; i < 12; i++)
        {
            listener.ReportFaultForTest();
        }

        Assert.AreEqual(8, sink.Count, "fault reports were not limited to eight in one second");
        foreach (string payload in sink.Payloads)
        {
            Assert.IsTrue(payload.StartsWith("InvalidOperationException", StringComparison.Ordinal), payload);
            Assert.IsTrue(payload.Contains("ReportFaultForTest", StringComparison.Ordinal), "a report omitted the stack method names");
            Assert.IsFalse(payload.Contains("127.0.0.1", StringComparison.Ordinal), "a report carried a peer address");
            Assert.IsFalse(payload.Contains('\\') || payload.Contains('/'), "a report carried a path");
        }

        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task AClientTimeoutFaultClosesThatSession()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        client.SessionForTest.FaultNextTimeoutForTest = true;
        await WaitClosed(client, cancel.Token);
        Assert.IsTrue(client.SessionForTest.IsClosed, "the client timeout fault left the session open");
        await AssertNewClientConnects(listener, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AnOrphanQueueFaultClosesTheSession()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        await server.CloseAsync(0, cancel.Token);
        listener.ContainOrphanQueueForTest(server.SessionForTest);
        Assert.IsTrue(server.SessionForTest.IsClosed || server.SessionForTest.IsDisposed, "the orphan queue fault left the session open");
        await client.CloseAsync(0, cancel.Token);
        await AssertNewClientConnects(listener, cancel.Token);
    }

    [TestMethod]
    public async Task ACloseFaultDuringContainStillForgetsTheConnection()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        firstServer.SessionForTest.FaultNextCloseForTest = true;
        firstServer.SessionForTest.FaultNextHandleForTest = true;
        Assert.IsNull(firstServer.SessionForTest.NextHandleExceptionForTest, "the handle exception hook was set unexpectedly");
        await PingAsync(firstClient, cancel.Token);
        await WaitClosed(firstServer, cancel.Token);
        Assert.IsFalse(firstServer.SessionForTest.FaultNextCloseForTest, "the close fault hook was not cleared");
        Assert.IsFalse(firstServer.SessionForTest.FaultNextHandleForTest, "the handle fault hook was not cleared");
        await AssertNewClientConnects(listener, cancel.Token);
    }

    [TestMethod]
    public async Task AClientFlushFaultClosesThatSession()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        client.SessionForTest.FaultNextFlushForTest = true;
        client.SessionForTest.RequestFlush();
        await WaitClosed(client, cancel.Token);
        Assert.IsFalse(client.SessionForTest.FaultNextFlushForTest, "the flush fault hook was not cleared");
        Assert.IsTrue(client.SessionForTest.IsClosed, "the client flush fault left the session open");
        await AssertNewClientConnects(listener, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    [Timeout(20000)]
    public Task ADrainFaultEndsAParkedReadAndWritePromptly() =>
        WithOneThreadLoopDisabled(async () =>
        {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        await using ManagedQuicStream clientFirst = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await using ManagedQuicStream clientSecond = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await using ManagedQuicStream serverFirst = await server.AcceptInboundStreamAsync(cancel.Token);
        await using ManagedQuicStream serverSecond = await server.AcceptInboundStreamAsync(cancel.Token);
        server.SessionForTest.EnableCoalesceForTest();
        byte[] one = new byte[1];
        Task<int> read = serverFirst.ReadAsync(one, cancel.Token).AsTask();
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (!read.IsCompleted && !serverFirst.MayTakePrePulledRead && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsFalse(read.IsCompleted, "the read did not park before the drain fault");
        byte[] payload = new byte[64 * 1024];
        ValueTask pendingWrite = default;
        server.SessionForTest.RunWithGate(() =>
        {
            pendingWrite = serverFirst.WriteAsync(payload, cancel.Token);
            Assert.IsFalse(pendingWrite.IsCompleted, "the large write did not wait before the drain fault");
            listener.RunDrainFaultForTest(server, 0, new InvalidOperationException("injected drain fault"));
        });

        Task write = pendingWrite.AsTask();
        Assert.IsTrue(server.SessionForTest.IsClosed, "the drain fault left the connection open");
        Task both = Task.WhenAll(SettleRead(read), SettleWrite(write));
        Task finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5), cancel.Token));
            Assert.AreSame(both, finished, "the parked read and write did not end promptly after the drain fault");
            await finished;
        });

    [TestMethod]
    public void EmptyShardListIsRejected()
    {
        using X509Certificate2 certificate = Certificate();
        Assert.ThrowsExactly<ArgumentException>(() => ListenOver(Array.Empty<IUdpPacketTransport>(), certificate));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AFailedShardLeavesNoArmedTimer()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var fault = new UdpTransportFaultException(
            "The Darwin read poller retired this socket's read filter.",
            new InvalidOperationException("injected poller fault"));
        var transport = new FaultingReceiveTransport(inner, int.MaxValue, exception: fault);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        Assert.IsFalse(listener.WakeClosedForTest, "a live shard reported its timer closed");
        Assert.IsFalse(listener.WakeCreatedForTest, "a timer was created before any deadline");
        listener.ArmWakeForTest(0);
        Assert.IsFalse(listener.WakeCreatedForTest, "a zero deadline armed a timer");
        listener.ArmWakeForTest(DateTimeOffset.UtcNow.AddSeconds(16).UtcTicks);
        Assert.IsTrue(listener.WakeCreatedForTest, "the timer was not created before the shard failed");
        Assert.IsTrue(listener.WakeArmedForTest > DateTimeOffset.UtcNow.UtcTicks, "the timer was not armed before the shard failed");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        transport.ReleaseFaults();
        await Assert.ThrowsExactlyAsync<UdpTransportFaultException>(
            async () => await pending.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        Assert.IsTrue(listener.WakeClosedForTest, "the failed shard left its timer open");
        Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest, "the failed shard left its timer armed");
    }

    [TestMethod]
    public async Task ATimeoutExceptionHookThrowsTheInjectedException()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        var expected = new InvalidOperationException("injected timeout exception");
        server.SessionForTest.NextTimeoutExceptionForTest = expected;
        InvalidOperationException actual = Assert.ThrowsExactly<InvalidOperationException>(
            () => server.SessionForTest.Timeout(DateTimeOffset.UtcNow));
        Assert.AreSame(expected, actual, "the timeout hook did not throw the injected exception");
        Assert.IsNull(server.SessionForTest.NextTimeoutExceptionForTest, "the timeout exception hook was not cleared");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AFailedShardEndsAParkedReadAndWriteWithinTwoSeconds()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var fault = new UdpTransportFaultException(
            "injected shard death",
            new InvalidOperationException("injected shard fault"));
        var transport = new FaultingReceiveTransport(inner, 0, exception: fault);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept;
        await using ManagedQuicStream clientFirst = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await using ManagedQuicStream clientSecond = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await using ManagedQuicStream serverFirst = await server.AcceptInboundStreamAsync(cancel.Token);
        await using ManagedQuicStream serverSecond = await server.AcceptInboundStreamAsync(cancel.Token);
        server.SessionForTest.EnableCoalesceForTest();
        byte[] one = new byte[1];
        Task<int> read = serverFirst.ReadAsync(one, cancel.Token).AsTask();
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (!read.IsCompleted && !serverFirst.MayTakePrePulledRead && DateTimeOffset.UtcNow < limit)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsFalse(read.IsCompleted, "the read did not park before the shard died");
        byte[] payload = new byte[64 * 1024];
        ValueTask pendingWrite = default;
        server.SessionForTest.RunWithGate(() =>
        {
            pendingWrite = serverFirst.WriteAsync(payload, cancel.Token);
            Assert.IsFalse(pendingWrite.IsCompleted, "the large write did not park before the shard died");
            transport.ArmException(int.MaxValue, fault);
            transport.ReleaseFaults();
            WakeReceive(listener.LocalEndPoint);
            Task.Delay(50, CancellationToken.None).GetAwaiter().GetResult();
        });

        Task write = pendingWrite.AsTask();
        Task both = Task.WhenAll(SettleRead(read), SettleWrite(write));
        Task finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(2), cancel.Token));
        Assert.AreSame(both, finished, "the parked read and write did not end within 2 seconds after the shard died");
        await finished;
        Assert.IsTrue(server.SessionForTest.IsClosed, "the dead shard left its connection open");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ADeadShardSendsConnectionCloseToItsClient()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var fault = new UdpTransportFaultException(
            "injected shard death",
            new InvalidOperationException("injected shard fault"));
        var transport = new FaultingReceiveTransport(inner, 0, exception: fault);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(
            listener.LocalEndPoint, TimeSpan.FromSeconds(30), cancel.Token);
        await using ManagedQuicConnection server = await accept.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task<ManagedQuicStream> accepted = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        await outbound.WriteAsync(new byte[] { 1, 2, 3, 4 }, cancel.Token);
        await using ManagedQuicStream inbound = await accepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        byte[] request = new byte[4];
        int read = 0;
        while (read < request.Length)
        {
            int count = await inbound.ReadAsync(request.AsMemory(read), cancel.Token);
            if (count == 0)
            {
                throw new System.IO.EndOfStreamException("the request stream ended early");
            }

            read += count;
        }

        transport.ArmException(int.MaxValue, fault);
        transport.ReleaseFaults();
        WakeReceive(listener.LocalEndPoint);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
        while (!client.SessionForTest.IsClosed && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10, cancel.Token);
        }

        string diagnostics = client.SessionForTest.CloseDiagnostics();
        Assert.IsTrue(
            client.SessionForTest.IsClosed,
            "the client did not see the dead shard's CONNECTION_CLOSE within 2 seconds: " + diagnostics);
        Assert.IsTrue(
            diagnostics.Contains("peer transport 0x1", StringComparison.Ordinal),
            "the client was not closed by the peer's transport fault: " + diagnostics);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ADeadShardClosesItsSocketWhenASessionSendNeverCompletes()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var fault = new UdpTransportFaultException(
            "injected shard death",
            new InvalidOperationException("injected shard fault"));
        var transport = new FaultingReceiveTransport(inner, 0, exception: fault);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accept.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task<ManagedQuicStream> accepted = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        await using ManagedQuicStream inbound = await accepted.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        transport.StallSends();
        await outbound.WriteAsync(new byte[] { 1, 2, 3, 4 }, cancel.Token);
        await transport.SendStalled.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        transport.ArmException(int.MaxValue, fault);
        transport.ReleaseFaults();
        WakeReceive(listener.LocalEndPoint);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        while (!transport.Disposed && DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(
            transport.Disposed,
            "the dead shard socket stayed open for " + (DateTimeOffset.UtcNow - start).TotalMilliseconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms while a session send never completed");
        await transport.SendEnded.WaitAsync(TimeSpan.FromSeconds(2), cancel.Token);
        Assert.IsNotNull(transport.SendError, "the stalled send ended without an exception");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnAcceptAfterShardDeathFailsAtOnce()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var fault = new UdpTransportFaultException(
            "injected shard death",
            new InvalidOperationException("injected shard fault"));
        var transport = new FaultingReceiveTransport(inner, 0, exception: fault);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        transport.ArmException(int.MaxValue, fault);
        transport.ReleaseFaults();
        WakeReceive(listener.LocalEndPoint);
        UdpTransportFaultException waiting = await Assert.ThrowsExactlyAsync<UdpTransportFaultException>(
            async () => await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        Assert.AreEqual(fault.Message, waiting.Message, "the waiting accept did not get the shard fault");
        DateTimeOffset start = DateTimeOffset.UtcNow;
        UdpTransportFaultException later = await Assert.ThrowsExactlyAsync<UdpTransportFaultException>(
            async () => await listener.AcceptConnectionAsync(cancel.Token));
        Assert.AreEqual(fault.Message, later.Message, "a later accept did not fail with the remembered shard fault");
        Assert.IsTrue(DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(1), "a later accept did not fail at once");
    }

    [TestMethod]
    [Timeout(25000)]
    public async Task ADeadShardClosesItsConnectionsAndLeavesTheOtherShardServing()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport innerA = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        using IUdpPacketTransport innerB = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var faultA = new UdpTransportFaultException(
            "injected shard A death",
            new InvalidOperationException("injected shard A fault"));
        var faultB = new UdpTransportFaultException(
            "injected shard B death",
            new InvalidOperationException("injected shard B fault"));
        var transportA = new FaultingReceiveTransport(innerA, 0, exception: faultA);
        var transportB = new FaultingReceiveTransport(innerB, 0, exception: faultB);
        await using ManagedQuicListener listener = ListenOver([transportA, transportB], certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        IPEndPoint endpointA = transportA.LocalEndpoint;
        IPEndPoint endpointB = transportB.LocalEndpoint;

        Task<ManagedQuicConnection> acceptA = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection clientA = await Connect(endpointA, cancel.Token);
        await using ManagedQuicConnection serverA = await acceptA.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        Task<ManagedQuicConnection> acceptB = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection clientB = await Connect(endpointB, cancel.Token);
        await using ManagedQuicConnection serverB = await acceptB.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();

        transportB.ArmException(int.MaxValue, faultB);
        transportB.ReleaseFaults();
        WakeReceive(endpointB);
        await WaitClosedWithin(serverB, TimeSpan.FromSeconds(3), cancel.Token);
        Assert.IsTrue(serverB.SessionForTest.IsClosed, "the dead shard left its connection open");
        Assert.IsFalse(pending.IsCompleted, "an accept failed while another shard was still alive");
        await clientA.PingAsync(cancel.Token);
        Assert.IsFalse(serverA.SessionForTest.IsClosed, "the dead shard closed a connection on the living shard");

        await using ManagedQuicConnection clientA2 = await Connect(endpointA, cancel.Token);
        await using ManagedQuicConnection serverA2 = await pending.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await clientA2.PingAsync(cancel.Token);
        Assert.IsFalse(serverA2.SessionForTest.IsClosed, "accepting on the living shard failed after the other shard died");

        Task<ManagedQuicConnection> lastWait = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        transportA.ArmException(int.MaxValue, faultA);
        transportA.ReleaseFaults();
        WakeReceive(endpointA);
        UdpTransportFaultException waiting = await Assert.ThrowsExactlyAsync<UdpTransportFaultException>(
            async () => await lastWait.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        Assert.AreEqual(faultA.Message, waiting.Message, "the last shard death did not fail the waiting accept");
        UdpTransportFaultException later = await Assert.ThrowsExactlyAsync<UdpTransportFaultException>(
            async () => await listener.AcceptConnectionAsync(cancel.Token));
        Assert.AreEqual(faultA.Message, later.Message, "a later accept did not get the last shard failure");
        await WaitClosedWithin(serverA, TimeSpan.FromSeconds(3), cancel.Token);
        Assert.IsTrue(serverA.SessionForTest.IsClosed, "the last shard death left its connection open");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task BothShardsDyingTogetherFailAcceptsWithoutHanging()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport innerA = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        using IUdpPacketTransport innerB = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var faultA = new UdpTransportFaultException(
            "injected shard A death",
            new InvalidOperationException("injected shard A fault"));
        var faultB = new UdpTransportFaultException(
            "injected shard B death",
            new InvalidOperationException("injected shard B fault"));
        var transportA = new FaultingReceiveTransport(innerA, 0, exception: faultA);
        var transportB = new FaultingReceiveTransport(innerB, 0, exception: faultB);
        await using ManagedQuicListener listener = ListenOver([transportA, transportB], certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        IPEndPoint endpointA = transportA.LocalEndpoint;
        IPEndPoint endpointB = transportB.LocalEndpoint;
        transportA.ArmException(int.MaxValue, faultA);
        transportB.ArmException(int.MaxValue, faultB);
        transportA.ReleaseFaults();
        transportB.ReleaseFaults();
        WakeBoth(endpointA, endpointB);
        string? firstFailure = null;
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.Fail("the accepts completed while both shards died");
        }
        catch (UdpTransportFaultException error)
        {
            firstFailure = error.Message;
        }

        Assert.IsTrue(
            firstFailure == faultA.Message || firstFailure == faultB.Message,
            "the waiting accept did not get either shard's fault: " + firstFailure);
        Task<ManagedQuicConnection> later = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Assert.IsTrue(later.IsFaulted, "an accept after all shards died did not fail at once");
        try
        {
            await later;
            Assert.Fail("a later accept completed while all shards were dead");
        }
        catch (UdpTransportFaultException error)
        {
            Assert.AreEqual(firstFailure, error.Message, "a later accept did not get the remembered shard fault");
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public Task AShardLoopFaultClosesItsTimerConnectionAndLaterAccepts() =>
        WithOneThreadLoopDisabled(async () =>
        {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = ListenSingle(certificate);
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
            await using ManagedQuicConnection server = await accept;
            listener.ArmWakeForTest(DateTimeOffset.UtcNow.AddSeconds(16).UtcTicks);
            Assert.IsTrue(listener.WakeCreatedForTest, "the timer was not created before the loop fault");
            listener.FaultNextPassForTest = true;
            WakeReceive(listener.LocalEndPoint);
            await WaitClosedWithin(server, TimeSpan.FromSeconds(3), cancel.Token);
            Assert.IsTrue(server.SessionForTest.IsClosed, "the loop fault left its connection open");
            Assert.IsTrue(listener.WakeClosedForTest, "the loop fault left its timer open");
            Assert.AreEqual(long.MaxValue, listener.WakeArmedForTest, "the loop fault left its timer armed");
            QuicException waiting = await Assert.ThrowsExactlyAsync<QuicException>(
                async () => await listener.AcceptConnectionAsync(cancel.Token));
            Assert.AreEqual(QuicError.InternalError, waiting.QuicError, "the loop fault did not fail a later accept");
        }
        finally
        {
            try
            {
                await listener.DisposeAsync();
            }
            catch (InvalidOperationException)
            {
            }
        }
        });

    [TestMethod]
    [Timeout(30000)]
    public async Task RepeatedBenignSocketErrorsUseTheWaitAndDoNotSpin()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var transport = new FaultingReceiveTransport(inner, 0);
        await using ManagedQuicListener listener = ListenOver(transport, certificate, handshakeTimeout: TimeSpan.FromSeconds(20));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> waiting = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        raw.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int callsBeforeInitial = transport.ReceiveAsyncCalls;
        raw.SendTo(ClientInitial(listener.LocalEndPoint.Port, 77), listener.LocalEndPoint);
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (transport.ReceiveAsyncCalls <= callsBeforeInitial && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(transport.ReceiveAsyncCalls > callsBeforeInitial, "the initial datagram was not received");
        transport.ArmFaults(int.MaxValue, SocketError.ConnectionReset, asynchronousFault: false);
        int callsBeforeTrigger = transport.ReceiveAsyncCalls;
        raw.SendTo(new byte[] { 0x40 }, listener.LocalEndPoint);
        giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (transport.ReceiveAsyncCalls <= callsBeforeTrigger && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(transport.ReceiveAsyncCalls > callsBeforeTrigger, "the benign socket error was not reached");
        int callsStart = transport.ReceiveAsyncCalls;
        await Task.Delay(TimeSpan.FromSeconds(2), cancel.Token);
        int turns = transport.ReceiveAsyncCalls - callsStart;
        Assert.IsTrue(turns <= 80, "benign socket errors spun the shard: " + turns + " turns in 2 s");
        Assert.IsFalse(waiting.IsCompleted, "the listener shard stopped accepting after benign errors");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task ADeadShardClosesItsSocketAndNewClientsUseTheLivingShard()
    {
        if (!OperatingSystem.IsLinux() || ManagedQuicListener.ShardCountForTest < 2)
        {
            Assert.Inconclusive("Requires Linux with at least two receive shards.");
        }

        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport innerA = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0, reusePort: true);
        IPEndPoint shared = new(IPAddress.Loopback, innerA.LocalEndpoint.Port);
        using IUdpPacketTransport innerB = UdpTransports.Open(shared, 0, reusePort: true);
        var faultA = new UdpTransportFaultException(
            "injected shard A death",
            new InvalidOperationException("injected shard A fault"));
        var transportA = new FaultingReceiveTransport(innerA, 0, exception: faultA);
        var transportB = new FaultingReceiveTransport(innerB, 0);
        await using ManagedQuicListener listener = ListenOver(
            [transportA, transportB], certificate, handshakeTimeout: TimeSpan.FromSeconds(2));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var clients = new List<(ManagedQuicConnection Client, ManagedQuicConnection Server, int Shard)>();
        var newClients = new List<(ManagedQuicConnection Client, ManagedQuicConnection Server)>();
        try
        {
            for (int attempt = 0; attempt < 24; attempt++)
            {
                bool haveA = false;
                bool haveB = false;
                for (int i = 0; i < clients.Count; i++)
                {
                    if (clients[i].Shard == 0)
                    {
                        haveA = true;
                    }
                    else if (clients[i].Shard == 1)
                    {
                        haveB = true;
                    }
                }

                if (haveA && haveB)
                {
                    break;
                }

                Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
                ManagedQuicConnection client = await ConnectWithTimeout(
                    listener.LocalEndPoint, TimeSpan.FromSeconds(4), cancel.Token);
                ManagedQuicConnection server = await accept.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
                clients.Add((client, server, ShardIndexOf(listener, server)));
            }

            bool hasA = false;
            bool hasB = false;
            for (int i = 0; i < clients.Count; i++)
            {
                hasA |= clients[i].Shard == 0;
                hasB |= clients[i].Shard == 1;
            }

            Assert.IsTrue(hasA && hasB, "connections were not spread over both shards");

            transportA.ArmException(int.MaxValue, faultA);
            transportA.ReleaseFaults();
            DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6);
            while (DateTimeOffset.UtcNow < giveUp)
            {
                using var wake = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                wake.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                wake.SendTo(new byte[] { 0x40 }, listener.LocalEndPoint);
                bool deadClosed = true;
                for (int i = 0; i < clients.Count; i++)
                {
                    if (clients[i].Shard == 0 && !clients[i].Server.SessionForTest.IsClosed)
                    {
                        deadClosed = false;
                    }
                }

                if (deadClosed)
                {
                    break;
                }

                await Task.Delay(10, cancel.Token);
            }

            for (int i = 0; i < clients.Count; i++)
            {
                if (clients[i].Shard == 0)
                {
                    await WaitClosedWithin(clients[i].Server, TimeSpan.FromSeconds(3), cancel.Token);
                    Assert.IsTrue(clients[i].Server.SessionForTest.IsClosed, "the dead shard left its connection open");
                }
            }

            await Task.Delay(100, cancel.Token);
            for (int i = 0; i < clients.Count; i++)
            {
                if (clients[i].Shard == 1)
                {
                    await RequestAsync(clients[i].Client, clients[i].Server, cancel.Token);
                    Assert.IsFalse(clients[i].Server.SessionForTest.IsClosed, "the dead shard closed a connection on the living shard");
                }
            }

            var ports = new HashSet<int>();
            for (int i = 0; i < 40; i++)
            {
                Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
                ManagedQuicConnection client = await ConnectWithTimeout(
                    listener.LocalEndPoint, TimeSpan.FromSeconds(4), cancel.Token);
                ManagedQuicConnection server = await accept.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
                newClients.Add((client, server));
                ports.Add(client.LocalEndPoint.Port);
                Assert.AreEqual(1, ShardIndexOf(listener, server), "a new client landed on the dead shard");
                await RequestAsync(client, server, cancel.Token);
            }

            Assert.AreEqual(40, ports.Count, "the new clients did not use different source ports");
        }
        finally
        {
            for (int i = 0; i < newClients.Count; i++)
            {
                await newClients[i].Client.DisposeAsync();
                await newClients[i].Server.DisposeAsync();
            }

            for (int i = 0; i < clients.Count; i++)
            {
                await clients[i].Client.DisposeAsync();
                await clients[i].Server.DisposeAsync();
            }
        }
    }

    private static async Task RequestAsync(
        ManagedQuicConnection client, ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        Task<ManagedQuicStream> accepted = server.AcceptInboundStreamAsync(cancellationToken).AsTask();
        byte[] request = [1, 2, 3, 4];
        Task write = outbound.WriteAsync(request, cancellationToken).AsTask();
        await using ManagedQuicStream inbound = await accepted.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await write;
        await outbound.CompleteWritesAsync(cancellationToken);
        byte[] received = new byte[request.Length];
        int read = 0;
        while (read < received.Length)
        {
            int count = await inbound.ReadAsync(received.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                throw new System.IO.EndOfStreamException("the request stream ended early");
            }

            read += count;
        }

        CollectionAssert.AreEqual(request, received);
        await inbound.WriteAsync(new byte[] { 9 }, cancellationToken);
        await inbound.CompleteWritesAsync(cancellationToken);
        byte[] reply = new byte[1];
        int got = 0;
        while (got < reply.Length)
        {
            int count = await outbound.ReadAsync(reply.AsMemory(got), cancellationToken);
            if (count == 0)
            {
                throw new System.IO.EndOfStreamException("the reply stream ended early");
            }

            got += count;
        }

        Assert.AreEqual((byte)9, reply[0]);
    }

    private static int ShardIndexOf(ManagedQuicListener listener, ManagedQuicConnection connection)
    {
        var connections = (IDictionary)typeof(ManagedQuicListener)
            .GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(listener)!;
        var shards = (Array)typeof(ManagedQuicListener)
            .GetField("_shards", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(listener)!;
        foreach (DictionaryEntry entry in connections)
        {
            object tracked = entry.Value!;
            var trackedConnection = (ManagedQuicConnection?)tracked.GetType()
                .GetProperty("Connection", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(tracked);
            if (!ReferenceEquals(trackedConnection, connection))
            {
                continue;
            }

            object? shard = tracked.GetType()
                .GetProperty("Shard", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(tracked);
            return Array.IndexOf(shards, shard);
        }

        return -1;
    }

    private static ValueTask<ManagedQuicConnection> ConnectWithTimeout(
        IPEndPoint remote, TimeSpan handshakeTimeout, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            HandshakeTimeout = handshakeTimeout,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancellationToken);

    private static async Task SettleRead(Task<int> read)
    {
        try
        {
            await read;
        }
        catch (Exception exception) when (exception is QuicException or System.IO.IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static async Task SettleWrite(Task write)
    {
        try
        {
            await write;
        }
        catch (Exception exception) when (exception is QuicException or System.IO.IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static Task AssertDrainFaultCloses(Func<ManagedQuicListener, ManagedQuicConnection, ManagedQuicConnection, CancellationToken, Task> fault) =>
        WithOneThreadLoopDisabled(() => AssertDrainFaultClosesWithGateOff(fault));

    private static async Task AssertDrainFaultClosesWithGateOff(Func<ManagedQuicListener, ManagedQuicConnection, ManagedQuicConnection, CancellationToken, Task> fault)
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection secondClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;
        await fault(listener, firstServer, firstClient, cancel.Token);
        await WaitClosed(firstServer, cancel.Token);
        Assert.IsTrue(firstServer.SessionForTest.IsClosed, "the drain fault left the connection open");
        await PingAsync(secondClient, cancel.Token);
        Assert.IsFalse(secondServer.SessionForTest.IsClosed, "the other client closed after the drain fault");
        await AssertNewClientConnects(listener, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
    }

    private static Task AssertOpenDrainDisposedFaultCloses(int path) =>
        AssertDrainFaultCloses((listener, server, _, _) =>
        {
            listener.RunDrainFaultForTest(server, path, new ObjectDisposedException("drain"));
            return Task.CompletedTask;
        });

    private static Task AssertClosingDrainDisposedFaultEndsQuietly(int path) =>
        WithOneThreadLoopDisabled(() => AssertClosingDrainDisposedFaultEndsQuietlyWithGateOff(path));

    private static async Task AssertClosingDrainDisposedFaultEndsQuietlyWithGateOff(int path)
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection firstClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection secondClient = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;
        firstServer.SessionForTest.ForceClosingForTest = true;
        if (path == -1)
        {
            listener.StopDrainForTest(firstServer, new ObjectDisposedException("stop"));
        }
        else if (path == -2)
        {
            firstServer.SessionForTest.NextReleaseExceptionForTest = new ObjectDisposedException("release");
            listener.TryReleaseForTest(firstServer);
        }
        else
        {
            listener.RunDrainFaultForTest(firstServer, path, new ObjectDisposedException("drain"));
        }

        Assert.IsFalse(firstServer.SessionForTest.IsClosed, "a closing disposed drain fault closed the session as a fault");
        await PingAsync(secondClient, cancel.Token);
        Assert.IsFalse(secondServer.SessionForTest.IsClosed, "the other client closed after the quiet drain fault");
        await AssertNewClientConnects(listener, cancel.Token);
        await firstClient.CloseAsync(0, cancel.Token);
        await firstServer.CloseAsync(0, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
    }

    private sealed class FaultSink : EventListener
    {
        internal int Count;

        internal readonly System.Collections.Generic.List<string> Payloads = [];

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Titanium-Quic")
            {
                EnableEvents(eventSource, EventLevel.Error);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName != "ConnectionFault")
            {
                return;
            }

            Interlocked.Increment(ref Count);
            if (eventData.Payload is { Count: > 0 } && eventData.Payload[0] is string text)
            {
                Payloads.Add(text);
            }
        }
    }

    private static async Task WithOneThreadLoopDisabled(Func<Task> body)
    {
        int previous = H3OneThreadGate.DisableForTest();
        try
        {
            await body().ConfigureAwait(false);
        }
        finally
        {
            H3OneThreadGate.RestoreForTest(previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    private static async Task WaitSendFaultAsync(FaultOnceTransport transport, CancellationToken cancellationToken)
    {
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (transport.SendFaults == 0 && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(10, cancellationToken);
        }

        Assert.IsTrue(transport.SendFaults > 0, "the injected send fault was not used");
    }

    private static async Task<byte[]> ReceiveOneAsync(ManagedQuicConnection server, int length, CancellationToken cancellationToken)
    {
        await using ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        var buffer = new byte[length];
        int read = 0;
        while (read < length)
        {
            int count = await inbound.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                throw new System.IO.EndOfStreamException("The stream ended after " + read + " of " + length + " bytes.");
            }

            read += count;
        }

        return buffer;
    }

    [TestMethod]
    public async Task AnOpenDisposedReceiveFaultIsCountedAndTheListenerKeepsAccepting()
    {
        using X509Certificate2 certificate = Certificate();
        using var sink = new FaultSink();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var transport = new FaultingReceiveTransport(inner, 1, asynchronousFault: false);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await client.PingAsync(cancel.Token);
        Assert.IsTrue(server.HandshakeCompleted, "the open receive disposal stopped the listener");
        Assert.AreEqual(1, sink.Count, "the open receive disposal was not reported once");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task APollerFaultEndsTheShardAndFailsAWaitingAccept()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var fault = new UdpTransportFaultException(
            "The Darwin read poller retired this socket's read filter.",
            new InvalidOperationException("injected poller fault"));
        var transport = new FaultingReceiveTransport(inner, int.MaxValue, exception: fault);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        transport.ReleaseFaults();
        UdpTransportFaultException error = await Assert.ThrowsExactlyAsync<UdpTransportFaultException>(
            async () => await pending.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        Assert.AreEqual(fault.Message, error.Message, "the waiting accept did not report the poller fault");
        Assert.IsTrue(transport.ReceiveAsyncCalls <= 3, "the shard retried a poller fault: " + transport.ReceiveAsyncCalls + " calls");
    }

    [TestMethod]
    public async Task ConnectionResetsDoNotStopTheListener()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var transport = new FaultingReceiveTransport(inner, 50, socketError: SocketError.ConnectionReset, asynchronousFault: false);
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await client.PingAsync(cancel.Token);
        Assert.IsTrue(server.HandshakeCompleted, "the client did not connect after fifty connection resets");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task TenClosedClientsDoNotStopTheWindowsListener()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int port = listener.LocalEndPoint.Port;
        for (int i = 1; i <= 10; i++)
        {
            byte[] initial = ClientInitial(port, (byte)i);
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socket.SendTo(initial, listener.LocalEndPoint);
        }

        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await client.PingAsync(cancel.Token);
        Assert.IsTrue(server.HandshakeCompleted, "the listener did not accept after ten closed clients");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task UnknownSocketErrorsDoNotSpinAndKeepTimersRunning()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var transport = new FaultingReceiveTransport(inner, 0);
        await using ManagedQuicListener listener = ListenOver(transport, certificate, handshakeTimeout: TimeSpan.FromMilliseconds(500));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> timedOut = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        int callsBeforeInitial = transport.ReceiveAsyncCalls;
        using var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        raw.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        raw.SendTo(ClientInitial(listener.LocalEndPoint.Port, 99), listener.LocalEndPoint);
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (transport.ReceiveAsyncCalls <= callsBeforeInitial && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(transport.ReceiveAsyncCalls > callsBeforeInitial, "the initial datagram was not received");
        transport.ArmFaults(int.MaxValue, SocketError.TimedOut, asynchronousFault: false);
        int callsBeforeTrigger = transport.ReceiveAsyncCalls;
        raw.SendTo(new byte[] { 0x40 }, listener.LocalEndPoint);
        Task<ManagedQuicConnection> waiting = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (transport.ReceiveAsyncCalls <= callsBeforeTrigger && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(transport.ReceiveAsyncCalls > callsBeforeTrigger, "the unknown socket error was not reached");
        int callsStart = transport.ReceiveAsyncCalls;
        await Task.Delay(TimeSpan.FromSeconds(2), cancel.Token);
        int turns = transport.ReceiveAsyncCalls - callsStart;
        Assert.IsTrue(turns <= 80, "unknown socket errors spun the shard: " + turns + " turns in 2 s");
        Assert.IsFalse(waiting.IsCompleted, "the listener shard stopped accepting");
        QuicException timeout = await Assert.ThrowsExactlyAsync<QuicException>(async () => await timedOut.WaitAsync(TimeSpan.FromSeconds(1), cancel.Token));
        Assert.AreEqual(QuicError.ConnectionTimeout, timeout.QuicError, "the connection timer did not fire during the receive wait");
    }

    [TestMethod]
    public async Task AReceiveThatKeepsDisposingEndsTheShardAndFailsAWaitingAccept()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var transport = new FaultingReceiveTransport(inner, int.MaxValue, closed: true);
        using var sink = new FaultSink();
        await using ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> pending = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        transport.ReleaseFaults();
        ObjectDisposedException error = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await pending.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        Assert.AreEqual("receive", error.ObjectName, "the waiting accept did not fail with the receive cause");
        Assert.IsTrue(transport.ReceiveAsyncCalls <= 5, "the shard kept retrying after the receive kept failing: " + transport.ReceiveAsyncCalls + " calls");
        Assert.AreEqual(1, sink.Count, "the receive fault was not reported once");
    }

    [TestMethod]
    public async Task AReceiveThatDisposesOnceThenWorksLetsAClientConnect()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        listener.NextProcessingExceptionForTest = new ObjectDisposedException("processing");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await client.PingAsync(cancel.Token);
        Assert.IsTrue(server.HandshakeCompleted, "the client did not connect after one processing disposal");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task DisposingTheListenerWithAPendingReceiveAndWaitingAcceptEndsNormally()
    {
        using X509Certificate2 certificate = Certificate();
        using IUdpPacketTransport inner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var transport = new FaultingReceiveTransport(inner, int.MaxValue, closed: true);
        ManagedQuicListener listener = ListenOver(transport, certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> first = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        transport.ReleaseFaults();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await first.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        Task<ManagedQuicConnection> later = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Assert.IsTrue(later.IsFaulted, "an accept after the shard died did not fail at once");
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await later.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
        await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);

        using IUdpPacketTransport liveInner = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        var liveTransport = new FaultingReceiveTransport(liveInner, 0);
        ManagedQuicListener disposable = ListenOver(liveTransport, certificate);
        Task<ManagedQuicConnection> pending = disposable.AcceptConnectionAsync(cancel.Token).AsTask();
        await disposable.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8), cancel.Token);
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(8), cancel.Token));
    }

    private static async Task DrainReadyAsync(ManagedQuicListener listener)
    {
        using var drain = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try
        {
            ManagedQuicConnection leftover = await listener.AcceptConnectionAsync(drain.Token);
            await leftover.DisposeAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (QuicException)
        {
        }
    }

    private static async Task AssertNewClientTransfers(ManagedQuicListener listener, CancellationToken cancellationToken)
    {
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancellationToken);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        var payload = new byte[1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 13) + 5);
        }

        await using ManagedQuicStream stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        Task<byte[]> received = ReceiveOneAsync(server, payload.Length, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.CompleteWritesAsync(cancellationToken);
        byte[] actual = await received.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        CollectionAssert.AreEqual(payload, actual, "a later client could not transfer data through the listener");
        Assert.IsTrue(server.HandshakeCompleted, "a later client could not use the listener");
        Assert.IsFalse(server.SessionForTest.IsClosed, "a later client could not use the listener");
        await client.CloseAsync(0, cancellationToken);
        await server.CloseAsync(0, cancellationToken);
    }

    private static async Task AssertNewClientConnects(ManagedQuicListener listener, CancellationToken cancellationToken)
    {
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, cancellationToken);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        await client.PingAsync(cancellationToken);
        Assert.IsTrue(server.HandshakeCompleted, "a later client could not use the listener");
        Assert.IsFalse(server.SessionForTest.IsClosed, "a later client could not use the listener");
        await client.CloseAsync(0, cancellationToken);
        await server.CloseAsync(0, cancellationToken);
    }

    private static async Task PingAsync(ManagedQuicConnection client, CancellationToken cancellationToken)
    {
        try
        {
            await client.PingAsync(cancellationToken);
        }
        catch (QuicException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WaitClosed(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        while (!server.SessionForTest.IsClosed && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    private static async Task WaitClosedWithin(ManagedQuicConnection connection, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + timeout;
        while (!connection.SessionForTest.IsClosed && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    private static void WakeReceive(IPEndPoint endpoint)
    {
        using var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        raw.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        raw.SendTo(new byte[] { 0x40 }, endpoint);
    }

    private static void WakeBoth(IPEndPoint endpointA, IPEndPoint endpointB)
    {
        WakeReceive(endpointA);
        WakeReceive(endpointB);
    }

    private static async Task ConnectQuietly(IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await using ManagedQuicConnection client = await Connect(remote, cancellationToken);
            await client.CloseAsync(0, cancellationToken);
        }
        catch (QuicException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static ManagedQuicListener ListenSingle(X509Certificate2 certificate)
    {
        IUdpPacketTransport transport = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        return ListenOver(transport, certificate);
    }

    private static ManagedQuicListener ListenOver(IUdpPacketTransport transport, X509Certificate2 certificate, TimeSpan? handshakeTimeout = null) =>
        ListenOver([transport], certificate, handshakeTimeout);

    private static ManagedQuicListener ListenOver(IUdpPacketTransport[] transports, X509Certificate2 certificate, TimeSpan? handshakeTimeout = null) =>
        ManagedQuicListener.CreateForTest(
            transports,
            (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
            handshakeTimeout ?? TimeSpan.FromSeconds(5));

    private static byte[] ClientInitial(int port, byte seed)
    {
        using var core = new QuicConnectionCore();
        byte[] clientId = [seed, 1, 2, 3, 4, 5, 6, 7];
        byte[] serverId = [seed, 8, 9, 10, 11, 12, 13, 14];
        var path = new PathInfo(IPAddress.Loopback.GetAddressBytes(), 50000, IPAddress.Loopback.GetAddressBytes(), port);
        core.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId));
        byte[] buffer = new byte[16384];
        int count = core.PollTransmit(DateTimeOffset.UtcNow, buffer, out _);
        Assert.IsTrue(count > 0, "no client Initial was produced");
        return buffer[..count];
    }

    private sealed class FaultingReceiveTransport : IUdpPacketTransport
    {
        private readonly IUdpPacketTransport _inner;

        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _faultsRemaining;

        private int _receiveCalls;

        private SocketError? _socketError;

        private Exception? _exception;

        private bool _asynchronousFault;

        private readonly bool _closed;

        private int _stallSends;

        private int _disposed;

        private Exception? _sendError;

        private readonly TaskCompletionSource _sendStalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _sendRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _sendEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal FaultingReceiveTransport(
            IUdpPacketTransport inner,
            int faults,
            SocketError? socketError = null,
            bool asynchronousFault = true,
            Exception? exception = null,
            bool closed = false)
        {
            _inner = inner;
            _faultsRemaining = faults;
            _socketError = socketError;
            _asynchronousFault = asynchronousFault;
            _exception = exception;
            _closed = closed;
        }

        internal int ReceiveAsyncCalls => Volatile.Read(ref _receiveCalls);

        internal bool Disposed => Volatile.Read(ref _disposed) != 0;

        internal Task SendStalled => _sendStalled.Task;

        internal Task SendEnded => _sendEnded.Task;

        internal Exception? SendError => Volatile.Read(ref _sendError);

        internal void StallSends() => Volatile.Write(ref _stallSends, 1);

        public IPEndPoint LocalEndpoint => _inner.LocalEndpoint;

        public int MaximumDatagramSize => _inner.MaximumDatagramSize;

        public bool DatagramPending => _inner.DatagramPending;

        public bool IsClosed => _closed || _inner.IsClosed;

        public int ReceiveBufferBytes => _inner.ReceiveBufferBytes;

        public int SendBufferBytes => _inner.SendBufferBytes;

        internal void ReleaseFaults() => _gate.TrySetResult();

        internal void ArmFaults(int faults, SocketError socketError, bool asynchronousFault)
        {
            _socketError = socketError;
            _asynchronousFault = asynchronousFault;
            Interlocked.Exchange(ref _faultsRemaining, faults);
        }

        internal void ArmException(int faults, Exception exception, bool asynchronousFault = true)
        {
            _exception = exception;
            _socketError = null;
            _asynchronousFault = asynchronousFault;
            Interlocked.Exchange(ref _faultsRemaining, faults);
        }

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            Volatile.Read(ref _stallSends) != 0
                ? StallSendAsync(datagram.Length)
                : _inner.SendAsync(datagram, destination, cancellationToken);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            Volatile.Read(ref _stallSends) != 0
                ? StallSendAsync(datagrams.Length)
                : _inner.SendBatchAsync(datagrams, destination, cancellationToken);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _receiveCalls);
            if (Interlocked.Decrement(ref _faultsRemaining) >= 0)
            {
                Exception error = _exception ?? (_socketError is { } code
                    ? new SocketException((int)code)
                    : new ObjectDisposedException("receive"));
                if (_asynchronousFault)
                {
                    return FaultAsync(error);
                }

                throw error;
            }

            return _inner.ReceiveAsync(buffer, cancellationToken);
        }

        public int ReceiveQueued(int limit) => _inner.ReceiveQueued(limit);

        public void ReleaseQueued() => _inner.ReleaseQueued();

        public ReadOnlySpan<byte> QueuedDatagram(int index) => _inner.QueuedDatagram(index);

        public IPEndPoint QueuedRemote(int index) => _inner.QueuedRemote(index);

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            _sendRelease.TrySetException(new ObjectDisposedException(nameof(FaultingReceiveTransport)));
            _inner.Dispose();
        }

        private async ValueTask<int> StallSendAsync(int count)
        {
            _sendStalled.TrySetResult();
            try
            {
                await _sendRelease.Task.ConfigureAwait(false);
                return count;
            }
            catch (Exception error)
            {
                Volatile.Write(ref _sendError, error);
                throw;
            }
            finally
            {
                _sendEnded.TrySetResult();
            }
        }

        private async ValueTask<UdpReceived> FaultAsync(Exception error)
        {
            await _gate.Task.ConfigureAwait(false);
            await Task.Yield();
            throw error;
        }
    }

    private static ValueTask<ManagedQuicListener> Listen(X509Certificate2 certificate) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

    private static async Task<(ManagedQuicConnection Connection, StallSendUntilReceiveTransport Transport)> ConnectWithStallTransport(
        IPEndPoint remote,
        CancellationToken cancellationToken)
    {
        IPEndPoint local = new(IPAddress.Loopback, 0);
        IUdpPacketTransport inner = UdpTransports.Open(local, 4 * 1024 * 1024, useIoUring: false, 512 * 1024);
        if (inner is UdpSocketTransport socketTransport)
        {
            socketTransport.EnableReceiveOffload();
        }

        var transport = new StallSendUntilReceiveTransport(inner);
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

    private sealed class StallSendUntilReceiveTransport : IUdpPacketTransport, IBatchReceiveUdpTransport
    {
        private readonly IUdpPacketTransport _inner;

        private readonly IBatchReceiveUdpTransport? _batch;

        private readonly TaskCompletionSource _sendStalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _sendRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _stall;

        private int _receiveCalls;

        private int _failNextSend;

        private int _failNextSendMinCount = 1;

        private int _sendFaults;

        internal StallSendUntilReceiveTransport(IUdpPacketTransport inner)
        {
            _inner = inner;
            _batch = inner as IBatchReceiveUdpTransport;
        }

        internal Task SendStalled => _sendStalled.Task;

        internal int ReceiveCalls => Volatile.Read(ref _receiveCalls);

        internal int SendFaults => Volatile.Read(ref _sendFaults);

        internal void FailNextSend(int minimumDatagrams = 1)
        {
            Volatile.Write(ref _failNextSendMinCount, minimumDatagrams);
            Volatile.Write(ref _failNextSend, 1);
        }

        public IPEndPoint LocalEndpoint => _inner.LocalEndpoint;

        public int MaximumDatagramSize => _inner.MaximumDatagramSize;

        public bool DatagramPending => _inner.DatagramPending;

        public bool IsClosed => _inner.IsClosed;

        public int ReceiveBufferBytes => _inner.ReceiveBufferBytes;

        public int SendBufferBytes => _inner.SendBufferBytes;

        public bool HasBufferedDatagrams => _batch?.HasBufferedDatagrams ?? false;

        internal void StallSendsUntilReceive() => Volatile.Write(ref _stall, 1);

        internal void ReleaseSends() => _sendRelease.TrySetResult();

        public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            ThrowIfArmed(1);
            await HoldSendAsync(cancellationToken).ConfigureAwait(false);
            return await _inner.SendAsync(datagram, destination, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            ThrowIfArmed(datagrams.Length);
            await HoldSendAsync(cancellationToken).ConfigureAwait(false);
            return await _inner.SendBatchAsync(datagrams, destination, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            UdpReceived received = await _inner.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _receiveCalls);
            return received;
        }

        public int ReceiveQueued(int limit)
        {
            int queued = _inner.ReceiveQueued(limit);
            if (queued > 0)
            {
                Interlocked.Add(ref _receiveCalls, queued);
            }

            return queued;
        }

        public void ReleaseQueued() => _inner.ReleaseQueued();

        public ReadOnlySpan<byte> QueuedDatagram(int index) => _inner.QueuedDatagram(index);

        public IPEndPoint QueuedRemote(int index) => _inner.QueuedRemote(index);

        public void Dispose()
        {
            _sendRelease.TrySetResult();
            _inner.Dispose();
        }

        private void ThrowIfArmed(int count)
        {
            if (count >= Volatile.Read(ref _failNextSendMinCount)
                && Interlocked.Exchange(ref _failNextSend, 0) != 0)
            {
                Interlocked.Increment(ref _sendFaults);
                throw new SocketException((int)SocketError.NetworkUnreachable);
            }
        }

        private async ValueTask HoldSendAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _stall) == 0)
            {
                return;
            }

            _sendStalled.TrySetResult();
            await _sendRelease.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(ManagedQuicConnection Connection, FaultOnceTransport Transport)> ConnectWithFaultTransport(
        IPEndPoint remote,
        CancellationToken cancellationToken)
    {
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

    private static ValueTask<ManagedQuicConnection> Connect(IPEndPoint remote, CancellationToken cancellationToken) =>
        Connect(remote, TimeSpan.Zero, cancellationToken);

    private static ValueTask<ManagedQuicConnection> Connect(IPEndPoint remote, TimeSpan idleTimeout, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            IdleTimeout = idleTimeout,
            HandshakeTimeout = TimeSpan.FromSeconds(15),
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
}
