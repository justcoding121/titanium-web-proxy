#pragma warning disable TWP001
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Sub-plan 11 Part C: a header block and the body that follows it leave in one transport write, whatever the
///     path that produced the body. A transport write is counted at the stream the <see cref="HttpStream" /> wraps.
/// </summary>
[TestClass]
public class HttpStreamDeferredHeadersTests
{
    /// <summary>Records every transport write and flush; reads return end of stream.</summary>
    private sealed class CountingStream : Stream
    {
        public readonly MemoryStream Sink = new();
        public int Writes;
        public int Flushes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => Flushes++;
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(0);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes++;
            Sink.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            Sink.Write(buffer.Span);
            return default;
        }
    }

    /// <summary>A real socket stream (so <c>IsNetworkStream</c> is true) that counts transport writes.</summary>
    private sealed class CountingNetworkStream : NetworkStream
    {
        public int Writes;

        public CountingNetworkStream(Socket socket) : base(socket, ownsSocket: true)
        {
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static HttpStream NewWriter(Stream destination, bool leaveOpen = true)
        => new(new ProxyServer(false, false, false), destination, new DefaultBufferPool(), CancellationToken.None,
            leaveOpen);

    private static HeaderBuilder Headers(string line)
    {
        var builder = new HeaderBuilder();
        builder.WriteResponseLine(HttpHeader.Version11, 200, "OK");
        var headers = new HeaderCollection();
        headers.AddHeader("X-Test", line);
        builder.WriteHeaders(headers);
        return builder;
    }

    private static string HeaderText(HeaderBuilder builder) => builder.GetString(Encoding.ASCII);

    [TestMethod]
    public async Task DeferredHeaders_AndTheNextBodyWrite_AreOneTransportWrite()
    {
        var transport = new CountingStream();
        using var writer = NewWriter(transport);
        var headers = Headers("a");

        Assert.IsTrue(writer.TryDeferHeaders(headers));
        Assert.IsTrue(writer.HasPendingHeaders);
        Assert.AreEqual(0, transport.Writes, "the header block is held, not written");

        await writer.WriteAsync(Encoding.ASCII.GetBytes("hello").AsMemory());

        Assert.AreEqual(1, transport.Writes);
        Assert.IsFalse(writer.HasPendingHeaders);
        Assert.AreEqual(HeaderText(headers) + "hello", Encoding.ASCII.GetString(transport.Sink.ToArray()));
    }

    [TestMethod]
    public async Task DeferredHeaders_AreReleasedByFlush_InOneWrite()
    {
        var transport = new CountingStream();
        using var writer = NewWriter(transport);
        var headers = Headers("b");

        Assert.IsTrue(writer.TryDeferHeaders(headers));
        await writer.FlushPendingHeadersAsync();
        await writer.FlushPendingHeadersAsync();

        Assert.AreEqual(1, transport.Writes);
        Assert.AreEqual(HeaderText(headers), Encoding.ASCII.GetString(transport.Sink.ToArray()));
    }

    [TestMethod]
    public async Task DeferredHeaders_AreReleasedBeforeTheStreamWaitsOnARead()
    {
        var transport = new CountingStream();
        using var writer = NewWriter(transport);
        var headers = Headers("c");

        Assert.IsTrue(writer.TryDeferHeaders(headers));
        var filled = await writer.FillBufferAsync();

        Assert.IsFalse(filled, "the counting stream reports end of stream");
        Assert.AreEqual(1, transport.Writes);
        Assert.AreEqual(HeaderText(headers), Encoding.ASCII.GetString(transport.Sink.ToArray()));
    }

    [TestMethod]
    public async Task DeferredHeaders_WithABodyAboveTheCoalesceLimit_WriteTheBodySeparately()
    {
        var transport = new CountingStream();
        using var writer = NewWriter(transport);
        var headers = Headers("d");
        var body = Enumerable.Repeat((byte)'x', 40 * 1024).ToArray();

        Assert.IsTrue(writer.TryDeferHeaders(headers));
        await writer.WriteAsync(body.AsMemory());

        Assert.AreEqual(2, transport.Writes);
        Assert.AreEqual(HeaderText(headers) + new string('x', body.Length),
            Encoding.ASCII.GetString(transport.Sink.ToArray()));
    }

    [TestMethod]
    public void DeferredHeaders_AreDroppedOnDispose_AndSecondDeferIsRefused()
    {
        var transport = new CountingStream();
        var writer = NewWriter(transport);

        Assert.IsTrue(writer.TryDeferHeaders(Headers("e")));
        Assert.IsFalse(writer.TryDeferHeaders(Headers("f")), "one held block at a time");
        writer.Dispose();

        Assert.AreEqual(0, transport.Writes);
        Assert.IsFalse(writer.TryDeferHeaders(Headers("g")), "a closed stream holds nothing");
    }

    private static Response ChunkedResponse(byte[] body, HeaderCollection? trailers = null)
    {
        var response = new Response { HttpVersion = HttpHeader.Version11, StatusCode = 200, StatusDescription = "OK" };
        response.Headers.AddHeader(KnownHeaders.ContentType, "text/plain");
        response.IsChunked = true;
        response.Body = body;
        if (trailers != null)
        {
            foreach (var t in trailers)
                response.TrailingHeaders.AddHeader(t.Name, t.Value);
        }

        return response;
    }

    private static async Task<(int writes, string wire)> WriteResponseAsync(Response response)
    {
        var proxy = new ProxyServer(false, false, false);
        var transport = new CountingStream();
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        await using var client = new HttpClientStream(proxy, connection, transport, proxy.BufferPool,
            CancellationToken.None, rentReadBuffer: false);
        await client.WriteResponseAsync(response);
        return (transport.Writes, Encoding.ASCII.GetString(transport.Sink.ToArray()));
    }

    [TestMethod]
    public async Task BufferedChunkedResponse_IsOneTransportWrite()
    {
        var (writes, wire) = await WriteResponseAsync(ChunkedResponse("hello"u8.ToArray()));

        Assert.AreEqual(1, writes);
        StringAssert.StartsWith(wire, "HTTP/1.1 200 OK\r\n");
        StringAssert.EndsWith(wire, "\r\n\r\n05\r\nhello\r\n0\r\n\r\n");
    }

    [TestMethod]
    public async Task BufferedChunkedResponse_WithTrailers_IsOneTransportWrite_WithTheSameBytes()
    {
        var trailers = new HeaderCollection();
        trailers.AddHeader("X-Checksum", "abc");

        var (writes, wire) = await WriteResponseAsync(ChunkedResponse("hello"u8.ToArray(), trailers));

        Assert.AreEqual(1, writes);
        StringAssert.EndsWith(wire, "\r\n\r\n05\r\nhello\r\n0\r\nX-Checksum: abc\r\n\r\n");
    }

    [TestMethod]
    public async Task BufferedChunkedResponse_WithAForbiddenTrailer_FailsBeforeAnyByteIsWritten()
    {
        var trailers = new HeaderCollection();
        trailers.AddHeader("Content-Length", "5");

        var proxy = new ProxyServer(false, false, false);
        var transport = new CountingStream();
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        await using var client = new HttpClientStream(proxy, connection, transport, proxy.BufferPool,
            CancellationToken.None, rentReadBuffer: false);

        await Assert.ThrowsExactlyAsync<Titanium.Web.Proxy.Exceptions.ProxyHttpException>(async () =>
            await client.WriteResponseAsync(ChunkedResponse("hello"u8.ToArray(), trailers)));
        Assert.AreEqual(0, transport.Writes);
    }

    private static async Task<(int writes, int flushes)> WriteBufferedBodyAsync(int bodyLength)
    {
        var proxy = new ProxyServer(false, false, false);
        var transport = new CountingStream();
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        await using var client = new HttpClientStream(proxy, connection, transport, proxy.BufferPool,
            CancellationToken.None, rentReadBuffer: false);
        var response = new Response { HttpVersion = HttpHeader.Version11, StatusCode = 200, StatusDescription = "OK" };
        response.Headers.AddHeader(KnownHeaders.ContentType, "text/plain");
        response.Body = new byte[bodyLength];
        await client.WriteResponseAsync(response);
        return (transport.Writes, transport.Flushes);
    }

    [TestMethod]
    public async Task FlushRule_BufferedBodyUpToTheCoalesceLimit_IsOneWriteAndOneFlush()
    {
        // A stream that is not a socket flushes the header block; the body rides in the same write, so the flush
        // is the only extra call and nothing is transmitted twice.
        var (writes, flushes) = await WriteBufferedBodyAsync(64 * 1024);

        Assert.AreEqual(1, writes);
        Assert.AreEqual(1, flushes);
    }

    [TestMethod]
    public async Task FlushRule_BufferedBodyAboveTheCoalesceLimit_IsTheOnlyCaseWithTwoWrites()
    {
        // Pins the one remaining two-write case: a body above 64 KiB that is already in memory.
        var (writes, _) = await WriteBufferedBodyAsync(64 * 1024 + 1);

        Assert.AreEqual(2, writes);
    }

    [TestMethod]
    public async Task FlushRule_OnASocketStream_AddsNoTransportWriteAfterTheHeaders()
    {
        var proxy = new ProxyServer(false, false, false);
        var (peer, networkStream) = await ConnectedPairAsync();
        using var _ = peer;
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        await using var client = new HttpClientStream(proxy, connection, networkStream, proxy.BufferPool,
            CancellationToken.None);
        var response = new Response { HttpVersion = HttpHeader.Version11, StatusCode = 200, StatusDescription = "OK" };
        response.Body = new byte[2000];

        await client.WriteResponseAsync(response);
        await client.WriteHeadersAsync(Headers("no-body"));

        Assert.AreEqual(2, networkStream.Writes, "one write per message; the header flush is not a write");
    }

    private static async Task<(Socket peer, CountingNetworkStream stream)> ConnectedPairAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var accept = listener.AcceptSocketAsync();
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port));
        var server = await accept;
        server.NoDelay = true;
        return (client, new CountingNetworkStream(server));
    }

    private static async Task<string> ReadExactlyAsync(Socket peer, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (read < count)
        {
            var n = await peer.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, cts.Token);
            if (n == 0)
                break;
            read += n;
        }

        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static async Task<(string wire, int writes)> RelayAsync(int bodyLength, bool defer)
    {
        var proxy = new ProxyServer(false, false, false);
        var (peer, networkStream) = await ConnectedPairAsync();
        using var _ = peer;
        var body = Enumerable.Repeat((byte)'y', bodyLength).ToArray();
        var origin = new HttpStream(proxy, new MemoryStream(body), proxy.BufferPool, CancellationToken.None, false);
        Assert.IsTrue(await origin.FillBufferAsync(), "body bytes sit behind the origin headers");

        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        await using var client = new HttpClientStream(proxy, connection, networkStream, proxy.BufferPool, cts.Token);
        var session = new SessionEventArgs(proxy, new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false), client,
            null, cts) { IsFastPath = true };

        var response = new Response
        {
            HttpVersion = HttpHeader.Version11,
            StatusCode = 200,
            StatusDescription = "OK"
        };
        response.ContentLength = bodyLength;
        response.SetOriginalHeaders();
        session.HttpClient.Response = response;

        await client.WriteResponseAsync(response, deferHeadersForBody: defer && origin.DataAvailable,
            CancellationToken.None);
        await origin.CopyBodyAsync(response, false, client, TransformationMode.None, false, session,
            CancellationToken.None);

        var headLength = "HTTP/1.1 200 OK\r\nContent-Length: ".Length + bodyLength.ToString().Length + 4;
        var wire = await ReadExactlyAsync(peer, headLength + bodyLength);
        return (wire, networkStream.Writes);
    }

    [TestMethod]
    public async Task RelayedBody_BufferedBehindTheHeaders_LeavesWithThemInOneWrite()
    {
        var (wire, writes) = await RelayAsync(bodyLength: 3000, defer: true);

        Assert.AreEqual(1, writes);
        StringAssert.StartsWith(wire, "HTTP/1.1 200 OK\r\nContent-Length: 3000\r\n\r\nyyy");
        Assert.AreEqual(3000, wire.Count(c => c == 'y'));
    }

    [TestMethod]
    public async Task RelayedBody_WithoutDeferral_KeepsTheHeaderWriteSeparate()
    {
        var (wire, writes) = await RelayAsync(bodyLength: 3000, defer: false);

        Assert.AreEqual(2, writes);
        Assert.AreEqual(3000, wire.Count(c => c == 'y'));
    }
}
