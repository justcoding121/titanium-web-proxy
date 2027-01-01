using System;
using System.Runtime.InteropServices;
using System.Threading;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network;

/// <summary>What a descriptor is ready for, in terms both a level-triggered and a one-shot backend can report.</summary>
[Flags]
internal enum H1InlineReady : byte
{
    None = 0,

    /// <summary>Bytes or an end-of-stream can be read.</summary>
    Read = 1,

    /// <summary>A previously blocked write can be retried.</summary>
    Write = 2,

    /// <summary>The peer is gone or the descriptor failed; the connection cannot continue.</summary>
    Closed = 4,
}

/// <summary>One non-blocking call's result: the byte count, and the error when the count is negative.</summary>
internal readonly struct H1InlineIoResult
{
    internal H1InlineIoResult(nint count, int error)
    {
        Count = count;
        Error = error;
    }

    /// <summary>Bytes moved, or a negative value when the call failed.</summary>
    internal nint Count { get; }

    /// <summary>The platform error number, meaningful only when <see cref="Count" /> is negative.</summary>
    internal int Error { get; }
}

/// <summary>
///     The descriptor operations <see cref="H1InlineConnection" /> needs, so one relay state machine runs on Linux
///     over <c>epoll</c> and on Darwin over <c>kqueue</c>.
///     <para>
///         A shard implements this and owns every descriptor on it, so the relay calls it from one thread with no lock.
///         The interface is deliberately narrow — readiness, non-blocking I/O, and the descriptor table — so a backend
///         changes how the relay waits but never what it decides.
///     </para>
///     <para>
///         Interest is expressed as "what this side needs right now", not as a mutation, and applying it is idempotent.
///         That is what lets one relay drive a level-triggered set (<c>epoll</c>) and a one-shot interest
///         (<c>EVFILT_WRITE</c>) without knowing which it has.
///     </para>
/// </summary>
internal interface IH1InlineKernel
{
    /// <summary>
    ///     True when a writable signal is armed for exactly one delivery, so the backend removes it once it fires
    ///     (<c>EVFILT_WRITE</c> with <c>EV_ONESHOT</c> on Darwin). A level-triggered set keeps it armed and only needs
    ///     it removed when the write finally completes.
    /// </summary>
    bool WriteInterestIsOneShot { get; }

    /// <summary>Flags for a non-blocking send, including whatever suppresses a broken-pipe signal on this platform.</summary>
    int SendFlags { get; }

    /// <summary>Flags for a non-blocking <c>recv</c> that leaves the bytes in the socket buffer.</summary>
    int PeekFlags { get; }

    /// <summary>Flags for a non-blocking <c>recv</c> that consumes the bytes it returns.</summary>
    int RecvFlags { get; }

    /// <summary>Registers a persistent read interest, which then stays armed for the life of the descriptor.</summary>
    bool RegisterRead(int descriptor);

    /// <summary>
    ///     Applies the options a freshly dialed descriptor needs before it is registered: non-blocking, no Nagle
    ///     delay, and whatever stops a broken pipe from becoming a process-wide signal.
    /// </summary>
    void PrepareDescriptor(int descriptor);

    /// <summary>
    ///     Brings a descriptor's interest to the state the relay needs. Called only where that state changes, so a
    ///     steady keep-alive exchange issues no registration call at all.
    /// </summary>
    /// <param name="descriptor">The descriptor to adjust.</param>
    /// <param name="readEnabled">The relay can consume this side now.</param>
    /// <param name="writeWanted">A previous send could not finish, so the relay needs a writable signal.</param>
    bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted);

    /// <summary>Removes both descriptor entries for a connection, so a later event cannot resolve to it.</summary>
    void Detach(H1InlineConnection connection, int client, int origin);

    /// <summary>
    ///     Drops the kernel's own registration for a descriptor that is about to leave this shard's ownership, such as a
    ///     client handed to the session path or an origin dialled fresh. Closing the descriptor is not enough on Darwin,
    ///     where a filter survives the close and a recycled descriptor number would then be reported to this shard
    ///     instead of to its new owner. Idempotent: releasing a descriptor that is already gone is not an error.
    /// </summary>
    void Release(int descriptor);

    /// <summary>Shuts the descriptor's write side so the peer reads an orderly FIN rather than a reset.</summary>
    void ShutdownWrite(int descriptor);

    /// <summary>
    ///     Sets <c>SO_LINGER</c> for the given seconds, so a close that follows waits for what was already written to
    ///     leave instead of discarding it. Used by the paths that must end a connection without resetting the peer.
    /// </summary>
    bool SetLinger(int descriptor, int seconds);

    /// <summary>Re-keys a connection after it dialed a replacement origin descriptor.</summary>
    void Attach(H1InlineConnection connection, int client, int origin);

    /// <summary>
    ///     Queues an origin-TLS handoff for the shard to attach and wakes it; the origin connect and handshake run
    ///     non-blockingly on the shard thread. A null <paramref name="handoff" /> signals that the dial failed, so the shard can hand the untouched client back.
    /// </summary>
    bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff);

    H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags);

    H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags);

    int Close(int descriptor);
}

/// <summary>
///     The listener an inline shard serves, reduced to what the shared relay needs: the lane it must reproduce, the
///     endpoint whose admission counters it holds, and a dial for an origin descriptor.
///     <para>
///         A target is built once per shard rather than per connection, so the delegate is not allocated in the accept
///         path, and the relay never has to know which platform produced it.
///     </para>
/// </summary>
internal sealed class H1InlineRelayTarget
{
    private const int MaxIdleOrigins = 8;

    private readonly int[] _idleOrigins = new int[MaxIdleOrigins];
    private readonly Action<int>? _closeOrigin;
    private readonly object _idleGate = new();
    private int _idleOriginCount;

    internal H1InlineRelayTarget(H1FlatWireRelay.InlineRelayLane lane, TransparentBaseProxyEndPoint endPoint,
        Func<int> dialOrigin, InlineRouteTable? routes = null, Action<int>? closeOrigin = null)
    {
        Lane = lane;
        EndPoint = endPoint;
        DialOrigin = dialOrigin;
        Routes = routes;
        _closeOrigin = closeOrigin;
    }

    /// <summary>The precomputed static route snapshot, or null when the listener has no configured routes.</summary>
    internal InlineRouteTable? Routes { get; }

    /// <summary>
    ///     The single-destination lane the session path would serve for this listener, computed once at listener start
    ///     because it cannot change while the listener lives.
    /// </summary>
    internal H1FlatWireRelay.InlineRelayLane Lane { get; }

    /// <summary>The listener, which is always a transparent reverse listener: eligibility refused every other shape.</summary>
    internal TransparentBaseProxyEndPoint EndPoint { get; }

    /// <summary>Dials one origin descriptor for a fresh client pair. Returns -1 when the dial fails.</summary>
    internal Func<int> DialOrigin { get; }

    /// <summary>Idle origin descriptors currently held for reuse. Read by tests; never on the hot path.</summary>
    internal int IdleOriginCount
    {
        get
        {
            lock (_idleGate)
            {
                return _idleOriginCount;
            }
        }
    }

    /// <summary>Pops an idle origin descriptor, or returns -1 when none is pooled.</summary>
    internal int TryRentOrigin()
    {
        lock (_idleGate)
        {
            if (_idleOriginCount == 0)
            {
                return -1;
            }

            var index = --_idleOriginCount;
            var fd = _idleOrigins[index];
            _idleOrigins[index] = -1;
            return fd;
        }
    }

    /// <summary>Pushes a clean reusable origin descriptor, evicting and closing the oldest at capacity.</summary>
    internal void ReturnOrigin(int fd)
    {
        if (fd < 0)
        {
            return;
        }

        int evicted = -1;
        lock (_idleGate)
        {
            if (_idleOriginCount == MaxIdleOrigins)
            {
                evicted = _idleOrigins[0];
                Array.Copy(_idleOrigins, 1, _idleOrigins, 0, MaxIdleOrigins - 1);
                _idleOriginCount--;
            }

            _idleOrigins[_idleOriginCount++] = fd;
        }

        if (evicted >= 0)
        {
            _closeOrigin?.Invoke(evicted);
        }
    }

    /// <summary>Closes every idle origin descriptor, called when the reactor or shard stops.</summary>
    internal void DrainIdleOrigins()
    {
        int[] drained;
        int count;
        lock (_idleGate)
        {
            count = _idleOriginCount;
            drained = count == 0 ? Array.Empty<int>() : new int[count];
            for (var i = 0; i < count; i++)
            {
                drained[i] = _idleOrigins[i];
                _idleOrigins[i] = -1;
            }

            _idleOriginCount = 0;
        }

        if (_closeOrigin is null)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            _closeOrigin(drained[i]);
        }
    }
}

/// <summary>
///     The inline reactor's process-wide counters. Both platform reactors increment the same ones, so an operator or
///     a test sees one number per host whichever backend is running.
/// </summary>
internal static class H1InlineCounters
{
    /// <summary>Exchanges the inline path relayed end to end.</summary>
    internal static long Exchanges;

    /// <summary>Connections the inline path refused and returned to the session path.</summary>
    internal static long Handoffs;

    /// <summary>Client TLS handshakes started on a shard thread.</summary>
    internal static long HandshakesStarted;

    /// <summary>Shard threads currently running, so a stop can be shown to have joined them.</summary>
    internal static int RunningThreads;

    /// <summary>Origin TLS connect/handshake state machines currently waiting on shard readiness.</summary>
    internal static int OriginHandshakes;

    /// <summary>
    ///     Exchanges that have a request outstanding — the responses a drain must let finish before it closes the pairs
    ///     it owns. Live accounting rather than a statistic, so it is deliberately not reset with the counters: a drain
    ///     that cleared it would believe an in-flight response had already finished.
    /// </summary>
    internal static int InFlightExchanges;

    /// <summary>
    ///     Tunnels that have seen one side half-close and are waiting for the other direction to finish. While this is
    ///     non-zero the shard bounds its wait so the drain deadline is enforced even when no socket event arrives.
    /// </summary>
    private static int _tunnelDrains;

    /// <summary>Live count of tunnels waiting for the other direction to finish.</summary>
    internal static int TunnelDrains => Volatile.Read(ref _tunnelDrains);

    internal static void IncrementTunnelDrains() => Interlocked.Increment(ref _tunnelDrains);

    internal static void DecrementTunnelDrains() => Interlocked.Decrement(ref _tunnelDrains);

    internal static void ResetTunnelDrains() => Interlocked.Exchange(ref _tunnelDrains, 0);

    internal static void Reset()
    {
        Interlocked.Exchange(ref Exchanges, 0);
        Interlocked.Exchange(ref Handoffs, 0);
        Interlocked.Exchange(ref HandshakesStarted, 0);
    }
}

/// <summary>
///     The two error numbers the relay treats as "not a failure", across both platforms. <c>EINTR</c> is 4 everywhere;
///     <c>EAGAIN</c> is 11 on Linux and 35 on Darwin, and a retry classifier has to accept both because the same relay
///     binary shape runs on either host.
/// </summary>
internal static class H1InlineErrors
{
    internal const int Intr = 4;

    internal const int LinuxAgain = 11;

    internal const int DarwinAgain = 35;

    /// <summary>True when the error means "try again once the descriptor is ready".</summary>
    internal static bool IsRetry(int errno) => errno is Intr or LinuxAgain or DarwinAgain;
}

/// <summary>
///     Safe <c>libc</c> read and write wrappers over a span, so the relay reaches a buffer without an <c>unsafe</c>
///     block. The span's own length is what the kernel is told, which is how every length here is bounded.
/// </summary>
internal static partial class H1InlineLibcIo
{
    [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
    private static partial nint RecvSpan(int descriptor, ref byte buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "send", SetLastError = true)]
    private static partial nint SendSpan(int descriptor, ref byte buffer, nuint length, int flags);

    internal static H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
    {
        if (buffer.IsEmpty)
        {
            return new H1InlineIoResult(0, 0);
        }

        var count = RecvSpan(descriptor, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length, flags);
        return new H1InlineIoResult(count, count < 0 ? Marshal.GetLastPInvokeError() : 0);
    }

    internal static H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags)
    {
        if (buffer.IsEmpty)
        {
            return new H1InlineIoResult(0, 0);
        }

        var count = SendSpan(descriptor, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length, flags);
        return new H1InlineIoResult(count, count < 0 ? Marshal.GetLastPInvokeError() : 0);
    }
}
