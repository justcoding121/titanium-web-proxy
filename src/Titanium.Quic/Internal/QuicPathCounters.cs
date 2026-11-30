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

    private static long _sendCalls;

    private static long _sentDatagrams;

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

    internal static void Send(int datagrams)
    {
        Interlocked.Increment(ref _sendCalls);
        Interlocked.Add(ref _sentDatagrams, datagrams);
    }

    internal static Snapshot Read() => new(
        Interlocked.Read(ref _listenerDatagrams),
        Interlocked.Read(ref _listenerWakes),
        Interlocked.Read(ref _clientDatagrams),
        Interlocked.Read(ref _clientWakes),
        Interlocked.Read(ref _ackOnlyDatagrams),
        Interlocked.Read(ref _readerNotifies),
        Interlocked.Read(ref _readerResumes),
        Interlocked.Read(ref _sendCalls),
        Interlocked.Read(ref _sentDatagrams));

    internal readonly record struct Snapshot(
        long ListenerDatagrams,
        long ListenerWakes,
        long ClientDatagrams,
        long ClientWakes,
        long AckOnlyDatagrams,
        long ReaderNotifies,
        long ReaderResumes,
        long SendCalls,
        long SentDatagrams)
    {
        internal Snapshot Since(Snapshot earlier) => new(
            ListenerDatagrams - earlier.ListenerDatagrams,
            ListenerWakes - earlier.ListenerWakes,
            ClientDatagrams - earlier.ClientDatagrams,
            ClientWakes - earlier.ClientWakes,
            AckOnlyDatagrams - earlier.AckOnlyDatagrams,
            ReaderNotifies - earlier.ReaderNotifies,
            ReaderResumes - earlier.ReaderResumes,
            SendCalls - earlier.SendCalls,
            SentDatagrams - earlier.SentDatagrams);
    }
}
