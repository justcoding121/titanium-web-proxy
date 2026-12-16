using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;

namespace Titanium.Http3.Tests;

/// <summary>
///     The in-place frame header read. A frame header is two variable-length integers, and the buffered read path decoded
///     them straight out of the read buffer so a frame costs no rent and no second decode of the same bytes.
/// </summary>
[TestClass]
public sealed class Http3FrameHeaderReadTests
{
    [TestMethod]
    public void AOneByteTypeAndLengthAreReadInPlace()
    {
        // HEADERS (0x01) with a two-byte length is the shape every request and response begins with.
        byte[] header = [0x01, 0x40, 0x2A];
        Assert.IsTrue(Http3FrameCodec.ReadFrameHeader(header, out ulong type, out ulong length, out int consumed));
        Assert.AreEqual((ulong)Http3FrameType.Headers, type);
        Assert.AreEqual(42UL, length);
        Assert.AreEqual(3, consumed);
    }

    [TestMethod]
    public void AnEightByteTypeAndALongLengthAreBothRead()
    {
        Span<byte> header = stackalloc byte[Http3FrameCodec.MaxHeaderBytes];
        int typeBytes = Http3VarInt.Write(header, 0x3FFFFFFFFFFFFFFF);
        int lengthBytes = Http3VarInt.Write(header[typeBytes..], (ulong)Http3VarInt.Max8ByteValue);
        int wrote = typeBytes + lengthBytes;

        Assert.IsTrue(Http3FrameCodec.ReadFrameHeader(header[..wrote], out ulong type, out ulong length, out int consumed));
        Assert.AreEqual(0x3FFFFFFFFFFFFFFFUL, type);
        Assert.AreEqual(Http3VarInt.Max8ByteValue, length);
        Assert.AreEqual(wrote, consumed);
        Assert.AreEqual(Http3FrameCodec.MaxHeaderBytes, wrote, "an eight-byte type plus an eight-byte length is the whole header");
    }

    [TestMethod]
    public void APartialHeaderIsReportedIncompleteRatherThanMisread()
    {
        // Only the type is buffered. The caller appends more bytes and asks again; it must not treat the missing length as
        // zero, which would frame an empty payload and lose the rest of the stream.
        Assert.IsFalse(Http3FrameCodec.ReadFrameHeader([0x01], out _, out _, out int consumed));
        Assert.AreEqual(0, consumed);

        // A multi-byte length that is cut short.
        Assert.IsFalse(Http3FrameCodec.ReadFrameHeader([0x01, 0x80, 0x00], out _, out _, out consumed));
        Assert.AreEqual(0, consumed);

        Assert.IsFalse(Http3FrameCodec.ReadFrameHeader(ReadOnlySpan<byte>.Empty, out _, out _, out consumed));
        Assert.AreEqual(0, consumed);
    }

    [TestMethod]
    public void AHeaderIsDecodedTheSameWayAsTwoSeparateReads()
    {
        // The fast path must agree with the two read it replaces on every header a peer can produce.
        ReadOnlySpan<int> types = [0, 1, 3, 4, 5, 7, 0x21, 0x40, 0x1F * 4];
        ReadOnlySpan<int> lengths = [0, 1, 63, 64, 1023, 1024, 16_384, 1_048_576];

        Span<byte> buffer = stackalloc byte[32];
        foreach (int type in types)
        {
            foreach (int length in lengths)
            {
                int at = Http3VarInt.Write(buffer, (ulong)type);
                at += Http3VarInt.Write(buffer[at..], (ulong)length);
                Assert.IsTrue(Http3FrameCodec.ReadFrameHeader(buffer[..at], out ulong readType, out ulong readLength, out int consumed));
                Assert.AreEqual((ulong)type, readType);
                Assert.AreEqual((ulong)length, readLength);
                Assert.AreEqual(at, consumed);
                Assert.AreEqual(Http3FrameCodec.WriteHeader(new byte[16], (ulong)type, (ulong)length), consumed,
                    "the read consumes exactly what the writer produces");
            }
        }
    }
}
