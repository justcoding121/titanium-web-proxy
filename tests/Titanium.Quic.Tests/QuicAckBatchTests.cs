using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicAckBatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void AcknowledgementsInOrderMatchTheReferenceModel()
    {
        RunAgainstModel(
        [
            Contiguous(0),
            Contiguous(1),
            Contiguous(2),
            Contiguous(3),
            Contiguous(4),
        ]);
    }

    [TestMethod]
    public void AcknowledgementsWithGapsMatchTheReferenceModel()
    {
        RunAgainstModel(
        [
            Ack(2, extra: [0]),
            Ack(4, extra: [2]),
        ]);
    }

    [TestMethod]
    public void DuplicateAcknowledgementsMatchTheReferenceModel()
    {
        RunAgainstModel(
        [
            Contiguous(1),
            Contiguous(1),
            Contiguous(3),
            Contiguous(3),
        ]);
    }

    [TestMethod]
    public void OverlappingAcknowledgementsMatchTheReferenceModel()
    {
        RunAgainstModel(
        [
            Contiguous(2),
            Contiguous(4),
            Contiguous(5),
        ]);
    }

    private static void RunAgainstModel(AckStep[] steps)
    {
        const int packets = 8;
        const int bytes = 1200;
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        var spans = new QuicPlaintextSpans[packets];
        var copies = new byte[packets][];
        var model = new FlightModel(packets, bytes);

        for (int i = 0; i < packets; i++)
        {
            copies[i] = buffers.Rent(64);
            copies[i].AsSpan().Clear();
            copies[i].AsSpan(0, 64).Fill((byte)(i + 1));
            spans[i] = QuicPlaintextSpans.FromCopy(buffers, copies[i], 64, pooled: true);
            loss.OnPacketSent(QuicPacketKind.OneRtt, (ulong)i, bytes, Now, spans[i]);
        }

        Assert.AreEqual(packets, loss.InFlight);
        Assert.AreEqual(packets * bytes, loss.BytesInFlight);
        int cachedAfterSend = buffers.CountForTest;

        foreach (AckStep step in steps)
        {
            QuicAckRange[] ranges = Encode(step);
            Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, step.Largest, TimeSpan.Zero, ranges, ranges.Length, Now));
            model.Apply(step);
            Assert.AreEqual(model.Remaining, loss.InFlight, "remaining packets after largest " + step.Largest);
            Assert.AreEqual(model.BytesInFlight, loss.BytesInFlight, "bytes in flight after largest " + step.Largest);
            Assert.AreEqual(cachedAfterSend + model.Released, buffers.CountForTest, "released buffers after largest " + step.Largest);

            for (int i = 0; i < packets; i++)
            {
                if (model.WasAcked(i))
                {
                    Assert.IsNull(spans[i].HeaderBuffer, "acked packet " + i + " released its buffer");
                    AssertFullyZero(copies[i], "acked packet " + i);
                }
                else if (model.StillInFlight(i))
                {
                    Assert.IsNotNull(spans[i].HeaderBuffer, "packet " + i + " is still in flight");
                    Assert.AreEqual((byte)(i + 1), copies[i][0], "in-flight packet " + i + " kept its copy");
                }
                else
                {
                    Assert.IsNotNull(spans[i].HeaderBuffer, "lost packet " + i + " kept its copy until retransmission");
                    Assert.AreEqual((byte)(i + 1), copies[i][0], "lost packet " + i + " was not cleared");
                }
            }
        }
    }

    private static AckStep Ack(ulong largest, ulong[]? extra = null) => new(largest, extra ?? []);

    private static AckStep Contiguous(ulong largest)
    {
        var extra = new ulong[largest];
        for (ulong i = 0; i < largest; i++)
        {
            extra[i] = i;
        }

        return new AckStep(largest, extra);
    }

    private static QuicAckRange[] Encode(AckStep step)
    {
        var acked = new HashSet<ulong> { step.Largest };
        foreach (ulong number in step.Extra)
        {
            acked.Add(number);
        }

        ulong cursor = step.Largest;
        ulong firstLength = 0;
        while (cursor > 0 && acked.Contains(cursor - 1))
        {
            firstLength++;
            cursor--;
        }

        var ranges = new List<QuicAckRange> { new() { Length = firstLength } };
        ulong smallest = step.Largest - firstLength;
        while (smallest > 0)
        {
            ulong probe = smallest - 1;
            while (probe > 0 && !acked.Contains(probe))
            {
                probe--;
            }

            if (!acked.Contains(probe))
            {
                break;
            }

            ulong rangeLargest = probe;
            ulong length = 0;
            while (rangeLargest > 0 && acked.Contains(rangeLargest - 1))
            {
                length++;
                rangeLargest--;
            }

            ulong gap = smallest - (rangeLargest + length) - 2;
            ranges.Add(new QuicAckRange { Gap = gap, Length = length });
            smallest = rangeLargest;
        }

        return [.. ranges];
    }

    private static void AssertFullyZero(byte[] buffer, string message)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            Assert.AreEqual(0, buffer[i], message + " buffer byte " + i);
        }
    }

    private readonly struct AckStep
    {
        internal AckStep(ulong largest, ulong[] extra)
        {
            Largest = largest;
            Extra = extra;
        }

        internal ulong Largest { get; }

        internal ulong[] Extra { get; }
    }

    private sealed class FlightModel
    {
        private readonly bool[] _inFlight;
        private readonly bool[] _acked;
        private readonly int _bytes;

        internal FlightModel(int packets, int bytes)
        {
            _inFlight = new bool[packets];
            _acked = new bool[packets];
            _bytes = bytes;
            Array.Fill(_inFlight, true);
            Remaining = packets;
            BytesInFlight = packets * bytes;
        }

        internal int Remaining { get; private set; }

        internal long BytesInFlight { get; private set; }

        internal int Released { get; private set; }

        internal bool WasAcked(int number) => _acked[number];

        internal bool StillInFlight(int number) => _inFlight[number];

        internal void Apply(AckStep step)
        {
            var acked = new HashSet<ulong> { step.Largest };
            foreach (ulong number in step.Extra)
            {
                acked.Add(number);
            }

            for (int i = 0; i < _inFlight.Length; i++)
            {
                if (!_inFlight[i] || !acked.Contains((ulong)i))
                {
                    continue;
                }

                _inFlight[i] = false;
                _acked[i] = true;
                Remaining--;
                BytesInFlight -= _bytes;
                Released++;
            }

            for (int i = 0; i < _inFlight.Length; i++)
            {
                if (!_inFlight[i] || (ulong)i + 3 > step.Largest)
                {
                    continue;
                }

                _inFlight[i] = false;
                Remaining--;
                BytesInFlight -= _bytes;
            }
        }
    }
}
