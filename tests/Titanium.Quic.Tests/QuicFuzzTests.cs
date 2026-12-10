using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicFuzzTests
{
    private static readonly byte[][] PacketSeeds =
    [
        [0x80],
        [0xC0, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00],
        [0x40, 0x01, 0x02, 0x03, 0x04],
        [0x00],
    ];

    private static readonly byte[][] FrameSeeds =
    [
        [0x00],
        [0x01],
        [0x02, 0x00, 0x00, 0x00, 0x00],
        [0x06, 0x00, 0x00, 0x00],
        [0xFF],
    ];

    [TestMethod]
    public void PacketAndFrameSeedsDoNotThrow()
    {
        var random = new Random(9000);
        int packets = 0;
        int rejected = 0;
        foreach (byte[] seed in PacketSeeds)
        {
            rejected += Exercise(seed);
            for (int length = 0; length <= seed.Length; length++)
            {
                rejected += Exercise(seed.AsSpan(0, length).ToArray());
            }

            for (int i = 0; i < 16; i++)
            {
                byte[] mutant = (byte[])seed.Clone();
                mutant[random.Next(mutant.Length)] ^= (byte)(1 << random.Next(8));
                rejected += Exercise(mutant);
            }

            packets++;
        }

        int frames = 0;
        foreach (byte[] seed in FrameSeeds)
        {
            frames += ExerciseFrames(seed);
            byte[] mutant = (byte[])seed.Clone();
            mutant[0] ^= 0x7F;
            frames += ExerciseFrames(mutant);
        }

        Assert.AreEqual(PacketSeeds.Length, packets);
        Assert.IsTrue(rejected > 0, "truncated datagrams must fail to parse");
        Assert.IsFalse(QuicDatagramReader.TryParse([], 8, out _));
        Assert.IsTrue(frames < 1000, "frame seeds did not terminate");
    }

    private static int Exercise(byte[] datagram)
    {
        bool parsed = QuicDatagramReader.TryParse(datagram, 8, out _);
        if (datagram.Length < 7)
        {
            Assert.IsFalse(parsed);
        }

        ExerciseFrames(datagram);
        return parsed ? 0 : 1;
    }

    private static int ExerciseFrames(byte[] payload)
    {
        var reader = new QuicFrameReader(payload, QuicPacketKind.OneRtt);
        var ranges = new QuicAckRange[32];
        int frames = 0;
        while (reader.TryNext(ranges, out _))
        {
            frames++;
        }

        return frames;
    }
}
