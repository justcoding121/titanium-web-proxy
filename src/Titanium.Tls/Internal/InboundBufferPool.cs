using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Titanium.Tls;

/// <summary>
///     Receive and encrypt buffers for <see cref="TlsStream"/>. One exact-size slab
///     (<see cref="BufferLength"/> bytes) is shared by ciphertext reads and record encryption so a
///     stream does not keep a rounded 32 KiB array for its whole life. The free list is a
///     <see cref="ConcurrentStack{T}"/> plus a thread-local slot, so returning a buffer between
///     writes does not take a lock. Callers only consume the prefix they read or wrote.
/// </summary>
internal static class InboundBufferPool
{
    internal const int BufferLength = TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext;

    internal const int MaxPooled = 256;

    [ThreadStatic]
    private static byte[]? ThreadBuffer;

    private static readonly ConcurrentStack<byte[]> Free = new();

    private static int pooled;

    internal static byte[] Rent()
    {
        byte[]? local = ThreadBuffer;
        if (local is not null)
        {
            ThreadBuffer = null;
            return local;
        }

        if (Free.TryPop(out byte[]? rented))
        {
            Interlocked.Decrement(ref pooled);
            return rented;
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

        int observed = Volatile.Read(ref pooled);
        while (observed < MaxPooled)
        {
            if (Interlocked.CompareExchange(ref pooled, observed + 1, observed) == observed)
            {
                Free.Push(buffer);
                return;
            }

            observed = Volatile.Read(ref pooled);
        }
    }
}
