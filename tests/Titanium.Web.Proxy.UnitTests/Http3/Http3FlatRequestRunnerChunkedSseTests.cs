#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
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

/// <summary>
///     Chunked and event-stream responses on the H3 flat runner must reach the client as soon as the
///     origin delivers each chunk, while large chunked bodies still relay every byte intact.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class Http3FlatRequestRunnerChunkedSseTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task ChunkedResponse_EmitsFirstSmallChunkBeforeBodyIsFull()
    {
        var payload = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n" +
            "c\r\ndata: ping\n\n\r\n");
        await using var origin = new Origin(payload, keepOpen: true);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/sse"));
            var sink = new CapturingSink(request.ToArray());
            var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
            connection.DispatchForTest(stream, cts.Token);

            var deadline = DateTime.UtcNow.AddMilliseconds(500);
            while (DateTime.UtcNow < deadline && !sink.Contains("data: ping"))
                await Task.Delay(10);

            Assert.IsTrue(sink.Contains("data: ping"),
                "first SSE chunk was not forwarded within 500 ms; the chunked relay buffers until 16 KiB or EOF");
            Assert.AreEqual(200, await ReadStatusAsync(sink.ResponseBytes()));
        }
        finally
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ChunkedResponse_LargeChunk_RelaysEveryByte()
    {
        const int size = 48 * 1024;
        var body = new byte[size];
        for (var i = 0; i < body.Length; i++)
            body[i] = (byte)('a' + i % 26);
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            size.ToString("x") + "\r\n");
        var tail = Encoding.ASCII.GetBytes("\r\n0\r\n\r\n");
        var wire = new byte[head.Length + body.Length + tail.Length];
        head.CopyTo(wire, 0);
        body.CopyTo(wire, head.Length);
        tail.CopyTo(wire, head.Length + body.Length);
        await using var origin = new Origin(wire, keepOpen: false);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/chunked-large"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(1, completions, "the chunked GET must stay on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            CollectionAssert.AreEqual(body, await ReadBodyBytesAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    private static async Task<byte[]> ReadBodyBytesAsync(byte[] response)
    {
        using var stream = new MemoryStream(response);
        var body = new MemoryStream();
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
            if (frame is null)
                break;
            try
            {
                if (frame.Type == Titanium.Http3.Http3FrameType.Data)
                    body.Write(frame.Payload.Span);
            }
            finally
            {
                frame.ReturnPayload();
            }
        }

        return body.ToArray();
    }

    private static async Task<int> ReadStatusAsync(byte[] response)
    {
        using var stream = new MemoryStream(response);
        var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
        if (frame is null || frame.Type != Titanium.Http3.Http3FrameType.Headers)
            return 0;
        var decoded = QpackDecoder.Decode(frame.Payload.Span);
        frame.ReturnPayload();
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var status))
                return status;
        }

        return 0;
    }

    private static async Task<(byte[] Response, long Completions, long Handoffs)> DispatchAsync(
        Http3Connection connection, byte[] request, CancellationToken token)
    {
        var sink = new MemoryStream();
        await sink.WriteAsync(request, token);
        sink.Position = 0;
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
        var completions = H3FlatRequestRunner.Completions;
        var handoffs = H3FlatRequestRunner.Handoffs;
        connection.DispatchForTest(stream, token);
        await connection.DrainBackgroundForTest();
        var all = sink.ToArray();
        var response = all.Length > request.Length ? all.AsSpan(request.Length).ToArray() : Array.Empty<byte>();
        return (response, H3FlatRequestRunner.Completions - completions, H3FlatRequestRunner.Handoffs - handoffs);
    }

    private static async Task WriteHeadersFrame(Stream stream, params (string Name, string Value)[] fields)
    {
        var block = QpackEncoder.Encode(new List<(string, string)>(fields));
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, block, CancellationToken.None);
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

    private sealed class CapturingSink : Stream
    {
        private readonly MemoryStream _request;
        private readonly object _gate = new();
        private readonly MemoryStream _response = new();

        public CapturingSink(byte[] request) => _request = new MemoryStream(request);

        public bool Contains(string text)
        {
            lock (_gate)
            {
                var length = (int)_response.Length;
                return Encoding.ASCII.GetString(_response.GetBuffer(), 0, length)
                    .Contains(text, StringComparison.Ordinal);
            }
        }

        public byte[] ResponseBytes()
        {
            lock (_gate)
                return _response.ToArray();
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _request.Length;
        public override long Position
        {
            get => _request.Position;
            set => _request.Position = value;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => _request.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _request.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => _request.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                _response.Write(buffer.Span);
            return default;
        }
    }

    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _task;
        private readonly byte[] _payload;
        private readonly bool _keepOpen;
        private readonly CancellationTokenSource _cts = new();

        public Origin(byte[] payload, bool keepOpen)
        {
            _payload = payload;
            _keepOpen = keepOpen;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _task = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                await using var stream = client.GetStream();
                var header = new MemoryStream();
                var buf = new byte[4096];
                var headerEnd = -1;
                while (headerEnd < 0)
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0)
                        break;
                    header.Write(buf, 0, n);
                    headerEnd = FindHeaderEnd(header.GetBuffer(), (int)header.Length);
                }

                await stream.WriteAsync(_payload, _cts.Token);
                await stream.FlushAsync(_cts.Token);
                if (_keepOpen)
                    await Task.Delay(Timeout.Infinite, _cts.Token);
            }
            catch
            {
                // The proxy may close the connection on cancellation or a truncated body.
            }
            finally
            {
                Done.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Best effort.
            }

            _cts.Dispose();
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                    return i + 4;
            }

            return -1;
        }
    }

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
}
#pragma warning restore CA1416
#pragma warning restore TWP001
