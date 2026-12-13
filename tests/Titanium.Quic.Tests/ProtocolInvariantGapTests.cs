using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// QUIC reject paths the connection suites leave alone: a transport parameter outside the
/// varint range, a version-negotiation packet with an illegal connection id, a replay window
/// that must still accept reordering inside 64 packets, and client options that must fail
/// before a socket is opened.
/// </summary>
[TestClass]
public sealed class ProtocolInvariantGapTests
{
    [TestMethod]
    public void FrameWriterRefusesAPartialFrame()
    {
        var unknown = new QuicFrame { Kind = (QuicFrameKind)255 };
        Assert.AreEqual(0, QuicFrameWriter.Write(in unknown, [], new byte[8]), "an unknown frame must not be emitted");

        var ack = new QuicFrame { Kind = QuicFrameKind.Ack, AckRangeCount = 1, LargestAcknowledged = 10 };
        var oneRange = new QuicAckRange[1];
        oneRange[0].Length = 1;
        Assert.AreEqual(0, QuicFrameWriter.Write(in ack, oneRange, []));

        var wide = new QuicFrame { Kind = QuicFrameKind.Ack, AckRangeCount = 2, LargestAcknowledged = 40 };
        var twoRanges = new QuicAckRange[2];
        twoRanges[0].Length = 1;
        twoRanges[1].Gap = 1;
        twoRanges[1].Length = 1;
        Assert.AreEqual(0, QuicFrameWriter.Write(in wide, twoRanges, new byte[3]));

        var reset = new QuicFrame { Kind = QuicFrameKind.ResetStream, StreamId = 4, ErrorCode = 1, Limit = 9 };
        Assert.AreEqual(0, QuicFrameWriter.Write(in reset, [], []));

        var stream = new QuicFrame { Kind = QuicFrameKind.Stream, Offset = 5, StreamId = 0, Data = [1, 2, 3] };
        Assert.AreEqual(0, QuicFrameWriter.Write(in stream, [], new byte[1]), "a stream id does not fit in one byte beside its type");

        var secondRange = new QuicFrame { Kind = QuicFrameKind.Ack, AckRangeCount = 2, LargestAcknowledged = 4 };
        var two = new QuicAckRange[2];
        two[0].Length = 1;
        two[1].Gap = 1;
        Assert.AreEqual(0, QuicFrameWriter.Write(in secondRange, two, new byte[5]), "the second ACK range does not fit");

        var padded = new QuicFrame { Kind = QuicFrameKind.Padding };
        Assert.AreEqual(0, QuicFrameWriter.Write(in padded, [], []));
    }

    [TestMethod]
    public void AckRangesThatRunBackwardsAreAFrameEncodingError()
    {
        // The ACK claims one extra range and then ends. The range fields must not be read off the end.
        byte[] payload = [0x02, 0x05, 0x00, 0x01, 0x00];
        var reader = new QuicFrameReader(payload, QuicPacketKind.OneRtt);
        var ranges = new QuicAckRange[4];
        Assert.IsFalse(reader.TryNext(ranges, out _));
        Assert.AreEqual(QuicFrameReader.FrameEncodingError, reader.Error);

        AssertFrameRejected([0x0A, 0x04], "a STREAM frame named a length and then ended");
        AssertFrameRejected([0x1C, 0x01], "a transport CONNECTION_CLOSE named an error and then ended");
        AssertFrameRejected([0x07], "a NEW_TOKEN frame has no token length");
    }

    private static void AssertFrameRejected(byte[] payload, string message)
    {
        var reader = new QuicFrameReader(payload, QuicPacketKind.OneRtt);
        var ranges = new QuicAckRange[4];
        Assert.IsFalse(reader.TryNext(ranges, out _), message);
        Assert.AreEqual(QuicFrameReader.FrameEncodingError, reader.Error, message);
    }

    [TestMethod]
    public void TransportParametersRejectIllegalValuesInsteadOfTruncatingThem()
    {
        Assert.IsFalse(QuicTransportParametersCodec.TryRead([0x01], fromServer: false, retryReceived: false, out _, out ulong error));
        Assert.AreEqual(QuicTransportParametersCodec.TransportParameterError, error);

        byte[] shortPreferred = new byte[12];
        shortPreferred[0] = 0x0d;
        shortPreferred[1] = 10;
        Assert.IsFalse(QuicTransportParametersCodec.TryRead(shortPreferred, fromServer: true, retryReceived: false, out _, out error));
        Assert.AreEqual(QuicTransportParametersCodec.TransportParameterError, error);

        byte[] preferred = new byte[2 + 41];
        preferred[0] = 0x0d;
        preferred[1] = 41;
        Assert.IsFalse(QuicTransportParametersCodec.TryRead(preferred, fromServer: true, retryReceived: false, out _, out error));
        Assert.AreEqual(QuicTransportParametersCodec.TransportParameterError, error);

        var reset = new QuicTransportParameters
        {
            InitialSourceConnectionId = [1, 2, 3, 4],
            StatelessResetToken = [1, 2, 3],
        };
        Assert.AreEqual(0, QuicTransportParametersCodec.Write(reset, new byte[64]));

        var longId = new QuicTransportParameters { InitialSourceConnectionId = new byte[21] };
        Assert.AreEqual(0, QuicTransportParametersCodec.Write(longId, new byte[64]));

        var overflow = new QuicTransportParameters
        {
            InitialSourceConnectionId = [1],
            MaxIdleTimeout = ulong.MaxValue,
        };
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuicTransportParametersCodec.Write(overflow, new byte[128]));

        var preferredAddress = new QuicTransportParameters
        {
            InitialSourceConnectionId = [1],
            HasPreferredAddress = true,
            PreferredAddress = new QuicPreferredAddress
            {
                IPv4 = new byte[4],
                IPv6 = new byte[16],
                ConnectionId = [],
                StatelessResetToken = new byte[16],
            },
        };
        Assert.AreEqual(0, QuicTransportParametersCodec.Write(preferredAddress, new byte[128]));
        Assert.AreEqual(0, QuicTransportParametersCodec.Write(new QuicTransportParameters { InitialSourceConnectionId = [1] }, []));
    }

    [TestMethod]
    public void VersionNegotiationAndLongHeadersRejectIllegalConnectionIds()
    {
        var version1 = new byte[1200];
        version1[0] = 0xC0;
        version1[4] = 1;
        Assert.IsFalse(QuicDatagramReader.TryVersionNegotiation(version1, new byte[1200], out _), "version 1 is not a negotiation");

        var longDestination = new byte[1200];
        longDestination[0] = 0xC0;
        longDestination[4] = 0x1A;
        longDestination[5] = 21;
        Assert.IsFalse(QuicDatagramReader.TryVersionNegotiation(longDestination, new byte[1200], out _));

        var longSource = new byte[1200];
        longSource[0] = 0xC0;
        longSource[4] = 0x1A;
        longSource[6] = 255;
        Assert.IsFalse(QuicDatagramReader.TryVersionNegotiation(longSource, new byte[1200], out _));

        var unknown = new byte[1200];
        unknown[0] = 0xC0;
        unknown[4] = 0x1A;
        Assert.IsFalse(QuicDatagramReader.TryVersionNegotiation(unknown, new byte[4], out _), "the caller buffer cannot hold the negotiation packet");

        Assert.IsFalse(QuicDatagramReader.TryParse([0x40], 21, out _), "a short-header destination id longer than 20 bytes is illegal");
        Assert.IsFalse(QuicDatagramReader.TryParse([0xC0, 0, 0, 0, 1, 0, 5], 0, out _), "the source connection id runs off the packet");
        Assert.IsFalse(QuicDatagramReader.TryParse([0xF0, 0, 0, 0, 1, 0, 0, 1, 2, 3], 0, out _), "a Retry packet needs a 16-byte tag");
        Assert.IsFalse(QuicDatagramReader.TryParse([0xC0, 0, 0, 0, 1, 0, 0, 0x0A], 0, out _), "the Initial token is shorter than its length");
    }

    [TestMethod]
    public void HeaderProtectionFailureDoesNotOpenThePacket()
    {
        using QuicPacketProtector protector = QuicPacketProtector.FromInitial([1, 2, 3, 4, 5, 6, 7, 8], client: true);
        var packet = new byte[64];
        packet[0] = 0x40;
        var plaintext = new byte[64];
        Assert.IsFalse(protector.Open(packet, 10, null, out _, plaintext, out _), "a random tag must not authenticate");
        Assert.IsFalse(protector.OpenFrom(packet, 10, null, out _, plaintext, out _, out _));
        Assert.IsFalse(protector.ReadShortHeader(packet, 10, null, new byte[4], out _, out _, out _), "the unprotected header does not fit");

        var header = new byte[32];
        Assert.IsTrue(protector.ReadShortHeader(packet, 10, null, header, out int headerLength, out ulong number, out _), "header protection is not an authenticity check");
        Assert.IsFalse(protector.DecryptBody(packet, header, headerLength, number, plaintext, out _), "the recovered header still has to pass the packet tag");
        Assert.AreEqual(0, protector.Seal([], 4, 0, [1, 2, 3]), "a seal into an empty buffer must not report a packet");
        protector.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => protector.Open(packet, 10, null, out _, plaintext, out _));
    }

    [TestMethod]
    public void ReplayWindowKeepsReorderingInsideSixtyFourPacketsAndDropsTheRest()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsFalse(window.IsDuplicate(0), "an empty window has nothing to replay");
        Assert.IsTrue(window.TryAccept(10));
        Assert.IsFalse(window.IsDuplicate(11), "a newer packet is not a replay of an older one");
        Assert.IsTrue(window.IsDuplicate(10));
        Assert.IsTrue(window.TryAccept(9));
        Assert.IsFalse(window.TryAccept(9), "the same number is not accepted twice");
        Assert.IsTrue(window.TryAccept(10 + QuicPacketReplayWindow.Span));
        Assert.IsTrue(window.IsDuplicate(10), "a packet older than the window is discarded");
        window.Reset();
        Assert.IsFalse(window.IsDuplicate(10));
        Assert.IsNull(window.Largest);
    }

    [TestMethod]
    public void APeerConnectionIdLearnsItsResetTokenOnce()
    {
        var identity = new QuicIdentity();
        identity.AddPeer([0xAB]);
        var retire = new List<ulong>();
        byte[] token = new byte[16];
        token[0] = 0x44;
        Assert.IsTrue(identity.TryAddPeer(0, 0, [0xAB], token, retire, out ulong error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(0, retire.Count);

        Assert.IsFalse(identity.TryAddPeer(0, 0, [0xAB], new byte[16], retire, out error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error, "a second token for the same connection id is a protocol violation");
    }

    [TestMethod]
    public void ClientOptionsOutsideTheAdvertisedRangeFailBeforeASocketOpens()
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, 443);
        AssertRejected(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            MaxInboundBidirectionalStreams = -1,
        });
        AssertRejected(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            IdleTimeout = TimeSpan.FromMilliseconds(-1),
        });
        AssertRejected(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            KeepAliveInterval = TimeSpan.FromMilliseconds(-2),
        });
        AssertRejected(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            DefaultStreamErrorCode = -1,
        });
    }

    [TestMethod]
    public void AConfidentialityLimitOfZeroRefusesTheNextSeal()
    {
        using var update = new QuicKeyUpdate();
        update.SetLimits(confidentiality: 0, integrity: 1);
        Assert.IsFalse(update.PrepareSend(0, DateTimeOffset.UtcNow, 0, handshakeConfirmed: true, TimeSpan.Zero, out ulong error));
        Assert.AreEqual(QuicKeyUpdate.AeadLimitReached, error);
        update.InstallSend(new byte[16], QuicProtection.Initial);
        update.InstallRecv(new byte[8], QuicProtection.Initial);
        Assert.IsFalse(update.Ready, "a traffic secret shorter than 32 bytes was installed");
        update.Dispose();
        update.Dispose();
    }

    private static void AssertRejected(ManagedQuicClientConnectionOptions options)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            ManagedQuicConnection.ConnectAsync(options, cancel.Token).AsTask().GetAwaiter().GetResult();
            Assert.Fail("the option was accepted");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }
}
