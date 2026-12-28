using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Step 3a runtime-count proof suite. Each test drives a real loopback or in-memory path and asserts the
///     bounded in-flight / queue / flow-control counters directly instead of relying on static code reading.
/// </summary>
[TestClass]
public class Step3aMinimalAsyncAndBackpressureAuditTests
{
    [TestMethod]
    public void H2H1InboundRing_CapIsFourMiB_AndRefusesOverflowWithoutGrowth()
    {
        const int cap = 4 * 1024 * 1024;
        Assert.AreEqual(cap, H2H1InboundRing.MaxUnreadBytes, "ring cap must be 4 MiB");
        Assert.IsTrue(H2H1InboundRing.SegmentBytes <= 65536,
            "ring segments must stay in the 64 KiB SOH bucket, got " + H2H1InboundRing.SegmentBytes);

        var ring = new H2H1InboundRing();
        try
        {
            var chunk = new byte[60 * 1024];
            var accepted = 0;
            while (ring.TryAppend(chunk, endStream: false))
            {
                accepted++;
                Assert.IsTrue(accepted < 200, "ring should refuse well before 200 chunks");
            }

            var queuedAtRefusal = ring.QueuedBytes;
            var segmentsAtRefusal = ring.RentedSegments;
            Assert.IsTrue(accepted > 0, "ring should accept at least one chunk");
            Assert.IsTrue(queuedAtRefusal <= cap, "queued bytes must stay <= 4 MiB, got " + queuedAtRefusal);
            Assert.IsTrue(queuedAtRefusal > cap - chunk.Length, "ring should fill up to the cap before refusing");
            Assert.IsFalse(ring.TryAppend(chunk, endStream: false), "overflow append must be refused");
            Assert.AreEqual(queuedAtRefusal, ring.QueuedBytes, "refused append must not change queued bytes");
            Assert.AreEqual(segmentsAtRefusal, ring.RentedSegments, "refused append must not rent segments");
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void H2H1DeclaredStream_RefusesAtFourMiB_UnderSlowReader()
    {
        const int declared = H2H1InboundRing.MaxUnreadBytes + 1;
        var body = H2H1InboundBody.OpenDeclaredStream(declared);
        try
        {
            var chunk = new byte[60 * 1024];
            var accepted = 0;
            while (body.TryAppend(chunk, endStream: false))
            {
                accepted++;
                Assert.IsTrue(accepted < 200, "declared stream should refuse before 200 chunks");
            }

            Assert.IsTrue(accepted > 0, "declared stream should accept at least one chunk");
            var queued = (long)accepted * chunk.Length;
            Assert.IsTrue(queued <= H2H1InboundRing.MaxUnreadBytes,
                "accepted bytes must stay <= 4 MiB, got " + queued);
            Assert.IsFalse(body.TryAppend(chunk, endStream: false), "append past the cap must be refused");
        }
        finally
        {
            body.Cancel();
            body.Return();
        }
    }

    [TestMethod]
    public async Task Http2FrameWriter_HighWaterMarkStaysAtOrBelow512_UnderStalledDrain()
    {
        Assert.AreEqual(512, Http2FrameWriter.MaxQueuedFrames, "writer queue cap must be 512");
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);

        var primer = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRented(primer, 32);
        var started = await Task.WhenAny(stall.WaitForWriteStarted(), Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreSame(stall.WaitForWriteStarted(), started, "drain did not reach WriteAsync");

        try
        {
            for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames + 64; i++)
            {
                var rented = ArrayPool<byte>.Shared.Rent(32);
                writer.EnqueueRentedSlice(rented, 0, 32, completeBatch: true);
            }

            Assert.IsTrue(writer.HighWaterMark <= Http2FrameWriter.MaxQueuedFrames,
                "HighWaterMark exceeded 512: " + writer.HighWaterMark);
            Assert.IsTrue(writer.HighWaterMark >= 1, "HighWaterMark should record queued frames");
        }
        finally
        {
            stall.Release();
        }

        var fault = await Assert.ThrowsExceptionAsync<IOException>(
            () => writer.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(fault.Message.Contains("queue limit exceeded", StringComparison.Ordinal),
            "unexpected fault: " + fault.Message);
    }

    [TestMethod]
    public async Task Http2FlowController_BlocksDataWhenWindowExhausted_AndResumesOnWindowUpdate()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        Assert.AreEqual(Http2FlowController.InitialConnectionWindow, flow.AvailableSendCredit(1),
            "fresh stream should expose the initial window credit");

        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);
        Assert.AreEqual(0, flow.AvailableSendCredit(1), "exhausted stream must expose zero send credit");

        var blocked = flow.ReserveAsync(1, 1024, CancellationToken.None).AsTask();
        await Task.Delay(150);
        Assert.IsFalse(blocked.IsCompleted, "reservation must block while the window is exhausted");
        Assert.AreEqual(0, flow.AvailableSendCredit(1));

        flow.OnWindowUpdate(1, 1024);
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(blocked.IsCompletedSuccessfully, "reservation must resume after WINDOW_UPDATE");
        Assert.AreEqual(0, flow.AvailableSendCredit(1), "resumed reservation must consume the granted credit");
    }

    [TestMethod]
    public async Task WebSocketFrameWriter_SerializesToOneWriteInFlight_UnderSlowPeer()
    {
        using var stall = new StallStream();
        using var writeLock = new SemaphoreSlim(1, 1);
        var writer = new WebSocketFrameWriter(stall, mask: false, writeLock, null);

        var first = writer.WriteTextAsync("one");
        var started = await Task.WhenAny(stall.WaitForWriteStarted(), Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreSame(stall.WaitForWriteStarted(), started, "first frame never reached the peer stream");

        var second = writer.WriteTextAsync("two");
        await Task.Delay(150);
        Assert.IsFalse(second.IsCompleted, "second frame must wait while the first is in flight");
        Assert.AreEqual(1, stall.MaxConcurrentWrites, "more than one write was in flight for one direction");

        stall.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, stall.MaxConcurrentWrites, "writer must serialize all writes on one direction");
        Assert.AreEqual(2, stall.WriteCount, "both frames should reach the peer once");
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task SseChunk_ReachesClientBeforeStreamEnd()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var originPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var releaseOrigin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originTask = Task.Run(async () =>
        {
            using var sock = await listener.AcceptTcpClientAsync();
            await using var stream = sock.GetStream();
            var request = new byte[4096];
            var read = await stream.ReadAsync(request);
            Assert.IsTrue(read > 0, "origin never received a request");
            var head = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n" +
                "c\r\ndata: ping\n\n\r\n");
            await stream.WriteAsync(head);
            await stream.FlushAsync();
            await releaseOrigin.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
            await stream.WriteAsync(end);
            await stream.FlushAsync();
        });

        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            await using var stream = client.GetStream();
            var request = Encoding.ASCII.GetBytes(
                $"GET http://127.0.0.1:{originPort}/sse HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(request);

            var received = new StringBuilder();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(3000));
            var sw = Stopwatch.StartNew();
            var buffer = new byte[4096];
            while (sw.ElapsedMilliseconds < 3000 && !received.ToString().Contains("data: ping", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    break;
                }

                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            Assert.IsTrue(received.ToString().Contains("data: ping", StringComparison.Ordinal),
                "SSE chunk did not arrive before the origin ended the stream; received: " + received);
            Assert.IsTrue(sw.ElapsedMilliseconds < 3000,
                "SSE chunk took too long: " + sw.ElapsedMilliseconds + " ms");
        }
        finally
        {
            releaseOrigin.TrySetResult();
            proxy.Stop();
            listener.Stop();
        }

        await originTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class StallStream : Stream
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeWrites;
        private int maxConcurrentWrites;
        private int writeCount;

        public int MaxConcurrentWrites => Volatile.Read(ref maxConcurrentWrites);
        public int WriteCount => Volatile.Read(ref writeCount);

        public void Release() => gate.TrySetResult();
        public Task WaitForWriteStarted() => started.Task;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref activeWrites);
            UpdateMax(ref maxConcurrentWrites, current);
            Interlocked.Increment(ref writeCount);
            started.TrySetResult();
            try
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref activeWrites);
            }
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            int current;
            while (candidate > (current = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, candidate, current) == current)
                {
                    break;
                }
            }
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }
}
