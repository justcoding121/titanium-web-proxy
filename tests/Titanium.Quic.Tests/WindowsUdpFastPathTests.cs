using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>Winsock <c>recvfrom</c> and <c>sendto</c> without a <see cref="SocketException"/> for an empty queue.</summary>
[TestClass]
public sealed class WindowsUdpFastPathTests
{
    [TestMethod]
    public void AReceiveCopiesTheDatagramThenReportsWouldBlock()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RoundTrip(AddressFamily.InterNetwork);
        RoundTrip(AddressFamily.InterNetworkV6);
    }

    [TestMethod]
    public void ASendReachesThePeerOnBothFamilies()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.AreEqual(WindowsUdp.SockAddrLengthV4, SendAndRead(AddressFamily.InterNetwork));
        Assert.AreEqual(WindowsUdp.SockAddrLengthV6, SendAndRead(AddressFamily.InterNetworkV6));
    }

    [TestMethod]
    public async Task ReceiveAsyncCompletesInlineWhenADatagramIsAlreadyQueued()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await AssertQueuedReceive(AddressFamily.InterNetwork);
        await AssertQueuedReceive(AddressFamily.InterNetworkV6);
    }

    [TestMethod]
    public async Task ReceiveAsyncWaitsWhenEmptyAndHonorsCancellation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await AssertEmptyAndCancel(AddressFamily.InterNetwork);
        await AssertEmptyAndCancel(AddressFamily.InterNetworkV6);
    }

    private static async Task AssertQueuedReceive(AddressFamily family)
    {
        using UdpSocketTransport sender = Open(family);
        using UdpSocketTransport receiver = Open(family);
        byte[] payload = family == AddressFamily.InterNetworkV6 ? [1, 2, 3, 4, 5] : [9, 8, 7];
        await SendAndWait(sender, receiver, payload);

        var buffer = new byte[64];
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        ValueTask<UdpReceived> pending = receiver.ReceiveAsync(buffer, cancel.Token);
        if (FastReceive)
        {
            Assert.IsTrue(pending.IsCompletedSuccessfully, family + " queued datagram");
            UdpReceived received = pending.IsCompleted ? pending.Result : await pending;
            Assert.AreEqual(payload.Length, received.Count, family.ToString());
            CollectionAssert.AreEqual(payload, buffer.AsSpan(0, received.Count).ToArray());
            Assert.AreEqual(sender.LocalEndpoint.Port, received.Remote.Port);
            Assert.AreEqual(sender.LocalEndpoint.Address, received.Remote.Address);

            byte[] second = [4, 4, 4, 4];
            var again = new byte[64];
            await SendAndWait(sender, receiver, second);
            ValueTask<UdpReceived> follow = receiver.ReceiveAsync(again, cancel.Token);
            Assert.IsTrue(follow.IsCompletedSuccessfully, family + " second datagram");
            UdpReceived repeated = follow.IsCompleted ? follow.Result : await follow;
            Assert.AreEqual(second.Length, repeated.Count);
            Assert.AreSame(received.Remote, repeated.Remote, family + " cached peer");
        }
        else
        {
            // The switch selects the managed overlapped receive. The datagram must still arrive, and this path is not required to finish inline.
            UdpReceived waited = await pending;
            Assert.AreEqual(payload.Length, waited.Count, family.ToString());
            CollectionAssert.AreEqual(payload, buffer.AsSpan(0, waited.Count).ToArray());
        }

        using var denied = new CancellationTokenSource();
        denied.Cancel();
        await SendAndWait(sender, receiver, payload);
        ValueTask<UdpReceived> blocked = receiver.ReceiveAsync(buffer, denied.Token);
        Assert.IsFalse(blocked.IsCompletedSuccessfully, family + " cancelled token");
        await AssertCanceled(blocked);
        using var live = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        UdpReceived kept = await receiver.ReceiveAsync(buffer, live.Token);
        Assert.AreEqual(payload.Length, kept.Count, family + " datagram survived cancellation");
    }

    private static async Task AssertEmptyAndCancel(AddressFamily family)
    {
        using UdpSocketTransport receiver = Open(family);
        var buffer = new byte[64];
        using var cancel = new CancellationTokenSource();
        ValueTask<UdpReceived> pending = receiver.ReceiveAsync(buffer, cancel.Token);
        Assert.IsFalse(pending.IsCompleted, family + " empty queue");
        cancel.Cancel();
        await AssertCanceled(pending);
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

    private static async Task SendAndWait(UdpSocketTransport sender, UdpSocketTransport receiver, byte[] payload)
    {
        int sent = await sender.SendAsync(payload, receiver.LocalEndpoint, CancellationToken.None);
        Assert.AreEqual(payload.Length, sent);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (!receiver.DatagramPending)
        {
            if (DateTime.UtcNow >= until)
            {
                Assert.Fail("datagram was not queued");
            }

            await Task.Delay(1);
        }
    }

    private static UdpSocketTransport Open(AddressFamily family)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        return new UdpSocketTransport(new IPEndPoint(loopback, 0));
    }

    private static bool FastReceive =>
        OperatingSystem.IsWindows()
        && !string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal);

    private static void RoundTrip(AddressFamily family)
    {
        using Socket sender = Bind(family, out IPEndPoint senderLocal);
        using Socket receiver = Bind(family, out _);
        receiver.Blocking = false;

        Span<byte> buffer = stackalloc byte[64];
        Span<byte> from = stackalloc byte[WindowsUdp.SockAddrLengthV6];
        Assert.IsFalse(WindowsUdp.TryReceiveFrom(receiver, buffer, from, out _, out int empty, out bool blocked));
        Assert.IsTrue(blocked, family + " empty queue");
        Assert.AreEqual(0, empty);

        byte[] payload = family == AddressFamily.InterNetworkV6 ? [1, 2, 3, 4, 5] : [9, 8, 7];
        int addressLength = SendTo(sender, receiver, payload);
        Assert.AreEqual(family == AddressFamily.InterNetworkV6 ? WindowsUdp.SockAddrLengthV6 : WindowsUdp.SockAddrLengthV4, addressLength);
        Assert.IsTrue(receiver.Poll(1_000_000, SelectMode.SelectRead), family + " datagram did not arrive");

        Assert.IsTrue(WindowsUdp.TryReceiveFrom(receiver, buffer, from, out int got, out int received, out bool again));
        Assert.IsFalse(again);
        Assert.IsTrue(got >= (family == AddressFamily.InterNetworkV6 ? 24 : 8), "sockaddr " + got);
        Assert.AreEqual(payload.Length, received);
        CollectionAssert.AreEqual(payload, buffer[..received].ToArray());

        int port = (from[2] << 8) | from[3];
        Assert.AreEqual(senderLocal.Port, port);
        int offset = family == AddressFamily.InterNetworkV6 ? 8 : 4;
        Span<byte> expect = stackalloc byte[16];
        Assert.IsTrue(senderLocal.Address.TryWriteBytes(expect, out int written));
        Assert.IsTrue(from.Slice(offset, written).SequenceEqual(expect[..written]), family.ToString());

        Assert.IsFalse(WindowsUdp.TryReceiveFrom(receiver, buffer, from, out _, out int after, out bool drained));
        Assert.IsTrue(drained, family + " drained queue");
        Assert.AreEqual(0, after);
    }

    private static int SendAndRead(AddressFamily family)
    {
        using Socket sender = Bind(family, out _);
        using Socket receiver = Bind(family, out _);
        receiver.Blocking = false;
        byte[] payload = [4, 5, 6, 7];
        int length = SendTo(sender, receiver, payload);
        Assert.IsTrue(receiver.Poll(1_000_000, SelectMode.SelectRead));
        var buffer = new byte[32];
        int got = receiver.Receive(buffer);
        Assert.AreEqual(payload.Length, got);
        CollectionAssert.AreEqual(payload, buffer.AsSpan(0, got).ToArray());
        return length;
    }

    private static int SendTo(Socket sender, Socket receiver, byte[] payload)
    {
        var target = (IPEndPoint)receiver.LocalEndPoint!;
        Span<byte> raw = stackalloc byte[WindowsUdp.SockAddrLengthV6];
        int length = WindowsUdp.WriteSockAddr(raw, target);
        Assert.AreNotEqual(0, length);
        Assert.IsTrue(WindowsUdp.TrySendTo(sender, payload, raw[..length], out int sent, out bool wouldBlock));
        Assert.IsFalse(wouldBlock);
        Assert.AreEqual(payload.Length, sent);
        return length;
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
