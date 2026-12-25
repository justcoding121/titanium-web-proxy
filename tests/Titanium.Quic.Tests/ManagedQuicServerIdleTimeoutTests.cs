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
public sealed class ManagedQuicServerIdleTimeoutTests
{
    // RFC 9000 section 10.1 raises a short idle timeout to three probe timeouts. After the handshake
    // that floor is about 3 seconds on this stack, so the values below sit above it.
    private static readonly TimeSpan ShortIdle = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan LongIdle = TimeSpan.FromSeconds(8);

    [TestMethod]
    public async Task ASilentClientThatAnnouncesNoIdleTimeoutIsClosed()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, ShortIdle);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.AreNotEqual(0L, server.SessionForTest.NextTimeoutTicksFast(), "the server published no idle deadline after the handshake");
        await AssertClosedWithin(server, TimeSpan.FromSeconds(12), "a silent client that announced no idle timeout stayed open");
        _ = client;
    }

    [TestMethod]
    public async Task TrafficKeepsTheConnectionOpenPastTheIdleTimeout()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, ShortIdle);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        DateTimeOffset until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTimeOffset.UtcNow < until)
        {
            await client.PingAsync(cancel.Token);
            await Task.Delay(TimeSpan.FromSeconds(1), cancel.Token);
        }

        Assert.IsFalse(server.SessionForTest.IsClosed, "a connection with traffic closed at the idle timeout");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task TheSmallerOfTheTwoIdleTimeoutsWins()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, ShortIdle);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, LongIdle, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        await Task.Delay(TimeSpan.FromSeconds(6), cancel.Token);
        Assert.IsTrue(server.SessionForTest.IsClosed, "the connection used the longer idle timeout");
        _ = client;
    }

    [TestMethod]
    public async Task AZeroIdleTimeoutLeavesTheConnectionOpen()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.Zero);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        await Task.Delay(TimeSpan.FromSeconds(6), cancel.Token);
        Assert.IsFalse(server.SessionForTest.IsClosed, "a zero idle timeout closed the connection");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AnIdleClosedConnectionLeavesTheListener()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, ShortIdle);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        ManagedQuicConnection server = await accepted;
        await AssertClosedWithin(server, TimeSpan.FromSeconds(12), "the idle connection stayed open");
        await server.DisposeAsync();
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (listener.ConnectionCountForTest != 0 && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(50, cancel.Token);
        }

        Assert.AreEqual(0, listener.ConnectionCountForTest, "the idle-closed connection stayed in the listener");
        _ = client;
    }

    [TestMethod]
    public async Task ANegativeIdleTimeoutIsRejected()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                IdleTimeout = TimeSpan.FromMilliseconds(-2),
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task connect = ConnectQuietly(listener.LocalEndPoint, cancel.Token);
        QuicException error = await Assert.ThrowsExactlyAsync<QuicException>(async () => await accepted);
        Assert.AreEqual(QuicError.CallbackError, error.QuicError);
        await connect;
    }

    [TestMethod]
    public async Task AnInfiniteServerIdleTimeoutLeavesTheConnectionOpen()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, Timeout.InfiniteTimeSpan);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.IsFalse(server.SessionForTest.IsClosed, "Timeout.InfiniteTimeSpan closed the server connection");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AnInfiniteClientIdleTimeoutConnects()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.Zero);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, Timeout.InfiniteTimeSpan, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.IsFalse(client.SessionForTest.IsClosed, "Timeout.InfiniteTimeSpan closed the client connection");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AMaxValueServerIdleTimeoutDoesNotThrow()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.MaxValue);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.IsFalse(server.SessionForTest.IsClosed, "TimeSpan.MaxValue closed the connection during the handshake");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task ASubMillisecondServerIdleTimeoutIsAccepted()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromMilliseconds(0.5));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await Connect(listener.LocalEndPoint, TimeSpan.Zero, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.IsFalse(server.SessionForTest.IsClosed, "a 0.5 ms idle timeout closed the connection during the handshake");
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    private static async Task AssertClosedWithin(ManagedQuicConnection server, TimeSpan budget, string message)
    {
        DateTimeOffset giveUp = DateTimeOffset.UtcNow + budget;
        while (!server.SessionForTest.IsClosed && DateTimeOffset.UtcNow < giveUp)
        {
            await Task.Delay(50);
        }

        Assert.IsTrue(server.SessionForTest.IsClosed, message);
    }

    private static async Task ConnectQuietly(IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await using ManagedQuicConnection client = await Connect(remote, TimeSpan.Zero, cancellationToken);
            await client.CloseAsync(0, cancellationToken);
        }
        catch (QuicException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static ValueTask<ManagedQuicListener> Listen(X509Certificate2 certificate, TimeSpan idle) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                IdleTimeout = idle,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

    private static ValueTask<ManagedQuicConnection> Connect(IPEndPoint remote, TimeSpan idle, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            IdleTimeout = idle,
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
