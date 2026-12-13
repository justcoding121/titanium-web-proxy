#pragma warning disable CA1416

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Pac;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     The opt-in local PAC/WPAD endpoint as <see cref="ProxyServer" /> wires it: bound strictly to
///     loopback on an ephemeral port, served next to a real proxy listener, and released by
///     <see cref="ProxyServer.Stop" />. No OS proxy setting, firewall rule, or elevation is touched.
/// </summary>
[TestClass]
public class LocalPacServerLifecycleTests
{
    private static ExplicitProxyEndPoint LoopbackEndpoint() =>
        new(IPAddress.Loopback, 0, decryptSsl: false);

    [TestMethod]
    [Timeout(60_000)]
    public async Task Start_WithPacServerEnabled_ServesTheScriptOnLoopback()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.AddEndPoint(LoopbackEndpoint());
        proxy.EnablePacServer = true;
        proxy.PacServerOptions.BypassHosts.Add("*.corp.example");

        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.IsNotNull(proxy.PacServer, "Start() must bind the configured endpoint.");
            Assert.IsTrue(proxy.PacServer!.IsRunning);

            var url = proxy.PacServer.PacUrl;
            Assert.IsNotNull(url);
            Assert.AreEqual("127.0.0.1", url.Host, "The endpoint must advertise loopback, never a wildcard.");
            Assert.AreEqual(IPAddress.Loopback, proxy.PacServerOptions.ListenAddress);

            // A raw socket, not HttpClient: HttpClient resolves the machine's system proxy even for a
            // loopback URL on some hosts, and on a machine whose system proxy is itself a Titanium
            // listener that request would loop instead of reaching this endpoint.
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, proxy.PacServer.Port),
                cancellation.Token);

            var request = System.Text.Encoding.ASCII.GetBytes(
                "GET /proxy.pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            await socket.SendAsync(request, System.Net.Sockets.SocketFlags.None, cancellation.Token);

            var buffer = new byte[8192];
            var received = 0;
            while (received < buffer.Length)
            {
                var read = await socket.ReceiveAsync(buffer.AsMemory(received), cancellation.Token);
                if (read == 0) break;
                received += read;
            }

            var response = System.Text.Encoding.UTF8.GetString(buffer, 0, received);
            StringAssert.StartsWith(response, "HTTP/1.1 200 OK");
            StringAssert.Contains(response, LocalPacServer.ContentType);
            StringAssert.Contains(response, "FindProxyForURL");
            StringAssert.Contains(response, "*.corp.example");
            StringAssert.Contains(response, proxy.ProxyEndPoints[0].Port.ToString(),
                "The advertised port is the proxy listener's real port.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Stop_ReleasesThePacListener()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.AddEndPoint(LoopbackEndpoint());
        proxy.EnablePacServer = true;

        proxy.Start(changeSystemProxySettings: false);
        var pacPort = proxy.PacServer!.Port;
        Assert.IsTrue(pacPort > 0);

        proxy.Stop();

        Assert.IsNull(proxy.PacServer, "Stop() must drop the endpoint so a restart rebinds it.");

        // The port must be bindable again immediately; a leaked listener would make a restart fail.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, pacPort);
        probe.Start();
        probe.Stop();

        // A second Start() must come up cleanly with a fresh endpoint.
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.IsNotNull(proxy.PacServer);
            Assert.IsTrue(proxy.PacServer!.IsRunning);
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Start_WithPacServerDisabled_BindsNothing()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.AddEndPoint(LoopbackEndpoint());

        Assert.IsFalse(proxy.EnablePacServer, "The endpoint is opt-in and off by default.");

        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.IsNull(proxy.PacServer);
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Start_WithPacServerOnATakenPort_RollsBackTheWholeStart()
    {
        // Occupy a port, then ask the PAC endpoint for exactly that port. Start() must fail
        // transactionally: no listener left behind, and ProxyRunning false.
        using var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var takenPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        using var proxy = new ProxyServer(false, false, false);
        proxy.AddEndPoint(LoopbackEndpoint());
        proxy.EnablePacServer = true;
        proxy.PacServerOptions.Port = takenPort;

        try
        {
            Assert.ThrowsExactly<System.Net.Sockets.SocketException>(() =>
                proxy.Start(changeSystemProxySettings: false));

            Assert.IsFalse(proxy.ProxyRunning, "A failed Start() must leave the instance not running.");
            Assert.IsNull(proxy.PacServer);
        }
        finally
        {
            blocker.Stop();
            if (proxy.ProxyRunning) proxy.Stop();
        }
    }

    [TestMethod]
    public void GetOwnListeningPorts_ReportsEachBoundPortOnce()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.AddEndPoint(LoopbackEndpoint());
        proxy.AddEndPoint(LoopbackEndpoint());

        // Before Start() the explicit ports are still 0, so nothing is reported.
        Assert.AreEqual(0, proxy.GetOwnListeningPorts().Count);

        proxy.Start(changeSystemProxySettings: false);
        try
        {
            var ports = proxy.GetOwnListeningPorts();
            Assert.AreEqual(2, ports.Count);
            Assert.AreEqual(ports.Count, ports.Distinct().Count(), "Each port is reported once.");
            Assert.IsTrue(ports.All(p => p > 0));
        }
        finally
        {
            proxy.Stop();
        }
    }
}
