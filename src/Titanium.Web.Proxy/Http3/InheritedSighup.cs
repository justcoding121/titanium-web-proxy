using System;
using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Undoes a SIGHUP ignore that this process inherited. The CLI compiles this file too, so both use one copy.
/// </summary>
internal static partial class InheritedSighup
{
    private const int SighupSignalNumber = 1;

    // struct sigaction is at most 152 bytes on the supported systems.
    private const int SigactionBufferSize = 256;
    private static readonly IntPtr SigIgnHandler = new(1);
    private static readonly IntPtr SigDflHandler = IntPtr.Zero;

    /// <summary>
    ///     nohup starts the process with SIGHUP ignored, and <see cref="PosixSignalRegistration" /> keeps an inherited
    ///     ignore without reporting failure. Read the current action without changing it via sigaction(SIGHUP, NULL, oldact)
    ///     and reset only an inherited SIG_IGN to SIG_DFL so a handler can be installed; any other disposition,
    ///     including a handler installed with signal flags and a mask, is left untouched. Call immediately before the
    ///     SIGHUP registration. From the reset until the registration succeeds SIGHUP has its default terminate action;
    ///     if the registration throws, that default action stays in effect and a later SIGHUP terminates the process.
    /// </summary>
    internal static void ResetIgnore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Span<byte> current = stackalloc byte[SigactionBufferSize];
        current.Clear();
        if (Sigaction(SighupSignalNumber, IntPtr.Zero, ref MemoryMarshal.GetReference(current)) != 0)
        {
            return;
        }

        // sa_handler is the first field of struct sigaction on Linux (glibc and musl) and macOS.
        if (MemoryMarshal.Read<IntPtr>(current) == SigIgnHandler)
        {
            _ = Signal(SighupSignalNumber, SigDflHandler);
        }
    }

    [LibraryImport("libc", EntryPoint = "sigaction", SetLastError = true)]
    private static partial int Sigaction(int signum, IntPtr act, ref byte oldact);

    [LibraryImport("libc", EntryPoint = "signal", SetLastError = true)]
    private static partial IntPtr Signal(int signum, IntPtr handler);
}
