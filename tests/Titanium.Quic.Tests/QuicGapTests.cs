using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// Frame, identity, and flow branches the connection tests do not reach: non-minimal
/// encodings, illegal ACK ranges, connection-id retirement, and a stream that was never opened.
/// </summary>
[TestClass]
public sealed class QuicGapTests
{
    [TestMethod]
    public void FrameDecodeRejectsEmptyTruncatedAndIllegalPayloads()
    {
        AssertRejects([], QuicPacketKind.OneRtt, QuicFrameReader.ProtocolViolation);
        AssertRejects([0x01], QuicPacketKind.Retry, QuicFrameReader.ProtocolViolation);
        AssertRejects([0x02], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x02, 0x01, 0x00, 0x00, 0x05], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x02, 0x05, 0x00, 0x01, 0x01, 0x0A, 0x00], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x40, 0x01], QuicPacketKind.OneRtt, QuicFrameReader.ProtocolViolation);
        AssertRejects([0x80, 0x00, 0x00, 0x40], QuicPacketKind.OneRtt, QuicFrameReader.ProtocolViolation);
        AssertRejects([0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x4E, 0x20], QuicPacketKind.OneRtt, QuicFrameReader.ProtocolViolation);
        AssertRejects([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x02, 0x00, 0x05, 0x01], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x04], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x0C, 0x00], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x06, 0x00, 0x05], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x18], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x18, 0x01, 0x00, 0x00], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x1C], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);
        AssertRejects([0x1D], QuicPacketKind.OneRtt, QuicFrameReader.FrameEncodingError);

        var ranges = new QuicAckRange[4];
        var reader = new QuicFrameReader([0x04], QuicPacketKind.OneRtt);
        Assert.IsFalse(reader.TryNext(ranges, out _));
        Assert.IsFalse(reader.TryNext(ranges, out _));
        Assert.AreEqual(QuicFrameReader.FrameEncodingError, reader.Error);
    }

    [TestMethod]
    public void FrameWriterRejectsAFrameThatDoesNotFit()
    {
        var ack = new QuicFrame { Kind = QuicFrameKind.Ack, AckRangeCount = 0 };
        Assert.AreEqual(0, QuicFrameWriter.Write(in ack, [], new byte[32]));

        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            HasLength = true,
            Offset = 1,
            StreamId = 0,
            Data = [1, 2, 3],
        };
        Assert.AreEqual(0, QuicFrameWriter.Write(in stream, [], new byte[3]));

        var challenge = new QuicFrame { Kind = QuicFrameKind.PathChallenge, Data = [1] };
        Assert.AreEqual(0, QuicFrameWriter.Write(in challenge, [], new byte[16]));

        var close = new QuicFrame { Kind = QuicFrameKind.ConnectionClose, ErrorCode = 1 };
        Assert.AreEqual(0, QuicFrameWriter.Write(in close, [], new byte[1]));
    }

    [TestMethod]
    public void IdentityRetirementAndResetTokensFollowTheActiveLimit()
    {
        var identity = new QuicIdentity();
        Assert.IsFalse(identity.Owns([1, 2, 3, 4]));
        Assert.IsNull(identity.LongestOwnedPrefix([1, 2, 3, 4]));
        Assert.IsFalse(identity.TryRetire(0, out ulong error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error);

        identity.AddIssued([0xA1]);
        identity.AddIssued([0xA2, 0xA2]);
        Assert.IsTrue(identity.Owns([0xA1]));
        CollectionAssert.AreEqual(new byte[] { 0xA2, 0xA2 }, identity.LongestOwnedPrefix([0xA2, 0xA2, 0x00]));
        Assert.IsFalse(identity.TryRetire(9, out error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error);
        Assert.IsTrue(identity.TryRetire(0, out error));
        Assert.AreEqual(0UL, error);
        Assert.IsFalse(identity.Owns([0xA1]));
        Assert.IsNull(identity.LongestOwnedPrefix([0xA1, 0x00]));
        Assert.IsTrue(identity.TryRetire(0, out error));
        Assert.IsFalse(identity.TryRetire(1, out error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error);

        identity.AddPeer([]);
        identity.AddPeer([0xB1]);
        identity.AddPeer([0xB1]);
        identity.RememberResetToken([], new byte[16]);
        identity.RememberResetToken([0xB1], [1]);
        var token = new byte[16];
        token[0] = 0x44;
        identity.RememberResetToken([0xB1], token);
        identity.RememberResetToken([0xB1], token);
        identity.RememberResetToken([0xB2], token);
        Assert.IsFalse(identity.MatchesReset(new byte[10]));

        var peers = new QuicIdentity();
        var retire = new List<ulong>();
        Assert.IsTrue(peers.TryAddPeer(0, 0, [0xC0], [0x01], retire, out error));
        Assert.IsFalse(peers.TryAddPeer(0, 0, [0xC1], [0x01], retire, out error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error);
        Assert.IsTrue(peers.TryAddPeer(1, 1, [0xC2], [0x02], retire, out error));
        Assert.IsTrue(retire.Contains(0UL));

        var limited = new QuicIdentity();
        var limitedRetire = new List<ulong>();
        for (ulong sequence = 0; sequence < 9; sequence++)
        {
            bool added = limited.TryAddPeer(sequence, 0, [(byte)(0xD0 + sequence)], [(byte)sequence], limitedRetire, out error);
            if (sequence < 8)
            {
                Assert.IsTrue(added, sequence.ToString());
            }
            else
            {
                Assert.IsFalse(added);
                Assert.AreEqual(QuicIdentity.ConnectionIdLimitError, error);
            }
        }
    }

    [TestMethod]
    public void AMissingStreamHasNothingToDeliver()
    {
        var flow = new QuicFlow();
        flow.PeekDelivery(4, out int available, out bool fin, out bool reset);
        Assert.AreEqual(0, available);
        Assert.IsFalse(fin);
        Assert.IsFalse(reset);
        Assert.AreEqual(0, flow.NewlyDelivered(4));
        Assert.AreEqual(0, flow.TakeNewDelivery(4, new byte[8], out fin, out reset));

        flow.SetLocal(Parameters(), client: true);
        flow.SetPeer(Parameters());
        Assert.IsTrue(flow.AcceptStream(1, 0, [9, 8, 7], out ulong error));
        Assert.AreEqual(0UL, error);
        flow.PeekDelivery(1, out available, out fin, out _);
        Assert.AreEqual(3, available);
        Assert.IsFalse(fin);
        var taken = new byte[2];
        Assert.AreEqual(2, flow.TakeNewDelivery(1, taken, out fin, out _));
        CollectionAssert.AreEqual(new byte[] { 9, 8 }, taken);
        Assert.IsFalse(fin);
    }

    private static void AssertRejects(byte[] payload, QuicPacketKind packet, ulong error)
    {
        var ranges = new QuicAckRange[4];
        var reader = new QuicFrameReader(payload, packet);
        Assert.IsFalse(reader.TryNext(ranges, out _));
        Assert.AreEqual(error, reader.Error, Convert.ToHexString(payload));
    }

    private static QuicTransportParameters Parameters()
    {
        return new QuicTransportParameters
        {
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
    }
}
