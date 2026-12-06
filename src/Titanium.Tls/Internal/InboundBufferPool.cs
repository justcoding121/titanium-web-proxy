using System;
using System.Collections.Generic;

namespace Titanium.Tls;

/// <summary>
///     Receive buffers for <see cref="TlsStream"/>. A socket keeps a reference to the last buffer a read
///     used, so a buffer allocated per connection stays reachable for as long as the socket lives even after
///     the stream lets go of it. Sharing a few exact-size buffers keeps that reference from costing
///     one record per idle connection. The buffers hold ciphertext and handshake plaintext that is not secret.
/// </summary>
internal static class InboundBufferPool
{
    internal const int BufferLength = TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext;

    private const int MaxPooled = 64;

    private static readonly Stack<byte[]> Free = new();
    private static readonly object Gate = new();

    internal static byte[] Rent()
    {
        lock (Gate)
        {
            if (Free.Count > 0)
            {
                return Free.Pop();
            }
        }

        return new byte[BufferLength];
    }

    internal static void Return(byte[] buffer)
    {
        if (buffer.Length != BufferLength)
        {
            return;
        }

        lock (Gate)
        {
            if (Free.Count < MaxPooled)
            {
                Free.Push(buffer);
            }
        }
    }
}
