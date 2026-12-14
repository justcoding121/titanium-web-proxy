using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.Helpers;

internal static class TcpHelper
{
    /// <summary>
    ///     Gets the process id by local port number on the current OS.
    /// </summary>
    /// <returns>Process id, or 0 when not found.</returns>
    internal static int GetProcessIdByLocalPort(AddressFamily addressFamily, int localPort)
    {
        if (RunTime.IsWindows)
        {
            return GetProcessIdByLocalPortWindows(addressFamily, localPort);
        }

        if (RunTime.IsLinux)
        {
            return GetProcessIdByLocalPortLinux(addressFamily, localPort);
        }

        if (RunTime.IsMac)
        {
            return GetProcessIdByLocalPortMac(addressFamily, localPort);
        }

        return 0;
    }

    private static unsafe int GetProcessIdByLocalPortWindows(AddressFamily addressFamily, int localPort) // NOSONAR S6640
    {
        var tcpTable = IntPtr.Zero;
        var tcpTableLength = 0;

        var addressFamilyValue =
            addressFamily == AddressFamily.InterNetwork ? NativeMethods.AfInet : NativeMethods.AfInet6;
        const int allPid = (int)NativeMethods.TcpTableType.OwnerPidAll;

        if (NativeMethods.GetExtendedTcpTable(tcpTable, ref tcpTableLength, false, addressFamilyValue, allPid, 0) != 0)
            try
            {
                tcpTable = Marshal.AllocHGlobal(tcpTableLength);
                // bOrder false: a port match does not need a sorted table, and sorting the OS TCP
                // table on every lookup dominates this call on a busy host.
                if (NativeMethods.GetExtendedTcpTable(tcpTable, ref tcpTableLength, false, addressFamilyValue, allPid,
                        0) == 0)
                {
                    var rowCount = *(int*)tcpTable;
                    var portInNetworkByteOrder = ToNetworkByteOrder((uint)localPort);

                    if (addressFamily == AddressFamily.InterNetwork)
                    {
                        var rowPtr = (NativeMethods.TcpRow*)(tcpTable + 4);

                        for (var i = 0; i < rowCount; ++i)
                        {
                            if (rowPtr->localPort == portInNetworkByteOrder) return rowPtr->owningPid;

                            rowPtr++;
                        }
                    }
                    else
                    {
                        var rowPtr = (NativeMethods.Tcp6Row*)(tcpTable + 4);

                        for (var i = 0; i < rowCount; ++i)
                        {
                            if (rowPtr->localPort == portInNetworkByteOrder) return rowPtr->owningPid;

                            rowPtr++;
                        }
                    }
                }
            }
            finally
            {
                if (tcpTable != IntPtr.Zero) Marshal.FreeHGlobal(tcpTable);
            }

        return 0;
    }

    private static int GetProcessIdByLocalPortLinux(AddressFamily addressFamily, int localPort)
    {
        // A listener bound to IPAddress.Any is usually a dual-stack IPv6 socket, so an IPv4 browser
        // connection appears in /proc/net/tcp6 as an IPv4-mapped address (::ffff:127.0.0.1) while the
        // accepted socket still reports AddressFamily.InterNetwork. Reading only the family's own table
        // then never finds the port and the Process column stays empty for every CONNECT. Prefer the
        // matching table, and open the other one only when that table has no live row. TIME_WAIT and
        // CLOSE are consulted after live rows so /proc/*/fd is not walked for a dead socket first.
        var preferV4 = addressFamily == AddressFamily.InterNetwork;
        var primary = preferV4 ? "/proc/net/tcp" : "/proc/net/tcp6";
        var secondary = preferV4 ? "/proc/net/tcp6" : "/proc/net/tcp";
        return ResolveLinuxProcessId(localPort, ReadLinuxProcNetFile(primary), ReadLinuxProcNetFile(secondary),
            static inode => LinuxProcNetTcp.FindProcessIdByInode(inode));
    }

    /// <summary>
    ///     Resolves <paramref name="localPort"/> from already-loaded tcp tables.
    ///     <paramref name="primaryTable"/> is the address family that was requested.
    ///     A live row (anything other than TIME_WAIT or CLOSE) wins inside a table, and the secondary
    ///     table is used only when the primary table has no live match. The inode walk runs once.
    /// </summary>
    internal static int ResolveLinuxProcessId(int localPort, string? primaryTable, string? secondaryTable,
        Func<long, int> resolveInode)
    {
        if (TryLiveLinuxInode(primaryTable, localPort, out var inode)
            || TryLiveLinuxInode(secondaryTable, localPort, out inode)
            || TryAnyLinuxInode(primaryTable, localPort, out inode)
            || TryAnyLinuxInode(secondaryTable, localPort, out inode))
            return resolveInode(inode);

        return 0;
    }

    private static bool TryLiveLinuxInode(string? table, int localPort, out long inode)
    {
        inode = 0;
        return !string.IsNullOrEmpty(table)
               && LinuxProcNetTcp.TryFindPreferredInode(table, localPort, out inode, out var live)
               && live;
    }

    private static bool TryAnyLinuxInode(string? table, int localPort, out long inode)
    {
        inode = 0;
        return !string.IsNullOrEmpty(table)
               && LinuxProcNetTcp.TryFindPreferredInode(table, localPort, out inode, out _);
    }

    private static string? ReadLinuxProcNetFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("macos")]
    private static int GetProcessIdByLocalPortMac(AddressFamily addressFamily, int localPort) // NOSONAR S3776 -- macOS sysctl walk; splitting would not change Inspector-only cost.
    {
        var expectedFamily = addressFamily == AddressFamily.InterNetwork
            ? NativeMethods.DarwinAfInet
            : NativeMethods.DarwinAfInet6;

        int listBytes;
        try
        {
            listBytes = NativeMethods.ProcListPids(NativeMethods.ProcAllPids, 0, null, 0);
        }
        catch
        {
            return 0;
        }

        if (listBytes <= 0)
        {
            return 0;
        }

        var pids = new int[listBytes / sizeof(int)];
        listBytes = NativeMethods.ProcListPids(NativeMethods.ProcAllPids, 0, pids, listBytes);
        if (listBytes <= 0)
        {
            return 0;
        }

        var pidCount = listBytes / sizeof(int);
        var socketInfo = new byte[NativeMethods.SocketFdInfoSize];

        for (var i = 0; i < pidCount; i++)
        {
            var pid = pids[i];
            if (pid <= 0)
            {
                continue;
            }

            int fdBytes;
            try
            {
                fdBytes = NativeMethods.ProcPidInfo(pid, NativeMethods.ProcPidListFds, 0, null, 0);
            }
            catch
            {
                continue;
            }

            if (fdBytes <= 0)
            {
                continue;
            }

            var fdBuffer = new byte[fdBytes];
            fdBytes = NativeMethods.ProcPidInfo(pid, NativeMethods.ProcPidListFds, 0, fdBuffer, fdBytes);
            if (fdBytes <= 0)
            {
                continue;
            }

            var fdCount = fdBytes / NativeMethods.ProcFdInfoSize;
            for (var f = 0; f < fdCount; f++)
            {
                var offset = f * NativeMethods.ProcFdInfoSize;
                var fd = BinaryPrimitives.ReadInt32LittleEndian(fdBuffer.AsSpan(offset, 4));
                var fdType = BinaryPrimitives.ReadUInt32LittleEndian(fdBuffer.AsSpan(offset + 4, 4));
                if (fdType != NativeMethods.ProxFdTypeSocket)
                {
                    continue;
                }

                int written;
                try
                {
                    written = NativeMethods.ProcPidFdInfo(pid, fd, NativeMethods.ProcPidFdSocketInfo, socketInfo,
                        NativeMethods.SocketFdInfoSize);
                }
                catch
                {
                    continue;
                }

                if (written < NativeMethods.SocketFdInfoSize)
                {
                    continue;
                }

                var soiKind = BinaryPrimitives.ReadInt32LittleEndian(
                    socketInfo.AsSpan(NativeMethods.SocketFdInfoOffsetSoiKind, 4));
                if (soiKind != NativeMethods.SockInfoTcp)
                {
                    continue;
                }

                var soiProtocol = BinaryPrimitives.ReadInt32LittleEndian(
                    socketInfo.AsSpan(NativeMethods.SocketFdInfoOffsetSoiProtocol, 4));
                if (soiProtocol != NativeMethods.IpProtoTcp)
                {
                    continue;
                }

                var soiFamily = BinaryPrimitives.ReadInt32LittleEndian(
                    socketInfo.AsSpan(NativeMethods.SocketFdInfoOffsetSoiFamily, 4));
                if (soiFamily != expectedFamily)
                {
                    continue;
                }

                var lportNet = BinaryPrimitives.ReadInt32LittleEndian(
                    socketInfo.AsSpan(NativeMethods.SocketFdInfoOffsetInsiLport, 4));
                var port = System.Net.IPAddress.NetworkToHostOrder(unchecked((short)lportNet)) & 0xFFFF;
                if (port == localPort)
                {
                    return pid;
                }
            }
        }

        return 0;
    }

    /// <summary>
    ///     Converts 32-bit integer from native byte order (little-endian)
    ///     to network byte order for port,
    ///     switches 0th and 1st bytes, and 2nd and 3rd bytes
    /// </summary>
    private static uint ToNetworkByteOrder(uint port)
    {
        return ((port >> 8) & 0x00FF00FFu) | ((port << 8) & 0xFF00FF00u);
    }

    /// <summary>
    ///     relays the input clientStream to the server at the specified host name and port with the given httpCmd and headers
    ///     as prefix
    ///     Useful for websocket requests
    ///     Task-based Asynchronous Pattern
    /// </summary>
    private static async Task SendRawTap(Stream clientStream, Stream serverStream, IBufferPool bufferPool,
        Action<byte[], int, int>? onDataSend, Action<byte[], int, int>? onDataReceive,
        CancellationTokenSource cancellationTokenSource)
    {
        // Now async relay all server=>client & client=>server data
        var sendRelay =
            clientStream.CopyToAsync(serverStream, onDataSend, bufferPool, cancellationTokenSource.Token).AsTask();
        var receiveRelay =
            serverStream.CopyToAsync(clientStream, onDataReceive, bufferPool, cancellationTokenSource.Token).AsTask();

        await Task.WhenAny(sendRelay, receiveRelay);
        await cancellationTokenSource.CancelAsync();

        await Task.WhenAll(sendRelay, receiveRelay);
    }

    /// <summary>
    ///     relays the input clientStream to the server at the specified host name and port with the given httpCmd and headers
    ///     as prefix
    ///     Useful for websocket requests
    /// </summary>
    /// <summary>Echo buffer for a WebSocket upgrade tunnel. Bulk CONNECT relays keep 16 KiB.</summary>
    internal const int WebSocketEchoBytes = 4 * 1024;

    internal static Task SendRaw(Stream clientStream, Stream serverStream, IBufferPool bufferPool,
        Action<byte[], int, int>? onDataSend, Action<byte[], int, int>? onDataReceive,
        CancellationTokenSource cancellationTokenSource,
        ILogger logger,
        int copyBufferBytes = 16 * 1024)
    {
        if (onDataSend is null && onDataReceive is null)
            return SendRawNoTap(clientStream, serverStream, cancellationTokenSource, copyBufferBytes);

        // Preserve the legacy APM callback path for callers that still use Begin/End methods.
        return SendRawTap(clientStream, serverStream, bufferPool, onDataSend, onDataReceive,
            cancellationTokenSource);
    }

    private static async Task SendRawNoTap(Stream clientStream, Stream serverStream,
        CancellationTokenSource cancellationTokenSource, int copyBufferBytes)
    {
        var sendRelay = clientStream.CopyToNoTapAsync(serverStream, cancellationTokenSource.Token, copyBufferBytes).AsTask();
        var receiveRelay = serverStream.CopyToNoTapAsync(clientStream, cancellationTokenSource.Token, copyBufferBytes).AsTask();
        await Task.WhenAny(sendRelay, receiveRelay).ConfigureAwait(false);
        await cancellationTokenSource.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(sendRelay, receiveRelay).ConfigureAwait(false);
    }
}
