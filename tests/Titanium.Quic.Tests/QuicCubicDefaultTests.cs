using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// CUBIC is the controller a connection uses by default, and a connection on it recovers from a dropped datagram and keeps
/// delivering. The lossy cells are why: one loss costs a recovery round, and CUBIC keeps 70% of its congestion window where
/// NewReno halves it, so the window it grows back from is 40% wider on the burst that follows.
/// </summary>
[TestClass]
public sealed class QuicCubicDefaultTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void AConnectionUsesCubicUnlessTheCallerPassesAControllerIn()
    {
        using var byDefault = new QuicConnectionCore();
        Assert.AreEqual(nameof(QuicCubic), byDefault.CongestionControllerName, "the default controller is CUBIC");

        using var chosen = new QuicConnectionCore(new QuicNewReno());
        Assert.AreEqual(nameof(QuicNewReno), chosen.CongestionControllerName, "a caller that passes a controller keeps it");
    }

    [TestMethod]
    public void ADefaultConnectionKeepsMoreOfItsWindowOnLossThanNewReno()
    {
        var cubic = new QuicCubic();
        var reno = new QuicNewReno();
        foreach (ICongestionController controller in new ICongestionController[] { cubic, reno })
        {
            controller.OnSent(20000);
            controller.OnLost(1200, Now, Now, persistentCongestion: false);
        }

        Assert.AreEqual(8400, cubic.CongestionWindow, "CUBIC keeps beta 0.7 of its 12 KiB initial window");
        Assert.AreEqual(6000, reno.CongestionWindow, "NewReno halves the window");
        Assert.IsTrue(cubic.CongestionWindow > reno.CongestionWindow);
    }

    [TestMethod]
    public void ADefaultConnectionRecoversADroppedDatagramAndDelivers()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(20) };
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));

        DateTimeOffset time = Now;
        Assert.IsTrue(Run(client, server, sim, ref time, static (left, right) => left.HandshakeComplete && right.HandshakeComplete),
            "the handshake completes on CUBIC");

        const int bytes = 64 * 1024;
        var payload = new byte[bytes];
        payload[0] = 0x5A;
        payload[^1] = 0xA5;
        Assert.AreEqual(bytes, client.SendStream(0, payload));

        // One datagram is dropped on the way to the server. CUBIC has to declare it lost, retransmit, and still deliver every
        // byte in the right order.
        sim.DropCount = 1;
        Assert.IsTrue(Run(client, server, sim, ref time, static (_, right) => right.ReceivedStreamLength >= bytes),
            "CUBIC delivered the whole body after one dropped datagram");
        Assert.IsFalse(client.IsClosed, "CUBIC closed the connection: 0x" + client.CloseError.ToString("x"));
        Assert.IsFalse(server.IsClosed);

        byte[] received = server.ReceivedStream;
        Assert.AreEqual(0x5A, received[0]);
        Assert.AreEqual(0xA5, received[bytes - 1]);
        Assert.IsTrue(client.DeclaredLost > 0, "the dropped datagram was declared lost on the CUBIC path");
    }

    [TestMethod]
    public void ALosslessConnectionSendsEverythingItsWindowAdmits()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));

        DateTimeOffset time = Now;
        Assert.IsTrue(Run(client, server, sim, ref time, static (left, right) => left.HandshakeComplete && right.HandshakeComplete));
        var payload = new byte[32 * 1024];
        Assert.AreEqual(payload.Length, client.SendStream(0, payload));
        Assert.IsTrue(Run(client, server, sim, ref time, static (_, right) => right.ReceivedStreamLength >= 32 * 1024));

        // The lossless path pays nothing for a lossy one: no packet is lost here, so the whole window is available on every pass
        // and the body crosses the connection without a paced wake in between.
        Assert.AreEqual(0, client.DeclaredLost, "no packet was lost on this path");
        Assert.AreEqual(payload.Length, server.ReceivedStreamLength);
    }

    [TestMethod]
    public void TheDefaultConnectionStillOpensAndUsesAStream()
    {
        // A guard for the constructor change: a connection that is not driven by the platform stack builds, handshakes and
        // moves a stream's bytes on the simulator exactly as it did while the default was NewReno.
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore(new QuicCubic());
        var sim = new QuicSimulator();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));

        DateTimeOffset time = Now;
        Assert.IsTrue(Run(client, server, sim, ref time, static (left, right) => left.HandshakeComplete && right.HandshakeComplete));

        byte[] payload = [1, 2, 3, 4, 5];
        Assert.AreEqual(payload.Length, client.SendStream(0, payload, completeWrites: true));
        Assert.IsTrue(Run(client, server, sim, ref time, static (_, right) => right.ReceivedStreamLength >= 5));
        CollectionAssert.AreEqual(payload, server.ReceivedStream.AsSpan(0, 5).ToArray());
    }

    private static bool Run(
        QuicConnectionCore client,
        QuicConnectionCore server,
        QuicSimulator sim,
        ref DateTimeOffset time,
        Func<QuicConnectionCore, QuicConnectionCore, bool> done)
    {
        DateTimeOffset limit = time + TimeSpan.FromSeconds(30);
        byte[] buffer = new byte[16384];
        while (time <= limit)
        {
            if (client.IsClosed || server.IsClosed)
            {
                return false;
            }

            Exchange(client, server, sim, buffer, time);
            if (done(client, server))
            {
                return true;
            }

            DateTimeOffset? jump = Soonest(Soonest(client.NextTimeout(), server.NextTimeout()), sim.NextDelivery());
            if (jump is DateTimeOffset at && at > time)
            {
                time = at;
            }
            else
            {
                time += TimeSpan.FromMilliseconds(5);
            }

            client.HandleTimeout(time);
            server.HandleTimeout(time);
        }

        return false;
    }

    private static void Exchange(QuicConnectionCore client, QuicConnectionCore server, QuicSimulator sim, byte[] buffer, DateTimeOffset time)
    {
        for (int round = 0; round < 8; round++)
        {
            while (client.PollTransmit(time, buffer, out _) is int clientCount && clientCount > 0)
            {
                sim.Submit(toServer: true, buffer.AsSpan(0, clientCount), time);
            }

            while (server.PollTransmit(time, buffer, out _) is int serverCount && serverCount > 0)
            {
                sim.Submit(toServer: false, buffer.AsSpan(0, serverCount), time);
            }

            sim.Deliver(server, toServer: true, time, Path);
            sim.Deliver(client, toServer: false, time, Path);
        }
    }

    private static DateTimeOffset? Soonest(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        return left < right ? left : right;
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
