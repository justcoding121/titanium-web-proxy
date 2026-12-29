#pragma warning disable TWP001
#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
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
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
public class H3Commit9BTests
{
    [TestMethod]
    public void WriteFlatRequestSkipsHopByHopAndUsesTheAuthorityHost()
    {
        var builder = HeaderBuilder.Rent();
        try
        {
            var headers = new List<(string Name, string Value)>
            {
                ("connection", "close"),
                ("keep-alive", "timeout=5"),
                ("host", "stale.example"),
                ("x-trace", "one"),
            };
            Http3OriginBridge.WriteFlatRequest(builder, "GET", "", "origin.example:8443", headers);
            var text = Encoding.ASCII.GetString(builder.GetBuffer());
            StringAssert.StartsWith(text, "GET / HTTP/1.1\r\n");
            StringAssert.Contains(text, "host: origin.example:8443\r\n");
            StringAssert.Contains(text, "x-trace: one\r\n");
            Assert.IsFalse(text.Contains("connection:", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(text.Contains("stale.example", StringComparison.Ordinal));
            Assert.IsFalse(text.Contains("keep-alive:", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            HeaderBuilder.Return(builder);
        }
    }

    [TestMethod]
    public void PooledQpackBlockMatchesTheExactBlock()
    {
        using var body = new MemoryStream();
        body.Write(new byte[] { 0x50, 0x03, (byte)'a', (byte)'b', (byte)'c' });
        byte[] exact = QpackEncoder.FinishBlock(body, 0, null, null);
        QpackEncoder.PooledBlock pooled = QpackEncoder.FinishBlockPooled(body, 0, null, null);
        try
        {
            Assert.IsTrue(pooled.Length > 0);
            Assert.IsTrue(pooled.Buffer.Length >= pooled.Length);
            CollectionAssert.AreEqual(exact, pooled.Buffer.AsSpan(0, pooled.Length).ToArray());
        }
        finally
        {
            ArrayPoolReturn(pooled.Buffer);
        }
    }

    [TestMethod]
    public async Task SmallHeadersAndBodyLeaveInOneWriteAndSkipAnExtraFlush()
    {
        var sink = new CountingStream();
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
        Assert.IsTrue(stream.IsAtReadEnd);
        byte[] headers = [0x00, 0x00];
        byte[] body = [1, 2, 3, 4];
        await Http3RequestStream.SendPreencodedResponseAsync(
            stream, headers, body, streamBodyWriter: null, CancellationToken.None);
        Assert.AreEqual(1, sink.Writes);
        Assert.AreEqual(0, sink.Flushes);
        Assert.IsTrue(sink.ToArray().Length >= headers.Length + body.Length);

        var flushing = new CountingStream();
        var platform = new Http3QuicStream(flushing, requiresExplicitFlush: true, atReadEnd: false);
        Assert.IsFalse(platform.IsAtReadEnd);
        await Http3RequestStream.SendPreencodedResponseAsync(
            platform, headers, ReadOnlyMemory<byte>.Empty, null, CancellationToken.None);
        Assert.AreEqual(1, flushing.Writes);
        Assert.AreEqual(1, flushing.Flushes);

        var wide = new CountingStream();
        var wideStream = new Http3QuicStream(wide, requiresExplicitFlush: false);
        byte[] large = new byte[16 * 1024];
        await Http3RequestStream.SendPreencodedResponseAsync(
            wideStream, headers, large, null, CancellationToken.None);
        Assert.AreEqual(1, wide.Writes);
        Assert.AreEqual(0, wide.Flushes);

        var flushed = new CountingStream();
        var flushedStream = new Http3QuicStream(flushed, requiresExplicitFlush: true);
        await Http3RequestStream.SendPreencodedResponseAsync(
            flushedStream, headers, large, null, CancellationToken.None);
        Assert.AreEqual(1, flushed.Flushes);

        var trailed = new CountingStream();
        var trailedStream = new Http3QuicStream(trailed, requiresExplicitFlush: false);
        await Http3RequestStream.SendPreencodedResponseAsync(
            trailedStream, headers, body, null, CancellationToken.None, trailerQpack: headers);
        Assert.IsTrue(trailed.Writes >= 2);

        var streamed = new CountingStream();
        var streamedStream = new Http3QuicStream(streamed, requiresExplicitFlush: false);
        await Http3RequestStream.SendPreencodedResponseAsync(
            streamedStream, headers, ReadOnlyMemory<byte>.Empty,
            async (dest, token) => await dest.WriteAsync(body, token), CancellationToken.None);
        Assert.IsTrue(streamed.Writes >= 1);

        streamedStream.Abort(QuicAbortDirection.Read, 0);
        streamedStream.CompleteWrites();
        _ = await streamedStream.ReadAsync(new byte[1]);
        await streamedStream.DisposeAsync();
    }

    [TestMethod]
    public async Task HandleAsyncDecodesIntoTheFlatPathAndTheLoggedPath()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var served = 0;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (HttpListenerException) { return; }
                catch (ObjectDisposedException) { return; }
                System.Threading.Interlocked.Increment(ref served);
                var payload = Encoding.UTF8.GetBytes("hello-flat");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/plain";
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardCleartext = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var auth = new BeforeQuicAuthenticateEventArgs(
                proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
                new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
            auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            var client = new QuicClientConnection(
                proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
            static Task Nop(SessionEventArgs args) => Task.CompletedTask;

            await Http3RequestStream.HandleAsync(
                await RequestStream(port, atReadEnd: true), new LoopbackConnection(), ep, auth, proxy,
                NullLogger.Instance, cts.Token, (_, _) => { }, Nop, Nop, Nop, clientConnection: client);

            proxy.LiteAccessLogSink = new NullAccessLog();
            await Http3RequestStream.HandleAsync(
                await RequestStream(port, atReadEnd: false), new LoopbackConnection(), ep, auth, proxy,
                NullLogger.Instance, cts.Token, (_, _) => { }, Nop, Nop, Nop, clientConnection: client);
            Assert.AreEqual(2, System.Threading.Volatile.Read(ref served),
                "both the flat path and the logged path reached the origin");
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    [TestMethod]
    public async Task PooledQpackPrefixAndRentedBlockRoundTrip()
    {
        await using var context = new QpackContext(4096);
        context.MaxTableCapacityFromPeer = 4096;
        using var body = new MemoryStream();
        body.WriteByte(1);
        var pooled = QpackEncoder.FinishBlockPooled(body, 2, context.OutboundEncoderTable, context);
        try
        {
            Assert.IsTrue(pooled.Length >= 2);
            Assert.AreNotEqual(0, pooled.Buffer[1] & 0x80);
        }
        finally
        {
            ArrayPoolReturn(pooled.Buffer);
        }

        var fwd = new H3H2FastForward
        {
            Request = new Request { Method = "GET", HttpVersion = HttpHeader.Version30 },
            ProxyEndPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false),
            PreencodedQpackHeaders = System.Buffers.ArrayPool<byte>.Shared.Rent(32),
            PreencodedQpackLength = 4,
            PreencodedQpackRented = true,
        };
        fwd.PreencodedQpackHeaders[0] = 1;
        Http3RequestStream.MaterializeRentedQpack(fwd);
        Assert.IsFalse(fwd.PreencodedQpackRented);
        Assert.AreEqual(4, fwd.PreencodedQpackHeaders!.Length);
        fwd.PreencodedQpackRented = true;
        fwd.PreencodedQpackHeaders = System.Buffers.ArrayPool<byte>.Shared.Rent(8);
        fwd.PreencodedQpackLength = 2;
        Http3RequestStream.ReturnRentedQpack(fwd);
        Assert.IsNull(fwd.PreencodedQpackHeaders);

        var untouched = new H3H2FastForward
        {
            Request = new Request { Method = "GET", HttpVersion = HttpHeader.Version30 },
            ProxyEndPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false),
            PreencodedQpackHeaders = new byte[] { 9, 8, 7 },
            PreencodedQpackRented = false,
        };
        Http3RequestStream.MaterializeRentedQpack(untouched);
        Http3RequestStream.ReturnRentedQpack(untouched);
        CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, untouched.PreencodedQpackHeaders);
        Assert.IsFalse(untouched.PreencodedQpackRented);

        var exact = System.Buffers.ArrayPool<byte>.Shared.Rent(4);
        exact[0] = 1;
        exact[1] = 2;
        exact[2] = 3;
        exact[3] = 4;
        var sameLength = new H3H2FastForward
        {
            Request = new Request { Method = "GET", HttpVersion = HttpHeader.Version30 },
            ProxyEndPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false),
            PreencodedQpackHeaders = exact,
            PreencodedQpackLength = 0,
            PreencodedQpackRented = true,
        };
        Http3RequestStream.MaterializeRentedQpack(sameLength);
        Assert.IsTrue(sameLength.PreencodedQpackRented, "a prefix that already fills the rented array is not copied");
        Assert.AreSame(exact, sameLength.PreencodedQpackHeaders);
        sameLength.PreencodedQpackRented = false;
        Http3RequestStream.ReturnRentedQpack(sameLength);
        Assert.AreSame(exact, sameLength.PreencodedQpackHeaders);
        System.Buffers.ArrayPool<byte>.Shared.Return(exact);
    }

    [TestMethod]
    public async Task FlatTcpMissesThePoolAndParsesAnIpv6Authority()
    {
        using var proxy = new ProxyServer(false, false, false);
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            CachedHttp11PoolKey = "missing-pool",
            CachedHttp11PoolIsHttps = false,
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "origin.example", "::1", 9,
            new IPEndPoint(IPAddress.IPv6Loopback, 9), new IPEndPoint(IPAddress.IPv6Loopback, 1));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        var client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var headers = new List<(string Name, string Value)>();
        Exception? failed = null;
        try
        {
            await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", "[::1]:9", "/", false, headers, null,
                proxy, NullLogger.Instance, cts.Token, null, client, auth);
        }
        catch (Exception ex)
        {
            failed = ex;
        }

        Assert.IsNotNull(failed);
    }

    private static async Task<Http3QuicStream> RequestStream(int port, bool atReadEnd)
    {
        var block = QpackEncoder.Encode(
        [
            (":method", "GET"),
            (":scheme", "http"),
            (":authority", $"127.0.0.1:{port}"),
            (":path", "/"),
        ]);
        var bytes = new MemoryStream();
        await Http3Frame.WriteAsync(bytes, Titanium.Web.Proxy.Http3.Http3FrameType.Headers, block, CancellationToken.None);
        bytes.Position = 0;
        return new Http3QuicStream(bytes, requiresExplicitFlush: false, atReadEnd);
    }

    [TestMethod]
    public async Task FlatTcpExchangeUsesTheDecodedHeaderList()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        string? seenHost = null;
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

                seenHost = ctx.Request.Headers["Host"];
                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (path.Contains("empty", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 204;
                    ctx.Response.Close();
                    continue;
                }

                if (path.Contains("chunk", StringComparison.Ordinal))
                {
                    var chunk = Encoding.UTF8.GetBytes("chunked-body");
                    ctx.Response.StatusCode = 200;
                    ctx.Response.SendChunked = true;
                    ctx.Response.ContentType = "text/plain";
                    await ctx.Response.OutputStream.WriteAsync(chunk);
                    ctx.Response.Close();
                    continue;
                }

                var payload = Encoding.UTF8.GetBytes("hello-flat");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/plain";
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardCleartext = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var auth = new BeforeQuicAuthenticateEventArgs(
                proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
                new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
            auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            var client = new QuicClientConnection(
                proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
            var headers = new List<(string Name, string Value)>
            {
                ("connection", "close"),
                ("x-trace", "one"),
            };

            var flat = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/", false, headers, null,
                proxy, NullLogger.Instance, cts.Token, qpackContext: null, client, auth);
            StringAssert.Contains(seenHost, "127.0.0.1");
            Assert.IsNotNull(flat.QpackHeaders);
            Assert.IsTrue(flat.QpackLength > 0);
            Assert.IsTrue(flat.QpackLength <= flat.QpackHeaders!.Length);
            Assert.IsTrue(flat.BodyLength > 0);
            ReturnFlat(proxy, flat);

            var empty = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/empty", false, headers, null,
                proxy, NullLogger.Instance, cts.Token, null, client, auth);
            Assert.IsNotNull(empty.QpackHeaders);
            Assert.AreEqual(0, empty.BodyLength);
            ReturnFlat(proxy, empty);

            var chunked = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/chunk", false, headers, null,
                proxy, NullLogger.Instance, cts.Token, null, client, auth);
            Assert.IsNotNull(chunked.StreamBody);
            await using var sink = new MemoryStream();
            var copy = chunked.StreamBody;
            Assert.IsNotNull(copy);
            await copy(sink, cts.Token);
            Assert.IsTrue(sink.Length > 0);
            ReturnFlat(proxy, chunked);
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    private static void ReturnFlat(ProxyServer proxy, Http3OriginBridge.FlatTcpResult flat)
    {
        if (flat.BodyRented && flat.Body != null)
            proxy.BufferPool.ReturnBuffer(flat.Body);
        if (flat.QpackRented && flat.QpackHeaders != null)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(
                flat.QpackHeaders.AsSpan(0, Math.Min(flat.QpackLength, flat.QpackHeaders.Length)));
            System.Buffers.ArrayPool<byte>.Shared.Return(flat.QpackHeaders);
        }
    }

    private static void ArrayPoolReturn(byte[] buffer) =>
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);

    private sealed class LoopbackConnection : IHttp3QuicConnection
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public bool SupportsDatagrams => false;

        public long PeerMaxDatagramFrameSize => 0;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }

    private sealed class NullAccessLog : ILiteAccessLogSink
    {
        public void Record(in LiteAccessLogRecord record)
        {
        }
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Writes { get; private set; }

        public int Flushes { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return base.FlushAsync(cancellationToken);
        }
    }
}
