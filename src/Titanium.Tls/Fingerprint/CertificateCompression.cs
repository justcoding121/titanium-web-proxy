using System;
using System.Buffers;
using System.IO.Compression;

namespace Titanium.Tls;

/// <summary>RFC 8879 certificate decompression. Brotli is algorithm 2.</summary>
internal static class CertificateCompression
{
    internal const ushort Brotli = 2;

    /// <summary>
    /// Decompresses a <c>CompressedCertificate</c> payload into the <c>Certificate</c> body it replaces.
    /// A failure is reported as <c>bad_certificate</c>, which RFC 8879 section 4 requires for a payload that
    /// cannot be decompressed or whose length disagrees with <c>uncompressed_length</c>.
    /// </summary>
    internal static bool TryDecompress(
        ushort algorithm,
        ReadOnlySpan<byte> compressed,
        int uncompressedLength,
        int maxOutput,
        Span<byte> destination,
        out int written,
        out HandshakeAlert alert)
    {
        written = 0;
        alert = HandshakeAlert.BadCertificate;
        if (!IsWithinBounds(algorithm, compressed, uncompressedLength, maxOutput, destination.Length))
        {
            return false;
        }

        if (!TryBrotli(compressed, uncompressedLength, destination, out written))
        {
            return false;
        }

        alert = default;
        return true;
    }

    /// <summary>
    /// The size and algorithm checks that do not need the decompressor. A caller that allocates the
    /// destination first uses this to refuse an oversized or a zero-length claim before it allocates.
    /// </summary>
    internal static bool IsWithinBounds(ushort algorithm, ReadOnlySpan<byte> compressed, int uncompressedLength, int maxOutput)
        => algorithm == Brotli
            && !compressed.IsEmpty
            && uncompressedLength > 0
            && uncompressedLength <= maxOutput;

    private static bool IsWithinBounds(ushort algorithm, ReadOnlySpan<byte> compressed, int uncompressedLength, int maxOutput, int destinationLength)
        => IsWithinBounds(algorithm, compressed, uncompressedLength, maxOutput) && destinationLength >= uncompressedLength;

    private static bool TryBrotli(ReadOnlySpan<byte> compressed, int uncompressedLength, Span<byte> destination, out int written)
    {
        written = 0;
        var decoder = new BrotliDecoder();
        try
        {
            OperationStatus status = decoder.Decompress(compressed, destination[..uncompressedLength], out int consumed, out written);
            if (status == OperationStatus.Done && written == uncompressedLength && consumed == compressed.Length)
            {
                return true;
            }
        }
        finally
        {
            decoder.Dispose();
        }

        // A partial write would leave certificate bytes in the caller's buffer, so the count is cleared.
        written = 0;
        return false;
    }
}
