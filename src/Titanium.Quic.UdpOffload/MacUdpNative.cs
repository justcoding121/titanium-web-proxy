using System;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Darwin <c>sendto</c> and <c>recvfrom</c>. The managed QUIC assembly does not P/Invoke, so the
/// syscall sits with the other UDP offload imports.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "sendto and recvfrom write into caller-sized spans. The pointers do not escape the call.")]
internal static unsafe partial class MacUdpNative // NOSONAR S6640 -- sendto and recvfrom use caller-sized spans.
{
    internal static int Send(int fd, ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> address, int flags, out int error)
    {
        fixed (byte* payload = datagram)
        fixed (byte* name = address)
        {
            nint result = sendto(fd, payload, (nuint)datagram.Length, flags, name, (uint)address.Length);
            error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
            return result < 0 ? -1 : (int)result;
        }
    }

    internal static int Receive(int fd, Span<byte> buffer, Span<byte> rawAddress, int flags, out int addressLength, out int error)
    {
        uint fromLength = (uint)rawAddress.Length;
        fixed (byte* payload = buffer)
        fixed (byte* name = rawAddress)
        {
            nint result = recvfrom(fd, payload, (nuint)buffer.Length, flags, name, &fromLength);
            addressLength = (int)fromLength;
            error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
            return result < 0 ? -1 : (int)result;
        }
    }

#pragma warning disable RS0030
    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sendto", SetLastError = true)]
    private static partial nint sendto(int socket, byte* buffer, nuint length, int flags, byte* to, uint toLength);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "recvfrom", SetLastError = true)]
    private static partial nint recvfrom(int socket, byte* buffer, nuint length, int flags, byte* from, uint* fromLength);
#pragma warning restore RS0030
}
