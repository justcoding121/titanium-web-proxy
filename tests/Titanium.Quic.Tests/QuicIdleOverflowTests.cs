using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicIdleOverflowTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void InfiniteAndZeroDisableTheTimeout()
    {
        Assert.IsTrue(QuicIdleTimeout.TryMilliseconds(TimeSpan.Zero, out ulong zero));
        Assert.AreEqual(0UL, zero);
        Assert.IsTrue(QuicIdleTimeout.TryMilliseconds(Timeout.InfiniteTimeSpan, out ulong infinite));
        Assert.AreEqual(0UL, infinite);
        Assert.IsFalse(QuicIdleTimeout.TryMilliseconds(TimeSpan.FromMilliseconds(-2), out _));
    }

    [TestMethod]
    public void ASubMillisecondTimeoutRoundsUpToOneMillisecond()
    {
        Assert.IsTrue(QuicIdleTimeout.TryMilliseconds(TimeSpan.FromMilliseconds(0.5), out ulong milliseconds));
        Assert.AreEqual(1UL, milliseconds);
    }

    [TestMethod]
    public void AHugePeerIdleTimeoutDoesNotThrow()
    {
        using X509Certificate2 certificate = Certificate();
        Handshake(certificate, clientIdleMs: (1UL << 62) - 1, serverIdleMs: 0, out QuicConnectionCore client, out QuicConnectionCore server);
        using (client)
        using (server)
        {
            Assert.IsFalse(server.IsClosed, "a peer max_idle_timeout of 2^62-1 closed the server");
            Assert.IsFalse(client.IsClosed, "a local max_idle_timeout of 2^62-1 closed the client");
            Assert.IsFalse(server.HandleTimeout(Now + TimeSpan.FromSeconds(30)) && server.IdleTimedOut);
        }
    }

    [TestMethod]
    public void ASixtyDayPeerIdleTimeoutDoesNotThrow()
    {
        using X509Certificate2 certificate = Certificate();
        Handshake(certificate, clientIdleMs: 60UL * 24 * 60 * 60 * 1000, serverIdleMs: 0, out QuicConnectionCore client, out QuicConnectionCore server);
        using (client)
        using (server)
        {
            Assert.IsFalse(server.IsClosed, "a peer max_idle_timeout of 60 days closed the server");
            Assert.IsFalse(client.IsClosed, "a local max_idle_timeout of 60 days closed the client");
            Assert.IsFalse(server.HandleTimeout(Now + TimeSpan.FromDays(59)) && server.IdleTimedOut);
        }
    }

    [TestMethod]
    public void ATenThousandYearPeerIdleTimeoutDoesNotThrow()
    {
        using X509Certificate2 certificate = Certificate();
        Handshake(certificate, clientIdleMs: 10000UL * 365 * 24 * 60 * 60 * 1000, serverIdleMs: 0, out QuicConnectionCore client, out QuicConnectionCore server);
        using (client)
        using (server)
        {
            Assert.IsFalse(server.IsClosed, "a peer max_idle_timeout of 10,000 years closed the server");
            Assert.IsFalse(client.IsClosed, "a local max_idle_timeout of 10,000 years closed the client");
            Assert.IsFalse(server.HandleTimeout(Now + TimeSpan.FromSeconds(30)) && server.IdleTimedOut);
        }
    }

    [TestMethod]
    public void AMaxValueLocalIdleTimeoutDoesNotThrow()
    {
        using X509Certificate2 certificate = Certificate();
        Handshake(certificate, clientIdleMs: 0, serverIdleMs: 0, out QuicConnectionCore client, out QuicConnectionCore server);
        using (client)
        using (server)
        {
            Assert.IsTrue(QuicIdleTimeout.TryMilliseconds(TimeSpan.MaxValue, out ulong milliseconds));
            server.SetLocalIdleTimeout(milliseconds);
            Assert.IsFalse(server.IsClosed);
            Assert.IsFalse(server.HandleTimeout(Now + TimeSpan.FromSeconds(30)) && server.IdleTimedOut);
        }
    }

    [TestMethod]
    public void AOneMillisecondIdleTimeoutStillClosesAfterTheProbeFloor()
    {
        using X509Certificate2 certificate = Certificate();
        Handshake(certificate, clientIdleMs: 0, serverIdleMs: 0, out QuicConnectionCore client, out QuicConnectionCore server);
        using (client)
        using (server)
        {
            Assert.IsTrue(QuicIdleTimeout.TryMilliseconds(TimeSpan.FromMilliseconds(0.5), out ulong milliseconds));
            Assert.AreEqual(1UL, milliseconds);
            server.SetLocalIdleTimeout(milliseconds);
            Assert.IsFalse(server.HandleTimeout(Now + TimeSpan.FromMilliseconds(1)) && server.IdleTimedOut);
            Assert.IsTrue(server.HandleTimeout(Now + TimeSpan.FromSeconds(30)));
            Assert.IsTrue(server.IdleTimedOut);
        }
    }

    private static void Handshake(
        X509Certificate2 certificate,
        ulong clientIdleMs,
        ulong serverIdleMs,
        out QuicConnectionCore client,
        out QuicConnectionCore server)
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] serverId = QuicConnectionSession.NewConnectionId();
        client = new QuicConnectionCore();
        server = new QuicConnectionCore();
        client.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId, new QuicConnectionSession.TransportParameterOptions(idleTimeoutMs: clientIdleMs)), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost" });
        server.StartServer(serverId, certificate, QuicConnectionSession.Parameters(client: false, serverId, new QuicConnectionSession.TransportParameterOptions(idleTimeoutMs: serverIdleMs)));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 80; i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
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
