using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class Http2HpackDecoderTests
{
    [TestMethod]
    public void EncodingAnEmptyHeaderValueUsesAZeroLengthString()
    {
        List<(string Name, string Value)> fields = new() { ("x-empty", "") };
        byte[] buffer = Http2Hpack.Encode(fields, out int length);
        try
        {
            Assert.AreEqual(10, length);
            Assert.AreEqual(0, buffer[9]);
            List<(string Name, string Value)> decoded = new Http2HpackDecoder().Decode(buffer, length);
            Assert.AreEqual(1, decoded.Count);
            Assert.AreEqual(("x-empty", ""), decoded[0]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [TestMethod]
    public void DecodingAnOversizedDynamicEntryClearsTheDynamicTable()
    {
        const int ValueLength = 4100;
        byte[] block = new byte[6 + ValueLength];
        block[0] = 0x40;
        block[1] = 0x01;
        block[2] = (byte)'x';
        block[3] = 0x7F;
        block[4] = 0x85;
        block[5] = 0x1F;
        for (int i = 6; i < block.Length; i++)
        {
            block[i] = (byte)'a';
        }

        Http2HpackDecoder decoder = new();
        List<(string Name, string Value)> decoded = decoder.Decode(block);
        Assert.AreEqual(1, decoded.Count);
        Assert.AreEqual("x", decoded[0].Name);
        Assert.AreEqual(ValueLength, decoded[0].Value.Length);

        HttpRequestException error = Assert.ThrowsExactly<HttpRequestException>(
            () => decoder.Decode(new byte[] { 0xBE }));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
    }

    [TestMethod]
    public void DecodingATableSizeUpdateEvictsDynamicEntries()
    {
        Http2HpackDecoder decoder = new();
        byte[] block = { 0x40, 0x01, (byte)'x', 0x01, (byte)'y', 0x20 };

        List<(string Name, string Value)> decoded = decoder.Decode(block);
        Assert.AreEqual(1, decoded.Count);
        Assert.AreEqual(("x", "y"), decoded[0]);

        HttpRequestException error = Assert.ThrowsExactly<HttpRequestException>(
            () => decoder.Decode(new byte[] { 0xBE }));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
    }

    [TestMethod]
    public void DecodingIndexZeroThrowsProtocolError()
    {
        HttpRequestException error = Assert.ThrowsExactly<HttpRequestException>(
            () => new Http2HpackDecoder().Decode(new byte[] { 0x80 }));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
    }

    [TestMethod]
    public void DecodingAnOutOfRangeDynamicIndexThrowsProtocolError()
    {
        HttpRequestException error = Assert.ThrowsExactly<HttpRequestException>(
            () => new Http2HpackDecoder().Decode(new byte[] { 0xBE }));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
    }

    [TestMethod]
    public void DecodingAMalformedIntegerThrowsProtocolError()
    {
        byte[] block = { 0xFF, 0x80, 0x80, 0x80, 0x80, 0x80 };
        HttpRequestException error = Assert.ThrowsExactly<HttpRequestException>(
            () => new Http2HpackDecoder().Decode(block));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
    }

    [TestMethod]
    public void DecodingATruncatedStringThrowsProtocolError()
    {
        HttpRequestException missing = Assert.ThrowsExactly<HttpRequestException>(
            () => new Http2HpackDecoder().Decode(new byte[] { 0x00 }));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, missing.HttpRequestError);

        HttpRequestException overrun = Assert.ThrowsExactly<HttpRequestException>(
            () => new Http2HpackDecoder().Decode(new byte[] { 0x00, 0x05, 0x78 }));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, overrun.HttpRequestError);
    }

    [TestMethod]
    public void DecodingAHuffmanEncodedStringReturnsTheDecodedValue()
    {
        byte[] block = { 0x00, 0x01, (byte)'x', 0x81, 0x1F };
        List<(string Name, string Value)> decoded = new Http2HpackDecoder().Decode(block);
        Assert.AreEqual(1, decoded.Count);
        Assert.AreEqual(("x", "a"), decoded[0]);
    }
}
