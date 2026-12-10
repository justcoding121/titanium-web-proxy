using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class Http3ClientHardeningTests
{
    [TestMethod]
    public void StatusMustBeAThreeDigitCode()
    {
        Assert.AreEqual(200, Http3Client.RequireStatus([(":status", "200")]));
        Assert.AreEqual(100, Http3Client.RequireStatus([(":status", "100")]));
        Assert.AreEqual(599, Http3Client.RequireStatus([(":status", "599")]));
        HttpRequestException missing = Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.RequireStatus([("content-type", "text/plain")]));
        Assert.AreEqual("The HTTP/3 response had no :status header.", missing.Message);
        HttpRequestException invalid = Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.RequireStatus([(":status", "nope")]));
        Assert.AreEqual("The HTTP/3 :status header is not a three-digit status code.", invalid.Message);
        Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.RequireStatus([(":status", "099")]));
        Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.RequireStatus([(":status", "600")]));
        Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.RequireStatus([(":status", "200"), (":status", "201")]));
    }

    [TestMethod]
    public void OversizedFrameLengthHasItsOwnMessage()
    {
        Http3Client.EnsureFrameLength(0);
        Http3Client.EnsureFrameLength((ulong)Http3FrameCodec.DefaultMaxPayloadBytes);
        HttpRequestException early = Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.EnsureFrameLength(null));
        Assert.AreEqual("The HTTP/3 frame ended early.", early.Message);
        HttpRequestException oversized = Assert.ThrowsExactly<HttpRequestException>(() => Http3Client.EnsureFrameLength((ulong)Http3FrameCodec.DefaultMaxPayloadBytes + 1));
        Assert.AreEqual("The HTTP/3 frame is longer than the maximum payload.", oversized.Message);
    }

    [TestMethod]
    public void DecompressionStripsOnlyTheMatchedCodingAndStopsAtTheCeiling()
    {
        byte[] gzip = Gzip("hello"u8.ToArray());
        var layered = new List<(string Name, string Value)>
        {
            ("content-encoding", "deflate, gzip"),
            ("content-length", gzip.Length.ToString()),
            ("content-type", "text/plain"),
        };
        using Stream decoded = Http3Client.Decompress(new MemoryStream(gzip), layered, DecompressionMethods.GZip, maxDecompressedBytes: 64);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(ReadAll(decoded)));
        Assert.AreEqual(2, layered.Count);
        Assert.AreEqual("content-encoding", layered[0].Name);
        Assert.AreEqual("deflate", layered[0].Value);
        Assert.AreEqual("content-type", layered[1].Name);

        var single = new List<(string Name, string Value)> { ("content-encoding", "gzip"), ("content-length", "5") };
        using Stream once = Http3Client.Decompress(new MemoryStream(gzip), single, DecompressionMethods.GZip, maxDecompressedBytes: 64);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(ReadAll(once)));
        Assert.AreEqual(0, single.Count);

        var unmatched = new List<(string Name, string Value)> { ("content-encoding", "gzip") };
        using var raw = new MemoryStream(gzip);
        Stream left = Http3Client.Decompress(raw, unmatched, DecompressionMethods.Deflate, maxDecompressedBytes: 64);
        Assert.AreSame(raw, left);
        Assert.AreEqual("gzip", unmatched[0].Value);

        using Stream limited = Http3Client.Decompress(new MemoryStream(gzip), [("content-encoding", "gzip")], DecompressionMethods.GZip, maxDecompressedBytes: 4);
        HttpRequestException overflow = Assert.ThrowsExactly<HttpRequestException>(() => ReadAll(limited));
        Assert.AreEqual("The decompressed HTTP/3 response exceeds the limit.", overflow.Message);
        using Stream underDefault = Http3Client.Decompress(new MemoryStream(gzip), [("content-encoding", "gzip")], DecompressionMethods.GZip);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(ReadAll(underDefault)));
    }

    private static byte[] Gzip(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(payload);
        }

        return output.ToArray();
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }
}
