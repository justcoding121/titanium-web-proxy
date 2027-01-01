using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class Http2ShardClientRelayAffinityTests
{
    [TestMethod]
    public async Task RealHttp2RequestDecodesAndAnswersWithoutThreadPoolForConnectionSteps()
    {
        using var pair = await LoopbackPair.CreateAsync();
        using var relayCts = new CancellationTokenSource();
        using var proxy = new ProxyServer();
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1"
        };

        var steps = new ConcurrentBag<(string Step, int ThreadId, bool OnThreadPool)>();
        Http2ConnectionState? connectionState = null;

        var relayTask = Http2Helper.SendHttp2(
            pair.ProxySideStream,
            new NullOriginStream(relayCts.Token),
            () => new SessionEventArgs(
                proxy,
                endPoint,
                new HttpClientStream(
                    proxy,
                    new QuicClientConnection(proxy,
                        new IPEndPoint(IPAddress.Loopback, 4433),
                        new IPEndPoint(IPAddress.Loopback, 12345)),
                    Stream.Null,
                    proxy.BufferPool,
                    relayCts.Token),
                null,
                relayCts),
            (args, _) =>
            {
                args.Ok("ok");
                return Task.CompletedTask;
            },
            static (_, _) => Task.CompletedTask,
            static _ => Task.CompletedTask,
            static _ => { },
            relayCts,
            connectionId: 7,
            NullLogger.Instance,
            httpInterceptionEnabled: true,
            onConnectionStateCreated: state =>
            {
                connectionState = state;
                state.ConnectionStepObserver = step => steps.Add(
                    (step, Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread));
            });

        try
        {
            Assert.IsNotNull(connectionState);
            Assert.AreEqual(0, pair.ProxySideStream.ReadOnThreadPool ? 1 : 0,
                "shard transport read must not run on the thread pool");

            await pair.ClientStream.WriteAsync(Concat(
                SettingsFrame(),
                WindowUpdateFrame(streamId: 0, increment: 1024),
                HeadersFrame(streamId: 1, RequestHeaderBlock())));
            await pair.ClientStream.FlushAsync();

            var response = await ReadUntilResponseHeadersAsync(pair.ClientStream, streamId: 1,
                TimeSpan.FromSeconds(10));
            Assert.IsTrue(response.Payload.Length > 0, "expected response HEADERS payload");
            Assert.AreEqual(0x88, response.Payload[0],
                "expected HPACK indexed :status 200 in the answered response");

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (steps.Count(s => s.Step is "hpack-decode" or "stream-open" or "flow-window-update") < 3
                   && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            var shardThreadId = pair.ProxySideStream.ReadThreadId;
            Assert.AreNotEqual(0, shardThreadId);
            Assert.AreNotEqual(Environment.CurrentManagedThreadId, shardThreadId);
            Assert.IsFalse(pair.ProxySideStream.ReadOnThreadPool);
            Assert.IsFalse(pair.ProxySideStream.WriteOnThreadPool,
                "shard transport write must not run on the thread pool");

            foreach (var step in new[] { "hpack-decode", "stream-open", "flow-window-update" })
            {
                var observed = steps.Where(s => s.Step == step).ToArray();
                Assert.IsTrue(observed.Length > 0, $"connection step '{step}' was not observed");
                foreach (var entry in observed)
                {
                    Assert.IsFalse(entry.OnThreadPool, $"'{step}' ran on the thread pool");
                    Assert.AreEqual(shardThreadId, entry.ThreadId,
                        $"'{step}' must run on the shard loop thread");
                }
            }
        }
        finally
        {
            relayCts.Cancel();
            try
            {
                await relayTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
            {
                // Connection teardown cancels the relay.
            }
            catch (AggregateException)
            {
                // Connection teardown faults the relay task.
            }
        }
    }

    private static async Task<Frame> ReadUntilResponseHeadersAsync(NetworkStream stream, int streamId,
        TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        var header = new byte[9];
        while (true)
        {
            if (!await ReadExactAsync(stream, header, timeoutCts.Token))
                throw new TimeoutException("Connection closed before the response HEADERS frame arrived.");

            var length = (header[0] << 16) | (header[1] << 8) | header[2];
            var payload = new byte[length];
            if (length > 0 && !await ReadExactAsync(stream, payload, timeoutCts.Token))
                throw new TimeoutException("Connection closed inside the response frame.");

            var type = (Http2FrameType)header[3];
            var flags = (Http2FrameFlag)header[4];
            var id = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5, 4)) & 0x7fffffff;
            if (type == Http2FrameType.Headers && id == streamId
                && (flags & Http2FrameFlag.EndHeaders) != 0)
            {
                return new Frame(type, flags, id, payload);
            }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
            if (read == 0)
                return false;
            offset += read;
        }

        return true;
    }

    private static byte[] RequestHeaderBlock()
    {
        var authority = Encoding.ASCII.GetBytes("localhost");
        var block = new byte[4 + 1 + authority.Length];
        block[0] = 0x82; // :method GET
        block[1] = 0x86; // :scheme http
        block[2] = 0x84; // :path /
        block[3] = 0x01; // literal header without indexing, indexed name :authority
        block[4] = (byte)authority.Length;
        authority.CopyTo(block, 5);
        return block;
    }

    private static byte[] SettingsFrame() => FrameBytes((byte)Http2FrameType.Settings, 0, 0, Array.Empty<byte>());

    private static byte[] WindowUpdateFrame(int streamId, int increment)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(payload, increment);
        return FrameBytes((byte)Http2FrameType.WindowUpdate, 0, streamId, payload);
    }

    private static byte[] HeadersFrame(int streamId, byte[] block) =>
        FrameBytes((byte)Http2FrameType.Headers,
            (byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream), streamId, block);

    private static byte[] FrameBytes(byte type, byte flags, int streamId, byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        frame[0] = (byte)(payload.Length >> 16);
        frame[1] = (byte)(payload.Length >> 8);
        frame[2] = (byte)payload.Length;
        frame[3] = type;
        frame[4] = flags;
        frame[5] = (byte)((streamId >> 24) & 0x7f);
        frame[6] = (byte)((streamId >> 16) & 0xff);
        frame[7] = (byte)((streamId >> 8) & 0xff);
        frame[8] = (byte)(streamId & 0xff);
        payload.CopyTo(frame, 9);
        return frame;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var length = parts.Sum(p => p.Length);
        var result = new byte[length];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private readonly struct Frame
    {
        internal Frame(Http2FrameType type, Http2FrameFlag flags, int streamId, byte[] payload)
        {
            Type = type;
            Flags = flags;
            StreamId = streamId;
            Payload = payload;
        }

        internal Http2FrameType Type { get; }
        internal Http2FrameFlag Flags { get; }
        internal int StreamId { get; }
        internal byte[] Payload { get; }
    }

    private sealed class LoopbackPair : IDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client;
        private readonly TcpClient server;

        private LoopbackPair(TcpListener listener, TcpClient client, TcpClient server,
            ThreadingInspectingStream proxySideStream)
        {
            this.listener = listener;
            this.client = client;
            this.server = server;
            ProxySideStream = proxySideStream;
        }

        internal NetworkStream ClientStream => client.GetStream();

        internal ThreadingInspectingStream ProxySideStream { get; }

        internal static async Task<LoopbackPair> CreateAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var client = new TcpClient();
                var connect = client.ConnectAsync(IPAddress.Loopback, port);
                var server = await listener.AcceptTcpClientAsync();
                await connect;
                var stream = new ThreadingInspectingStream(server.GetStream());
                return new LoopbackPair(listener, client, server, stream);
            }
            catch
            {
                listener.Stop();
                throw;
            }
        }

        public void Dispose()
        {
            try { ProxySideStream.Dispose(); }
            catch { /* best effort */ }
            try { client.Dispose(); }
            catch { /* best effort */ }
            try { server.Dispose(); }
            catch { /* best effort */ }
            try { listener.Stop(); }
            catch { /* best effort */ }
        }
    }

    private sealed class ThreadingInspectingStream : Stream
    {
        private readonly NetworkStream inner;
        private int readThreadId;
        private int writeThreadId;
        private int readOnThreadPool;
        private int writeOnThreadPool;

        internal ThreadingInspectingStream(NetworkStream inner)
        {
            this.inner = inner;
        }

        internal int ReadThreadId => Volatile.Read(ref readThreadId);

        internal int WriteThreadId => Volatile.Read(ref writeThreadId);

        internal bool ReadOnThreadPool => Volatile.Read(ref readOnThreadPool) != 0;

        internal bool WriteOnThreadPool => Volatile.Read(ref writeOnThreadPool) != 0;

        public override bool CanTimeout => inner.CanTimeout;

        public override int ReadTimeout
        {
            get => inner.ReadTimeout;
            set => inner.ReadTimeout = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Volatile.Write(ref readThreadId, Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Volatile.Write(ref readOnThreadPool, 1);
            return inner.Read(buffer, offset, count);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Volatile.Write(ref writeThreadId, Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Volatile.Write(ref writeOnThreadPool, 1);
            inner.Write(buffer, offset, count);
        }

        public override void Flush() => inner.Flush();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
