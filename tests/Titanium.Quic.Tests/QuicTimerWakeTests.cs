#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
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
/// A receive loop that is already waiting must still send a loss probe when a write on another thread arms a deadline
/// and the peer answers nothing. Holding the peer's datagram handler is the existing stall seam: the packet arrives,
/// the acknowledgement never leaves, and the writer sees silence.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicTimerWakeTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task AServerProbeLeavesWhenAWriteArmsADeadlineTheLoopIsNotWaitingFor()
    {
        await ProbeAfterSilentWrite(writerIsServer: true, idle: TimeSpan.Zero);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AClientProbeLeavesWhenAWriteArmsADeadlineTheLoopIsNotWaitingFor()
    {
        await ProbeAfterSilentWrite(writerIsServer: false, idle: TimeSpan.Zero);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AServerProbeLeavesWhenAnEarlierDeadlineIsArmedDuringALaterWait()
    {
        await ProbeAfterSilentWrite(writerIsServer: true, idle: TimeSpan.FromSeconds(30));
    }

    private static async Task ProbeAfterSilentWrite(bool writerIsServer, TimeSpan idle)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (await TryProbeAfterSilentWrite(writerIsServer, idle))
            {
                return;
            }
        }

        throw new AssertFailedException("The receive loop woke before the probe on every attempt, so the parked wait was not tested.");
    }

    private static async Task<bool> TryProbeAfterSilentWrite(bool writerIsServer, TimeSpan idle)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        var listened = ListenWithTransport(certificate);
        await using ManagedQuicListener listener = listened.Listener;
        FaultOnceTransport listenerTransport = listened.Transport;
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        var connected = await ConnectWithTransport(listener, idle, cancel.Token);
        await using ManagedQuicConnection client = connected.Connection;
        await using ManagedQuicConnection server = await accepted;

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(one, cancel.Token));

        QuicConnectionSession writer = writerIsServer ? server.SessionForTest : client.SessionForTest;
        QuicConnectionSession peer = writerIsServer ? client.SessionForTest : server.SessionForTest;
        FaultOnceTransport writerTransport = writerIsServer ? listenerTransport : connected.Transport;
        IPEndPoint writerDestination = writerIsServer ? client.LocalEndPoint : listener.LocalEndPoint;
        await WaitUntilQuiet(writer, idle, cancel.Token);
        int expectWait = idle <= TimeSpan.Zero ? 1 : 2;
        await WaitUntilParked(listener, writer, writerIsServer, expectWait, idle <= TimeSpan.Zero, cancel.Token);

        var hold = new SemaphoreSlim(0, 1);
        peer.HoldForTest = hold;
        try
        {
            ManagedQuicStream writerStream = writerIsServer ? inbound : outbound;
            int sentBeforeWrite = writerTransport.DatagramsSentTo(writerDestination);
            await writerStream.WriteAsync(new byte[] { 2 }, cancel.Token);
            DateTimeOffset writeLimit = DateTimeOffset.UtcNow.AddSeconds(2);
            DateTimeOffset? next = writer.NextTimeout();
            while ((writerTransport.DatagramsSentTo(writerDestination) <= sentBeforeWrite
                    || next is not DateTimeOffset armed
                    || armed >= DateTimeOffset.UtcNow.AddSeconds(10))
                && DateTimeOffset.UtcNow < writeLimit)
            {
                await Task.Delay(20, cancel.Token);
                next = writer.NextTimeout();
            }

            DateTimeOffset due = next ?? throw new AssertFailedException("The write did not arm a deadline.");
            if (idle > TimeSpan.Zero)
            {
                Assert.IsTrue(due < DateTimeOffset.UtcNow.AddSeconds(10), "the armed deadline must be earlier than the idle wait the loop already started");
            }

            int sent = writerTransport.DatagramsSentTo(writerDestination);
            Assert.IsTrue(sent > sentBeforeWrite, "the written datagram must leave before the probe is counted; before=" + sentBeforeWrite + " sent=" + sent);
            DateTimeOffset limit = due + TimeSpan.FromSeconds(2);
            if (limit > DateTimeOffset.UtcNow.AddSeconds(8))
            {
                limit = DateTimeOffset.UtcNow.AddSeconds(8);
            }

            bool woke = false;
            while (writerTransport.DatagramsSentTo(writerDestination) <= sent && DateTimeOffset.UtcNow < limit)
            {
                int wait = writerIsServer ? listener.ReceiveWaitForTest : writer.ReceiveWaitForTest;
                if (wait == 0)
                {
                    woke = true;
                }

                await Task.Delay(20, cancel.Token);
            }

            if (writerTransport.DatagramsSentTo(writerDestination) > sent)
            {
                return true;
            }

            if (woke)
            {
                return false;
            }

            Assert.Fail(
                "the loss probe must leave about when it is due; sent=" + writerTransport.DatagramsSentTo(writerDestination)
                + " before=" + sent
                + " due=" + due.ToString("o")
                + " next=" + (writer.NextTimeout()?.ToString("o") ?? "none"));
            return false;
        }
        finally
        {
            peer.HoldForTest = null;
            hold.Release();
            hold.Dispose();
        }
    }

    private static async Task WaitUntilQuiet(QuicConnectionSession session, TimeSpan idle, CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < limit)
        {
            DateTimeOffset? next = session.NextTimeout();
            if (idle <= TimeSpan.Zero)
            {
                if (next is null)
                {
                    return;
                }
            }
            else if (next is DateTimeOffset due && due > DateTimeOffset.UtcNow.AddSeconds(10))
            {
                return;
            }

            await Task.Delay(20, cancellationToken);
        }

        throw new AssertFailedException(
            "The connection did not go quiet before the write. next="
            + (session.NextTimeout()?.ToString("o") ?? "none")
            + " idle=" + idle);
    }

    private static async Task WaitUntilParked(
        ManagedQuicListener listener,
        QuicConnectionSession writer,
        bool writerIsServer,
        int expectWait,
        bool expectNoDeadline,
        CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < limit)
        {
            int wait = writerIsServer ? listener.ReceiveWaitForTest : writer.ReceiveWaitForTest;
            if (expectNoDeadline)
            {
                // A wait armed for an earlier deadline keeps reporting 2 until it is consumed, even after the
                // session has no real deadline left. Any parked wait with no armed deadline is the state under test.
                if (wait != 0 && writer.NextTimeout() is null)
                {
                    return;
                }
            }
            else if (wait == expectWait)
            {
                return;
            }

            await Task.Delay(10, cancellationToken);
        }

        throw new AssertFailedException(
            "The receive loop was not parked before the write. wait="
            + (writerIsServer ? listener.ReceiveWaitForTest : writer.ReceiveWaitForTest)
            + " expect=" + expectWait
            + " next=" + (writer.NextTimeout()?.ToString("o") ?? "none"));
    }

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
            (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
            TimeSpan.FromSeconds(10));
        return (listener, transport);
    }

    private static async Task<(ManagedQuicConnection Connection, FaultOnceTransport Transport)> ConnectWithTransport(
        ManagedQuicListener listener,
        TimeSpan idle,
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
            ulong idleMs = idle <= TimeSpan.Zero ? 0UL : (ulong)idle.TotalMilliseconds;
            byte[] localId = QuicConnectionSession.NewConnectionId();
            core.StartClient(QuicConnectionSession.PathOf(transport.LocalEndpoint, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId, new QuicConnectionSession.TransportParameterOptions(16, 16, idleMs, 0)), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = QuicConnectionSession.ProtocolNames(null) });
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
