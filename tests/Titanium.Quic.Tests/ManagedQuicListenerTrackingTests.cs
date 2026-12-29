#pragma warning disable CA1416 // The test names the BCL error type. It does not open a platform listener.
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
public sealed class ManagedQuicListenerTrackingTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task ClosedAndAbortedConnectionsLeaveTheListenerMap()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = TimeSpan.FromMilliseconds(500),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task accept = AcceptLoop(listener, stop.Token);
        try
        {
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    await Exchange(listener.LocalEndPoint, cancel.Token);
                    await Abort(listener.LocalEndPoint, cancel.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or QuicException or ObjectDisposedException)
                {
                }

                await CancelledHandshake(listener.LocalEndPoint, cancel.Token);
            }

            await WaitEmpty(listener, TimeSpan.FromSeconds(4), cancel.Token);
            Assert.AreEqual(0, listener.ConnectionCountForTest, "closed and aborted connections stayed in the listener map");
        }
        finally
        {
            stop.Cancel();
            try
            {
                await accept;
            }
            catch (Exception ex) when (ex is OperationCanceledException or QuicException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task WaitEmpty(ManagedQuicListener listener, TimeSpan timeout, CancellationToken token)
    {
        DateTime giveUp = DateTime.UtcNow + timeout;
        while (listener.ConnectionCountForTest != 0 && DateTime.UtcNow < giveUp)
        {
            await Task.Delay(20, token);
        }
    }

    private static async Task AcceptLoop(ManagedQuicListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                ManagedQuicConnection connection;
                try
                {
                    connection = await listener.AcceptConnectionAsync(token);
                }
                catch (QuicException)
                {
                    continue;
                }

                _ = DisposeAsync(connection);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }
    }

    private static async Task DisposeAsync(ManagedQuicConnection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }
    }

    private static async Task Exchange(IPEndPoint remote, CancellationToken token)
    {
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(Client(remote), token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await outbound.WriteAsync(new byte[] { 7, 8, 9, 10 }, token);
        await client.CloseAsync(0, token);
    }

    private static async Task Abort(IPEndPoint remote, CancellationToken token)
    {
        ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(Client(remote), token);
        try
        {
            await client.CloseAsync(1, token);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    private static async Task CancelledHandshake(IPEndPoint remote, CancellationToken token)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        ValueTask<ManagedQuicConnection> connecting = ManagedQuicConnection.ConnectAsync(Client(remote), handshake.Token);
        handshake.Cancel();
        try
        {
            ManagedQuicConnection client = await connecting;
            await client.DisposeAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }
    }

    private static ManagedQuicClientConnectionOptions Client(IPEndPoint remote) => new()
    {
        RemoteEndPoint = remote,
        HandshakeTimeout = TimeSpan.FromSeconds(5),
        ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
    };

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
