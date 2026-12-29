using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     Counters for the datagram path, read by the benchmark probe. They are off unless a probe turns them on, so the
///     data path pays one load and one branch for each site and nothing else.
/// </summary>
internal static class QuicPathCounters
{
    private static long _listenerDatagrams;

    private static long _listenerWakes;

    private static long _clientDatagrams;

    private static long _clientWakes;

    private static long _ackOnlyDatagrams;

    private static long _readerNotifies;

    private static long _readerResumes;

    private static long _readerInline;

    private static long _sendCalls;

    private static long _sentDatagrams;

    // PROBE-ONLY. Not a shipping metric. Seal and open counts, and the ticks spent inside the AEAD call, for the benchmark probe.
    private static long _aeadSeals;

    private static long _aeadOpens;

    private static long _aeadSealBytes;

    private static long _aeadOpenBytes;

    private static long _aeadTicks;

    // PROBE-ONLY. Successful non-blocking ReceiveFrom reads, and the drains that stopped because the socket would block.
    private static long _receiveFromReads;

    private static long _receiveFromStops;

    // PROBE-ONLY. Hops that become thread-pool items on the steady transfer: a short-header drain start, a send that
    // did not finish in the caller, a receive posted because nothing was already queued, and an actor turn.
    private static long _queueSchedules;

    private static long _sendAsyncHops;

    private static long _recvAsyncHops;

    private static long _actorSchedules;

    /// <summary>Gets or sets whether the counters count. A probe sets this before it opens a connection.</summary>
    internal static bool Enabled { get; set; }

    /// <summary>Counts datagrams the listener handled in one pass of its receive loop.</summary>
    internal static void ListenerPass(int datagrams)
    {
        Interlocked.Increment(ref _listenerWakes);
        Interlocked.Add(ref _listenerDatagrams, datagrams);
    }

    /// <summary>Counts datagrams the listener took in the same pass without waiting again.</summary>
    internal static void ListenerDrained(int datagrams) => Interlocked.Add(ref _listenerDatagrams, datagrams);

    /// <summary>Counts datagrams a client connection handled in one pass of its receive loop.</summary>
    internal static void ClientPass(int datagrams)
    {
        Interlocked.Increment(ref _clientWakes);
        Interlocked.Add(ref _clientDatagrams, datagrams);
    }

    internal static void AckOnly() => Interlocked.Increment(ref _ackOnlyDatagrams);

    internal static void ReaderNotify() => Interlocked.Increment(ref _readerNotifies);

    internal static void ReaderResume() => Interlocked.Increment(ref _readerResumes);

    internal static void ReaderInline() => Interlocked.Increment(ref _readerInline);

    internal static void Send(int datagrams)
    {
        Interlocked.Increment(ref _sendCalls);
        Interlocked.Add(ref _sentDatagrams, datagrams);
    }

    internal static void QueueSchedule() => Interlocked.Increment(ref _queueSchedules);

    internal static void SendAsyncHop() => Interlocked.Increment(ref _sendAsyncHops);

    internal static void RecvAsyncHop() => Interlocked.Increment(ref _recvAsyncHops);

    internal static void ActorSchedule() => Interlocked.Increment(ref _actorSchedules);

    /// <summary>PROBE-ONLY. Counts non-blocking <c>ReceiveFrom</c> reads and the drains that stopped on <c>WouldBlock</c>.</summary>
    internal static void ReceiveFrom(int reads, int stops)
    {
        if (reads != 0)
        {
            Interlocked.Add(ref _receiveFromReads, reads);
        }

        if (stops != 0)
        {
            Interlocked.Add(ref _receiveFromStops, stops);
        }
    }

    /// <summary>
    /// PROBE-ONLY, not a shipping metric. Counts one AEAD seal and the ticks the cipher call took. Off unless <see cref="Enabled"/> is set, which only the probe does.
    /// </summary>
    internal static void AeadSeal(long ticks, int bytes)
    {
        Interlocked.Increment(ref _aeadSeals);
        Interlocked.Add(ref _aeadSealBytes, bytes);
        Interlocked.Add(ref _aeadTicks, ticks);
    }

    /// <summary>
    /// PROBE-ONLY, not a shipping metric. Counts one AEAD open and the ticks the cipher call took. Off unless <see cref="Enabled"/> is set, which only the probe does.
    /// </summary>
    internal static void AeadOpen(long ticks, int bytes)
    {
        Interlocked.Increment(ref _aeadOpens);
        Interlocked.Add(ref _aeadOpenBytes, bytes);
        Interlocked.Add(ref _aeadTicks, ticks);
    }

    internal static Snapshot Read() => new(
        Interlocked.Read(ref _listenerDatagrams),
        Interlocked.Read(ref _listenerWakes),
        Interlocked.Read(ref _clientDatagrams),
        Interlocked.Read(ref _clientWakes),
        Interlocked.Read(ref _ackOnlyDatagrams),
        Interlocked.Read(ref _readerNotifies),
        Interlocked.Read(ref _readerResumes),
        Interlocked.Read(ref _readerInline),
        Interlocked.Read(ref _sendCalls),
        Interlocked.Read(ref _sentDatagrams),
        Interlocked.Read(ref _aeadSeals),
        Interlocked.Read(ref _aeadOpens),
        Interlocked.Read(ref _aeadSealBytes),
        Interlocked.Read(ref _aeadOpenBytes),
        Interlocked.Read(ref _aeadTicks),
        Interlocked.Read(ref _receiveFromReads),
        Interlocked.Read(ref _receiveFromStops),
        Interlocked.Read(ref _queueSchedules),
        Interlocked.Read(ref _sendAsyncHops),
        Interlocked.Read(ref _recvAsyncHops),
        Interlocked.Read(ref _actorSchedules));

    internal readonly record struct Snapshot(
        long ListenerDatagrams,
        long ListenerWakes,
        long ClientDatagrams,
        long ClientWakes,
        long AckOnlyDatagrams,
        long ReaderNotifies,
        long ReaderResumes,
        long ReaderInlineCount,
        long SendCalls,
        long SentDatagrams,
        long AeadSeals,
        long AeadOpens,
        long AeadSealBytes,
        long AeadOpenBytes,
        long AeadTicks,
        long ReceiveFromReads,
        long ReceiveFromStops,
        long QueueSchedules,
        long SendAsyncHops,
        long RecvAsyncHops,
        long ActorSchedules)
    {
        internal Snapshot Since(Snapshot earlier) => new(
            ListenerDatagrams - earlier.ListenerDatagrams,
            ListenerWakes - earlier.ListenerWakes,
            ClientDatagrams - earlier.ClientDatagrams,
            ClientWakes - earlier.ClientWakes,
            AckOnlyDatagrams - earlier.AckOnlyDatagrams,
            ReaderNotifies - earlier.ReaderNotifies,
            ReaderResumes - earlier.ReaderResumes,
            ReaderInlineCount - earlier.ReaderInlineCount,
            SendCalls - earlier.SendCalls,
            SentDatagrams - earlier.SentDatagrams,
            AeadSeals - earlier.AeadSeals,
            AeadOpens - earlier.AeadOpens,
            AeadSealBytes - earlier.AeadSealBytes,
            AeadOpenBytes - earlier.AeadOpenBytes,
            AeadTicks - earlier.AeadTicks,
            ReceiveFromReads - earlier.ReceiveFromReads,
            ReceiveFromStops - earlier.ReceiveFromStops,
            QueueSchedules - earlier.QueueSchedules,
            SendAsyncHops - earlier.SendAsyncHops,
            RecvAsyncHops - earlier.RecvAsyncHops,
            ActorSchedules - earlier.ActorSchedules);
    }
}
