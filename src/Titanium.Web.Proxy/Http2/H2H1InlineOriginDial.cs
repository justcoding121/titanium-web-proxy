using System;
using System.Runtime.InteropServices;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Http2;

/// <summary>Lifecycle of one non-blocking origin dial owned by an inline H2→H1c shard.</summary>
internal enum H2H1InlineDialStatus
{
    /// <summary>No dial has been started.</summary>
    NotStarted = 0,

    /// <summary>The non-blocking connect is in flight; the shard holds <c>EPOLLOUT</c> for the origin descriptor.</summary>
    Dialing = 1,

    /// <summary>The connect completed and the descriptor is ready to hand to the origin leg.</summary>
    Connected = 2,

    /// <summary>The dial failed, timed out, or was cancelled; its descriptor is closed.</summary>
    Failed = 3
}

/// <summary>Cause of a failed <see cref="H2H1InlineOriginDial" />.</summary>
internal enum H2H1InlineDialFailure
{
    /// <summary>No failure.</summary>
    None = 0,

    /// <summary>The origin socket descriptor could not be created.</summary>
    SocketFailed = 1,

    /// <summary>The descriptor could not be switched to <c>O_NONBLOCK</c>.</summary>
    NonBlockingFailed = 2,

    /// <summary><c>connect()</c> failed synchronously with an error other than <c>EINPROGRESS</c>/<c>EALREADY</c>.</summary>
    ConnectFailed = 3,

    /// <summary>The descriptor could not be armed for <c>EPOLLOUT</c> on the owning shard.</summary>
    RegisterFailed = 4,

    /// <summary>The completed connect reported a socket error, or <c>SO_ERROR</c> could not be read.</summary>
    SocketError = 5,

    /// <summary>The armed connect deadline expired before the descriptor became writable.</summary>
    TimedOut = 6,

    /// <summary>The dial was cancelled or disposed while the connect was in flight.</summary>
    Cancelled = 7
}

/// <summary>
///     Syscall seam for the non-blocking inline H2→H1c origin dial. <see cref="H2H1InlineOriginDial" /> owns
///     every decision; this interface owns only the OS calls, so the dial state machine is unit-testable with
///     fake dial states and no sockets. It deliberately carries no blocking wait operation: the connect wait is an
///     <c>EPOLLOUT</c> interest on the owning shard, never a <c>poll</c> on the shard thread.
/// </summary>
internal interface IH2H1InlineOriginDialOps
{
    /// <summary>Creates an IPv4 TCP stream socket, or returns a negative value on failure.</summary>
    int CreateSocket();

    /// <summary>Switches the descriptor to <c>O_NONBLOCK</c>.</summary>
    bool SetNonBlocking(int descriptor);

    /// <summary>
    ///     Starts a non-blocking <c>connect()</c>. Returns 0 on immediate success, or -1 with the platform errno in
    ///     <paramref name="error" />.
    /// </summary>
    int Connect(int descriptor, ReadOnlySpan<byte> address, out int error);

    /// <summary>Arms <c>EPOLLOUT</c> for the descriptor on the owning shard.</summary>
    bool ArmWrite(int descriptor);

    /// <summary>Reads <c>SO_ERROR</c>; returns false when <c>getsockopt</c> itself fails.</summary>
    bool TryGetSocketError(int descriptor, out int error);

    /// <summary>Closes the descriptor.</summary>
    void Close(int descriptor);
}

/// <summary>
///     Linux <c>libc</c> implementation of <see cref="IH2H1InlineOriginDialOps" />. It reuses the non-blocking
///     socket primitives from <see cref="H1InlineNative" /> and asks the owning shard to arm <c>EPOLLOUT</c> through
///     the supplied callback; it never calls <c>poll</c>.
/// </summary>
internal sealed class H2H1InlineLinuxOriginDialOps : IH2H1InlineOriginDialOps
{
    private readonly Func<int, bool> armWrite;

    internal H2H1InlineLinuxOriginDialOps(Func<int, bool> armWrite)
    {
        this.armWrite = armWrite ?? throw new ArgumentNullException(nameof(armWrite));
    }

    public int CreateSocket() =>
        H1InlineNative.Socket(H1InlineNative.AfInet, H1InlineNative.SockStream, 0);

    public bool SetNonBlocking(int descriptor)
    {
        var flags = H1InlineNative.Fcntl(descriptor, H1InlineNative.FGetFl, 0);
        return flags >= 0
            && H1InlineNative.Fcntl(descriptor, H1InlineNative.FSetFl, flags | H1InlineNative.ONonBlock) >= 0;
    }

    public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
    {
        if (H1InlineNative.Connect(descriptor, address, H1InlineNative.SockAddrInBytes) == 0)
        {
            error = 0;
            return 0;
        }

        error = Marshal.GetLastPInvokeError();
        return -1;
    }

    public bool ArmWrite(int descriptor) => armWrite(descriptor);

    public bool TryGetSocketError(int descriptor, out int error)
    {
        error = 0;
        uint length = sizeof(int);
        return H1InlineNative.GetSockOpt(
            descriptor,
            H1InlineNative.SolSocket,
            H1InlineNative.SoError,
            ref error,
            ref length) == 0;
    }

    public void Close(int descriptor) => _ = LinuxEpollNative.Close(descriptor);
}

/// <summary>
///     One stream's non-blocking origin dial for the inline H2→H1c path. <see cref="Start" /> creates the
///     descriptor, switches it to <c>O_NONBLOCK</c>, starts <c>connect()</c>, and on <c>EINPROGRESS</c> or
///     <c>EALREADY</c> returns immediately in <see cref="H2H1InlineDialStatus.Dialing" /> with a deadline armed. The
///     shard later calls <see cref="OnWritable" /> on <c>EPOLLOUT</c> or <see cref="CheckDeadline" /> on a timeout
///     tick. A socket error, registration failure, cancellation, or timeout fails only this dial and closes its
///     descriptor; no step ever parks the shard thread waiting for the connect.
/// </summary>
internal sealed class H2H1InlineOriginDial : IDisposable
{
    private readonly IH2H1InlineOriginDialOps ops;
    private readonly int connectTimeoutMilliseconds;
    private int descriptor = -1;
    private bool disposed;

    internal H2H1InlineOriginDial(IH2H1InlineOriginDialOps ops, int connectTimeoutMilliseconds)
    {
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
        this.connectTimeoutMilliseconds = connectTimeoutMilliseconds;
    }

    /// <summary>Current dial lifecycle state.</summary>
    internal H2H1InlineDialStatus Status { get; private set; } = H2H1InlineDialStatus.NotStarted;

    /// <summary>Cause when <see cref="Status" /> is <see cref="H2H1InlineDialStatus.Failed" />.</summary>
    internal H2H1InlineDialFailure Failure { get; private set; } = H2H1InlineDialFailure.None;

    /// <summary>Descriptor owned by this dial, or -1 when the dial owns none.</summary>
    internal int Descriptor => descriptor;

    /// <summary>Monotonic connect deadline in milliseconds, or -1 when the connect timeout is disabled.</summary>
    internal long DeadlineMilliseconds { get; private set; } = -1;

    /// <summary>Platform socket error number when the connect reported one, otherwise 0.</summary>
    internal int SocketError { get; private set; }

    /// <summary>True while the dial is still connecting with an armed deadline the shard must poll for.</summary>
    internal bool HasPendingDeadline =>
        Status == H2H1InlineDialStatus.Dialing && DeadlineMilliseconds >= 0;

    /// <summary>
    ///     Starts the non-blocking dial. Returns the resulting status: <see cref="H2H1InlineDialStatus.Connected" />
    ///     on an immediate connect, <see cref="H2H1InlineDialStatus.Dialing" /> when the connect is in flight, or
    ///     <see cref="H2H1InlineDialStatus.Failed" /> when the dial failed. Calling it on an already-started dial, or
    ///     after disposal, is a no-op that returns the current status.
    /// </summary>
    internal H2H1InlineDialStatus Start(ReadOnlySpan<byte> originAddress, long nowMilliseconds)
    {
        if (disposed || Status != H2H1InlineDialStatus.NotStarted)
            return Status;

        var fd = ops.CreateSocket();
        if (fd < 0)
        {
            Fail(H2H1InlineDialFailure.SocketFailed);
            return Status;
        }

        descriptor = fd;
        if (!ops.SetNonBlocking(fd))
        {
            Fail(H2H1InlineDialFailure.NonBlockingFailed);
            return Status;
        }

        if (ops.Connect(fd, originAddress, out var error) == 0)
        {
            Status = H2H1InlineDialStatus.Connected;
            return Status;
        }

        if (error != H1InlineNative.EinProgress && error != H1InlineNative.EAlready)
        {
            SocketError = error;
            Fail(H2H1InlineDialFailure.ConnectFailed);
            return Status;
        }

        DeadlineMilliseconds = connectTimeoutMilliseconds < 0
            ? -1
            : nowMilliseconds + connectTimeoutMilliseconds;
        Status = H2H1InlineDialStatus.Dialing;

        if (!ops.ArmWrite(fd))
        {
            Fail(H2H1InlineDialFailure.RegisterFailed);
            return Status;
        }

        return Status;
    }

    /// <summary>
    ///     Reactor event: the origin descriptor reported <c>EPOLLOUT</c>. Reads <c>SO_ERROR</c> and completes only this
    ///     dial when it is zero; a non-zero or unreadable error fails only this dial and closes its descriptor.
    /// </summary>
    internal H2H1InlineDialStatus OnWritable()
    {
        if (Status != H2H1InlineDialStatus.Dialing)
            return Status;

        if (!ops.TryGetSocketError(descriptor, out var error))
        {
            Fail(H2H1InlineDialFailure.SocketError);
            return Status;
        }

        if (error != 0)
        {
            SocketError = error;
            Fail(H2H1InlineDialFailure.SocketError);
            return Status;
        }

        Status = H2H1InlineDialStatus.Connected;
        return Status;
    }

    /// <summary>
    ///     Fails this dial when its armed deadline has passed. Returns true only when this call expired the dial.
    /// </summary>
    internal bool CheckDeadline(long nowMilliseconds)
    {
        if (!HasPendingDeadline || nowMilliseconds < DeadlineMilliseconds)
            return false;

        Fail(H2H1InlineDialFailure.TimedOut);
        return true;
    }

    /// <summary>
    ///     Transfers the connected descriptor to the caller. Returns -1 unless the dial is
    ///     <see cref="H2H1InlineDialStatus.Connected" /> or already handed off; afterward the dial owns nothing.
    /// </summary>
    internal int TakeDescriptor()
    {
        if (Status != H2H1InlineDialStatus.Connected)
            return -1;

        var fd = descriptor;
        descriptor = -1;
        return fd;
    }

    /// <summary>Cancels an in-flight dial, closing its descriptor; a dial in any other state is untouched.</summary>
    internal void Cancel()
    {
        if (Status == H2H1InlineDialStatus.Dialing)
            Fail(H2H1InlineDialFailure.Cancelled);
    }

    private void Fail(H2H1InlineDialFailure failure)
    {
        Failure = failure;
        Status = H2H1InlineDialStatus.Failed;
        CloseOwnedDescriptor();
    }

    private void CloseOwnedDescriptor()
    {
        if (descriptor < 0)
            return;

        var fd = descriptor;
        descriptor = -1;
        ops.Close(fd);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        if (Status == H2H1InlineDialStatus.Dialing)
        {
            Failure = H2H1InlineDialFailure.Cancelled;
            Status = H2H1InlineDialStatus.Failed;
        }

        CloseOwnedDescriptor();
    }
}

/// <summary>
///     Per-shard sweep for in-flight origin connect deadlines. The shard tracks every dial that armed a deadline and
///     calls <see cref="NextTimeoutMilliseconds" /> before <c>epoll_wait</c>, which returns the nearest deadline
///     bounded by the same 1000 ms ceiling the existing tunnel-drain poll uses (or -1 when nothing is pending). A
///     timeout tick calls <see cref="Sweep" />, which fails only the dials whose own deadline passed.
/// </summary>
internal sealed class H2H1InlineDialSweep
{
    /// <summary>Upper bound on one epoll wait, matching the existing tunnel-drain poll ceiling.</summary>
    internal const int MaxPollMilliseconds = 1000;

    private H2H1InlineOriginDial?[] entries = new H2H1InlineOriginDial?[8];
    private int count;

    /// <summary>Number of dials currently tracked.</summary>
    internal int Count => count;

    /// <summary>
    ///     Tracks a dial whose connect is in flight with an armed deadline. A dial without a pending deadline is not
    ///     tracked, and adding the same dial twice is a no-op.
    /// </summary>
    internal void Track(H2H1InlineOriginDial dial)
    {
        ArgumentNullException.ThrowIfNull(dial);
        if (!dial.HasPendingDeadline)
            return;

        for (var i = 0; i < count; i++)
        {
            if (ReferenceEquals(entries[i], dial))
                return;
        }

        if (count == entries.Length)
        {
            var grown = new H2H1InlineOriginDial?[entries.Length * 2];
            Array.Copy(entries, grown, count);
            entries = grown;
        }

        entries[count++] = dial;
    }

    /// <summary>Stops tracking a dial once it connected, failed, or was cancelled.</summary>
    internal void Untrack(H2H1InlineOriginDial dial)
    {
        ArgumentNullException.ThrowIfNull(dial);
        for (var i = 0; i < count; i++)
        {
            if (!ReferenceEquals(entries[i], dial))
                continue;

            RemoveAt(i);
            return;
        }
    }

    /// <summary>
    ///     Timeout for the shard's next <c>epoll_wait</c>: the nearest armed connect deadline, capped at
    ///     <see cref="MaxPollMilliseconds" />. With no deadline it falls back to the tunnel-drain ceiling when
    ///     <paramref name="tunnelDrainsPending" /> is true, otherwise -1 (wait indefinitely).
    /// </summary>
    internal int NextTimeoutMilliseconds(long nowMilliseconds, bool tunnelDrainsPending)
    {
        var nearest = long.MaxValue;
        for (var i = 0; i < count; i++)
        {
            var dial = entries[i]!;
            if (dial.HasPendingDeadline && dial.DeadlineMilliseconds < nearest)
                nearest = dial.DeadlineMilliseconds;
        }

        if (nearest == long.MaxValue)
            return tunnelDrainsPending ? MaxPollMilliseconds : -1;

        var remaining = nearest - nowMilliseconds;
        if (remaining <= 0)
            return 0;

        return remaining > MaxPollMilliseconds ? MaxPollMilliseconds : (int)remaining;
    }

    /// <summary>
    ///     Fails every tracked dial whose deadline has passed at <paramref name="nowMilliseconds" /> and drops
    ///     entries that already connected or failed. Returns the number of dials expired by this call.
    /// </summary>
    internal int Sweep(long nowMilliseconds)
    {
        var expired = 0;
        var i = 0;
        while (i < count)
        {
            var dial = entries[i]!;
            if (dial.Status != H2H1InlineDialStatus.Dialing)
            {
                RemoveAt(i);
                continue;
            }

            if (dial.CheckDeadline(nowMilliseconds))
                expired++;

            if (dial.Status != H2H1InlineDialStatus.Dialing)
            {
                RemoveAt(i);
                continue;
            }

            i++;
        }

        return expired;
    }

    private void RemoveAt(int index)
    {
        entries[index] = entries[--count];
        entries[count] = null;
    }
}
