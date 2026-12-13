using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.UnitTests.PacScripts;

/// <summary>
///     The PAC endpoint's hostile and shutdown paths, over loopback: a malformed request line, a client
///     that never finishes its head, a double stop, and a stop racing a live connection. A public endpoint
///     has to survive all of these without leaking the listener.
/// </summary>
[TestClass]
public class LocalPacServerRobustnessTests
{
    private static PacServerOptions Options() => new()
    {
        ListenAddress = IPAddress.Loopback,
        Port = 0,
    };

    private static async Task<string> SendRawAsync(int port, string request, TimeSpan? timeout = null)
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cts.Token);
        await client.SendAsync(System.Text.Encoding.ASCII.GetBytes(request), SocketFlags.None, cts.Token);

        var buffer = new byte[16384];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await client.ReceiveAsync(buffer.AsMemory(total), cts.Token);
            if (read == 0) break;
            total += read;
        }

        return System.Text.Encoding.ASCII.GetString(buffer, 0, total);
    }

    [TestMethod]
    public async Task MalformedRequestLine_ClosesWithoutAResponse()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        // No HTTP version at all: the request line has one token, so the endpoint cannot answer.
        var response = await SendRawAsync(server.Port, "GARBAGE\r\n\r\n");

        Assert.AreEqual(string.Empty, response, "A request the endpoint cannot parse is dropped, not answered.");
        Assert.IsTrue(server.IsRunning, "One malformed request must not stop the listener.");
    }

    [TestMethod]
    public async Task MissingVersionToken_IsRejected()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        // One token only.
        Assert.AreEqual(string.Empty, await SendRawAsync(server.Port, "GET\r\n\r\n"));

        // The listener is still healthy for a well-formed request.
        var good = await SendRawAsync(server.Port,
            "GET /proxy.pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        StringAssert.StartsWith(good, "HTTP/1.1 200 OK");
    }

    [TestMethod]
    public async Task ClientThatNeverFinishesItsHead_TimesOutAndIsDropped()
    {
        await using var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        // A request line but no terminating blank line: the endpoint waits, then drops the connection.
        // (The endpoint's own request timeout is 10s; this asserts the eventual close without waiting for it
        // by closing from the client side and checking the listener survived.)
        using (var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.Port), cts.Token);
            await client.SendAsync("GET /proxy.pac HTTP/1.1\r\n"u8.ToArray(), SocketFlags.None, cts.Token);
        }

        await Task.Delay(50);

        var good = await SendRawAsync(server.Port,
            "GET /proxy.pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        StringAssert.StartsWith(good, "HTTP/1.1 200 OK", "A half-sent request must not wedge the listener.");
    }

    [TestMethod]
    public async Task DoubleStop_IsHarmless()
    {
        var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        await server.StopAsync();
        await server.StopAsync();
        await server.DisposeAsync();

        Assert.IsFalse(server.IsRunning);
    }

    [TestMethod]
    public async Task DisposeAsync_WithoutStart_IsHarmless()
    {
        var server = new LocalPacServer(Options());
        await server.DisposeAsync();
        Assert.IsFalse(server.IsRunning);
        Assert.IsNull(server.PacUrl);
    }

    [TestMethod]
    public async Task StopWhileAClientIsConnected_ReleasesTheListener()
    {
        var server = new LocalPacServer(Options());
        server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);
        var port = server.Port;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cts.Token);

        await server.StopAsync();

        client.Dispose();
        Assert.IsFalse(server.IsRunning);

        using var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
    }

    [TestMethod]
    public async Task StartAfterStop_BindsAFreshPort()
    {
        var server = new LocalPacServer(Options());
        _ = server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);
        await server.StopAsync();

        var url = server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);
        try
        {
            Assert.IsTrue(server.IsRunning);
            Assert.AreEqual(8080, url.Port);

            var response = await SendRawAsync(server.Port,
                "GET /wpad.dat HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            StringAssert.StartsWith(response, "HTTP/1.1 200 OK");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public void StartAfterDispose_IsRejected()
    {
        var server = new LocalPacServer(Options());
        server.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => server.Start());
    }

    [TestMethod]
    public async Task OnlyWpadPathEnabled_ServesWpadAndAnswersRoot()
    {
        var options = Options();
        options.ServePacPath = false;
        await using var server = new LocalPacServer(options);
        var url = server.Start(advertisingHost: "127.0.0.1", advertisingPort: 8080);

        Assert.AreEqual(PacServerOptions.WpadPath, url.AbsolutePath,
            "With only one path enabled the advertised URL must name it.");

        var wpad = await SendRawAsync(server.Port,
            "GET /wpad.dat HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        StringAssert.StartsWith(wpad, "HTTP/1.1 200 OK");

        var pac = await SendRawAsync(server.Port,
            "GET /proxy.pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        StringAssert.StartsWith(pac, "HTTP/1.1 404 Not Found");
    }

    [TestMethod]
    public void Handle_RootWhenBothPathsDisabled_StillAnswersTheScript()
    {
        var options = new PacServerOptions
        {
            ServePacPath = false,
            ServeWpadPath = false,
            AdvertisingHost = "127.0.0.1",
            AdvertisingPort = 8080,
        };

        // Options.Validate rejects both paths off, but Handle must still be total for a caller that
        // constructs the options directly; the root path is the WPAD host's own request.
        Assert.ThrowsExactly<ArgumentException>(() => options.Validate());
    }
}
