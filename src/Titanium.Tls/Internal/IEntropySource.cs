using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

internal interface IEntropySource
{
    void Fill(Span<byte> destination);
}

internal sealed class SystemEntropy : IEntropySource
{
    private const int BatchSize = 4096;
    private const int BatchThreshold = 256;

    [ThreadStatic]
    private static byte[]? t_buffer;

    [ThreadStatic]
    private static int t_offset;

    public void Fill(Span<byte> destination)
    {
        int length = destination.Length;
        if (length == 0)
        {
            return;
        }

        if (length > BatchThreshold)
        {
            RandomNumberGenerator.Fill(destination);
            return;
        }

        byte[]? buffer = t_buffer;
        int offset;
        if (buffer is null)
        {
            buffer = new byte[BatchSize];
            t_buffer = buffer;
            offset = BatchSize;
        }
        else
        {
            offset = t_offset;
        }

        if (BatchSize - offset < length)
        {
            RandomNumberGenerator.Fill(buffer);
            offset = 0;
        }

        buffer.AsSpan(offset, length).CopyTo(destination);
        CryptographicOperations.ZeroMemory(buffer.AsSpan(offset, length));
        t_offset = offset + length;
    }
}
