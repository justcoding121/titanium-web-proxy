using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSimulatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void ADroppedDatagramIsRetransmittedAndTheHandshakeCompletes()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator { DropCount = 1 };
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, idle: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, idle: false));
        byte[] buffer = new byte[16384];
        int first = client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(first > 0);
        sim.Submit(toServer: true, buffer.AsSpan(0, first), Now);
        DateTimeOffset? due = client.NextTimeout();
        Assert.IsTrue(due.HasValue);
        DateTimeOffset retryAt = due.Value;
        Assert.IsTrue(client.HandleTimeout(retryAt));
        int again = client.PollTransmit(retryAt, buffer, out _);
        Assert.IsTrue(again > 0);
        sim.Submit(toServer: true, buffer.AsSpan(0, again), retryAt);
        Assert.IsTrue(Pump(client, server, sim, retryAt, 24));
    }

    [TestMethod]
    public void ReorderedDatagramsStillCompleteTheHandshake()
    {
        var sim = new QuicSimulator();
        using var pair = Open(sim);
        Assert.IsTrue(Pump(pair.Client, pair.Server, sim, Now, 24));
        sim.Reorder = true;
        byte[] buffer = new byte[16384];
        pair.Client.SendKeepAlive();
        int first = pair.Client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(first > 0);
        sim.Submit(toServer: true, buffer.AsSpan(0, first), Now);
        pair.Client.SendKeepAlive();
        int second = pair.Client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(second > 0);
        sim.Submit(toServer: true, buffer.AsSpan(0, second), Now);
        sim.Deliver(pair.Server, toServer: true, Now, Path);
        Assert.IsFalse(pair.Client.IsClosed);
        Assert.IsFalse(pair.Server.IsClosed);
    }

    [TestMethod]
    public void ADuplicatedDatagramDoesNotCloseTheConnection()
    {
        using var pair = Open(new QuicSimulator { Duplicate = true });
        Assert.IsTrue(Pump(pair.Client, pair.Server, pair.Sim, Now, 24));
        Assert.IsFalse(pair.Client.IsClosed);
    }

    [TestMethod]
    public void ADelayedDatagramIsDeliveredWhenTheClockAdvances()
    {
        var sim = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(200) };
        using var pair = Open(sim);
        DateTimeOffset time = Now;
        bool done = false;
        for (int i = 0; i < 16 && !done; i++)
        {
            done = Pump(pair.Client, pair.Server, sim, time, 1);
            time += sim.Delay;
        }

        Assert.IsTrue(done);
    }

    [TestMethod]
    public void AnIdleConnectionTimesOutWhenTheSimulatorClockAdvances()
    {
        using var pair = Open(new QuicSimulator(), idle: true);
        Assert.IsTrue(Pump(pair.Client, pair.Server, pair.Sim, Now, 24));
        Assert.IsFalse(pair.Client.IdleTimedOut);
        Assert.IsTrue(pair.Client.HandleTimeout(Now + TimeSpan.FromMilliseconds(5000)));
        Assert.IsTrue(pair.Client.IdleTimedOut);
    }

    [TestMethod]
    public void EveryEighthDatagramIsDropped()
    {
        var sim = new QuicSimulator { LossEvery = 8 };
        var qlog = new QuicQlog { Enabled = true };
        sim.Qlog = qlog;
        byte[] datagram = new byte[1200];
        for (int i = 0; i < 8; i++)
        {
            sim.Submit(toServer: true, datagram, Now);
        }

        using var server = new QuicConnectionCore();
        sim.Deliver(server, toServer: true, Now, Path);
        Assert.AreEqual(1, qlog.Events.FindAll(static name => name == "packet_dropped").Count);
        Assert.AreEqual(7, qlog.Events.FindAll(static name => name == "packet_received").Count);
    }

    [TestMethod]
    public void AnMtuOf1400DropsTheOversizedDatagram()
    {
        var sim = new QuicSimulator { Mtu = 1400 };
        var qlog = new QuicQlog { Enabled = true };
        sim.Qlog = qlog;
        sim.Submit(toServer: true, new byte[1500], Now);
        sim.Submit(toServer: true, new byte[1200], Now);
        using var server = new QuicConnectionCore();
        sim.Deliver(server, toServer: true, Now, Path);
        Assert.IsTrue(qlog.Events.Contains("packet_dropped"));
        Assert.IsTrue(qlog.Events.Contains("packet_received"));
        var silent = new QuicQlog();
        silent.Write("packet_received");
        Assert.AreEqual(0, silent.Events.Count);
    }

    [TestMethod]
    public void ExactSizeDirectionDelayAndLossAreEdges()
    {
        var sized = new QuicSimulator { Mtu = 1200, Qlog = new QuicQlog { Enabled = true } };
        sized.Submit(toServer: true, ReadOnlySpan<byte>.Empty, Now);
        sized.Submit(toServer: true, new byte[1200], Now);
        sized.Submit(toServer: true, new byte[1201], Now);
        Assert.AreEqual(Now, sized.NextDelivery());
        using var server = new QuicConnectionCore();
        sized.Deliver(server, toServer: false, Now, Path);
        Assert.AreEqual(0, Count(sized.Qlog, "packet_received"));
        sized.Deliver(server, toServer: true, Now, Path);
        Assert.AreEqual(1, Count(sized.Qlog, "packet_received"));
        Assert.AreEqual(2, Count(sized.Qlog, "packet_dropped"));

        var later = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(5), Qlog = new QuicQlog { Enabled = true } };
        later.Submit(toServer: true, new byte[100], Now + TimeSpan.FromMilliseconds(50));
        later.Submit(toServer: true, new byte[100], Now);
        Assert.AreEqual(Now + later.Delay, later.NextDelivery());
        later.Deliver(server, toServer: true, Now, Path);
        Assert.AreEqual(0, Count(later.Qlog, "packet_received"));
        later.Deliver(server, toServer: true, Now + later.Delay, Path);
        Assert.AreEqual(1, Count(later.Qlog, "packet_received"));

        var duplicated = new QuicSimulator { Duplicate = true, Qlog = new QuicQlog { Enabled = true } };
        duplicated.Submit(toServer: true, new byte[50], Now);
        duplicated.Deliver(server, toServer: true, Now, Path);
        Assert.AreEqual(2, Count(duplicated.Qlog, "packet_received"));

        var hole = new QuicSimulator { Blackhole = true, Qlog = new QuicQlog { Enabled = true } };
        hole.Submit(toServer: true, new byte[50], Now);
        Assert.AreEqual(1, Count(hole.Qlog, "packet_dropped"));
        Assert.IsNull(hole.NextDelivery());

        var every = new QuicSimulator { LossEvery = 1, Qlog = new QuicQlog { Enabled = true } };
        every.Submit(toServer: true, new byte[50], Now);
        Assert.AreEqual(1, Count(every.Qlog, "packet_dropped"));
        Assert.IsNull(every.NextDelivery());

        var corrupt = new QuicSimulator { CorruptCount = 1, Qlog = new QuicQlog { Enabled = true } };
        corrupt.Submit(toServer: true, new byte[50], Now);
        Assert.AreEqual(0, corrupt.Qlog!.Events.Count);
        Assert.AreEqual(Now, corrupt.NextDelivery());

        var reorder = new QuicSimulator { Reorder = true };
        reorder.Submit(toServer: true, new byte[40], Now);
        reorder.Submit(toServer: false, new byte[40], Now);
        reorder.Submit(toServer: true, new byte[40], Now);
        Assert.AreEqual(Now, reorder.NextDelivery());
    }

    [TestMethod]
    public void ALostClientFinalFlightIsSentAgainUntilTheServerHasFinished()
    {
        // The client finishes its handshake when it has taken the server's flight, one packet before the server has the client's Finished.
        // Under a burst of handshakes on one listener socket that last packet is the one that gets dropped. The client must keep it
        // in flight and resend it until HANDSHAKE_DONE arrives, so a connection the client believes is open does not hang the server.
        var sim = new QuicSimulator();
        using var pair = Open(sim);
        QuicConnectionCore client = pair.Client;
        QuicConnectionCore server = pair.Server;
        DateTimeOffset time = Now;
        byte[] buffer = new byte[16384];

        // The client's first flight reaches the server, and the server's whole answer reaches the client.
        while (client.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            sim.Submit(toServer: true, buffer.AsSpan(0, count), time);
        }

        sim.Deliver(server, toServer: true, time, Path);
        while (server.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            sim.Submit(toServer: false, buffer.AsSpan(0, count), time);
        }

        sim.Deliver(client, toServer: false, time, Path);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsFalse(server.HandshakeComplete);

        // Everything the client sends now (its acknowledgements and its Finished) is lost.
        int lost = 0;
        while (client.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            lost++;
        }

        Assert.IsTrue(lost > 0);
        Assert.IsFalse(server.HandshakeComplete);

        // From here the network is clean. Only the client's own timers can recover the connection.
        for (int round = 0; round < 12 && !server.HandshakeComplete; round++)
        {
            DateTimeOffset? due = client.NextTimeout();
            Assert.IsTrue(due.HasValue, "The client has no timer left and the server has no Finished.");
            time = due.Value > time ? due.Value : time;
            client.HandleTimeout(time);
            while (client.PollTransmit(time, buffer, out _) is int count && count > 0)
            {
                sim.Submit(toServer: true, buffer.AsSpan(0, count), time);
            }

            sim.Deliver(server, toServer: true, time, Path);
            while (server.PollTransmit(time, buffer, out _) is int count && count > 0)
            {
                sim.Submit(toServer: false, buffer.AsSpan(0, count), time);
            }

            sim.Deliver(client, toServer: false, time, Path);
        }

        Assert.IsTrue(server.HandshakeComplete, "The server never received the client Finished.");
        Assert.IsFalse(client.IsClosed);
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void AProbeTimeoutSendsStreamDataTheCongestionWindowIsRefusing()
    {
        // The window is already full of packets newer than the largest acknowledgement, so loss
        // recovery will not free them, and stream bytes are credited but unsent. A probe has to
        // carry those bytes. Retransmitting the oldest payload leaves them queued until idle timeout.
        var sim = new QuicSimulator();
        using var pair = Open(sim);
        QuicConnectionCore client = pair.Client;
        QuicConnectionCore server = pair.Server;
        DateTimeOffset time = Now;
        Assert.IsTrue(Pump(client, server, sim, time, 8));
        byte[] buffer = new byte[4096];
        for (int step = 0; step < 12 && (client.BytesInFlight > 0 || server.BytesInFlight > 0); step++)
        {
            Exchange(client, server, sim, time, buffer);
            DateTimeOffset? due = Earlier(client.NextTimeout(), server.NextTimeout());
            if (due is null)
            {
                break;
            }

            time = due.Value > time ? due.Value : time.AddTicks(1);
            client.HandleTimeout(time);
            server.HandleTimeout(time);
        }

        Exchange(client, server, sim, time, buffer);
        Assert.AreEqual(0, server.BytesInFlight, "The server still had bytes in flight after the handshake.");
        byte[] junk = new byte[1100];
        Assert.AreEqual(junk.Length, server.SendStream(1, junk));
        int dropped = 0;
        while (server.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            dropped += count;
        }

        Assert.IsTrue(dropped > 0, "The filler flight was never sent.");
        Assert.IsTrue(server.BytesInFlight > 0);
        for (int round = 0; round < 24 && server.BytesInFlight <= server.CongestionWindow; round++)
        {
            DateTimeOffset? due = server.NextTimeout();
            Assert.IsTrue(due.HasValue, "The filler flight produced no probe timeout.");
            time = due.Value > time ? due.Value : time.AddTicks(1);
            server.HandleTimeout(time);
            while (server.PollTransmit(time, buffer, out _) > 0)
            {
            }
        }

        Assert.IsTrue(server.BytesInFlight > server.CongestionWindow, "flight=" + server.BytesInFlight + " cwnd=" + server.CongestionWindow);
        byte[] body = new byte[64];
        body[0] = 0xAB;
        Assert.AreEqual(body.Length, server.SendStream(5, body));
        while (server.PollTransmit(time, buffer, out _) > 0)
        {
        }

        Assert.AreEqual(0, client.CopyDelivered(5, 0, new byte[1]));
        DateTimeOffset? probeAt = server.NextTimeout();
        Assert.IsTrue(probeAt.HasValue);
        time = probeAt.Value > time ? probeAt.Value : time.AddTicks(1);
        Assert.IsTrue(server.HandleTimeout(time));
        int delivered = 0;
        while (server.PollTransmit(time, buffer, out PathInfo path) is int count && count > 0)
        {
            client.HandleDatagram(time, buffer.AsSpan(0, count), path);
            delivered += count;
        }

        Assert.IsTrue(delivered > 0, "The probe timeout sent nothing.");
        byte[] got = new byte[body.Length];
        int copied = client.CopyDelivered(5, 0, got);
        Assert.AreEqual(body.Length, copied);
        Assert.AreEqual(0xAB, got[0]);
    }

    [TestMethod]
    public void AFullPacketIsNotGrownPastThePathMtuToCarryAnAcknowledgement()
    {
        // A full datagram has no spare room. Prepending an acknowledgement makes it larger than the confirmed
        // path maximum, and the send path then never transmits it, so those stream bytes never leave.
        var sim = new QuicSimulator();
        using var pair = Open(sim);
        QuicConnectionCore client = pair.Client;
        QuicConnectionCore server = pair.Server;
        DateTimeOffset time = Now;
        Assert.IsTrue(Pump(client, server, sim, time, 8));
        byte[] buffer = new byte[4096];
        Exchange(client, server, sim, time, buffer);

        for (int step = 0; step < 8 && (server.AckDeadline is not null || client.AckDeadline is not null); step++)
        {
            DateTimeOffset? due = Earlier(server.AckDeadline, client.AckDeadline);
            time = due is DateTimeOffset ackDue && ackDue > time ? ackDue : time.AddTicks(1);
            if (server.AckDeadline is DateTimeOffset serverDue && serverDue <= time)
            {
                server.HandleTimeout(time);
                while (server.PollTransmit(time, buffer, out _) > 0)
                {
                }
            }

            // Deliver the client's acknowledgement so its next packet number stays contiguous. A gap would be
            // acknowledged immediately, and this packet has to stay under the two-packet threshold.
            if (client.AckDeadline is DateTimeOffset clientDue && clientDue <= time)
            {
                client.HandleTimeout(time);
                while (client.PollTransmit(time, buffer, out PathInfo ackPath) is int ackCount && ackCount > 0)
                {
                    server.HandleDatagram(time, buffer.AsSpan(0, ackCount), ackPath);
                }
            }
        }

        Assert.IsNull(server.AckDeadline, "A pending acknowledgement would ride inside the first body packet.");
        Assert.IsNull(client.AckDeadline, "The client's next packet would carry an acknowledgement and move the probe timer.");
        byte[] body = new byte[2400];
        body[0] = 0xAB;
        Assert.AreEqual(body.Length, server.SendStream(1, body));
        int largest = 0;
        while (server.PollTransmit(time, buffer, out _) is int dropped && dropped > 0)
        {
            if (dropped > largest)
            {
                largest = dropped;
            }
        }

        Assert.AreEqual(server.PathMtu, largest, "The body never filled a datagram.");
        DateTimeOffset? probeAt = server.NextTimeout();
        Assert.IsTrue(probeAt.HasValue && probeAt.Value > time, "The dropped flight produced no later probe timeout.");
        time = probeAt.Value.AddTicks(-1);
        Assert.AreEqual(1, client.SendStream(0, new byte[] { 0x11 }));
        while (client.PollTransmit(time, buffer, out PathInfo clientPath) is int clientCount && clientCount > 0)
        {
            server.HandleDatagram(time, buffer.AsSpan(0, clientCount), clientPath);
        }

        Assert.IsTrue(server.AckDeadline is DateTimeOffset pending && pending > time, "The acknowledgement was sent instead of held.");
        time = probeAt.Value;
        Assert.IsTrue(server.HandleTimeout(time), "next timeout " + server.NextTimeout()?.ToString("o"));
        int delivered = 0;
        while (server.PollTransmit(time, buffer, out PathInfo path) is int count && count > 0)
        {
            Assert.IsTrue(count <= server.PathMtu, "datagram " + count + " exceeds path MTU " + server.PathMtu);
            client.HandleDatagram(time, buffer.AsSpan(0, count), path);
            delivered += count;
        }

        Assert.IsTrue(delivered > 0, "The probe timeout sent nothing.");
        byte[] got = new byte[1];
        Assert.AreEqual(1, client.CopyDelivered(1, 0, got));
        Assert.AreEqual(0xAB, got[0]);
    }

    private static int Count(QuicQlog? qlog, string name)
    {
        return qlog is null ? 0 : qlog.Events.FindAll(item => item == name).Count;
    }

    private static bool Pump(QuicConnectionCore client, QuicConnectionCore server, QuicSimulator sim, DateTimeOffset time, int steps)
    {
        byte[] buffer = new byte[16384];
        for (int step = 0; step < steps; step++)
        {
            while (client.PollTransmit(time, buffer, out _) is int count && count > 0)
            {
                sim.Submit(toServer: true, buffer.AsSpan(0, count), time);
            }

            while (server.PollTransmit(time, buffer, out _) is int count && count > 0)
            {
                sim.Submit(toServer: false, buffer.AsSpan(0, count), time);
            }

            sim.Deliver(server, toServer: true, time, Path);
            sim.Deliver(client, toServer: false, time, Path);
            if (client.HandshakeComplete && server.HandshakeComplete)
            {
                return true;
            }
        }

        return client.HandshakeComplete && server.HandshakeComplete;
    }

    private static void Exchange(QuicConnectionCore client, QuicConnectionCore server, QuicSimulator sim, DateTimeOffset time, byte[] buffer)
    {
        bool moved = true;
        while (moved)
        {
            moved = false;
            while (client.PollTransmit(time, buffer, out _) is int count && count > 0)
            {
                sim.Submit(toServer: true, buffer.AsSpan(0, count), time);
                moved = true;
            }

            while (server.PollTransmit(time, buffer, out _) is int count && count > 0)
            {
                sim.Submit(toServer: false, buffer.AsSpan(0, count), time);
                moved = true;
            }

            if (sim.NextDelivery() is not null)
            {
                sim.Deliver(server, toServer: true, time, Path);
                sim.Deliver(client, toServer: false, time, Path);
            }
        }
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null || left.Value <= right.Value)
        {
            return left;
        }

        return right;
    }

    private static Pair Open(QuicSimulator sim, bool idle = false)
    {
        var certificate = Certificate();
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, idle));
        server.StartServer(ServerId, certificate, Parameters(client: false, idle));
        return new Pair(client, server, sim, certificate);
    }

    private static byte[] Parameters(bool client, bool idle)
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

        if (idle)
        {
            parameters.MaxIdleTimeout = 5000;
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

    private sealed class Pair : IDisposable
    {
        internal Pair(QuicConnectionCore client, QuicConnectionCore server, QuicSimulator sim, X509Certificate2 certificate)
        {
            Client = client;
            Server = server;
            Sim = sim;
            _certificate = certificate;
        }

        internal QuicConnectionCore Client { get; }

        internal QuicConnectionCore Server { get; }

        internal QuicSimulator Sim { get; }

        private readonly X509Certificate2 _certificate;

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
            _certificate.Dispose();
        }
    }
}
