using System;
using System.Net;
using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     One <c>struct kevent</c> as Darwin lays it out: 32 bytes on both arm64 and x64, with the identity at 0, the
///     filter at 8, the flags at 10, the filter flags at 12, the data at 16, and the user value at 24. The fields are
///     declared in that order with natural alignment, so the runtime layout is the kernel layout and neither the
///     change nor the event list is marshalled field by field.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MacKevent
{
    internal nuint Ident;

    internal short Filter;

    internal ushort Flags;

    internal uint FilterFlags;

    internal nint Data;

    internal nint UserData;
}

/// <summary>The <c>timespec</c> a <c>kevent</c> wait takes as its deadline.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MacTimespec
{
    internal nint Seconds;

    internal nint Nanoseconds;
}

/// <summary>
///     Darwin <c>kqueue</c> and the non-blocking socket calls the macOS inline reactor needs.
///     <para>
///         Every entry point is a <see cref="LibraryImportAttribute" /> over blittable arguments — a <c>ref</c> into a
///         buffer the caller has already length-checked, or a <c>ref</c> struct — so no <c>unsafe</c> block is needed
///         and no length is taken on trust.
///     </para>
/// </summary>
internal static partial class MacKqueueInterop
{
    internal const int AfInet = 2;

    internal const int SockStream = 1;

    /// <summary>Darwin's <c>SOL_SOCKET</c> is 0xFFFF, unlike the 1 every other Unix uses.</summary>
    internal const int SolSocket = 0xFFFF;

    internal const int SoReuseAddr = 0x0004;

    internal const int SoReusePort = 0x0200;

    internal const int SoNoSigPipe = 0x1022;

    /// <summary>Darwin's <c>SO_LINGER</c>, which selects the close behaviour of a socket with queued data.</summary>
    internal const int SoLinger = 0x0080;

    internal const int IpprotoTcp = 6;

    internal const int TcpNoDelay = 1;

    internal const int MsgPeek = 0x02;

    internal const int MsgDontWait = 0x80;

    internal const short FilterRead = -1;

    internal const short FilterWrite = -2;

    internal const short FilterUser = -10;

    internal const ushort FlagAdd = 0x0001;

    internal const ushort FlagEnable = 0x0004;

    internal const ushort FlagDisable = 0x0008;

    internal const ushort FlagOneShot = 0x0010;

    internal const ushort FlagClear = 0x0020;

    /// <summary><c>EV_DELETE</c>: removes a filter from the queue. A filter that is already gone answers <c>ENOENT</c>.</summary>
    internal const ushort FlagDelete = 0x0002;

    internal const ushort FlagEof = 0x8000;

    internal const ushort FlagError = 0x4000;

    internal const uint NoteTrigger = 0x01000000;

    internal const int EIntr = 4;

    /// <summary><c>ENOENT</c>: a filter the kernel already removed. Deleting one is the desired end state.</summary>
    internal const int NoEntry = 2;

    /// <summary>Darwin's <c>EAGAIN</c>; <c>EWOULDBLOCK</c> is the same value.</summary>
    internal const int EAgain = 35;

    /// <summary>Darwin's <c>EINPROGRESS</c>: a non-blocking connect is still in flight.</summary>
    internal const int EInProgress = 36;

    /// <summary>Darwin's <c>EALREADY</c>: a non-blocking connect is already in flight.</summary>
    internal const int EAlready = 37;

    /// <summary>Darwin's <c>SO_ERROR</c>, the pending socket error a completed non-blocking connect reports.</summary>
    internal const int SoError = 0x1007;

    /// <summary><c>POLLOUT</c>: writable means the non-blocking dial finished.</summary>
    internal const short PollOut = 0x0004;

    /// <summary>The identity the per-shard wake event is registered under, which no descriptor can collide with.</summary>
    internal const int WakeIdent = 0x4B51;

    /// <summary>
    ///     The identity a shard's intake event is registered under. Distinct from <see cref="WakeIdent" /> so a client
    ///     handed to a shard and a stop reaching it are told apart, and far above any descriptor number so a returned
    ///     <c>kevent</c> can be routed by identity alone.
    /// </summary>
    internal const int IntakeIdent = 0x4B52;

    /// <summary>Size of <c>struct sockaddr_in</c> on Darwin: <c>sin_len</c>, family, port, address, then padding.</summary>
    internal const int SockAddrInBytes = 16;

    [LibraryImport("libc", EntryPoint = "kqueue", SetLastError = true)]
    internal static partial int Kqueue();

    [LibraryImport("libc", EntryPoint = "kevent", SetLastError = true)]
    private static partial int KeventChange(int queue, ref MacKevent change, int changeCount, nint events,
        int eventCount, nint timeout);

    [LibraryImport("libc", EntryPoint = "kevent", SetLastError = true)]
    internal static partial int KeventWait(int queue, nint changes, int changeCount, ref MacKevent events,
        int eventCount, ref MacTimespec timeout);

    /// <summary>
    ///     A <c>kevent</c> wait with a null deadline, so the shard sleeps until the kernel or a wake has something to
    ///     report. A bounded wait would have to time out and re-read server state on every silent interval, which on a
    ///     shard with no traffic is a pure poll loop.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "kevent", SetLastError = true)]
    private static partial int KeventWaitIndefinitely(int queue, nint changes, int changeCount, ref MacKevent events,
        int eventCount, nint timeout);

    /// <summary>Blocks until an event arrives. Returns the ready count, or a negative value on a fatal error.</summary>
    internal static int WaitForEvents(int queue, ref MacKevent events, int eventCount) =>
        KeventWaitIndefinitely(queue, 0, 0, ref events, eventCount, 0);

    /// <summary>
    ///     Waits up to <paramref name="milliseconds" /> for an event. Only overload protection needs this: it flips
    ///     stop-accepting from a sampler thread without a wake, and the shard has to re-read that state to close its
    ///     listener promptly.
    /// </summary>
    internal static int WaitForEvents(int queue, ref MacKevent events, int eventCount, int milliseconds)
    {
        var timeout = new MacTimespec
        {
            Seconds = milliseconds / 1000,
            Nanoseconds = (nint)((milliseconds % 1000) * 1_000_000),
        };
        return KeventWait(queue, 0, 0, ref events, eventCount, ref timeout);
    }

    /// <summary>
    ///     Submits a batch of changes in one syscall. This is what turns a loop iteration that changed interest on both
    ///     sides of several connections from one <c>kevent</c> per transition into a single one.
    /// </summary>
    internal static int Submit(int queue, ref MacKevent changes, int count) =>
        count <= 0 ? 0 : KeventChange(queue, ref changes, count, 0, 0, 0);

    /// <summary>
    ///     The change that toggles an already registered read interest, as a value a batch can hold. An enable for a
    ///     filter the kernel already has is a no-op, and a disable for one it does not have answers <c>ENOENT</c>.
    /// </summary>
    internal static MacKevent ReadToggle(int descriptor, bool enabled) => new()
    {
        Ident = (nuint)descriptor,
        Filter = FilterRead,
        Flags = enabled ? FlagEnable : FlagDisable,
        UserData = descriptor,
    };

    /// <summary>The one-shot writable arm, as a value a batch can hold.</summary>
    internal static MacKevent WriteArm(int descriptor) => new()
    {
        Ident = (nuint)descriptor,
        Filter = FilterWrite,
        Flags = (ushort)(FlagAdd | FlagOneShot),
        UserData = descriptor,
    };

    /// <summary>
    ///     The change that removes a filter, as a value a batch can hold. The caller tolerates the <c>ENOENT</c> the
    ///     individual submit reports for a filter that was never registered or is already spent.
    /// </summary>
    internal static MacKevent Delete(int descriptor, short filter) => new()
    {
        Ident = (nuint)descriptor,
        Filter = filter,
        Flags = FlagDelete,
        UserData = descriptor,
    };

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    internal static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    internal static partial int SetSockOpt(int descriptor, int level, int name, ref int value, uint length);

    [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)]
    internal static partial int Bind(int descriptor, ref byte address, uint length);

    [LibraryImport("libc", EntryPoint = "listen", SetLastError = true)]
    internal static partial int Listen(int descriptor, int backlog);

    [LibraryImport("libc", EntryPoint = "accept", SetLastError = true)]
    internal static partial int Accept(int descriptor, nint address, nint length);

    [LibraryImport("libc", EntryPoint = "connect", SetLastError = true)]
    internal static partial int Connect(int descriptor, ref byte address, uint length);

    [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
    internal static partial nint Recv(int descriptor, ref byte buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "send", SetLastError = true)]
    internal static partial nint Send(int descriptor, ref byte buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int descriptor);

    /// <summary><c>struct pollfd</c> for the bounded non-blocking connect wait.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        internal int Fd;
        internal short Events;
        internal short Revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    internal static partial int Poll(ref PollFd fds, nuint nfds, int timeout);

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    internal static partial int GetSockOpt(int descriptor, int level, int name, ref int value, ref uint length);

    /// <summary>Duplicates a descriptor so the reactor owns its own handle to the same socket.</summary>
    [LibraryImport("libc", EntryPoint = "dup", SetLastError = true)]
    internal static partial int Dup(int descriptor);

    /// <summary>
    ///     Darwin has no <c>fcntl</c> we can call safely: it is variadic, and Apple's arm64 ABI passes variadic
    ///     arguments on the stack, so a fixed-arity import reports success while the kernel reads garbage instead of
    ///     the flag. That failure mode is silent — <c>fcntl(fd, F_SETFL, O_NONBLOCK)</c> returns 0 and leaves the
    ///     descriptor blocking. <c>ioctl(fd, FIONBIO, 1)</c> is fixed-arity and is used instead.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlRaw(int descriptor, uint request, ref int argument);

    /// <summary>
    ///     Darwin's <c>FIONBIO</c>, the fixed-arity way to set or clear non-blocking. It is declared as <c>uint</c> on
    ///     purpose: as a native-sized constant the literal's top bit would widen by sign, and the request would travel
    ///     to the kernel as <c>0xFFFFFFFF8004667E</c>. A 32-bit argument is zero-extended by the ABI, which is exactly
    ///     the value the kernel expects.
    /// </summary>
    internal const uint FionBio = 0x8004667e;

    [LibraryImport("libc", EntryPoint = "getsockname", SetLastError = true)]
    internal static partial int GetSockName(int descriptor, ref byte address, ref int length);

    [LibraryImport("libc", EntryPoint = "getpeername", SetLastError = true)]
    internal static partial int GetPeerName(int descriptor, ref byte address, ref int length);

    [LibraryImport("libc", EntryPoint = "sysctlbyname", SetLastError = true)]
    private static partial int SysctlByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref int value,
        ref nuint size, nint newValue, nuint newLength);

    /// <summary>Registers a persistent, level-triggered read interest on <paramref name="descriptor" />.</summary>
    internal static int AddRead(int queue, int descriptor) => Change(queue, descriptor, FilterRead, FlagAdd);

    /// <summary>
    ///     Arms a one-shot write interest. A write interest exists only while a send is blocked, so the kernel
    ///     removing it after delivery is exactly the lifetime wanted: a served exchange issues no change for it.
    /// </summary>
    internal static int AddWrite(int queue, int descriptor) =>
        Change(queue, descriptor, FilterWrite, (ushort)(FlagAdd | FlagOneShot));

    /// <summary>Toggles an already registered read interest, for the states where a side must not be read yet.</summary>
    internal static int SetReadEnabled(int queue, int descriptor, bool enabled) =>
        Change(queue, descriptor, FilterRead, enabled ? FlagEnable : FlagDisable);

    /// <summary>
    ///     Removes both filters a relayed descriptor can carry. Closing a descriptor does drop the filters the kernel
    ///     holds for it, but a descriptor number is reused the moment it is closed, so a filter the kernel had already
    ///     reported would then be delivered to this shard for a descriptor now owned by the session path. Deleting
    ///     explicitly before the close is what keeps a handed-off client from being re-keyed onto this shard.
    /// </summary>
    /// <returns><see langword="true" /> when both filters are gone, including the case where neither existed.</returns>
    internal static bool Remove(int queue, int descriptor)
    {
        if (queue < 0 || descriptor < 0)
        {
            return false;
        }

        // ENOENT means the filter was not registered (a write filter is one-shot and usually already spent), which is
        // the end state this call wants rather than a failure.
        var read = Delete(queue, descriptor, FilterRead);
        var write = Delete(queue, descriptor, FilterWrite);
        return read && write;
    }

    private static bool Delete(int queue, int descriptor, short filter)
    {
        var result = Change(queue, descriptor, filter, FlagDelete);
        return result == 0 || Marshal.GetLastPInvokeError() == NoEntry;
    }

    /// <summary><c>shutdown(2)</c>; <paramref name="how" /> is <c>SHUT_WR</c> (1) to send a FIN and keep reading.</summary>
    [LibraryImport("libc", EntryPoint = "shutdown", SetLastError = true)]
    internal static partial int Shutdown(int descriptor, int how);

    /// <summary>Darwin's <c>SHUT_WR</c>, the half-close a refusal uses so the peer reads an empty response.</summary>
    internal const int ShutWr = 1;

    /// <summary>
    ///     Sets <c>SO_LINGER</c>. With <paramref name="seconds" /> at zero the option only makes an aborted close
    ///     explicit; with a positive value the close waits that long for the peer to take what was already written,
    ///     which is what keeps a large in-flight response from being discarded by a reset.
    /// </summary>
    internal static bool SetLinger(int descriptor, int seconds)
    {
        // struct linger { int l_onoff; int l_linger; }; the pair is handed over as two consecutive ints.
        var option = new LingerOptionPair { OnOff = 1, Seconds = seconds };
        return SetSockOpt(descriptor, SolSocket, SoLinger, ref option.OnOff, (uint)(sizeof(int) * 2)) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LingerOptionPair
    {
        internal int OnOff;
        internal int Seconds;
    }

    /// <summary>Adds the event a stop or a drain uses to reach a shard that has no traffic of its own.</summary>
    internal static int AddWake(int queue) => AddUserEvent(queue, WakeIdent);

    /// <summary>Signals the wake event. Safe from any thread, which is how a stop reaches the shard loop.</summary>
    internal static int TriggerWake(int queue) => TriggerUserEvent(queue, WakeIdent);

    /// <summary>
    ///     Adds the event the accept round-robin uses to tell a shard it has a client waiting in its intake queue. A
    ///     distinct identity from the wake, so a stop and a handoff cannot be mistaken for each other.
    /// </summary>
    internal static int AddIntake(int queue) => AddUserEvent(queue, IntakeIdent);

    /// <summary>Signals a shard that its intake queue is non-empty. Safe from the accept thread.</summary>
    internal static int TriggerIntake(int queue) => TriggerUserEvent(queue, IntakeIdent);

    private static int AddUserEvent(int queue, int ident) =>
        Change(queue, ident, FilterUser, (ushort)(FlagAdd | FlagClear));

    private static int TriggerUserEvent(int queue, int ident)
    {
        var change = new MacKevent
        {
            Ident = (nuint)ident,
            Filter = FilterUser,
            FilterFlags = NoteTrigger,
        };
        return KeventChange(queue, ref change, 1, 0, 0, 0);
    }

    private static int Change(int queue, int ident, short filter, ushort flags)
    {
        var change = new MacKevent
        {
            Ident = (nuint)ident,
            Filter = filter,
            Flags = flags,
            UserData = ident,
        };
        return KeventChange(queue, ref change, 1, 0, 0, 0);
    }

    /// <summary>
    ///     Encodes an IPv4 <c>sockaddr_in</c> for a bind, a connect, or the address a listener adopts. Darwin carries
    ///     an explicit length in the first byte, so the family sits at offset one rather than zero.
    /// </summary>
    internal static void WriteAddress(Span<byte> address, IPAddress target, int port)
    {
        address[..SockAddrInBytes].Clear();
        address[0] = SockAddrInBytes;
        address[1] = AfInet;
        // sin_port is network byte order.
        address[2] = (byte)((port >> 8) & 0xFF);
        address[3] = (byte)(port & 0xFF);
        var octets = target.GetAddressBytes();
        if (octets.Length == 4)
        {
            octets.CopyTo(address[4..]);
        }
    }

    /// <summary>Reads the port a descriptor is bound to, so an ephemeral bind can be shared by every shard.</summary>
    internal static int ReadBoundPort(int descriptor)
    {
        Span<byte> address = stackalloc byte[SockAddrInBytes];
        var length = SockAddrInBytes;
        return GetSockName(descriptor, ref address[0], ref length) == 0 ? ParsePort(address) : 0;
    }

    /// <summary>The network-order port inside a <c>sockaddr_in</c>, or <c>0</c> when the address is too short.</summary>
    internal static int ParsePort(ReadOnlySpan<byte> address) =>
        address.Length < 4 ? 0 : (address[2] << 8) | address[3];

    /// <summary>
    ///     Applies the options every accepted or dialed descriptor needs: no Nagle delay, non-blocking, and no
    ///     <c>SIGPIPE</c>. Darwin reports a vanished peer as a signal unless the socket opts out, and a signal would
    ///     end the process rather than one connection.
    /// </summary>
    internal static void PrepareDescriptor(int descriptor)
    {
        SetSocketOption(descriptor, IpprotoTcp, TcpNoDelay, 1);
        SetSocketOption(descriptor, SolSocket, SoNoSigPipe, 1);
        SetNonBlocking(descriptor);
    }

    /// <summary>
    ///     Sets non-blocking through <c>ioctl(FIONBIO)</c> rather than <c>fcntl(F_SETFL)</c>, because Darwin's
    ///     <c>fcntl</c> is variadic and its arm64 ABI puts variadic arguments on the stack: a fixed-arity import
    ///     returns success while the kernel reads an uninitialized flag, leaving the descriptor blocking. That made a
    ///     shard's accept loop block forever after its first client, which is silent and looks exactly like a stall.
    /// </summary>
    /// <returns><see langword="true" /> when the kernel applied the flag.</returns>
    internal static bool SetNonBlocking(int descriptor)
    {
        var one = 1;
        return IoctlRaw(descriptor, FionBio, ref one) == 0;
    }

    /// <summary>An <c>int</c> socket option, or <c>-1</c> when the kernel refused it.</summary>
    internal static int SetSocketOption(int descriptor, int level, int name, int value) =>
        SetSockOpt(descriptor, level, name, ref value, sizeof(int));

    /// <summary>
    ///     Physical core count from <c>hw.physicalcpu</c>, or <c>0</c> when it cannot be read. One <c>sysctl</c> at
    ///     listener start, never per connection: an SMT sibling pair shares one core's caches, so a shard per logical
    ///     processor would put two shards on the same silicon.
    /// </summary>
    /// <remarks>
    ///     <c>sysctlbyname</c> exists only on Darwin. A host without it — including every CI leg that compiles this
    ///     assembly for Linux or Windows — must fall back to the logical count rather than fail to load the symbol, so
    ///     a missing entry point is answered with "unknown" instead of escaping as an exception.
    /// </remarks>
    internal static int PhysicalCoreCount()
    {
        // sysctlbyname is a Darwin entry point. On any other host the question has no answer here, so it is asked only
        // where it exists; the exception handling below is a second line of defence for a host that lacks the symbol.
        if (!OperatingSystem.IsMacOS())
        {
            return 0;
        }

        try
        {
            var value = 0;
            nuint size = sizeof(int);
            return SysctlByName("hw.physicalcpu", ref value, ref size, 0, 0) == 0 && value > 0 ? value : 0;
        }
        catch (DllNotFoundException)
        {
            return 0;
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
    }
}
