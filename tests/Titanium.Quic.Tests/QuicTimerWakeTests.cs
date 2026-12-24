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
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancel.Token);
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            IdleTimeout = idle,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(one, cancel.Token));

        QuicConnectionSession writer = writerIsServer ? server.SessionForTest : client.SessionForTest;
        QuicConnectionSession peer = writerIsServer ? client.SessionForTest : server.SessionForTest;
        await WaitUntilQuiet(writer, idle, cancel.Token);
        int expectWait = idle <= TimeSpan.Zero ? 1 : 2;
        await WaitUntilParked(listener, writer, writerIsServer, expectWait, cancel.Token);

        var hold = new SemaphoreSlim(0, 1);
        peer.HoldForTest = hold;
        try
        {
            ManagedQuicStream writerStream = writerIsServer ? inbound : outbound;
            await writerStream.WriteAsync(new byte[] { 2 }, cancel.Token);
            DateTimeOffset due = writer.NextTimeout() ?? throw new AssertFailedException("The write did not arm a deadline.");
            if (idle > TimeSpan.Zero)
            {
                Assert.IsTrue(due < DateTimeOffset.UtcNow.AddSeconds(10), "the armed deadline must be earlier than the idle wait the loop already started");
            }

            int sent = writer.DatagramsSentForTest;
            DateTimeOffset limit = due + TimeSpan.FromSeconds(2);
            if (limit > DateTimeOffset.UtcNow.AddSeconds(8))
            {
                limit = DateTimeOffset.UtcNow.AddSeconds(8);
            }

            bool woke = false;
            while (writer.DatagramsSentForTest <= sent && DateTimeOffset.UtcNow < limit)
            {
                int wait = writerIsServer ? listener.ReceiveWaitForTest : writer.ReceiveWaitForTest;
                if (wait == 0)
                {
                    woke = true;
                }

                await Task.Delay(20, cancel.Token);
            }

            if (writer.DatagramsSentForTest > sent)
            {
                return true;
            }

            if (woke)
            {
                return false;
            }

            Assert.Fail(
                "the loss probe must leave about when it is due; sent=" + writer.DatagramsSentForTest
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
        CancellationToken cancellationToken)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < limit)
        {
            int wait = writerIsServer ? listener.ReceiveWaitForTest : writer.ReceiveWaitForTest;
            if (wait == expectWait)
            {
                return;
            }

            await Task.Delay(10, cancellationToken);
        }

        throw new AssertFailedException(
            "The receive loop was not parked before the write. wait="
            + (writerIsServer ? listener.ReceiveWaitForTest : writer.ReceiveWaitForTest)
            + " expect=" + expectWait);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
