using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class EagerOriginBodyBufferTests
{
    [TestMethod]
    public async Task ReadEagerOriginBodyAsync_ReturnsDeclaredBytes()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        var (buffer, pooled) = await ProxyServer.ReadEagerOriginBodyAsync(
            new MemoryStream(payload), payload.Length, usePooledBody: true, CancellationToken.None);

        Assert.IsTrue(pooled);
        CollectionAssert.AreEqual(payload, buffer.AsSpan(0, payload.Length).ToArray());
        ArrayPool<byte>.Shared.Return(buffer);
    }

    [TestMethod]
    public async Task ReadEagerOriginBodyAsync_WhenReadThrows_ReturnsThePooledRental()
    {
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            ProxyServer.ReadEagerOriginBodyAsync(
                new ThrowOnReadStream(), 32, usePooledBody: true, CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadEagerOriginBodyAsync_WhenOriginEndsShort_ThrowsAndReturnsTheRental()
    {
        var ex = await Assert.ThrowsExactlyAsync<IOException>(() =>
            ProxyServer.ReadEagerOriginBodyAsync(
                new MemoryStream(new byte[] { 1, 2 }), 8, usePooledBody: true, CancellationToken.None));

        StringAssert.Contains(ex.Message, "2");
        StringAssert.Contains(ex.Message, "8");
    }

    [TestMethod]
    public async Task ReadEagerOriginBodyAsync_UnpooledThrow_DoesNotRent()
    {
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            ProxyServer.ReadEagerOriginBodyAsync(
                new ThrowOnReadStream(), 4, usePooledBody: false, CancellationToken.None));
    }

    private sealed class ThrowOnReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("origin reset");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("origin reset");
    }
}
