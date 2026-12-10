using System;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Helpers for a DATA frame whose payload already occupies a rented buffer at
///     <see cref="Http2FrameIntake.FrameHeaderPrefix"/>. The full-window relay stamps the 9-byte
///     header in front of that payload and enqueues the same array.
/// </summary>
internal static class Http2DataFrame
{
    internal static void WriteHeader(byte[] destination, int payloadLength, bool endStream, int streamId)
    {
        new Http2FrameHeader
        {
            Length = payloadLength,
            Type = Http2FrameType.Data,
            Flags = endStream ? Http2FrameFlag.EndStream : 0,
            StreamId = streamId
        }.CopyToBuffer(destination);
    }

    /// <summary>
    ///     Strips the PADDED length octet and trailing padding in place. Payload bytes stay at
    ///     <paramref name="payloadOffset"/> so the frame header can be written immediately in front
    ///     of them. Returns false when the frame is not a legal padded DATA frame.
    /// </summary>
    internal static bool TryUnpad(byte[] buffer, int payloadOffset, int wireLength, out int forwardLength,
        out bool frameSizeError)
    {
        forwardLength = wireLength;
        // RFC 9113 §6.1: the pad-length octet is required. A zero-length padded frame is FRAME_SIZE_ERROR.
        frameSizeError = wireLength == 0;
        if (wireLength == 0)
            return false;

        var pad = buffer[payloadOffset];
        if (pad >= wireLength)
            return false;

        forwardLength = wireLength - 1 - pad;
        if (forwardLength > 0)
            Buffer.BlockCopy(buffer, payloadOffset + 1, buffer, payloadOffset, forwardLength);
        return true;
    }
}
