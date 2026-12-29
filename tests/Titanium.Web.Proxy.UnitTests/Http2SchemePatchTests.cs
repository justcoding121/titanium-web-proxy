using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Encoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2SchemePatchTests
{
    [TestMethod]
    public void TryPatchStaticIndexedScheme_RewritesHttpsToHttp()
    {
        var block = EncodeMinimalRequest(https: true);
        Assert.IsTrue(
            Http2Helper.TryPatchStaticIndexedScheme(block, ProxyServer.UriSchemeHttps8,
                ProxyServer.UriSchemeHttp8, out var patched),
            "Expected indexed :scheme https (0x87) to be patchable. block=" + BitConverter.ToString(block));

        Assert.AreNotEqual(block[FindSchemeByteIndex(block)], patched[FindSchemeByteIndex(patched)]);
        Assert.AreEqual(0x86, patched[FindSchemeByteIndex(patched)]);
        AssertDecodedScheme(patched, "http");
    }

    [TestMethod]
    public void TryPatchStaticIndexedScheme_RewritesHttpToHttps()
    {
        var block = EncodeMinimalRequest(https: false);
        Assert.IsTrue(
            Http2Helper.TryPatchStaticIndexedScheme(block, ProxyServer.UriSchemeHttp8,
                ProxyServer.UriSchemeHttps8, out var patched));
        Assert.AreEqual(0x87, patched[FindSchemeByteIndex(patched)]);
        AssertDecodedScheme(patched, "https");
    }

    [TestMethod]
    public void TryPatchStaticIndexedScheme_FailsWhenSchemeAlreadyMatches()
    {
        var block = EncodeMinimalRequest(https: true);
        Assert.IsFalse(
            Http2Helper.TryPatchStaticIndexedScheme(block, ProxyServer.UriSchemeHttps8,
                ProxyServer.UriSchemeHttps8, out _));
    }

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_PatchesWithoutDecoder()
    {
        var block = EncodeMinimalRequest(https: false);
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.Patched,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(block, ProxyServer.UriSchemeHttps8,
                out var patched));
        Assert.AreEqual(0x87, patched[FindSchemeByteIndex(patched)]);
        AssertDecodedScheme(patched, "https");
    }

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_AlreadyMatching()
    {
        var block = EncodeMinimalRequest(https: true);
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.AlreadyMatching,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(block, ProxyServer.UriSchemeHttps8,
                out _));
    }

    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_RewritesIndexedNameLiterals()
    {
        foreach (var repr in new byte[] { 0x06, 0x07, 0x16, 0x17, 0x46, 0x47 })
        {
            AssertIndexedNameLiteralSchemePatch(repr, "https", "http");
            AssertIndexedNameLiteralSchemePatch(repr, "http", "https");
        }
    }

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_RewritesLiteralNameScheme()
    {
        foreach (var prefix in new byte[] { 0x00, 0x10, 0x40 })
        {
            AssertLiteralNameSchemePatch(prefix, "https", "http");
            AssertLiteralNameSchemePatch(prefix, "http", "https");
        }
    }

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_RewritesHuffmanEncodedScheme()
    {
        var httpsThenHttp = BuildHuffmanSchemeBlock(0x06, "https");
        AssertDecodedScheme(httpsThenHttp, "https");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.Patched,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(httpsThenHttp, ProxyServer.UriSchemeHttp8,
                out var patchedToHttp),
            "Huffman-encoded :scheme https should rewrite to http.");
        AssertDecodedScheme(patchedToHttp, "http");

        var httpThenHttps = BuildHuffmanSchemeBlock(0x16, "http");
        AssertDecodedScheme(httpThenHttps, "http");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.Patched,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(httpThenHttps, ProxyServer.UriSchemeHttps8,
                out var patchedToHttps),
            "Huffman-encoded :scheme http should rewrite to https.");
        AssertDecodedScheme(patchedToHttps, "https");
    }

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_AlreadyMatchingLiteralScheme()
    {
        var indexedName = BuildIndexedNameLiteralSchemeBlock(0x06, "https");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.AlreadyMatching,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(indexedName, ProxyServer.UriSchemeHttps8,
                out _));

        var literalName = BuildLiteralNameSchemeBlock(0x00, "http");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.AlreadyMatching,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(literalName, ProxyServer.UriSchemeHttp8,
                out _));

        var huffmanMatching = BuildHuffmanSchemeBlock(0x06, "https");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.AlreadyMatching,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(huffmanMatching, ProxyServer.UriSchemeHttps8,
                out _));
    }

    [TestMethod]
    public void TryApplyStaticIndexedSchemeOverride_NonHttpSchemeNeedsFallback()
    {
        var indexedName = BuildIndexedNameLiteralSchemeBlock(0x06, "ftp");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.NeedFallback,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(indexedName, ProxyServer.UriSchemeHttps8,
                out _));

        var literalName = BuildLiteralNameSchemeBlock(0x00, "ftp");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.NeedFallback,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(literalName, ProxyServer.UriSchemeHttp8,
                out _));

        var validBlock = BuildIndexedNameLiteralSchemeBlock(0x06, "https");
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.NeedFallback,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(validBlock, "ftp".GetByteString(),
                out _));
    }

    [TestMethod]
    public void ReencodeDecodedRequestBlock_StandardRequestsUseOverrideAndOmitHopByHop()
    {
        foreach (var method in new[] { "GET", "POST" })
        {
            var settings = new Http2Settings();
            var request = BuildRequest(method, "/resource");
            request.Headers.AddHeader("Via", "1.1 twp");
            request.Headers.AddHeader("Host", "spoofed.test");
            request.Headers.AddHeader("Connection", "keep-alive");
            request.Headers.AddHeader("Keep-Alive", "timeout=5");
            request.Headers.AddHeader("Upgrade", "websocket");
            request.Headers.AddHeader("Proxy-Connection", "keep-alive");
            request.Headers.AddHeader("Transfer-Encoding", "chunked");
            request.Headers.AddHeader("TE", "gzip");
            request.Headers.AddHeader("X-Keep", "yes");
            request.Headers.AddHeader("x-lower", "kept");

            var block = InvokeReencodeDecodedRequestBlock(settings, request, ProxyServer.UriSchemeHttp8);
            var decoded = DecodeHeaders(block, 4096);

            Assert.AreEqual(method, FindHeader(decoded, ":method"));
            Assert.AreEqual("origin.test", FindHeader(decoded, ":authority"));
            Assert.AreEqual("http", FindHeader(decoded, ":scheme"));
            Assert.AreEqual("/resource", FindHeader(decoded, ":path"));
            Assert.AreEqual("1.1 twp", FindHeader(decoded, "via"));
            Assert.AreEqual("yes", FindHeader(decoded, "x-keep"));
            Assert.AreEqual("kept", FindHeader(decoded, "x-lower"));

            foreach (var omitted in new[]
                     {
                         "host", "connection", "keep-alive", "upgrade", "proxy-connection",
                         "transfer-encoding", "te"
                     })
            {
                Assert.IsNull(FindHeader(decoded, omitted),
                    $"{method}: expected '{omitted}' to be omitted from the re-encoded block.");
            }

            var encoder = settings.Encoder!;
            var getEntry = typeof(Encoder).GetMethod("GetEntry", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.IsNull(getEntry.Invoke(encoder, ["via".GetByteString(), "1.1 twp".GetByteString()]),
                "Via must not be inserted into the HPACK dynamic table.");
            Assert.IsNotNull(getEntry.Invoke(encoder, ["x-keep".GetByteString(), "yes".GetByteString()]),
                "Ordinary headers should still be indexed in the HPACK dynamic table.");
        }
    }

    [TestMethod]
    public void ReencodeDecodedRequestBlock_PlainConnectOmitsSchemeAndPath()
    {
        var settings = new Http2Settings();
        var request = new Request
        {
            Method = "CONNECT",
            HttpVersion = HttpHeader.Version20,
            Authority = "origin.test:443".GetByteString()
        };
        request.Headers.AddHeader("Via", "1.1 twp");
        request.Headers.AddHeader("Host", "spoofed.test");

        var block = InvokeReencodeDecodedRequestBlock(settings, request, ProxyServer.UriSchemeHttps8);
        var decoded = DecodeHeaders(block, 4096);

        Assert.AreEqual("CONNECT", FindHeader(decoded, ":method"));
        Assert.AreEqual("origin.test:443", FindHeader(decoded, ":authority"));
        Assert.IsNull(FindHeader(decoded, ":scheme"));
        Assert.IsNull(FindHeader(decoded, ":path"));
        Assert.IsNull(FindHeader(decoded, ":protocol"));
        Assert.AreEqual("1.1 twp", FindHeader(decoded, "via"));
        Assert.IsNull(FindHeader(decoded, "host"));
    }

    [TestMethod]
    public void ReencodeDecodedRequestBlock_ExtendedConnectCarriesSchemeAndProtocol()
    {
        var settings = new Http2Settings();
        var request = new Request
        {
            Method = "CONNECT",
            HttpVersion = HttpHeader.Version20,
            Authority = "origin.test:443".GetByteString(),
            RequestUriString8 = "/chat".GetByteString(),
            ExtendedConnectProtocol = "websocket"
        };
        request.Headers.AddHeader("Via", "1.1 twp");

        var block = InvokeReencodeDecodedRequestBlock(settings, request, ProxyServer.UriSchemeHttps8);
        var decoded = DecodeHeaders(block, 4096);

        Assert.AreEqual("CONNECT", FindHeader(decoded, ":method"));
        Assert.AreEqual("origin.test:443", FindHeader(decoded, ":authority"));
        Assert.AreEqual("https", FindHeader(decoded, ":scheme"));
        Assert.AreEqual("/chat", FindHeader(decoded, ":path"));
        Assert.AreEqual("websocket", FindHeader(decoded, ":protocol"));
        Assert.AreEqual("1.1 twp", FindHeader(decoded, "via"));
    }

    private static void AssertIndexedNameLiteralSchemePatch(byte repr, string source, string target)
    {
        var block = BuildIndexedNameLiteralSchemeBlock(repr, source);
        var toScheme = target == "https" ? ProxyServer.UriSchemeHttps8 : ProxyServer.UriSchemeHttp8;
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.Patched,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(block, toScheme, out var patched),
            $"repr=0x{repr:x2} {source}->{target} block={BitConverter.ToString(block)}");
        Assert.AreEqual((byte)((repr & 0xf0) | 0x07), patched[0]);
        AssertDecodedScheme(patched, target);
    }

    private static void AssertLiteralNameSchemePatch(byte prefix, string source, string target)
    {
        var block = BuildLiteralNameSchemeBlock(prefix, source);
        var toScheme = target == "https" ? ProxyServer.UriSchemeHttps8 : ProxyServer.UriSchemeHttp8;
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.Patched,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(block, toScheme, out var patched),
            $"prefix=0x{prefix:x2} {source}->{target} block={BitConverter.ToString(block)}");
        Assert.AreEqual((byte)(prefix | 0x07), patched[0]);
        AssertDecodedScheme(patched, target);
    }

    private static byte[] BuildIndexedNameLiteralSchemeBlock(byte repr, string value)
    {
        var valueBytes = value.GetByteString();
        var block = new byte[2 + valueBytes.Length];
        block[0] = repr;
        block[1] = (byte)valueBytes.Length;
        valueBytes.Span.CopyTo(block.AsSpan(2));
        return block;
    }

    private static byte[] BuildLiteralNameSchemeBlock(byte prefix, string value)
    {
        var name = ":scheme".GetByteString();
        var valueBytes = value.GetByteString();
        var block = new byte[3 + name.Length + valueBytes.Length];
        var p = 0;
        block[p++] = prefix;
        block[p++] = (byte)name.Length;
        name.Span.CopyTo(block.AsSpan(p));
        p += name.Length;
        block[p++] = (byte)valueBytes.Length;
        valueBytes.Span.CopyTo(block.AsSpan(p));
        return block;
    }

    private static byte[] BuildHuffmanSchemeBlock(byte repr, string value)
    {
        var valueBytes = value.GetByteString();
        var huffmanLength = HuffmanEncoder.GetEncodedLength(valueBytes);
        Assert.IsTrue(huffmanLength < 127);
        using var ms = new MemoryStream();
        ms.WriteByte(repr);
        ms.WriteByte((byte)(0x80 | huffmanLength));
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        HuffmanEncoder.Encode(writer, valueBytes);
        writer.Flush();
        return ms.ToArray();
    }

    private static Request BuildRequest(string method, string path)
    {
        return new Request
        {
            Method = method,
            HttpVersion = HttpHeader.Version20,
            Authority = "origin.test".GetByteString(),
            RequestUriString8 = path.GetByteString(),
            IsHttps = true
        };
    }

    private static byte[] InvokeReencodeDecodedRequestBlock(Http2Settings settings, Request request,
        ByteString scheme)
    {
        var method = typeof(Http2Helper).GetMethod("ReencodeDecodedRequestBlock", PrivateStatic);
        Assert.IsNotNull(method);
        return (byte[])method!.Invoke(null, [settings, request, scheme])!;
    }

    private static List<(string Name, string Value)> DecodeHeaders(byte[] block, int maxHeaderTableSize)
    {
        var decoder = new Decoder(8192, maxHeaderTableSize);
        var listener = new CaptureListener();
        decoder.Decode(block, listener);
        Assert.IsFalse(decoder.EndHeaderBlock());
        return listener.Headers;
    }

    private static string? FindHeader(List<(string Name, string Value)> headers, string name)
    {
        foreach (var header in headers)
        {
            if (header.Name == name)
                return header.Value;
        }

        return null;
    }

    private sealed class CaptureListener : IHeaderListener
    {
        public List<(string Name, string Value)> Headers { get; } = new();

        public void AddHeader(ByteString name, ByteString value, bool sensitive)
        {
            Headers.Add((name.GetString(), value.GetString()));
        }
    }

    private static byte[] EncodeMinimalRequest(bool https)
    {
        // HEADER_TABLE_SIZE=0 so :scheme is a static Indexed Header Field (6/7).
        var encoder = new Encoder(0);
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderMethod, "GET".GetByteString());
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderAuhtority, "example.test".GetByteString());
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderScheme,
            (https ? "https" : "http").GetByteString());
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderPath, "/".GetByteString(), false,
            HpackUtil.IndexType.None, false);
        writer.Flush();
        return ms.ToArray();
    }

    private static int FindSchemeByteIndex(byte[] block)
    {
        for (var i = 0; i < block.Length; i++)
        {
            if (block[i] is 0x86 or 0x87)
                return i;
        }

        Assert.Fail("No indexed :scheme byte in block.");
        return -1;
    }

    private static void AssertDecodedScheme(byte[] block, string expected)
    {
        var decoder = new Decoder(8192, 0);
        string? scheme = null;
        decoder.Decode(block, new SchemeListener(s => scheme = s));
        decoder.EndHeaderBlock();
        Assert.AreEqual(expected, scheme);
    }

    private sealed class SchemeListener(System.Action<string> onScheme) : IHeaderListener
    {
        public void AddHeader(ByteString name, ByteString value, bool sensitive)
        {
            if (name.Equals(StaticTable.KnownHeaderScheme))
                onScheme(value.GetString());
        }
    }
}
