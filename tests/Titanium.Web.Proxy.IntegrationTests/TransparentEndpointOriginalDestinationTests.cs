#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Transparent;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     An <see cref="IOriginalDestinationResolver" /> a test can dictate: it returns a fixed destination or
///     declines, and it records every call. Loopback only.
/// </summary>
internal sealed class StubOriginalDestinationResolver : IOriginalDestinationResolver,
    ISocketOriginalDestinationResolver
{
    private readonly (string HostName, int Port)? viaSocket;
    private readonly (string HostName, int Port)? viaEndpoints;

    public StubOriginalDestinationResolver((string HostName, int Port)? viaSocket,
        (string HostName, int Port)? viaEndpoints = null)
    {
        this.viaSocket = viaSocket;
        this.viaEndpoints = viaEndpoints;
    }

    public int SocketCalls { get; private set; }

    public int EndpointCalls { get; private set; }

    public (string hostName, int port)? ResolveFromSocket(Socket socket)
    {
        SocketCalls++;
        return viaSocket;
    }

    public ValueTask<(string hostName, int port)?> ResolveAsync(IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint, string? sniHostName, CancellationToken cancellationToken)
    {
        EndpointCalls++;
        return new ValueTask<(string, int)?>(viaEndpoints);
    }
}

/// <summary>
///     A resolver that implements only the endpoint contract (no socket access), so the fallback branch
///     of the listener's resolution is exercised. Loopback only.
/// </summary>
internal sealed class EndpointOnlyDestinationResolver : IOriginalDestinationResolver
{
    private readonly (string HostName, int Port)? answer;
    private readonly bool throwInstead;

    public EndpointOnlyDestinationResolver((string HostName, int Port)? answer, bool throwInstead = false)
    {
        this.answer = answer;
        this.throwInstead = throwInstead;
    }

    public int Calls { get; private set; }

    public ValueTask<(string hostName, int port)?> ResolveAsync(IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint, string? sniHostName, CancellationToken cancellationToken)
    {
        Calls++;
        if (throwInstead) throw new UnauthorizedAccessException("Operation not permitted");
        return new ValueTask<(string, int)?>(answer);
    }
}

/// <summary>
///     The original-destination resolver wired onto a transparent listener. Before this, only the QUIC
///     endpoint could use a resolver; these cases prove the TCP listener consults it, prefers it over the
///     static forward target, and degrades to that target when the resolver declines.
/// </summary>
[TestClass]
public class TransparentEndpointOriginalDestinationTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task TransparentListener_WithAResolver_UsesTheResolvedDestination()
    {
        // A plain HTTP origin on loopback, addressed through a transparent listener that has no
        // ForwardHost: only the resolver can tell the proxy where to go.
        using var origin = new LoopbackHttpServer("resolved-ok");

        var resolver = new StubOriginalDestinationResolver(("127.0.0.1", origin.Port));
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            OriginalDestinationResolver = resolver,
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);

            var request = System.Text.Encoding.ASCII.GetBytes(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            await client.SendAsync(request, SocketFlags.None, cts.Token);

            var response = await ReadAllAsync(client, cts.Token);
            StringAssert.Contains(response, "resolved-ok");
            Assert.IsTrue(resolver.SocketCalls > 0 || resolver.EndpointCalls > 0,
                "The listener must consult the endpoint's original-destination resolver.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransparentListener_ResolverDeclines_FallsBackToTheForwardTarget()
    {
        using var origin = new LoopbackHttpServer("forward-ok");

        var resolver = new StubOriginalDestinationResolver(viaSocket: null, viaEndpoints: null);
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            // ForwardCleartext is what tells the listener the fallback target speaks plain HTTP; without it
            // the reverse listener opens origin TLS, which is the pre-existing documented contract.
            ForwardCleartext = true,
            OriginalDestinationResolver = resolver,
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);

            var request = System.Text.Encoding.ASCII.GetBytes(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            await client.SendAsync(request, SocketFlags.None, cts.Token);

            var response = await ReadAllAsync(client, cts.Token);
            StringAssert.Contains(response, "forward-ok");
            Assert.IsTrue(resolver.SocketCalls > 0,
                "Declining still counts as consulting the resolver, so the fallback is deliberate.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransparentListener_ThrowingResolver_FallsBackInsteadOfFailing()
    {
        using var origin = new LoopbackHttpServer("throw-ok");

        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            OriginalDestinationResolver = new ThrowingResolver(),
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);

            await client.SendAsync(
                System.Text.Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"),
                SocketFlags.None, cts.Token);

            var response = await ReadAllAsync(client, cts.Token);
            StringAssert.Contains(response, "throw-ok",
                "An unprivileged process cannot read NAT state; that must degrade, not break interception.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransparentListener_EndpointOnlyResolver_IsConsultedWhenItHasNoSocketAccess()
    {
        using var origin = new LoopbackHttpServer("endpoint-ok");

        // No ISocketOriginalDestinationResolver: the listener must fall through to the endpoint contract.
        var resolver = new EndpointOnlyDestinationResolver(("127.0.0.1", origin.Port));
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            ForwardCleartext = true,
            OriginalDestinationResolver = resolver,
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);

            await client.SendAsync(
                System.Text.Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"),
                SocketFlags.None, cts.Token);

            var response = await ReadAllAsync(client, cts.Token);
            StringAssert.Contains(response, "endpoint-ok");
            Assert.IsTrue(resolver.Calls > 0,
                "An endpoint-only resolver is consulted through ResolveAsync when it cannot see the socket.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransparentListener_EndpointOnlyResolverThrows_FallsBackToTheForwardTarget()
    {
        using var origin = new LoopbackHttpServer("endpoint-throw-ok");

        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            OriginalDestinationResolver = new EndpointOnlyDestinationResolver(null, throwInstead: true),
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);

            await client.SendAsync(
                System.Text.Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"),
                SocketFlags.None, cts.Token);

            var response = await ReadAllAsync(client, cts.Token);
            StringAssert.Contains(response, "endpoint-throw-ok",
                "An unprivileged resolver fault must degrade to the configured forward target.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    public void TransparentEndPoint_ResolverPropertyIsSettableAndDefaultsToNull()
    {
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        Assert.IsNull(endPoint.OriginalDestinationResolver);

        var resolver = new StubOriginalDestinationResolver(("127.0.0.1", 80));
        endPoint.OriginalDestinationResolver = resolver;
        Assert.AreSame(resolver, endPoint.OriginalDestinationResolver);
    }

    [TestMethod]
    public void QuicEndPoint_HasItsOwnResolverProperty()
    {
        var endPoint = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0);
        Assert.IsNull(endPoint.OriginalDestinationResolver);

        var resolver = new StubOriginalDestinationResolver(("127.0.0.1", 443));
        endPoint.OriginalDestinationResolver = resolver;
        // The QUIC surface hides the base declaration deliberately, so the two resolvers are independent.
        Assert.AreSame(resolver, ((IQuicInboundEndPoint)endPoint).OriginalDestinationResolver);
        Assert.IsNull(((TransparentBaseProxyEndPoint)endPoint).OriginalDestinationResolver);
    }

    private static async Task<string> ReadAllAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0) break;
            total += read;
        }

        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    private sealed class ThrowingResolver : IOriginalDestinationResolver
    {
        public ValueTask<(string hostName, int port)?> ResolveAsync(IPEndPoint localEndPoint,
            IPEndPoint remoteEndPoint, string? sniHostName, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("Operation not permitted");
    }

    /// <summary>A one-shot loopback HTTP origin that answers with a fixed marker and closes.</summary>
    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Task loop;
        private readonly string marker;

        public LoopbackHttpServer(string marker)
        {
            this.marker = marker;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            loop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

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
                            var buffer = new byte[4096];
                            _ = await stream.ReadAsync(buffer).ConfigureAwait(false);

                            var body = System.Text.Encoding.UTF8.GetBytes(marker);
                            var head = System.Text.Encoding.ASCII.GetBytes(string.Concat(
                                "HTTP/1.1 200 OK\r\nContent-Length: ", body.Length.ToString(),
                                "\r\nConnection: close\r\n\r\n"));
                            await stream.WriteAsync(head).ConfigureAwait(false);
                            await stream.WriteAsync(body).ConfigureAwait(false);
                            await stream.FlushAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is System.IO.IOException or SocketException
                                                       or ObjectDisposedException)
                        {
                            // The client went away; nothing to report.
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

/// <summary>
///     The self-proxy loop avoidance inside the connection factory. A system/PAC-resolved upstream that
///     names this proxy's own listener must fall back to DIRECT instead of throwing on every request,
///     and an unreachable candidate must advance to the next one.
/// </summary>
[TestClass]
public class SelfProxyUpstreamLoopTests
{
    [TestMethod]
    public void FailoverCursor_SkipsTheSelfReferenceAndKeepsTheRemoteCandidate()
    {
        var candidates = ScriptUpstreamProxyResolver.FilterSelf(new[]
        {
            SystemProxyCandidate.Create("127.0.0.1", 8080),
            SystemProxyCandidate.Create("203.0.113.5", 3128),
        }, [8080]);

        Assert.AreEqual(2, candidates.Count);
        Assert.AreEqual("203.0.113.5", candidates[0].HostName);
        Assert.IsTrue(candidates[1].IsDirect);
    }

    [TestMethod]
    public void FailoverCursor_OnlyASelfReference_LeavesDirect()
    {
        var candidates = ScriptUpstreamProxyResolver.FilterSelf(
            new[] { SystemProxyCandidate.Create("localhost", 8080) }, [8080]);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect,
            "Rather than throw from the connection factory, the request goes direct.");
    }

    [TestMethod]
    public void FailoverState_AdvancesPastTheDeadCandidate()
    {
        var state = new UpstreamFailoverState(ScriptUpstreamProxyResolver.FilterSelf(new[]
        {
            SystemProxyCandidate.Create("127.0.0.1", 8080),
            SystemProxyCandidate.Create("203.0.113.5", 3128),
        }, [8080]));

        Assert.AreEqual("203.0.113.5", state.Current.HostName);
        Assert.IsTrue(state.HasNext);
        Assert.IsTrue(state.Next()!.IsDirect);
        Assert.IsFalse(state.HasNext);
    }
}
