using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Presents a blocking <see cref="Stream" /> to the shard loop as a readiness transport. Reads and
///     writes run only on the owning shard thread; the bounded read timeout lets a parked shard wake to
///     flush queued writes or observe <see cref="Stop" />.
/// </summary>
internal sealed class Http2ShardStreamTransport : IHttp2ShardTransport
{
    private readonly Stream inner;
    private readonly AutoResetEvent wake = new(false);
    private readonly ConcurrentQueue<byte[]> ready = new();
    private byte[]? current;
    private int currentOffset;
    private int eof;
    private int disposed;

    internal Http2ShardStreamTransport(Stream inner)
    {
        this.inner = inner;
    }

    public int TryRead(Span<byte> destination)
    {
        if (current == null && !ready.TryDequeue(out current))
            return Volatile.Read(ref eof) != 0 ? -1 : 0;

        var count = Math.Min(destination.Length, current.Length - currentOffset);
        current.AsSpan(currentOffset, count).CopyTo(destination);
        currentOffset += count;
        if (currentOffset == current.Length)
        {
            current = null;
            currentOffset = 0;
        }

        return count;
    }

    public int TryWrite(ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
            return 0;

        try
        {
            inner.Write(source);
            inner.Flush();
            return source.Length;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Volatile.Write(ref eof, 1);
            return 0;
        }
    }

    public bool WaitForEvents(int timeoutMilliseconds)
    {
        if (wake.WaitOne(0))
            return true;
        if (current != null || !ready.IsEmpty || Volatile.Read(ref eof) != 0)
            return true;

        var read = 0;
        var buffer = new byte[16 * 1024];
        try
        {
            if (inner.CanTimeout)
                inner.ReadTimeout = Math.Max(1, timeoutMilliseconds);
            read = inner.Read(buffer, 0, buffer.Length);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            return false;
        }

        if (read == 0)
        {
            Volatile.Write(ref eof, 1);
            return true;
        }

        ready.Enqueue(read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray());
        return true;
    }

    public void Wake()
    {
        try
        {
            wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        try
        {
            wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        wake.Dispose();
    }
}

/// <summary>
///     Duplex <see cref="Stream" /> whose bytes are parsed and written by <see cref="Http2ShardConnectionLoop" />.
///     The relay reads complete HTTP/2 frames reconstructed on the shard thread and writes by posting to the
///     shard's own write queue, so connection-level read/write events never return to the thread pool.
/// </summary>
internal sealed class Http2ShardDuplexStream : Stream
{
    private readonly ConcurrentQueue<byte[]> inbound = new();
    private readonly object gate = new();
    private TaskCompletionSource<bool>? pendingRead;
    private byte[]? current;
    private int currentOffset;
    private bool eof;
    private Http2ShardConnectionLoop? loop;
    private long framesRead;

    internal long FramesRead => Interlocked.Read(ref framesRead);

    internal void Attach(Http2ShardConnectionLoop shardLoop) => loop = shardLoop;

    internal void OnFrame(Http2ShardFrame frame)
    {
        var payload = frame.Payload.Span;
        var bytes = new byte[9 + payload.Length];
        bytes[0] = (byte)(payload.Length >> 16);
        bytes[1] = (byte)(payload.Length >> 8);
        bytes[2] = (byte)payload.Length;
        bytes[3] = (byte)frame.Type;
        bytes[4] = (byte)frame.Flags;
        bytes[5] = (byte)((frame.StreamId >> 24) & 0x7f);
        bytes[6] = (byte)((frame.StreamId >> 16) & 0xff);
        bytes[7] = (byte)((frame.StreamId >> 8) & 0xff);
        bytes[8] = (byte)(frame.StreamId & 0xff);
        payload.CopyTo(bytes.AsSpan(9));
        Interlocked.Increment(ref framesRead);
        inbound.Enqueue(bytes);
        SignalReader();
    }

    internal void MarkClosed()
    {
        lock (gate)
        {
            eof = true;
        }

        SignalReader();
    }

    private void SignalReader()
    {
        TaskCompletionSource<bool>? waiter;
        lock (gate)
        {
            waiter = pendingRead;
            pendingRead = null;
        }

        waiter?.TrySetResult(true);
    }

    private bool TryReadChunk(Span<byte> destination, out int count)
    {
        if (current == null && !inbound.TryDequeue(out current))
        {
            count = 0;
            return false;
        }

        count = Math.Min(destination.Length, current.Length - currentOffset);
        current.AsSpan(currentOffset, count).CopyTo(destination);
        currentOffset += count;
        if (currentOffset == current.Length)
        {
            current = null;
            currentOffset = 0;
        }

        return true;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (TryReadChunk(buffer.Span, out var count))
                return count;

            Task waitTask;
            lock (gate)
            {
                if (!inbound.IsEmpty)
                    continue;
                if (eof)
                    return 0;

                pendingRead ??= new TaskCompletionSource<bool>(TaskCreationOptions.None);
                waitTask = pendingRead.Task;
            }

            await waitTask.ConfigureAwait(false);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        loop?.EnqueueWrite(buffer);
        return default;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        loop?.EnqueueWrite(buffer.AsMemory(offset, count));
        return Task.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Shard duplex stream is read asynchronously.");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        loop?.EnqueueWrite(buffer.AsMemory(offset, count));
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
}
