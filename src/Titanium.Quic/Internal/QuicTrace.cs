#if QUIC_TRACE
using System.Diagnostics;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     A preallocated ring of timestamped events for the <c>quic-trace</c> benchmark probe. This file compiles only when the
///     <c>QuicTrace</c> build property is <c>true</c> (the <c>QUIC_TRACE</c> symbol), so a normal build has no ring, no call
///     site, and no branch. A record is one atomic increment and one struct store: nothing allocates and nothing waits.
/// </summary>
internal static class QuicTrace
{
    /// <summary>Slots in the ring. A transfer records about 150 events, so the ring holds several thousand transfers.</summary>
    internal const int Capacity = 1 << 20;

    private const int Mask = Capacity - 1;

    private static readonly Event[] Ring = new Event[Capacity];

    private static int _next;

    /// <summary>Gets or sets whether events are recorded. A probe turns this on after its warm-up.</summary>
    internal static volatile bool Enabled;

    /// <summary>Records one event. <paramref name="tag"/> is the local UDP port of the endpoint that saw it.</summary>
    internal static void Record(TraceKind kind, int tag, int value)
    {
        if (!Enabled)
        {
            return;
        }

        int slot = (Interlocked.Increment(ref _next) - 1) & Mask;
        ref Event entry = ref Ring[slot];
        entry.Timestamp = Stopwatch.GetTimestamp();
        entry.Kind = kind;
        entry.Tag = tag;
        entry.Value = value;
    }

    /// <summary>Forgets every recorded event.</summary>
    internal static void Reset()
    {
        Volatile.Write(ref _next, 0);
    }

    /// <summary>Gets how many events were recorded since <see cref="Reset"/>, capped at the ring size.</summary>
    internal static int Count => System.Math.Min(Volatile.Read(ref _next), Capacity);

    /// <summary>Gets true when more events were recorded than the ring holds, so the oldest were overwritten.</summary>
    internal static bool Overflowed => Volatile.Read(ref _next) > Capacity;

    /// <summary>Copies the recorded events into <paramref name="destination"/> and returns how many. Call it with the data path idle.</summary>
    internal static int CopyTo(Event[] destination)
    {
        int count = Count;
        System.Array.Copy(Ring, destination, count);
        return count;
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
