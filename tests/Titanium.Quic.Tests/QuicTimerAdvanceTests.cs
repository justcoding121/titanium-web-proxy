using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
///     A receive loop that reads <c>NextTimeout()</c> after <c>HandleTimeout(now)</c> must never find a deadline that
///     is still due. If it did, the loop would spin or fall back to a sleep.
/// </summary>
[TestClass]
public sealed class QuicTimerAdvanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    [TestMethod]
    public void TheLossTimerAdvancesPastNow()
    {
        var core = new QuicConnectionCore();
        var buffer = new byte[2048];
        core.MarkAddressValidated(Path);
        for (ulong number = 0; number < 2; number++)
        {
            Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, QuicPacketKind.OneRtt, number, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
            Assert.IsTrue(core.PollTransmit(Now, buffer, out _) > 0);
        }

        // Packet 1 is acknowledged while packet 0 is not, so packet 0 is lost once the time threshold passes.
        Assert.AreEqual(0, core.PollTransmit(Now + TimeSpan.FromMilliseconds(20), buffer, out _));
        InjectAck(core, largest: 1);
        DateTimeOffset due = core.NextTimeout() ?? throw new AssertFailedException("The loss timer was not armed.");
        Assert.IsTrue(due > Now + TimeSpan.FromMilliseconds(20));
        AssertAdvances(core, due);
    }

    [TestMethod]
    public void TheProbeTimerAdvancesPastNow()
    {
        var core = new QuicConnectionCore();
        var buffer = new byte[2048];
        core.MarkAddressValidated(Path);
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, QuicPacketKind.OneRtt, number: 0, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.IsTrue(core.PollTransmit(Now, buffer, out _) > 0);
        DateTimeOffset due = core.NextTimeout() ?? throw new AssertFailedException("The probe timer was not armed.");
        AssertAdvances(core, due);

        // Each later probe backs off again, and each deadline is still in the future.
        for (int i = 0; i < 4; i++)
        {
            due = core.NextTimeout() ?? throw new AssertFailedException("The probe timer stopped.");
            AssertAdvances(core, due);
        }
    }

    [TestMethod]
    public void TheIdleTimerClearsOnceTheConnectionTimesOut()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = HandshakeClient(certificate, idleTimeoutMs: 1);
        DateTimeOffset due = core.NextTimeout() ?? throw new AssertFailedException("A timer was not armed.");
        DateTimeOffset later = due + TimeSpan.FromHours(1);
        Assert.IsTrue(core.HandleTimeout(later));
        Assert.IsTrue(core.IdleTimedOut);
        Assert.IsNull(core.NextTimeout());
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
        return client;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    [TestMethod]
    public void TheAckPacedTimerAdvancesPastNow()
    {
        var core = new QuicConnectionCore();
        var buffer = new byte[65535];
        core.MarkAddressValidated(Path);
        for (int i = 0; i < 9; i++)
        {
            Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: (ulong)i, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        }

        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[200], track: true, number: 9, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        for (int i = 0; i < 10; i++)
        {
            Assert.IsTrue(core.PollTransmit(Now, buffer, out _) > 0);
        }

        // The window is full. Data stays staged until an ACK opens it, so only the pacing deadline remains.
        Assert.IsTrue(TransmitStage.Send(core, Path, new byte[1200], track: true, number: 10, payload: QuicPlaintextSpans.FromCopy([1], 1, pooled: false)));
        Assert.AreEqual(0, core.PollTransmit(Now, buffer, out _));
        DateTimeOffset due = core.NextTimeout() ?? throw new AssertFailedException("The pacing deadline was not armed.");
        AssertAdvances(core, due);
    }

    private static void AssertAdvances(QuicConnectionCore core, DateTimeOffset now)
    {
        core.HandleTimeout(now);
        DateTimeOffset? next = core.NextTimeout();
        Assert.IsTrue(next is null || next.Value > now, "The next deadline " + next + " is not past " + now + ".");
    }

    private static void InjectAck(QuicConnectionCore core, ulong largest)
    {
        Span<byte> frame = stackalloc byte[16];
        var ranges = new QuicAckRange[1];
        var ack = new QuicFrame
        {
            Kind = QuicFrameKind.Ack,
            LargestAcknowledged = largest,
            AckRangeCount = 1,
        };
        int written = QuicFrameWriter.Write(in ack, ranges, frame);
        core.InjectApplicationPayload(frame[..written]);
    }
}
