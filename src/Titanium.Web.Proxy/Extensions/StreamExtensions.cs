using System;
using System.Buffers;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.Extensions;

/// <summary>
///     Extensions used for Stream and CustomBinaryReader objects
/// </summary>
internal static class StreamExtensions
{
    /// <summary>
    ///     Copy streams asynchronously
    /// </summary>
    /// <param name="input"></param>
    /// <param name="output"></param>
    /// <param name="onCopy"></param>
    /// <param name="bufferPool"></param>
    internal static ValueTask CopyToAsync(this Stream input, Stream output, Action<byte[], int, int> onCopy,
        IBufferPool bufferPool)
    {
        return CopyToAsync(input, output, onCopy, bufferPool, CancellationToken.None);
    }

    /// <summary>
    ///     Copy streams asynchronously
    /// </summary>
    /// <param name="input"></param>
    /// <param name="output"></param>
    /// <param name="onCopy"></param>
    /// <param name="bufferPool"></param>
    /// <param name="cancellationToken"></param>
    internal static async ValueTask CopyToAsync(this Stream input, Stream output, Action<byte[], int, int>? onCopy,
        IBufferPool bufferPool, CancellationToken cancellationToken)
    {
        var buffer = bufferPool.GetBuffer();
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    // Read directly with the real cancellation token. Do not wrap with
                    // WithCancellation: that races the real read against a cancellation-triggered
                    // TaskCompletionSource and, the instant the token fires, returns 0 without ever
                    // awaiting the real read - abandoning it mid-flight rather than cancelling it. That
                    // read keeps running against this same `buffer` array in the background, so the
                    // `finally` below could return the buffer to the shared pool - and another relay
                    // could immediately reuse it - while the abandoned read was still writing into it,
                    // corrupting whichever connection borrowed it next. Awaiting the read directly lets
                    // it observe cancellation itself and actually stop before this method reuses its
                    // buffer. HttpStream.FillBufferAsync uses the same direct-await pattern.
                    var readVt = input.ReadAsync(buffer.AsMemory(), cancellationToken);
                    if (readVt.IsCompletedSuccessfully)
                        bytesRead = readVt.Result;
                    else
                        bytesRead = await readVt.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (bytesRead == 0) break;

                try
                {
                    var writeVt = output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    if (!writeVt.IsCompletedSuccessfully)
                        await writeVt.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                onCopy?.Invoke(buffer, 0, bytesRead);
            }
        }
        finally
        {
            bufferPool.ReturnBuffer(buffer);
        }
    }

    internal static async Task<T> WithCancellation<T>(this Task<T> task, CancellationToken cancellationToken)
        where T : struct
    {
        var tcs = new TaskCompletionSource<bool>();
        using (cancellationToken.Register(() => tcs.TrySetResult(true)))
        {
            if (task != await Task.WhenAny(task, tcs.Task)) return default;
        }

        return await task;
    }

    /// <summary>
    ///     Duplex copy with no tap callback and no <see cref="HttpStream"/> read-buffer on the steady path.
    ///     Buffered unread bytes are written first, then each direction is one <see cref="Stream.ReadAsync"/> and one
    ///     <see cref="Stream.WriteAsync"/> on the underlying transport. The buffer is at least 16 KiB.
    /// </summary>
    internal static ValueTask CopyToNoTapAsync(this Stream input, Stream output, CancellationToken cancellationToken) =>
        CopyToNoTapAsync(input, output, cancellationToken, bufferBytes: 16 * 1024);

    internal static async ValueTask CopyToNoTapAsync(this Stream input, Stream output, CancellationToken cancellationToken, int bufferBytes)
    {
        if (bufferBytes < 1)
            bufferBytes = 1;
        else if (bufferBytes > 65536)
            bufferBytes = 65536;

        Stream source = input;
        Stream destination = output;
        HttpStream? releasedDestination = null;
        if (destination is HttpStream httpDestination)
        {
            await httpDestination.FlushHeldHeadersAsync(cancellationToken).ConfigureAwait(false);
            destination = httpDestination.Transport;
            releasedDestination = httpDestination;
        }

        HttpStream? releasedSource = null;
        if (source is HttpStream httpSource)
        {
            var unread = httpSource.UnreadCount;
            if (unread > 0)
            {
                await destination.WriteAsync(httpSource.UnreadMemory.Slice(0, unread), cancellationToken).ConfigureAwait(false);
                httpSource.ConsumeUnread(unread);
            }

            source = httpSource.Transport;
            releasedSource = httpSource;
        }

        releasedDestination?.ReleaseIdleParseBuffer();
        releasedSource?.ReleaseIdleParseBuffer();

        var buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
        var window = buffer.Length < bufferBytes ? buffer.Length : bufferBytes;
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    var readVt = source.ReadAsync(buffer.AsMemory(0, window), cancellationToken);
                    bytesRead = readVt.IsCompletedSuccessfully
                        ? readVt.Result
                        : await readVt.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (bytesRead == 0)
                    break;

                try
                {
                    var writeVt = destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    if (!writeVt.IsCompletedSuccessfully)
                        await writeVt.ConfigureAwait(false);
                    if (RequiresExplicitFlush(destination))
                    {
                        var flushVt = destination.FlushAsync(cancellationToken);
                        if (!flushVt.IsCompletedSuccessfully)
                            await flushVt.ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    ///     A socket stream, a syscall transport, and <see cref="TlsStream"/> already push each write.
    ///     <see cref="TlsStream"/> seals records straight onto its transport and does not buffer them.
    ///     An extra <see cref="Stream.FlushAsync"/> only adds a round trip.
    ///     <see cref="HttpStream"/> is unwrapped to the transport it writes.
    /// </summary>
    internal static bool RequiresExplicitFlush(Stream stream)
    {
        if (stream is HttpStream http)
            stream = http.Transport;
        return stream is not NetworkStream and not ISyscallTransport and not TlsStream;
    }

    /// <summary>
    ///     Half-closes the send side of a transport so the peer observes EOF while this side can still
    ///     read. A raw tunnel has no message boundary to return to, so the end of one direction has to be
    ///     signalled with a FIN; dropping or deferring the socket instead leaves the peer's read waiting for
    ///     an end that never arrives. <see cref="HttpStream"/> is unwrapped to the transport it writes.
    /// </summary>
    internal static async ValueTask TryHalfCloseSendAsync(this Stream stream)
    {
        if (stream is HttpStream http)
            stream = http.Transport;

        try
        {
            if (stream is NetworkStream network)
            {
                network.Socket.Shutdown(SocketShutdown.Send);
                return;
            }

            if (stream is SslStream ssl)
            {
                await ssl.ShutdownAsync().ConfigureAwait(false);
                return;
            }

            if (stream is TlsStream managed)
            {
                await managed.ShutdownAsync().ConfigureAwait(false);
                return;
            }

            if (stream is LinuxEpollStream epoll)
            {
                epoll.ShutdownSend();
                return;
            }

            if (stream is LinuxIoUringStream uring)
            {
                uring.ShutdownSend();
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            // The peer already closed, or the stream was disposed by the other pump.
        }
    }
}