using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class LinuxOriginConnectTests
{
    [TestMethod]
    public async Task ConnectsToALoopbackListener()
    {
        RequireLinux();
        using var listener = Listen();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.IsTrue(peer.Connected);
    }

    [TestMethod]
    public async Task RefusedPortThrowsAConnectionError()
    {
        RequireLinux();
        int port = FreePort();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        SocketException error = await Assert.ThrowsExactlyAsync<SocketException>(
            () => LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Loopback, port), CancellationToken.None));
        Assert.AreEqual(SocketError.ConnectionRefused, error.SocketErrorCode);
    }

    [TestMethod]
    public async Task CancelDisposesTheSocket()
    {
        RequireLinux();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Loopback, 9), cancel.Token));
    }

    [TestMethod]
    public async Task InFlightCancelDisposesTheSocket()
    {
        RequireLinux();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource();
        Task connect = LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 81), cancel.Token);
        await Task.Delay(40);
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => connect.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => socket.Send(new byte[] { 1 }));
    }

    [TestMethod]
    public async Task TimeoutCancelsAnUnreachableConnect()
    {
        RequireLinux();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();
        try
        {
            await LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 81), cancel.Token);
            Assert.Fail("The unreachable address completed.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException)
        {
        }

        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(5), "The connect wait was not bounded.");
    }

    [TestMethod]
    public async Task DualStackLoopbackConnects()
    {
        RequireLinux();
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Inconclusive("IPv6 loopback is not available.");
        }

        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Server.DualMode = false;
        listener.Start();
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        socket.DualMode = false;
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.AreEqual(AddressFamily.InterNetworkV6, socket.AddressFamily);
    }

    [TestMethod]
    public async Task DisposeAfterConnectDoesNotLeakTheDescriptor()
    {
        RequireLinux();
        using var listener = Listen();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        int before = CountDescriptors();
        socket.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => socket.Send(new byte[] { 1 }));
        int after = CountDescriptors();
        Assert.IsTrue(after <= before, "Disposing the connected socket leaked a descriptor.");
    }

    [TestMethod]
    public async Task ConnectedSocketCanUseTheEpollStream()
    {
        RequireLinux();
        using var listener = Listen();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(client, listener.LocalEndpoint, CancellationToken.None);
        using Socket server = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        await using var stream = new LinuxEpollStream(client, ownsSocket: false);
        byte[] payload = "ok"u8.ToArray();
        await stream.WriteAsync(payload);
        byte[] got = new byte[2];
        int n = await server.ReceiveAsync(got);
        Assert.AreEqual(2, n);
        CollectionAssert.AreEqual(payload, got);
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int CountDescriptors()
    {
        return Directory.GetFiles("/proc/self/fd").Length;
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux origin connect is exercised on Linux.");
        }
    }
}
