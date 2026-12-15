#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Web.Proxy.UnitTests.Http3;

/// <summary>
/// The progressive payload read. A declared length above the progressive chunk grows as bytes arrive, and above twice
/// that chunk the next rent is the exact need instead of another doubling: doubling rented 512 KiB, 1 MiB, and 2 MiB on
/// the way to a 4 MiB DATA frame, and every one of those is above the 85,000-byte large-object threshold.
/// </summary>
[TestClass]
public sealed class Http3FrameRentTests
{
    [TestMethod]
    public async Task APayloadPastTwiceTheChunkJumpsStraightToTheExactNeed()
    {
        // Past twice the progressive chunk, so the grow takes the exact-need branch rather than another double.
        int length = (Http3Frame.ProgressiveRentChunkBytes * 2) + 8192;
        var payload = new byte[length];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 7 + 1);
        }

        byte[] framed = Frame(Http3FrameType.Data, payload);
        using var source = new MemoryStream(framed);

        Http3Frame.TestLastRentBytes = 0;
        Http3Frame? read = await Http3Frame.ReadAsync(source, maxPayloadBytes: 0, CancellationToken.None);
        Assert.IsNotNull(read);
        Assert.AreEqual((ulong)Http3FrameType.Data, read!.Type);
        Assert.AreEqual(length, read.Payload.Length);
        Assert.IsTrue(read.Payload.Span.SequenceEqual(payload), "the grow kept every byte already read");

        // The observed rent is the progressive chunk, not the declared length: a peer that advertises 4 MiB and sends
        // nothing must not reserve it up front.
        Assert.AreEqual(Http3Frame.ProgressiveRentChunkBytes, Http3Frame.TestLastRentBytes);
        read.ReturnPayload();
    }

    [TestMethod]
    public async Task APayloadInsideTheProgressiveChunkIsRentedOnce()
    {
        // At or below the chunk the whole payload is rented in one step, which is the path a header block takes.
        int length = Http3Frame.ProgressiveRentChunkBytes;
        var payload = new byte[length];
        payload[0] = 0xAB;
        payload[^1] = 0xCD;

        byte[] framed = Frame(Http3FrameType.Headers, payload);
        using var source = new MemoryStream(framed);
        Http3Frame.TestLastRentBytes = 0;
        Http3Frame? read = await Http3Frame.ReadAsync(source, maxPayloadBytes: 0, CancellationToken.None);

        Assert.IsNotNull(read);
        Assert.AreEqual(length, read!.Payload.Length);
        Assert.AreEqual(0xAB, read.Payload.Span[0]);
        Assert.AreEqual(0xCD, read.Payload.Span[^1]);
        Assert.AreEqual(0, Http3Frame.TestLastRentBytes, "a frame inside the chunk never reaches the grow path");
        read.ReturnPayload();
    }

    [TestMethod]
    public async Task ATruncatedPayloadIsAFrameError()
    {
        // A peer that declares a length and then ends the stream is a frame error, not a short read.
        int length = (Http3Frame.ProgressiveRentChunkBytes * 2) + 64;
        var decl = new byte[16];
        int n = Http3VarInt.Write(decl, Http3FrameType.Data);
        n += Http3VarInt.Write(decl.AsSpan(n), (ulong)length);
        var truncated = new byte[n + 16];
        decl.AsSpan(0, n).CopyTo(truncated);

        using var source = new MemoryStream(truncated);
        await Assert.ThrowsExceptionAsync<Http3ConnectionException>(async () =>
            await Http3Frame.ReadAsync(source, maxPayloadBytes: 0, CancellationToken.None));
    }

    private static byte[] Frame(ulong type, byte[] payload)
    {
        var prefix = new byte[16];
        int n = Http3VarInt.Write(prefix, type);
        n += Http3VarInt.Write(prefix.AsSpan(n), (ulong)payload.Length);
        var framed = new byte[n + payload.Length];
        prefix.AsSpan(0, n).CopyTo(framed);
        payload.CopyTo(framed.AsSpan(n));
        return framed;
    }
}
