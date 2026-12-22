using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class LimitedStreamReadTests
{
    [TestMethod]
    public async Task ReadAsync_ArrayBackedMemory_ReadsDirectly()
    {
        var payload = new byte[100];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)i;

        var proxy = new ProxyServer(false, false, false);
        using var source = new HttpStream(proxy, new MemoryStream(payload), new DefaultBufferPool(),
            CancellationToken.None, false);
        var limited = new LimitedStream(source, new DefaultBufferPool(), isChunked: false, contentLength: payload.Length);

        var destination = new byte[100];
        var total = 0;
        while (total < destination.Length)
        {
            var read = await limited.ReadAsync(destination.AsMemory(total), CancellationToken.None);
            if (read == 0) break;
            total += read;
        }

        Assert.AreEqual(payload.Length, total);
        CollectionAssert.AreEqual(payload, destination);
    }

    [TestMethod]
    public async Task ReadAsync_ContentLongerThanPoolBuffer_CompletesInMultipleReads()
    {
        var payload = new byte[64];
        new Random(1).NextBytes(payload);

        var pool = new FixedSizeBufferPool(16);
        var proxy = new ProxyServer(false, false, false);
        using var source = new HttpStream(proxy, new MemoryStream(payload), new FixedSizeBufferPool(64),
            CancellationToken.None, false);
        var limited = new LimitedStream(source, pool, isChunked: false, contentLength: payload.Length);

        var destination = new byte[payload.Length];
        var total = 0;
        var reads = 0;
        while (total < destination.Length)
        {
            var read = await limited.ReadAsync(destination.AsMemory(total), CancellationToken.None);
            if (read == 0) break;
            total += read;
            reads++;
        }

        Assert.AreEqual(payload.Length, total);
        Assert.IsTrue(reads >= 1);
        CollectionAssert.AreEqual(payload, destination);
    }

    [TestMethod]
    public async Task ReadAsync_Chunked_EmptyChunkHead_EndsGracefully()
    {
        // Blank line where a chunk size is expected (half-closed origin) must not throw
        // ProxyHttpException "Invalid chunk length: ''" — that surfaces to browsers as PROTOCOL_ERROR.
        var wire = "\r\n"u8.ToArray();
        var proxy = new ProxyServer(false, false, false);
        using var source = new HttpStream(proxy, new MemoryStream(wire), new DefaultBufferPool(),
            CancellationToken.None, false);
        var limited = new LimitedStream(source, new DefaultBufferPool(), isChunked: true, contentLength: -1);

        var buffer = new byte[16];
        var read = await limited.ReadAsync(buffer.AsMemory(), CancellationToken.None);
        Assert.AreEqual(0, read);
    }

    [TestMethod]
    public async Task ReadAsync_NonArrayBackedMemory_HttpStream_CopiesThroughPool()
    {
        var payload = new byte[100];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i + 1);

        var proxy = new ProxyServer(false, false, false);
        using var source = new HttpStream(proxy, new MemoryStream(payload), new DefaultBufferPool(),
            CancellationToken.None, false);
        var limited = new LimitedStream(source, new DefaultBufferPool(), isChunked: false, contentLength: payload.Length);

        var backing = new byte[payload.Length];
        var destination = new NonArrayMemoryManager(backing).Memory;
        var total = 0;
        while (total < destination.Length)
        {
            var read = await limited.ReadAsync(destination.Slice(total), CancellationToken.None);
            if (read == 0) break;
            total += read;
        }

        Assert.AreEqual(payload.Length, total);
        CollectionAssert.AreEqual(payload, backing);
    }

    [TestMethod]
    public async Task ReadAsync_NonArrayBackedMemory_NonHttpStreamReader_CopiesThroughPool()
    {
        var payload = new byte[100];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i + 1);

        var reader = new StubHttpStreamReader(payload);
        var limited = new LimitedStream(reader, new DefaultBufferPool(), isChunked: false, contentLength: payload.Length);

        var backing = new byte[payload.Length];
        var destination = new NonArrayMemoryManager(backing).Memory;
        var total = 0;
        while (total < destination.Length)
        {
            var read = await limited.ReadAsync(destination.Slice(total), CancellationToken.None);
            if (read == 0) break;
            total += read;
        }

        Assert.AreEqual(payload.Length, total);
        CollectionAssert.AreEqual(payload, backing);
    }

    private sealed class FixedSizeBufferPool : IBufferPool
    {
        public FixedSizeBufferPool(int bufferSize) => BufferSize = bufferSize;
        public int BufferSize { get; }
        public byte[] GetBuffer() => new byte[BufferSize];
        public byte[] GetBuffer(int bufferSize) => new byte[bufferSize];
        public void ReturnBuffer(byte[] buffer) { }
        public void Dispose() { }
    }

    private sealed class NonArrayMemoryManager : MemoryManager<byte>
    {
        private readonly byte[] _backing;
        public NonArrayMemoryManager(byte[] backing) => _backing = backing;
        public override Span<byte> GetSpan() => _backing;
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class StubHttpStreamReader : IHttpStreamReader
    {
        private readonly byte[] _payload;
        private int _offset;

        public StubHttpStreamReader(byte[] payload) => _payload = payload;

        public bool DataAvailable => _offset < _payload.Length;

        public ValueTask<bool> FillBufferAsync(CancellationToken cancellationToken = default) =>
            new(_offset < _payload.Length);

        public byte ReadByteFromBuffer() => _payload[_offset++];

        public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default) =>
            new((string?)null);

        public int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(count, _payload.Length - _offset);
            Array.Copy(_payload, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }

        public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

        public ValueTask CopyBodyAsync(IHttpStreamWriter writer, bool isChunked, long contentLength,
            bool isRequest, SessionEventArgs args, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
