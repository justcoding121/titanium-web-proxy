using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2FailClosedCloseTests
{
    [TestMethod]
    [Timeout(15_000)]
    public async Task ShutdownAndDrainAsync_WithUnreadBytes_ClosesWithFinNotReset()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var acceptedTask = listener.AcceptSocketAsync();
        using var browser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await browser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await acceptedTask;

        using var connection = new TcpClientConnection(proxy, accepted);
        await using var client = new HttpClientStream(proxy, connection,
            new NetworkStream(accepted, ownsSocket: false), proxy.BufferPool, CancellationToken.None);

        var payload = new byte[16 * 1024];
        await browser.SendAsync(payload, SocketFlags.None);

        var queued = Stopwatch.StartNew();
        while (accepted.Available == 0 && queued.ElapsedMilliseconds < 2000)
            await Task.Delay(5);
        Assert.IsTrue(accepted.Available > 0, "Test payload must be queued in the proxy receive buffer.");

        await client.ShutdownAndDrainAsync(TimeSpan.FromMilliseconds(500));

        var receiveBuffer = new byte[64];
        var received = await browser.ReceiveAsync(receiveBuffer, SocketFlags.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, received, "Peer must observe a clean FIN, not a reset.");
    }
}
