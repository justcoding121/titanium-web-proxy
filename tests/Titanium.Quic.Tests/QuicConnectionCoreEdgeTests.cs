using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicConnectionCoreEdgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    [TestMethod]
    public void AddressAndConnectionIdEdgesStayInsideTheLength()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PathInfo([], 1, [1], 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PathInfo(new byte[17], 1, [1], 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PathInfo([1], 65536, [1], 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PathInfo([1], 1, [], 1));

        byte[] high = new byte[16];
        high[0] = 1;
        byte[] low = new byte[16];
        low[8] = 1;
        var left = new PathInfo(high, 65535, [9], 0);
        var right = new PathInfo(low, 65535, [9], 0);
        Assert.IsTrue(left.Equals(left));
        Assert.IsFalse(left.Equals(right));
        Assert.IsFalse(left.Equals(new PathInfo(high, 65534, [9], 0)));
        Assert.IsFalse(left.Equals(null));
        Assert.AreEqual(left.GetHashCode(), new PathInfo(high, 65535, [9], 0).GetHashCode());

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QuicConnectionId(new byte[21]));
        var empty = new QuicConnectionId([]);
        Assert.AreEqual(0, empty.Length);
        Assert.IsTrue(empty.Matches([]));
        Assert.IsFalse(empty.Matches([1]));
        byte[] full = new byte[20];
        full[8] = 2;
        full[19] = 3;
        var id = new QuicConnectionId(full);
        Assert.AreEqual(20, id.Length);
        Assert.IsTrue(id.Equals(new QuicConnectionId(full)));
        Assert.IsFalse(id.Equals(new QuicConnectionId(new byte[20])));
        Assert.IsFalse(id.Equals(null));
    }

    [TestMethod]
    public void TheLongerShortHeaderMatchAndATruncatedLongHeaderAreEdges()
    {
        var table = new QuicConnectionTable();
        var shorter = new QuicConnectionCore();
        var longer = new QuicConnectionCore();
        table.Add(new QuicConnectionId([0xaa]), shorter);
        table.Add(new QuicConnectionId([0xaa, 0xbb]), longer);

        Assert.IsFalse(table.TryDispatch(Now, [0xC0, 0, 0, 0, 0], Path));
        var tooLong = new byte[27];
        tooLong[0] = 0xC0;
        tooLong[5] = 21;
        Assert.IsFalse(table.TryDispatch(Now, tooLong, Path));
        var truncated = new byte[8];
        truncated[0] = 0xC0;
        truncated[5] = 4;
        Assert.IsFalse(table.TryDispatch(Now, truncated, Path));

        Assert.IsTrue(table.TryDispatch(Now, [0x40, 0xaa, 0xbb], Path));
        Assert.AreEqual(0L, shorter.BytesReceived(Path));
        Assert.AreEqual(3L, longer.BytesReceived(Path));
    }

    [TestMethod]
    public void AmplificationMtuAndPacingStopAtTheBoundary()
    {
        var core = new QuicConnectionCore();
        Assert.IsFalse(TransmitStage.Send(core, Path, []));
        Assert.IsFalse(TransmitStage.Send(core, Path, new byte[65536]));
        core.HandleDatagram(Now, new byte[100], Path);
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[301]));
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[300]));
        var buffer = new byte[65535];
        Assert.AreEqual(300, core.PollTransmit(Now, buffer, out PathInfo sent));
        Assert.AreEqual(Path, sent);
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _));
        Assert.AreEqual(300L, core.BytesSent(Path));
        Assert.AreEqual(0L, core.BytesSent(new PathInfo([10, 0, 0, 9], 1, [10, 0, 0, 8], 2)));

        core.MarkAddressValidated(Path);
        Assert.IsTrue(core.IsPathValidated(Path));
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[800]));
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[100]));
        Assert.AreEqual(100, core.PollTransmit(Now, new byte[150], out _));
        Assert.AreEqual(0, core.PollTransmit(Now, new byte[150], out _));
        Assert.AreEqual(301, core.PollTransmit(Now, buffer, out _));
        Assert.AreEqual(800, core.PollTransmit(Now, buffer, out _));

        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1201]));
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _));
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1201], pmtu: true));
        Assert.AreEqual(1201, core.PollTransmit(Now, buffer, out _));
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[65535], pmtu: true));
        Assert.AreEqual(65535, core.PollTransmit(Now, buffer, out _));

        for (int i = 0; i < 9; i++)
        {
            Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: (ulong)i, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        }

        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[200], track: true, number: 9, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        for (int i = 0; i < 10; i++)
        {
            Assert.IsTrue(core.PollTransmit(Now, buffer, out _) > 0);
        }

        Assert.AreEqual(11000L, core.BytesInFlight);

        // An exempt packet does not touch the window, so it goes out whether or not the window holds data.
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[50], track: true, exempt: true, number: 12, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        long flight = core.BytesInFlight;
        Assert.AreEqual(50, core.PollTransmit(Now, buffer, out _));
        Assert.AreEqual(flight, core.BytesInFlight);

        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: 10, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[100], track: true, number: 11, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _));

        // The congestion window is the only deadline now: a blocked data packet is retried when an acknowledgement arrives or
        // when loss recovery fires, not on a smoothed-round-trip wake, so no pace deadline sits in front of the probe timer.
        // Before the stall fix this was now + 333 ms, the smoothed round trip to retry the blocked packet.
        Assert.AreEqual(Now + TimeSpan.FromMilliseconds(999), core.NextTimeout());

        // The probe timeout now actually probes instead of only moving its own deadline, which is the other half of the fix.
        // The second timeout is twice the first, because the probe count doubles the period.
        Assert.IsTrue(core.HandleTimeout(Now + TimeSpan.FromMilliseconds(999)));
        Assert.AreEqual(Now + TimeSpan.FromMilliseconds(2997), core.NextTimeout());

        // A probe exists to get out while the window is closed.
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[100], track: true, probe: true, number: 13, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.AreEqual(100, core.PollTransmit(Now, buffer, out _));

        var migrated = new PathInfo([10, 0, 0, 4], 9, [10, 0, 0, 5], 10);
        core.Migrate(migrated);
        Assert.IsFalse(core.IsPathValidated(migrated));
        core.MarkAddressValidated(migrated);
        Assert.IsTrue(core.IsPathValidated(migrated));
        core.MarkAddressValidated(migrated);
        var unseen = new PathInfo([1, 2, 3, 4], 7, [5, 6, 7, 8], 8);
        core.MarkAddressValidated(unseen);
        Assert.IsTrue(core.IsPathValidated(unseen));
        var missing = new PathInfo([9], 1, [8], 2);
        Assert.IsTrue(TransmitStage.Send(core, missing, new byte[20]));
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _));
    }

    [TestMethod]
    public void AnExemptPacketLeavesWhileTheWindowHoldsData()
    {
        var core = new QuicConnectionCore();
        var buffer = new byte[65535];
        core.MarkAddressValidated(Path);

        // Fill the initial window, then queue data that cannot go out yet.
        for (int i = 0; i < 9; i++)
        {
            Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: (ulong)i, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        }

        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: 9, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        for (int i = 0; i < 10; i++)
        {
            Assert.IsTrue(core.PollTransmit(Now, buffer, out _) > 0);
        }

        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: 10, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        long flight = core.BytesInFlight;

        // The ACK-only packet carries the higher number and still leaves. Two peers that both hold
        // data behind a closed window open each other's window only through ACKs, so an ACK that
        // waited behind that data would stall both directions.
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[40], track: true, exempt: true, number: 11, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.AreEqual(40, core.PollTransmit(Now, buffer, out _));
        Assert.AreEqual(flight, core.BytesInFlight);
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _));
    }

    [TestMethod]
    public void AnExemptAckDoesNotOutrunStagedDataPastTheReplayWindow()
    {
        var core = new QuicConnectionCore();
        var buffer = new byte[65535];
        core.MarkAddressValidated(Path);

        for (int i = 0; i < 10; i++)
        {
            Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: (ulong)i, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        }

        for (int i = 0; i < 10; i++)
        {
            Assert.IsTrue(core.PollTransmit(Now, buffer, out _) > 0);
        }

        const ulong oldest = 100;
        for (int i = 0; i < QuicPacketReplayWindow.Span; i++)
        {
            Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: oldest + (ulong)i, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        }

        ulong tooFar = oldest + (ulong)QuicPacketReplayWindow.Span;
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[40], track: true, exempt: true, number: tooFar, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        long flight = core.BytesInFlight;
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _), "an acknowledgement a full window ahead of staged data stays queued");
        Assert.AreEqual(flight, core.BytesInFlight);

        ulong inside = oldest + (ulong)QuicPacketReplayWindow.Span - 1;
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[40], track: true, exempt: true, number: inside, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.AreEqual(40, core.PollTransmit(Now, buffer, out _));
        Assert.AreEqual(flight, core.BytesInFlight);
    }

    [TestMethod]
    public void AnIdleDeadlineClosesBeforeTheLossTimer()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using X509Certificate2 certificate = Certificate();
        using var core = HandshakeClient(certificate, idleTimeoutMs: 1);
        var buffer = new byte[8192];
        Assert.IsTrue(core.HandshakeComplete);
        Assert.IsFalse(core.IdleTimedOut);
        Assert.IsTrue(core.HandleTimeout(Now.AddHours(1)));
        Assert.IsTrue(core.IdleTimedOut);
        Assert.IsTrue(core.IsClosed);
        Assert.IsTrue(TransmitStage.Send(core, QuicConnectionSession.PathOf(local, remote), [1, 2, 3]));
        Assert.AreEqual(0, core.PollTransmit(Now.AddHours(1), buffer, out _));

        var loss = new QuicConnectionCore();
        byte[] lossId = QuicConnectionSession.NewConnectionId();
        loss.StartClient(QuicConnectionSession.PathOf(local, remote), lossId, lossId, QuicConnectionSession.Parameters(client: true, lossId));
        Assert.IsTrue(loss.PollTransmit(Now, buffer, out _) > 0);
        Assert.IsTrue(loss.HandleTimeout(Now.AddHours(1)));
        Assert.IsFalse(loss.IdleTimedOut);
    }

    private static QuicConnectionCore HandshakeClient(X509Certificate2 certificate, ulong idleTimeoutMs)
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        byte[] clientId = QuicConnectionSession.NewConnectionId();
        byte[] serverId = QuicConnectionSession.NewConnectionId();
        var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(path, clientId, serverId, QuicConnectionSession.Parameters(client: true, clientId, new QuicConnectionSession.TransportParameterOptions(idleTimeoutMs: idleTimeoutMs)), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost" });
        server.StartServer(serverId, certificate, QuicConnectionSession.Parameters(client: false, serverId, new QuicConnectionSession.TransportParameterOptions(idleTimeoutMs: idleTimeoutMs)));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 80; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo txPath);
            if (count > 0)
            {
                server.HandleDatagram(Now, buffer.AsSpan(0, count), txPath);
            }

            count = server.PollTransmit(Now, buffer, out txPath);
            if (count > 0)
            {
                client.HandleDatagram(Now, buffer.AsSpan(0, count), txPath);
            }
        }

        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
        return client;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
