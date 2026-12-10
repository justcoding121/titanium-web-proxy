using System;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicPathMtuTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static readonly int[] CeilingSearch = [1338, 1407, 1442, 1459, 1468, 1472, 1474, 1475, 1475, 1476];

    [TestMethod]
    public void APathOf1400SettlesBetween1200And1400()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.AreEqual(QuicPathMtu.Base, client.PathMtu);
        Search(client, 1400);
        Assert.IsTrue(client.PathMtu > QuicPathMtu.Base);
        Assert.IsTrue(client.PathMtu <= 1400);
        client.ReportTunnelMaximum(1300);
        Assert.IsTrue(client.PathMtu <= 1300);
        Assert.IsTrue(client.PathMtu >= QuicPathMtu.Base);
        LoseConfirmation(client);
        Assert.AreEqual(QuicPathMtu.Base, client.PathMtu);
    }

    [TestMethod]
    public void TheSearchClampsToTheBaseAndStopsAtTheLimit()
    {
        var clamped = new QuicPathMtu();
        clamped.SetMaximum(QuicPathMtu.Base - 1);
        Assert.AreEqual(QuicPathMtu.Base, clamped.Ceiling);
        Assert.AreEqual(0, clamped.BeginProbe(confirm: false));
        clamped.Acknowledge();
        clamped.Lose();
        clamped.Cancel();
        Assert.AreEqual(QuicPathMtu.Base, clamped.Ceiling);

        var search = new QuicPathMtu();
        search.SetMaximum(2000);
        search.SetMaximum(4000);
        int size = search.BeginProbe(confirm: false);
        Assert.AreEqual(1200 + ((2000 - 1200) / 2), size);
        Assert.AreEqual(0, search.BeginProbe(confirm: false));
        search.Cancel();
        Assert.AreEqual(size, search.BeginProbe(confirm: false));
        search.Acknowledge();
        Assert.AreEqual(size, search.Ceiling);

        int raised = search.BeginProbe(confirm: false);
        Assert.IsTrue(raised > size);
        Assert.IsTrue(raised <= 2000);
        search.Lose();
        for (int again = 1; again < QuicPathMtu.MaxProbes; again++)
        {
            Assert.AreEqual(raised, search.BeginProbe(confirm: false), "a lost probe is offered again before its size is rejected");
            search.Lose();
        }

        int afterLoss = search.BeginProbe(confirm: false);
        Assert.IsTrue(afterLoss > search.Ceiling);
        Assert.IsTrue(afterLoss < raised);
        search.Cancel();

        int confirm = search.BeginProbe(confirm: true);
        Assert.AreEqual(search.Ceiling, confirm);
        search.Lose();
        Assert.AreEqual(QuicPathMtu.Base, search.Ceiling);

        var lowered = new QuicPathMtu();
        lowered.SetMaximum(2000);
        int settled = lowered.BeginProbe(confirm: false);
        lowered.Acknowledge();
        Assert.AreEqual(settled, lowered.Ceiling);
        lowered.SetMaximum(1300);
        Assert.AreEqual(1300, lowered.Ceiling);
        Assert.AreEqual(0, lowered.BeginProbe(confirm: false));

        var confirmation = new QuicPathMtu();
        confirmation.SetMaximum(2000);
        int heldProbe = confirmation.BeginProbe(confirm: false);
        confirmation.Acknowledge();
        int held = confirmation.BeginProbe(confirm: true);
        Assert.AreEqual(heldProbe, held);
        confirmation.SetMaximum(held - 50);
        confirmation.Lose();
        Assert.AreEqual(QuicPathMtu.Base, confirmation.Ceiling);

        var inflight = new QuicPathMtu();
        inflight.SetMaximum(2000);
        inflight.BeginProbe(confirm: false);
        inflight.SetMaximum(1500);
        inflight.Acknowledge();
        Assert.AreEqual(1500, inflight.Ceiling);

        var tight = new QuicPathMtu();
        tight.SetMaximum(QuicPathMtu.Base + 2);
        Assert.AreEqual(QuicPathMtu.Base + 1, tight.BeginProbe(confirm: false));
        tight.Lose();
        for (int again = 1; again < QuicPathMtu.MaxProbes; again++)
        {
            Assert.AreEqual(QuicPathMtu.Base + 1, tight.BeginProbe(confirm: false));
            tight.Lose();
        }

        Assert.AreEqual(0, tight.BeginProbe(confirm: false));
    }

    // A probe is lost for reasons other than the path: a datagram a busy receiver dropped, or one that left after the packets that followed it and was
    // counted lost when those were acknowledged. The search used to take that for a size the path cannot carry, and it stopped one or more steps below the cap.
    [TestMethod]
    public void ALostProbeIsOfferedAgainBeforeItsSizeIsRejected()
    {
        var search = new QuicPathMtu();
        search.SetMaximum(1476);
        var tried = new System.Collections.Generic.List<int>();
        bool lostOnce = false;
        for (int step = 0; step < 32 && !search.Finished; step++)
        {
            int size = search.BeginProbe(confirm: false);
            Assert.IsTrue(size > 0);
            tried.Add(size);
            if (size == 1475 && !lostOnce)
            {
                lostOnce = true;
                search.Lose();
                continue;
            }

            search.Acknowledge();
        }

        CollectionAssert.AreEqual(CeilingSearch, tried);
        Assert.AreEqual(1476, search.Ceiling);
        Assert.IsTrue(search.Finished);
    }

    [TestMethod]
    public void ASizeIsRejectedAfterItsProbeIsLostThreeTimesInARow()
    {
        var search = new QuicPathMtu();
        search.SetMaximum(1476);
        while (search.Ceiling < 1474)
        {
            Assert.IsTrue(search.BeginProbe(confirm: false) > 0);
            search.Acknowledge();
        }

        // Two losses, then an acknowledgement: the count starts again for the next size that is lost.
        Assert.AreEqual(1475, search.BeginProbe(confirm: false));
        search.Lose();
        Assert.AreEqual(1475, search.BeginProbe(confirm: false));
        search.Lose();
        Assert.AreEqual(1475, search.BeginProbe(confirm: false));
        search.Acknowledge();
        Assert.AreEqual(1475, search.Ceiling);
        for (int attempt = 0; attempt < QuicPathMtu.MaxProbes; attempt++)
        {
            Assert.IsFalse(search.Finished);
            Assert.AreEqual(1476, search.BeginProbe(confirm: false));
            search.Lose();
        }

        Assert.IsTrue(search.Finished);
        Assert.AreEqual(0, search.BeginProbe(confirm: false));
        Assert.AreEqual(1475, search.Ceiling);
    }

    // The same, through the loss detector: a probe that three later packets overtake is declared lost, and the search still reaches the limit.
    [TestMethod]
    public void AProbeDeclaredLostOnceDoesNotEndTheSearchBelowTheLimit()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        client.ReportTunnelMaximum(1476);
        byte[] buffer = new byte[65536];
        DateTimeOffset time = Now;
        bool lostOnce = false;
        for (int step = 0; step < 40; step++)
        {
            Drain(client, time, buffer);
            if (!client.SendPathMtuProbe())
            {
                break;
            }

            int size = client.PollTransmit(time, buffer, out _);
            Assert.IsTrue(size > 0);
            ulong probe = client.LastSentApplication;
            if (size == 1475 && !lostOnce)
            {
                lostOnce = true;
                ulong newest = 0;
                for (int extra = 0; extra < 3; extra++)
                {
                    client.SendKeepAlive();
                    Assert.IsTrue(client.PollTransmit(time, buffer, out _) > 0);
                    newest = client.LastSentApplication;
                }

                client.AcknowledgeApplication(newest, time + TimeSpan.FromMilliseconds(1));
                continue;
            }

            client.AcknowledgeApplication(probe, time);
        }

        Assert.IsTrue(lostOnce, "the probe of 1475 was sent");
        Assert.AreEqual(1476, client.PathMtu);
    }

    [TestMethod]
    public void DontFragmentIsSetWhereTheSocketSupportsIt()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(QuicDatagramSocket.TryEnableDontFragment(socket));
            Assert.IsTrue(socket.DontFragment);
        }
        else
        {
            bool before = socket.DontFragment;
            bool enabled = QuicDatagramSocket.TryEnableDontFragment(socket);
            if (enabled)
            {
                Assert.IsTrue(socket.DontFragment);
            }
            else
            {
                Assert.AreEqual(before, socket.DontFragment);
            }
        }

        try
        {
            using var ipv6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            Assert.IsFalse(QuicDatagramSocket.TryEnableDontFragment(ipv6));
        }
        catch (SocketException)
        {
        }
    }

    private static void Search(QuicConnectionCore client, int mtu)
    {
        byte[] buffer = new byte[65536];
        DateTimeOffset time = Now;
        for (int step = 0; step < 120; step++)
        {
            Drain(client, time, buffer);
            if (!client.SendPathMtuProbe())
            {
                return;
            }

            int size = client.PollTransmit(time, buffer, out _);
            Assert.IsTrue(size > 0);
            ulong probe = client.LastSentApplication;
            if (size <= mtu)
            {
                client.AcknowledgeApplication(probe, time);
                continue;
            }

            ulong newest = 0;
            for (int extra = 0; extra < 3; extra++)
            {
                client.SendKeepAlive();
                Assert.IsTrue(client.PollTransmit(time, buffer, out _) > 0);
                newest = client.LastSentApplication;
            }

            client.AcknowledgeApplication(newest, time + TimeSpan.FromMilliseconds(1));
        }
    }

    private static void LoseConfirmation(QuicConnectionCore client)
    {
        byte[] buffer = new byte[65536];
        DateTimeOffset time = Now + TimeSpan.FromSeconds(2);
        Drain(client, time, buffer);
        Assert.IsTrue(client.SendPathMtuProbe(confirm: true));
        int size = client.PollTransmit(time, buffer, out _);
        Assert.IsTrue(size > QuicPathMtu.Base);
        ulong newest = 0;
        for (int extra = 0; extra < 3; extra++)
        {
            client.SendKeepAlive();
            Assert.IsTrue(client.PollTransmit(time, buffer, out _) > 0);
            newest = client.LastSentApplication;
        }

        client.AcknowledgeApplication(newest, time + TimeSpan.FromMilliseconds(1));
    }

    private static void Drain(QuicConnectionCore client, DateTimeOffset time, byte[] buffer)
    {
        while (client.PollTransmit(time, buffer, out _) > 0)
        {
        }
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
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
