using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class Http2ShardProductionWireTests
{
    [TestMethod]
    public async Task RealLoopbackHttp2ConnectionReadsAndWritesOnShardThread()
    {
        using var pair = await LoopbackPair.CreateAsync();
        var transport = new Http2ShardStreamTransport(pair.ClientStream);
        var duplex = new Http2ShardDuplexStream();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks
        {
            OnFrame = duplex.OnFrame,
            OnClosed = _ => duplex.MarkClosed()
        }, clientDescriptor: 3, shardCount: 2);
        Assert.IsNotNull(loop);
        duplex.Attach(loop);
        try
        {
            var settings = Frame((byte)Http2FrameType.Settings, 0, 0, new byte[] { 0, 1, 0, 0, 0, 0 });
            await pair.ServerStream.WriteAsync(settings);
            await pair.ServerStream.FlushAsync();
            var readBuffer = new byte[9 + 6];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await duplex.ReadAsync(readBuffer, timeout.Token);
            Assert.AreEqual(15, read);
            CollectionAssert.AreEqual(settings, readBuffer);

            var response = Frame((byte)Http2FrameType.Settings, 0x1, 0, Array.Empty<byte>());
            await duplex.WriteAsync(response);
            var fromPeer = await ReadExactAsync(pair.ServerStream, response.Length, TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(response, fromPeer);

            var shardThread = loop.ShardThreadId;
            Assert.AreNotEqual(Environment.CurrentManagedThreadId, shardThread);
            Assert.AreEqual(shardThread, pair.ReadThreadId);
            Assert.AreNotEqual(Environment.CurrentManagedThreadId, pair.WriteThreadId);
            Assert.AreNotEqual(shardThread, pair.WriteThreadId);
            Assert.IsFalse(pair.ReadOnThreadPool);
            Assert.IsFalse(pair.WriteOnThreadPool);
            Assert.AreEqual(1, duplex.FramesRead);
        }
        finally
        {
            duplex.MarkClosed();
            loop.Dispose();
            pair.Dispose();
        }
    }

    [TestMethod]
    public async Task PendingShardReadObservesCancellation()
    {
        using var pair = await LoopbackPair.CreateAsync();
        var transport = new Http2ShardStreamTransport(pair.ClientStream);
        var duplex = new Http2ShardDuplexStream();
        var loop = Http2ShardConnectionLoop.TryStart(transport, new Http2ShardLoopHooks
        {
            OnFrame = duplex.OnFrame,
            OnClosed = _ => duplex.MarkClosed()
        }, clientDescriptor: 1, shardCount: 2);
        Assert.IsNotNull(loop);
        duplex.Attach(loop);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var buffer = new byte[16];
            var canceled = false;
            try
            {
                _ = await duplex.ReadAsync(buffer, cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            Assert.IsTrue(canceled, "pending shard read did not observe cancellation");
        }
        finally
        {
            duplex.MarkClosed();
            loop.Dispose();
            pair.Dispose();
        }
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, TimeSpan timeout)
    {
        var result = new byte[count];
        using var cts = new CancellationTokenSource(timeout);
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(result.AsMemory(offset, count - offset), cts.Token);
            if (read == 0)
                break;
            offset += read;
        }

        Assert.AreEqual(count, offset);
        return result;
    }

    private static byte[] Frame(byte type, byte flags, int streamId, byte[] payload)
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

    private sealed class LoopbackPair : IDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client;
        private readonly TcpClient server;
        private readonly ThreadingInspectingStream clientStream;

        private LoopbackPair(TcpListener listener, TcpClient client, TcpClient server,
            ThreadingInspectingStream clientStream)
        {
            this.listener = listener;
            this.client = client;
            this.server = server;
            this.clientStream = clientStream;
        }

        internal NetworkStream ServerStream => server.GetStream();

        internal Stream ClientStream => clientStream;

        internal int ReadThreadId => clientStream.ReadThreadId;

        internal int WriteThreadId => clientStream.WriteThreadId;

        internal bool ReadOnThreadPool => clientStream.ReadOnThreadPool;

        internal bool WriteOnThreadPool => clientStream.WriteOnThreadPool;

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
                var stream = new ThreadingInspectingStream(client.GetStream());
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
            try { client.Dispose(); }
            catch { /* best effort */ }
            try { server.Dispose(); }
            catch { /* best effort */ }
            try { listener.Stop(); }
            catch { /* best effort */ }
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
}
