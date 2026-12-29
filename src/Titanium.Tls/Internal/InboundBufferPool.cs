using System;
using System.Threading;

namespace Titanium.Tls;

/// <summary>
///     Receive and encrypt buffers for <see cref="TlsStream"/>. One exact-size slab
///     (<see cref="BufferLength"/> bytes) is shared by ciphertext reads and record encryption so a
///     stream does not keep a rounded 32 KiB array for its whole life. The free list is a
///     thread-local slot plus a fixed array stack, so a return does not allocate a node.
///     Callers only consume the prefix they read or wrote.
/// </summary>
internal static class InboundBufferPool
{
    internal const int BufferLength = TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext;

    internal const int MaxPooled = 512;

    [ThreadStatic]
    private static byte[]? ThreadBuffer;

    private static readonly byte[]?[] Free = new byte[]?[MaxPooled];

    private static readonly Lock Gate = new();

    private static int count;

    internal static byte[] Rent()
    {
        byte[]? local = ThreadBuffer;
        if (local is not null)
        {
            ThreadBuffer = null;
            return local;
        }

        lock (Gate)
        {
            if (count > 0)
            {
                int index = --count;
                byte[] rented = Free[index]!;
                Free[index] = null;
                return rented;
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

        if (ThreadBuffer is null)
        {
            ThreadBuffer = buffer;
            return;
        }

        lock (Gate)
        {
            if (count >= MaxPooled)
            {
                return;
            }

            Free[count++] = buffer;
        }
    }
}
