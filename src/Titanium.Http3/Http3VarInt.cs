using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Http3;

/// <summary>
///     QUIC / HTTP/3 variable-length integer encoder/decoder (RFC 9000 §16).
///     <para>
///         Format: the two most significant bits of the first byte encode the length:
///         <c>00</c> = 1 byte (6-bit value), <c>01</c> = 2 bytes (14-bit value),
///         <c>10</c> = 4 bytes (30-bit value), <c>11</c> = 8 bytes (62-bit value).
///     </para>
/// </summary>
public static class Http3VarInt
{
    /// <summary>Largest value that fits in one byte.</summary>
    public const ulong Max1ByteValue = (1UL << 6) - 1;

    /// <summary>Largest value that fits in two bytes.</summary>
    public const ulong Max2ByteValue = (1UL << 14) - 1;

    /// <summary>Largest value that fits in four bytes.</summary>
    public const ulong Max4ByteValue = (1UL << 30) - 1;

    /// <summary>Largest value that fits in eight bytes.</summary>
    public const ulong Max8ByteValue = (1UL << 62) - 1;

    /// <summary>
    ///     Returns the number of bytes required to encode <paramref name="value" />.
    /// </summary>
    public static int GetByteCount(ulong value)
    {
        if (value <= Max1ByteValue) return 1;
        if (value <= Max2ByteValue) return 2;
        if (value <= Max4ByteValue) return 4;
        if (value <= Max8ByteValue) return 8;
        throw new ArgumentOutOfRangeException(nameof(value), value, "Value exceeds 62-bit QUIC VarInt maximum.");
    }

    /// <summary>Writes a variable-length integer into a span. Returns the number of bytes written.</summary>
    public static int Write(Span<byte> destination, ulong value)
    {
        if (value <= Max1ByteValue)
        {
            destination[0] = (byte)value; // prefix 00
            return 1;
        }
        if (value <= Max2ByteValue)
        {
            destination[0] = (byte)(0x40 | (value >> 8));
            destination[1] = (byte)value;
            return 2;
        }
        if (value <= Max4ByteValue)
        {
            destination[0] = (byte)(0x80 | (value >> 24));
            destination[1] = (byte)(value >> 16);
            destination[2] = (byte)(value >> 8);
            destination[3] = (byte)value;
            return 4;
        }
        if (value <= Max8ByteValue)
        {
            destination[0] = (byte)(0xC0 | (value >> 56));
            destination[1] = (byte)(value >> 48);
            destination[2] = (byte)(value >> 40);
            destination[3] = (byte)(value >> 32);
            destination[4] = (byte)(value >> 24);
            destination[5] = (byte)(value >> 16);
            destination[6] = (byte)(value >> 8);
            destination[7] = (byte)value;
            return 8;
        }
        throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>
    ///     Attempts to read a variable-length integer from <paramref name="source" />.
    ///     Returns <see langword="false" /> if there are not enough bytes.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> source, out ulong value, out int bytesConsumed)
    {
        if (source.IsEmpty)
        {
            value = 0;
            bytesConsumed = 0;
            return false;
        }

        var prefix = (source[0] & 0xC0) >> 6;
        switch (prefix)
        {
            case 0:
                value = (ulong)(source[0] & 0x3F);
                bytesConsumed = 1;
                return true;
            case 1:
                if (source.Length < 2) break;
                value = ((ulong)(source[0] & 0x3F) << 8) | source[1];
                bytesConsumed = 2;
                return true;
            case 2:
                if (source.Length < 4) break;
                value = ((ulong)(source[0] & 0x3F) << 24)
                      | ((ulong)source[1] << 16)
                      | ((ulong)source[2] << 8)
                      | source[3];
                bytesConsumed = 4;
                return true;
            case 3:
                if (source.Length < 8) break;
                value = ((ulong)(source[0] & 0x3F) << 56)
                      | ((ulong)source[1] << 48)
                      | ((ulong)source[2] << 40)
                      | ((ulong)source[3] << 32)
                      | ((ulong)source[4] << 24)
                      | ((ulong)source[5] << 16)
                      | ((ulong)source[6] << 8)
                      | source[7];
                bytesConsumed = 8;
                return true;
        }

        value = 0;
        bytesConsumed = 0;
        return false;
    }

    /// <summary>
    ///     Reads a variable-length integer from a <see cref="Stream" /> (including a QUIC stream).
    ///     Returns <see langword="null" /> when the stream ends before a complete integer arrives.
    /// </summary>
    public static ValueTask<ulong?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        // RFC 9000 VarInts are at most 8 bytes. One small buffer replaces the previous
        // per-call <c>new byte[1]</c> + <c>new byte[1+remaining]</c> pair (two VarInts per H3 frame).
        var buf = ArrayPool<byte>.Shared.Rent(8);
        return ReadAsync(stream, buf, returnBuffer: true, cancellationToken);
    }

    /// <summary>
    ///     Reads a variable-length integer using a caller-supplied buffer of at least eight bytes, so a frame header
    ///     costs no rent at all. The buffer is used across the awaits that complete the integer, so the caller must own it
    ///     for the whole call and return it itself.
    /// </summary>
    internal static ValueTask<ulong?> ReadAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken) =>
        ReadAsync(stream, buffer, returnBuffer: false, cancellationToken);

    private static ValueTask<ulong?> ReadAsync(Stream stream, byte[] buf, bool returnBuffer, CancellationToken cancellationToken)
    {
        var firstVt = ReadExactAsync(stream, buf.AsMemory(0, 1), cancellationToken);
        if (!firstVt.IsCompletedSuccessfully)
            return ReadAsyncSlow(stream, buf, firstVt, firstDone: false, remainingHint: -1, returnBuffer, cancellationToken);

        if (!firstVt.Result)
        {
            if (returnBuffer)
                ArrayPool<byte>.Shared.Return(buf);
            return new ValueTask<ulong?>((ulong?)null);
        }

        var prefix = (buf[0] & 0xC0) >> 6;
        int remaining = prefix switch
        {
            0 => 0,
            1 => 1,
            2 => 3,
            _ => 7
        };

        if (remaining == 0)
        {
            TryRead(buf.AsSpan(0, 1), out var value, out _);
            if (returnBuffer)
                ArrayPool<byte>.Shared.Return(buf);
            return new ValueTask<ulong?>(value);
        }

        var restVt = ReadExactAsync(stream, buf.AsMemory(1, remaining), cancellationToken);
        if (!restVt.IsCompletedSuccessfully)
            return ReadAsyncSlow(stream, buf, restVt, firstDone: true, remaining, returnBuffer, cancellationToken);

        if (!restVt.Result)
        {
            if (returnBuffer)
                ArrayPool<byte>.Shared.Return(buf);
            return new ValueTask<ulong?>((ulong?)null);
        }

        TryRead(buf.AsSpan(0, 1 + remaining), out var full, out _);
        if (returnBuffer)
            ArrayPool<byte>.Shared.Return(buf);
        return new ValueTask<ulong?>(full);
    }

    private static async ValueTask<ulong?> ReadAsyncSlow(
        Stream stream,
        byte[] buf,
        ValueTask<bool> pending,
        bool firstDone,
        int remainingHint,
        bool returnBuffer,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await pending.ConfigureAwait(false))
                return null;

            int remaining;
            if (!firstDone)
            {
                var prefix = (buf[0] & 0xC0) >> 6;
                remaining = prefix switch
                {
                    0 => 0,
                    1 => 1,
                    2 => 3,
                    _ => 7
                };
            }
            else
            {
                remaining = remainingHint;
            }

            if (!firstDone && remaining > 0
                && !await ReadExactAsync(stream, buf.AsMemory(1, remaining), cancellationToken)
                    .ConfigureAwait(false))
                return null;

            TryRead(buf.AsSpan(0, 1 + remaining), out var value, out _);
            return value;
        }
        finally
        {
            if (returnBuffer)
                ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static ValueTask<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length == 0)
            return new ValueTask<bool>(true);

        var readVt = stream.ReadAsync(buffer, ct);
        if (!readVt.IsCompletedSuccessfully)
            return ReadExactSlowAsync(stream, buffer, readVt, ct);

        var read = readVt.Result;
        if (read == 0)
            return new ValueTask<bool>(false);
        if (read == buffer.Length)
            return new ValueTask<bool>(true);

        return ReadExactContinueAsync(stream, buffer.Slice(read), ct);
    }

    private static async ValueTask<bool> ReadExactSlowAsync(
        Stream stream, Memory<byte> buffer, ValueTask<int> firstRead, CancellationToken ct)
    {
        var read = await firstRead.ConfigureAwait(false);
        if (read == 0) return false;
        if (read == buffer.Length) return true;
        return await ReadExactContinueAsync(stream, buffer.Slice(read), ct).ConfigureAwait(false);
    }

    private static async ValueTask<bool> ReadExactContinueAsync(
        Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.Slice(offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }

        return true;
    }
}
