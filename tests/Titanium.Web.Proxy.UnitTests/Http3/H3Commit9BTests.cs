#pragma warning disable TWP001
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
