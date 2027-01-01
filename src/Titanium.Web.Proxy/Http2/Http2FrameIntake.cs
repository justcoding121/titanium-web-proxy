using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Socket-backed HTTP/2 frame intake: one large
///     <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)" /> can satisfy many subsequent
///     9-byte headers + payloads (SocketsHttpHandler / Kestrel leftover-buffer pattern without a
///     <c>ReadOnlySequence</c> retrofit). Shared by inbound MITM relay and origin
///     <see cref="Http2OriginConnection" />.
/// </summary>
/// <remarks>
///     Default capacity is 32 KiB — two max-size 16 KiB frame payloads, half the previous per-connection
///     slab. A typical TLS record still yields several small frames before the next Fill. Frames larger
///     than the capacity must use <see cref="ReadExactAsync"/> (chunked copy).
/// </remarks>
internal sealed class Http2FrameIntake
{
    /// <summary>HTTP/2 frame header size reserved in front of a framed payload buffer.</summary>
    internal const int FrameHeaderPrefix = 9;

    private const int DefaultCapacity = 32 * 1024;
    private readonly Stream input;
    private readonly bool captureContext;
    private readonly byte[] buf;
    private int start;
    private int end;

    public Http2FrameIntake(Stream input, int capacity = DefaultCapacity, bool captureContext = false)
    {
        this.input = input;
        this.captureContext = captureContext;
        buf = GC.AllocateUninitializedArray<byte>(capacity);
    }

    /// <summary>Bytes currently buffered and not yet consumed.</summary>
    public int Available => end - start;

    /// <summary>Contiguous unread bytes in the intake buffer (SocketsHttpHandler <c>ActiveSpan</c>).</summary>
    public ReadOnlySpan<byte> ActiveSpan => buf.AsSpan(start, Available);

    /// <summary>Contiguous unread bytes as <see cref="ReadOnlyMemory{T}"/> for pipe writes.</summary>
    public ReadOnlyMemory<byte> ActiveMemory => buf.AsMemory(start, Available);

    /// <summary>Underlying capacity of the leftover buffer.</summary>
    public int Capacity => buf.Length;

    /// <summary>
    ///     Ensures at least <paramref name="count"/> bytes are buffered contiguously.
    ///     Returns <see langword="false"/> on EOF, or when <paramref name="count"/> exceeds capacity
    ///     (caller must fall back to <see cref="ReadExactAsync"/>).
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> EnsureAsync(int count, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
            return true;
        if (count > buf.Length)
            return false;

        while (Available < count)
        {
            if (!await FillAsync(cancellationToken).ConfigureAwait(captureContext))
                return false;
        }

        return true;
    }

    /// <summary>Consumes <paramref name="count"/> bytes from the front of the active buffer.</summary>
    public void Advance(int count)
    {
        if (count < 0 || count > Available)
            throw new ArgumentOutOfRangeException(nameof(count));
        start += count;
        if (start == end)
        {
            start = 0;
            end = 0;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> ReadExactAsync(byte[] dest, int destOffset, int count,
        CancellationToken cancellationToken)
    {
        if (count == 0)
            return true;

        var copied = 0;
        while (copied < count)
        {
            if (Available == 0 && !await FillAsync(cancellationToken).ConfigureAwait(captureContext))
                return false;

            var n = Math.Min(count - copied, Available);
            Buffer.BlockCopy(buf, start, dest, destOffset + copied, n);
            start += n;
            copied += n;
        }

        if (start == end)
        {
            start = 0;
            end = 0;
        }

        return true;
    }

    /// <summary>
    ///     Copies <paramref name="payloadLength"/> payload bytes into <paramref name="dest"/> at
    ///     <see cref="FrameHeaderPrefix"/>, leaving the leading 9 bytes for the HTTP/2 frame header.
    ///     One copy from the intake buffer. The caller stamps the header and can enqueue
    ///     <paramref name="dest"/> without a second payload copy. Returns false on EOF.
    /// </summary>
    public ValueTask<bool> ReadFramedPayloadAsync(byte[] dest, int payloadLength, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dest);
        ArgumentOutOfRangeException.ThrowIfNegative(payloadLength);
        if (dest.Length < FrameHeaderPrefix + payloadLength)
            throw new ArgumentException(
                "Destination must reserve 9 leading bytes plus the payload.", nameof(dest));
        if (payloadLength == 0)
            return new ValueTask<bool>(true);
        return ReadExactAsync(dest, FrameHeaderPrefix, payloadLength, cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DiscardAsync(int length, CancellationToken cancellationToken)
    {
        var remaining = length;
        while (remaining > 0)
        {
            if (Available == 0 && !await FillAsync(cancellationToken).ConfigureAwait(captureContext))
                return;

            var n = Math.Min(remaining, Available);
            start += n;
            remaining -= n;
        }

        if (start == end)
        {
            start = 0;
            end = 0;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (start == end)
        {
            start = 0;
            end = 0;
        }
        else if (start > 0 && end == buf.Length)
        {
            var available = end - start;
            Buffer.BlockCopy(buf, start, buf, 0, available);
            start = 0;
            end = available;
        }

        if (end == buf.Length)
        {
            // Compact so a single oversized need can still progress via ForceRead-sized chunks.
            if (start > 0)
            {
                var available = end - start;
                Buffer.BlockCopy(buf, start, buf, 0, available);
                start = 0;
                end = available;
            }

            if (end == buf.Length)
                return false;
        }

        var read = await input.ReadAsync(buf.AsMemory(end, buf.Length - end), cancellationToken)
            .ConfigureAwait(captureContext);
        if (read == 0)
            return false;

        end += read;
        return true;
    }
}
