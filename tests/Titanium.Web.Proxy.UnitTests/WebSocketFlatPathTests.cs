using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.UnitTests.Support;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class WebSocketFlatPathTests
{
    private static readonly string[] ExpectedRelayedTexts = new[] { "one", "two" };
    [TestMethod]
    public async Task CopyToNoTap_DrainsUnreadThenReadsTheTransport()
    {
        using var proxy = new ProxyServer(false, false, false);
        byte[] payload = new byte[9000];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i * 17);
        await using var transport = new MemoryStream(payload);
        await using var http = new HttpStream(proxy, transport, proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(http.TryPrepareFill(out Memory<byte> window));
        int filled = await transport.ReadAsync(window);
        http.CommitDirectFill(filled);
        Assert.IsTrue(http.UnreadCount > 0);
        Assert.IsTrue(transport.Position < payload.Length);

        await using var destination = new MemoryStream();
        await http.CopyToNoTapAsync(destination, CancellationToken.None);
        CollectionAssert.AreEqual(payload, destination.ToArray());
        Assert.IsFalse(http.ReleaseIdleParseBuffer());
        Assert.IsFalse(http.TryPrepareFill(out _));
    }

    [TestMethod]
    public async Task CopyToNoTap_SmallEchoBufferStillCarriesALargerPayload()
    {
        byte[] payload = new byte[20 * 1024];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;
        await using var source = new MemoryStream(payload);
        await using var destination = new MemoryStream();
        await source.CopyToNoTapAsync(destination, CancellationToken.None, TcpHelper.WebSocketEchoBytes);
        CollectionAssert.AreEqual(payload, destination.ToArray());
    }

    [TestMethod]
    public async Task ReleaseIdleParseBuffer_KeepsUnreadBytesAndReturnsOnce()
    {
        using var proxy = new ProxyServer(false, false, false);
        await using var transport = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        await using var http = new HttpStream(proxy, transport, proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(http.TryPrepareFill(out Memory<byte> window));
        int filled = await transport.ReadAsync(window);
        http.CommitDirectFill(filled);
        Assert.IsFalse(http.ReleaseIdleParseBuffer());
        http.ConsumeUnread(http.UnreadCount);
        Assert.IsTrue(http.ReleaseIdleParseBuffer());
        Assert.IsFalse(http.ReleaseIdleParseBuffer());
    }

    [TestMethod]
    public async Task CopyToNoTap_SkipsFlushOnSyscallTransportAndFlushesOtherStreams()
    {
        await using var source = new MemoryStream(new byte[] { 1, 2, 3, 4, 5 });
        await using var syscall = new SyscallFlushStream();
        await source.CopyToNoTapAsync(syscall, CancellationToken.None);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, syscall.Written);
        Assert.AreEqual(0, syscall.Flushes);

        source.Position = 0;
        await using var plain = new PlainFlushStream();
        await source.CopyToNoTapAsync(plain, CancellationToken.None);
        Assert.IsTrue(plain.Flushes > 0);
    }

    [TestMethod]
    public async Task CopyToNoTap_ClampsTheBufferSizeToTheSupportedRange()
    {
        byte[] payload = new byte[300];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;

        // A zero or negative request still copies everything: the window is clamped up to one byte.
        await using var zeroSource = new MemoryStream(payload);
        await using var zeroDestination = new MemoryStream();
        await zeroSource.CopyToNoTapAsync(zeroDestination, CancellationToken.None, bufferBytes: 0);
        CollectionAssert.AreEqual(payload, zeroDestination.ToArray());

        // A request above the cap is clamped down to 64 KiB rather than rented as asked.
        await using var hugeSource = new MemoryStream(payload);
        await using var hugeDestination = new MemoryStream();
        await hugeSource.CopyToNoTapAsync(hugeDestination, CancellationToken.None, bufferBytes: 1_000_000);
        CollectionAssert.AreEqual(payload, hugeDestination.ToArray());
    }

    [TestMethod]
    public async Task SendRaw_ZeroTapCopiesBothDirections()
    {
        byte[] outbound = Encoding.ASCII.GetBytes("client-frame");
        byte[] inbound = Encoding.ASCII.GetBytes("server-frame");
        await using var client = new DuplexBuffer(outbound, holdOpen: false);
        await using var server = new DuplexBuffer(inbound, holdOpen: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var proxy = new ProxyServer(false, false, false);
        await TcpHelper.SendRaw(client, server, proxy.BufferPool, null, null, cts, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        CollectionAssert.AreEqual(outbound, server.Written);
        CollectionAssert.AreEqual(inbound, client.Written);
    }

    [TestMethod]
    public void DataHandlerFlagsFollowSubscriptions()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        Assert.IsFalse(session.HasDataSentHandler);
        Assert.IsFalse(session.HasDataReceivedHandler);
        session.DataSent += (_, _) => { };
        Assert.IsTrue(session.HasDataSentHandler);
        Assert.IsFalse(session.HasDataReceivedHandler);
        session.DataReceived += (_, _) => { };
        Assert.IsTrue(session.HasDataReceivedHandler);
    }

    [TestMethod]
    public async Task OriginSink_PreservesOrderAcrossAnInFlightWriteAndBoundsTheQueue()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        await using var gate = new GateStream();
        var sink = new ExtendedConnectOriginSink();
        Assert.IsTrue(sink.TryWrite(new byte[] { 1 }));
        Assert.IsTrue(sink.TryWrite(Array.Empty<byte>()));
        Assert.IsTrue(sink.TryWrite(new byte[] { 2 }));
        var cts = new CancellationTokenSource();
        sink.Attach(gate, session, cts.Token);
        await gate.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(sink.TryWrite(new byte[] { 3 }));
        gate.Release.TrySetResult();
        sink.CompleteInput();
        await sink.Completed.WaitAsync(TimeSpan.FromSeconds(2));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, gate.Written);
        Assert.IsTrue(gate.Flushes > 0);

        var bounded = new ExtendedConnectOriginSink();
        for (int i = 0; i < ExtendedConnectOriginSink.MaxQueued; i++)
            Assert.IsTrue(bounded.TryWrite(new byte[] { (byte)i }), "slot " + i);
        Assert.IsFalse(bounded.TryWrite(new byte[] { 9 }));
        await using var syscall = new SyscallFlushStream();
        bounded.Attach(syscall, session, CancellationToken.None);
        bounded.CompleteInput();
        await bounded.Completed.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(ExtendedConnectOriginSink.MaxQueued, syscall.Written.Length);
        Assert.AreEqual(0, syscall.Flushes);
    }

    [TestMethod]
    public async Task OriginSink_WritesThroughANetworkStreamWithoutAnExtraQueueHop()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using TcpClient server = await listener.AcceptTcpClientAsync();
        var sink = new ExtendedConnectOriginSink();
        sink.Attach(client.GetStream(), session, CancellationToken.None);
        Assert.IsTrue(sink.TryWrite(new byte[] { 9, 8, 7 }));
        sink.CompleteInput();
        await sink.Completed.WaitAsync(TimeSpan.FromSeconds(2));
        byte[] got = new byte[3];
        int read = await server.GetStream().ReadAsync(got);
        Assert.AreEqual(3, read);
        CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, got);
    }

    [TestMethod]
    public async Task OriginSink_CancellationUnblocksTheWriter()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        await using var gate = new GateStream();
        using var cts = new CancellationTokenSource();
        var sink = new ExtendedConnectOriginSink();
        sink.Attach(gate, session, cts.Token);
        Assert.IsTrue(sink.TryWrite(new byte[] { 4 }));
        await gate.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cts.CancelAsync();
        await sink.Completed.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(sink.InputClosed);
    }

    [TestMethod]
    public async Task Ingress_UsesTheSinkAndTheChannel()
    {
        var state = new Http2StreamState(1);
        state.OriginSink = new ExtendedConnectOriginSink();
        Assert.IsTrue(ExtendedConnectIngress.TryWrite(state, new byte[] { 1 }));
        Assert.IsFalse(ExtendedConnectIngress.IsClosed(state));
        ExtendedConnectIngress.Complete(state);
        Assert.IsTrue(ExtendedConnectIngress.IsClosed(state));
        Assert.IsFalse(ExtendedConnectIngress.TryWrite(state, new byte[] { 2 }));

        var channeled = new Http2StreamState(3);
        channeled.InboundTunnelChannel = System.Threading.Channels.Channel.CreateBounded<ReadOnlyMemory<byte>>(1);
        Assert.IsTrue(ExtendedConnectIngress.TryWrite(channeled, new byte[] { 5 }));
        Assert.IsTrue(channeled.InboundTunnelChannel.Reader.TryRead(out ReadOnlyMemory<byte> read));
        Assert.AreEqual(5, read.Span[0]);
        Assert.IsFalse(ExtendedConnectIngress.IsClosed(channeled));
        ExtendedConnectIngress.Complete(channeled);
        await channeled.InboundTunnelChannel.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(ExtendedConnectIngress.IsClosed(channeled));
    }

    [TestMethod]
    public async Task InterceptRelay_ReusesArgsAndDoesNotKeepAPreviousDrop()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var endPoint = new Models.ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new Network.Tcp.QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        using var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        using var session = new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
        WebSocketFrameInterceptEventArgs? first = null;
        WebSocketFrameInterceptEventArgs? second = null;
        var texts = new List<string>();
        session.BeforeWebSocketFrame += (_, frame) =>
        {
            texts.Add(Encoding.UTF8.GetString(frame.Data));
            if (first is null)
            {
                first = frame;
                frame.Drop();
            }
            else
            {
                second = frame;
            }

            return Task.CompletedTask;
        };

        byte[] frames = Combine(TextFrame("one"), TextFrame("two"));
        await using var client = new DuplexBuffer(frames, holdOpen: false);
        await using var server = new DuplexBuffer([], holdOpen: true);
        await WebSocketInterceptRelay.RelayAsync(client, server, proxy.BufferPool, session, cts);
        CollectionAssert.AreEqual(ExpectedRelayedTexts, texts);
        Assert.AreSame(first, second);
        Assert.AreEqual(9, server.Written.Length);
    }

    [TestMethod]
    public async Task CopyToNoTap_AwaitsAnIncompleteWriteAndStopsWhenThatWriteIsCancelled()
    {
        await using var source = new MemoryStream(new byte[] { 9, 8, 7 });
        await using var slow = new DelayWriteStream();
        await source.CopyToNoTapAsync(slow, CancellationToken.None);
        CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, slow.Written);

        source.Position = 0;
        await using var gated = new GateStream();
        using var cts = new CancellationTokenSource();
        var copy = source.CopyToNoTapAsync(gated, cts.Token).AsTask();
        await gated.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cts.CancelAsync();
        await copy.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task OriginSink_KickBeforeAttachAndAnIncompleteFlushStillComplete()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        var sink = new ExtendedConnectOriginSink();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await using var idle = new MemoryStream();
        sink.Attach(idle, session, cancelled.Token);
        sink.CompleteInput();
        await sink.Completed.WaitAsync(TimeSpan.FromSeconds(2));

        await using var delayed = new DelayWriteStream();
        var flushing = new ExtendedConnectOriginSink();
        flushing.Attach(delayed, session, CancellationToken.None);
        Assert.IsTrue(flushing.TryWrite(new byte[] { 4, 5 }));
        flushing.CompleteInput();
        await flushing.Completed.WaitAsync(TimeSpan.FromSeconds(2));
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, delayed.Written);
        Assert.IsTrue(delayed.Flushes > 0);

        var empty = new Http2StreamState(9);
        Assert.IsFalse(ExtendedConnectIngress.TryWrite(empty, new byte[] { 1 }));
        Assert.IsFalse(ExtendedConnectIngress.IsClosed(empty));
        ExtendedConnectIngress.Complete(empty);
    }

    [TestMethod]
    public async Task RelayStreamToClient_ReportsAFailedReadAndAFailedWrite()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        await ProxyServer.RelayStreamToClientAsync(new ThrowingReadStream(), new MemoryStream(), session, CancellationToken.None);

        await using var source = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        await using var destination = new DelayWriteStream { ThrowOnWrite = true };
        await ProxyServer.RelayStreamToClientAsync(source, destination, session, CancellationToken.None);

        await using var okSource = new MemoryStream(new byte[] { 6 });
        await using var okDestination = new DelayWriteStream();
        await ProxyServer.RelayStreamToClientAsync(okSource, okDestination, session, CancellationToken.None);
        CollectionAssert.AreEqual(new byte[] { 6 }, okDestination.Written);
    }

    [TestMethod]
    public void Prepare_ResetsActionAndReplacesPayload()
    {
        using var proxy = new ProxyServer(false, false, false);
        SessionEventArgs session = TestSessions.Create(proxy);
        var first = new WebSocketFrame
        {
            OpCode = WebsocketOpCode.Text,
            IsFinal = true,
            Data = Encoding.UTF8.GetBytes("keep"),
        };
        var args = new WebSocketFrameInterceptEventArgs(proxy, session.ClientConnection, session,
            WebSocketFrameDirection.ClientToServer, first);
        args.Drop();
        args.Delay = TimeSpan.FromSeconds(1);
        var second = new WebSocketFrame
        {
            OpCode = WebsocketOpCode.Binary,
            IsFinal = false,
            Data = new byte[] { 9 },
        };
        args.Prepare(second);
        Assert.AreEqual(WebsocketOpCode.Binary, args.OpCode);
        Assert.IsFalse(args.IsFinal);
        CollectionAssert.AreEqual(new byte[] { 9 }, args.Data);
        Assert.AreEqual(WebSocketFrameInterceptAction.Forward, args.Action);
        Assert.AreEqual(TimeSpan.Zero, args.Delay);
    }

    private static byte[] TextFrame(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        byte[] frame = new byte[2 + payload.Length];
        frame[0] = 0x81;
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);
        return frame;
    }

    private static byte[] Combine(byte[] left, byte[] right)
    {
        byte[] both = new byte[left.Length + right.Length];
        left.CopyTo(both, 0);
        right.CopyTo(both, left.Length);
        return both;
    }

    private sealed class DelayWriteStream : MemoryStream
    {
        public int Flushes { get; private set; }

        public bool ThrowOnWrite { get; init; }

        public byte[] Written => ToArray();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            Flushes++;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (ThrowOnWrite)
                throw new IOException("origin reset");
            Write(buffer.Span);
        }
    }

    private sealed class ThrowingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("origin closed"));
    }

    private sealed class PlainFlushStream : MemoryStream
    {
        public int Flushes { get; private set; }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyscallFlushStream : MemoryStream, ISyscallTransport
    {
        public int Flushes { get; private set; }

        public byte[] Written => ToArray();

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GateStream : Stream
    {
        private readonly MemoryStream _written = new();
        private int _writes;

        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Flushes { get; private set; }

        public byte[] Written => _written.ToArray();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _written.Length;

        public override long Position
        {
            get => _written.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _written.Write(buffer.Span);
            if (Interlocked.Increment(ref _writes) == 1)
            {
                FirstEntered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class DuplexBuffer : Stream
    {
        private readonly byte[] _inbound;
        private readonly bool _holdOpen;
        private readonly MemoryStream _outbound = new();
        private int _pos;

        public DuplexBuffer(byte[] inbound, bool holdOpen)
        {
            _inbound = inbound;
            _holdOpen = holdOpen;
        }

        public byte[] Written => _outbound.ToArray();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => CopyInbound(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = CopyInbound(buffer.Span);
            if (n > 0 || !_holdOpen)
                return new ValueTask<int>(n);
            return new ValueTask<int>(HoldAsync(cancellationToken));
        }

        public override void Write(byte[] buffer, int offset, int count) => _outbound.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _outbound.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private int CopyInbound(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, _inbound.Length - _pos);
            if (n <= 0)
                return 0;
            _inbound.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        private static async Task<int> HoldAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
