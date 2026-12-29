using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicIdleCompletionTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(10);

    [TestMethod]
    public void TheServerCertificateCallbackHandshakeResetsAnEarlierIdleDeadline()
    {
        using X509Certificate2 certificate = Certificate();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] serverId = QuicConnectionSession.NewConnectionId();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        bool callbackRan = false;
        client.UseServerCertificateValidation((_, _, _, _) =>
        {
            callbackRan = true;
            return true;
        });
        client.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost" });
        server.StartServer(serverId, certificate, QuicConnectionSession.Parameters(client: false, serverId));
        client.ObserveTime(Now);
        client.SetLocalIdleTimeout((ulong)Idle.TotalMilliseconds);

        DateTimeOffset completeAt = Now + TimeSpan.FromHours(1);
        Pump(client, server, completeAt);

        Assert.IsTrue(callbackRan, "the server certificate callback was not used");
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsFalse(client.HandleTimeout(completeAt + TimeSpan.FromSeconds(1)) && client.IdleTimedOut, "the earlier idle deadline closed the connection after completion");
        Assert.IsTrue(client.HandleTimeout(completeAt + Idle) && client.IdleTimedOut);
    }

    [TestMethod]
    public void CompleteHelloCompletionResetsAnEarlierIdleDeadline()
    {
        using X509Certificate2 certificate = Certificate();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] serverId = QuicConnectionSession.NewConnectionId();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost" });
        server.StartServer(serverId, certificate: null, QuicConnectionSession.Parameters(client: false, serverId));
        server.ObserveTime(Now);
        server.SetLocalIdleTimeout((ulong)Idle.TotalMilliseconds);

        byte[] buffer = new byte[16384];
        DateTimeOffset helloAt = Now + TimeSpan.FromHours(1);
        int count = client.PollTransmit(helloAt, buffer, out PathInfo sent);
        server.HandleDatagram(helloAt, buffer.AsSpan(0, count), sent);
        Assert.IsTrue(server.PendingHello);

        server.ObserveTime(helloAt);
        Assert.IsTrue(server.CompleteHello(certificate));

        DateTimeOffset completeAt = helloAt + TimeSpan.FromMinutes(1);
        Pump(client, server, completeAt);

        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
        Assert.IsFalse(server.HandleTimeout(completeAt + TimeSpan.FromSeconds(1)) && server.IdleTimedOut, "the earlier idle deadline closed the connection after completion");
        Assert.IsTrue(server.HandleTimeout(completeAt + Idle) && server.IdleTimedOut);
    }

    [TestMethod]
    public void AnUnprocessedDatagramDoesNotExtendTheIdleDeadline()
    {
        using X509Certificate2 certificate = Certificate();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] serverId = QuicConnectionSession.NewConnectionId();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId, new QuicConnectionSession.TransportParameterOptions(idleTimeoutMs: (ulong)Idle.TotalMilliseconds)), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost" });
        server.StartServer(serverId, certificate, QuicConnectionSession.Parameters(client: false, serverId));
        byte[] buffer = new byte[16384];
        byte[]? serverDatagram = null;
        PathInfo serverPath = default;
        for (int i = 0; i < 80; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo clientPath);
            if (count > 0)
            {
                server.HandleDatagram(Now, buffer.AsSpan(0, count), clientPath);
            }

            count = server.PollTransmit(Now, buffer, out serverPath);
            if (count > 0)
            {
                serverDatagram ??= buffer.AsSpan(0, count).ToArray();
                client.HandleDatagram(Now, buffer.AsSpan(0, count), serverPath);
            }
        }

        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsNotNull(serverDatagram);
        DateTimeOffset replayAt = Now + TimeSpan.FromSeconds(5);
        client.HandleDatagram(replayAt, serverDatagram, serverPath);

        Assert.IsTrue(client.HandleTimeout(Now + Idle) && client.IdleTimedOut, "a duplicate datagram moved the idle deadline");
    }

    private static void Pump(QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset now)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 80; i++)
        {
            int count = client.PollTransmit(now, buffer, out PathInfo path);
            if (count > 0)
            {
                server.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }

            count = server.PollTransmit(now, buffer, out path);
            if (count > 0)
            {
                client.HandleDatagram(now, buffer.AsSpan(0, count), path);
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
