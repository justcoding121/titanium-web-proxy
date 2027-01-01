using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Rented buffer pool for HTTP/2 wire frames. A framed 16,384-byte DATA frame is 16,393 bytes,
///     which <see cref="ArrayPool{T}.Shared" /> rounds up to 32,768 bytes (2x memory). Full DATA
///     frames rent an exact 16,393-byte buffer from a small bounded pool instead; every other size
///     (including the shared pool's power-of-two buckets) passes through the shared pool unchanged.
/// </summary>
internal sealed class Http2WireBufferPool
{
    internal const int FrameHeaderBytes = 9;
    internal const int MaxDataPayloadBytes = 16384;
    internal const int MaxTlsPlaintextBytes = 16384;
    internal const int MaxRecordAlignedDataPayloadBytes = MaxTlsPlaintextBytes - FrameHeaderBytes;
    internal const int FullFrameBufferSize = FrameHeaderBytes + MaxDataPayloadBytes;
    internal const int MaxPooledBuffers = 256;

    internal static readonly Http2WireBufferPool Shared = new(MaxPooledBuffers);

    private readonly ConcurrentBag<byte[]> pool = new();
    private readonly int maxPooledBuffers;
    private int pooledCount;

    internal Http2WireBufferPool(int maxPooledBuffers)
    {
        this.maxPooledBuffers = Math.Max(1, maxPooledBuffers);
    }

    internal int PooledCount => Volatile.Read(ref pooledCount);

    internal byte[] Rent(int minLength)
    {
        if (minLength > MaxDataPayloadBytes && minLength <= FullFrameBufferSize)
        {
            if (pool.TryTake(out var exact))
            {
                Interlocked.Decrement(ref pooledCount);
                return exact;
            }

            return new byte[FullFrameBufferSize];
        }

        return ArrayPool<byte>.Shared.Rent(minLength);
    }

    internal void Return(byte[] buffer)
    {
        if (buffer.Length == FullFrameBufferSize)
        {
            if (Interlocked.Increment(ref pooledCount) <= maxPooledBuffers)
            {
                pool.Add(buffer);
                return;
            }

            Interlocked.Decrement(ref pooledCount);
            return;
        }

        ArrayPool<byte>.Shared.Return(buffer);
    }
}
