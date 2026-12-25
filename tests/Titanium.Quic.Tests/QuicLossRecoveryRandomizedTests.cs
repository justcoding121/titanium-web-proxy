using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicLossRecoveryRandomizedTests
{
    private static readonly QuicPacketKind[] Kinds =
    [
        QuicPacketKind.Initial,
        QuicPacketKind.Handshake,
        QuicPacketKind.OneRtt,
        QuicPacketKind.ZeroRtt,
    ];

    [TestMethod]
    public void OldAndNewBookkeepingAgreeOnRandomizedSequences()
    {
        foreach (int seed in new[] { 1, 42, 20261224 })
        {
            Run(seed, steps: 5000);
        }
    }

    private static void Run(int seed, int steps)
    {
        Console.WriteLine($"QuicLossRecovery randomized comparison seed: {seed}");
        var random = new Random(seed);
        var pair = new Pair();
        var sent = new HashSet<ulong>[4];
        var sentValues = new List<ulong>[4];
        var next = new ulong[4];
        for (int i = 0; i < 4; i++)
        {
            sent[i] = [];
            sentValues[i] = [];
        }

        var clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (int step = 0; step < steps; step++)
        {
            clock += TimeSpan.FromMilliseconds(random.Next(0, 30));
            int action = random.Next(100);
            try
            {
                if (action < 30)
                {
                    Send(pair, random, sent, sentValues, next, Kinds[random.Next(Kinds.Length)], clock);
                }
                else if (action < 66)
                {
                    Ack(pair, random, sent, sentValues, next, Kinds[random.Next(Kinds.Length)], clock);
                }
                else if (action < 85)
                {
                    Timeout(pair, random, ref clock);
                }
                else if (action < 95)
                {
                    if (random.Next(2) == 0)
                    {
                        pair.DiscardInitial();
                        pair.DiscardHandshake();
                    }
                    else
                    {
                        pair.DiscardInitial();
                    }
                }
                else
                {
                    // A connection close tears down both handshake spaces and drains any queued retransmission.
                    pair.Close();
                    clock += TimeSpan.FromMilliseconds(random.Next(1, 50));
                }

                if (random.Next(50) == 0)
                {
                    pair.ConfirmHandshake();
                }

                pair.AssertSame(step, seed);
            }
            catch (AssertFailedException)
            {
                Console.WriteLine($"seed={seed} failed at step={step}");
                throw;
            }
        }

        pair.Close();
        pair.AssertSame(steps, seed);
    }

    private static void Send(
        Pair pair,
        Random random,
        HashSet<ulong>[] sent,
        List<ulong>[] sentValues,
        ulong[] next,
        QuicPacketKind kind,
        DateTimeOffset now)
    {
        int space = Space(kind);
        ulong sequence = next[space];
        ulong number;
        if (sequence <= 1 || random.Next(10) != 0)
        {
            number = sequence;
            next[space] = sequence + 1;
        }
        else
        {
            ulong candidate = (ulong)random.Next(0, (int)Math.Min(sequence, 500));
            int attempts = 0;
            while (sent[space].Contains(candidate) && attempts++ < 8)
            {
                candidate = (ulong)random.Next(0, (int)Math.Min(sequence, 500));
            }

            number = sent[space].Contains(candidate) ? sequence : candidate;
            if (number == sequence)
            {
                next[space] = sequence + 1;
            }
        }

        if (sent[space].Add(number))
        {
            sentValues[space].Add(number);
        }

        bool pmtu = random.Next(10) == 0;
        int bytes = random.Next(20) == 0 ? 0 : 1 + random.Next(1400);
        pair.Send(kind, number, bytes, now, pmtu);
    }

    private static void Ack(
        Pair pair,
        Random random,
        HashSet<ulong>[] sent,
        List<ulong>[] sentValues,
        ulong[] next,
        QuicPacketKind kind,
        DateTimeOffset now)
    {
        int space = Space(kind);
        if (sentValues[space].Count == 0)
        {
            return;
        }

        var ranges = new QuicAckRange[3];
        int count = 0;
        ulong largest = 0;
        ulong previousSmallest = 0;
        bool first = true;

        if (random.Next(10) == 0)
        {
            // An acknowledgement of a packet that was never sent.
            largest = next[space] + 5;
            ranges[0] = new QuicAckRange { Length = 0 };
            count = 1;
        }
        else
        {
            for (int r = 0; r < ranges.Length; r++)
            {
                ulong candidate = 0;
                if (first)
                {
                    candidate = sentValues[space][random.Next(sentValues[space].Count)];
                }
                else
                {
                    bool found = false;
                    for (int attempt = 0; attempt < 12; attempt++)
                    {
                        ulong value = sentValues[space][random.Next(sentValues[space].Count)];
                        if (value + 1 < previousSmallest)
                        {
                            candidate = value;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        break;
                    }
                }

                ulong runLow = candidate;
                while (runLow > 0 && sent[space].Contains(runLow - 1))
                {
                    runLow--;
                }

                ulong maxLength = candidate - runLow;
                int bound = (int)Math.Min(maxLength, 16);
                ulong length = (ulong)random.Next(0, bound + 1);
                ulong start = candidate - length;
                if (first)
                {
                    largest = candidate;
                    ranges[0] = new QuicAckRange { Length = length };
                }
                else
                {
                    ranges[count] = new QuicAckRange
                    {
                        Gap = previousSmallest - candidate - 2,
                        Length = length,
                    };
                }

                previousSmallest = start;
                count++;
                first = false;
                if (random.Next(2) == 0)
                {
                    break;
                }
            }
        }

        TimeSpan delay = TimeSpan.FromMilliseconds(random.Next(0, 30));
        bool grow = random.Next(2) == 0;
        pair.Ack(kind, largest, delay, ranges, count, now, grow);
    }

    private static void Timeout(Pair pair, Random random, ref DateTimeOffset clock)
    {
        if (pair.Timeout is not DateTimeOffset due)
        {
            return;
        }

        if (due <= clock + TimeSpan.FromMilliseconds(250) && random.Next(4) != 0)
        {
            if (due > clock)
            {
                clock = due + TimeSpan.FromMilliseconds(random.Next(0, 5));
            }

            pair.TimeoutAt(clock);
        }
    }

    private static int Space(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.Handshake)
        {
            return 1;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            return 2;
        }

        if (kind == QuicPacketKind.ZeroRtt)
        {
            return 3;
        }

        return 0;
    }

    private sealed class Pair
    {
        private readonly QuicBufferCache _newCache = new();
        private readonly QuicBufferCache _oldCache = new();
        private readonly QuicLossRecovery _new;
        private readonly ReferenceQuicLossRecovery _old;

        internal Pair()
        {
            _new = new QuicLossRecovery(new QuicNewReno(), _newCache);
            _old = new ReferenceQuicLossRecovery(new QuicNewReno(), _oldCache);
        }

        internal DateTimeOffset? Timeout => _new.Timeout;

        internal void Send(QuicPacketKind kind, ulong number, int bytes, DateTimeOffset sent, bool pmtu)
        {
            _new.OnPacketSent(kind, number, bytes, sent, Payload(_newCache), new QuicLossRecovery.SentTail(pmtu));
            _old.OnPacketSent(kind, number, bytes, sent, Payload(_oldCache), new ReferenceQuicLossRecovery.SentTail(pmtu));
        }

        internal void Ack(QuicPacketKind kind, ulong largest, TimeSpan delay, QuicAckRange[] ranges, int count, DateTimeOffset now, bool grow)
        {
            bool newResult = _new.OnAck(kind, largest, delay, ranges, count, now, grow);
            bool oldResult = _old.OnAck(kind, largest, delay, ranges, count, now, grow);
            Assert.AreEqual(oldResult, newResult, "OnAck result");
        }

        internal void TimeoutAt(DateTimeOffset now)
        {
            _new.OnTimeout(now);
            _old.OnTimeout(now);
            Drain(_new.Pending, _newCache);
            Drain(_old.Pending, _oldCache);
        }

        internal void DiscardInitial()
        {
            _new.DiscardInitial();
            _old.DiscardInitial();
        }

        internal void DiscardHandshake()
        {
            _new.DiscardHandshake();
            _old.DiscardHandshake();
        }

        internal void Close()
        {
            _new.DiscardInitial();
            _new.DiscardHandshake();
            _old.DiscardInitial();
            _old.DiscardHandshake();
            Drain(_new.Pending, _newCache);
            Drain(_old.Pending, _oldCache);
        }

        internal void ConfirmHandshake()
        {
            _new.HandshakeConfirmed = true;
            _old.HandshakeConfirmed = true;
        }

        private static QuicPlaintextSpans Payload(QuicBufferCache cache) =>
            QuicPlaintextSpans.FromCopy(cache, new byte[] { 0x01 }, 1, pooled: false);

        private static void Drain(List<QuicRetransmit> pending, QuicBufferCache cache)
        {
            for (int i = 0; i < pending.Count; i++)
            {
                QuicRetransmit entry = pending[i];
                if (entry.ReleaseAfterSeal)
                {
                    entry.Payload?.Release(cache);
                }
            }

            pending.Clear();
        }

        internal void AssertSame(int step, int seed)
        {
            string at = $"seed {seed}, step {step}";
            foreach (QuicPacketKind kind in Kinds)
            {
                Assert.AreEqual(_old.LargestAcked(kind), _new.LargestAcked(kind), $"{at}: LargestAcked({kind})");
            }

            Assert.AreEqual(_old.DeclaredLost, _new.DeclaredLost, $"{at}: DeclaredLost");
            Assert.AreEqual(_old.InFlight, _new.InFlight, $"{at}: InFlight");
            Assert.AreEqual(_old.Timeout, _new.Timeout, $"{at}: Timeout");
            Assert.AreEqual(_old.SmoothedRtt, _new.SmoothedRtt, $"{at}: SmoothedRtt");
            Assert.AreEqual(_old.HasRoundTripSample, _new.HasRoundTripSample, $"{at}: HasRoundTripSample");
            Assert.AreEqual(_old.CurrentProbeTimeout(), _new.CurrentProbeTimeout(), $"{at}: CurrentProbeTimeout");
            Assert.AreEqual(_old.CongestionWindow, _new.CongestionWindow, $"{at}: CongestionWindow");
            Assert.AreEqual(_old.BytesInFlight, _new.BytesInFlight, $"{at}: BytesInFlight");
            Assert.AreEqual(_old.PtoCount, _new.PtoCount, $"{at}: PtoCount");
            Assert.AreEqual(_old.DatagramProbePending, _new.DatagramProbePending, $"{at}: DatagramProbePending");
            Assert.AreEqual(_newCache.SpanPoolCountForTest, _oldCache.SpanPoolCountForTest, $"{at}: pooled span count");
            Assert.AreEqual(_newCache.CountForTest, _oldCache.CountForTest, $"{at}: pooled buffer count");
            AssertLists(_old.AckedPmtu, _new.AckedPmtu, $"{at}: AckedPmtu");
            AssertLists(_old.LostPmtu, _new.LostPmtu, $"{at}: LostPmtu");
            Assert.AreEqual(_old.Pending.Count, _new.Pending.Count, $"{at}: Pending.Count");
            for (int i = 0; i < _new.Pending.Count; i++)
            {
                QuicRetransmit a = _old.Pending[i];
                QuicRetransmit b = _new.Pending[i];
                Assert.AreEqual(a.Kind, b.Kind, $"{at}: Pending[{i}].Kind");
                Assert.AreEqual(a.ReleaseAfterSeal, b.ReleaseAfterSeal, $"{at}: Pending[{i}].ReleaseAfterSeal");
                Assert.AreEqual(a.Payload?.TotalLength, b.Payload?.TotalLength, $"{at}: Pending[{i}].Payload");
            }
        }

        private static void AssertLists(List<ulong> oldList, List<ulong> newList, string message)
        {
            Assert.AreEqual(oldList.Count, newList.Count, message + ".Count");
            for (int i = 0; i < oldList.Count; i++)
            {
                Assert.AreEqual(oldList[i], newList[i], $"{message}[{i}]");
            }
        }
    }
}
