using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Shared;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace Titanium.Web.Proxy.Helpers;

/// <summary>
///     A write-only stream handed to consumers of <see cref="EventArguments.SessionEventArgs.RespondStreaming" />
///     so they can push a response body to the client without buffering it in memory.
///     In chunked mode each write is emitted as an HTTP/1.1 chunk; in fixed-length mode the bytes are written
///     raw (the caller is responsible for writing exactly the declared Content-Length number of bytes).
/// </summary>
internal sealed class BodyStreamWriter : Stream
{
    /// <summary>
    ///     Largest chunk-header text a chunked frame can need: 8 lowercase hex digits for an
    ///     <see cref="int" />-sized payload, plus the CRLF pair that follows it.
    /// </summary>
    private const int MaxChunkHeaderBytes = 8 + 2;

    /// <summary>
    ///     The complete terminating chunk (<c>0</c> size line, empty trailer block) as one buffer, so the
    ///     common no-trailer case costs a single write instead of two.
    /// </summary>
    private static readonly byte[] TerminatingChunk = ProxyConstants.TerminatorChunkBytes;

    private readonly IHttpStreamWriter writer;
    private readonly bool isChunked;
    private bool completed;

    internal BodyStreamWriter(IHttpStreamWriter writer, bool isChunked)
    {
        this.writer = writer;
        this.isChunked = isChunked;
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Use WriteAsync.");
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return default;

        return isChunked
            ? WriteChunkAsync(buffer, includeTerminator: false, cancellationToken)
            : WriteToWriterAsync(buffer, cancellationToken);
    }

    /// <summary>
    ///     True when the message can be closed by <see cref="WriteFinalChunkAsync" /> instead of a separate
    ///     <see cref="CompleteAsync" /> call: chunked framing with no trailer block to emit after the
    ///     zero-length chunk. Fixed-length bodies have no terminator at all, and a body with trailers has to
    ///     write them after the zero-length chunk, so both keep the two-call shape.
    /// </summary>
    internal bool CanCoalesceTerminator(HeaderCollection? trailingHeaders) =>
        isChunked && !completed && !ChunkedTrailerHelper.HasAny(trailingHeaders);

    /// <summary>
    ///     Writes the message's last body bytes together with the terminating zero-length chunk in one
    ///     writer call. Only valid when <see cref="CanCoalesceTerminator" /> returned true for the same
    ///     trailer set; marks the stream complete so a following <see cref="CompleteAsync" /> is a no-op.
    /// </summary>
    internal ValueTask WriteFinalChunkAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (completed) return default;

        completed = true;
        if (!isChunked) return WriteToWriterAsync(buffer, cancellationToken);

        return buffer.IsEmpty
            ? writer.WriteAsync(TerminatingChunk, 0, TerminatingChunk.Length, cancellationToken)
            : WriteChunkAsync(buffer, includeTerminator: true, cancellationToken);
    }

    /// <summary>
    ///     Formats <c>[hex length]\r\n[payload]\r\n</c> into one pooled buffer and hands it to the writer as a
    ///     single call. The naive shape - a size line, the payload, then a CRLF line - is three unbuffered
    ///     writes, i.e. three kernel sends per chunk, which dominates the per-request cost of a relayed
    ///     chunked body. The hex digits come from <see cref="Utf8Formatter" /> so no string is allocated.
    /// </summary>
    private async ValueTask WriteChunkAsync(ReadOnlyMemory<byte> buffer, bool includeTerminator,
        CancellationToken cancellationToken)
    {
        var terminatorLength = includeTerminator ? TerminatingChunk.Length : 0;
        var rented = ArrayPool<byte>.Shared.Rent(MaxChunkHeaderBytes + buffer.Length + terminatorLength);
        try
        {
            // int payloads need at most 8 lowercase hex digits; format into the head of the buffer.
            if (!Utf8Formatter.TryFormat(buffer.Length, rented.AsSpan(0, 8), out var hexLength, 'x'))
                throw new InvalidOperationException($"Failed to format the chunk length {buffer.Length}.");

            rented[hexLength] = (byte)'\r';
            rented[hexLength + 1] = (byte)'\n';

            var payloadOffset = hexLength + 2;
            buffer.Span.CopyTo(rented.AsSpan(payloadOffset));

            var trailerOffset = payloadOffset + buffer.Length;
            rented[trailerOffset] = (byte)'\r';
            rented[trailerOffset + 1] = (byte)'\n';

            var total = trailerOffset + 2;
            if (terminatorLength > 0)
            {
                TerminatingChunk.AsSpan().CopyTo(rented.AsSpan(total));
                total += terminatorLength;
            }

            await writer.WriteAsync(rented, 0, total, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private ValueTask WriteToWriterAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(buffer, out var segment) && segment.Array != null)
            return writer.WriteAsync(segment.Array, segment.Offset, segment.Count, cancellationToken);

        // Non-array memory (e.g. NativeMemory): copy through a pooled array sized to the write.
        // Callers of RespondStreaming almost always pass array-backed Memory from the pool.
        return WriteToWriterRentedAsync(buffer, cancellationToken);
    }

    private async ValueTask WriteToWriterRentedAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            buffer.CopyTo(rented);
            await writer.WriteAsync(rented, 0, buffer.Length, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    ///     Largest staging buffer <see cref="PumpAsync" /> rents. Big enough that a full 64 KiB upload
    ///     arrives as one chunked frame when the client's DATA frames are already queued, small enough to
    ///     stay out of the large-object heap.
    /// </summary>
    internal const int PumpStagingBytes = 64 * 1024;

    /// <summary>
    ///     Drains an HTTP/2 request-body channel into this writer, coalescing whatever the producer has
    ///     already queued into as few frames/writes as possible, and finishing the message with the
    ///     terminating chunk appended to the last write when there is no trailer block.
    ///     Takes ownership of every buffer handed out by the channel and returns each to
    ///     <see cref="ArrayPool{T}.Shared" />.
    /// </summary>
    /// <returns>The number of body bytes written (excluding chunk framing).</returns>
    internal async ValueTask<long> PumpAsync(ChannelReader<(byte[] Buffer, int Length)> reader,
        HeaderCollection? trailingHeaders, CancellationToken cancellationToken)
    {
        var staged = ArrayPool<byte>.Shared.Rent(PumpStagingBytes);
        long written = 0;
        var stagedLength = 0;

        async ValueTask FlushAsync(bool final)
        {
            var length = stagedLength;
            stagedLength = 0;
            if (length == 0)
            {
                if (final) await CompleteAsync(trailingHeaders, cancellationToken);
                return;
            }

            if (final && CanCoalesceTerminator(trailingHeaders))
            {
                await WriteFinalChunkAsync(staged.AsMemory(0, length), cancellationToken);
                return;
            }

            await WriteAsync(staged.AsMemory(0, length), cancellationToken);
            if (final) await CompleteAsync(trailingHeaders, cancellationToken);
        }

        try
        {
            while (true)
            {
                // Everything the producer has already queued becomes one frame and one write.
                while (reader.TryRead(out var chunk))
                {
                    written += chunk.Length;
                    if (chunk.Length > staged.Length)
                    {
                        // Single DATA frame larger than the staging buffer: relay it on its own.
                        await FlushAsync(false);
                        await WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length), cancellationToken);
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                        continue;
                    }

                    if (stagedLength + chunk.Length > staged.Length) await FlushAsync(false);

                    Buffer.BlockCopy(chunk.Buffer, 0, staged, stagedLength, chunk.Length);
                    stagedLength += chunk.Length;
                    ArrayPool<byte>.Shared.Return(chunk.Buffer);

                    if (stagedLength == staged.Length) await FlushAsync(false);
                }

                var more = reader.WaitToReadAsync(cancellationToken);
                if (more.IsCompletedSuccessfully)
                {
                    // Completed-with-no-data is the only false result, so the terminator can ride along
                    // with the bytes already staged instead of costing its own write.
                    if (!more.Result)
                    {
                        await FlushAsync(true);
                        return written;
                    }

                    continue;
                }

                // The upload is still in flight: publish what is staged now rather than holding it back.
                await FlushAsync(false);
                if (!await more.ConfigureAwait(false))
                {
                    await FlushAsync(true);
                    return written;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(staged);
        }
    }

    /// <summary>
    ///     Writes the terminating chunk when in chunked mode. Must be called once the consumer's write delegate
    ///     has completed. No-op for fixed-length mode.
    /// </summary>
    /// <param name="trailingHeaders">
    ///     Optional trailer headers to emit after the terminating zero-length chunk (ignored in fixed-length
    ///     mode - trailers are not defined for fixed-length bodies).
    /// </param>
    /// <param name="cancellationToken"></param>
    internal async Task CompleteAsync(HeaderCollection? trailingHeaders, CancellationToken cancellationToken)
    {
        if (completed) return;
        completed = true;

        if (!isChunked) return;

        if (!ChunkedTrailerHelper.HasAny(trailingHeaders))
        {
            // No trailer block: "0\r\n\r\n" is a fixed 5 bytes, so the size line and the closing blank line
            // travel as one write instead of two.
            await writer.WriteAsync(TerminatingChunk, 0, TerminatingChunk.Length, cancellationToken);
            return;
        }

        await writer.WriteLineAsync("0", cancellationToken);
        await ChunkedTrailerHelper.WriteTrailingHeadersAsync(writer, trailingHeaders, cancellationToken);
    }
}
