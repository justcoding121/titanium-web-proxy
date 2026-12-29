using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class H3OneThreadH2PoolAndDriverTests
{
    [TestMethod]
    public void Pool_RentsMultiplexedAndGrowsWhenSaturatedOrDraining()
    {
        using var pool = new H3OneThreadH2PoolFixture();
        var first = pool.Add("key");
        var sink = new NullSink();
        Assert.IsTrue(pool.Pool.TryRent("key", out var rented));
        Assert.AreSame(first.Owner, rented);
        Assert.IsTrue(pool.Pool.TryOpen("key", "GET", "https", "a:443", "/",
            Array.Empty<(string, string)>(), sink, out var owner, out var id));
        Assert.AreSame(first.Owner, owner);
        Assert.AreEqual(1, id);

        // Saturate the advertised stream limit and require a second connection.
        first.Owner.Connection.OnPlaintext(SettingsFrame(0, (3, 1)));
        Assert.IsFalse(pool.Pool.TryRent("key", out _));
        Assert.IsFalse(pool.Pool.TryOpen("key", "GET", "https", "a:443", "/",
            Array.Empty<(string, string)>(), sink, out _, out _));
        var second = pool.Add("key");
        Assert.IsTrue(pool.Pool.TryRent("key", out var secondRent));
        Assert.AreSame(second.Owner, secondRent);

        // GOAWAY drain makes a connection ineligible; the pool picks the other one.
        first.Owner.Connection.OnPlaintext(GoAwayFrame(1, 0));
        Assert.IsTrue(first.Owner.Connection.IsDraining);
        Assert.IsTrue(pool.Pool.TryRent("key", out var afterGoAway));
        Assert.AreSame(second.Owner, afterGoAway);
    }

    [TestMethod]
    public void Pool_EvictsClosedAndCapsPerKey()
    {
        using var pool = new H3OneThreadH2PoolFixture(maxPerKey: 2);
        var first = pool.Add("key");
        var second = pool.Add("key");
        Assert.AreEqual(2, pool.Pool.ConnectionCountFor("key"));
        first.Owner.ClosedForTest = true;
        pool.Pool.EvictClosed("key");
        Assert.AreEqual(1, pool.Pool.ConnectionCountFor("key"));
        Assert.IsTrue(first.Owner.Closed);

        var third = pool.Add("key");
        var fourth = pool.Add("key");
        Assert.AreEqual(2, pool.Pool.ConnectionCountFor("key"));
        Assert.IsTrue(second.Owner.Closed || third.Owner.Closed || fourth.Owner.Closed);
        pool.Pool.DisposeAll();
        Assert.AreEqual(0, pool.Pool.ConnectionCount);
        Assert.IsTrue(fourth.Owner.Closed);
    }

    [TestMethod]
    public void Pool_DialBookkeepingAndNonDetachable()
    {
        using var pool = new H3OneThreadH2PoolFixture();
        Assert.IsTrue(pool.Pool.TryBeginDial("key"));
        Assert.IsFalse(pool.Pool.TryBeginDial("key"));
        Assert.IsTrue(pool.Pool.IsDialingForTest("key"));
        pool.Pool.EndDial("key", nonDetachable: true);
        Assert.IsFalse(pool.Pool.IsDialingForTest("key"));
        Assert.IsTrue(pool.Pool.IsNonDetachableForTest("key"));
        Assert.IsFalse(pool.Pool.TryBeginDial("key"));
        Assert.IsFalse(pool.Pool.TryRent("key", out _));
        var owner = pool.Add("key");
        Assert.IsTrue(pool.Pool.TryRent("key", out _));
        pool.Pool.Remove("key", owner.Owner);
        Assert.AreEqual(0, pool.Pool.ConnectionCountFor("key"));
    }

    [TestMethod]
    public void Pool_EvictsConnectionThatClosedItself()
    {
        using var pool = new H3OneThreadH2PoolFixture();
        var entry = pool.Add("key");
        entry.Owner.Connection.Abort(1);
        Assert.IsTrue(entry.Owner.IsClosed);
        Assert.IsFalse(pool.Pool.TryRent("key", out _));
        Assert.AreEqual(0, pool.Pool.ConnectionCountFor("key"));
        Assert.IsTrue(entry.Owner.Closed);
    }

    [TestMethod]
    public void Request_WritesHeadersAndDataAsH3Frames()
    {
        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var completed = 0;
        Exception? failed = null;
        var request = new H3OneThreadH2Request(null, stream, default,
            _ => completed++, (_, ex) => failed = ex);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "example.test", "/",
            Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, null);
        _ = connection.TakeOutput();

        connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id, HpackResponse(200)));
        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id, "hello"u8));

        Assert.IsNull(failed);
        Assert.AreEqual(1, completed);
        var frames = ParseH3Frames(output.ToArray());
        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(Http3FrameType.Headers, frames[0].Type);
        Assert.AreEqual(Http3FrameType.Data, frames[1].Type);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(frames[1].Payload));
    }

    [TestMethod]
    public void Request_CoalescedHeadersAndDataFramesAreNotCorruptedByBufferShift()
    {
        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var completed = 0;
        Exception? failed = null;
        var request = new H3OneThreadH2Request(null, stream, default,
            _ => completed++, (_, ex) => failed = ex);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "example.test", "/",
            Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, null);
        _ = connection.TakeOutput();

        var headers = Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id,
            HpackResponseWithContentLength(200, 11));
        var data = Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id, "hello world"u8);
        var coalesced = new byte[headers.Length + data.Length];
        headers.CopyTo(coalesced, 0);
        data.CopyTo(coalesced, headers.Length);
        connection.OnPlaintext(coalesced);

        Assert.IsNull(failed);
        Assert.AreEqual(1, completed);
        var frames = ParseH3Frames(output.ToArray());
        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(Http3FrameType.Headers, frames[0].Type);
        Assert.AreEqual(Http3FrameType.Data, frames[1].Type);
        Assert.AreEqual("hello world", Encoding.ASCII.GetString(frames[1].Payload));
        var decoded = QpackDecoder.Decode(frames[0].Payload);
        Assert.AreEqual("200", decoded.First(h => h.Name == ":status").Value);
        Assert.AreEqual("11", decoded.First(h => h.Name == "content-length").Value);
    }

    [TestMethod]
    public void Request_RelaysInterimHeadersTrailersAndEmptyEnd()
    {
        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var completed = 0;
        var request = new H3OneThreadH2Request(null, stream, default, _ => completed++);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, null);
        _ = connection.TakeOutput();

        connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id, HpackResponse(103)));
        Assert.AreEqual(0, completed);
        connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id, HpackResponse(200)));
        connection.OnPlaintext(Frame(Http2FrameType.Data, 0, id, "body"u8));
        connection.OnPlaintext(Frame(Http2FrameType.Headers,
            (byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream), id, HpackTrailers(("x-trailer", "1"))));
        Assert.AreEqual(1, completed);
        var frames = ParseH3Frames(output.ToArray());
        Assert.AreEqual(4, frames.Count);
        Assert.AreEqual(Http3FrameType.Headers, frames[0].Type);
        Assert.AreEqual(Http3FrameType.Headers, frames[1].Type);
        Assert.AreEqual(Http3FrameType.Data, frames[2].Type);
        Assert.AreEqual(Http3FrameType.Headers, frames[3].Type);
    }

    [TestMethod]
    public void Request_HandlesEmptyDataEndStreamAndEmptyPayload()
    {
        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var completed = 0;
        var request = new H3OneThreadH2Request(null, stream, default, _ => completed++);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, null);
        _ = connection.TakeOutput();
        connection.OnPlaintext(Frame(Http2FrameType.Data, 0, id, ReadOnlySpan<byte>.Empty));
        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id, ReadOnlySpan<byte>.Empty));
        Assert.AreEqual(1, completed);
        var frames = ParseH3Frames(output.ToArray());
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual(Http3FrameType.Data, frames[0].Type);
        Assert.AreEqual(0, frames[0].Payload.Length);
    }

    [TestMethod]
    public void Request_OriginResetFailsWithStreamException()
    {
        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        Exception? error = null;
        var request = new H3OneThreadH2Request(null, stream, default, null, (_, ex) => error = ex);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, null);
        _ = connection.TakeOutput();
        connection.OnPlaintext(Frame(Http2FrameType.RstStream, 0, id, new byte[] { 0, 0, 0, 8 }));
        Assert.IsInstanceOfType<Http3StreamException>(error);
        request.OnReset(id, 8);
        Assert.AreEqual(0, request.PendingFramesForTest);
        request.Dispose();
    }

    [TestMethod]
    public void Request_ClientCancelCancelsOriginStream()
    {
        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var owner = new FakeOwner(connection);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Exception? error = null;
        var request = new H3OneThreadH2Request(null, stream, cts.Token, null, (_, ex) => error = ex);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, owner);
        _ = connection.TakeOutput();
        connection.OnPlaintext(Frame(Http2FrameType.Data, 0, id, "x"u8));
        Assert.AreEqual(1, owner.Cancels);
        Assert.IsInstanceOfType<Http3StreamException>(error);
    }

    [TestMethod]
    public async Task Request_PendingWriteBlocksOriginReadAndResumes()
    {
        var blocking = new BlockingWriteStream();
        var stream = new Http3QuicStream(blocking, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var loop = new FakeLoop { IsCurrent = true };
        var owner = new FakeOwner(connection);
        var completed = 0;
        var request = new H3OneThreadH2Request(loop, stream, default, _ => completed++, null);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, owner);
        _ = connection.TakeOutput();
        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id, new byte[300]));
        Assert.IsTrue(request.IsWriteBlocked);
        Assert.AreEqual(0, completed);

        loop.IsCurrent = false;
        blocking.Complete();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (completed == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(1, completed, "the pending write must resume on the loop and finish the request");
    }

    [TestMethod]
    public async Task Origin_StartsFlushesReadsAndClosesOnGoAway()
    {
        await using var pair = await H2OriginPair.ConnectAsync();
        var loop = new FakeLoop { IsCurrent = true };
        using var pool = new H3OneThreadH2Pool();
        var origin = new H3OneThreadH2Origin(loop, pool, "key", pair.Proxy, pair.Connection, pair.Client!);
        Assert.IsTrue(pool.Add("key", origin));
        Assert.IsTrue(origin.Start());
        loop.FlushWatched();
        string preface = await pair.ReadServerPlainAsync(39);
        StringAssert.StartsWith(preface, "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");

        var output = new MemoryStream();
        var stream = new Http3QuicStream(output, requiresExplicitFlush: false, atReadEnd: true);
        var completed = 0;
        var request = new H3OneThreadH2Request(loop, stream, default, _ => completed++);
        Assert.IsTrue(origin.Connection.TryOpenStream("GET", "https", "localhost", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, origin);
        Assert.IsTrue(origin.TryFlushOutput());
        string requestBytes = await pair.ReadServerPlainAsync(64);
        Assert.IsTrue(requestBytes.Length > 0);
        Assert.IsFalse(origin.IsWriteArmedForTest);

        await pair.Server.WriteAsync(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id, HpackResponse(200)));
        await pair.Server.WriteAsync(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id, "ok"u8));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (completed == 0 && DateTime.UtcNow < deadline)
        {
            loop.Fire(origin.Fd);
            if (completed == 0)
            {
                await Task.Delay(5);
            }
        }

        Assert.AreEqual(1, completed);
        Assert.AreEqual(2, ParseH3Frames(output.ToArray()).Count);

        // A GOAWAY with no active streams drains and closes the origin.
        await pair.Server.WriteAsync(GoAwayFrame(3, 0));
        loop.Fire(origin.Fd);
        Assert.IsTrue(origin.IsClosed);
        Assert.IsTrue(loop.UnwatchCount > 0);
        Assert.AreEqual(0, pool.ConnectionCount);
    }

    [TestMethod]
    public async Task Origin_CancelStreamAndClosedSocketCleanUp()
    {
        await using var pair = await H2OriginPair.ConnectAsync();
        var loop = new FakeLoop { IsCurrent = true };
        using var pool = new H3OneThreadH2Pool();
        var origin = new H3OneThreadH2Origin(loop, pool, "key", pair.Proxy, pair.Connection, pair.Client!);
        Assert.IsTrue(pool.Add("key", origin));
        Assert.IsTrue(origin.Start());
        loop.FlushWatched();
        var request = new H3OneThreadH2Request(loop, new Http3QuicStream(new MemoryStream(), false, true), default);
        Assert.IsTrue(origin.Connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, origin);
        origin.CancelStream(id);
        Assert.AreEqual(0, origin.Connection.ActiveStreams);
        origin.CancelStream(id);

        pair.ServerSocket.Shutdown(SocketShutdown.Both);
        pair.ServerSocket.Close();
        loop.Fire(origin.Fd);
        XCTAssertClosed(origin, loop, pool);
        origin.Close();
        origin.Close();
        origin.CancelStream(99);
    }

    private static void XCTAssertClosed(H3OneThreadH2Origin origin, FakeLoop loop, H3OneThreadH2Pool pool)
    {
        Assert.IsTrue(origin.IsClosed);
        Assert.AreEqual(0, pool.ConnectionCount);
        Assert.IsTrue(loop.UnwatchCount > 0);
    }

    private static byte[] SettingsFrame(int id, params (int Id, long Value)[] settings)
    {
        var payload = new byte[settings.Length * 6];
        for (var i = 0; i < settings.Length; i++)
        {
            var at = i * 6;
            payload[at] = (byte)((settings[i].Id >> 8) & 0xff);
            payload[at + 1] = (byte)(settings[i].Id & 0xff);
            payload[at + 2] = (byte)((settings[i].Value >> 24) & 0xff);
            payload[at + 3] = (byte)((settings[i].Value >> 16) & 0xff);
            payload[at + 4] = (byte)((settings[i].Value >> 8) & 0xff);
            payload[at + 5] = (byte)(settings[i].Value & 0xff);
        }

        return Frame(Http2FrameType.Settings, 0, id, payload);
    }

    private static byte[] GoAwayFrame(int lastStreamId, long error)
    {
        var payload = new byte[8];
        payload[3] = (byte)(lastStreamId & 0xff);
        payload[7] = (byte)(error & 0xff);
        return Frame(Http2FrameType.GoAway, 0, 0, payload);
    }

    private static byte[] Frame(Http2FrameType type, byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        H3OneThreadH2Connection.WriteFrameHeader(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] HpackResponse(int status)
    {
        using var stream = new MemoryStream();
        if (status == 200)
        {
            stream.WriteByte(0x88);
            return stream.ToArray();
        }

        stream.WriteByte(0);
        WriteString(stream, ":status");
        WriteString(stream, status.ToString());
        return stream.ToArray();
    }

    private static byte[] HpackResponseWithContentLength(int status, int contentLength)
    {
        using var stream = new MemoryStream();
        if (status == 200)
        {
            stream.WriteByte(0x88);
        }
        else
        {
            stream.WriteByte(0);
            WriteString(stream, ":status");
            WriteString(stream, status.ToString());
        }

        stream.WriteByte(0x0f);
        stream.WriteByte(0x0d);
        WriteString(stream, contentLength.ToString());
        return stream.ToArray();
    }

    private static byte[] HpackTrailers(params (string Name, string Value)[] headers)
    {
        using var stream = new MemoryStream();
        foreach (var (name, value) in headers)
        {
            stream.WriteByte(0);
            WriteString(stream, name);
            WriteString(stream, value);
        }

        return stream.ToArray();
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.WriteByte((byte)bytes.Length);
        stream.Write(bytes);
    }

    private static List<(ulong Type, byte[] Payload)> ParseH3Frames(byte[] data)
    {
        var frames = new List<(ulong, byte[])>();
        var offset = 0;
        while (offset < data.Length)
        {
            var type = ReadVarInt(data, ref offset);
            var length = (int)ReadVarInt(data, ref offset);
            frames.Add((type, data.AsSpan(offset, length).ToArray()));
            offset += length;
        }

        return frames;
    }

    private static ulong ReadVarInt(byte[] data, ref int offset)
    {
        var first = data[offset++];
        int extra = (first & 0xC0) >> 6;
        var value = (ulong)(first & 0x3F);
        if (extra == 0)
        {
            return value;
        }

        var remaining = extra switch { 1 => 1, 2 => 3, _ => 7 };
        for (var i = 0; i < remaining; i++)
        {
            value = (value << 8) | data[offset++];
        }

        return value;
    }

    private sealed class NullSink : IH3OneThreadH2StreamSink
    {
        public void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream)
        {
        }

        public void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream)
        {
        }

        public void OnReset(int streamId, long errorCode)
        {
        }
    }

    private sealed class PoolFixture : IDisposable
    {
        internal PoolFixture(int maxPerKey)
        {
            Pool = new H3OneThreadH2Pool(maxPerKey);
        }

        internal H3OneThreadH2Pool Pool { get; }

        internal Entry Add(string key)
        {
            var entry = new Entry();
            Assert.IsTrue(Pool.Add(key, entry.Owner));
            return entry;
        }

        public void Dispose() => Pool.DisposeAll();
    }

    private sealed class H3OneThreadH2PoolFixture : IDisposable
    {
        private readonly PoolFixture _fixture;

        internal H3OneThreadH2PoolFixture(int maxPerKey = 4)
        {
            _fixture = new PoolFixture(maxPerKey);
        }

        internal H3OneThreadH2Pool Pool => _fixture.Pool;

        internal Entry Add(string key) => _fixture.Add(key);

        public void Dispose() => _fixture.Dispose();
    }

    private sealed class Entry
    {
        internal FakeOwner Owner { get; } = new(new H3OneThreadH2Connection());
    }

    private sealed class FakeOwner : IH3OneThreadH2Owner
    {
        internal FakeOwner(H3OneThreadH2Connection connection)
        {
            Connection = connection;
        }

        public H3OneThreadH2Connection Connection { get; }

        public bool IsClosed => ClosedForTest || Connection.IsClosed;

        internal bool ClosedForTest { get; set; }

        internal bool Closed { get; private set; }

        internal int Flushes { get; private set; }

        internal int Cancels { get; private set; }

        internal int Unblocked { get; private set; }

        public bool TryFlushOutput()
        {
            Flushes++;
            return true;
        }

        public void CancelStream(int streamId)
        {
            Cancels++;
            Connection.TryCancelStream(streamId, 8);
        }

        public void OnStreamUnblocked() => Unblocked++;

        public void Close()
        {
            Closed = true;
            if (!Connection.IsClosed)
            {
                Connection.Abort(2);
            }
        }
    }

    private sealed class FakeLoop : IH3OneThreadH2Loop
    {
        private readonly Dictionary<int, Action<uint>> _handlers = new();

        public bool IsCurrent { get; set; } = true;

        internal List<int> Watched { get; } = new();

        internal int UnwatchCount { get; private set; }

        internal int PostCount { get; private set; }

        public void WatchOrigin(int fd, Action<uint> onReady)
        {
            Watched.Add(fd);
            _handlers[fd] = onReady;
        }

        public void SetOriginHandler(int fd, Action<uint> onReady) => _handlers[fd] = onReady;

        public void ModifyOrigin(int fd, bool write)
        {
        }

        public void UnwatchOrigin(int fd)
        {
            UnwatchCount++;
            _handlers.Remove(fd);
        }

        public void Post(Action work)
        {
            PostCount++;
            work();
        }

        internal void Fire(int fd)
        {
            if (_handlers.TryGetValue(fd, out var handler))
            {
                handler(1);
            }
        }

        internal void FlushWatched()
        {
            _ = _handlers;
        }
    }

    private sealed class BlockingWriteStream : Stream
    {
        private readonly List<(byte[] Data, TaskCompletionSource Source)> _pending = new();
        private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int WrittenBytes { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var copy = buffer.ToArray();
            WrittenBytes += copy.Length;
            _pending.Add((copy, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
            return new ValueTask(_gate.Task);
        }

        internal void Complete() => _gate.TrySetResult();
    }

    private sealed class H2OriginPair : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly TcpClient _accepted;
        private readonly X509Certificate2 _certificate;

        private H2OriginPair(ProxyServer proxy, TcpListener listener, TcpClient accepted,
            X509Certificate2 certificate, Socket serverSocket, TlsStream server,
            TlsStream clientTls, HttpServerStream stream, TcpServerConnection connection,
            H3OneThreadOriginTls? client)
        {
            Proxy = proxy;
            _listener = listener;
            _accepted = accepted;
            _certificate = certificate;
            ServerSocket = serverSocket;
            Server = server;
            ClientTls = clientTls;
            Stream = stream;
            Connection = connection;
            Client = client;
        }

        internal ProxyServer Proxy { get; }

        internal Socket ServerSocket { get; }

        internal TlsStream Server { get; }

        internal TlsStream ClientTls { get; }

        internal HttpServerStream Stream { get; }

        internal TcpServerConnection Connection { get; }

        internal H3OneThreadOriginTls? Client { get; }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            _accepted.Dispose();
            _listener.Stop();
            Proxy.Dispose();
            _certificate.Dispose();
            await Task.CompletedTask;
        }

        internal async Task<string> ReadServerPlainAsync(int maxBytes)
        {
            var buffer = new byte[maxBytes];
            var read = await Server.ReadAsync(buffer);
            return Encoding.ASCII.GetString(buffer, 0, read);
        }

        internal static async Task<H2OriginPair> ConnectAsync()
        {
            var certificate = CreateCertificate();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = listener.AcceptTcpClientAsync();
            var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var accepted = await accept;
            var server = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: true);
            var clientTls = new TlsStream(clientTcp.GetStream(), leaveInnerStreamOpen: true);
            await Task.WhenAll(
                server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                }),
                clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                }));
            var proxy = new ProxyServer(false, false, false);
            var stream = new HttpServerStream(proxy, clientTls, new DefaultBufferPool(), default);
            var connection = new TcpServerConnection(proxy, clientTcp.Client, stream, "localhost",
                ((IPEndPoint)listener.LocalEndpoint).Port, true, SslApplicationProtocol.Http2,
                new Version(2, 0), null, null, "h2-origin-test");
            var attached = H3OneThreadOriginTls.TryAttach(connection);
            clientTcp.Client.Blocking = false;
            return new H2OriginPair(proxy, listener, accepted, certificate, accepted.Client, server,
                clientTls, stream, connection, attached);
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost",
                rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        }
    }
}
