using System;

namespace Titanium.Web.Proxy.Http2;

internal class Http2FrameHeader
{
    public Http2FrameFlag Flags;
    public int Length;

    public int StreamId;

    public Http2FrameType Type;

    public void CopyToBuffer(byte[] buf) => CopyToBuffer(buf.AsSpan());

    public void CopyToBuffer(Span<byte> buf) => Write(buf, Length, Type, Flags, StreamId);

    /// <summary>Writes the 9-byte frame header into <paramref name="buf"/> without allocating a header object.</summary>
    internal static void Write(Span<byte> buf, int length, Http2FrameType type, Http2FrameFlag flags, int streamId)
    {
        buf[0] = (byte)((length >> 16) & 0xff);
        buf[1] = (byte)((length >> 8) & 0xff);
        buf[2] = (byte)(length & 0xff);
        buf[3] = (byte)type;
        buf[4] = (byte)flags;
        buf[5] = (byte)((streamId >> 24) & 0x7f);
        buf[6] = (byte)((streamId >> 16) & 0xff);
        buf[7] = (byte)((streamId >> 8) & 0xff);
        buf[8] = (byte)(streamId & 0xff);
    }
}