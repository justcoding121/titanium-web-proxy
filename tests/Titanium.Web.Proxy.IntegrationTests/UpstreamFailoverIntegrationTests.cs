#pragma warning disable CA1416

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Ordered connect-failure failover for a system/PAC-resolved upstream list, end to end over
///     loopback: an unreachable candidate must advance to the next, ending with DIRECT, instead of failing
///     the request. No real upstream proxy is involved - the "proxy" is a closed loopback port.
/// </summary>
[TestClass]
public class UpstreamFailoverIntegrationTests
{
    /// <summary>A resolver that always answers with the given ordered candidates.</summary>
    private sealed class StaticCandidatesResolver : ISystemUpstreamProxyResolver
    {
        private readonly IReadOnlyList<SystemProxyCandidate> candidates;

        public StaticCandidatesResolver(params SystemProxyCandidate[] candidates)
        {
            this.candidates = candidates;
        }

        public SystemProxySource Source => SystemProxySource.PacScript;

        public bool UsesScript => true;

        public int Resolutions { get; private set; }

        public ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveAsync(Uri destination,
            CancellationToken cancellationToken)
        {
            Resolutions++;
            return new ValueTask<IReadOnlyList<SystemProxyCandidate>>(candidates);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A port nothing is listening on, on loopback.</summary>
    private static int ClosedLoopbackPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UnreachableUpstream_AdvancesToTheNextCandidateAndSucceedsDirectly()
    {
        using var origin = new SingleShotOrigin("failover-ok");

        var resolver = new StaticCandidatesResolver(
            SystemProxyCandidate.Create("127.0.0.1", ClosedLoopbackPort()),
            SystemProxyCandidate.Direct);

        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        proxy.AddEndPoint(endPoint);
        proxy.SystemUpstreamProxyResolver = resolver;
        proxy.ForwardToUpstreamGateway = true;

        proxy.Start(changeSystemProxySettings: false);
        try
        {
            var body = await SendThroughProxyAsync(endPoint.Port, origin);
            StringAssert.Contains(body, "failover-ok",
                "An unreachable first candidate must fall through to DIRECT, not fail the request.");
            Assert.IsTrue(resolver.Resolutions > 0, "The configured resolver is what produced the plan.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UpstreamPointingAtThisProxy_IsSkippedRatherThanLooped()
    {
        using var origin = new SingleShotOrigin("no-loop-ok");

        // Reserve a concrete port so the self-referencing resolver can name it before Start().
        var proxyPort = ClosedLoopbackPort();

        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, proxyPort, false);
        proxy.AddEndPoint(endPoint);

        // The resolver's only answer is this proxy's own listener: the classic self-referential
        // misconfiguration. The connection factory's guard must degrade it to DIRECT, never loop.
        proxy.SystemUpstreamProxyResolver = new SelfReferencingResolver(proxyPort);
        proxy.ForwardToUpstreamGateway = true;
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            var body = await SendThroughProxyAsync(endPoint.Port, origin);
            StringAssert.Contains(body, "no-loop-ok",
                "A resolved upstream naming this very listener must degrade to DIRECT, never loop.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    private sealed class SelfReferencingResolver : ISystemUpstreamProxyResolver
    {
        private readonly int port;

        public SelfReferencingResolver(int port)
        {
            this.port = port;
        }

        public SystemProxySource Source => SystemProxySource.WindowsWinInet;

        public bool UsesScript => false;

        public ValueTask<IReadOnlyList<SystemProxyCandidate>> ResolveAsync(Uri destination,
            CancellationToken cancellationToken)
        {
            // No filtering here on purpose: the connection factory's own guard must catch the loop.
            IReadOnlyList<SystemProxyCandidate> candidates =
            [
                SystemProxyCandidate.Create("127.0.0.1", port),
                SystemProxyCandidate.Direct,
            ];
            return new ValueTask<IReadOnlyList<SystemProxyCandidate>>(candidates);
        }

        public void Dispose()
        {
        }
    }

    private static async Task<string> SendThroughProxyAsync(int proxyPort, SingleShotOrigin origin)
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, proxyPort), cts.Token);

        var request = Encoding.ASCII.GetBytes(string.Concat(
            "GET ", origin.Url, " HTTP/1.1\r\nHost: 127.0.0.1:", origin.Port.ToString(),
            "\r\nConnection: close\r\n\r\n"));
        await client.SendAsync(request, SocketFlags.None, cts.Token);

        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await client.ReceiveAsync(buffer.AsMemory(total), cts.Token);
            if (read == 0) break;
            total += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>A loopback origin that answers a fixed body to any request and closes.</summary>
    private sealed class SingleShotOrigin : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Task loop;
        private readonly string marker;

        public SingleShotOrigin(string marker)
        {
            this.marker = marker;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            loop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public string Url => $"http://127.0.0.1:{Port}/";

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException
                                               or InvalidOperationException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var scratch = new byte[4096];
                            _ = await stream.ReadAsync(scratch).ConfigureAwait(false);

                            var body = Encoding.UTF8.GetBytes(marker);
                            var head = Encoding.ASCII.GetBytes(string.Concat(
                                "HTTP/1.1 200 OK\r\nContent-Length: ", body.Length.ToString(),
                                "\r\nConnection: close\r\n\r\n"));
                            await stream.WriteAsync(head).ConfigureAwait(false);
                            await stream.WriteAsync(body).ConfigureAwait(false);
                            await stream.FlushAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is System.IO.IOException or SocketException
                                                       or ObjectDisposedException)
                        {
                            // Client went away.
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            try
            {
                listener.Stop();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }

            try
            {
                loop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Expected on shutdown.
            }
        }
    }
}
