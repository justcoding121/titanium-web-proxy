using System;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>Darwin sockaddr layout and the non-blocking UDP fast path.</summary>
[TestClass]
public sealed class MacUdpTests
{
    [TestMethod]
    public void PackAndUnpackRoundTripIpv4()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 443);
        Span<byte> raw = stackalloc byte[32];
        raw[16] = 0xAB;
        Assert.IsTrue(MacUdp.TryPackAddress(endpoint, raw, out int length));
        Assert.AreEqual(MacUdp.AddressLengthV4, length);
        Assert.AreEqual(16, raw[0]);
        Assert.AreEqual(MacUdp.FamilyInet, raw[1]);
        Assert.AreEqual(0x01, raw[2]);
        Assert.AreEqual(0xBB, raw[3]);
        Assert.IsTrue(raw.Slice(4, 4).SequenceEqual(new byte[] { 192, 0, 2, 10 }));
        Assert.IsTrue(raw.Slice(8, 8).SequenceEqual(new byte[8]));
        Assert.AreEqual(0xAB, raw[16]);

        Span<byte> address = stackalloc byte[16];
        Assert.IsTrue(MacUdp.TryUnpackAddress(raw, length, address, out int addressLength, out int port));
        Assert.AreEqual(4, addressLength);
        Assert.AreEqual(443, port);
        Assert.IsTrue(address.Slice(0, 4).SequenceEqual(endpoint.Address.GetAddressBytes()));

        Span<byte> shortRaw = stackalloc byte[15];
        Assert.IsFalse(MacUdp.TryPackAddress(endpoint, shortRaw, out int rejected));
        Assert.AreEqual(0, rejected);
        Span<byte> shortAddress = stackalloc byte[3];
        Assert.IsFalse(MacUdp.TryUnpackAddress(raw, length, shortAddress, out _, out _));
    }

    [TestMethod]
    public void PackAndUnpackRoundTripIpv6MappedAndScope()
    {
        var mapped = new IPEndPoint(IPAddress.Parse("::ffff:192.0.2.10"), 65535);
        Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
        Assert.IsTrue(MacUdp.TryPackAddress(mapped, raw, out int length));
        Assert.AreEqual(MacUdp.AddressLengthV6, length);
        Assert.AreEqual(28, raw[0]);
        Assert.AreEqual(MacUdp.FamilyInet6, raw[1]);
        Assert.AreEqual(0xFF, raw[2]);
        Assert.AreEqual(0xFF, raw[3]);
        Assert.IsTrue(raw.Slice(4, 4).SequenceEqual(new byte[4]));
        byte[] mappedBytes = mapped.Address.GetAddressBytes();
        Assert.IsTrue(raw.Slice(8, 16).SequenceEqual(mappedBytes));
        Assert.IsTrue(raw.Slice(24, 4).SequenceEqual(new byte[4]));

        Span<byte> address = stackalloc byte[16];
        Assert.IsTrue(MacUdp.TryUnpackAddress(raw, length, address, out int addressLength, out int port));
        Assert.AreEqual(16, addressLength);
        Assert.AreEqual(65535, port);
        Assert.IsTrue(address.SequenceEqual(mappedBytes));

        var scopedAddress = new IPAddress(IPAddress.Parse("fe80::1").GetAddressBytes(), 0x01020304);
        var scoped = new IPEndPoint(scopedAddress, 53);
        Assert.IsTrue(MacUdp.TryPackAddress(scoped, raw, out length));
        Assert.IsTrue(raw.Slice(8, 16).SequenceEqual(scopedAddress.GetAddressBytes()));
        Assert.IsTrue(raw.Slice(24, 4).SequenceEqual(new byte[] { 0x04, 0x03, 0x02, 0x01 }));
        Assert.IsTrue(MacUdp.TryUnpackAddress(raw, length, address, out addressLength, out port));
        Assert.AreEqual(16, addressLength);
        Assert.AreEqual(53, port);

        Span<byte> shortRaw = stackalloc byte[27];
        Assert.IsFalse(MacUdp.TryPackAddress(scoped, shortRaw, out _));
        Span<byte> shortAddress = stackalloc byte[15];
        Assert.IsFalse(MacUdp.TryUnpackAddress(raw, length, shortAddress, out _, out _));
        Assert.IsFalse(MacUdp.TryUnpackAddress(raw, 16, address, out _, out _));
    }

    [TestMethod]
    public void UnpackRejectsAnUnknownFamilyAndAShortLength()
    {
        Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
        raw[0] = 16;
        raw[1] = 1;
        Span<byte> address = stackalloc byte[16];
        Assert.IsFalse(MacUdp.TryUnpackAddress(raw, 16, address, out _, out _));
        Assert.IsFalse(MacUdp.TryUnpackAddress(raw, 0, address, out _, out _));
        Assert.IsFalse(MacUdp.TryUnpackAddress(raw, 40, address, out _, out _));
    }

    [TestMethod]
    public void TrySendAndReceiveWithoutAProbeFallBackOffMac()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        byte[] payload = [1, 2, 3];
        if (!OperatingSystem.IsMacOS())
        {
            Assert.IsFalse(MacUdp.TrySendOne(socket, payload, destination, out int sent, out bool wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.IsFalse(wouldBlock);
            Span<byte> buffer = stackalloc byte[8];
            Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out _));
            Assert.IsFalse(MacUdp.TrySendOne(socket, ReadOnlySpan<byte>.Empty, destination, out _, out _));
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, Span<byte>.Empty, raw, out _, out _));
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, buffer, Span<byte>.Empty, out _, out _));
            return;
        }

        Assert.IsTrue(MacUdp.TrySendOne(socket, payload, destination, out int nativeSent, out bool blocked) || blocked);
        Assert.IsTrue(nativeSent == payload.Length || blocked);
    }

    [TestMethod]
    public void SendProbeCoversSuccessWouldBlockInterruptAndAClosedSocket()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        byte[] payload = [9, 8, 7, 6];
        try
        {
            MacUdp.SendProbe = static (out int error) =>
            {
                error = 0;
                return 4;
            };
            Assert.IsTrue(MacUdp.TrySendOne(socket, payload, destination, out int sent, out bool wouldBlock));
            Assert.AreEqual(4, sent);
            Assert.IsFalse(wouldBlock);

            MacUdp.SendProbe = static (out int error) =>
            {
                error = 0;
                return 0;
            };
            Assert.IsTrue(MacUdp.TrySendOne(socket, payload, destination, out sent, out wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.IsFalse(wouldBlock);

            MacUdp.SendProbe = static (out int error) =>
            {
                error = MacUdp.Again;
                return -1;
            };
            Assert.IsFalse(MacUdp.TrySendOne(socket, payload, destination, out sent, out wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.IsTrue(wouldBlock);

            MacUdp.SendProbe = static (out int error) =>
            {
                error = 1;
                return -1;
            };
            Assert.IsFalse(MacUdp.TrySendOne(socket, payload, destination, out _, out wouldBlock));
            Assert.IsFalse(wouldBlock);

            int interrupts = 0;
            MacUdp.SendProbe = (out int error) =>
            {
                interrupts++;
                if (interrupts < 3)
                {
                    error = MacUdp.Interrupted;
                    return -1;
                }

                error = 0;
                return 4;
            };
            Assert.IsTrue(MacUdp.TrySendOne(socket, payload, destination, out sent, out _));
            Assert.AreEqual(4, sent);
            Assert.AreEqual(3, interrupts);

            interrupts = 0;
            MacUdp.SendProbe = (out int error) =>
            {
                interrupts++;
                error = MacUdp.Interrupted;
                return -1;
            };
            Assert.IsFalse(MacUdp.TrySendOne(socket, payload, destination, out _, out wouldBlock));
            Assert.IsFalse(wouldBlock);
            Assert.AreEqual(5, interrupts);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }

        socket.Dispose();
        MacUdp.SendProbe = static (out int error) =>
        {
            error = 0;
            return 1;
        };
        try
        {
            Assert.IsFalse(MacUdp.TrySendOne(socket, payload, destination, out _, out _));
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public void SendProbeTreatsEnobufsAsAFullBufferNotAFailure()
    {
        // ENOBUFS is the kernel saying it had no buffer for this datagram right now. It is a transient refusal of the same kind
        // as EAGAIN, so the datagram is still the caller's and the send falls back to the wait for writability.
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        byte[] payload = [1, 2, 3];
        try
        {
            MacUdp.SendProbe = static (out int error) =>
            {
                error = MacUdp.NoBuffers;
                return -1;
            };
            Assert.IsFalse(MacUdp.TrySendOne(socket, payload, destination, out int sent, out bool wouldBlock));
            Assert.AreEqual(0, sent);
            Assert.IsTrue(wouldBlock, "ENOBUFS waits for room exactly as EAGAIN does");
            int noBuffers = MacUdp.NoBuffers;
            Assert.AreEqual(MacUdpNative.NoBuffers, noBuffers);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public void ABatchThatRunsIntoEnobufsKeepsWhatItSentAndReportsTheRefusal()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2, 3, 4 },
            new byte[] { 5, 6, 7, 8 },
            new byte[] { 9, 9, 9, 9 }
        };
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                if (calls < 3)
                {
                    error = 0;
                    return 4;
                }

                error = MacUdp.NoBuffers;
                return -1;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
            Assert.AreEqual(2, sentDatagrams);
            Assert.AreEqual(8, sentBytes);
            Assert.IsTrue(wouldBlock, "the two datagrams that fit stay sent and the third waits for room");
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public void ReceiveProbeCoversSuccessWouldBlockInterruptAndAClosedSocket()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.8"), 4400);
        byte[] payload = [4, 5, 6];
        try
        {
            MacUdp.ReceiveProbe = (Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int error) =>
            {
                payload.CopyTo(buffer);
                Assert.IsTrue(MacUdp.TryPackAddress(peer, rawAddress, out addressLength));
                error = 0;
                return payload.Length;
            };
            Span<byte> buffer = stackalloc byte[16];
            Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
            Assert.IsTrue(MacUdp.TryReceiveOne(socket, buffer, raw, out int addressLength, out int received));
            Assert.AreEqual(payload.Length, received);
            Assert.AreEqual(MacUdp.AddressLengthV4, addressLength);
            Assert.IsTrue(buffer.Slice(0, payload.Length).SequenceEqual(payload));

            MacUdp.ReceiveProbe = static (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
            {
                addressLength = 0;
                error = 0;
                return 0;
            };
            Assert.IsTrue(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out received));
            Assert.AreEqual(0, received);

            MacUdp.ReceiveProbe = static (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
            {
                addressLength = 0;
                error = MacUdp.Again;
                return -1;
            };
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out _));

            MacUdp.ReceiveProbe = static (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
            {
                addressLength = 0;
                error = 13;
                return -1;
            };
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out _));

            int interrupts = 0;
            MacUdp.ReceiveProbe = (Span<byte> buffer2, Span<byte> rawAddress, out int fromLength, out int error) =>
            {
                interrupts++;
                if (interrupts < 2)
                {
                    fromLength = 0;
                    error = MacUdp.Interrupted;
                    return -1;
                }

                payload.CopyTo(buffer2);
                Assert.IsTrue(MacUdp.TryPackAddress(peer, rawAddress, out fromLength));
                error = 0;
                return payload.Length;
            };
            Assert.IsTrue(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out received));
            Assert.AreEqual(payload.Length, received);
            Assert.AreEqual(2, interrupts);

            interrupts = 0;
            MacUdp.ReceiveProbe = (Span<byte> _, Span<byte> _, out int fromLength, out int error) =>
            {
                interrupts++;
                fromLength = 0;
                error = MacUdp.Interrupted;
                return -1;
            };
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out _));
            Assert.AreEqual(5, interrupts);
        }
        finally
        {
            MacUdp.ReceiveProbe = null;
        }

        socket.Dispose();
        MacUdp.ReceiveProbe = static (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
        {
            addressLength = 0;
            error = 0;
            return 1;
        };
        try
        {
            Span<byte> buffer = stackalloc byte[8];
            Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
            Assert.IsFalse(MacUdp.TryReceiveOne(socket, buffer, raw, out _, out _));
        }
        finally
        {
            MacUdp.ReceiveProbe = null;
        }
    }

    [TestMethod]
    public async Task SendMacNowCountsWhenTheProbeAcceptsTheDatagram()
    {
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        byte[] payload = [1, 2, 3, 4];
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        QuicPathCounters.Enabled = true;
        try
        {
            MacUdp.SendProbe = static (out int error) =>
            {
                error = 0;
                return 4;
            };
            ValueTask<int> inline = sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.IsTrue(inline.IsCompletedSuccessfully);
            Assert.AreEqual(4, await inline);
            QuicPathCounters.Snapshot delta = QuicPathCounters.Read().Since(before);
            Assert.IsTrue(delta.SendCalls >= 1);
            Assert.IsTrue(delta.SentDatagrams >= 1);
        }
        finally
        {
            MacUdp.SendProbe = null;
            QuicPathCounters.Enabled = false;
        }
    }

    [TestMethod]
    public async Task MacDrainStopsWhenEmptyAndFillsExactlyToTheLimit()
    {
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.40"), 4500);
        byte[] payload = [4, 4, 4, 4];
        using var cancel = new CancellationTokenSource();
        try
        {
            MacUdp.ReceiveProbe = static (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
            {
                addressLength = 0;
                error = MacUdp.Again;
                return -1;
            };
            Assert.AreEqual(0, receiver.ReceiveQueued(4));

            MacUdp.ReceiveProbe = (Span<byte> _, Span<byte> _, out int addressLength, out int error) =>
            {
                cancel.Cancel();
                addressLength = 0;
                error = MacUdp.Again;
                return -1;
            };
            var buffer = new byte[16];
            await AssertCanceled(receiver.ReceiveAsync(buffer, cancel.Token));

            int produced = 0;
            MacUdp.ReceiveProbe = (Span<byte> buffer2, Span<byte> rawAddress, out int addressLength, out int error) =>
            {
                produced++;
                payload.AsSpan().CopyTo(buffer2);
                Assert.IsTrue(MacUdp.TryPackAddress(peer, rawAddress, out addressLength));
                error = 0;
                return payload.Length;
            };
            Assert.AreEqual(1, receiver.ReceiveQueued(1));
            Assert.AreEqual(1, produced);
            CollectionAssert.AreEqual(payload, receiver.QueuedDatagram(0).ToArray());
            Assert.AreEqual(peer.Port, receiver.QueuedRemote(0).Port);
            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdp.ReceiveProbe = null;
        }
    }

    [TestMethod]
    public async Task SendAsyncPrefersTheMacProbeOverTheLinuxSend()
    {
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        byte[] payload = [1, 2, 3, 4];
        int linuxCalls = 0;
        int macCalls = 0;
        try
        {
            LinuxUdp.Probe = (ReadOnlySpan<byte> datagram, IPEndPoint _, out int sent) =>
            {
                linuxCalls++;
                sent = datagram.Length;
                return LinuxUdp.LinuxSendDisposition.Sent;
            };
            MacUdp.SendProbe = (out int error) =>
            {
                macCalls++;
                error = 0;
                return payload.Length;
            };
            int sentBytes = await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.AreEqual(payload.Length, sentBytes);
            Assert.AreEqual(1, macCalls);
            Assert.AreEqual(0, linuxCalls);
        }
        finally
        {
            MacUdp.SendProbe = null;
            LinuxUdp.Probe = null;
        }
    }

    [TestMethod]
    public void QueuedDrainServesTheKqueueWakeBatchBeforeTheSocket()
    {
        // One kqueue wake drained the older datagrams into the wake batch while newer ones stayed in the socket queue.
        // A queued drain must serve the wake batch first instead of jumping over it to the newer socket datagrams.
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetworkV6);
        byte[][] payloads = [[11, 12], [21, 22], [31, 32], [41, 42]];
        var sources = new IPEndPoint[]
        {
            new(IPAddress.IPv6Loopback, 101),
            new(IPAddress.IPv6Loopback, 102),
            new(IPAddress.IPv6Loopback, 103),
            new(IPAddress.IPv6Loopback, 104),
        };
        int calls = 0;
        byte[] buffer = new byte[32];
        try
        {
            MacUdpNative.ResetBatchAvailability();
            MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
            {
                calls++;
                int available = calls == 1 ? 3 : 1;
                if (available > count)
                {
                    available = count;
                }

                var vectors = MacUdpNative.Vectors;
                for (int i = 0; i < available; i++)
                {
                    int index = calls == 1 ? i : 3;
                    Marshal.Copy(payloads[index], 0, vectors[i].Base, payloads[index].Length);
                    var packed = new byte[MacUdp.AddressLengthV6];
                    Assert.IsTrue(MacUdp.TryPackAddress(sources[index], packed, out int packedLength));
                    Marshal.Copy(packed, 0, headers[i].Name, packedLength);
                    headers[i].NameLength = (uint)packedLength;
                    headers[i].DataLength = (nuint)payloads[index].Length;
                }

                error = 0;
                return available;
            };

            Assert.IsTrue(receiver.TryReceiveMacWakeForTest(buffer, out UdpReceived first));
            CollectionAssert.AreEqual(payloads[0], buffer.AsSpan(0, first.Count).ToArray());
            Assert.AreEqual(sources[0].Port, first.Remote.Port);

            Assert.AreEqual(2, receiver.ReceiveQueued(4));
            for (int i = 0; i < 2; i++)
            {
                CollectionAssert.AreEqual(payloads[i + 1], receiver.QueuedDatagram(i).ToArray(), "queued " + i);
                Assert.AreEqual(sources[i + 1].Port, receiver.QueuedRemote(i).Port, "queued source " + i);
            }

            Assert.AreEqual(1, calls, "the socket is not drained while the wake batch still holds datagrams");
            receiver.ReleaseQueued();

            Assert.AreEqual(1, receiver.ReceiveQueued(4));
            CollectionAssert.AreEqual(payloads[3], receiver.QueuedDatagram(0).ToArray());
            Assert.AreEqual(sources[3].Port, receiver.QueuedRemote(0).Port);
            Assert.AreEqual(2, calls);
            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
            MacUdpNative.ResetBatchAvailability();
        }
    }

    [TestMethod]
    public void PartialDrainReleasesWithoutReturningTheWakeBatch()
    {
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetworkV6);
        byte[][] payloads = [[1, 2], [3, 4], [5, 6], [7, 8]];
        var sources = new IPEndPoint[]
        {
            new(IPAddress.IPv6Loopback, 201),
            new(IPAddress.IPv6Loopback, 202),
            new(IPAddress.IPv6Loopback, 203),
            new(IPAddress.IPv6Loopback, 204),
        };
        byte[] buffer = new byte[32];
        try
        {
            InstallOrderedWakeHook(payloads, sources);
            Assert.IsTrue(receiver.TryReceiveMacWakeForTest(buffer, out _));

            Assert.AreEqual(1, receiver.ReceiveQueued(1));
            CollectionAssert.AreEqual(payloads[1], receiver.QueuedDatagram(0).ToArray());
            Assert.AreEqual(sources[1].Port, receiver.QueuedRemote(0).Port);
            Assert.IsTrue(receiver.QueuedRemoteEquals(0, sources[1]));
            Assert.IsFalse(receiver.QueuedRemoteEquals(0, sources[2]));
            receiver.ReleaseQueued();

            Assert.AreEqual(2, receiver.ReceiveQueued(2));
            for (int i = 0; i < 2; i++)
            {
                CollectionAssert.AreEqual(payloads[i + 2], receiver.QueuedDatagram(i).ToArray(), "queued " + i);
                Assert.AreEqual(sources[i + 2].Port, receiver.QueuedRemote(i).Port, "queued source " + i);
                Assert.IsTrue(receiver.QueuedRemoteEquals(i, sources[i + 2]));
            }

            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
            MacUdpNative.ResetBatchAvailability();
        }
    }

    [TestMethod]
    public void AZeroLimitQueuedReceiveLeavesTheWakeBatchIntact()
    {
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetworkV6);
        byte[][] payloads = [[1, 2], [3, 4], [5, 6], [7, 8]];
        var sources = new IPEndPoint[]
        {
            new(IPAddress.IPv6Loopback, 301),
            new(IPAddress.IPv6Loopback, 302),
            new(IPAddress.IPv6Loopback, 303),
            new(IPAddress.IPv6Loopback, 304),
        };
        byte[] buffer = new byte[32];
        try
        {
            InstallOrderedWakeHook(payloads, sources);
            Assert.IsTrue(receiver.TryReceiveMacWakeForTest(buffer, out _));

            Assert.AreEqual(0, receiver.ReceiveQueued(0));
            Assert.AreEqual(0, receiver.ReceiveQueued(-1));

            Assert.AreEqual(3, receiver.ReceiveQueued(4));
            for (int i = 0; i < 3; i++)
            {
                CollectionAssert.AreEqual(payloads[i + 1], receiver.QueuedDatagram(i).ToArray(), "queued " + i);
                Assert.AreEqual(sources[i + 1].Port, receiver.QueuedRemote(i).Port, "queued source " + i);
            }

            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
            MacUdpNative.ResetBatchAvailability();
        }
    }

    [TestMethod]
    public void DisposeReturnsTheQueuedWakeBatchWhileStillHeld()
    {
        UdpSocketTransport receiver = Open(AddressFamily.InterNetworkV6);
        byte[][] payloads = [[1, 2], [3, 4], [5, 6], [7, 8]];
        var sources = new IPEndPoint[]
        {
            new(IPAddress.IPv6Loopback, 401),
            new(IPAddress.IPv6Loopback, 402),
            new(IPAddress.IPv6Loopback, 403),
            new(IPAddress.IPv6Loopback, 404),
        };
        byte[] buffer = new byte[32];
        try
        {
            InstallOrderedWakeHook(payloads, sources);
            Assert.IsTrue(receiver.TryReceiveMacWakeForTest(buffer, out _));
            Assert.AreEqual(3, receiver.ReceiveQueued(4));
            CollectionAssert.AreEqual(payloads[1], receiver.QueuedDatagram(0).ToArray());
        }
        finally
        {
            MacUdpNative.ReceiveHook = null;
            MacUdpNative.ResetBatchAvailability();
            receiver.Dispose();
        }
    }

    private static void InstallOrderedWakeHook(byte[][] payloads, IPEndPoint[] sources)
    {
        MacUdpNative.ResetBatchAvailability();
        MacUdpNative.ReceiveHook = (int _, MacUdpNative.MessageHeaderX[] headers, int count, out int error) =>
        {
            int available = Math.Min(payloads.Length, count);
            var vectors = MacUdpNative.Vectors;
            for (int i = 0; i < available; i++)
            {
                Marshal.Copy(payloads[i], 0, vectors[i].Base, payloads[i].Length);
                var packed = new byte[MacUdp.AddressLengthV6];
                Assert.IsTrue(MacUdp.TryPackAddress(sources[i], packed, out int packedLength));
                Marshal.Copy(packed, 0, headers[i].Name, packedLength);
                headers[i].NameLength = (uint)packedLength;
                headers[i].DataLength = (nuint)payloads[i].Length;
            }

            error = 0;
            return available;
        };
    }

    [TestMethod]
    public void ReceiveQueuedPrefersTheMacProbeOverTheBatchRead()
    {
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.41"), 4500);
        byte[] payload = [7, 7, 7, 7];
        Assert.AreEqual(0, receiver.ReceiveQueued(1));
        int calls = 0;
        try
        {
            MacUdp.ReceiveProbe = (Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int error) =>
            {
                calls++;
                payload.AsSpan().CopyTo(buffer);
                Assert.IsTrue(MacUdp.TryPackAddress(peer, rawAddress, out addressLength));
                error = 0;
                return payload.Length;
            };
            Assert.AreEqual(1, receiver.ReceiveQueued(1));
            Assert.AreEqual(1, calls);
            CollectionAssert.AreEqual(payload, receiver.QueuedDatagram(0).ToArray());
            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdp.ReceiveProbe = null;
        }
    }

    [TestMethod]
    public async Task SendAsyncCompletesInlineOrFallsBackThroughTheProbe()
    {
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        byte[] payload = [1, 2, 3, 4];
        try
        {
            MacUdp.SendProbe = static (out int error) =>
            {
                error = 0;
                return 4;
            };
            ValueTask<int> inline = sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.IsTrue(inline.IsCompletedSuccessfully);
            Assert.AreEqual(4, inline.IsCompleted ? inline.Result : await inline);

            MacUdp.SendProbe = static (out int error) =>
            {
                error = MacUdp.Again;
                return -1;
            };
            int sent = await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.AreEqual(payload.Length, sent);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public async Task AFullSendBufferWaitsForWritabilityInsteadOfSpinning()
    {
        // A send that finds the queue full used to be re-read in place for a bounded 100 us window. On a
        // three-core runner that spin held the core the receive pump needs, so the queue drained later and CPU
        // per request doubled. The probe is consulted once and the send then waits for writability.
        using UdpSocketTransport sender = Open(AddressFamily.InterNetwork);
        using UdpSocketTransport receiver = Open(AddressFamily.InterNetwork);
        byte[] payload = [1, 2, 3, 4];
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                error = MacUdp.Again;
                return -1;
            };

            int sent = await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
            Assert.AreEqual(payload.Length, sent);
            Assert.AreEqual(1, calls, "a full buffer is offered to sendto once, not re-read in a spin");
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public async Task ReceiveAsyncAndQueuedDrainUseTheMacProbe()
    {
        await AssertProbeReceive(AddressFamily.InterNetwork, new IPEndPoint(IPAddress.Parse("192.0.2.20"), 4500));
        await AssertProbeReceive(AddressFamily.InterNetworkV6, new IPEndPoint(IPAddress.Parse("2001:db8::2"), 4501));
    }

    [TestMethod]
    public void DarwinSyscallIsAbsentOffMac()
    {
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        var payload = new byte[] { 1 };
        var address = new byte[MacUdp.AddressLengthV4];
        var buffer = new byte[8];
        Assert.ThrowsExactly<DllNotFoundException>(() => MacUdpNative.Send(1, payload, address, MacUdp.MessageDontWait, out _));
        Assert.ThrowsExactly<DllNotFoundException>(() => MacUdpNative.Receive(1, buffer, address, MacUdp.MessageDontWait, out _, out _));
    }

    [TestMethod]
    public void SocketRoundTripOnMacOrTheSafeFallback()
    {
        if (!OperatingSystem.IsMacOS())
        {
            using Socket idle = Bind(AddressFamily.InterNetwork, out _);
            Span<byte> buffer = stackalloc byte[8];
            Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
            Assert.IsFalse(MacUdp.TryReceiveOne(idle, buffer, raw, out int addressLength, out int received));
            Assert.AreEqual(0, addressLength);
            Assert.AreEqual(0, received);
            return;
        }

        RoundTrip(AddressFamily.InterNetwork);
        RoundTrip(AddressFamily.InterNetworkV6);
    }

    private static async Task AssertProbeReceive(AddressFamily family, IPEndPoint peer)
    {
        using UdpSocketTransport receiver = Open(family);
        byte[] payload = [7, 7, 7];
        int calls = 0;
        MacUdp.ReceiveProbe = (Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int error) =>
        {
            calls++;
            if (calls == 1)
            {
                payload.CopyTo(buffer);
                Assert.IsTrue(MacUdp.TryPackAddress(peer, rawAddress, out addressLength));
                error = 0;
                return payload.Length;
            }

            if (calls == 2)
            {
                buffer[0] = 1;
                rawAddress[0] = 16;
                rawAddress[1] = 1;
                addressLength = 16;
                error = 0;
                return 1;
            }

            addressLength = 0;
            error = MacUdp.Again;
            return -1;
        };
        try
        {
            var buffer = new byte[32];
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            ValueTask<UdpReceived> blocked = receiver.ReceiveAsync(buffer, cancel.Token);
            Assert.IsFalse(blocked.IsCompletedSuccessfully);
            await AssertCanceled(blocked);

            ValueTask<UdpReceived> inline = receiver.ReceiveAsync(buffer, CancellationToken.None);
            Assert.IsTrue(inline.IsCompletedSuccessfully, family.ToString());
            UdpReceived received = inline.IsCompleted ? inline.Result : await inline;
            Assert.AreEqual(payload.Length, received.Count);
            CollectionAssert.AreEqual(payload, buffer.AsSpan(0, received.Count).ToArray());
            Assert.AreEqual(peer.Port, received.Remote.Port);
            Assert.AreEqual(peer.Address, received.Remote.Address);

            ValueTask<UdpReceived> malformed = receiver.ReceiveAsync(buffer, CancellationToken.None);
            Assert.IsTrue(malformed.IsCompletedSuccessfully);
            UdpReceived broken = malformed.IsCompleted ? malformed.Result : await malformed;
            Assert.AreEqual(1, broken.Count);
            Assert.AreEqual(0, broken.Remote.Port);

            calls = 0;
            MacUdp.ReceiveProbe = (Span<byte> buffer2, Span<byte> rawAddress, out int addressLength, out int error) =>
            {
                calls++;
                if (calls == 1)
                {
                    payload.CopyTo(buffer2);
                    Assert.IsTrue(MacUdp.TryPackAddress(peer, rawAddress, out addressLength));
                    error = 0;
                    return payload.Length;
                }

                if (calls == 2)
                {
                    rawAddress[1] = 99;
                    addressLength = 16;
                    error = 0;
                    return 1;
                }

                addressLength = 0;
                error = MacUdp.Again;
                return -1;
            };
            int drained = receiver.ReceiveQueued(4);
            Assert.AreEqual(1, drained, family.ToString());
            CollectionAssert.AreEqual(payload, receiver.QueuedDatagram(0).ToArray());
            Assert.AreEqual(peer.Port, receiver.QueuedRemote(0).Port);
            receiver.ReleaseQueued();
        }
        finally
        {
            MacUdp.ReceiveProbe = null;
        }
    }

    [TestMethod]
    public void TrySendBatchSendsEveryDatagramWithOneAddressPack()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<byte> first = new byte[] { 1, 2, 3, 4 };
        ReadOnlyMemory<byte> second = new byte[] { 5, 6, 7, 8 };
        ReadOnlyMemory<byte> third = new byte[] { 9, 9 };
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new[] { first, second, third };
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                error = 0;
                return calls switch
                {
                    1 => 4,
                    2 => 4,
                    _ => 2
                };
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
            Assert.AreEqual(3, calls);
            Assert.AreEqual(3, sentDatagrams);
            Assert.AreEqual(10, sentBytes);
            Assert.IsFalse(wouldBlock);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public void TrySendBatchStopsOnWouldBlockAndKeepsAcceptedDatagrams()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2, 3, 4 },
            new byte[] { 5, 6, 7, 8 },
            new byte[] { 9, 9, 9, 9 }
        };
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                if (calls < 3)
                {
                    error = 0;
                    return 4;
                }

                error = MacUdp.Again;
                return -1;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
            Assert.AreEqual(3, calls);
            Assert.AreEqual(2, sentDatagrams);
            Assert.AreEqual(8, sentBytes);
            Assert.IsTrue(wouldBlock);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public void TrySendBatchRetriesEintrThenContinuesTheBatch()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2, 3, 4 },
            new byte[] { 5, 6 }
        };
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                if (calls == 1)
                {
                    error = MacUdp.Interrupted;
                    return -1;
                }

                error = 0;
                return calls == 2 ? 4 : 2;
            };

            Assert.IsTrue(MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
            Assert.AreEqual(3, calls);
            Assert.AreEqual(2, sentDatagrams);
            Assert.AreEqual(6, sentBytes);
            Assert.IsFalse(wouldBlock);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public void TrySendBatchRejectsAnEmptyBatchAMissingProbeAnEmptyDatagramAndADisposedSocket()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> none = Array.Empty<ReadOnlyMemory<byte>>();
        Assert.IsFalse(MacUdp.TrySendBatch(socket, none, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock));
        Assert.AreEqual(0, sentDatagrams);
        Assert.AreEqual(0, sentBytes);
        Assert.IsFalse(wouldBlock);

        if (!OperatingSystem.IsMacOS())
        {
            ReadOnlyMemory<ReadOnlyMemory<byte>> one = new ReadOnlyMemory<byte>[] { new byte[] { 1, 2, 3, 4 } };
            Assert.IsFalse(MacUdp.TrySendBatch(socket, one, destination, out _, out _, out wouldBlock));
            Assert.IsFalse(wouldBlock);
        }

        ReadOnlyMemory<ReadOnlyMemory<byte>> emptyThen = new ReadOnlyMemory<byte>[]
        {
            ReadOnlyMemory<byte>.Empty,
            new byte[] { 1, 2, 3, 4 }
        };
        int calls = 0;
        try
        {
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                error = 0;
                return 4;
            };
            Assert.IsFalse(MacUdp.TrySendBatch(socket, emptyThen, destination, out sentDatagrams, out sentBytes, out wouldBlock));
            Assert.AreEqual(0, calls);
            Assert.AreEqual(0, sentDatagrams);

            calls = 0;
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                error = MacUdp.Interrupted;
                return -1;
            };
            ReadOnlyMemory<ReadOnlyMemory<byte>> interrupted = new ReadOnlyMemory<byte>[] { new byte[] { 1, 2, 3, 4 } };
            Assert.IsFalse(MacUdp.TrySendBatch(socket, interrupted, destination, out sentDatagrams, out _, out wouldBlock));
            Assert.AreEqual(5, calls);
            Assert.AreEqual(0, sentDatagrams);
            Assert.IsFalse(wouldBlock);
        }
        finally
        {
            MacUdp.SendProbe = null;
        }

        socket.Dispose();
        MacUdp.SendProbe = static (out int error) =>
        {
            error = 0;
            return 4;
        };
        try
        {
            ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[] { new byte[] { 1, 2, 3, 4 } };
            Assert.IsFalse(MacUdp.TrySendBatch(socket, batch, destination, out _, out _, out _));
        }
        finally
        {
            MacUdp.SendProbe = null;
        }
    }

    [TestMethod]
    public async Task SendBatchAsyncUsesTheDarwinBatchAndContinuesAfterAPartialWouldBlock()
    {
        using UdpSocketTransport transport = Open(AddressFamily.InterNetwork);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            new byte[] { 1, 2, 3, 4 },
            new byte[] { 5, 6, 7, 8 }
        };
        int calls = 0;
        bool counters = QuicPathCounters.Enabled;
        try
        {
            QuicPathCounters.Enabled = true;
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                error = 0;
                return 4;
            };

            int sent = await transport.SendBatchAsync(batch, destination, CancellationToken.None);
            Assert.AreEqual(8, sent);
            Assert.AreEqual(2, calls);

            // The batch call finds the queue full on its first datagram. The remainder keeps this connection's
            // own sendto path, which is the probe here. A datagram the queue still refuses is offered to sendto
            // once and then waits for writability instead of re-reading the same full buffer in a spin.
            calls = 0;
            MacUdp.SendProbe = (out int error) =>
            {
                calls++;
                if (calls == 1)
                {
                    error = MacUdp.Again;
                    return -1;
                }

                error = 0;
                return 4;
            };

            int remainder = await transport.SendBatchAsync(batch, destination, CancellationToken.None);
            Assert.AreEqual(8, remainder);
            Assert.AreEqual(3, calls, "one batch call plus one sendto per datagram, with no repeat on a full buffer");
        }
        finally
        {
            MacUdp.SendProbe = null;
            QuicPathCounters.Enabled = counters;
        }
    }

    [TestMethod]
    public void AZeroCopyBatchRejectsMemoryThatCannotBePinnedAsAnArray()
    {
        using Socket socket = Bind(AddressFamily.InterNetwork, out _);
        var destination = new IPEndPoint(IPAddress.Loopback, 9);
        var owner = new OwnerMemoryManager(new byte[] { 1, 2, 3, 4 });
        ReadOnlyMemory<ReadOnlyMemory<byte>> batch = new ReadOnlyMemory<byte>[]
        {
            owner.Memory,
            new byte[] { 5, 6, 7, 8 },
        };
        int calls = 0;
        try
        {
            MacUdpNative.SendHook = (int _, MacUdpNative.MessageHeaderX[] _, int _, out int error) =>
            {
                calls++;
                error = 0;
                return 2;
            };
            bool sent = MacUdp.TrySendBatch(socket, batch, destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock);
            if (!OperatingSystem.IsMacOS())
            {
                Assert.IsFalse(sent, "a non-array-backed batch takes the per-datagram fallback");
                Assert.AreEqual(0, calls);
                Assert.AreEqual(0, sentDatagrams);
                Assert.AreEqual(0, sentBytes);
                Assert.IsFalse(wouldBlock);
            }
            else
            {
                Assert.IsTrue(sent || wouldBlock);
                Assert.IsTrue(sentDatagrams is >= 0 and <= 2);
            }
        }
        finally
        {
            MacUdpNative.SendHook = null;
        }
    }

    private sealed class OwnerMemoryManager : MemoryManager<byte>
    {
        private readonly byte[] _buffer;

        internal OwnerMemoryManager(byte[] buffer) => _buffer = buffer;

        public override Span<byte> GetSpan() => _buffer;

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private static void RoundTrip(AddressFamily family)
    {
        using Socket sender = Bind(family, out IPEndPoint senderLocal);
        using Socket receiver = Bind(family, out _);
        var destination = (IPEndPoint)receiver.LocalEndPoint!;
        byte[] payload = family == AddressFamily.InterNetworkV6 ? [1, 2, 3, 4, 5] : [9, 8, 7];
        Assert.IsTrue(MacUdp.TrySendOne(sender, payload, destination, out int sent, out bool wouldBlock));
        Assert.IsFalse(wouldBlock);
        Assert.AreEqual(payload.Length, sent);
        Assert.IsTrue(receiver.Poll(1_000_000, SelectMode.SelectRead));

        Span<byte> buffer = stackalloc byte[64];
        Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
        Assert.IsTrue(MacUdp.TryReceiveOne(receiver, buffer, raw, out int addressLength, out int received));
        Assert.AreEqual(payload.Length, received);
        Assert.IsTrue(buffer.Slice(0, received).SequenceEqual(payload));
        Span<byte> address = stackalloc byte[16];
        Assert.IsTrue(MacUdp.TryUnpackAddress(raw, addressLength, address, out int addressBytes, out int port));
        Assert.AreEqual(senderLocal.Port, port);
        Assert.IsTrue(address.Slice(0, addressBytes).SequenceEqual(senderLocal.Address.GetAddressBytes()));
    }

    private static async Task AssertCanceled(ValueTask<UdpReceived> pending)
    {
        var finished = pending.AsTask();
        Task completed = await Task.WhenAny(finished, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreSame(finished, completed, "receive did not observe cancellation");
        try
        {
            await finished;
            Assert.Fail("receive completed after cancellation");
        }
        catch (OperationCanceledException)
        {
        }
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
        socket.Bind(new IPEndPoint(loopback, 0));
        local = (IPEndPoint)socket.LocalEndPoint!;
        return socket;
    }
}
