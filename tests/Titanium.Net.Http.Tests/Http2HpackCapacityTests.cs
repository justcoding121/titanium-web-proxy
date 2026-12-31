using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Net.Http.Tests;

/// <summary>
/// The HPACK encoder reserves capacity from UTF-8 byte counts and length-prefix sizes,
/// not from UTF-16 character counts, so multi-byte header values never write past the
/// rented buffer.
/// </summary>
[TestClass]
public sealed class Http2HpackCapacityTests
{
    [TestMethod]
    public void EncodingAMultiByteUtf8HeaderValueDoesNotOverflowTheRentedBuffer()
    {
        string value = new string('\u00e9', 400);
        byte[] utf8Value = Encoding.UTF8.GetBytes(value);
        Assert.AreEqual(800, utf8Value.Length, "test value must be 800 UTF-8 bytes for 400 characters");

        List<(string Name, string Value)> fields = new() { ("x-utf8", value) };
        byte[] buffer = Http2Hpack.Encode(fields, out int length);
        try
        {
            Assert.AreEqual(1 + 1 + 6 + 3 + 800, length, "unexpected encoded header block length");
            Assert.AreEqual(0x00, buffer[0], "expected literal header field without indexing");
            Assert.AreEqual(6, buffer[1], "expected 6-byte ASCII header name");
            Assert.AreEqual("x-utf8", Encoding.ASCII.GetString(buffer, 2, 6));
            Assert.AreEqual(0x7F, buffer[8], "expected 7-bit integer continuation prefix");
            Assert.AreEqual(0xA1, buffer[9], "expected second byte of the 800-byte value length prefix");
            Assert.AreEqual(0x05, buffer[10], "expected final byte of the 800-byte value length prefix");
            CollectionAssert.AreEqual(utf8Value, buffer.AsSpan(11, 800).ToArray());

            List<(string Name, string Value)> decoded = new Http2HpackDecoder().Decode(buffer, length);
            Assert.AreEqual(1, decoded.Count);
            Assert.AreEqual("x-utf8", decoded[0].Name);
            Assert.AreEqual(value, decoded[0].Value, "decoder must return the original UTF-8 header value");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [TestMethod]
    public void EncodingMultipleLongUtf8FieldsStaysWithinTheRentedBuffer()
    {
        string first = new string('\u00e9', 300);
        string second = new string('\u20ac', 300);
        List<(string Name, string Value)> fields = new()
        {
            ("x-first", first),
            ("x-second", second),
        };

        byte[] buffer = Http2Hpack.Encode(fields, out int length);
        try
        {
            List<(string Name, string Value)> decoded = new Http2HpackDecoder().Decode(buffer, length);
            Assert.AreEqual(2, decoded.Count);
            Assert.AreEqual(("x-first", first), decoded[0]);
            Assert.AreEqual(("x-second", second), decoded[1]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
