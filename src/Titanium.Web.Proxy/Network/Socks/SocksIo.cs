using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>
///     Framing primitives shared by the downstream SOCKS listener and the upstream SOCKS client.
///     Every helper reports a peer EOF as a boolean rather than throwing, so a caller can distinguish
///     "the client left" from a protocol error.
/// </summary>
internal static class SocksIo
{
    /// <summary>Reads exactly <paramref name="count" /> bytes, or returns <see langword="false" /> on EOF.</summary>
    internal static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < count)
        {
            var chunk = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), cancellationToken)
                .ConfigureAwait(false);
            if (chunk == 0) return false;
            read += chunk;
        }

        return true;
    }

    /// <summary>Reads a single octet, or returns <see langword="null" /> on EOF.</summary>
    internal static async Task<byte?> ReadByteAsync(Stream stream, CancellationToken cancellationToken)
    {
        var one = ArrayPool<byte>.Shared.Rent(1);
        try
        {
            return await ReadExactAsync(stream, one, 0, 1, cancellationToken).ConfigureAwait(false) ? one[0] : (byte?)null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(one);
        }
    }

    /// <summary>
    ///     Reads a NUL-terminated field. A field longer than <paramref name="cap" /> is still drained to its
    ///     terminator so the stream stays framed, but the call reports <see langword="false" /> so the caller
    ///     can reject the request instead of accepting a truncated identity.
    /// </summary>
    internal static async Task<(bool Ok, string Value)> ReadNullTerminatedAsync(Stream stream, int cap,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(cap);
        try
        {
            var length = 0;
            var overflowed = false;
            while (true)
            {
                var next = await ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
                if (next is null) return (false, string.Empty);
                if (next == 0) break;

                if (length >= cap)
                {
                    overflowed = true;
                    continue;
                }

                buffer[length++] = next.Value;
            }

            return overflowed ? (false, string.Empty) : (true, Encoding.ASCII.GetString(buffer, 0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
