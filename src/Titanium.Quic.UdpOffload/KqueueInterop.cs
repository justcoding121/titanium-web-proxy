using System;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

/// <summary>
///     One <c>struct kevent</c> as Darwin lays it out: 32 bytes on both arm64 and x64, with the identity at 0, the filter
///     at 8, the flags at 10, the filter flags at 12, the data at 16, and the user value at 24. The fields are declared in
///     that order with natural alignment, so the runtime layout is the kernel layout and neither the change list nor the
///     event list is marshalled field by field.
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
///     The Darwin calls a poller shard makes: create the queue, apply one change, wait for events, and close it.
///     <para>
///         A hook stands in for the kernel so a whole shard — registration, the level-triggered wait, the park and unpark
///         of a reader, and the shutdown path — runs and is asserted on Linux and Windows as well as on macOS. The
///         production hook is a thin <see cref="LibraryImportAttribute" /> over libc, so no file here needs an
///         <c>unsafe</c> block.
///     </para>
/// </summary>
internal interface IKqueueHook
{
    /// <summary>Creates a queue. Returns the descriptor, or a negative value with <paramref name="error" /> set.</summary>
    int Create(out int error);

    /// <summary>Applies one change. Returns 0, or a negative value with <paramref name="error" /> set.</summary>
    int Change(int queue, ref MacKevent change, out int error);

    /// <summary>
    ///     Waits up to <paramref name="timeoutMilliseconds" /> for events, writing them into
    ///     <paramref name="events" />. Returns the count, zero on a timeout, or a negative value with
    ///     <paramref name="error" /> set.
    /// </summary>
    int Wait(int queue, Span<MacKevent> events, int timeoutMilliseconds, out int error);

    /// <summary>Closes a queue.</summary>
    void Close(int queue);
}

/// <summary>Darwin <c>kqueue</c>, <c>kevent</c>, and <c>close</c> over blittable imports.</summary>
internal sealed partial class MacNativeKqueueHook : IKqueueHook
{
    /// <summary>The hook a real Darwin host uses.</summary>
    internal static readonly MacNativeKqueueHook Instance = new();

    /// <summary><c>EINTR</c> on Darwin. The wait was interrupted and can be issued again.</summary>
    internal const int Interrupted = 4;

    private MacNativeKqueueHook()
    {
    }

    public int Create(out int error)
    {
        try
        {
            int queue = Kqueue();
            error = queue < 0 ? Marshal.GetLastPInvokeError() : 0;
            return queue;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            error = 0;
            return -1;
        }
    }

    public int Change(int queue, ref MacKevent change, out int error)
    {
        try
        {
            int result = KeventChange(queue, ref change, 1, 0, 0, 0);
            error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
            return result;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            error = 0;
            return -1;
        }
    }

    public int Wait(int queue, Span<MacKevent> events, int timeoutMilliseconds, out int error)
    {
        var timeout = new MacTimespec
        {
            Seconds = timeoutMilliseconds / 1000,
            Nanoseconds = (nint)((timeoutMilliseconds % 1000) * 1_000_000),
        };

        try
        {
            // The event array is contiguous blittable memory, so a reference to its first element is the base the kernel
            // writes the ready records into; nothing is copied and no pointer is taken in this file.
            int ready = KeventWait(queue, 0, 0, ref MemoryMarshal.GetReference(events), events.Length, ref timeout);
            error = ready < 0 ? Marshal.GetLastPInvokeError() : 0;
            return ready;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            error = 0;
            return -1;
        }
    }

    public void Close(int queue)
    {
        try
        {
            _ = CloseDescriptor(queue);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            // A host without the entry point has no queue to close.
        }
    }

    /// <summary>
    ///     Physical core count from <c>hw.physicalcpu</c>, or <c>0</c> when it cannot be read. One <c>sysctl</c> at shard
    ///     creation, never per connection: an SMT sibling pair shares one core's caches, so a shard per logical processor
    ///     would put two shards on the same silicon.
    /// </summary>
    /// <remarks>
    ///     <c>sysctlbyname</c> exists only on Darwin. A host without it — including every CI leg that compiles this
    ///     assembly for Linux or Windows — must answer "unknown" rather than fail to load the symbol.
    /// </remarks>
    internal static int PhysicalCoreCount()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return 0;
        }

        try
        {
            int value = 0;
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

#pragma warning disable RS0030
    [LibraryImport("libc", EntryPoint = "kqueue", SetLastError = true)]
    private static partial int Kqueue();

    [LibraryImport("libc", EntryPoint = "kevent", SetLastError = true)]
    private static partial int KeventChange(int queue, ref MacKevent change, int changeCount, nint events, int eventCount, nint timeout);

    [LibraryImport("libc", EntryPoint = "kevent", SetLastError = true)]
    private static partial int KeventWait(int queue, nint changes, int changeCount, ref MacKevent events, int eventCount, ref MacTimespec timeout);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int CloseDescriptor(int descriptor);

    [LibraryImport("libc", EntryPoint = "sysctlbyname", SetLastError = true)]
    private static partial int SysctlByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref int value, ref nuint size, nint newValue, nuint newLength);
#pragma warning restore RS0030
}
