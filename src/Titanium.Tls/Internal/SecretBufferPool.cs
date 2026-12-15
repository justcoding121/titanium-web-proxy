using System;
using System.Security.Cryptography;
using System.Threading;

namespace Titanium.Tls;

/// <summary>
/// Fixed 48-byte slabs for TLS secrets. A returned slab is wiped.
/// </summary>
/// <remarks>
///     A handshake rents and returns one slab per secret, so the free list is on the hot path. It keeps one
///     slab per thread and a bounded shared stack behind that, the same shape as
///     <see cref="InboundBufferPool"/>: an uncontended rent or return touches no lock at all, which is what a
///     burst of concurrent handshakes needs from a structure this small.
///     <para>
///         A slab is an ordinary heap array rather than a pinned one. These secrets are short lived: the pool
///         hands the same forty-eight bytes back and forth for the life of the process, so pinning them would
///         park a growing set of objects on the pinned object heap for no benefit — nothing here needs a
///         stable address.
///     </para>
/// </remarks>
internal static class SecretBufferPool
{
    internal const int SlabLength = 48;

    /// <summary>Slabs the shared stack keeps. Beyond this a return drops the slab to the collector.</summary>
    internal const int MaxPooled = 256;

    [ThreadStatic]
    private static byte[]? ThreadSlab;

    private static readonly byte[]?[] Free = new byte[]?[MaxPooled];
    private static readonly Lock Gate = new();
    private static int _count;

    internal static byte[] Rent()
    {
        byte[]? local = ThreadSlab;
        if (local is not null)
        {
            ThreadSlab = null;
            return local;
        }

        lock (Gate)
        {
            if (_count > 0)
            {
                int index = --_count;
                byte[] rented = Free[index]!;
                Free[index] = null;
                return rented;
            }
        }

        // A plain heap array, not GC.AllocateArray(pinned: true): these secrets are short lived and never
        // need a stable address, so pinning them would only grow the pinned object heap.
        return new byte[SlabLength];
    }

    internal static void Return(byte[] slab)
    {
        CryptographicOperations.ZeroMemory(slab);
        if (slab.Length != SlabLength)
        {
            return;
        }

        if (ThreadSlab is null)
        {
            ThreadSlab = slab;
            return;
        }

        lock (Gate)
        {
            if (_count >= MaxPooled)
            {
                return;
            }

            Free[_count++] = slab;
        }
    }

    /// <summary>Slabs the shared stack currently holds. A test reads it to see a return land in the pool.</summary>
    internal static int PooledCount
    {
        get
        {
            lock (Gate)
            {
                return _count;
            }
        }
    }

    /// <summary>Drops every reusable slab, for a test that needs a rent to miss the pool.</summary>
    internal static void Clear()
    {
        ThreadSlab = null;
        lock (Gate)
        {
            while (_count > 0)
            {
                Free[--_count] = null;
            }
        }
    }
}
