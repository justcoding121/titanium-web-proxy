using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Linux <c>io_uring</c> capability probe. Callers decide when it runs.
/// A simulated <c>EPERM</c> or <c>ENOSYS</c> is a miss and is not cached. A real probe result is cached.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "The io_uring probe maps a ring the kernel owns. The mapping is released before the probe returns.")]
internal static unsafe class LinuxIoUringProbe // NOSONAR S6640 -- probe maps a kernel ring and unmaps it before returning.
{
    private static readonly System.Threading.Lock Gate = new();

    private static int _tcpState;

    private static int _tcpErrno = -1;

    private static int _udpState;

    private static int _udpErrno = -1;

    /// <summary>
    /// When <c>TITANIUM_IO_URING_SIMULATE</c> is <c>1</c> or <c>38</c>, setup is a miss and is not issued.
    /// </summary>
    internal static int SimulatedSetupErrno
    {
        get
        {
            string? raw = Environment.GetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE");
            return int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value) ? value : 0;
        }
    }

    internal static bool IsEnvRequested() =>
        OperatingSystem.IsLinux()
        && string.Equals(Environment.GetEnvironmentVariable("TITANIUM_IO_URING"), "1", StringComparison.Ordinal);

    /// <summary><c>TITANIUM_IO_URING=0</c> opts out of the TCP reactor. Unset does not.</summary>
    internal static bool IsEnvDisabled() =>
        string.Equals(Environment.GetEnvironmentVariable("TITANIUM_IO_URING"), "0", StringComparison.Ordinal);

    /// <summary>
    /// Runs the TCP loopback probe. Unset and <c>TITANIUM_IO_URING=1</c> both probe.
    /// <c>TITANIUM_IO_URING=0</c> is a miss and does not issue setup. A simulated miss is not cached.
    /// </summary>
    internal static bool TryProbeTcp()
    {
        if (IsEnvDisabled() || !OperatingSystem.IsLinux())
        {
            return false;
        }

        return EnsureTcp() == 0;
    }

    /// <summary>Runs the UDP loopback probe. A simulated miss returns false and is not cached.</summary>
    internal static bool TryProbeUdp()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        return EnsureUdp() == 0;
    }

    internal static int UdpPayloadOffset { get; private set; } = 16 + 128;

    internal static bool TcpReady => IsEnvRequested() && EnsureTcp() == 0;

    internal static bool UdpReady => TcpReady && EnsureUdp() == 0;

    /// <summary>Runs the setup-failure path for <paramref name="errno"/> without calling setup.</summary>
    internal static int ExerciseMiss(int errno)
    {
        if (!LinuxIoUringNative.IsSetupMiss(errno) && errno != 0)
        {
            return errno;
        }

        return errno == 0 ? 0 : errno;
    }

    internal static int CountDescriptors()
    {
        if (!Directory.Exists("/proc/self/fd"))
        {
            return -1;
        }

        try
        {
            return Directory.GetFiles("/proc/self/fd").Length;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (UnauthorizedAccessException)
        {
            return -1;
        }
    }

    internal static int RunIsolated(int simulatedErrno)
    {
        if (simulatedErrno != 0)
        {
            return simulatedErrno;
        }

        if (!OperatingSystem.IsLinux())
        {
            return LinuxIoUringNative.Enosys;
        }

        return RunTcp();
    }

    private static int EnsureTcp() => Ensure(ref _tcpState, ref _tcpErrno, RunTcp);

    private static int EnsureUdp() => Ensure(ref _udpState, ref _udpErrno, RunUdp);

    private static int Ensure(ref int state, ref int errno, Func<int> run)
    {
        int simulated = SimulatedSetupErrno;
        if (simulated != 0)
        {
            return simulated;
        }

        if (Volatile.Read(ref state) == 1)
        {
            return errno;
        }

        lock (Gate)
        {
            simulated = SimulatedSetupErrno;
            if (simulated != 0)
            {
                return simulated;
            }

            if (state == 1)
            {
                return errno;
            }

            errno = run();
            Volatile.Write(ref state, 1);
            return errno;
        }
    }

    private static int RunTcp()
    {
        IoUringRing? ring = null;
        Socket? listener = null;
        Socket? client = null;
        Socket? server = null;
        byte* sends = null;
        try
        {
            listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint!);
            server = listener.Accept();
            ring = IoUringRing.TryCreate(8, 4, 256, 1, out int errno);
            if (ring == null)
            {
                return errno == 0 ? LinuxIoUringNative.Einval : errno;
            }

            int serverFd = Descriptor(server);
            byte[] payload = [0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87];
            byte* recv = ring.Prepare();
            if (recv == null)
            {
                return LinuxIoUringNative.Enomem;
            }

            LinuxIoUringNative.PrepareRecv(recv, serverFd, ring.BufferLength, ring.Group, LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, 1, 1), true);
            if (ring.Submit(0, false) < 0)
            {
                return LinuxIoUringNative.Einval;
            }

            if (client.Send(payload) != payload.Length)
            {
                return LinuxIoUringNative.Epipe;
            }

            if (!Wait(ring, out _, out int result, out uint flags) || result != payload.Length || (flags & LinuxIoUringNative.CqeBuffer) == 0)
            {
                return LinuxIoUringNative.Einval;
            }

            ushort bid = (ushort)(flags >> LinuxIoUringNative.CqeBufferShift);
            if (bid >= ring.BufferCount || !Match(ring.BufferAddress(bid), payload))
            {
                return LinuxIoUringNative.Einval;
            }

            ring.Recycle(bid);
            sends = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(LinuxIoUringNative.Page, LinuxIoUringNative.Page);
            sends[0] = 1;
            sends[1] = 2;
            sends[2] = 3;
            sends[3] = 4;
            sends[4] = 5;
            sends[5] = 6;
            sends[6] = 7;
            sends[7] = 8;
            sends[8] = 9;
            return FinishTcpSends(ring, serverFd, sends);
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode == SocketError.Success ? LinuxIoUringNative.Einval : (int)ex.SocketErrorCode;
        }
        finally
        {
            if (sends != null)
            {
                System.Runtime.InteropServices.NativeMemory.AlignedFree(sends);
            }

            ring?.Dispose();
            server?.Dispose();
            client?.Dispose();
            listener?.Dispose();
        }
    }

    private static int FinishTcpSends(IoUringRing ring, int serverFd, byte* sends)
    {
        byte* first = ring.Prepare();
        byte* second = ring.Prepare();
        if (first == null || second == null)
        {
            return LinuxIoUringNative.Enomem;
        }

        LinuxIoUringNative.PrepareSend(first, serverFd, sends, 4, LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, 1, 1));
        LinuxIoUringNative.PrepareSend(second, serverFd, sends + 4, 5, LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, 1, 2));
        int submitted = ring.Submit(2, true);
        if (submitted < 2)
        {
            return LinuxIoUringNative.Einval;
        }

        return WaitTcpSends(ring);
    }

    private static int WaitTcpSends(IoUringRing ring)
    {
        int sendsDone = 0;
        int guard = 0;
        while (sendsDone < 2 && guard++ < 8)
        {
            while (ring.TryRead(out ulong userData, out int sent, out _))
            {
                LinuxIoUringNative.Unpack(userData, out int kind, out _, out _);
                if (kind == LinuxIoUringNative.KindSend && sent > 0)
                {
                    sendsDone++;
                }
            }

            if (sendsDone < 2)
            {
                _ = ring.Submit(1, true);
            }
        }

        return sendsDone == 2 ? 0 : LinuxIoUringNative.Einval;
    }

    private static int RunUdp()
    {
        IoUringRing? ring = null;
        Socket? left = null;
        Socket? right = null;
        byte* message = null;
        try
        {
            left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            ring = IoUringRing.TryCreate(8, 4, 2048, 1, out int errno);
            if (ring == null)
            {
                return errno == 0 ? LinuxIoUringNative.Einval : errno;
            }

            message = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(LinuxIoUringNative.Page, LinuxIoUringNative.Page);
            new Span<byte>(message, 64).Clear();
            *(uint*)(message + 8) = 128;
            byte* sqe = ring.Prepare();
            if (sqe == null)
            {
                return LinuxIoUringNative.Enomem;
            }

            LinuxIoUringNative.PrepareRecvMsg(sqe, Descriptor(left), message, ring.Group, LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecvMsg, 1, 1));
            if (ring.Submit(0, false) < 0)
            {
                return LinuxIoUringNative.Einval;
            }

            byte[] payload = [0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6, 0x17, 0x28];
            if (right.SendTo(payload, left.LocalEndPoint!) != payload.Length)
            {
                return LinuxIoUringNative.Epipe;
            }

            if (!Wait(ring, out _, out int result, out uint flags) || result <= 0 || (flags & LinuxIoUringNative.CqeBuffer) == 0)
            {
                return LinuxIoUringNative.Einval;
            }

            ushort bid = (ushort)(flags >> LinuxIoUringNative.CqeBufferShift);
            if (bid >= ring.BufferCount)
            {
                return LinuxIoUringNative.Einval;
            }

            byte* buffer = ring.BufferAddress(bid);
            int found = -1;
            int limit = ring.BufferLength - payload.Length;
            for (int i = 0; i <= limit; i++)
            {
                if (Match(buffer + i, payload))
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
            {
                return LinuxIoUringNative.Einval;
            }

            UdpPayloadOffset = found;
            ring.Recycle(bid);
            return 0;
        }
        catch (SocketException ex)
        {
            return (int)ex.SocketErrorCode;
        }
        finally
        {
            if (message != null)
            {
                System.Runtime.InteropServices.NativeMemory.AlignedFree(message);
            }

            ring?.Dispose();
            left?.Dispose();
            right?.Dispose();
        }
    }

    private static bool Wait(IoUringRing ring, out ulong userData, out int result, out uint flags)
    {
        for (int i = 0; i < 20; i++)
        {
            if (ring.TryRead(out userData, out result, out flags))
            {
                return true;
            }

            int entered = ring.Submit(1, true);
            if (entered < 0 && entered != -LinuxIoUringNative.Eintr)
            {
                break;
            }

            if (ring.TryRead(out userData, out result, out flags))
            {
                return true;
            }
        }

        userData = 0;
        result = 0;
        flags = 0;
        return false;
    }

    private static int Descriptor(Socket socket)
    {
        return socket.Handle.ToInt32();
    }

    private static bool Match(byte* source, byte[] payload)
    {
        for (int i = 0; i < payload.Length; i++)
        {
            if (source[i] != payload[i])
            {
                return false;
            }
        }

        return true;
    }
}
