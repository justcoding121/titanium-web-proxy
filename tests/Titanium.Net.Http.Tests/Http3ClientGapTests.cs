using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Net.Http.Tests;

/// <summary>
/// Authority formatting and the deflate/brotli arms of HTTP/3 decompression.
/// </summary>
[TestClass]
public sealed class Http3ClientGapTests
{
    [TestMethod]
    public void AuthorityKeepsThePortExceptOnTheDefault()
    {
        Assert.AreEqual("example", Http3Client.Authority(new Uri("https://example")));
        Assert.AreEqual("example:8443", Http3Client.Authority(new Uri("https://example:8443")));
        Assert.AreEqual("[::1]", Http3Client.Authority(new Uri("https://[::1]")));
        Assert.AreEqual("[::1]:8443", Http3Client.Authority(new Uri("https://[::1]:8443")));
    }

    [TestMethod]
    public void DeflateAndBrotliArePeeledAndAnUnknownCodingIsLeftAlone()
    {
        byte[] deflate = Deflate("deflate"u8.ToArray());
        var deflateFields = new List<(string Name, string Value)> { ("content-encoding", "deflate"), ("content-length", "9") };
        using Stream deflated = Http3Client.Decompress(new MemoryStream(deflate), deflateFields, DecompressionMethods.Deflate, 64);
        Assert.AreEqual("deflate", Encoding.ASCII.GetString(ReadAll(deflated)));
        Assert.AreEqual(0, deflateFields.Count);

        byte[] brotli = Brotli("brotli"u8.ToArray());
        var brotliFields = new List<(string Name, string Value)> { ("content-encoding", "gzip, br"), ("content-length", "4") };
        using Stream brotlid = Http3Client.Decompress(new MemoryStream(brotli), brotliFields, DecompressionMethods.Brotli, 64);
        Assert.AreEqual("brotli", Encoding.ASCII.GetString(ReadAll(brotlid)));
        Assert.AreEqual("gzip", brotliFields[0].Value);

        var unknown = new List<(string Name, string Value)> { ("content-encoding", "zstd") };
        using var raw = new MemoryStream([1, 2, 3]);
        Assert.AreSame(raw, Http3Client.Decompress(raw, unknown, DecompressionMethods.All, 64));

        using var plain = new MemoryStream([1]);
        Assert.AreSame(plain, Http3Client.Decompress(plain, [], DecompressionMethods.None, 64));
    }

    private static byte[] Deflate(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            deflate.Write(payload);
        }

        return output.ToArray();
    }

    private static byte[] Brotli(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            brotli.Write(payload);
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
