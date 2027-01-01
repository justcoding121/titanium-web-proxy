using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Presents a blocking <see cref="Stream" /> to the shard loop as a readiness transport. Reads are
///     performed only on the owning shard thread with a bounded timeout; socket writes are handed to a
///     bounded asynchronous write pump so a full socket buffer never blocks the shard thread.
/// </summary>
internal sealed class Http2ShardStreamTransport : IHttp2ShardTransport
{
    private const int ReadBufferSize = 16 * 1024;
    private const int MaxPendingWriteBytes = 512 * 1024;

    private readonly Stream inner;
    private readonly AutoResetEvent wake = new(false);
    private readonly ConcurrentQueue<byte[]> ready = new();
    private readonly ConcurrentQueue<WriteChunk> writes = new();
    private readonly SemaphoreSlim writeSignal = new(0);
    private readonly byte[] readBuffer = new byte[ReadBufferSize];
    private byte[]? current;
    private int currentOffset;
    private int eof;
    private int disposed;
    private int writePumpStarted;
    private int pendingWriteBytes;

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
            var spent = current;
            current = null;
            currentOffset = 0;
            ArrayPool<byte>.Shared.Return(spent);
        }

        return count;
    }

    public int TryWrite(ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty || Volatile.Read(ref eof) != 0 || Volatile.Read(ref disposed) != 0)
            return 0;

        var pending = Volatile.Read(ref pendingWriteBytes);
        if (pending >= MaxPendingWriteBytes)
            return 0;

        var length = Math.Min(source.Length, MaxPendingWriteBytes - pending);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        source.Slice(0, length).CopyTo(buffer);
        Interlocked.Add(ref pendingWriteBytes, length);
        writes.Enqueue(new WriteChunk(buffer, length));
        EnsureWritePump();
        writeSignal.Release();
        return length;
    }

    private void EnsureWritePump()
    {
        if (Interlocked.Exchange(ref writePumpStarted, 1) != 0)
            return;

        var pump = new Thread(RunWritePump)
        {
            IsBackground = true,
            Name = "titanium-h2-shard-writer"
        };
        pump.Start();
    }

    private void RunWritePump()
    {
        try
        {
            while (true)
            {
                writeSignal.Wait();
                if (Volatile.Read(ref disposed) != 0)
                    break;

                while (writes.TryDequeue(out var chunk))
                {
                    try
                    {
                        inner.Write(chunk.Buffer, 0, chunk.Length);
                        inner.Flush();
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        Volatile.Write(ref eof, 1);
                    }
                    finally
                    {
                        Interlocked.Add(ref pendingWriteBytes, -chunk.Length);
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    }
                }
            }
        }
        finally
        {
            DrainWrites();
        }
    }

    private void DrainWrites()
    {
        while (writes.TryDequeue(out var chunk))
        {
            Interlocked.Add(ref pendingWriteBytes, -chunk.Length);
            ArrayPool<byte>.Shared.Return(chunk.Buffer);
        }
    }

    public bool WaitForEvents(int timeoutMilliseconds)
    {
        if (wake.WaitOne(0))
            return true;
        if (current != null || !ready.IsEmpty || Volatile.Read(ref eof) != 0 || Volatile.Read(ref disposed) != 0)
            return true;

        var read = 0;
        try
        {
            if (inner.CanTimeout)
                inner.ReadTimeout = Math.Max(1, timeoutMilliseconds);
            read = inner.Read(readBuffer, 0, readBuffer.Length);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }

        if (read == 0)
        {
            Volatile.Write(ref eof, 1);
            return true;
        }

        var chunk = ArrayPool<byte>.Shared.Rent(read);
        readBuffer.AsSpan(0, read).CopyTo(chunk);
        ready.Enqueue(chunk);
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

        Volatile.Write(ref eof, 1);
        try
        {
            wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            writeSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }

        wake.Dispose();
        DrainReads();
    }

    private void DrainReads()
    {
        if (current != null)
        {
            ArrayPool<byte>.Shared.Return(current);
            current = null;
            currentOffset = 0;
        }

        while (ready.TryDequeue(out var chunk))
            ArrayPool<byte>.Shared.Return(chunk);
    }

    private readonly struct WriteChunk
    {
        internal WriteChunk(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        internal byte[] Buffer { get; }

        internal int Length { get; }
    }
}

/// <summary>
///     Duplex <see cref="Stream" /> whose bytes are parsed and written by <see cref="Http2ShardConnectionLoop" />.
///     The relay reads complete HTTP/2 frames reconstructed on the shard thread and writes by posting to the
///     shard's own write queue, so connection-level read/write events never return to the thread pool.
/// </summary>
internal sealed class Http2ShardDuplexStream : Stream
{
    private readonly ConcurrentQueue<Chunk> inbound = new();
    private readonly object gate = new();
    private readonly CancellationTokenSource closedCts = new();
    private TaskCompletionSource<bool>? pendingRead;
    private byte[]? current;
    private int currentOffset;
    private int currentLength;
    private bool eof;
    private Http2ShardConnectionLoop? loop;
    private long framesRead;

    internal long FramesRead => Interlocked.Read(ref framesRead);

    internal void Attach(Http2ShardConnectionLoop shardLoop) => loop = shardLoop;

    internal void OnFrame(Http2ShardFrame frame)
    {
        var payload = frame.Payload.Span;
        var bytes = ArrayPool<byte>.Shared.Rent(9 + payload.Length);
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
        inbound.Enqueue(new Chunk(bytes, 9 + payload.Length));
        SignalReader();
    }

    internal void MarkClosed()
    {
        lock (gate)
        {
            eof = true;
        }

        try
        {
            closedCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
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
        if (current == null)
        {
            if (!inbound.TryDequeue(out var chunk))
            {
                count = 0;
                return false;
            }

            current = chunk.Buffer;
            currentLength = chunk.Length;
            currentOffset = 0;
        }

        count = Math.Min(destination.Length, currentLength - currentOffset);
        current.AsSpan(currentOffset, count).CopyTo(destination);
        currentOffset += count;
        if (currentOffset == currentLength)
        {
            var spent = current;
            current = null;
            currentOffset = 0;
            currentLength = 0;
            ArrayPool<byte>.Shared.Return(spent);
        }

        return true;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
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

    private readonly struct Chunk
    {
        internal Chunk(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        internal byte[] Buffer { get; }

        internal int Length { get; }
    }
}
