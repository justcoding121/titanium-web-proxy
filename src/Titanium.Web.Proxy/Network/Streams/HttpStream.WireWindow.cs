using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Helpers;

internal partial class HttpStream
{
    /// <summary>The transport underneath this parser buffer.</summary>
    internal Stream Transport => BaseStream;

    internal int UnreadCount => Available;

    internal bool HasFillRoom => !IsClosed && streamBuffer.Length > Available;

    internal ReadOnlySpan<byte> UnreadSpan => new(streamBuffer, bufferPos, Available);

    internal ReadOnlyMemory<byte> UnreadMemory => streamBuffer.AsMemory(bufferPos, Available);

    /// <summary>
    ///     Moves unread bytes to index 0 so a transport read can append.
    ///     Returns false when the buffer has no free space.
    /// </summary>
    internal bool TryPrepareFill(out Memory<byte> destination)
    {
        destination = default;
        if (IsClosed || streamBuffer.Length == 0)
            return false;

        if (Available > 0 && bufferPos > 0)
        {
            Buffer.BlockCopy(streamBuffer, bufferPos, streamBuffer, 0, Available);
            bufferPos = 0;
        }
        else if (Available == 0)
        {
            bufferPos = 0;
        }

        var room = streamBuffer.Length - Available;
        if (room <= 0)
            return false;

        destination = streamBuffer.AsMemory(Available, room);
        return true;
    }

    internal void CommitDirectFill(int count)
    {
        if (count <= 0)
            return;

        OnDataRead(streamBuffer, Available, count);
        Available += count;
    }

    /// <summary>
    /// Returns the HTTP parse buffer once a raw tunnel no longer reads through it.
    /// A buffer that still holds unread bytes stays rented.
    /// </summary>
    internal bool ReleaseIdleParseBuffer()
    {
        if (!ownsStreamBuffer || streamBuffer.Length == 0 || Available != 0)
            return false;

        if (Interlocked.Exchange(ref _parseBufferReleased, 1) != 0)
            return false;

        byte[] buffer = streamBuffer;
        streamBuffer = Array.Empty<byte>();
        bufferPos = 0;
        bufferPool.ReturnBuffer(buffer);
        return true;
    }

    internal void ConsumeUnread(int count)
    {
        if (count <= 0)
            return;

        if (count > Available)
            count = Available;

        bufferPos += count;
        Available -= count;
        if (Available == 0)
            bufferPos = 0;
    }

    /// <summary>Slides pipelined unread bytes to the start of the buffer.</summary>
    internal void ShiftUnreadToStart()
    {
        if (Available <= 0)
        {
            Available = 0;
            bufferPos = 0;
            return;
        }

        if (bufferPos == 0)
            return;

        Buffer.BlockCopy(streamBuffer, bufferPos, streamBuffer, 0, Available);
        bufferPos = 0;
    }

    internal void MarkTransportClosed()
    {
        IsClosed = true;
        closedWrite = true;
    }

    internal void MarkWriteClosed() => closedWrite = true;

    internal ValueTask FlushHeldHeadersAsync(CancellationToken cancellationToken)
    {
        if (pendingHeaders == null)
            return default;

        return FlushPendingHeadersAsync(cancellationToken);
    }
}
