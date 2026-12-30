using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2DuplexLostWakeupAndRssTests
{
    [TestMethod]
    public async Task MultiOrigin_RedrainAtWindowBoundary_DeliversParkedOneByteEndStream()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        var connection = await CreateLoopbackConnectionAsync();
        using var legOutput = new MemoryStream();
        await using var legWriter = new Http2FrameWriter(legOutput);
        var leg = new Http2OriginRelayPool.OriginLeg(connection, legWriter, new SemaphoreSlim(1, 1), false);
        using var clientOutput = new MemoryStream();
        await using var clientWriter = new Http2FrameWriter(clientOutput);
        var streamState = state.RegisterCompressedRelayStream(1);
        streamState.RequestClosed = true;

        var flow = state.ClientSendFlow;
        flow.RegisterStream(1);
        try
        {
            // Consume the RFC default 65,535-byte window exactly as three full 16 KiB frames plus
            // the 16,383-byte partial reservation from the final 16 KiB DATA frame do.
            for (var i = 0; i < 3; i++)
                Assert.AreEqual(16384, flow.TryReservePartial(1, 16384));
            Assert.AreEqual(16383, flow.TryReservePartial(1, 16384));
            Assert.AreEqual(0, flow.AvailableSendCredit(1));

            // The client's WINDOW_UPDATE arrives between TryReservePartial and TryEnqueue: the queue
            // is still empty, so the drain finds nothing; the final 1-byte END_STREAM then parks.
            Assert.IsFalse(flow.OnWindowUpdate(0, 32768));
            Assert.IsFalse(flow.OnWindowUpdate(1, 32768));
            var rented = Http2WireBufferPool.Shared.Rent(Http2FrameIntake.FrameHeaderPrefix + 1);
            rented[Http2FrameIntake.FrameHeaderPrefix] = 0x5A;
            Assert.IsTrue(state.ClientOutboundDeferred.TryEnqueue(1, rented,
                Http2FrameIntake.FrameHeaderPrefix, 1, endStream: true));

            Func<SessionEventArgs, Task> after = static _ => Task.CompletedTask;
            var redrain = typeof(Http2Helper).GetMethod("RedrainIfParked",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            redrain.Invoke(null,
            [
                leg, clientWriter, 1, 1, state.ClientOutboundDeferred, flow, state, false, after,
                NullLogger.Instance
            ]);

            Assert.AreEqual(0, state.ClientOutboundDeferred.PendingCount(1),
                "the parked END_STREAM must be re-drained when originReceiveLeg is non-null");
            Assert.IsFalse(state.Streams.ContainsKey(1),
                "draining the END_STREAM closes and finalizes the half-closed response stream");

            await clientWriter.DisposeAsync();
            var wire = clientOutput.ToArray();
            Assert.AreEqual(9 + 1, wire.Length);
            Assert.AreEqual(1, (wire[0] << 16) | (wire[1] << 8) | wire[2]);
            Assert.AreEqual((byte)Http2FrameType.Data, wire[3]);
            Assert.AreEqual((byte)Http2FrameFlag.EndStream, wire[4]);
            Assert.AreEqual(1, (wire[5] << 24) | (wire[6] << 16) | (wire[7] << 8) | wire[8]);
            Assert.AreEqual(0x5A, wire[9]);
        }
        finally
        {
            state.RemoveStream(1);
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task BenignOriginRst_AfterStreamRemoval_IsSwallowed()
    {
        var wire = Concat(SettingsFrame(), RstFrame(1, Http2ErrorCode.NoError));
        using var input = new MemoryStream(wire, writable: false);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(2, cts);

        await Http2Helper.CopyHttp2FrameAsync(
            input,
            output,
            state,
            static () => throw new InvalidOperationException("no session"),
            static (_, _) => Task.CompletedTask,
            static _ => Task.CompletedTask,
            null,
            false,
            CancellationToken.None,
            NullLogger.Instance,
            httpInterceptionEnabled: false).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(FrameTypes(output.ToArray()).Contains((byte)Http2FrameType.RstStream),
            "a late benign origin RST_STREAM for an already-removed stream must not reach the client");
    }

    [TestMethod]
    public async Task MultiOrigin_BenignOriginRst_AfterStreamRemoval_IsSwallowed()
    {
        var connection = await CreateLoopbackConnectionAsync();
        using var legOutput = new MemoryStream();
        await using var legWriter = new Http2FrameWriter(legOutput);
        var leg = new Http2OriginRelayPool.OriginLeg(connection, legWriter, new SemaphoreSlim(1, 1), false);
        leg.OriginToClient[7] = 3;

        var wire = Concat(SettingsFrame(), RstFrame(7, Http2ErrorCode.Cancel));
        using var input = new MemoryStream(wire, writable: false);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(3, cts);
        try
        {
            await Http2Helper.CopyHttp2FrameAsync(
                input,
                output,
                state,
                static () => throw new InvalidOperationException("no session"),
                static (_, _) => Task.CompletedTask,
                static _ => Task.CompletedTask,
                null,
                false,
                CancellationToken.None,
                NullLogger.Instance,
                httpInterceptionEnabled: false,
                originReceiveLeg: leg).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsFalse(FrameTypes(output.ToArray()).Contains((byte)Http2FrameType.RstStream),
                "multi-origin benign RST_STREAM must be swallowed once the client stream is removed");
        }
        finally
        {
            connection.Dispose();
        }
    }

    [TestMethod]
    public void FullDataFrameBufferPool_RentsExactSizeAndReusesReturnedBuffer()
    {
        var pool = new Http2WireBufferPool(maxPooledBuffers: 4);
        Assert.AreEqual(16393, Http2WireBufferPool.FullFrameBufferSize);

        var full = pool.Rent(Http2WireBufferPool.FullFrameBufferSize);
        Assert.AreEqual(Http2WireBufferPool.FullFrameBufferSize, full.Length);
        Assert.IsTrue(full.Length < 32768, "must not round a 16,393-byte frame up to the 32 KiB bucket");
        Assert.AreEqual(0, pool.PooledCount);

        pool.Return(full);
        Assert.AreEqual(1, pool.PooledCount);
        var reused = pool.Rent(9 + 16384);
        Assert.AreSame(full, reused, "a returned exact frame buffer must come back from the exact pool");
        Assert.AreEqual(0, pool.PooledCount);
        pool.Return(reused);

        var extras = new List<byte[]>();
        for (var i = 0; i < 6; i++)
            extras.Add(pool.Rent(9 + 16384));
        foreach (var buffer in extras)
            pool.Return(buffer);
        Assert.AreEqual(4, pool.PooledCount, "exact pool retention is bounded");

        var small = pool.Rent(64);
        Assert.AreEqual(64, small.Length);
        pool.Return(small);
        Assert.AreEqual(4, pool.PooledCount, "non-full sizes stay on the shared pool and do not enter the exact pool");
    }

    [TestMethod]
    public async Task EnqueueDataFrames_Full16KiBFrame_StaysOneFrame()
    {
        using var output = new MemoryStream();
        await using (var writer = new Http2FrameWriter(output))
        {
            Http2Helper.EnqueueDataFrames(writer, 1, new byte[16384], endStream: true, maxFrameSize: 16384);
        }

        var wire = output.ToArray();
        Assert.AreEqual(9 + 16384, wire.Length);
        Assert.AreEqual(16384, (wire[0] << 16) | (wire[1] << 8) | wire[2]);
        Assert.AreEqual((byte)Http2FrameType.Data, wire[3]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, wire[4]);
    }

    private static byte[] SettingsFrame() => new byte[9]
    {
        0, 0, 0, (byte)Http2FrameType.Settings, 0, 0, 0, 0, 0
    };

    private static byte[] RstFrame(int streamId, Http2ErrorCode errorCode)
    {
        var frame = new byte[9 + 4];
        Http2FrameHeader.Write(frame, 4, Http2FrameType.RstStream, 0, streamId);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9), (uint)errorCode);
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

    private static List<byte> FrameTypes(byte[] wire)
    {
        var types = new List<byte>();
        for (var i = 0; i + 9 <= wire.Length;)
        {
            var len = (wire[i] << 16) | (wire[i + 1] << 8) | wire[i + 2];
            types.Add(wire[i + 3]);
            i += 9 + len;
        }

        return types;
    }

    private static async Task<TcpServerConnection> CreateLoopbackConnectionAsync()
    {
        var proxy = new ProxyServer(false, false, false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint!).Port);
        var accepted = await accept;
        GC.KeepAlive(accepted);

        var stream = new HttpServerStream(proxy, new NetworkStream(client, ownsSocket: true),
            new DefaultBufferPool(), CancellationToken.None);
        return new TcpServerConnection(proxy, client, stream, "origin.test", 80, false,
            default, HttpHeader.Version20, null, null, "h2-duplex-lost-wakeup-test");
    }
}
