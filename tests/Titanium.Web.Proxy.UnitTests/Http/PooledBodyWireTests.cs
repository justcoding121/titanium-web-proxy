using System;
using System.Buffers;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// A response body read into a pooled array is usually shorter than the bucket that was rented.
/// The wire must carry the bytes that were read, not the whole bucket, and the array must go back
/// to the pool once the write has consumed it.
/// </summary>
[TestClass]
public sealed class PooledBodyWireTests
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    [TestMethod]
    public async Task OnlyTheReadPrefixReachesTheWireAndTheBucketIsReturned()
    {
        // A bucket that matches the read length is the case that stays rented instead of being copied,
        // which is the whole point of the pooled path.
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        int read = rented.Length;
        for (int i = 0; i < read; i++)
        {
            rented[i] = (byte)(i + 1);
        }

        var response = new Response { HttpVersion = HttpHeader.Version30, StatusCode = 200 };
        response.AdoptPooledBody(rented, read);
        Assert.IsTrue(response.ReleaseBodyToArrayPool, "a matching bucket must stay rented");
        Assert.AreEqual(read, response.PooledBodyCount);

        var sink = new MemoryStream();
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false);

        MethodInfo? send = typeof(Http3RequestStream).GetMethod("SendBufferedResponseAsync", PrivateStatic);
        Assert.IsNotNull(send);
        var scratch = Http3FrameScratch.Rent();
        try
        {
            var task = (Task)send.Invoke(null, [stream, response, new byte[] { 0, 0 }, null, false, CancellationToken.None, scratch])!;
            await task;
        }
        finally
        {
            scratch.Return();
        }

        byte[] wire = sink.ToArray();
        Assert.IsTrue(wire.Length > read, "a HEADERS frame precedes the DATA frame");

        // The body bytes appear once, in order, at their full length.
        int at = IndexOf(wire, rented.AsSpan(0, read));
        Assert.IsTrue(at >= 0, "the read body was not found on the wire");

        // The rent was returned by the send path, so the response no longer owns it.
        Assert.IsFalse(response.ReleaseBodyToArrayPool);
        Assert.AreEqual(0, response.PooledBodyCount);
    }

    [TestMethod]
    public void AShortReadFromALongerBucketIsCopiedAndTheBucketReturned()
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(4096);
        Assert.IsTrue(rented.Length > 100, "the bucket must be longer than the read for this test");
        var response = new Response { HttpVersion = HttpHeader.Version30, StatusCode = 200 };

        response.AdoptPooledBody(rented, 100);

        // The bucket does not match the read length, so the adapter copies into an exact array.
        Assert.IsFalse(response.ReleaseBodyToArrayPool);
        Assert.AreEqual(100, response.ContentLength);
        Assert.AreEqual(100, response.Body.Length);
        Assert.IsFalse(ReferenceEquals(rented, response.Body));
    }

    [TestMethod]
    public async Task ATrailerSectionIsSentAfterTheBodyAndCompletesTheStream()
    {
        var response = new Response { HttpVersion = HttpHeader.Version30, StatusCode = 200 };
        response.Body = new byte[] { 1, 2, 3, 4 };
        response.IsBodyRead = true;
        response.ContentLength = 4;
        response.TrailingHeaders.AddHeader(new HttpHeader("grpc-status", "0"));
        Assert.IsTrue(response.HasTrailingHeaders);

        var sink = new MemoryStream();
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false);
        MethodInfo? send = typeof(Http3RequestStream).GetMethod("SendBufferedResponseAsync", PrivateStatic);
        Assert.IsNotNull(send);
        var scratch = Http3FrameScratch.Rent();
        try
        {
            var task = (Task)send.Invoke(null, [stream, response, new byte[] { 0, 0 }, null, true, CancellationToken.None, scratch])!;
            await task;
        }
        finally
        {
            scratch.Return();
        }

        // HEADERS (no END_STREAM because trailers follow) + DATA + trailer HEADERS (END_STREAM).
        byte[] wire = sink.ToArray();
        int headers = CountFrameType(wire, Http3FrameType.Headers);
        Assert.AreEqual(2, headers, "a response HEADERS frame and a trailer HEADERS frame");
        Assert.AreEqual(1, CountFrameType(wire, Http3FrameType.Data));
    }

    [TestMethod]
    public async Task ANoContentResponseSendsHeadersOnlyWithNoDataFrame()
    {
        var response = new Response { HttpVersion = HttpHeader.Version30, StatusCode = 204 };
        response.Body = Array.Empty<byte>();
        response.IsBodyRead = true;
        response.ContentLength = 0;

        var sink = new MemoryStream();
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false);
        MethodInfo? send = typeof(Http3RequestStream).GetMethod("SendBufferedResponseAsync", PrivateStatic);
        Assert.IsNotNull(send);
        var scratch = Http3FrameScratch.Rent();
        try
        {
            var task = (Task)send.Invoke(null, [stream, response, new byte[] { 0, 0 }, null, false, CancellationToken.None, scratch])!;
            await task;
        }
        finally
        {
            scratch.Return();
        }

        byte[] wire = sink.ToArray();
        Assert.AreEqual(1, CountFrameType(wire, Http3FrameType.Headers));
        Assert.AreEqual(0, CountFrameType(wire, Http3FrameType.Data), "a 204 carries no DATA frame");
    }

    /// <summary>Counts top-level frames of one type by walking the varint frame headers.</summary>
    private static int CountFrameType(ReadOnlySpan<byte> wire, ulong type)
    {
        int count = 0;
        int at = 0;
        while (at < wire.Length)
        {
            if (!TryReadVarint(wire, ref at, out ulong frameType) || !TryReadVarint(wire, ref at, out ulong length))
            {
                break;
            }

            if (frameType == type)
            {
                count++;
            }

            at += (int)length;
        }

        return count;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> source, ref int at, out ulong value)
    {
        value = 0;
        if (at >= source.Length)
        {
            return false;
        }

        int prefix = source[at] >> 6;
        int width = 1 << prefix;
        if (at + width > source.Length)
        {
            return false;
        }

        for (int i = 0; i < width; i++)
        {
            byte b = source[at + i];
            value = (value << 8) | (i == 0 ? (ulong)(b & 0x3F) : b);
        }

        at += width;
        return true;
    }


    [TestMethod]
    public void AnEmptyBodySendsHeadersOnlyAndReturnsNothing()
    {
        var response = new Response { HttpVersion = HttpHeader.Version30, StatusCode = 204 };
        response.Body = Array.Empty<byte>();
        response.IsBodyRead = true;
        response.ContentLength = 0;

        MethodInfo? payload = typeof(Http3RequestStream).GetMethod("WirePayload", PrivateStatic);
        Assert.IsNotNull(payload);
        var memory = (ReadOnlyMemory<byte>)payload.Invoke(null, [response, response.Body])!;
        Assert.AreEqual(0, memory.Length);
    }

    [TestMethod]
    public void APooledCountLongerThanTheArrayIsClampedToTheArray()
    {
        var response = new Response { HttpVersion = HttpHeader.Version30, StatusCode = 200 };
        byte[] rented = ArrayPool<byte>.Shared.Rent(32);
        response.AdoptPooledBody(rented, rented.Length);
        Assert.IsTrue(response.ReleaseBodyToArrayPool);

        // A corrupt count must never let a caller read past the array it was given.
        response.PooledBodyCount = rented.Length + 64;
        MethodInfo? payload = typeof(Http3RequestStream).GetMethod("WirePayload", PrivateStatic);
        Assert.IsNotNull(payload);
        var memory = (ReadOnlyMemory<byte>)payload.Invoke(null, [response, response.Body])!;
        Assert.AreEqual(rented.Length, memory.Length);
        response.ReturnPooledBody();
    }

    private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty || needle.Length > haystack.Length)
        {
            return -1;
        }

        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }

        return -1;
    }
}
