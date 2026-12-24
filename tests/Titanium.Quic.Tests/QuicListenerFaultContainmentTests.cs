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
    public async Task AFaultedReceiveLoopFailsAPendingAccept()
    {
        using X509Certificate2 certificate = Certificate();
        ManagedQuicListener listener = await Listen(certificate);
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
    }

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
        Assert.IsTrue(firstServer.SessionForTest.IsClosed, "the timeout fault left the connection open");
        await PingAsync(secondClient, cancel.Token);
        Assert.IsFalse(secondServer.SessionForTest.IsClosed, "the other client closed after the timeout fault");
        await AssertNewClientConnects(listener, cancel.Token);
        await secondClient.CloseAsync(0, cancel.Token);
        await secondServer.CloseAsync(0, cancel.Token);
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

    private static ValueTask<ManagedQuicListener> Listen(X509Certificate2 certificate) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

    private static ValueTask<ManagedQuicConnection> Connect(IPEndPoint remote, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            HandshakeTimeout = TimeSpan.FromSeconds(5),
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
