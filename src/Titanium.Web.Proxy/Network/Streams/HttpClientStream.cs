using System;
using System.Buffers;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.Helpers;

internal sealed class HttpClientStream : HttpStream
{
    internal HttpClientStream(ProxyServer server, TcpClientConnection connection, Stream stream, IBufferPool bufferPool,
        CancellationToken cancellationToken, bool rentReadBuffer = true)
        : base(server, stream, bufferPool, cancellationToken, leaveOpen: false, rentReadBuffer: rentReadBuffer)
    {
        Connection = connection;
    }

    public TcpClientConnection Connection { get; }

    /// <summary>
    ///     Sends this side's TLS <c>close_notify</c> / TCP FIN, then drains any unread inbound bytes until the
    ///     peer closes or <paramref name="drainTimeout" /> elapses. Closing a socket that still has unread
    ///     bytes queued makes the kernel answer with RST, which the peer observes as an <see cref="IOException" />
    ///     instead of a clean <see cref="EndOfStreamException" />. Used by fail-closed HTTP/2 teardown.
    /// </summary>
    internal async Task ShutdownAndDrainAsync(TimeSpan drainTimeout)
    {
        await ShutdownWriteAsync().ConfigureAwait(false);

        var buffer = ArrayPool<byte>.Shared.Rent(512);
        try
        {
            using var drainCts = new CancellationTokenSource(drainTimeout);
            while (await ReadAsync(buffer, drainCts.Token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
        {
            // Peer already gone or did not complete the half-close within the drain bound.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    ///     Writes the response.
    /// </summary>
    /// <param name="response">The response object.</param>
    /// <param name="cancellationToken">Optional cancellation token for this async task.</param>
    /// <returns>The Task.</returns>
    internal ValueTask WriteResponseAsync(Response response, CancellationToken cancellationToken = default)
    {
        return WriteResponseAsync(response, deferHeadersForBody: false, cancellationToken);
    }

    /// <summary>
    ///     Writes the response. With <paramref name="deferHeadersForBody" /> and a body that is not in memory, the
    ///     header block is held and leaves in the same write as the first body bytes the caller copies next (the
    ///     caller must copy at once and only when body bytes are already buffered, see
    ///     <see cref="HttpStream.TryDeferHeaders" />).
    /// </summary>
    internal ValueTask WriteResponseAsync(Response response, bool deferHeadersForBody,
        CancellationToken cancellationToken)
    {
        var headerBuilder = HeaderBuilder.Rent();
        try
        {
            // Write back response status to client
            headerBuilder.WriteResponseLine(response.HttpVersion, response.StatusCode, response.StatusDescription);

            // RFC 7231 §4.3.6: a successful (2xx) response to CONNECT establishes a tunnel and MUST NOT
            // include Content-Length or Transfer-Encoding — the byte stream that follows the header
            // terminator belongs to the tunnel, not to the response body.
            if (response is ConnectResponse && response.StatusCode >= 200 && response.StatusCode < 300)
            {
                response.Headers.RemoveHeader(KnownHeaders.ContentLength);
                response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
            }

            var writeVt = WriteAsync(response, headerBuilder, deferHeadersForBody, cancellationToken);
            if (writeVt.IsCompletedSuccessfully)
            {
                HeaderBuilder.Return(headerBuilder);
                return default;
            }

            return AwaitAndReturnHeaderBuilder(writeVt, headerBuilder);
        }
        catch
        {
            HeaderBuilder.Return(headerBuilder);
            throw;
        }
    }

    /// <summary>
    ///     Writes response headers plus an already-materialized wire body in one coalesced write
    ///     without assigning <see cref="RequestResponseBase.Body"/> (skips CompressBody).
    /// </summary>
    internal ValueTask WriteResponseWithWireBodyAsync(Response response, ReadOnlyMemory<byte> wireBody,
        CancellationToken cancellationToken = default)
    {
        var headerBuilder = HeaderBuilder.Rent();
        try
        {
            headerBuilder.WriteResponseLine(response.HttpVersion, response.StatusCode, response.StatusDescription);
            headerBuilder.WriteHeaders(response.Headers);
            if (!wireBody.IsEmpty)
                headerBuilder.WriteRaw(wireBody.Span);

            var writeVt = WriteHeadersAsync(headerBuilder, cancellationToken);
            if (writeVt.IsCompletedSuccessfully)
            {
                response.IsBodySent = true;
                response.IsBodyReceived = true;
                HeaderBuilder.Return(headerBuilder);
                return default;
            }

            return AwaitWireBodyWriteAsync(writeVt, headerBuilder, response);
        }
        catch
        {
            HeaderBuilder.Return(headerBuilder);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AwaitWireBodyWriteAsync(ValueTask writeVt, HeaderBuilder headerBuilder,
        Response response)
    {
        try
        {
            await writeVt;
            response.IsBodySent = true;
            response.IsBodyReceived = true;
        }
        finally
        {
            HeaderBuilder.Return(headerBuilder);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AwaitAndReturnHeaderBuilder(ValueTask writeVt, HeaderBuilder headerBuilder)
    {
        try
        {
            await writeVt;
        }
        finally
        {
            HeaderBuilder.Return(headerBuilder);
        }
    }

    internal ValueTask<RequestStatusInfo> ReadRequestLine(CancellationToken cancellationToken = default)
    {
        var resultVt = ReadRequestLineWithResultAsync(cancellationToken);
        if (resultVt.IsCompletedSuccessfully)
        {
            var result = resultVt.Result;
            if (result.Cancelled)
                cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<RequestStatusInfo>(result.Status);
        }

        return ReadRequestLineSlow(resultVt, cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<RequestStatusInfo> ReadRequestLineSlow(
        ValueTask<(RequestStatusInfo Status, bool Cancelled)> resultVt, CancellationToken cancellationToken)
    {
        var result = await resultVt;
        if (result.Cancelled)
            cancellationToken.ThrowIfCancellationRequested();
        return result.Status;
    }

    /// <summary>
    ///     Reads the request line without throwing on cancellation (HTTP/1 session cancel hygiene).
    /// </summary>
    internal ValueTask<(RequestStatusInfo Status, bool Cancelled)> ReadRequestLineWithResultAsync(
        CancellationToken cancellationToken = default)
    {
        // Parse GET / HTTP/1.1 from bytes when the LF is already buffered (keep-alive leftover).
        if (TryParseRequestLineFromBuffer(out var method, out var requestUri, out var version, out var emptyLine))
        {
            if (emptyLine)
                return new ValueTask<(RequestStatusInfo Status, bool Cancelled)>((default, false));

            return new ValueTask<(RequestStatusInfo Status, bool Cancelled)>(
                (new RequestStatusInfo { Method = method, RequestUri = requestUri, Version = version }, false));
        }

        return ReadRequestLineFillAsync(cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(RequestStatusInfo Status, bool Cancelled)> ReadRequestLineFillAsync(
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                if (!await FillBufferAsync(cancellationToken))
                    return (default, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (default, true);
            }

            if (TryParseRequestLineFromBuffer(out var method, out var requestUri, out var version, out var emptyLine))
            {
                if (emptyLine)
                    return (default, false);

                return (new RequestStatusInfo { Method = method, RequestUri = requestUri, Version = version },
                    false);
            }
        }
    }
}
