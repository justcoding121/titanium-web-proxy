namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Single-frame HEADERS that can be forwarded unchanged: no padding, no priority, END_HEADERS set,
///     and the payload fits the peer's max frame size. The payload is read straight into a rented
///     buffer at offset 9 and that same buffer is enqueued.
/// </summary>
internal static class Http2UnchangedHeaderFrame
{
    internal static bool IsEligible(Http2FrameType type, Http2FrameFlag flags, int payloadLength, int maxFrameSize,
        bool schemeOverride, bool headerBlockOpen)
    {
        if (type != Http2FrameType.Headers || headerBlockOpen || schemeOverride || payloadLength < 0)
            return false;
        if ((flags & (Http2FrameFlag.Padded | Http2FrameFlag.Priority)) != 0)
            return false;
        if ((flags & Http2FrameFlag.EndHeaders) == 0)
            return false;
        if (maxFrameSize <= 0)
            maxFrameSize = 16384;
        return payloadLength <= maxFrameSize;
    }

    internal static void Stamp(byte[] destination, int payloadLength, Http2FrameFlag flags, int streamId)
    {
        new Http2FrameHeader
        {
            Length = payloadLength,
            Type = Http2FrameType.Headers,
            Flags = flags & (Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream),
            StreamId = streamId
        }.CopyToBuffer(destination);
    }
}
