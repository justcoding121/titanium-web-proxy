using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Streams;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Routing;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Commit9GZeroAllocTests
{
    [TestMethod]
    public async Task FrameWriter_DisposeCompletesTheUntokenedWait()
    {
        await using var writer = new Http2FrameWriter(Stream.Null);
        var rented = ArrayPool<byte>.Shared.Rent(16);
        writer.EnqueueRented(rented, 8);
        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await writer.DisposeAsync();
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

    [TestMethod]
    public async Task FrameWriter_CancelDuringWriteStillTerminates()
    {
        await using var stall = new GateStream();
        await using var writer = new Http2FrameWriter(stall);
        var rented = ArrayPool<byte>.Shared.Rent(8);
        writer.EnqueueRented(rented, 8);
        var started = await Task.WhenAny(stall.Started.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(stall.Started.Task, started);
        var dispose = writer.DisposeAsync().AsTask();
        stall.Release();
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public void BodilessMap_GrowsRemovesAndCancelsEverySlot()
    {
        using var cts = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cts);
        var shells = new Http2StreamState[40];
        for (var i = 0; i < shells.Length; i++)
        {
            shells[i] = connection.StreamStatePool.RentSessionless((i * 2) + 1);
            Assert.IsTrue(connection.TrackBodiless(shells[i]));
        }

        Assert.IsFalse(connection.TrackBodiless(shells[0]));
        Assert.AreEqual(40, connection.BodilessActive);
        Assert.IsTrue(connection.TryRemoveBodiless(1, out var removed));
        Assert.AreSame(shells[0], removed);
        Assert.AreEqual(39, connection.BodilessActive);
        connection.ReleaseBodiless(3);
        Assert.AreEqual(38, connection.BodilessActive);
        Assert.IsFalse(connection.TryRemoveBodiless(3, out _));

        var cancelled = connection.CancelAllBodiless();
        Assert.AreEqual(38, cancelled);
        Assert.AreEqual(0, connection.BodilessActive);
        Assert.AreEqual(0, connection.CancelAllBodiless());
        for (var i = 1; i < shells.Length; i++)
        {
            if (i == 1)
                continue;
            Assert.IsTrue(shells[i].IsReset);
            connection.ReturnStreamState(shells[i]);
        }

        connection.ReturnStreamState(shells[0]);
        connection.ReturnStreamState(shells[1]);
    }

    [TestMethod]
    public void SelectFlatInFlight_PicksTheQuietDestinationWithoutADelegate()
    {
        var least = new ClusterConfig
        {
            Id = "c",
            Algorithm = LoadBalanceAlgorithm.LeastRequests,
            Destinations =
            [
                new DestinationConfig { Id = "busy", Address = "10.0.0.1", Port = 80 },
                new DestinationConfig { Id = "idle", Address = "10.0.0.2", Port = 80 },
            ],
        };
        var inFlight = new ConcurrentDictionary<string, long> { ["busy"] = 4 };
        var rowAt = 0;
        Assert.AreEqual("idle", ReverseProxyFastPath.SelectFlatInFlight(
            least, ImmutableClusterSnapshot.Empty, inFlight, ref rowAt)!.Id);
    }

    [TestMethod]
    public async Task DirectWire_FormatsInlineBodyAndFallsBackForInterimLargeAndTrailers()
    {
        var pending = DirectH1PendingStream.Rent();
        pending.Prepare(noBody: false);
        pending.AddHeader((ByteString)":status", (ByteString)"200", false);
        pending.AddHeader((ByteString)"content-length", (ByteString)"4", false);
        pending.AddHeader((ByteString)"content-type", (ByteString)"text/plain", false);
        pending.FinishHeaders(false);
        pending.AppendData("pong"u8);
        pending.Complete();
        Assert.IsTrue(await pending.WaitAsync());
        Assert.IsTrue(pending.UseWire);
        var wire = pending.DetachWire(out var length);
        var text = Encoding.ASCII.GetString(wire!, 0, length);
        StringAssert.StartsWith(text, "HTTP/1.1 200 ");
        StringAssert.Contains(text, "content-length: 4\r\n");
        StringAssert.EndsWith(text, "\r\n\r\npong");
        ArrayPool<byte>.Shared.Return(wire!);
        pending.Return();

        var interim = DirectH1PendingStream.Rent();
        interim.Prepare(false);
        interim.AddHeader((ByteString)":status", (ByteString)"103", false);
        interim.AddHeader((ByteString)"link", (ByteString)"</a>", false);
        interim.AddHeader((ByteString)":status", (ByteString)"204", false);
        interim.FinishHeaders(true);
        Assert.IsTrue(await interim.WaitAsync());
        Assert.IsTrue(interim.SawInterim);
        Assert.IsTrue(interim.Fallback);
        var exchange = interim.BuildExchange();
        Assert.AreEqual(204, exchange.Response.StatusCode);
        interim.Return();

        var large = DirectH1PendingStream.Rent();
        large.Prepare(false);
        large.AddHeader((ByteString)":status", (ByteString)"200", false);
        large.AddHeader((ByteString)"content-length", (ByteString)"70000", false);
        large.FinishHeaders(false);
        large.AppendData(new byte[8]);
        large.Complete();
        Assert.IsTrue(large.Fallback);
        var largeExchange = large.BuildExchange();
        Assert.AreEqual(8, largeExchange.Body.Length);
        large.Return();

        var trailers = DirectH1PendingStream.Rent();
        trailers.Prepare(false);
        trailers.AddHeader((ByteString)":status", (ByteString)"200", false);
        trailers.AddHeader((ByteString)"content-length", (ByteString)"0", false);
        trailers.FinishHeaders(false);
        trailers.AddHeader((ByteString)"x-trail", (ByteString)"1", false);
        trailers.Complete();
        Assert.IsTrue(trailers.SawTrailers);
        var trailerExchange = trailers.BuildExchange();
        Assert.IsNotNull(trailerExchange.TrailingHeaders);
        trailers.Return();

        var again = DirectH1PendingStream.Rent();
        again.Prepare(true, clientClose: true);
        again.AddHeader((ByteString)":status", (ByteString)"200", false);
        again.AddHeader((ByteString)"connection", (ByteString)"close", false);
        again.FinishHeaders(true);
        Assert.IsTrue(again.UseWire);
        Assert.IsTrue(again.CloseAfter);
        var closed = Encoding.ASCII.GetString(again.DetachWire(out var closedLength)!, 0, closedLength);
        StringAssert.Contains(closed, "Connection: close\r\n");
        again.Return();
        Assert.IsTrue(DirectH1PendingStream.PooledForTests > 0);
    }

    [TestMethod]
    public void DirectWire_EncodesTheRequestFromHeaderSlices()
    {
        var bytes = Encoding.ASCII.GetBytes("GET /index HTTP/1.1\r\nHost: example.test\r\nX-Mix: Ab\r\nConnection: keep-alive\r\n\r\n");
        var head = H1FlatWireRelay.TryScanRequestHead(bytes);
        Assert.AreEqual(H1FlatHeadKind.Ready, head.Kind);
        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        H1H2DirectWire.EncodeRequest(encoder, writer, bytes, head, https: false, ReadOnlyMemory<byte>.Empty);
        writer.Flush();
        Assert.IsTrue(stream.Length > 0);

        var absolute = Encoding.ASCII.GetBytes("GET http://example.test/a HTTP/1.1\r\n\r\n");
        var absoluteHead = H1FlatWireRelay.TryScanRequestHead(absolute);
        using var absoluteStream = new MemoryStream();
        using var absoluteWriter = new BinaryWriter(absoluteStream);
        H1H2DirectWire.EncodeRequest(encoder, absoluteWriter, absolute, absoluteHead, https: true, "example.test"u8.ToArray());
        absoluteWriter.Flush();
        Assert.IsTrue(absoluteStream.Length > 0);
        Assert.IsTrue(Http2OriginConnection.AuthorityBytes("example.test", 443, true).Length > 0);
        Assert.IsTrue(Http2OriginConnection.AuthorityBytes("example.test", 8443, true).AsSpan().IndexOf((byte)':') > 0);
    }

    [TestMethod]
    public void StickyOrigin_RejectsClosedAndIdleSockets()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        local.Connect(listener.LocalEndPoint!);
        using var peer = listener.Accept();
        var proxy = new ProxyServer();
        var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        var connection = new TcpServerConnection(proxy, local, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, "sticky");
        Assert.IsTrue(H1FlatWireRelay.StickyReusable(connection, 60));
        Assert.IsTrue(H1FlatWireRelay.StickyReusable(connection, 0));
        connection.LastAccessTick64 = Environment.TickCount64 - 120_000;
        Assert.IsFalse(H1FlatWireRelay.StickyReusable(connection, 60));
        connection.Dispose();
        proxy.Dispose();
    }

    private sealed class GateStream : Stream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult(true);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken);
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
    }
}
