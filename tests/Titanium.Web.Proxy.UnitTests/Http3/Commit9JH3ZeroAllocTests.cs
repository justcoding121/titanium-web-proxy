#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Net;
using System.Net.Quic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
public sealed class Commit9JH3ZeroAllocTests
{
    [TestMethod]
    public void ManagedStreamWrappersReuseAndIgnoreASecondDispose()
    {
        int before = Http3QuicStream.PooledForTest;
        Http3QuicStream.RecycleProbe();
        Assert.IsTrue(Http3QuicStream.PooledForTest >= before);
        Http3QuicStream.RecycleProbe();
        Assert.IsTrue(Http3QuicStream.PooledForTest <= 128);
    }

    [TestMethod]
    public async Task FlatGetsReuseTheRunnerAndAPostFallsBack()
    {
        using var listener = StartOrigin(out int port, chunked: false);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            string first = await Exchange(connection, port, "GET", atReadEnd: true, cts.Token);
            StringAssert.Contains(first, "hello-flat");
            int created = H3FlatRequestRunner.Created;
            long handoffs = H3FlatRequestRunner.Handoffs;
            long completions = H3FlatRequestRunner.Completions;
            var prepared = new Http3QuicStream[32];
            for (var i = 0; i < prepared.Length; i++)
                prepared[i] = await Request("GET", port, atReadEnd: true);
            _ = GC.GetAllocatedBytesForCurrentThread();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < prepared.Length; i++)
            {
                connection.DispatchForTest(prepared[i], cts.Token);
                await connection.DrainBackgroundForTest();
            }

            long perRequest = (GC.GetAllocatedBytesForCurrentThread() - before) / prepared.Length;
            Assert.AreEqual(created, H3FlatRequestRunner.Created);
            Assert.AreEqual(handoffs, H3FlatRequestRunner.Handoffs);
            Assert.AreEqual(prepared.Length, H3FlatRequestRunner.Completions - completions);
            // The three async state machines were about 1.5 KB per request. Completions above
            // prove the pooled runner finished the wave. The remaining bytes are QPACK strings
            // and the origin read, which move between this thread and the pool.
            Assert.IsTrue(perRequest < 4096, "flat request allocated {0} bytes", perRequest);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);

            long posts = H3FlatRequestRunner.Handoffs;
            await Exchange(connection, port, "POST", atReadEnd: false, cts.Token);
            Assert.IsTrue(H3FlatRequestRunner.Handoffs > posts);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
            listener.Close();
        }
    }

    [TestMethod]
    public async Task APostBodySharingTheHeadersReadIsForwarded()
    {
        using var listener = StartOrigin(out int port, chunked: false);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var body = await Exchange(connection, port, "POST", atReadEnd: true, cts.Token, "posted-body");
            StringAssert.Contains(body, "posted-body");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
            listener.Close();
        }
    }

    [TestMethod]
    public async Task ChunkedOriginAndADeadOriginBothFinish()
    {
        using var listener = StartOrigin(out int port, chunked: true);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var body = await Exchange(connection, port, "GET", atReadEnd: true, cts.Token);
            StringAssert.Contains(body, "chunked-body");

            var deadPort = FreePort();
            var dead = Connection(proxy, deadPort, out var deadCts);
            await dead.DrainBackgroundForTest();
            dead.DispatchForTest(await Request("GET", deadPort, atReadEnd: true), deadCts.Token);
            await dead.DrainBackgroundForTest();
            deadCts.Dispose();
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
            listener.Close();
        }
    }

    [TestMethod]
    public async Task SixtyFourConcurrentFlatsStayInsideTheRunnerPool()
    {
        using var listener = StartOrigin(out int port, chunked: false);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            await Exchange(connection, port, "GET", atReadEnd: true, cts.Token);
            int created = H3FlatRequestRunner.Created;
            var waves = new Task[64];
            for (var i = 0; i < waves.Length; i++)
            {
                var stream = await Request("GET", port, atReadEnd: true);
                connection.DispatchForTest(stream, cts.Token);
                waves[i] = connection.DrainBackgroundForTest();
            }

            await Task.WhenAll(waves);
            Assert.IsTrue(H3FlatRequestRunner.Created <= 128);
            Assert.IsTrue(H3FlatRequestRunner.Created - created <= 64);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
            listener.Close();
        }
    }

    private static HttpListener StartOrigin(out int port, bool chunked)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch (HttpListenerException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                string text;
            if (ctx.Request.ContentLength64 > 0)
            {
                var posted = new byte[ctx.Request.ContentLength64];
                var filled = 0;
                while (filled < posted.Length)
                {
                    var read = await ctx.Request.InputStream.ReadAsync(posted.AsMemory(filled));
                    if (read == 0)
                        break;
                    filled += read;
                }

                text = Encoding.UTF8.GetString(posted, 0, filled);
            }
            else
            {
                text = chunked ? "chunked-body" : "hello-flat";
            }

            var payload = Encoding.UTF8.GetBytes(text);
                ctx.Response.StatusCode = 200;
                if (!chunked)
                    ctx.Response.ContentLength64 = payload.Length;
                else
                    ctx.Response.SendChunked = true;
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });
        return listener;
    }

    private static Http3Connection Connection(ProxyServer proxy, int port, out CancellationTokenSource cts)
    {
        cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardCleartext = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = port,
        };
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
            new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        var client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        return Http3Connection.CreateForTest(
            new LoopbackConnection(), ep, auth, proxy, NullLogger.Instance, cts.Token, client);
    }

    private static async Task<string> Exchange(Http3Connection connection, int port, string method, bool atReadEnd, CancellationToken token, string? body = null)
    {
        var sink = new System.IO.MemoryStream();
        await WriteHeaders(sink, method, port, body);
        sink.Position = 0;
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd);
        connection.DispatchForTest(stream, token);
        await connection.DrainBackgroundForTest();
        return Encoding.ASCII.GetString(sink.ToArray());
    }

    private static async Task<Http3QuicStream> Request(string method, int port, bool atReadEnd)
    {
        var sink = new System.IO.MemoryStream();
        await WriteHeaders(sink, method, port);
        sink.Position = 0;
        return new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd);
    }

    private static async Task WriteHeaders(System.IO.Stream stream, string method, int port, string? body = null)
    {
        var fields = new System.Collections.Generic.List<(string Name, string Value)>
        {
            (":method", method),
            (":scheme", "http"),
            (":authority", $"127.0.0.1:{port}"),
            (":path", "/"),
        };
        byte[]? payload = null;
        if (body != null)
        {
            payload = Encoding.UTF8.GetBytes(body);
            fields.Add(("content-length", payload.Length.ToString()));
        }

        var block = QpackEncoder.Encode(fields);
        var framed = new System.IO.MemoryStream();
        await Http3Frame.WriteAsync(framed, Titanium.Web.Proxy.Http3.Http3FrameType.Headers, block, CancellationToken.None);
        if (payload != null)
            await Http3Frame.WriteAsync(framed, Titanium.Web.Proxy.Http3.Http3FrameType.Data, payload, CancellationToken.None);
        framed.Position = 0;
        await stream.WriteAsync(framed.ToArray());
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private sealed class LoopbackConnection : IHttp3QuicConnection
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }
}
#pragma warning restore CA1416
#pragma warning restore TWP001
