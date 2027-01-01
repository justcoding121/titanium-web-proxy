using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class Http2ShardProductionWireTests
{
    [TestMethod]
    public async Task RealHttp2FramesFlowThroughShardStreamWithoutThreadPoolReadsOrWrites()
    {
        using var pair = new DuplexPair();
        var transport = new Http2ShardStreamTransport(pair.ClientSide);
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
            await pair.ServerSide.WriteAsync(settings);
            var readBuffer = new byte[9 + 6];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await duplex.ReadAsync(readBuffer, timeout.Token);
            Assert.AreEqual(15, read);
            CollectionAssert.AreEqual(settings, readBuffer);

            var response = Frame((byte)Http2FrameType.Settings, 0x1, 0, Array.Empty<byte>());
            await duplex.WriteAsync(response);
            var fromPeer = await pair.ServerSide.ReadExactAsync(response.Length, TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(response, fromPeer);

            var shardThread = loop.ShardThreadId;
            Assert.AreNotEqual(Environment.CurrentManagedThreadId, shardThread);
            Assert.AreEqual(shardThread, pair.ClientSide.LastReadThreadId);
            Assert.AreEqual(shardThread, pair.ClientSide.LastWriteThreadId);
            Assert.IsFalse(pair.ClientSide.ReadOnThreadPool);
            Assert.IsFalse(pair.ClientSide.WriteOnThreadPool);
            Assert.AreEqual(1, duplex.FramesRead);
        }
        finally
        {
            duplex.MarkClosed();
            pair.ServerSide.Dispose();
            loop.Dispose();
        }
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

    private sealed class DuplexPair : IDisposable
    {
        private readonly DuplexEnd a = new();
        private readonly DuplexEnd b = new();

        internal DuplexPair()
        {
            a.Peer = b;
            b.Peer = a;
            ClientSide = a;
            ServerSide = b;
        }

        internal DuplexEnd ClientSide { get; }

        internal DuplexEnd ServerSide { get; }

        public void Dispose()
        {
            a.Dispose();
            b.Dispose();
        }
    }

    private sealed class DuplexEnd : Stream
    {
        private readonly object gate = new();
        private readonly Queue<byte> inbound = new();
        private bool closed;
        private int lastReadThreadId;
        private int lastWriteThreadId;
        private int readOnThreadPool;
        private int writeOnThreadPool;

        private int readTimeout = 50;

        internal DuplexEnd? Peer { get; set; }

        public override bool CanTimeout => true;

        public override int ReadTimeout
        {
            get => readTimeout;
            set => readTimeout = value;
        }

        internal int LastReadThreadId => Volatile.Read(ref lastReadThreadId);

        internal int LastWriteThreadId => Volatile.Read(ref lastWriteThreadId);

        internal bool ReadOnThreadPool => Volatile.Read(ref readOnThreadPool) != 0;

        internal bool WriteOnThreadPool => Volatile.Read(ref writeOnThreadPool) != 0;

        internal async Task<byte[]> ReadExactAsync(int count, TimeSpan timeout)
        {
            var result = new byte[count];
            using var cts = new CancellationTokenSource(timeout);
            var offset = 0;
            while (offset < count)
            {
                var read = await ReadAsync(result.AsMemory(offset, count - offset), cts.Token);
                if (read == 0)
                    break;
                offset += read;
            }

            Assert.AreEqual(count, offset);
            return result;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Volatile.Write(ref lastReadThreadId, Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Exchange(ref readOnThreadPool, 1);

            lock (gate)
            {
                if (inbound.Count == 0 && !closed)
                {
                    Monitor.Wait(gate, readTimeout);
                    if (inbound.Count == 0)
                        throw new IOException("read timed out");
                }

                var read = 0;
                while (read < count && inbound.Count > 0)
                    buffer[offset + read++] = inbound.Dequeue();
                return read;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Volatile.Write(ref lastReadThreadId, Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Exchange(ref readOnThreadPool, 1);

            var temp = new byte[buffer.Length];
            int read;
            lock (gate)
            {
                while (inbound.Count == 0 && !closed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Monitor.Wait(gate, 50);
                }

                read = 0;
                while (read < temp.Length && inbound.Count > 0)
                    temp[read++] = inbound.Dequeue();
            }

            temp.AsSpan(0, read).CopyTo(buffer.Span);
            return new ValueTask<int>(read);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Volatile.Write(ref lastWriteThreadId, Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Exchange(ref writeOnThreadPool, 1);

            var peer = Peer!;
            lock (peer.gate)
            {
                for (var i = 0; i < count; i++)
                    peer.inbound.Enqueue(buffer[offset + i]);
                Monitor.PulseAll(peer.gate);
            }
        }

        public override void Flush()
        {
        }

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

        protected override void Dispose(bool disposing)
        {
            lock (gate)
            {
                closed = true;
                Monitor.PulseAll(gate);
            }

            base.Dispose(disposing);
        }
    }
}
