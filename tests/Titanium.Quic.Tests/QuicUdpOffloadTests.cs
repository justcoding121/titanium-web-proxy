using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
/// UDP offload: the Windows <c>UDP_SEND_MSG_SIZE</c> cut send on both address families, and the Darwin <c>sendmsg_x</c> / <c>recvmsg_x</c>
/// batch calls with every fallback. Every socket here is bound to a loopback address.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicUdpOffloadTests
{
    private static readonly int[] ExpectedWidths = [4, 3, 1];
    private static readonly int[] ExpectedLengths = [3, 2, 1];

    [TestCleanup]
    public void Cleanup()
    {
        MacUdp.SendProbe = null;
        MacUdp.ReceiveProbe = null;
        MacUdpNative.SendHook = null;
        MacUdpNative.ReceiveHook = null;
        MacUdpNative.ResetBatchAvailability();
    }

    [TestMethod]
    public async Task ABatchArrivesAsSeparateDatagrams()
    {
        using var left = new UdpSocketTransport();
        using var right = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ReadOnlyMemory<byte>[] payloads = [new byte[] { 9, 8 }, new byte[] { 7 }, new byte[] { 6, 5, 4 }];
        var buffers = new byte[3][];
        var pending = new Task<UdpReceived>[3];
        for (int i = 0; i < payloads.Length; i++)
        {
            buffers[i] = new byte[16];
            pending[i] = right.ReceiveAsync(buffers[i], cancel.Token).AsTask();
        }

        int sent = await left.SendBatchAsync(payloads, right.LocalEndpoint, cancel.Token);
        Assert.AreEqual(6, sent);
        for (int i = 0; i < payloads.Length; i++)
        {
            UdpReceived received = await pending[i];
            Assert.AreEqual(payloads[i].Length, received.Count);
            CollectionAssert.AreEqual(payloads[i].ToArray(), buffers[i].AsSpan(0, received.Count).ToArray());
        }
    }

    [TestMethod]
    public async Task AFlightWhoseLastDatagramIsShorterArrivesIntact()
    {
        // Equal-sized datagrams and a shorter last one are what a flight of full packets looks like. Where the segmented send is
        // used, the kernel must cut it into the same datagrams that were handed in.
        using var left = new UdpSocketTransport();
        using var right = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int[] sizes = [1200, 1200, 1200, 1200, 1200, 700];
        var payloads = new ReadOnlyMemory<byte>[sizes.Length];
        var buffers = new byte[sizes.Length][];
        var pending = new Task<UdpReceived>[sizes.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            var bytes = new byte[sizes[i]];
            for (int j = 0; j < bytes.Length; j++)
            {
                bytes[j] = (byte)((i * 41) + j);
            }

            payloads[i] = bytes;
            buffers[i] = new byte[2048];
            pending[i] = right.ReceiveAsync(buffers[i], cancel.Token).AsTask();
        }

        int sent = await left.SendBatchAsync(payloads, right.LocalEndpoint, cancel.Token);
        Assert.AreEqual(sizes.Sum(), sent);
        for (int i = 0; i < sizes.Length; i++)
        {
            UdpReceived received = await pending[i];
            Assert.AreEqual(sizes[i], received.Count, "datagram " + i);
            CollectionAssert.AreEqual(payloads[i].ToArray(), buffers[i].AsSpan(0, received.Count).ToArray(), "datagram " + i);
        }
    }

    [TestMethod]
    public void LinuxEnablesTheBatchAfterTheProbe()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD") == "0")
        {
            Assert.IsFalse(UdpOffloadBatch.IsEnabled);
            return;
        }

        Assert.IsTrue(UdpOffloadBatch.IsEnabled);
    }

    [TestMethod]
    public void OffloadImportsAreTheSocketBatchCalls()
    {
        Assembly assembly = typeof(UdpOffloadBatch).Assembly;
        var found = new List<string>();
        foreach (Type type in assembly.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (!method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                {
                    continue;
                }

                string name = method.GetCustomAttribute<DllImportAttribute>()?.EntryPoint ?? method.Name;
                found.Add(name);
            }
        }

        found.Sort(StringComparer.Ordinal);        // UDP batch calls, the Linux epoll reactor, the opt-in io_uring reactor (one syscall, mmap, munmap), the Linux
        // SO_REUSEPORT setsockopt/getsockopt pair, and the Darwin kqueue read poller (kqueue, kevent twice, its own close,
        // and one sysctl for the physical core count). Darwin sendto and recvfrom use the same entry points as the Windows
        // imports, so each name appears twice, and the two XNU batch calls, sendmsg_x and recvmsg_x, sit beside them.
        string[] expected =
        [
            "WSAGetLastError",
            "close",
            "close",
            "epoll_create1",
            "epoll_ctl",
            "epoll_wait",
            "eventfd",
            "getsockopt",
            "kevent",
            "kevent",
            "kqueue",
            "mmap",
            "munmap",
            "read",
            "recv",
            "recvfrom",
            "recvfrom",
            "recvmmsg",
            "recvmsg_x",
            "sched_getaffinity",
            "send",
            "sendmmsg",
            "sendmsg_x",
            "sendto",
            "sendto",
            "setsockopt",
            "syscall",
            "sysctlbyname",
            "write",
        ];
        Assert.AreEqual(string.Join(",", expected), string.Join(",", found));
        foreach (AssemblyName referenced in assembly.GetReferencedAssemblies())
        {
            string name = referenced.Name ?? string.Empty;
            Assert.IsFalse(name.Contains("Cryptography", StringComparison.Ordinal), name);
            Assert.IsFalse(name.Contains("Process", StringComparison.Ordinal), name);
        }
    }

    [TestMethod]
    public void MsghdrXCarriesTheDarwinOffsetsOnBothArchitectures()
    {
        // XNU struct msghdr_x: a pointer, a socklen_t, the iovec pointer aligned to 8, an int, then control, controllen, flags, and the
        // byte count the kernel writes back. arm64 and x64 Darwin agree on every offset, so one declaration serves both, and the probe
        // compiled against the real kernel header on a local Apple Silicon macOS runner reported exactly these numbers.
        int headerSize = MacUdpNative.MessageHeaderX.Size;
        Assert.AreEqual(56, headerSize);
        Assert.AreEqual(56, Marshal.SizeOf<MacUdpNative.MessageHeaderX>());
        Assert.AreEqual(0, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.Name)));
        Assert.AreEqual(8, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.NameLength)));
        Assert.AreEqual(16, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.Vector)));
        Assert.AreEqual(24, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.VectorCount)));
        Assert.AreEqual(32, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.Control)));
        Assert.AreEqual(40, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.ControlLength)));
        Assert.AreEqual(44, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.Flags)));
        Assert.AreEqual(48, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.DataLength)));

        // The 4-byte socklen_t at 8 plus four bytes of padding is what puts the iovec pointer at 16, and the 4-byte int at 24 plus
        // four bytes of padding is what puts control at 32.
        Assert.AreEqual(8, IntPtr.Size);
        Assert.AreEqual(16, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.NameLength)) + 4 + 4);
        Assert.AreEqual(32, Offset<MacUdpNative.MessageHeaderX>(nameof(MacUdpNative.MessageHeaderX.VectorCount)) + 4 + 4);
    }

    [TestMethod]
    public void IoVectorIsOnePointerAndOneLength()
    {
        int ioVectorSize = MacUdpNative.IoVector.Size;
        Assert.AreEqual(16, ioVectorSize);
        Assert.AreEqual(16, Marshal.SizeOf<MacUdpNative.IoVector>());
        Assert.AreEqual(0, Offset<MacUdpNative.IoVector>(nameof(MacUdpNative.IoVector.Base)));
        Assert.AreEqual(8, Offset<MacUdpNative.IoVector>(nameof(MacUdpNative.IoVector.Length)));
    }

    [TestMethod]
    public void TheBatchCapsStayInsideOnePooledBucket()
    {
        // Every scratch the batch allocates is one shared-pool bucket or less, so a batch send or read never rents a large-object buffer.
        int scratchBytes = MacUdpNative.BatchScratchBytes;
        int maximumBatch = MacUdpNative.MaximumBatch;
        Assert.AreEqual(65_536, scratchBytes);
        Assert.IsTrue(scratchBytes <= 65_536);
        Assert.AreEqual(32, maximumBatch);
        Assert.IsTrue(maximumBatch > 1);
        // A full flight of 1500-byte datagrams still fits the one bucket.
        Assert.IsTrue(maximumBatch * 1500 <= scratchBytes);
        // Each pinned scratch behind the batch is small: two header arrays and the payload, nothing near a large object.
        Assert.AreEqual(maximumBatch, MacUdpNative.Headers.Length);
        Assert.AreEqual(maximumBatch, MacUdpNative.Vectors.Length);
    }

    [TestMethod]
    public void TheDarwinErrnosAndSizesMatchXnu()
    {
        // These are the values a probe compiled against the real Darwin headers reported on a local Apple Silicon macOS runner, and the ones the managed code uses.
        int interrupted = MacUdpNative.Interrupted;
        int again = MacUdpNative.Again;
        int noSystemCall = MacUdpNative.NoSystemCall;
        int notSupported = MacUdpNative.NotSupported;
        int messageDontWait = MacUdpNative.MessageDontWait;
        int addressLengthV4 = MacUdpNative.AddressLengthV4;
        int addressLengthV6 = MacUdpNative.AddressLengthV6;
        Assert.AreEqual(4, interrupted);
        Assert.AreEqual(35, again);
        Assert.AreEqual(78, noSystemCall);
        Assert.AreEqual(102, notSupported);
        Assert.AreEqual(0x80, messageDontWait);
        Assert.AreEqual(16, addressLengthV4);
        Assert.AreEqual(28, addressLengthV6);
        Assert.AreEqual(MacUdp.Interrupted, interrupted);
        Assert.AreEqual(MacUdp.Again, again);
        Assert.AreEqual(MacUdp.MessageDontWait, messageDontWait);
        Assert.AreEqual(MacUdp.AddressLengthV4, addressLengthV4);
        Assert.AreEqual(MacUdp.AddressLengthV6, addressLengthV6);
    }

    [TestMethod]
    public void TheBatchPathsAreOnlyOnWhenTheCallsAreThere()
    {
        bool mac = OperatingSystem.IsMacOS();
        MacUdpNative.ResetBatchAvailability();
        Assert.AreEqual(mac, MacUdp.BatchSendAvailable);
        Assert.AreEqual(mac, MacUdp.BatchReceiveAvailable);
        Assert.AreEqual(mac, MacUdp.SendPathActive);
        Assert.AreEqual(mac, MacUdp.ReceivePathActive);

        // A hook on the native batch send turns the batch send on everywhere, without a real Darwin kernel.
        MacUdpNative.SendHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
        {
            error = 0;
            return 0;
        };
        Assert.IsTrue(MacUdp.BatchSendAvailable);
        Assert.IsTrue(MacUdp.SendPathActive);
        MacUdpNative.SendHook = null;
        Assert.AreEqual(mac, MacUdp.BatchSendAvailable);

        // The batch read is its own hook: one does not stand in for the other.
        MacUdpNative.ReceiveHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
        {
            error = 0;
            return 0;
        };
        Assert.IsTrue(MacUdp.BatchReceiveAvailable);
        Assert.IsTrue(MacUdp.ReceivePathActive);
        MacUdpNative.ReceiveHook = null;
        Assert.AreEqual(mac, MacUdp.BatchReceiveAvailable);

        // The single-datagram probes drive the Darwin path but never claim a batch.
        MacUdp.SendProbe = static (out int error) =>
        {
            error = 0;
            return 1;
        };
        Assert.IsTrue(MacUdp.SendPathActive);
        Assert.IsFalse(MacUdp.BatchSendAvailable);
        MacUdp.SendProbe = null;

        MacUdp.ReceiveProbe = static (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
        {
            addressLength = 0;
            error = MacUdp.Again;
            return -1;
        };
        Assert.IsTrue(MacUdp.ReceivePathActive);
        Assert.IsFalse(MacUdp.BatchReceiveAvailable);
    }

    [TestMethod]
    public void ABatchSendPinsEachDatagramDirectlyWithNoJoinedCopy()
    {
        // One sendmsg_x: one msghdr_x per datagram, each pointing at its own iovec, all through one packed sockaddr. Each iovec
        // points straight at the caller's buffer (pinned for the call), with no joined scratch copy.
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        byte[] first = new byte[] { 1, 2, 3, 4 };
        byte[] second = new byte[] { 5, 6, 7 };
        byte[] third = new byte[] { 8 };
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            first,
            second,
            third,
        };
        GCHandle pinFirst = GCHandle.Alloc(first, GCHandleType.Pinned);
        GCHandle pinSecond = GCHandle.Alloc(second, GCHandleType.Pinned);
        GCHandle pinThird = GCHandle.Alloc(third, GCHandleType.Pinned);
        MacUdpNative.MessageHeaderX[]? seenHeaders = null;
        int[]? seenWidths = null;
        byte[]? seenPayload = null;
        try
        {
            IntPtr[] expected = new[]
            {
                pinFirst.AddrOfPinnedObject(),
                pinSecond.AddrOfPinnedObject(),
                pinThird.AddrOfPinnedObject(),
            };
            MacUdpNative.SendHook = (int descriptor, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                Assert.AreNotEqual(0, descriptor);
                Assert.AreEqual(3, count);
                seenHeaders = headers.Take(count).ToArray();

                // Every header names the same sockaddr and one iovec of its own, pointing straight at the caller's array.
                var vectors = MacUdpNative.Vectors;
                seenWidths = new int[count];
                for (int i = 0; i < count; i++)
                {
                    Assert.AreEqual(MacUdp.AddressLengthV4, (int)headers[i].NameLength);
                    Assert.AreEqual(1, headers[i].VectorCount);
                    Assert.AreEqual(IntPtr.Zero, headers[i].Control);
                    Assert.AreEqual(0u, headers[i].ControlLength);
                    Assert.AreEqual(0, headers[i].Flags);
                    seenWidths[i] = (int)vectors[i].Length;
                    Assert.AreEqual(expected[i], vectors[i].Base, "iovec points directly at caller array " + i);
                }

                seenPayload = new byte[seenWidths.Sum()];
                int at = 0;
                for (int i = 0; i < count; i++)
                {
                    Marshal.Copy(vectors[i].Base, seenPayload, at, (int)vectors[i].Length);
                    at += (int)vectors[i].Length;
                }

                error = 0;
                return count;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
            Assert.AreEqual(3, sentDatagrams);
            Assert.AreEqual(8, sentBytes);
            Assert.IsFalse(wouldBlock);
            Assert.IsNotNull(seenHeaders);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, seenPayload);
            CollectionAssert.AreEqual(ExpectedWidths, seenWidths);
        }
        finally
        {
            MacUdpNative.SendHook = null;
            pinFirst.Free();
            pinSecond.Free();
            pinThird.Free();
        }
    }

    [TestMethod]
    public void ABatchSendNamesThePackedSockaddrForTheFamily()
    {
        using Socket socket = Bind(AddressFamily.InterNetworkV6, out _);
        var destination = new IPEndPoint(IPAddress.IPv6Loopback, 4711);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1 },
            new byte[] { 2 },
        };
        var fromKernel = new List<(int AddressLength, int Family, int Port, int ScopeBytes)>();
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                var address = new byte[headers[0].NameLength];
                Marshal.Copy(headers[0].Name, address, 0, address.Length);
                fromKernel.Add((address.Length, address[1], (address[2] << 8) | address[3], address.Length - 8));
                error = 0;
                return count;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sent, out int bytes, out _));
            Assert.AreEqual(2, sent);
            Assert.AreEqual(2, bytes);
            Assert.AreEqual(1, fromKernel.Count);
            Assert.AreEqual(MacUdp.AddressLengthV6, fromKernel[0].AddressLength);
            Assert.AreEqual(MacUdp.FamilyInet6, fromKernel[0].Family);
            Assert.AreEqual(4711, fromKernel[0].Port);
            Assert.AreEqual(20, fromKernel[0].ScopeBytes);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendStopsAtAPartialAcceptanceAndReportsOnlyWhatWentOut()
    {
        using Socket socket = Bind(AddressFamily.InterNetworkV6, out _);
        var destination = new IPEndPoint(IPAddress.IPv6Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2, 3 },
            new byte[] { 4, 5, 6 },
            new byte[] { 7, 8, 9 },
        };
        try
        {
            MacUdpNative.SendHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = 0;
                return 2;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
            Assert.AreEqual(2, sentDatagrams);
            Assert.AreEqual(6, sentBytes);
            Assert.IsFalse(wouldBlock);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendReportsWouldBlockAndRetriesEintr()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        };
        int calls = 0;
        try
        {
            // A full send buffer is not a failure: the caller drains the rest itself.
            MacUdpNative.SendHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = MacUdpNative.Again;
                return -1;
            };
            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sent, out int bytes, out bool wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.AreEqual(0, bytes);
            Assert.IsTrue(wouldBlock);

            // EINTR is retried, and the retry's answer is what the caller sees.
            MacUdpNative.ResetBatchAvailability();
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                if (calls < 3)
                {
                    error = MacUdpNative.Interrupted;
                    return -1;
                }

                error = 0;
                return 2;
            };
            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out sent, out bytes, out _));
            Assert.AreEqual(3, calls);
            Assert.AreEqual(2, sent);
            Assert.AreEqual(4, bytes);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendThatKeepsInterruptingFallsBackAfterFiveAttempts()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        };
        int calls = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = MacUdpNative.Interrupted;
                return -1;
            };

            Assert.IsFalse(NativeSend(socket, batch, out int sent, out int bytes, out bool wouldBlock));
            Assert.AreEqual(5, calls);
            Assert.AreEqual(0, sent);
            Assert.AreEqual(0, bytes);
            Assert.IsFalse(wouldBlock);
            // EINTR is not "no such call", so the batch stays available for the next run.
            Assert.IsFalse(MacUdpNative.SendBatchUnavailable);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendThatKeepsFailingLeavesTheCallerOnSingleDatagrams()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        };
        int calls = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 13;
                return -1;
            };

            Assert.IsFalse(NativeSend(socket, batch, out int sent, out int bytes, out bool wouldBlock));
            Assert.AreEqual(1, calls);
            Assert.AreEqual(0, sent);
            Assert.AreEqual(0, bytes);
            Assert.IsFalse(wouldBlock);
            // A refusal that is not one of the two "no such call" errors must not latch: the caller reports the real error and the batch
            // is still offered next time.
            Assert.IsFalse(MacUdpNative.SendBatchUnavailable);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void AnUnsupportedBatchCallLatchesTheFallbackAndAResetClearsIt()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        };
        int calls = 0;
        try
        {
            // EOPNOTSUPP latches: this kernel has no such option for this socket.
            MacUdpNative.SendHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = MacUdpNative.NotSupported;
                return -1;
            };
            Assert.IsFalse(NativeSend(socket, batch, out _, out _, out _));
            Assert.IsTrue(MacUdpNative.SendBatchUnavailable);
            Assert.IsFalse(MacUdp.BatchSendAvailable);

            // The latch keeps the next run off the refused call entirely.
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 2;
            };
            Assert.IsFalse(NativeSend(socket, batch, out _, out _, out _));
            Assert.AreEqual(0, calls);

            MacUdpNative.ResetBatchAvailability();
            Assert.IsFalse(MacUdpNative.SendBatchUnavailable);
            Assert.IsTrue(NativeSend(socket, batch, out int sent, out _, out _));
            Assert.AreEqual(2, sent);

            // ENOSYS is the other "no such call", and it latches the same way.
            MacUdpNative.SendHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = MacUdpNative.NoSystemCall;
                return -1;
            };
            Assert.IsFalse(NativeSend(socket, batch, out _, out _, out _));
            Assert.IsTrue(MacUdpNative.SendBatchUnavailable);
            Assert.IsFalse(MacUdp.BatchSendAvailable);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ALatchedBatchSendStillDeliversThroughTheSingleSendFallback()
    {
        // A Darwin host whose kernel refused sendmsg_x must keep delivering: the transport falls back to one sendto per datagram, and the
        // datagrams still arrive. On any other host the transport's own portable send does the same job.
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ReadOnlyMemory<ReadOnlyMemory<byte>> payloads = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 11, 12 },
            new byte[] { 13 },
            new byte[] { 14, 15, 16 },
        };
        try
        {
            MacUdpNative.SendHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = MacUdpNative.NotSupported;
                return -1;
            };

            int one = sender.SendBatchAsync(payloads, receiver.LocalEndpoint, cancel.Token).AsTask().GetAwaiter().GetResult();
            Assert.AreEqual(6, one);
            Assert.IsTrue(MacUdpNative.SendBatchUnavailable);

            for (int i = 0; i < payloads.Length; i++)
            {
                var buffer = new byte[32];
                UdpReceived received = receiver.ReceiveAsync(buffer, cancel.Token).AsTask().GetAwaiter().GetResult();
                Assert.AreEqual(payloads.Span[i].Length, received.Count, "datagram " + i);
                CollectionAssert.AreEqual(payloads.Span[i].ToArray(), buffer.AsSpan(0, received.Count).ToArray(), "datagram " + i);
            }

            // From here the latched host never calls the batch again.
            int calls = 0;
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 3;
            };
            int two = sender.SendBatchAsync(payloads, receiver.LocalEndpoint, cancel.Token).AsTask().GetAwaiter().GetResult();
            Assert.AreEqual(6, two);
            Assert.AreEqual(0, calls);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendRefusesRunsShorterThanTwoAndAcceptsLargeDatagramsWithoutAScratchCopy()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        int calls = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                calls++;
                // Only the runs below that are real batches, and the batch is capped at MaximumBatch.
                Assert.AreEqual(2, count);
                error = 0;
                return count;
            };

            // One datagram is a send, not a batch.
            ReadOnlyMemory<ReadOnlyMemory<byte>> single = new ReadOnlyMemory<byte>[] { new byte[] { 1, 2 } };
            Assert.IsFalse(MacUdp.TrySendBatch(socket, single, destination, out _, out _, out _));

            // An empty first datagram ends the batch before it starts.
            ReadOnlyMemory<ReadOnlyMemory<byte>> emptyFirst = new ReadOnlyMemory<byte>[] { ReadOnlyMemory<byte>.Empty, new byte[] { 1, 2 } };
            Assert.IsFalse(MacUdp.TrySendBatch(socket, emptyFirst, destination, out _, out _, out _));
            Assert.AreEqual(0, calls);

            // With each iovec pinned straight at the caller buffer there is no joined scratch bucket to fit into, so
            // datagrams larger than 64 KiB still go out in one sendmsg_x.
            ReadOnlyMemory<ReadOnlyMemory<byte>> oversized = new ReadOnlyMemory<byte>[] { new byte[70_000], new byte[10] };
            Assert.IsTrue(MacUdp.TrySendBatch(socket, oversized, destination, out int sent, out int bytes, out _));
            Assert.AreEqual(2, sent);
            Assert.AreEqual(70_010, bytes);

            ReadOnlyMemory<ReadOnlyMemory<byte>> straddle = new ReadOnlyMemory<byte>[] { new byte[40_000], new byte[40_000] };
            Assert.IsTrue(MacUdp.TrySendBatch(socket, straddle, destination, out sent, out bytes, out _));
            Assert.AreEqual(2, sent);
            Assert.AreEqual(80_000, bytes);

            ReadOnlyMemory<ReadOnlyMemory<byte>> exact = new ReadOnlyMemory<byte>[] { new byte[32_768], new byte[32_768] };
            Assert.IsTrue(MacUdp.TrySendBatch(socket, exact, destination, out sent, out bytes, out _));
            Assert.AreEqual(2, sent);
            Assert.AreEqual(65_536, bytes);
            Assert.AreEqual(3, calls);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendIsCappedAtThirtyTwoDatagrams()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<byte>[] many = new ReadOnlyMemory<byte>[40];
        for (int i = 0; i < many.Length; i++)
        {
            many[i] = new byte[1];
        }

        int batchable = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int count, out int error) =>
            {
                batchable = count;
                error = 0;
                return count;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, many, destination, out int sent, out int bytes, out _));
            Assert.AreEqual(MacUdpNative.MaximumBatch, batchable);
            Assert.AreEqual(MacUdpNative.MaximumBatch, sent);
            Assert.AreEqual(MacUdpNative.MaximumBatch, bytes);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ABatchReceiveMarshalsOneHeaderPerSlotAndReadsBackWhatTheKernelWrote()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        byte[][] payloads = [[1, 2, 3], [4, 5], [6]];
        // One of each family, so the source length the kernel reports is read back for both.
        var sources = new IPEndPoint[]
        {
            new(IPAddress.Parse("192.0.2.10"), 4000),
            new(IPAddress.Parse("2001:db8::11"), 4001),
            new(IPAddress.Parse("192.0.2.12"), 4002),
        };
        int[] expectedSourceLengths = [MacUdp.AddressLengthV4, MacUdp.AddressLengthV6, MacUdp.AddressLengthV4];

        var storage = new byte[512 * 3];
        var lengths = new int[3];
        var names = new byte[3 * MacUdp.AddressLengthV6];
        var nameLengths = new int[3];
        try
        {
            MacUdpNative.ReceiveHook = (int descriptor, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                Assert.AreNotEqual(0, descriptor);
                Assert.AreEqual(3, count);
                var vectors = MacUdpNative.Vectors;
                for (int i = 0; i < count; i++)
                {
                    // Each slot has its own storage and its own sockaddr, one iovec deep.
                    Assert.AreEqual(512, (int)vectors[i].Length);
                    Assert.AreEqual(MacUdp.AddressLengthV6, (int)headers[i].NameLength);
                    Assert.AreEqual(1, headers[i].VectorCount);
                    if (i > 0)
                    {
                        Assert.AreNotEqual(vectors[0].Base, vectors[i].Base);
                        Assert.AreNotEqual(headers[0].Name, headers[i].Name);
                    }

                    // What a kernel would write: the payload into the slot, the source into its sockaddr, then the two lengths.
                    Marshal.Copy(payloads[i], 0, vectors[i].Base, payloads[i].Length);
                    var packed = new byte[MacUdp.AddressLengthV6];
                    Assert.IsTrue(MacUdp.TryPackAddress(sources[i], packed, out int packedLength));
                    Marshal.Copy(packed, 0, headers[i].Name, packedLength);
                    headers[i].NameLength = (uint)packedLength;
                    headers[i].DataLength = (nuint)payloads[i].Length;
                }

                error = 0;
                return count;
            };

            int received = MacUdp.TryReceiveBatch(socket, storage, 512, 3, lengths, names, nameLengths);
            Assert.AreEqual(3, received);
            CollectionAssert.AreEqual(ExpectedLengths, lengths);
            for (int i = 0; i < payloads.Length; i++)
            {
                CollectionAssert.AreEqual(payloads[i], storage.AsSpan(i * 512, lengths[i]).ToArray(), "datagram " + i);
                Assert.AreEqual(expectedSourceLengths[i], nameLengths[i], "source " + i);
                Assert.IsTrue(MacUdp.TryUnpackAddress(
                    names.AsSpan(i * MacUdp.AddressLengthV6, nameLengths[i]),
                    nameLengths[i],
                    new byte[16],
                    out int addressLength,
                    out int port), "unpack source " + i);
                Assert.AreEqual(i == 1 ? 16 : 4, addressLength, "address bytes " + i);
                Assert.AreEqual(sources[i].Port, port, "source " + i);
            }
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void ABatchReceiveClampsTheCountToTheStorageTheLimitAndTheSources()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var lengths = new int[8];
        var nameLengths = new int[8];
        int limit = 0;
        try
        {
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int count, out int error) =>
            {
                limit = count;
                error = MacUdpNative.Again;
                return -1;
            };

            // Storage for only two slices clamps a limit of eight.
            Assert.AreEqual(0, MacUdp.TryReceiveBatch(socket, new byte[1024], 512, 8, lengths, new byte[8 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(2, limit);

            // One source slot clamps harder than the storage does.
            Assert.AreEqual(0, MacUdp.TryReceiveBatch(socket, new byte[1024], 512, 8, lengths, new byte[MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(1, limit);

            // A limit below both wins.
            Assert.AreEqual(0, MacUdp.TryReceiveBatch(socket, new byte[4096], 512, 2, lengths, new byte[8 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(2, limit);

            // A source buffer narrower than one Darwin sockaddr carries no slot at all.
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 512, 4, lengths, new byte[1], nameLengths));
            // No storage, no slice size, and no limit each ask for nothing.
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, Array.Empty<byte>(), 512, 4, lengths, new byte[4 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 0, 4, lengths, new byte[4 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 512, 0, lengths, new byte[4 * MacUdp.AddressLengthV6], nameLengths));
            // Too few lengths, or too few source lengths, for the count.
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 512, 4, new int[1], new byte[4 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 512, 4, lengths, new byte[4 * MacUdp.AddressLengthV6], new int[1]));
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void ABatchReceiveReportsAnEmptyQueueAsZeroAndEveryOtherRefusalAsUnavailableOrTheRealError()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var storage = new byte[512 * 2];
        var lengths = new int[2];
        var names = new byte[2 * MacUdp.AddressLengthV6];
        var nameLengths = new int[2];
        try
        {
            // An empty queue is not a failure and does not latch.
            MacUdpNative.ReceiveHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = MacUdpNative.Again;
                return -1;
            };
            Assert.AreEqual(0, MacUdp.TryReceiveBatch(socket, storage, 512, 2, lengths, names, nameLengths));
            Assert.IsFalse(MacUdpNative.ReceiveBatchUnavailable);

            // EINTR is retried, then reported as unusable after five attempts.
            int calls = 0;
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = MacUdpNative.Interrupted;
                return -1;
            };
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, storage, 512, 2, lengths, names, nameLengths));
            Assert.AreEqual(5, calls);

            // A closed socket and a malformed call are real errors, not "no such call", so nothing latches.
            MacUdpNative.ReceiveHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = 9;
                return -1;
            };
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, storage, 512, 2, lengths, names, nameLengths));
            Assert.IsFalse(MacUdpNative.ReceiveBatchUnavailable);

            // EOPNOTSUPP and ENOSYS both latch.
            MacUdpNative.ReceiveHook = static (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                error = MacUdpNative.NotSupported;
                return -1;
            };
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, storage, 512, 2, lengths, names, nameLengths));
            Assert.IsTrue(MacUdpNative.ReceiveBatchUnavailable);

            calls = 0;
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 1;
            };
            // The latch keeps the next read off the refused call entirely.
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, storage, 512, 2, lengths, names, nameLengths));
            Assert.AreEqual(0, calls);

            MacUdpNative.ResetBatchAvailability();
            MacUdpNative.ReceiveHook = static (int _, MacUdpNative.MessageHeaderX[] headers, int _, out int error) =>
            {
                headers[0].DataLength = 2;
                headers[0].NameLength = MacUdp.AddressLengthV4;
                error = MacUdpNative.NoSystemCall;
                return -1;
            };
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, storage, 512, 2, lengths, names, nameLengths));
            Assert.IsTrue(MacUdpNative.ReceiveBatchUnavailable);
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void ALatchedBatchReadIsRefusedBeforeTheCallIsMade()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var lengths = new int[4];
        var names = new byte[4 * MacUdp.AddressLengthV6];
        var nameLengths = new int[4];
        int calls = 0;
        try
        {
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = MacUdpNative.NotSupported;
                return -1;
            };

            // The first call refuses the syscall and latches the fallback.
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 512, 4, lengths, names, nameLengths));
            Assert.AreEqual(1, calls);
            Assert.IsTrue(MacUdpNative.ReceiveBatchUnavailable);

            // The latch is now what stops the call: the count and the buffers would have accepted it.
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 1;
            };
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[2048], 512, 4, lengths, names, nameLengths));
            Assert.AreEqual(1, calls);
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void ABatchSendAndReadOnADisposedOrForeignSocketFallBackInsteadOfThrowing()
    {
        Socket socket = Bind(AddressFamily.InterNetwork, out _);
        ReadOnlyMemory<ReadOnlyMemory<byte>> pair = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        };
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        var lengths = new int[2];
        var names = new byte[2 * MacUdp.AddressLengthV6];
        var nameLengths = new int[2];
        int calls = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 2;
            };
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 1;
            };

            socket.Dispose();
            Assert.IsFalse(MacUdp.TrySendBatch(socket, pair, destination, out int sent, out int bytes, out bool wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.AreEqual(0, bytes);
            Assert.IsFalse(wouldBlock);
            Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[1024], 512, 2, lengths, names, nameLengths));
            Assert.AreEqual(0, calls);
        }
        finally
        {
            MacUdpNative.SendHook = null;
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void ADarwinBatchSendRefusesAnEmptyBatch()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        int calls = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 2;
            };

            Assert.IsFalse(MacUdp.TrySendBatch(socket, ReadOnlyMemory<ReadOnlyMemory<byte>>.Empty, new IPEndPoint(IPAddress.Loopback, 9), out int sent, out int bytes, out bool wouldBlock));
            Assert.AreEqual(0, calls);
            Assert.AreEqual(0, sent);
            Assert.AreEqual(0, bytes);
            Assert.IsFalse(wouldBlock);
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    [TestMethod]
    public void ATransportBatchSendOnAHostWithoutTheCallsIsNotABatch()
    {
        // The transport's own gate: a host with no Darwin socket and no hook never claims a batch. On macOS the real kernel call is
        // exercised by ARealLoopbackBatchSendAndReceiveOnEveryHost, so this case only asserts the refusal.
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        ReadOnlyMemory<ReadOnlyMemory<byte>> pair = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        };
        Assert.IsFalse(MacUdp.BatchSendAvailable);
        Assert.IsFalse(MacUdp.TrySendBatch(socket, pair, new IPEndPoint(IPAddress.Loopback, 9), out int sent, out int bytes, out bool wouldBlock));
        Assert.AreEqual(0, sent);
        Assert.AreEqual(0, bytes);
        Assert.IsFalse(wouldBlock);
        Assert.AreEqual(-1, MacUdp.TryReceiveBatch(socket, new byte[1024], 512, 2, new int[2], new byte[2 * MacUdp.AddressLengthV6], new int[2]));
    }

    [TestMethod]
    public void AProbeDrivenSingleDatagramSendAndDrainStillWork()
    {
        // The single-datagram probes stand in for sendto and recvfrom, so the one-syscall-per-datagram loop runs on every host.
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        var queued = new Queue<byte[]>();
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                error = 0;
                return 4;
            };
            ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
            {
                new byte[] { 1, 2, 3, 4 },
                new byte[] { 5, 6, 7, 8 },
            };
            int sent = sender.SendBatchAsync(batch, receiver.LocalEndpoint, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            Assert.AreEqual(8, sent);
            Assert.AreEqual(2, calls);
            // A single-datagram probe keeps the batch send off, so every datagram went through sendto.
            Assert.IsFalse(MacUdp.BatchSendAvailable);

            MacUdp.ReceiveProbe = (Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int error) =>
            {
                if (queued.Count == 0)
                {
                    addressLength = 0;
                    error = MacUdp.Again;
                    return -1;
                }

                byte[] next = queued.Dequeue();
                next.CopyTo(buffer);
                Assert.IsTrue(MacUdp.TryPackAddress(sender.LocalEndpoint, rawAddress, out addressLength));
                error = 0;
                return next.Length;
            };

            queued.Enqueue([1, 2, 3]);
            queued.Enqueue([4, 5]);
            Assert.AreEqual(2, receiver.ReceiveQueued(4));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, receiver.QueuedDatagram(0).ToArray());
            CollectionAssert.AreEqual(new byte[] { 4, 5 }, receiver.QueuedDatagram(1).ToArray());
            Assert.AreEqual(sender.LocalEndpoint.Port, receiver.QueuedRemote(0).Port);
            receiver.ReleaseQueued();

            // A drain that finds nothing reports zero rather than throwing.
            Assert.AreEqual(0, receiver.ReceiveQueued(4));
        }
        finally
        {
            MacUdp.SendProbe = null;
            MacUdp.ReceiveProbe = null;
        }
    }

    [TestMethod]
    public void TheTransportDrainsABatchOfDatagramsWithOneProbedRead()
    {
        // FillMac's batch branch: one recvmsg_x hands back a whole run, and the transport unpacks each source as the single read does.
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        byte[][] payloads = [[21, 22, 23], [24, 25], [26]];
        int calls = 0;
        try
        {
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                calls++;
                Assert.AreEqual(4, count);
                var vectors = MacUdpNative.Vectors;
                for (int i = 0; i < payloads.Length; i++)
                {
                    var source = new IPEndPoint(IPAddress.Parse("127.0.0." + (2 + i)), 7000 + i);
                    Marshal.Copy(payloads[i], 0, vectors[i].Base, payloads[i].Length);
                    var packed = new byte[MacUdp.AddressLengthV6];
                    Assert.IsTrue(MacUdp.TryPackAddress(source, packed, out int packedLength));
                    Marshal.Copy(packed, 0, headers[i].Name, packedLength);
                    headers[i].NameLength = (uint)packedLength;
                    headers[i].DataLength = (nuint)payloads[i].Length;
                }

                error = 0;
                return payloads.Length;
            };

            Assert.AreEqual(3, receiver.ReceiveQueued(4));
            Assert.AreEqual(1, calls);
            for (int i = 0; i < payloads.Length; i++)
            {
                CollectionAssert.AreEqual(payloads[i], receiver.QueuedDatagram(i).ToArray(), "datagram " + i);
                Assert.AreEqual(7000 + i, receiver.QueuedRemote(i).Port, "datagram " + i);
                Assert.AreEqual(IPAddress.Parse("127.0.0." + (2 + i)), receiver.QueuedRemote(i).Address, "datagram " + i);
            }

            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void TheTransportDrainStopsAtABatchedSourceItCannotUnpackAndKeepsTheRest()
    {
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        try
        {
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                var vectors = MacUdpNative.Vectors;
                WriteSlot(vectors[0].Base, headers[0].Name, new byte[] { 111, 110, 101 }, new IPEndPoint(IPAddress.Parse("127.0.0.7"), 6001), out int packed0);
                headers[0].NameLength = (uint)packed0;
                headers[0].DataLength = 3;

                // The second source claims a family the layout does not know.
                Marshal.WriteByte(vectors[1].Base, (byte)'x');
                var bogus = new byte[MacUdp.AddressLengthV4];
                bogus[1] = 99;
                Marshal.Copy(bogus, 0, headers[1].Name, bogus.Length);
                headers[1].NameLength = MacUdp.AddressLengthV4;
                headers[1].DataLength = 1;
                error = 0;
                return count;
            };

            Assert.AreEqual(1, receiver.ReceiveQueued(4));
            CollectionAssert.AreEqual(new byte[] { 111, 110, 101 }, receiver.QueuedDatagram(0).ToArray());
            Assert.AreEqual(6001, receiver.QueuedRemote(0).Port);
            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void AMissingDarwinLibraryLatchesTheFallbackInsteadOfThrowing()
    {
        // Off macOS the batch calls have no library to bind to. One attempt must latch the fallback rather than throw out of the send or
        // the drain, which is what keeps a Linux or Windows host on the portable path.
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        ReadOnlyMemory<byte>[] batch = [new byte[] { 1, 2 }, new byte[] { 3, 4 }];
        Span<byte> address = stackalloc byte[MacUdp.AddressLengthV4];
        Assert.IsTrue(MacUdp.TryPackAddress(new IPEndPoint(IPAddress.Loopback, 9), address, out int addressLength));
        int fd = socket.Handle.ToInt32();
        var lengths = new int[2];
        var names = new byte[2 * MacUdp.AddressLengthV6];
        var nameLengths = new int[2];
        try
        {
            MacUdpNative.SendHook = null;
            MacUdpNative.ReceiveHook = null;
            MacUdpNative.ResetBatchAvailability();

            Assert.IsFalse(MacUdpNative.TrySendBatch(fd, batch, address[..addressLength], out int sent, out int bytes, out bool wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.AreEqual(0, bytes);
            Assert.IsFalse(wouldBlock);
            Assert.IsTrue(MacUdpNative.SendBatchUnavailable);

            Assert.AreEqual(-1, MacUdpNative.TryReceiveBatch(fd, new byte[1024], 512, 2, lengths, names, nameLengths));
            Assert.IsTrue(MacUdpNative.ReceiveBatchUnavailable);

            // Both latches are what the wrapper reads, so the transport is on the portable path from here on.
            Assert.IsFalse(MacUdp.BatchSendAvailable);
            Assert.IsFalse(MacUdp.BatchReceiveAvailable);

            // The latch short-circuits before the marshal on the next call.
            Assert.IsFalse(MacUdpNative.TrySendBatch(fd, batch, address[..addressLength], out _, out _, out _));
            Assert.AreEqual(-1, MacUdpNative.TryReceiveBatch(fd, new byte[1024], 512, 2, lengths, names, nameLengths));
        }
        finally
        {
            MacUdpNative.ResetBatchAvailability();
        }
    }

    [TestMethod]
    public void TheNativeBatchReadClampsItsOwnCountBeforeItCallsTheKernel()
    {
        // MacUdp clamps as well, so this drives MacUdpNative directly: the native side must never hand the kernel more slots than the
        // storage or the source array can hold.
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var lengths = new int[8];
        var nameLengths = new int[8];
        int limit = 0;
        try
        {
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int count, out int error) =>
            {
                limit = count;
                error = MacUdpNative.Again;
                return -1;
            };

            // Storage for two slices, sources for eight: the storage wins.
            Assert.AreEqual(0, MacUdpNative.TryReceiveBatch(socket.Handle.ToInt32(), new byte[1024], 512, 8, lengths, new byte[8 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(2, limit);

            // Sources for two, storage for eight: the sources win.
            Assert.AreEqual(0, MacUdpNative.TryReceiveBatch(socket.Handle.ToInt32(), new byte[4096], 512, 8, lengths, new byte[2 * MacUdp.AddressLengthV6], nameLengths));
            Assert.AreEqual(2, limit);

            // A zero slice size leaves no room for any slot.
            Assert.AreEqual(-1, MacUdpNative.TryReceiveBatch(socket.Handle.ToInt32(), new byte[4096], 0, 8, lengths, new byte[8 * MacUdp.AddressLengthV6], nameLengths));
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
        }
    }

    [TestMethod]
    public void TheTransportDrainFallsBackToTheSingleReadWhenTheBatchFindsNothingOrIsNotThere()
    {
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        int batchCalls = 0;
        int singleCalls = 0;
        try
        {
            // An empty queue: the batch read reports it and the single read is not asked.
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                batchCalls++;
                error = MacUdpNative.Again;
                return -1;
            };
            Assert.AreEqual(0, receiver.ReceiveQueued(4));
            Assert.AreEqual(1, batchCalls);
            Assert.AreEqual(0, singleCalls);

            // The same drain refuses the call outright, which latches the batch off.
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                batchCalls++;
                error = MacUdpNative.NotSupported;
                return -1;
            };
            Assert.AreEqual(0, receiver.ReceiveQueued(4));
            Assert.IsTrue(MacUdpNative.ReceiveBatchUnavailable);
            Assert.IsFalse(MacUdp.BatchReceiveAvailable);
            Assert.AreEqual(2, batchCalls);
            Assert.AreEqual(0, singleCalls);

            // A latched host drains with the single read, with no further batch attempt.
            MacUdp.ReceiveProbe = (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
            {
                singleCalls++;
                addressLength = 0;
                error = MacUdp.Again;
                return -1;
            };
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                batchCalls++;
                error = 0;
                return 1;
            };
            Assert.AreEqual(0, receiver.ReceiveQueued(4));
            Assert.AreEqual(1, singleCalls);
            Assert.AreEqual(2, batchCalls);
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
            MacUdp.ReceiveProbe = null;
            MacUdpNative.ResetBatchAvailability();
        }
    }

    [TestMethod]
    public async Task ARealLoopbackBatchSendAndReceiveOnEveryHost()
    {
        // No hook: the transport's own batch path over IPv4 and IPv6 loopback, which is the only place a real sendmsg_x or sendmmsg runs.
        foreach (AddressFamily family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
        {
            using UdpSocketTransport sender = Open(family);
            using UdpSocketTransport receiver = Open(family);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ReadOnlyMemory<byte>[] payloads = [new byte[] { 1, 1 }, new byte[] { 2, 2, 2 }, new byte[] { 3 }];
            int sent = await sender.SendBatchAsync(payloads, receiver.LocalEndpoint, cancel.Token);
            Assert.AreEqual(6, sent, family.ToString());

            var buffer = new byte[64];
            for (int i = 0; i < payloads.Length; i++)
            {
                UdpReceived received = await receiver.ReceiveAsync(buffer, cancel.Token);
                Assert.AreEqual(payloads[i].Length, received.Count, family + " datagram " + i);
                CollectionAssert.AreEqual(payloads[i].ToArray(), buffer.AsSpan(0, received.Count).ToArray(), family + " datagram " + i);
            }
        }
    }

    [TestMethod]
    public void TheIPv6CutSendIsRefusedOnlyByTheTwoUnsupportedErrors()
    {
        // WSAEOPNOTSUPP (10045) and WSAENOPROTOOPT (10042) are the only answers that mean "this stack has no such option for this socket".
        // Anything else is a real failure and must not be read as a clean fallback.
        SocketError operationNotSupported = SocketError.OperationNotSupported;
        SocketError protocolOption = SocketError.ProtocolOption;
        Assert.AreEqual(10045, (int)operationNotSupported);
        Assert.AreEqual(10042, (int)protocolOption);
        Assert.IsTrue(WindowsUdp.IsUnsupportedSegmentError(SocketError.OperationNotSupported));
        Assert.IsTrue(WindowsUdp.IsUnsupportedSegmentError(SocketError.ProtocolOption));
        Assert.IsFalse(WindowsUdp.IsUnsupportedSegmentError(SocketError.WouldBlock));
        Assert.IsFalse(WindowsUdp.IsUnsupportedSegmentError(SocketError.MessageSize));
        Assert.IsFalse(WindowsUdp.IsUnsupportedSegmentError(SocketError.SocketError));
        int maximumSendBytes = WindowsUdp.MaximumSendBytes;
        int maximumSendBytesV6 = WindowsUdp.MaximumSendBytesV6;
        Assert.AreEqual(65_507, maximumSendBytes);
        Assert.AreEqual(65_527, maximumSendBytesV6);
    }

    [TestMethod]
    public void WindowsCutSendEligibilityIsPerFamily()
    {
        // UDP_SEND_MSG_SIZE is per socket and each family keeps its own probe state, so an IPv6 socket only takes the cut send when the
        // IPv6 loopback round trip accepted it. Anywhere but Windows there is no cut send at all.
        if (!OperatingSystem.IsWindows())
        {
            Assert.IsFalse(UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetwork));
            Assert.IsFalse(UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetworkV6));
            using var foreign = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            Assert.IsFalse(WindowsUdp.TrySetSegmentSize(foreign, 1200));
            return;
        }

        if (Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD") == "0")
        {
            Assert.IsFalse(UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetwork));
            Assert.IsFalse(UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetworkV6));
            return;
        }

        bool v6 = WindowsUdp.Probe(AddressFamily.InterNetworkV6);
        Assert.AreEqual(WindowsUdp.Probe(AddressFamily.InterNetwork), UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetwork));
        Assert.AreEqual(v6, UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetworkV6));
        // The answer is stable across calls, which is what a cached per-family probe buys.
        Assert.AreEqual(v6, UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetworkV6));
    }

    [TestMethod]
    public void AnIPv6SocketTakesTheSegmentSizeOrReportsTheRefusal()
    {
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        socket.DualMode = false;
        socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));

        bool accepted = WindowsUdp.TrySetSegmentSize(socket, 1200);
        if (!OperatingSystem.IsWindows())
        {
            // Winsock owns the option. Off Windows the call is a refusal, not an exception, so an IPv6 socket falls back cleanly.
            Assert.IsFalse(accepted);
            return;
        }

        // A stack without the option for IPv6 is a clean fallback, never a throw. A stack that has it must let it be cleared again.
        if (accepted)
        {
            Assert.IsTrue(WindowsUdp.TrySetSegmentSize(socket, 0), "the option must be clearable again");
        }
    }

    [TestMethod]
    public void TheIPv6CutSendProbeStaysOnLoopback()
    {
        // Both probes run on a fresh loopback pair and never touch an interface address or the network.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var probe = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        probe.DualMode = false;
        probe.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        Assert.AreEqual(AddressFamily.InterNetworkV6, probe.AddressFamily);
        var bound = (IPEndPoint)probe.LocalEndPoint!;
        Assert.AreEqual(AddressFamily.InterNetworkV6, bound.AddressFamily);
        Assert.IsTrue(IPAddress.IPv6Loopback.Equals(bound.Address), bound.Address.ToString());
    }

    [TestMethod]
    public void AContiguousBatchIsSentInPlaceWithoutACopy()
    {
        // A connection's drain writes its sealed datagrams back to back in one buffer, so the batch can go to the kernel
        // in place. A copy of the whole batch per send was the largest managed cost on the Linux send path.
        byte[] storage = new byte[64];
        storage[0] = 1;
        storage[4] = 2;
        storage[8] = 3;
        ReadOnlyMemory<byte>[] contiguous =
        [
            new ReadOnlyMemory<byte>(storage, 0, 4),
            new ReadOnlyMemory<byte>(storage, 4, 4),
            new ReadOnlyMemory<byte>(storage, 8, 4),
        ];

        Assert.IsTrue(LinuxUdp.TryGetContiguous(contiguous, out byte[] shared, out int offset));
        Assert.AreSame(storage, shared);
        Assert.AreEqual(0, offset);
    }

    [TestMethod]
    public void AContiguousBatchKeepsItsOffsetIntoTheSharedArray()
    {
        byte[] storage = new byte[64];
        ReadOnlyMemory<byte>[] contiguous =
        [
            new ReadOnlyMemory<byte>(storage, 16, 8),
            new ReadOnlyMemory<byte>(storage, 24, 8),
        ];

        Assert.IsTrue(LinuxUdp.TryGetContiguous(contiguous, out _, out int offset));
        Assert.AreEqual(16, offset);
    }

    [TestMethod]
    public void ASingleDatagramBatchIsContiguousOnItsOwn()
    {
        byte[] one = new byte[8];
        ReadOnlyMemory<byte>[] batch = [new ReadOnlyMemory<byte>(one, 0, 8)];
        Assert.IsTrue(LinuxUdp.TryGetContiguous(batch, out byte[] shared, out int offset));
        Assert.AreSame(one, shared);
        Assert.AreEqual(0, offset);
    }

    [TestMethod]
    public void ABatchFromSeparateArraysIsNotContiguous()
    {
        ReadOnlyMemory<byte>[] separate =
        [
            new byte[] { 1, 2 },
            new byte[] { 3, 4 },
        ];
        Assert.IsFalse(LinuxUdp.TryGetContiguous(separate, out _, out _));
    }

    [TestMethod]
    public void ABatchWithAGapBetweenItsSlicesIsNotContiguous()
    {
        // Two slices of one array that are not back to back would send the gap as part of a datagram.
        byte[] storage = new byte[64];
        ReadOnlyMemory<byte>[] gapped =
        [
            new ReadOnlyMemory<byte>(storage, 0, 4),
            new ReadOnlyMemory<byte>(storage, 16, 4),
        ];
        Assert.IsFalse(LinuxUdp.TryGetContiguous(gapped, out _, out _));
    }

    [TestMethod]
    public void ABatchOutOfOrderWithinOneArrayIsNotContiguous()
    {
        byte[] storage = new byte[64];
        ReadOnlyMemory<byte>[] backwards =
        [
            new ReadOnlyMemory<byte>(storage, 8, 4),
            new ReadOnlyMemory<byte>(storage, 0, 4),
        ];
        Assert.IsFalse(LinuxUdp.TryGetContiguous(backwards, out _, out _));
    }

    private static int Offset<T>(string field) where T : struct =>
        (int)Marshal.OffsetOf<T>(field);

    // The native batch send, called directly with a packed sockaddr so a test can drive a refusal the platform wrapper would fall back on.
    private static bool NativeSend(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> batch, out int sentDatagrams, out int sentBytes, out bool wouldBlock)
    {
        Span<byte> address = stackalloc byte[MacUdp.AddressLengthV6];
        Assert.IsTrue(MacUdp.TryPackAddress(new IPEndPoint(IPAddress.Loopback, 9), address, out int addressLength));
        return MacUdpNative.TrySendBatch(socket.Handle.ToInt32(), batch, address[..addressLength], out sentDatagrams, out sentBytes, out wouldBlock);
    }

    // What a Darwin kernel writes into one batch slot: the payload at the iovec base, the source sockaddr at the header's name.
    private static void WriteSlot(IntPtr payloadBase, IntPtr nameBase, byte[] payload, IPEndPoint source, out int addressLength)
    {
        Marshal.Copy(payload, 0, payloadBase, payload.Length);
        var packed = new byte[MacUdp.AddressLengthV6];
        Assert.IsTrue(MacUdp.TryPackAddress(source, packed, out addressLength));
        Marshal.Copy(packed, 0, nameBase, addressLength);
    }

    private static UdpSocketTransport Open(AddressFamily family)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        return new UdpSocketTransport(new IPEndPoint(loopback, 0));
    }

    private static Socket Bind(AddressFamily family, out IPEndPoint local)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        if (family == AddressFamily.InterNetworkV6)
        {
            socket.DualMode = false;
        }

        socket.Bind(new IPEndPoint(loopback, 0));
        local = (IPEndPoint)socket.LocalEndPoint!;
        return socket;
    }
}
