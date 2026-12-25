using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicAckDelayTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static readonly byte[] Body = new byte[100];

    [TestMethod]
    public void AFirstPacketIsHeldAndASecondIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(0, Poll(server, Now).Count, "one packet waits for the delay");
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline);

            Deliver(client, server, Now, Send(client));
            List<byte[]> acknowledgement = Poll(server, Now);
            Assert.AreEqual(1, acknowledgement.Count, "the second packet is acknowledged at once");
            Assert.IsNull(server.AckDeadline);
            Handle(client, Now, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight);
        }
    }

    [TestMethod]
    public void APendingAcknowledgementRidesInTheNextPacket()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            // One in-order packet is below the threshold of two, so nothing is acknowledged yet and the delay is armed.
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(0, Poll(server, Now).Count, "the first packet waits for a ride or for the delay");
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline);
            Assert.AreNotEqual(0, client.BytesInFlight);

            // The next packet this connection sends is not a stream write. The pending acknowledgement rides in it.
            // Waiting out MaxAckDelay here would hold the peer for 25 ms even though a packet is already going out.
            server.SendKeepAlive();
            List<byte[]> sent = Poll(server, Now);
            Assert.AreEqual(1, sent.Count, "the keepalive is one packet");
            Assert.IsNull(server.AckDeadline, "riding clears the delay");
            Handle(client, Now, sent[0]);
            Assert.AreEqual(0, client.BytesInFlight, "the peer was acknowledged by the packet that was already being sent");
        }
    }

    [TestMethod]
    public void TheEveryFourthExperimentIsOffByDefaultAndAConnectionAcknowledgesEverySecondPacket()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Assert.IsFalse(client.AcknowledgeEveryFourthInOrderPacket);
            Assert.IsFalse(server.AcknowledgeEveryFourthInOrderPacket);
            for (int pair = 0; pair < 3; pair++)
            {
                SendAndDeliver(client, server);
                Assert.AreEqual(0, Poll(server, Now).Count, "the first of two waits");
                SendAndDeliver(client, server);
                List<byte[]> acknowledgement = Poll(server, Now);
                Assert.AreEqual(1, acknowledgement.Count, "the second is acknowledged at once");
                Handle(client, Now, acknowledgement[0]);
            }
        }
    }

    [TestMethod]
    public void AConnectionWithAFingerprintProfileKeepsTheTwoPacketThresholdEvenWithTheExperimentSwitchOn()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            // The switch is asked for on the options and a profile is configured, as a MITM connection with a browser profile would be.
            var options = new ManagedQuicClientConnectionOptions
            {
                FingerprintProfile = TlsFingerprintProfiles.Chrome,
                AcknowledgeEveryFourthInOrderPacket = true,
            };
            Assert.IsTrue(options.AcknowledgeEveryFourthInOrderPacket, "the switch is on");
            server.ConfigureAcknowledgementExperiment(options.AcknowledgeEveryFourthInOrderPacket, options.FingerprintProfile is not null);
            Assert.IsFalse(server.AcknowledgeEveryFourthInOrderPacket, "the profile keeps the experiment unreachable");

            for (int pair = 0; pair < 3; pair++)
            {
                SendAndDeliver(client, server);
                Assert.AreEqual(0, Poll(server, Now).Count, "the first of two waits");
                SendAndDeliver(client, server);
                List<byte[]> acknowledgement = Poll(server, Now);
                Assert.AreEqual(1, acknowledgement.Count, "the threshold stays two: the second packet is acknowledged at once");
                Handle(client, Now, acknowledgement[0]);
            }

            // Asking again, in either order, cannot lift the profile's hold.
            server.ConfigureAcknowledgementExperiment(requested: true, fingerprintProfileConfigured: true);
            Assert.IsFalse(server.AcknowledgeEveryFourthInOrderPacket);
        }
    }

    // The tests below turn AcknowledgeEveryFourthInOrderPacket on. The tests above leave it off.
    [TestMethod]
    public void ThreeInOrderPacketsAreHeldAndTheFourthIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = ConnectedEveryFourth();
        using (client)
        using (server)
        using (certificate)
        {
            for (int packet = 1; packet <= 3; packet++)
            {
                Deliver(client, server, Now, Send(client));
                Assert.AreEqual(0, Poll(server, Now).Count, "packet " + packet + " waits");
                Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline, "the deadline is the first packet's");
            }

            Deliver(client, server, Now, Send(client));
            List<byte[]> acknowledgement = Poll(server, Now);
            Assert.AreEqual(1, acknowledgement.Count, "the fourth packet is acknowledged at once, by one datagram");
            Assert.IsNull(server.AckDeadline);
            Handle(client, Now, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight, "the one acknowledgement covers all four");
        }
    }

    [TestMethod]
    public void ThreeHeldPacketsAreAcknowledgedWhenTheDelayRunsOutFromTheFirstOne()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = ConnectedEveryFourth();
        using (client)
        using (server)
        using (certificate)
        {
            byte[] first = Send(client);
            byte[] second = Send(client);
            byte[] third = Send(client);
            Handle(server, Now, first);
            Handle(server, Now + TimeSpan.FromMilliseconds(10), second);
            Handle(server, Now + TimeSpan.FromMilliseconds(20), third);
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline, "later packets do not move the deadline");
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.NextTimeout());

            DateTimeOffset early = Now + QuicLossRecovery.MaxAckDelay - TimeSpan.FromMilliseconds(1);
            server.HandleTimeout(early);
            Assert.AreEqual(0, Poll(server, early).Count, "nothing goes out before the delay");

            DateTimeOffset due = Now + QuicLossRecovery.MaxAckDelay;
            server.HandleTimeout(due);
            List<byte[]> acknowledgement = Poll(server, due);
            Assert.AreEqual(1, acknowledgement.Count, "one acknowledgement covers the three held packets");
            Assert.IsNull(server.AckDeadline);
            Handle(client, due, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight, "all three were acknowledged");
        }
    }

    [TestMethod]
    public void AHoldReleasesAtTheThresholdAndKeepsFewerPacketsUnderTheDeadline()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = ConnectedEveryFourth();
        using (client)
        using (server)
        using (certificate)
        {
            // Three packets in one batch: the release is not at the threshold, so they stay under the first one's deadline.
            for (int packet = 0; packet < 3; packet++)
            {
                server.HoldAcknowledgement();
                Handle(server, Now, Send(client));
            }

            server.ReleaseAcknowledgement();
            Assert.AreEqual(0, Poll(server, Now).Count, "three packets are below the threshold");
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline);

            // A fourth in a later batch reaches it, and the release (not the packet) stages the acknowledgement.
            server.HoldAcknowledgement();
            Handle(server, Now, Send(client));
            Assert.AreEqual(0, Poll(server, Now).Count, "a held packet stages nothing before the release");
            server.ReleaseAcknowledgement();
            List<byte[]> acknowledgement = Poll(server, Now);
            Assert.AreEqual(1, acknowledgement.Count);
            Handle(client, Now, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight);

            // A release with no hold open does nothing, and a hold that ended does not stay on.
            server.ReleaseAcknowledgement();
            Assert.AreEqual(0, Poll(server, Now).Count);
            for (int packet = 0; packet < 3; packet++)
            {
                Handle(server, Now, Send(client));
            }

            Assert.AreEqual(0, Poll(server, Now).Count);
            Handle(server, Now, Send(client));
            Assert.AreEqual(1, Poll(server, Now).Count, "with no hold the fourth packet stages it itself");
        }
    }

    [TestMethod]
    public void AnOutOfOrderPacketAfterHeldPacketsIsAcknowledgedAtOnceWithADelayOfItsOwn()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = ConnectedEveryFourth();
        using (client)
        using (server)
        using (certificate)
        {
            // All five packets are sent at Now. The third is held back at the receiver for 20 ms; a fourth is lost and a fifth arrives.
            byte[][] sent = [Send(client), Send(client), Send(client), Send(client), Send(client)];
            TimeSpan before = client.SmoothedRtt;
            DateTimeOffset held = Now + TimeSpan.FromMilliseconds(10);
            Handle(server, held, sent[0]);
            Handle(server, held, sent[1]);
            Handle(server, held, sent[2]);
            Assert.AreEqual(0, Poll(server, held).Count);

            DateTimeOffset gap = Now + TimeSpan.FromMilliseconds(30);
            Handle(server, gap, sent[4]);
            List<byte[]> acknowledgement = Poll(server, gap);
            Assert.AreEqual(1, acknowledgement.Count, "a gap is acknowledged at once however many are held");

            // The packet that raised the largest number arrived at 30 ms, so it waited 0 ms. The client's round trip sample is the
            // whole 40 ms, and a stale delay of 20 ms (from the held packet) would have taken 20 ms off it.
            DateTimeOffset received = Now + TimeSpan.FromMilliseconds(40);
            Handle(client, received, acknowledgement[0]);
            TimeSpan expected = TimeSpan.FromTicks((before.Ticks * 7 / 8) + (TimeSpan.FromMilliseconds(40).Ticks / 8));
            Assert.AreEqual(expected.TotalMilliseconds, client.SmoothedRtt.TotalMilliseconds, 0.05, "the reported ack_delay is 0, not the age of the held batch");
        }
    }

    [TestMethod]
    public void TheAckDelayOfAHeldBatchIsTheWaitOfItsLargestPacketAndNeverMoreThanTheCap()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = ConnectedEveryFourth();
        using (client)
        using (server)
        using (certificate)
        {
            byte[] first = Send(client);
            byte[] second = Send(client);
            byte[] third = Send(client);
            TimeSpan before = client.SmoothedRtt;
            DateTimeOffset start = Now + TimeSpan.FromMilliseconds(10);
            Handle(server, start, first);
            Handle(server, start + TimeSpan.FromMilliseconds(5), second);
            Handle(server, start + TimeSpan.FromMilliseconds(10), third);

            // The deadline from the first packet fires at 35 ms; the largest packet (the third, at 20 ms) waited 15 ms.
            DateTimeOffset due = start + QuicLossRecovery.MaxAckDelay;
            server.HandleTimeout(due);
            List<byte[]> acknowledgement = Poll(server, due);
            Assert.AreEqual(1, acknowledgement.Count);

            // The packets were sent at 0 ms and the acknowledgement arrives at 45 ms, so the sample is 45 ms less a delay of 15 ms.
            DateTimeOffset received = due + TimeSpan.FromMilliseconds(10);
            Handle(client, received, acknowledgement[0]);
            TimeSpan expected = TimeSpan.FromTicks((before.Ticks * 7 / 8) + (TimeSpan.FromMilliseconds(30).Ticks / 8));
            Assert.AreEqual(expected.TotalMilliseconds, client.SmoothedRtt.TotalMilliseconds, 0.05, "the delay reported is the largest packet's wait of 15 ms");
        }
    }

    [TestMethod]
    public void TheThresholdFallsBackToTwoAfterAGapAndComesBackAfterAnInOrderRun()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = ConnectedEveryFourth();
        using (client)
        using (server)
        using (certificate)
        {
            byte[] first = Send(client);
            _ = Send(client);
            byte[] third = Send(client);
            Handle(server, Now, first);
            Handle(server, Now, third);
            Assert.AreEqual(1, Poll(server, Now).Count, "a gap is acknowledged at once");

            // A sender that just lost packets may be down to a window of two packets, so two in-order packets are acknowledged again.
            SendAndDeliver(client, server);
            Assert.AreEqual(0, Poll(server, Now).Count);
            SendAndDeliver(client, server);
            Assert.AreEqual(1, Poll(server, Now).Count, "the second in-order packet after a gap is acknowledged at once");

            // After a long enough in-order run the threshold is four again.
            for (int packet = 0; packet < 70; packet++)
            {
                SendAndDeliver(client, server);
                foreach (byte[] datagram in Poll(server, Now))
                {
                    Handle(client, Now, datagram);
                }
            }

            // Settle whatever the run left pending: up to three packets wait, so the next acknowledgement comes within four packets.
            bool settled = false;
            for (int packet = 0; packet < 4 && !settled; packet++)
            {
                SendAndDeliver(client, server);
                foreach (byte[] datagram in Poll(server, Now))
                {
                    Handle(client, Now, datagram);
                    settled = true;
                }
            }

            Assert.IsTrue(settled);
            for (int packet = 0; packet < 3; packet++)
            {
                SendAndDeliver(client, server);
                Assert.AreEqual(0, Poll(server, Now).Count, "packet " + (packet + 1) + " after the run waits");
            }

            SendAndDeliver(client, server);
            Assert.AreEqual(1, Poll(server, Now).Count, "the fourth is acknowledged at once");
        }
    }

    [TestMethod]
    public void AnUploadPastThePromptBudgetAndAnAckThatOpensTheWindowAreNotDeferred()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            server.TakeSendRoomOpened();
            Assert.IsFalse(server.TakeUploadFlowActive());

            byte[] upload = new byte[QuicConnectionCore.UploadPromptBytes];
            Assert.AreEqual(upload.Length, client.SendStream(0, upload));
            foreach (byte[] datagram in Poll(client, Now))
            {
                Handle(server, Now, datagram);
            }

            Assert.IsTrue(server.TakeUploadFlowActive(), "an upload of the prompt budget must not wait out max_ack_delay");
            Assert.IsFalse(server.TakeUploadFlowActive());

            byte[] response = new byte[48 * 1024];
            Assert.IsTrue(server.SendStream(0, response) > 0);
            List<byte[]> flight = Poll(server, Now);
            Assert.IsTrue(flight.Count > 1, "the response leaves as more than one datagram under the initial window");
            foreach (byte[] datagram in flight)
            {
                Handle(client, Now, datagram);
            }

            List<byte[]> acks = Poll(client, Now);
            Assert.IsTrue(acks.Count > 0, "the client acknowledges the response flight");
            long before = server.BytesInFlight;
            foreach (byte[] datagram in acks)
            {
                Handle(server, Now, datagram);
            }

            Assert.IsTrue(server.BytesInFlight < before, "the acknowledgement freed bytes in flight");
            Assert.IsTrue(server.TakeSendRoomOpened(), "an acknowledgement that opens the window continues the send");
            Assert.IsFalse(server.TakeSendRoomOpened());
        }
    }

    [TestMethod]
    public void ALonePacketIsAcknowledgedWhenTheDelayRunsOut()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.NextTimeout());

            DateTimeOffset early = Now + QuicLossRecovery.MaxAckDelay - TimeSpan.FromMilliseconds(1);
            server.HandleTimeout(early);
            Assert.AreEqual(0, Poll(server, early).Count);

            DateTimeOffset due = Now + QuicLossRecovery.MaxAckDelay;
            server.HandleTimeout(due);
            List<byte[]> acknowledgement = Poll(server, due);
            Assert.AreEqual(1, acknowledgement.Count);
            Assert.IsNull(server.AckDeadline);
            Handle(client, due, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight);
        }
    }

    [TestMethod]
    public void OneAckElicitingPacketIsPiggybackedOnTheNextStreamPacket()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            // Below the threshold of two, so an idle connection sends nothing. The next STREAM packet is the ride.
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(1, server.ApplicationUnacked);
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline);
            Assert.AreEqual(0, Poll(server, Now).Count, "one packet does not produce a standalone acknowledgement");

            Assert.AreEqual(Body.Length, server.SendStream(0, Body));
            Assert.AreEqual(0, server.ApplicationUnacked, "sealing the stream packet clears the outstanding count");
            Assert.IsNull(server.AckDeadline);

            List<byte[]> sent = Poll(server, Now);
            Assert.AreEqual(1, sent.Count, "the acknowledgement shares the stream packet");
            Handle(client, Now, sent[0]);
            Assert.AreEqual(0, client.BytesInFlight, "the client's packet was acknowledged by the stream packet");
            Assert.AreEqual(Body.Length, client.ReceivedStream.Length);
            Assert.AreEqual(0, Poll(server, Now).Count, "no standalone acknowledgement follows");
            Assert.AreEqual(0, server.ApplicationUnacked);
        }
    }

    [TestMethod]
    public void AFullDatagramStillCarriesASingleOutstandingAcknowledgement()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(1, server.ApplicationUnacked);

            // Stream bytes that fill the frame exactly leave no room to append an acknowledgement afterwards. The frame has
            // to be reserved before the stream bytes, or the acknowledgement waits for a datagram of its own.
            int overhead = 1 + ClientId.Length + 2 + 16;
            int header = 4;
            int data = server.PathMtu - overhead - header;
            Assert.IsTrue(data > 64, "frame room is " + data);
            byte[] payload = new byte[data];
            Assert.AreEqual(data, server.SendStream(0, payload));
            Assert.AreEqual(0, server.ApplicationUnacked, "the stream packets carried the acknowledgement");
            Assert.IsNull(server.AckDeadline);

            List<byte[]> sent = Poll(server, Now);
            Assert.IsTrue(sent.Count is 1 or 2, "the stream staged " + sent.Count + " packets");
            foreach (byte[] datagram in sent)
            {
                Assert.IsTrue(datagram.Length <= server.PathMtu);
                Handle(client, Now, datagram);
            }

            Assert.AreEqual(0, client.BytesInFlight, "the client's packet was acknowledged by the stream datagram");
            Assert.AreEqual(payload.Length, client.ReceivedStream.Length);
            Assert.AreEqual(0, Poll(server, Now).Count, "no acknowledgement-only datagram follows");
            Assert.AreEqual(0, server.ApplicationUnacked);
        }
    }

    [TestMethod]
    public void AnAcknowledgementRidesInTheNextStreamPacket()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(Body.Length, server.SendStream(0, Body));
            List<byte[]> reply = Poll(server, Now);
            Assert.AreEqual(1, reply.Count, "the echo carries the acknowledgement");
            Assert.IsNull(server.AckDeadline);
            Handle(client, Now, reply[0]);
            Assert.AreEqual(0, client.BytesInFlight, "the client's packet was acknowledged by the echo");
            Assert.AreEqual(Body.Length, client.ReceivedStream.Length);
            Assert.AreEqual(0, Poll(server, Now).Count);
        }
    }

    [TestMethod]
    public void AnOutOfOrderPacketIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            byte[] first = Send(client);
            byte[] second = Send(client);
            byte[] third = Send(client);
            Assert.IsNotNull(second);
            Handle(server, Now, first);
            Assert.AreEqual(0, Poll(server, Now).Count);
            Handle(server, Now, third);
            Assert.AreEqual(1, Poll(server, Now).Count, "a gap in the packet numbers is acknowledged at once");
        }
    }

    [TestMethod]
    public void AnOutOfOrderPacketAfterAnAcknowledgementIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            AcknowledgeEverything(client, server);
            byte[] missing = Send(client);
            byte[] later = Send(client);
            Assert.IsNotNull(missing);
            Handle(server, Now, later);
            Assert.AreEqual(1, Poll(server, Now).Count, "packet n+2 before n+1 is acknowledged at once when nothing else is unacknowledged");
        }
    }

    [TestMethod]
    public void ALatePacketFillingAGapIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            AcknowledgeEverything(client, server);
            byte[] missing = Send(client);
            byte[] later = Send(client);
            Handle(server, Now, later);
            List<byte[]> gap = Poll(server, Now);
            Assert.AreEqual(1, gap.Count, "the gap is acknowledged at once");
            Handle(client, Now, gap[0]);
            Assert.AreEqual(0, server.ApplicationUnacked);

            Handle(server, Now, missing);
            Assert.AreEqual(1, Poll(server, Now).Count, "the late packet n+1 is acknowledged at once");
        }
    }

    [TestMethod]
    public void ADuplicatePacketIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            byte[] first = Send(client);
            byte[] second = Send(client);
            Handle(server, Now, first);
            Handle(server, Now, second);
            List<byte[]> acknowledgement = Poll(server, Now);
            Assert.AreEqual(1, acknowledgement.Count, "the two packets are acknowledged");
            Handle(client, Now, acknowledgement[0]);
            Assert.AreEqual(0, server.ApplicationUnacked);

            Handle(server, Now, second);
            Assert.AreEqual(1, Poll(server, Now).Count, "a duplicate is acknowledged at once");
        }
    }

    [TestMethod]
    public void AnOutOfOrderPacketDuringAHoldIsAcknowledgedAtRelease()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            AcknowledgeEverything(client, server);
            byte[] missing = Send(client);
            byte[] later = Send(client);
            Assert.IsNotNull(missing);
            server.HoldAcknowledgement();
            Handle(server, Now, later);
            Assert.AreEqual(0, Poll(server, Now).Count, "the hold defers the acknowledgement");
            server.ReleaseAcknowledgement();
            Assert.AreEqual(1, Poll(server, Now).Count, "releasing the hold sends the acknowledgement at once");
        }
    }

    [TestMethod]
    public void OutOfOrderNonAckElicitingPacketsCauseNoAcknowledgement()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            AcknowledgeEverything(client, server);
            byte[] missing = Send(client);
            Assert.IsNotNull(missing);

            server.SendKeepAlive();
            List<byte[]> keepAlive = Poll(server, Now);
            Assert.AreEqual(1, keepAlive.Count);
            Handle(client, Now, keepAlive[0]);
            Assert.AreEqual(1, client.ApplicationUnacked);

            DateTimeOffset due = Now + QuicLossRecovery.MaxAckDelay;
            client.HandleTimeout(due);
            List<byte[]> acknowledgementOnly = Poll(client, due);
            Assert.AreEqual(1, acknowledgementOnly.Count, "the client sends one ACK-only packet");

            Handle(server, due, acknowledgementOnly[0]);
            Assert.AreEqual(0, Poll(server, due).Count, "an out-of-order packet that is not ack-eliciting causes no acknowledgement");
            Assert.AreEqual(0, server.ApplicationUnacked);
        }
    }

    [TestMethod]
    public void InOrderTrafficAddsNoAckOnlyDatagrams()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            bool enabled = QuicPathCounters.Enabled;
            QuicPathCounters.Enabled = true;
            QuicPathCounters.Snapshot before = QuicPathCounters.Read();
            try
            {
                for (int round = 0; round < 16; round++)
                {
                    SendAndDeliver(client, server);
                    Assert.AreEqual(Body.Length, server.SendStream(0, Body));
                    foreach (byte[] datagram in Poll(server, Now))
                    {
                        Handle(client, Now, datagram);
                    }
                }

                QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);
                Assert.AreEqual(0, used.AckOnlyDatagrams, "in-order packets ride data packets instead of adding ACK-only datagrams");
            }
            finally
            {
                QuicPathCounters.Enabled = enabled;
            }
        }
    }

    [TestMethod]
    public void TheAcknowledgementReportsHowLongTheLargestPacketWaited()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            DateTimeOffset later = Now + TimeSpan.FromMilliseconds(20);
            server.ObserveTime(later);
            Assert.AreEqual(Body.Length, server.SendStream(0, Body));
            List<byte[]> reply = Poll(server, later);
            Assert.AreEqual(1, reply.Count);
            Handle(client, later, reply[0]);
            Assert.AreEqual(0, client.BytesInFlight);
            Assert.IsTrue(client.SmoothedRtt < TimeSpan.FromMilliseconds(1), "the 20 ms hold is not counted as round trip time, got " + client.SmoothedRtt);
        }
    }

    private static byte[] Send(QuicConnectionCore sender)
    {
        Assert.AreEqual(Body.Length, sender.SendStream(0, Body));
        return Poll(sender, Now)[0];
    }

    private static void AcknowledgeEverything(QuicConnectionCore client, QuicConnectionCore server)
    {
        SendAndDeliver(client, server);
        SendAndDeliver(client, server);
        List<byte[]> acknowledgement = Poll(server, Now);
        Assert.AreEqual(1, acknowledgement.Count, "the second packet is acknowledged");
        Handle(client, Now, acknowledgement[0]);
        Assert.AreEqual(0, server.ApplicationUnacked);
        Assert.IsNull(server.AckDeadline);
    }

    // Every datagram the sender has ready after one stream write, so a test that counts packets at the receiver does not lose one.
    private static void SendAndDeliver(QuicConnectionCore sender, QuicConnectionCore receiver)
    {
        Assert.AreEqual(Body.Length, sender.SendStream(0, Body));
        foreach (byte[] datagram in Poll(sender, Now))
        {
            Handle(receiver, Now, datagram);
        }
    }

    private static List<byte[]> Poll(QuicConnectionCore core, DateTimeOffset at)
    {
        var datagrams = new List<byte[]>();
        byte[] buffer = new byte[16384];
        int count;
        while ((count = core.PollTransmit(at, buffer, out _)) > 0)
        {
            datagrams.Add(buffer.AsSpan(0, count).ToArray());
        }

        return datagrams;
    }

    private static void Handle(QuicConnectionCore receiver, DateTimeOffset at, byte[] datagram)
    {
        receiver.HandleDatagram(at, datagram, Path);
    }

    private static void Deliver(QuicConnectionCore sender, QuicConnectionCore receiver, DateTimeOffset at, byte[] datagram)
    {
        Assert.IsNotNull(sender);
        Handle(receiver, at, datagram);
    }

    private static (QuicConnectionCore Client, QuicConnectionCore Server, X509Certificate2 Certificate) ConnectedEveryFourth()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        client.ConfigureAcknowledgementExperiment(requested: true, fingerprintProfileConfigured: false);
        server.ConfigureAcknowledgementExperiment(requested: true, fingerprintProfileConfigured: false);
        return (client, server, certificate);
    }

    private static (QuicConnectionCore Client, QuicConnectionCore Server, X509Certificate2 Certificate) Connected()
    {
        X509Certificate2 certificate = Certificate();
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = server.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }

        Assert.IsTrue(client.HandshakeComplete && server.HandshakeComplete);

        // Settle whatever the handshake left staged, so each test starts from an idle pair.
        for (int round = 0; round < 8; round++)
        {
            foreach (byte[] datagram in Poll(client, Now))
            {
                server.HandleDatagram(Now, datagram, Path);
            }

            foreach (byte[] datagram in Poll(server, Now))
            {
                client.HandleDatagram(Now, datagram, Path);
            }
        }

        server.HandleTimeout(Now + QuicLossRecovery.MaxAckDelay);
        foreach (byte[] datagram in Poll(server, Now + QuicLossRecovery.MaxAckDelay))
        {
            client.HandleDatagram(Now + QuicLossRecovery.MaxAckDelay, datagram, Path);
        }

        return (client, server, certificate);
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            MaxIdleTimeout = 5000,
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
