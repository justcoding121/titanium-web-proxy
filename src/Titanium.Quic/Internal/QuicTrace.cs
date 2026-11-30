#if QUIC_TRACE
using System;
using System.Diagnostics;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     A preallocated ring of timestamped events for the <c>quic-trace</c> benchmark probe. This file compiles only when the
///     <c>QuicTrace</c> build property is <c>true</c> (the <c>QUIC_TRACE</c> symbol), so a normal build has no ring, no call
///     site, and no branch. A record is one increment of a counter that belongs to the calling thread's stripe and one struct
///     store: nothing allocates and nothing waits. The ring is striped by thread so that the recording does not make the
///     threads it times share a cache line.
/// </summary>
internal static class QuicTrace
{
    private const int Stripes = 16;

    private const int StripeCapacity = 1 << 17;

    // One counter per cache line (16 ints is 64 bytes) so two stripes never share a line.
    private const int CounterStride = 16;

    private static readonly Event[][] Rings = CreateRings();

    private static readonly int[] Next = new int[Stripes * CounterStride];

    /// <summary>Slots in all the stripes together. A transfer records about 110 events.</summary>
    internal const int Capacity = Stripes * StripeCapacity;

    /// <summary>Gets or sets whether events are recorded. A probe turns this on after its warm-up.</summary>
    internal static volatile bool Enabled;

    /// <summary>Records one event. <paramref name="tag"/> is the local UDP port of the endpoint that saw it.</summary>
    internal static void Record(TraceKind kind, int tag, int value)
    {
        if (!Enabled)
        {
            return;
        }

        int stripe = Environment.CurrentManagedThreadId & (Stripes - 1);
        int slot = (Interlocked.Increment(ref Next[stripe * CounterStride]) - 1) & (StripeCapacity - 1);
        ref Event entry = ref Rings[stripe][slot];
        entry.Timestamp = Stopwatch.GetTimestamp();
        entry.Kind = kind;
        entry.Tag = tag;
        entry.Value = value;
    }

    /// <summary>Forgets every recorded event.</summary>
    internal static void Reset()
    {
        for (int i = 0; i < Stripes; i++)
        {
            Volatile.Write(ref Next[i * CounterStride], 0);
        }
    }

    /// <summary>Gets true when a stripe recorded more events than it holds, so its oldest were overwritten.</summary>
    internal static bool Overflowed
    {
        get
        {
            for (int i = 0; i < Stripes; i++)
            {
                if (Volatile.Read(ref Next[i * CounterStride]) > StripeCapacity)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Copies the recorded events into <paramref name="destination"/>, which holds <see cref="Capacity"/> events, and returns how many. Call it with the data path idle.</summary>
    internal static int CopyTo(Event[] destination)
    {
        int total = 0;
        for (int i = 0; i < Stripes; i++)
        {
            int count = Math.Min(Volatile.Read(ref Next[i * CounterStride]), StripeCapacity);
            Array.Copy(Rings[i], 0, destination, total, count);
            total += count;
        }

        return total;
    }

    private static Event[][] CreateRings()
    {
        var rings = new Event[Stripes][];
        for (int i = 0; i < Stripes; i++)
        {
            rings[i] = new Event[StripeCapacity];
        }

        return rings;
    }

    internal enum TraceKind
    {
        None = 0,
        TransferBegin,
        TransferEnd,
        WriteBegin,
        WriteStaged,
        WriteEnd,
        ReadEnter,
        ReadWait,
        ReadResume,
        ReadReturn,
        Notify,
        SendBegin,
        SendEnd,
        RecvWake,
        RecvPassEnd,
        RecvBatchBegin,
        RecvBatchEnd,
    }

    internal struct Event
    {
        internal long Timestamp;

        internal TraceKind Kind;

        internal int Tag;

        internal int Value;
    }
}
#endif
