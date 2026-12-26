using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicVarIntTests
{
    [TestMethod]
    public void BoundariesRoundTripInTheShortestForm()
    {
        AssertRoundTrip(0, 1);
        AssertRoundTrip(63, 1);
        AssertRoundTrip(64, 2);
        AssertRoundTrip(16_383, 2);
        AssertRoundTrip(16_384, 4);
        AssertRoundTrip(1_073_741_823, 4);
        AssertRoundTrip(1_073_741_824, 8);
        AssertRoundTrip(QuicVarInt.MaxValue, 8);
    }

    [TestMethod]
    public void SizeMatchesTheShortestEncodingAtEveryBoundary()
    {
        Assert.AreEqual(1, QuicVarInt.Length(0));
        Assert.AreEqual(1, QuicVarInt.Length(63));
        Assert.AreEqual(2, QuicVarInt.Length(64));
        Assert.AreEqual(2, QuicVarInt.Length(16_383));
        Assert.AreEqual(4, QuicVarInt.Length(16_384));
        Assert.AreEqual(4, QuicVarInt.Length(1_073_741_823));
        Assert.AreEqual(8, QuicVarInt.Length(1_073_741_824));
        Assert.AreEqual(8, QuicVarInt.Length(QuicVarInt.MaxValue));
        Assert.AreEqual(QuicVarInt.Length(64), QuicVarInt.Size(64));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuicVarInt.Length(QuicVarInt.MaxValue + 1));
    }

    [TestMethod]
    public void LongerEncodingStillDecodes()
    {
        byte[] encoded = [0x40, 0x19];
        Assert.IsTrue(QuicVarInt.TryDecode(encoded, out ulong value, out int consumed));
        Assert.AreEqual(25UL, value);
        Assert.AreEqual(2, consumed);
    }

    [TestMethod]
    public void TruncatedBufferDoesNotDecode()
    {
        Assert.IsFalse(QuicVarInt.TryDecode([], out _, out _));
        Assert.IsFalse(QuicVarInt.TryDecode([0x40], out _, out _));
        Assert.IsFalse(QuicVarInt.TryDecode([0x80, 0x00, 0x00], out _, out _));
        Assert.IsFalse(QuicVarInt.TryDecode([0xC0, 0, 0, 0, 0, 0, 0], out _, out _));
    }

    [TestMethod]
    public void ValuePastTheMaximumIsRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuicVarInt.Encode(QuicVarInt.MaxValue + 1, new byte[8]));
    }

    [TestMethod]
    public void EncodeFitsTheExactLength()
    {
        AssertExact(64, 2);
        AssertExact(16_384, 4);
        AssertExact(1_073_741_824, 8);
    }

    [TestMethod]
    public void ShortDestinationWritesNothing()
    {
        var destination = new byte[1];
        Assert.AreEqual(0, QuicVarInt.Encode(64, destination));
        Assert.AreEqual(0, destination[0]);
    }

    private static void AssertExact(ulong value, int length)
    {
        byte[] exact = new byte[length];
        Assert.AreEqual(length, QuicVarInt.Encode(value, exact));
        Assert.AreEqual(0, QuicVarInt.Encode(value, exact.AsSpan(0, length - 1)));
        Assert.IsTrue(QuicVarInt.TryDecode(exact, out ulong decoded, out int consumed));
        Assert.AreEqual(value, decoded);
        Assert.AreEqual(length, consumed);
    }

    private static void AssertRoundTrip(ulong value, int expectedLength)
    {
        var buffer = new byte[8];
        int written = QuicVarInt.Encode(value, buffer);
        Assert.AreEqual(expectedLength, written);
        Assert.IsTrue(QuicVarInt.TryDecode(buffer.AsSpan(0, written), out ulong decoded, out int consumed));
        Assert.AreEqual(value, decoded);
        Assert.AreEqual(written, consumed);
    }
}
