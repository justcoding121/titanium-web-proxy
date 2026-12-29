using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class Http3BulkDataFramingTests
{
    [TestMethod]
    [DataRow(63, 2)]
    [DataRow(64, 3)]
    [DataRow(16383, 3)]
    [DataRow(16384, 5)]
    [DataRow(H3DataWire.MaxPayload, 5)]
    public void DataHeader_SitsInFrontOfThePayload(int length, int headerLength)
    {
        var payload = Payload(length);
        var frame = Frame(payload);
        Assert.AreEqual(headerLength, H3DataWire.HeaderReserve - frame.Start);
        Assert.AreEqual(headerLength + length, frame.Length);
        AssertFrame(frame.Bytes, payload);
    }

    [TestMethod]
    public void SixtyFourKibibytes_AndLarger_StreamInSohChunks()
    {
        var actual1 = H3DataWire.BufferBytes;
        Assert.AreEqual(65536, actual1);
        var actual2 = H3DataWire.MaxPayload;
        Assert.AreEqual(65526, actual2);
        Assert.IsTrue(actual1 < 85000);
        var rented = ArrayPool<byte>.Shared.Rent(H3DataWire.BufferBytes);
        try
        {
            Assert.AreEqual(65536, rented.Length);
            Assert.IsTrue(rented.Length < 85000);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        AssertRoundTrip(65536, expectedChunks: 2);
        AssertRoundTrip((64 * 1024) + 100, expectedChunks: 2);
        AssertRoundTrip(H3DataWire.MaxPayload + H3DataWire.MaxPayload + 1, expectedChunks: 3);
    }

    private static void AssertRoundTrip(int length, int expectedChunks)
    {
        var payload = Payload(length);
        var offset = 0;
        var chunks = 0;
        var rebuilt = new byte[length];
        while (offset < length)
        {
            var want = Math.Min(H3DataWire.MaxPayload, length - offset);
            var frame = Frame(payload.AsSpan(offset, want));
            Assert.IsTrue(want <= H3DataWire.MaxPayload);
            Assert.IsTrue(frame.Length <= H3DataWire.BufferBytes);
            AssertFrame(frame.Bytes, payload.AsSpan(offset, want));
            payload.AsSpan(offset, want).CopyTo(rebuilt.AsSpan(offset));
            offset += want;
            chunks++;
        }

        Assert.AreEqual(expectedChunks, chunks);
        CollectionAssert.AreEqual(payload, rebuilt);
    }

    private static byte[] Payload(int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i * 17 + 3);
        return payload;
    }

    private static (int Start, int Length, byte[] Bytes) Frame(ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[H3DataWire.BufferBytes];
        payload.CopyTo(buffer.AsSpan(H3DataWire.HeaderReserve));
        var start = H3DataWire.PrefixDataHeader(buffer, payload.Length);
        var length = H3DataWire.HeaderReserve - start + payload.Length;
        var bytes = buffer.AsSpan(start, length).ToArray();
        return (start, length, bytes);
    }

    private static void AssertFrame(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> payload)
    {
        Assert.IsTrue(Http3VarInt.TryRead(frame, out var type, out var typeLen));
        Assert.AreEqual(Http3FrameType.Data, type);
        Assert.IsTrue(Http3VarInt.TryRead(frame[typeLen..], out var declared, out var lengthLen));
        Assert.AreEqual(payload.Length, (int)declared);
        Assert.IsTrue(frame.Slice(typeLen + lengthLen, payload.Length).SequenceEqual(payload));
        Assert.AreEqual(typeLen + lengthLen + payload.Length, frame.Length);
    }
}
