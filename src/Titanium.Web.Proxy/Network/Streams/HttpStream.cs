using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Titanium.Tls;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Shared;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace Titanium.Web.Proxy.Helpers;

internal partial class HttpStream : Stream, IHttpStreamWriter, IHttpStreamReader, IPeekStream, ITransportCapableStream
{
    private readonly bool leaveOpen;
    private byte[] streamBuffer;
    private int _parseBufferReleased;

    private static Encoding Encoding => HttpHeader.Encoding;

    // On .NET Framework, NetworkStream does not override the cancellable ReadAsync/WriteAsync
    // overloads (they fall back to Stream's sync-over-async), so we route Begin/End Read/Write
    // through our own Task-based async methods. Modern .NET implements true async socket I/O, so
    // this stays false there and the base Stream implementation is used directly.
    private static readonly bool networkStreamHack = false;

    private int bufferPos;

    internal RequestResponseBase? RawHeaderCapture;
    private byte[]? pendingStartLine;
    private int pendingStartLineLength;
    private bool captureRequestStartLine;
    private bool startLineCaptureFailed;

    private bool disposed;

    private bool closedWrite;

    private int _slowReadClaim;
    private int _slowReadFallbacks;
    private SlowReadSource? _slowRead;

    /// <summary>Times a read fell back to the async state machine because the reusable source was busy.</summary>
    internal int SlowReadFallbacks => _slowReadFallbacks;

    private void ReleaseSlowReadClaim() => Interlocked.Exchange(ref _slowReadClaim, 0);

    private readonly IBufferPool bufferPool;
    private readonly CancellationToken cancellationToken;

    public bool IsNetworkStream { get; }

    /// <summary>
    ///     See <see cref="ITransportCapableStream" />. True for a plain socket <see cref="NetworkStream" />
    ///     or a TLS-wrapped <see cref="SslStream" /> - i.e. any real duplex network transport, decrypted or
    ///     not - so the per-chunk body-write hook fires with parity for plain and TLS-decrypted connections.
    /// </summary>
    public bool SupportsBodyWriteHook { get; }

    /// <summary>
    ///     Whether a header write failure should be translated into a retryable server-connection failure.
    /// </summary>
    protected virtual bool IsRetryableHeaderWriteFailure => false;

    public event EventHandler<DataEventArgs>? DataRead;

    public event EventHandler<DataEventArgs>? DataWrite;

    private Stream BaseStream { get; set; }

    /// <summary>The current underlying transport (socket stream, TLS stream, or record layer).</summary>
    internal Stream TransportStream => BaseStream;

    /// <summary>
    ///     Swaps the transport after a TLS detach so a later relay can read and write records.
    ///     The previous transport is disposed.
    /// </summary>
    internal void ReplaceTransport(Stream transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        Stream previous = BaseStream;
        BaseStream = transport;
        previous.Dispose();
    }

    /// <summary>
    ///     Adopts a loop-affine transport wrapper without disposing the previous stream, which the wrapper now
    ///     owns. Used when a shard-pinned origin socket is moved onto the owning connection's shard turn.
    /// </summary>
    internal void AdoptTransport(Stream transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        BaseStream = transport;
    }

    /// <summary>
    ///     Detaches the raw transport and any unread buffered bytes from a wrapper created for ClientHello
    ///     peeking, so an inline TLS handoff continues from the exact byte boundary the TLS stream read.
    ///     The wrapper is marked disposed and returns its pooled read buffer without closing the transport.
    /// </summary>
    internal Stream DetachTransportForHandoff(out byte[] buffered)
    {
        if (Available == 0)
        {
            buffered = Array.Empty<byte>();
        }
        else
        {
            buffered = new byte[Available];
            Buffer.BlockCopy(streamBuffer, bufferPos, buffered, 0, Available);
            Available = 0;
            bufferPos = 0;
        }

        Stream transport = BaseStream;
        if (!disposed)
        {
            disposed = true;
            IsClosed = true;
            closedWrite = true;
            DiscardPendingHeaders();

            if (ownsStreamBuffer && Interlocked.Exchange(ref _parseBufferReleased, 1) == 0 && streamBuffer.Length > 0)
                bufferPool.ReturnBuffer(streamBuffer);
            if (pendingStartLine != null)
            {
                ArrayPool<byte>.Shared.Return(pendingStartLine);
                pendingStartLine = null;
            }
        }

        return transport;
    }

    public bool IsClosed { get; private set; }

    /// <summary>
    ///     True once a write to the peer failed and was swallowed (a network stream drops later writes). A relay
    ///     that would otherwise keep reading an origin for a vanished client polls this to stop early.
    /// </summary>
    internal bool IsWriteClosed => closedWrite;

    /// <summary>
    ///     First transport failure this stream swallowed (client reset, TLS alert). Null on the success path.
    ///     Consulted once, after the first decrypted read, to tell a certificate rejection from a clean close.
    /// </summary>
    internal Exception? SuppressedReadFailure { get; private set; }


    private readonly bool ownsStreamBuffer;

    private static readonly byte[] newLine = ProxyConstants.NewLineBytes;
    private readonly ProxyServer server;

    internal HeaderBlockBudget HeaderBudget(bool isRequest) =>
        new(server.ResourceLimits.MaxHeaderCount, server.ResourceLimits.MaxHeaderAggregateBytes,
            server.PolicyModes[PolicyFamily.HeaderLimits], isRequest);

    /// <summary>
    ///     Initializes a new instance of the <see cref="HttpStream" /> class.
    /// </summary>
    /// <param name="server">The owning proxy server.</param>
    /// <param name="baseStream">The base stream.</param>
    /// <param name="bufferPool">Bufferpool.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="leaveOpen">
    ///     <see langword="true" /> to leave the stream open after disposing the
    ///     <see cref="T:CustomBufferedStream" /> object; otherwise, <see langword="false" />.
    /// </param>
    /// <param name="rentReadBuffer">
    ///     When <see langword="false" />, skips the 8 KiB <see cref="IBufferPool" /> rent. Use for
    ///     HTTP/3 session placeholders backed by <see cref="Stream.Null" /> that never read the client stream.
    /// </param>
    internal HttpStream(ProxyServer server, Stream baseStream, IBufferPool bufferPool,
        CancellationToken cancellationToken, bool leaveOpen = false, bool rentReadBuffer = true)
    {
        this.server = server;

        if (baseStream is NetworkStream or SslStream or TlsStream or ISyscallTransport)
            IsNetworkStream = true;

        SupportsBodyWriteHook = baseStream is NetworkStream or SslStream or TlsStream or ISyscallTransport;

        BaseStream = baseStream;
        this.leaveOpen = leaveOpen;
        ownsStreamBuffer = rentReadBuffer;
        // Use BufferSize (8 KiB) for SslStream too: decrypt leftover stays inside SslStream, and
        // large-body CopyBytesToStream already rents a 64 KiB grain. The prior 16 KiB ctor rent
        // was paid on every new-connection handshake before ReadRequestLine (Kestrel uses 4 KiB).
        streamBuffer = rentReadBuffer
            ? bufferPool.GetBuffer(bufferPool.BufferSize)
            : Array.Empty<byte>();
        this.bufferPool = bufferPool;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>
    ///     Reports a read/write failure on the underlying transport that this stream is deliberately
    ///     suppressing (rather than rethrowing) because <see cref="IsNetworkStream" /> is
    ///     <see langword="true" /> - i.e. a real socket/TLS connection where the remote endpoint closing
    ///     or resetting the connection mid-operation is an expected, benign occurrence, not a bug. This
    ///     class has no owning <see cref="ProxyServer" /> reference to source a live logger from, so it
    ///     always reports through the process-wide fallback gateway logger.
    /// </summary>
    private static void ReportSuppressedFailure(Exception ex)
    {
        ProxyDiagnostics.ReportExpected(ProxyDiagnostics.Logger,"Suppressed a network stream read/write failure (expected when the remote endpoint closed or reset the connection).",
            ex);
    }

    /// <summary>
    ///     Debug breadcrumb for a non-network stream failure that is about to be rethrown (buffered /
    ///     memory streams where an IO error is unexpected). Returns <paramref name="ex" /> so callers
    ///     can <c>throw ReportRethrownFailure(ex)</c> without an extra local.
    /// </summary>
    private static Exception ReportRethrownFailure(Exception ex)
    {
        ProxyDiagnostics.ReportCaught(ProxyDiagnostics.Logger,
            "HttpStream read/write failed; rethrowing (non-network stream)", ex);
        return ex;
    }

    /// <summary>
    ///     When overridden in a derived class, clears all buffers for this stream and causes any buffered data to be written
    ///     to the underlying device.
    /// </summary>
    public override void Flush()
    {
        if (closedWrite) return;

        try
        {
            BaseStream.Flush();
        }
        catch (Exception ex)
        {
            closedWrite = true;
            if (!IsNetworkStream)
                {
                    throw ReportRethrownFailure(ex);
                }
                else
                {
                    ReportSuppressedFailure(ex);
                }
        }
    }

    /// <summary>
    ///     When overridden in a derived class, sets the position within the current stream.
    /// </summary>
    /// <param name="offset">A byte offset relative to the <paramref name="origin" /> parameter.</param>
    /// <param name="origin">
    ///     A value of type <see cref="T:System.IO.SeekOrigin" /> indicating the reference point used to
    ///     obtain the new position.
    /// </param>
    /// <returns>
    ///     The new position within the current stream.
    /// </returns>
    public override long Seek(long offset, SeekOrigin origin)
    {
        Available = 0;
        bufferPos = 0;
        return BaseStream.Seek(offset, origin);
    }

    /// <summary>
    ///     When overridden in a derived class, sets the length of the current stream.
    /// </summary>
    /// <param name="value">The desired length of the current stream in bytes.</param>
    public override void SetLength(long value)
    {
        BaseStream.SetLength(value);
    }

    /// <summary>
    ///     When overridden in a derived class, reads a sequence of bytes from the current stream and advances the position
    ///     within the stream by the number of bytes read.
    /// </summary>
    /// <param name="buffer">
    ///     An array of bytes. When this method returns, the buffer contains the specified byte array with the
    ///     values between <paramref name="offset" /> and (<paramref name="offset" /> + <paramref name="count" /> - 1) replaced
    ///     by the bytes read from the current source.
    /// </param>
    /// <param name="offset">
    ///     The zero-based byte offset in <paramref name="buffer" /> at which to begin storing the data read
    ///     from the current stream.
    /// </param>
    /// <param name="count">The maximum number of bytes to be read from the current stream.</param>
    /// <returns>
    ///     The total number of bytes read into the buffer. This can be less than the number of bytes requested if that many
    ///     bytes are not currently available, or zero (0) if the end of the stream has been reached.
    /// </returns>
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (Available == 0) FillBuffer();

        var available = Math.Min(Available, count);
        if (available > 0)
        {
            Buffer.BlockCopy(streamBuffer, bufferPos, buffer, offset, available);
            bufferPos += available;
            Available -= available;
        }

        return available;
    }

    /// <summary>
    ///     When overridden in a derived class, writes a sequence of bytes to the current stream and advances the current
    ///     position within this stream by the number of bytes written.
    /// </summary>
    /// <param name="buffer">An array of bytes. This method copies count bytes from buffer to the current stream.</param>
    /// <param name="offset">The zero-based byte offset in buffer at which to begin copying bytes to the current stream.</param>
    /// <param name="count">The number of bytes to be written to the current stream.</param>
    [DebuggerStepThrough]
    public override void Write(byte[] buffer, int offset, int count)
    {
        OnDataWrite(buffer, offset, count);

        if (closedWrite) return;

        try
        {
            BaseStream.Write(buffer, offset, count);
        }
        catch (Exception ex)
        {
            closedWrite = true;
            if (!IsNetworkStream)
                {
                    throw ReportRethrownFailure(ex);
                }
                else
                {
                    ReportSuppressedFailure(ex);
                }
        }
    }

    /// <summary>
    ///     Asynchronously reads the bytes from the current stream and writes them to another stream, using a specified buffer
    ///     size and cancellation token.
    /// </summary>
    /// <param name="destination">The stream to which the contents of the current stream will be copied.</param>
    /// <param name="bufferSize">
    ///     The size, in bytes, of the buffer. This value must be greater than zero. The default size is
    ///     81920.
    /// </param>
    /// <param name="cancellationToken">
    ///     The token to monitor for cancellation requests. The default value is
    ///     <see cref="P:System.Threading.CancellationToken.None" />.
    /// </param>
    /// <returns>
    ///     A task that represents the asynchronous copy operation.
    /// </returns>
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        if (Available > 0)
        {
            await destination.WriteAsync(streamBuffer.AsMemory(bufferPos, Available), cancellationToken);

            Available = 0;
        }

        await base.CopyToAsync(destination, bufferSize, cancellationToken);
    }

    /// <summary>
    ///     Asynchronously clears all buffers for this stream, causes any buffered data to be written to the underlying device,
    ///     and monitors cancellation requests.
    /// </summary>
    /// <param name="cancellationToken">
    ///     The token to monitor for cancellation requests. The default value is
    ///     <see cref="P:System.Threading.CancellationToken.None" />.
    /// </param>
    /// <returns>
    ///     A task that represents the asynchronous flush operation.
    /// </returns>
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        var vt = FlushBaseStreamAsync(cancellationToken);
        return vt.IsCompletedSuccessfully ? Task.CompletedTask : vt.AsTask();
    }

    /// <summary>
    ///     Asynchronously reads a sequence of bytes from the current stream,
    ///     advances the position within the stream by the number of bytes read,
    ///     and monitors cancellation requests.
    /// </summary>
    /// <param name="buffer">The buffer to write the data into.</param>
    /// <param name="offset">
    ///     The byte offset in <paramref name="buffer" /> at which
    ///     to begin writing data from the stream.
    /// </param>
    /// <param name="count">The maximum number of bytes to read.</param>
    /// <param name="cancellationToken">
    ///     The token to monitor for cancellation requests.
    ///     The default value is <see cref="P:System.Threading.CancellationToken.None" />.
    /// </param>
    /// <returns>
    ///     A task that represents the asynchronous read operation.
    ///     The value of the parameter contains the total
    ///     number of bytes read into the buffer.
    ///     The result value can be less than the number of bytes
    ///     requested if the number of bytes currently available is
    ///     less than the requested number, or it can be 0 (zero)
    ///     if the end of the stream has been reached.
    /// </returns>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        // Sync-complete when bytes are already buffered (keep-alive leftover) — avoid an async
        // state machine that would only memcpy and return.
        if (Available > 0)
            return Task.FromResult(ReadFromBuffer(buffer.AsSpan(offset, count)));

        return ReadAsyncSlow(buffer, offset, count, cancellationToken);
    }

    /// <summary>
    ///     Asynchronously reads a sequence of bytes from the current stream,
    ///     advances the position within the stream by the number of bytes read,
    ///     and monitors cancellation requests.
    /// </summary>
    /// <param name="buffer">The buffer to write the data into.</param>
    /// <param name="cancellationToken">
    ///     The token to monitor for cancellation requests.
    ///     The default value is <see cref="P:System.Threading.CancellationToken.None" />.
    /// </param>
    /// <returns>
    ///     A task that represents the asynchronous read operation.
    ///     The value of the parameter contains the total
    ///     number of bytes read into the buffer.
    ///     The result value can be less than the number of bytes
    ///     requested if the number of bytes currently available is
    ///     less than the requested number, or it can be 0 (zero)
    ///     if the end of the stream has been reached.
    /// </returns>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken =
 default)
    {
        if (Available > 0)
            return new ValueTask<int>(ReadFromBuffer(buffer.Span));

        return ReadAsyncSlow(buffer, cancellationToken);
    }

    private async Task<int> ReadAsyncSlow(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
    {
        // A held header block must reach the peer before this stream waits on it.
        if (pendingHeaders != null)
            await FlushPendingHeadersAsync(cancellationToken);

        // Large destination + empty parser window: read the transport directly (classic
        // BufferedStream rule). Body pumps that pass ≥ streamBuffer.Length avoid the
        // socket→streamBuffer→dest double-copy that dominated H2→H1 large reverse RPS.
        if (count >= streamBuffer.Length && streamBuffer.Length > 0 && !IsClosed)
        {
            try
            {
                var readBytes = await BaseStream.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
                if (readBytes > 0)
                    OnDataRead(buffer, offset, readBytes);
                else
                {
                    IsClosed = true;
                    closedWrite = true;
                }

                return readBytes;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!IsNetworkStream)
                    throw ReportRethrownFailure(ex);

                ReportSuppressedFailure(ex);
                IsClosed = true;
                closedWrite = true;
                return 0;
            }
        }

        await FillBufferAsync(cancellationToken);
        return ReadFromBuffer(buffer.AsSpan(offset, count));
    }

    private ValueTask<int> ReadAsyncSlow(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _slowReadClaim, 1, 0) != 0)
        {
            Interlocked.Increment(ref _slowReadFallbacks);
            return ReadAsyncSlowFallback(buffer, cancellationToken);
        }

        try
        {
            SlowReadSource source = _slowRead ??= new SlowReadSource(this);
            return source.Run(buffer, cancellationToken);
        }
        catch
        {
            ReleaseSlowReadClaim();
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadAsyncSlowFallback(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        // A held header block must reach the peer before this stream waits on it.
        if (pendingHeaders != null)
            await FlushPendingHeadersAsync(cancellationToken);

        // See byte[] ReadAsyncSlow: large dest + empty window → direct BaseStream read.
        if (buffer.Length >= streamBuffer.Length && streamBuffer.Length > 0 && !IsClosed)
        {
            try
            {
                var readBytes = await BaseStream.ReadAsync(buffer, cancellationToken);
                NoteDirectRead(buffer, readBytes);
                return readBytes;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!IsNetworkStream)
                    throw ReportRethrownFailure(ex);

                ReportSuppressedFailure(ex);
                IsClosed = true;
                closedWrite = true;
                return 0;
            }
        }

        await FillBufferAsync(cancellationToken);
        return ReadFromBuffer(buffer.Span);
    }

    private void NoteDirectRead(Memory<byte> buffer, int readBytes)
    {
        if (readBytes > 0)
        {
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(
                    (ReadOnlyMemory<byte>)buffer.Slice(0, readBytes), out var segment))
                OnDataRead(segment.Array!, segment.Offset, segment.Count);
        }
        else
        {
            IsClosed = true;
            closedWrite = true;
        }
    }

    /// <summary>
    ///     Copies exactly <paramref name="destination"/>.Length bytes from the unread window when
    ///     <see cref="Available"/> is already sufficient; otherwise returns false without consuming.
    /// </summary>
    internal bool TryCopyAvailableExact(Span<byte> destination)
    {
        if (destination.IsEmpty)
            return true;
        if (Available < destination.Length)
            return false;
        ReadFromBuffer(destination);
        return true;
    }

    /// <summary>
    ///     Copies up to <paramref name="destination" />.Length unread bytes that were already buffered by this
    ///     stream. Used by a loop-affine intake that reads the transport directly after this stream parsed the
    ///     preface or handshake, so bytes read ahead are not lost.
    /// </summary>
    internal int TakeBuffered(Span<byte> destination)
        => Available > 0 ? ReadFromBuffer(destination) : 0;

    /// <summary>
    ///     Copies up to <paramref name="destination" />.Length bytes from the unread window. Caller must ensure
    ///     <see cref="Available" /> is already non-zero, or accept a zero return.
    /// </summary>
    private int ReadFromBuffer(Span<byte> destination)
    {
        var available = Math.Min(Available, destination.Length);
        if (available > 0)
        {
            new Span<byte>(streamBuffer, bufferPos, available).CopyTo(destination);
            bufferPos += available;
            Available -= available;
        }

        return available;
    }

    /// <summary>
    ///     Reads a byte from the stream and advances the position within the stream by one byte, or returns -1 if at the end
    ///     of the stream.
    /// </summary>
    /// <returns>
    ///     The unsigned byte cast to an Int32, or -1 if at the end of the stream.
    /// </returns>
    public override int ReadByte()
    {
        if (Available == 0) FillBuffer();

        if (Available == 0) return -1;

        Available--;
        return streamBuffer[bufferPos++];
    }

    /// <summary>
    ///     Peeks a byte asynchronous.
    /// </summary>
    /// <param name="index">The index.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns></returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> PeekByteAsync(int index, CancellationToken cancellationToken = default)
    {
        // When index is greater than the buffer size
        if (streamBuffer.Length <= index)
            throw new ArgumentOutOfRangeException(nameof(index), index,
                "Requested peek index exceeds the buffer size. Consider increasing the buffer size.");

        while (Available <= index)
        {
            // When index is greater than the buffer size
            var fillResult = await FillBufferAsync(cancellationToken);
            if (!fillResult) return -1;
        }

        return streamBuffer[bufferPos + index];
    }

    /// <summary>
    ///     Peeks bytes asynchronous.
    /// </summary>
    /// <param name="buffer">The buffer to copy.</param>
    /// <param name="offset">The offset where copying.</param>
    /// <param name="index">The index.</param>
    /// <param name="count">The count.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns></returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> PeekBytesAsync(byte[] buffer, int offset, int index, int count,
        CancellationToken cancellationToken = default)
    {
        // When index is greater than the buffer size
        if (streamBuffer.Length <= index + count)
            throw new ArgumentOutOfRangeException(
                nameof(count), count,
                "Requested peek index and size exceed the buffer size. Consider increasing the buffer size.");

        while (Available <= index)
        {
            var fillResult = await FillBufferAsync(cancellationToken);
            if (!fillResult) return 0;
        }

        if (Available - index < count) count = Available - index;

        // Peek is relative to the unread window (bufferPos), same as PeekByteAsync /
        // PeekByteFromBuffer. Copying from absolute index would return already-consumed bytes
        // when bufferPos > 0 (keep-alive leftover or a prior Read).
        Buffer.BlockCopy(streamBuffer, bufferPos + index, buffer, offset, count);
        return count;
    }

    /// <summary>
    ///     Peeks a byte from buffer.
    /// </summary>
    /// <param name="index">The index.</param>
    /// <returns></returns>
    /// <exception cref="Exception">Index is out of buffer size</exception>
    public byte PeekByteFromBuffer(int index)
    {
        if (Available <= index)
            throw new ArgumentOutOfRangeException(nameof(index), index, "Index is outside the buffered data.");

        return streamBuffer[bufferPos + index];
    }

    /// <summary>
    ///     Reads a byte from buffer.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="Exception">Buffer is empty</exception>
    public byte ReadByteFromBuffer()
    {
        if (Available == 0) throw new InvalidOperationException("Buffer is empty.");

        Available--;
        return streamBuffer[bufferPos++];
    }

    /// <summary>
    ///     Asynchronously writes a sequence of bytes to the current stream, advances the current position within this stream
    ///     by the number of bytes written, and monitors cancellation requests.
    /// </summary>
    /// <param name="buffer">The buffer to write data from.</param>
    /// <param name="offset">The zero-based byte offset in buffer from which to begin copying bytes to the stream.</param>
    /// <param name="count">The maximum number of bytes to write.</param>
    /// <param name="cancellationToken">
    ///     The token to monitor for cancellation requests. The default value is
    ///     <see cref="P:System.Threading.CancellationToken.None"></see>.
    /// </param>
    [DebuggerStepThrough]
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var vt = WriteAsyncCore(buffer, offset, count, cancellationToken);
        return vt.IsCompletedSuccessfully ? Task.CompletedTask : vt.AsTask();
    }

    /// <inheritdoc cref="IHttpStreamWriter.WriteAsync" />
    ValueTask IHttpStreamWriter.WriteAsync(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
        => WriteAsyncCore(buffer, offset, count, cancellationToken);

    private ValueTask WriteAsyncCore(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        OnDataWrite(buffer, offset, count);
        return WriteToBaseStreamAsync(buffer.AsMemory(offset, count), cancellationToken);
    }

    /// <summary>
    ///     Writes a byte to the current position in the stream and advances the position within the stream by one byte.
    /// </summary>
    /// <param name="value">The byte to write to the stream.</param>
    public override void WriteByte(byte value)
    {
        if (closedWrite) return;

        var buffer = bufferPool.GetBuffer();
        try
        {
            buffer[0] = value;
            OnDataWrite(buffer, 0, 1);
            BaseStream.Write(buffer, 0, 1);
        }
        catch (Exception ex)
        {
            closedWrite = true;
            if (!IsNetworkStream)
                {
                    throw ReportRethrownFailure(ex);
                }
                else
                {
                    ReportSuppressedFailure(ex);
                }
        }
        finally
        {
            bufferPool.ReturnBuffer(buffer);
        }
    }

    protected virtual void OnDataWrite(byte[] buffer, int offset, int count)
    {
        DataWrite?.Invoke(this, new DataEventArgs(buffer, offset, count));
    }

    protected virtual void OnDataRead(byte[] buffer, int offset, int count)
    {
        DataRead?.Invoke(this, new DataEventArgs(buffer, offset, count));
    }

    /// <summary>
    ///     Releases the unmanaged resources used by the <see cref="T:System.IO.Stream" /> and optionally releases the managed
    ///     resources.
    /// </summary>
    /// <param name="disposing">
    ///     true to release both managed and unmanaged resources; false to release only unmanaged
    ///     resources.
    /// </param>
    internal bool TryTakeIoUringSocketClose() => LinuxIoUringStream.TryTakeSocketClose(BaseStream);

    /// <summary>
    ///     Sends this side's TLS <c>close_notify</c> when the transport is TLS and half-closes the
    ///     write side (TCP FIN) so a server closing after a response ends the connection before the
    ///     peer has to.
    /// </summary>
    internal Task ShutdownWriteAsync() => ProxyServer.TryHalfCloseWriteAsync(BaseStream);

    protected override void Dispose(bool disposing)
    {
        if (!disposed)
        {
            disposed = true;
            IsClosed = true;
            closedWrite = true;
            DiscardPendingHeaders();

            if (disposing)
            {
                if (!leaveOpen) BaseStream.Dispose();

                if (ownsStreamBuffer && Interlocked.Exchange(ref _parseBufferReleased, 1) == 0 && streamBuffer.Length > 0)
                    bufferPool.ReturnBuffer(streamBuffer);
                if (pendingStartLine != null)
                {
                    ArrayPool<byte>.Shared.Return(pendingStartLine);
                    pendingStartLine = null;
                }
            }
        }

        base.Dispose(disposing);
    }

    /// <summary>
    ///     When overridden in a derived class, gets a value indicating whether the current stream supports reading.
    /// </summary>
    public override bool CanRead => BaseStream.CanRead;

    /// <summary>
    ///     When overridden in a derived class, gets a value indicating whether the current stream supports seeking.
    /// </summary>
    public override bool CanSeek => BaseStream.CanSeek;

    /// <summary>
    ///     When overridden in a derived class, gets a value indicating whether the current stream supports writing.
    /// </summary>
    public override bool CanWrite => BaseStream.CanWrite;

    /// <summary>
    ///     Gets a value that determines whether the current stream can time out.
    /// </summary>
    public override bool CanTimeout => BaseStream.CanTimeout;

    /// <summary>
    ///     When overridden in a derived class, gets the length in bytes of the stream.
    /// </summary>
    public override long Length => BaseStream.Length;

    /// <summary>
    ///     Gets a value indicating whether data is available.
    /// </summary>
    public bool DataAvailable => Available > 0;

    /// <summary>
    ///     Gets the available data size.
    /// </summary>
    public int Available { get; private set; }

    /// <summary>
    ///     When overridden in a derived class, gets or sets the position within the current stream.
    /// </summary>
    public override long Position
    {
        get => BaseStream.Position;
        set => BaseStream.Position = value;
    }

    /// <summary>
    ///     Gets or sets a value, in miliseconds, that determines how long the stream will attempt to read before timing out.
    /// </summary>
    public override int ReadTimeout
    {
        get => BaseStream.ReadTimeout;
        set => BaseStream.ReadTimeout = value;
    }

    /// <summary>
    ///     Gets or sets a value, in miliseconds, that determines how long the stream will attempt to write before timing out.
    /// </summary>
    public override int WriteTimeout
    {
        get => BaseStream.WriteTimeout;
        set => BaseStream.WriteTimeout = value;
    }

    /// <summary>
    ///     Fills the buffer.
    /// </summary>
    /// <returns></returns>
    /// <returns></returns>
    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
    {
        if (!networkStreamHack) return base.BeginRead(buffer, offset, count, callback, state);

        var vAsyncResult = ReadAsync(buffer, offset, count, cancellationToken);
        if (IsNetworkStream) vAsyncResult = vAsyncResult.WithCancellation(cancellationToken);

        vAsyncResult.ContinueWith(pAsyncResult =>
        {
            // use TaskExtended to pass State as AsyncObject
            // callback will call EndRead (otherwise, it will block)
            callback?.Invoke(new TaskResult<int>(pAsyncResult, state));
        }, cancellationToken);

        return vAsyncResult;
    }

    /// <summary>
    ///     override EndRead to handle async Reading (see BeginRead comment)
    /// </summary>
    /// <returns></returns>
    public override int EndRead(IAsyncResult asyncResult)
    {
        if (!networkStreamHack) return base.EndRead(asyncResult);

        return ((TaskResult<int>)asyncResult).Result;
    }

    /// <summary>
    ///     Fix the .net bug with SslStream slow WriteAsync
    ///     https://github.com/justcoding121/Titanium-Web-Proxy/issues/495
    ///     Stream.BeginWrite + Stream.BeginRead uses the same SemaphoreSlim(1)
    ///     That's why we need to call NetworkStream.BeginWrite only (while read is waiting SemaphoreSlim)
    /// </summary>
    /// <returns></returns>
    public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
    {
        if (!networkStreamHack) return base.BeginWrite(buffer, offset, count, callback, state);

        var vAsyncResult = WriteAsync(buffer, offset, count, cancellationToken);

        vAsyncResult.ContinueWith(pAsyncResult => { callback?.Invoke(new TaskResult(pAsyncResult, state)); },
            cancellationToken);

        return vAsyncResult;
    }

    public override void EndWrite(IAsyncResult asyncResult)
    {
        if (!networkStreamHack)
        {
            base.EndWrite(asyncResult);
            return;
        }

        ((TaskResult)asyncResult).GetResult();
    }

    /// <summary>
    ///     Drives the steady-state <see cref="ReadAsyncSlow"/> path without a new state-machine box.
    ///     A second read that overlaps this one falls back to <see cref="ReadAsyncSlowFallback"/>.
    ///     Completions run inline. <see cref="GetResult"/> releases the claim before it returns, so
    ///     that continuation can start another read on this same source.
    /// </summary>
    private sealed class SlowReadSource : IValueTaskSource<int>
    {
        private enum Step : byte
        {
            Headers,
            AfterHeaders,
            AfterDirect,
            AfterFill
        }

        private enum WaitKind : byte
        {
            None,
            Read,
            Void,
            Bool
        }

        private readonly HttpStream _owner;
        private readonly Action _resume;
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _buffer;
        private CancellationToken _token;
        private Step _step;
        private WaitKind _wait;
        private int _readResult;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _readAwaiter;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _voidAwaiter;
        private ConfiguredValueTaskAwaitable<bool>.ConfiguredValueTaskAwaiter _boolAwaiter;

        public SlowReadSource(HttpStream owner)
        {
            _owner = owner;
            _resume = Resume;
            _core.RunContinuationsAsynchronously = false;
        }

        public ValueTask<int> Run(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            _core.Reset();
            short version = _core.Version;
            _buffer = buffer;
            _token = cancellationToken;
            _step = Step.Headers;
            _wait = WaitKind.None;
            Pump();
            return new ValueTask<int>(this, version);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        public int GetResult(short token)
        {
            // Release the claim before returning. An inline continuation calls ReadAsync on this
            // same stack, and it must be able to claim the source again.
            int result;
            try
            {
                result = _core.GetResult(token);
            }
            finally
            {
                _owner.ReleaseSlowReadClaim();
            }

            return result;
        }

        private void Pump()
        {
            HttpStream stream = _owner;
            while (true)
            {
                switch (_step)
                {
                    case Step.Headers:
                        if (stream.pendingHeaders != null &&
                            Pause(stream.FlushPendingHeadersAsync(_token), Step.AfterHeaders))
                            return;

                        _step = Step.AfterHeaders;
                        continue;
                    case Step.AfterHeaders:
                        if (_buffer.Length >= stream.streamBuffer.Length && stream.streamBuffer.Length > 0 && !stream.IsClosed)
                        {
                            if (PauseRead(stream.BaseStream.ReadAsync(_buffer, _token), Step.AfterDirect))
                                return;

                            _step = Step.AfterDirect;
                            continue;
                        }

                        if (PauseBool(stream.FillBufferAsync(_token), Step.AfterFill))
                            return;

                        _step = Step.AfterFill;
                        continue;
                    case Step.AfterDirect:
                        stream.NoteDirectRead(_buffer, _readResult);
                        Finish(_readResult);
                        return;
                    case Step.AfterFill:
                        Finish(stream.ReadFromBuffer(_buffer.Span));
                        return;
                    default:
                        throw new InvalidOperationException("HTTP read step is not valid.");
                }
            }
        }

        private void Resume()
        {
            try
            {
                switch (_wait)
                {
                    case WaitKind.Read:
                        _readResult = _readAwaiter.GetResult();
                        break;
                    case WaitKind.Void:
                        _voidAwaiter.GetResult();
                        break;
                    case WaitKind.Bool:
                        _boolAwaiter.GetResult();
                        break;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException || _wait != WaitKind.Read)
            {
                Fail(ex);
                return;
            }
            catch (Exception ex)
            {
                HandleDirectReadFailure(ex);
                return;
            }

            _wait = WaitKind.None;
            Pump();
        }

        private bool Pause(ValueTask pending, Step next)
        {
            if (pending.IsCompletedSuccessfully)
                return false;

            if (pending.IsCompleted)
            {
                try
                {
                    pending.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Fail(ex);
                    return true;
                }

                return false;
            }

            _wait = WaitKind.Void;
            _step = next;
            _voidAwaiter = pending.ConfigureAwait(false).GetAwaiter();
            _voidAwaiter.UnsafeOnCompleted(_resume);
            return true;
        }

        private bool PauseBool(ValueTask<bool> pending, Step next)
        {
            if (pending.IsCompletedSuccessfully)
            {
                _ = pending.Result;
                return false;
            }

            if (pending.IsCompleted)
            {
                try
                {
                    _ = pending.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Fail(ex);
                    return true;
                }

                return false;
            }

            _wait = WaitKind.Bool;
            _step = next;
            _boolAwaiter = pending.ConfigureAwait(false).GetAwaiter();
            _boolAwaiter.UnsafeOnCompleted(_resume);
            return true;
        }

        private bool PauseRead(ValueTask<int> pending, Step next)
        {
            if (pending.IsCompletedSuccessfully)
            {
                _readResult = pending.Result;
                return false;
            }

            if (pending.IsCompleted)
            {
                try
                {
                    _readResult = pending.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    HandleDirectReadFailure(ex);
                    return true;
                }

                return false;
            }

            _wait = WaitKind.Read;
            _step = next;
            _readAwaiter = pending.ConfigureAwait(false).GetAwaiter();
            _readAwaiter.UnsafeOnCompleted(_resume);
            return true;
        }

        private void HandleDirectReadFailure(Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                Fail(ex);
                return;
            }

            if (!_owner.IsNetworkStream)
            {
                Fail(ReportRethrownFailure(ex));
                return;
            }

            ReportSuppressedFailure(ex);
            _owner.IsClosed = true;
            _owner.closedWrite = true;
            Finish(0);
        }

        private void Finish(int result) => _core.SetResult(result);

        private void Fail(Exception ex) => _core.SetException(ex);
    }
}
