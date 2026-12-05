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
    /// <summary>Largest chunk-header text a chunked frame needs: 8 hex digits plus the CRLF after them.</summary>
    private const int MaxChunkHeaderBytes = 8 + 2;

    /// <summary>The whole no-trailer terminator (<c>"0\r\n\r\n"</c>) as one buffer, so it costs one write.</summary>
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

    /// <summary>True when the message closes with <see cref="WriteFinalChunkAsync" />: chunked, still open, no trailer block to follow.</summary>
    internal bool CanCoalesceTerminator(HeaderCollection? trailingHeaders) => isChunked && !completed && !ChunkedTrailerHelper.HasAny(trailingHeaders);

    /// <summary>Writes the last body bytes plus the terminating chunk in one call; only when <see cref="CanCoalesceTerminator" /> held for the same trailers. Marks the stream complete.</summary>
    internal ValueTask WriteFinalChunkAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (completed) return default;
        completed = true;
        if (!isChunked) return WriteToWriterAsync(buffer, cancellationToken);
        return buffer.IsEmpty
            ? writer.WriteAsync(TerminatingChunk, 0, TerminatingChunk.Length, cancellationToken)
            : WriteChunkAsync(buffer, includeTerminator: true, cancellationToken);
    }

    /// <summary>Formats <c>[hex]\r\n[payload]\r\n</c> into one pooled buffer and writes it once; the hex digits come from <see cref="Utf8Formatter" /> so no string is allocated.</summary>
    private async ValueTask WriteChunkAsync(ReadOnlyMemory<byte> buffer, bool includeTerminator, CancellationToken cancellationToken)
    {
        var terminatorLength = includeTerminator ? TerminatingChunk.Length : 0;
        var rented = ArrayPool<byte>.Shared.Rent(MaxChunkHeaderBytes + buffer.Length + 2 + terminatorLength);
        try
        {
            var total = FormatChunkFrame(buffer, terminatorLength, rented);
            await writer.WriteAsync(rented, 0, total, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Lays out <c>[hex]\r\n[payload]\r\n</c> (plus the terminator when asked) into <paramref name="destination" /> and returns the bytes used.</summary>
    internal static int FormatChunkFrame(ReadOnlyMemory<byte> payload, int terminatorLength, byte[] destination)
    {
        // An int always fits in 8 hex digits, so Utf8Formatter's failure branch is unreachable here.
        Utf8Formatter.TryFormat(payload.Length, destination.AsSpan(0, 8), out var hexLength, 'x');
        destination[hexLength] = (byte)'\r';
        destination[hexLength + 1] = (byte)'\n';
        var payloadOffset = hexLength + 2;
        payload.Span.CopyTo(destination.AsSpan(payloadOffset));
        var trailerOffset = payloadOffset + payload.Length;
        destination[trailerOffset] = (byte)'\r';
        destination[trailerOffset + 1] = (byte)'\n';
        if (terminatorLength > 0) TerminatingChunk.AsSpan().CopyTo(destination.AsSpan(trailerOffset + 2));
        return trailerOffset + 2 + terminatorLength;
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
                    // Already done: either the channel drained (drain again) or completed, in which case
                    // FlushAsync(true) rides the terminator along with the bytes already staged.
                    if (!more.Result) { await FlushAsync(true); return written; }
                    continue;
                }

                // The upload is still in flight: publish what is staged now rather than holding it back.
                await FlushAsync(false);
                if (!await more.ConfigureAwait(false)) { await FlushAsync(true); return written; }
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
