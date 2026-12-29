using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers the compressed-relay DATA branch that only runs under a short send window: the head leaves
///     immediately with its frame header stamped in place, and the remainder parks in the deferred queue
///     until the peer grants more credit.
/// </summary>
[TestClass]
public class Http2CompressedRelayShortWindowTests
{
    private const int PayloadLength = 16384;
    private const int ShortWindow = 8192;

    [TestMethod]
    public async Task ShortWindow_DrainsTheHeadInPlaceAndParksTheRemainder()
    {
        var (written, state) = await RelayOneDataFrameAsync(PayloadLength, ShortWindow);

        // Only the credit-covered head reached the wire; the rest is parked for the next WINDOW_UPDATE.
        var forwarded = DataPayloadWritten(written);
        Assert.AreEqual(ShortWindow, forwarded, "exactly the reserved window should leave");
        Assert.IsTrue(state.ServerOutboundDeferred.HasOutboundInFlight(1),
            "the remainder must wait for the next window update");
        Assert.AreEqual(1, state.ServerOutboundDeferred.PendingCount(1));
    }

    [TestMethod]
    public async Task LargeWindow_SplitsTlsAlignedAndKeepsEndStreamOnTheFinalChunk()
    {
        var (written, _) = await RelayOneDataFrameAsync(PayloadLength, window: 65535, endStream: true, compressed: true);

        var frames = new System.Collections.Generic.List<(int Length, bool EndStream)>();
        for (var i = 0; i + 9 <= written.Length;)
        {
            var len = (written[i] << 16) | (written[i + 1] << 8) | written[i + 2];
            if ((Http2FrameType)written[i + 3] == Http2FrameType.Data)
                frames.Add((len, (written[i + 4] & (byte)Http2FrameFlag.EndStream) != 0));
            i += 9 + len;
        }

        var aligned = Http2Helper.TlsAlignedDataFrame(16384);
        Assert.AreEqual(2, frames.Count, "16,384 payload splits into two aligned DATA frames; got " +
            string.Join(',', frames.ConvertAll(static f => f.Length)) + " wire=" + written.Length);
        Assert.AreEqual(aligned, frames[0].Length);
        Assert.AreEqual(PayloadLength - aligned, frames[1].Length);
        Assert.AreEqual(9 + aligned, 16_362, "the largest aligned frame fits the 16 KiB bucket and one TLS 1.3 record");
        Assert.IsFalse(frames[0].EndStream, "END_STREAM belongs only on the final chunk");
        Assert.IsTrue(frames[1].EndStream, "END_STREAM is preserved on the final chunk");
    }

    [TestMethod]
    public async Task ShortWindow_NoCreditAtAll_ParksTheWholePayload()
    {
        // A window below the partial-frame floor reserves nothing, so the entire payload parks.
        var (written, state) = await RelayOneDataFrameAsync(PayloadLength, window: 0);

        Assert.AreEqual(0, DataPayloadWritten(written), "no credit means nothing may reach the wire");
        Assert.AreEqual(1, state.ServerOutboundDeferred.PendingCount(1));
        Assert.IsTrue(state.ServerOutboundDeferred.HasOutboundInFlight(1));
    }

    private static async Task<(byte[] Written, Http2ConnectionState State)> RelayOneDataFrameAsync(
        int payloadLength, int window, bool endStream = false, bool compressed = false)
    {
        var frames = Concat(SettingsFrame(), DataFrame(streamId: 1, payloadLength, endStream));
        using var input = new MemoryStream(frames, writable: false);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);

        state.ServerSendFlow.OnInitialWindowSizeChanged(window);
        if (compressed)
            state.RegisterCompressedRelayStream(1);
        else
            state.RegisterSessionless(1);

        await Http2Helper.CopyHttp2FrameAsync(
            input,
            output,
            state,
            static () => throw new InvalidOperationException("compressed relay must not build a session"),
            static (_, _) => Task.CompletedTask,
            static _ => Task.CompletedTask,
            null,
            true,
            CancellationToken.None,
            NullLogger.Instance,
            httpInterceptionEnabled: false).WaitAsync(TimeSpan.FromSeconds(10));

        await state.ServerWriteChain.WaitAsync(TimeSpan.FromSeconds(10));
        return (output.ToArray(), state);
    }

    /// <summary>Walks the relayed wire bytes and totals the DATA payload that reached the wire.</summary>
    private static int DataPayloadWritten(byte[] wire)
    {
        var forwarded = 0;
        for (var i = 0; i + 9 <= wire.Length;)
        {
            var len = (wire[i] << 16) | (wire[i + 1] << 8) | wire[i + 2];
            if ((Http2FrameType)wire[i + 3] == Http2FrameType.Data)
                forwarded += len;
            i += 9 + len;
        }

        return forwarded;
    }

    private static byte[] SettingsFrame() => new byte[9] { 0, 0, 0, (byte)Http2FrameType.Settings, 0, 0, 0, 0, 0 };

    private static byte[] DataFrame(int streamId, int payloadLength, bool endStream)
    {
        var frame = new byte[9 + payloadLength];
        frame[0] = (byte)((payloadLength >> 16) & 0xff);
        frame[1] = (byte)((payloadLength >> 8) & 0xff);
        frame[2] = (byte)(payloadLength & 0xff);
        frame[3] = (byte)Http2FrameType.Data;
        frame[4] = (byte)(endStream ? Http2FrameFlag.EndStream : 0);
        frame[5] = (byte)((streamId >> 24) & 0x7f);
        frame[6] = (byte)((streamId >> 16) & 0xff);
        frame[7] = (byte)((streamId >> 8) & 0xff);
        frame[8] = (byte)(streamId & 0xff);
        for (var i = 0; i < payloadLength; i++)
            frame[9 + i] = (byte)(i & 0xff);
        return frame;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var length = 0;
        foreach (var part in parts) length += part.Length;
        var all = new byte[length];
        var pos = 0;
        foreach (var part in parts)
        {
            part.CopyTo(all.AsSpan(pos));
            pos += part.Length;
        }

        return all;
    }
}
