using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// Send pacing and the early path-MTU probe as a connection drives them. The bucket itself is pinned in
/// <see cref="QuicPacerTests" />; these cover the two guards that decide whether it runs at all, and that a probe
/// goes out on a confirmed handshake with no traffic behind it.
/// </summary>
[TestClass]
public sealed class QuicPacingIntegrationTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A wide-area path: neither end is loopback, so the LAN bypass does not apply.
    private static readonly PathInfo WanPath = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly PathInfo LoopbackPath = new([127, 0, 0, 1], 5000, [127, 0, 0, 1], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    // One datagram per packet, so "packets" and "a burst" mean the same thing here.
    private const int BodyBytes = 64 * 1024;

    [TestMethod]
    public void AConnectionHasNoRoundTripSampleUntilAnAcknowledgementArrives()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(WanPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));

        Assert.IsFalse(client.HasRoundTripSample, "a fresh connection has no rate to pace with");
        Assert.IsFalse(server.HasRoundTripSample);

        // Time has to advance for the handshake to finish and for the ACK delay to expire, so the acknowledgement that
        // carries the first sample can actually be sent.
        DateTimeOffset time = Now;
        var sim = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(40) };
        Assert.IsTrue(Run(client, server, sim, WanPath, ref time,
            static (left, right) => left.HandshakeComplete && right.HandshakeComplete));
        Assert.IsTrue(client.HasRoundTripSample, "the handshake's acknowledgements give the first sample");
        Assert.IsTrue(client.SmoothedRtt > TimeSpan.Zero);
    }

    [TestMethod]
    public void ALoopbackPathIsNeverPaced()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator();
        client.StartClient(LoopbackPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        DateTimeOffset time = Now;
        Assert.IsTrue(Run(client, server, sim, LoopbackPath, ref time,
            static (left, right) => left.HandshakeComplete && right.HandshakeComplete));

        // A zero-delay simulator is under the LAN floor, so the bucket stands down and never withholds a packet. The
        // connection still arms loss-recovery timers, so the pacing deadline is the property to assert, not the whole
        // deadline set.
        Assert.IsTrue(client.HasRoundTripSample);
        Assert.IsTrue(client.SmoothedRtt < QuicPacer.LanRoundTripFloor,
            "the simulator's loopback round trip is under the pacing floor, got " + client.SmoothedRtt.TotalMilliseconds + " ms");

        Assert.AreEqual(BodyBytes, client.SendStream(0, new byte[BodyBytes]));
        var first = Drain(client, time);
        Assert.IsTrue(first.Packets > 0, "the drain sends the window it is allowed");
        Assert.IsNull(client.PacerNextSendForTest,
            "an unpaced connection never publishes a pacing deadline");
    }

    [TestMethod]
    public void AWideAreaPathFeedsLiveValuesIntoThePacingGuard()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(80) };
        client.StartClient(WanPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        DateTimeOffset time = Now;
        Assert.IsTrue(Run(client, server, sim, WanPath, ref time,
            static (left, right) => left.HandshakeComplete && right.HandshakeComplete));

        // The guard is only as good as the values the connection feeds it, so assert on those directly rather than on a
        // drain count: a fresh window is 12 kB, which the congestion controller exhausts before a 10-packet burst
        // allowance runs out, so a first drain is cwnd-limited and says nothing about pacing.
        Assert.IsTrue(client.HasRoundTripSample, "an acknowledged wide-area path has a round-trip sample");
        Assert.IsTrue(client.SmoothedRtt >= QuicPacer.LanRoundTripFloor,
            "the simulated wide-area round trip is above the LAN floor, got " + client.SmoothedRtt.TotalMilliseconds + " ms");
        Assert.IsTrue(client.CongestionWindow > client.MinimumWindow * 2,
            "the opening window is already wider than twice the minimum, got " + client.CongestionWindow);

        Assert.IsTrue(QuicPacer.Required(client.SmoothedRtt, client.MinRtt, client.HasRoundTripSample,
                client.CongestionWindow, client.MinimumWindow),
            "this connection's own values make pacing apply");

        // The identical connection on a zero-delay loopback path stands the guard down, which is the zero-regression case.
        using var loopClient = new QuicConnectionCore();
        using var loopServer = new QuicConnectionCore();
        var loopSim = new QuicSimulator();
        loopClient.StartClient(LoopbackPath, ClientId, ServerId, Parameters(client: true));
        loopServer.StartServer(ServerId, certificate, Parameters(client: false));
        DateTimeOffset loopTime = Now;
        Assert.IsTrue(Run(loopClient, loopServer, loopSim, LoopbackPath, ref loopTime,
            static (left, right) => left.HandshakeComplete && right.HandshakeComplete));
        Assert.IsFalse(QuicPacer.Required(loopClient.SmoothedRtt, loopClient.MinRtt, loopClient.HasRoundTripSample,
                loopClient.CongestionWindow, loopClient.MinimumWindow),
            "a loopback round trip under the floor never pays for pacing");
    }

    [TestMethod]
    public void AProbeGoesOutOnAConfirmedHandshakeWithNoTrafficBehindIt()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(WanPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);

        // The search used to wait for 32 KiB of traffic, which a short or medium connection never reaches before its body
        // has already left at 1200 bytes. Nothing has been transferred here, so a probe now would be impossible then.
        Assert.AreEqual(QuicPathMtu.Base, client.PathMtu);
        client.ReportTunnelMaximum(1476);
        Assert.IsTrue(client.SendPathMtuProbe(), "the first probe goes out on a confirmed handshake");

        var buffer = new byte[65536];
        var size = client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(size > QuicPathMtu.Base, "the probe datagram is larger than the base size, got " + size);
        Assert.IsTrue(client.PathMtuProbeInFlight);
    }

    [TestMethod]
    public void ALostProbeReturnsThePathToTheBaseSize()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(WanPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);

        client.ReportTunnelMaximum(1476);
        var buffer = new byte[65536];
        Assert.IsTrue(client.SendPathMtuProbe());
        Assert.IsTrue(client.PollTransmit(Now, buffer, out _) > QuicPathMtu.Base);

        // Three later packets overtake it, so it is declared lost. RFC 8899 has the path return to the base size rather
        // than keep using a size the path never proved.
        ulong newest = 0;
        for (var extra = 0; extra < 3; extra++)
        {
            client.SendKeepAlive();
            Assert.IsTrue(client.PollTransmit(Now, buffer, out _) > 0);
            newest = client.LastSentApplication;
        }

        client.AcknowledgeApplication(newest, Now + TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(QuicPathMtu.Base, client.PathMtu, "a lost probe puts the path back at the 1200-byte base");
        Assert.IsFalse(client.PathMtuProbeInFlight);
    }

    [TestMethod]
    public void A256KiBBodyWithTwentyMillisecondLateTimersFinishesQuickly()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        // 25 ms each way is a 50 ms round trip; every connection timer fires 20 ms after its deadline.
        var sim = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(25) };
        client.StartClient(WanPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        DateTimeOffset time = Now;
        Assert.IsTrue(RunLate(client, server, sim, WanPath, ref time,
            static (left, right) => left.HandshakeComplete && right.HandshakeComplete));

        const int bytes = 256 * 1024;
        Assert.AreEqual(bytes, client.SendStream(0, new byte[bytes]));
        DateTimeOffset started = time;
        Assert.IsTrue(RunLate(client, server, sim, WanPath, ref time,
            static (_, right) => right.ReceivedStreamLength >= 256 * 1024));
        TimeSpan elapsed = time - started;
        // Simulated time, so this is exact: 271 ms. A pacer that drops the credit of a late wake-up needs 321 ms.
        Assert.IsTrue(elapsed <= TimeSpan.FromMilliseconds(300),
            "the 256 KiB body took " + elapsed.TotalMilliseconds + " ms, above 6 round trips of 50 ms");
    }

    [TestMethod]
    public void ALocalPathStaysUnpacedWhenLoadRaisesTheSmoothedRoundTrip()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator { Delay = TimeSpan.FromTicks(1000) };
        client.StartClient(WanPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        DateTimeOffset time = Now;
        Assert.IsTrue(Run(client, server, sim, WanPath, ref time,
            static (left, right) => left.HandshakeComplete && right.HandshakeComplete));

        Assert.IsTrue(client.HasRoundTripSample);
        Assert.IsTrue(client.MinRtt < TimeSpan.FromMilliseconds(1),
            "the opening sample is a local path, got " + client.MinRtt.TotalMilliseconds + " ms");
        Assert.IsTrue(client.SmoothedRtt < TimeSpan.FromMilliseconds(1));

        // Delayed acknowledgements raise the smoothed round trip well above the LAN floor while the path stays local.
        sim.Delay = TimeSpan.FromMilliseconds(20);
        const int bytes = 256 * 1024;
        Assert.AreEqual(bytes, client.SendStream(0, new byte[bytes]));
        Assert.IsTrue(Run(client, server, sim, WanPath, ref time,
            static (_, right) => right.ReceivedStreamLength >= bytes,
            core => Assert.IsNull(core.PacerNextSendForTest,
                "a local path judged by its minimum round trip never publishes a pacing deadline")));

        Assert.IsTrue(client.MinRtt < TimeSpan.FromMilliseconds(1),
            "the minimum round trip still describes the local path, got " + client.MinRtt.TotalMilliseconds + " ms");
        Assert.IsTrue(client.SmoothedRtt >= QuicPacer.LanRoundTripFloor,
            "the delayed acknowledgements raised the smoothed round trip above the floor, got " + client.SmoothedRtt.TotalMilliseconds + " ms");
        Assert.IsTrue(client.CongestionWindow > client.MinimumWindow * 2);
        Assert.IsNull(client.PacerNextSendForTest);
    }

    /// <summary>The pacing deadline this connection published, when it is still ahead of <paramref name="now" />.</summary>
    private static DateTimeOffset? NextPacingDeadline(QuicConnectionCore core, DateTimeOffset now) =>
        core.NextTimeout() is DateTimeOffset due && due > now && due - now < TimeSpan.FromMilliseconds(500)
            ? due
            : null;

    private static (int Packets, int Bytes) Drain(QuicConnectionCore core, DateTimeOffset time)
    {
        var buffer = new byte[65536];
        var packets = 0;
        var bytes = 0;
        while (core.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            packets++;
            bytes += count;
        }

        return (packets, bytes);
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        var buffer = new byte[16384];
        for (var i = 0; i < 16; i++)
        {
            var count = left.PollTransmit(Now, buffer, out PathInfo path);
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

    private static bool Run(
        QuicConnectionCore client,
        QuicConnectionCore server,
        QuicSimulator sim,
        in PathInfo path,
        ref DateTimeOffset time,
        Func<QuicConnectionCore, QuicConnectionCore, bool> done,
        Action<QuicConnectionCore>? observe = null)
    {
        var limit = time + TimeSpan.FromSeconds(30);
        var buffer = new byte[16384];
        while (time <= limit)
        {
            if (client.IsClosed || server.IsClosed)
            {
                return false;
            }

            for (var round = 0; round < 8; round++)
            {
                while (client.PollTransmit(time, buffer, out _) is int clientCount && clientCount > 0)
                {
                    sim.Submit(toServer: true, buffer.AsSpan(0, clientCount), time);
                }

                while (server.PollTransmit(time, buffer, out _) is int serverCount && serverCount > 0)
                {
                    sim.Submit(toServer: false, buffer.AsSpan(0, serverCount), time);
                }

                sim.Deliver(server, toServer: true, time, path);
                sim.Deliver(client, toServer: false, time, path);
            }

            observe?.Invoke(client);
            if (done(client, server))
            {
                return true;
            }

            DateTimeOffset? jump = Soonest(Soonest(client.NextTimeout(), server.NextTimeout()), sim.NextDelivery());
            time = jump is DateTimeOffset at && at > time ? at : time + TimeSpan.FromMilliseconds(5);
            client.HandleTimeout(time);
            server.HandleTimeout(time);
        }

        return false;
    }

    private static bool RunLate(
        QuicConnectionCore client,
        QuicConnectionCore server,
        QuicSimulator sim,
        in PathInfo path,
        ref DateTimeOffset time,
        Func<QuicConnectionCore, QuicConnectionCore, bool> done)
    {
        var limit = time + TimeSpan.FromSeconds(30);
        var buffer = new byte[16384];
        while (time <= limit)
        {
            if (client.IsClosed || server.IsClosed)
            {
                return false;
            }

            for (var round = 0; round < 8; round++)
            {
                while (client.PollTransmit(time, buffer, out _) is int clientCount && clientCount > 0)
                {
                    sim.Submit(toServer: true, buffer.AsSpan(0, clientCount), time);
                }

                while (server.PollTransmit(time, buffer, out _) is int serverCount && serverCount > 0)
                {
                    sim.Submit(toServer: false, buffer.AsSpan(0, serverCount), time);
                }

                sim.Deliver(server, toServer: true, time, path);
                sim.Deliver(client, toServer: false, time, path);
            }

            if (done(client, server))
            {
                return true;
            }

            DateTimeOffset? jump = Soonest(
                Soonest(Late(client.NextTimeout()), Late(server.NextTimeout())),
                sim.NextDelivery());
            time = jump is DateTimeOffset at && at > time ? at : time + TimeSpan.FromMilliseconds(1);
            client.HandleTimeout(time);
            server.HandleTimeout(time);
        }

        return false;
    }

    private static DateTimeOffset? Late(DateTimeOffset? due) => due + TimeSpan.FromMilliseconds(20);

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
            InitialMaxData = 1 << 22,
            InitialMaxStreamDataBidiLocal = 1 << 22,
            InitialMaxStreamDataBidiRemote = 1 << 22,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        var buffer = new byte[512];
        var written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
