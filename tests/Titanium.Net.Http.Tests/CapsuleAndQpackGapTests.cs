using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;

namespace Titanium.Net.Http.Tests;

/// <summary>Capsule framing and QPACK block reuse that the request path does not reach.</summary>
[TestClass]
public sealed class CapsuleAndQpackGapTests
{
    [TestMethod]
    public void ReaderRejectsANonPositiveLimit()
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new CapsuleReader(0, 8));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new CapsuleReader(8, 0));
    }

    [TestMethod]
    public void WriterReportsABufferThatCannotHoldTheCapsule()
    {
        Assert.AreEqual(-1, CapsuleReader.WriteDatagram([], [1, 2, 3]));
        Assert.AreEqual(-1, CapsuleReader.WriteVarint(Span<byte>.Empty, 1));
        Span<byte> one = stackalloc byte[1];
        Assert.AreEqual(-1, CapsuleReader.WriteVarint(one, 100));
        Span<byte> four = stackalloc byte[4];
        Assert.AreEqual(2, CapsuleReader.WriteVarint(four, 100));
        Assert.AreEqual(4, CapsuleReader.WriteVarint(four, 20_000));
        Span<byte> eight = stackalloc byte[8];
        Assert.AreEqual(8, CapsuleReader.WriteVarint(eight, 2_000_000_000L));
    }

    [TestMethod]
    public void ASplitVarintIsCompletedByTheNextSlice()
    {
        var reader = new CapsuleReader();
        int delivered = 0;
        Span<byte> encoded = stackalloc byte[16];
        int length = CapsuleReader.WriteDatagram(encoded, [9, 8, 7]);
        reader.Feed(encoded[..1], _ => delivered++);
        Assert.AreEqual(0, delivered);
        reader.Feed(encoded[1..length], payload =>
        {
            delivered++;
            CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, payload.ToArray());
        });
        Assert.AreEqual(1, delivered);
    }

    [TestMethod]
    public void EmptyUnknownAndOversizedCapsulesAreCounted()
    {
        var reader = new CapsuleReader(maxCapsuleBytes: 8, maxDatagramBytes: 4);
        int unknown = 0;
        int delivered = 0;
        reader.OnUnknownCapsule = (_, _) => unknown++;
        Span<byte> bytes = stackalloc byte[32];
        int at = 0;
        at += CapsuleReader.WriteVarint(bytes[at..], 7);
        at += CapsuleReader.WriteVarint(bytes[at..], 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 1);
        bytes[at++] = 0x40;
        at += CapsuleReader.WriteVarint(bytes[at..], 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 2);
        bytes[at++] = 1;
        bytes[at++] = 2;
        at += CapsuleReader.WriteVarint(bytes[at..], 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 6);
        bytes[at++] = 0;
        for (int i = 0; i < 5; i++)
        {
            bytes[at++] = 9;
        }

        reader.Feed(bytes[..at], _ => delivered++);
        Assert.AreEqual(1, unknown);
        Assert.AreEqual(0, delivered);
        Assert.IsTrue(reader.Dropped >= 3);
    }

    [TestMethod]
    public void AnOversizedCapsuleIsSkippedAndTheNextOneIsDelivered()
    {
        var reader = new CapsuleReader(maxCapsuleBytes: 4, maxDatagramBytes: 8);
        int delivered = 0;
        Span<byte> bytes = stackalloc byte[24];
        int at = CapsuleReader.WriteVarint(bytes, 0);
        at += CapsuleReader.WriteVarint(bytes[at..], 6);
        for (int i = 0; i < 6; i++)
        {
            bytes[at++] = 1;
        }

        at += CapsuleReader.WriteDatagram(bytes[at..], [4]);
        reader.Feed(bytes[..1], _ => delivered++);
        reader.Feed(bytes[1..at], payload =>
        {
            delivered++;
            Assert.AreEqual(1, payload.Length);
            Assert.AreEqual(4, payload[0]);
        });
        Assert.AreEqual(1, delivered);
        Assert.IsTrue(reader.Dropped >= 1);
    }

    [TestMethod]
    public void ARentedBlockCanBeReusedAndExtended()
    {
        QpackEncoder.ResponseBlockBuilder first = QpackEncoder.RentResponseBlockBuilder(200, null);
        first.AddHeader("cache-control", "no-store");
        byte[] block = first.Finish();
        first.Dispose();
        first.Dispose();
        using QpackEncoder.ResponseBlockBuilder second = QpackEncoder.RentResponseBlockBuilder(204, null);
        Assert.ThrowsException<ArgumentException>(() => QpackEncoder.AppendLiteralHeader([0], "x-trace", "1"));
        byte[] named = QpackEncoder.AppendLiteralHeader(block, "content-type", "text/plain");
        byte[] custom = QpackEncoder.AppendLiteralHeader(block, "x-trace", "1");
        Assert.IsTrue(named.Length > block.Length);
        Assert.IsTrue(custom.Length > block.Length);
        _ = second;
    }

    [TestMethod]
    public void AltSvcIgnoresAHeaderThatIsNotAnH3Advertisement()
    {
        var cache = new AltSvcCache();
        var origin = new Uri("https://127.0.0.1/tcp");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        cache.Note(origin, "h2=\":443\"", now);
        cache.Note(origin, "h3=:443", now);
        cache.Note(origin, "h3=\":443", now);
        cache.Note(origin, "h3=\"\"", now);
        cache.Note(origin, "h3=\"other.example:443\"", now);
        Assert.IsFalse(cache.TryGet(origin, now, out _));
    }
}
