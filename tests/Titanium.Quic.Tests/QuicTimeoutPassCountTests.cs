#pragma warning disable CA1416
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

[TestClass]
[DoNotParallelize]
public sealed class QuicTimeoutPassCountTests
{
    [TestMethod]
    [Timeout(600000)]
    [TestCategory("Perf")]
    public async Task CountTimeoutPassesWithIdleAndActiveConnections()
    {
        await Count(1000, active: false, seconds: 2);
        await Count(128, active: true, seconds: 2);
    }

    private static async Task Count(int connections, bool active, int seconds)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(480));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;

        var clients = new ManagedQuicConnection[connections];
        var servers = new ManagedQuicConnection[connections];
        for (int i = 0; i < connections; i++)
        {
            (clients[i], servers[i]) = await ConnectPair(listener, cancel.Token);
        }

        using var loadCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task[]? work = null;
        if (active)
        {
            work = new Task[connections];
            for (int i = 0; i < connections; i++)
            {
                int index = i;
                work[index] = Pump(clients[index], servers[index], loadCancel.Token);
            }
        }

        long passes0 = listener.TimeoutPassesForTest;
        long empty0 = listener.TimeoutPassesNothingDueForTest;
        long wake0 = listener.WakeTimeoutPassesForTest;
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancel.Token);
        long passes = listener.TimeoutPassesForTest - passes0;
        long empty = listener.TimeoutPassesNothingDueForTest - empty0;
        long wake = listener.WakeTimeoutPassesForTest - wake0;
        loadCancel.Cancel();
        if (work is not null)
        {
            try
            {
                await Task.WhenAll(work);
            }
            catch (OperationCanceledException)
            {
            }
        }
        Console.WriteLine(
            "R5 connections=" + connections
            + " active=" + active
            + " seconds=" + seconds
            + " passes=" + passes
            + " nothingDue=" + empty
            + " wakePasses=" + wake
            + " passesPerSec=" + (passes / (double)seconds).ToString("0.00"));

        for (int i = 0; i < connections; i++)
        {
            await clients[i].DisposeAsync();
            await servers[i].DisposeAsync();
        }
    }

    private static async Task Pump(ManagedQuicConnection client, ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        byte[] one = new byte[1];
        while (!cancellationToken.IsCancellationRequested)
        {
            ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            await outbound.WriteAsync(new byte[] { 1 }, cancellationToken);
            ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
            Assert.AreEqual(1, await inbound.ReadAsync(one, cancellationToken));
            await inbound.WriteAsync(new byte[] { 2 }, cancellationToken);
            Assert.AreEqual(1, await outbound.ReadAsync(one, cancellationToken));
            await outbound.DisposeAsync();
            await inbound.DisposeAsync();
        }
    }

    private static async Task<(ManagedQuicConnection Client, ManagedQuicConnection Server)> ConnectPair(
        ManagedQuicListener listener,
        CancellationToken cancellationToken)
    {
        QuicException? last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
            try
            {
                ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
                {
                    RemoteEndPoint = listener.LocalEndPoint,
                    ClientAuthenticationOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost",
                        RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                    },
                }, cancellationToken);
                return (client, await accepted);
            }
            catch (QuicException exception) when (exception.Message.Contains("handshake timed out", StringComparison.OrdinalIgnoreCase))
            {
                last = exception;
                try
                {
                    await accepted;
                }
                catch (Exception)
                {
                }
            }
        }

        throw last ?? new QuicException(QuicError.InternalError, null, "handshake timed out");
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
