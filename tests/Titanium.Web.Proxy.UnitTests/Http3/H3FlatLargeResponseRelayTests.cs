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
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests.Http3;

/// <summary>
///     Large known-length GET responses on the H3 flat runner go through FinishComplexAsync, which hands each
///     relay buffer to the stream instead of copying it. These tests check every byte and that each relay buffer
///     is returned exactly once on the normal, client-reset and origin-close paths.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3FlatLargeResponseRelayTests
{
    private const int BodyBytes = 256 * 1024;

    // The relay buffer is the largest SOH rent (64 KiB). Smaller rents belong to the origin connection's read
    // buffer and are returned when that connection is disposed asynchronously, so they are not tracked here.
    private const int RelayBufferBytes = 64 * 1024;

    [TestMethod]
    public async Task SohBoundaryGet_64KiBBodySplitsFramesWithoutAnOversizedRent()
    {
        const int size = 64 * 1024;
        var body = Pattern(size);
        await using var origin = new LargeOrigin(body);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/soh-boundary"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(1, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            CollectionAssert.AreEqual(body, await ReadBodyBytesAsync(response));
            Assert.AreEqual(size, body.Length);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task LargeGet_RelaysEveryByteThroughFinishComplexAsync()
    {
        var body = Pattern(BodyBytes);
        await using var origin = new LargeOrigin(body);
        using var proxy = new ProxyServer(false, false, false);
        var pool = new TrackingBufferPool();
        proxy.BufferPool = pool;
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/large-get"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(1, completions, "the large GET must stay on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            CollectionAssert.AreEqual(body, await ReadBodyBytesAsync(response), "every relayed byte must match the origin body");
            Assert.AreEqual(0, pool.Outstanding, "every relay buffer must be returned");
            Assert.AreEqual(0, pool.DoubleReturns, "no relay buffer may be returned twice");
            Assert.AreEqual(0, pool.UnknownReturns, "no buffer may be returned that was never rented");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task LargeGet_ClientResetMidBody_ReturnsEveryRelayBufferExactlyOnce()
    {
        var body = Pattern(BodyBytes);
        await using var origin = new LargeOrigin(body);
        using var proxy = new ProxyServer(false, false, false);
        var pool = new TrackingBufferPool();
        proxy.BufferPool = pool;
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/large-get-reset"));

            var sink = new ResettingSink(request.ToArray(), 100 * 1024);
            var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
            connection.DispatchForTest(stream, cts.Token);
            await connection.DrainBackgroundForTest();

            Assert.IsTrue(sink.Failed, "the client reset must have interrupted the body");
            Assert.AreEqual(0, pool.Outstanding, "every relay buffer must be returned after a client reset");
            Assert.AreEqual(0, pool.DoubleReturns, "no relay buffer may be returned twice after a client reset");
            Assert.AreEqual(0, pool.UnknownReturns, "no buffer may be returned that was never rented");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task LargeGet_OriginCloseMidBody_ReturnsEveryRelayBufferExactlyOnce()
    {
        var body = Pattern(BodyBytes);
        var partial = body.AsSpan(0, 100 * 1024).ToArray();
        await using var origin = new LargeOrigin(body, bodyBytesToSend: partial.Length);
        using var proxy = new ProxyServer(false, false, false);
        var pool = new TrackingBufferPool();
        proxy.BufferPool = pool;
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/large-get-origin-close"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(1, completions, "the truncated large GET must stay on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            CollectionAssert.AreEqual(partial, await ReadBodyBytesAsync(response), "the partial body must be relayed exactly");
            Assert.AreEqual(0, pool.Outstanding, "every relay buffer must be returned after an origin close");
            Assert.AreEqual(0, pool.DoubleReturns, "no relay buffer may be returned twice after an origin close");
            Assert.AreEqual(0, pool.UnknownReturns, "no buffer may be returned that was never rented");
        }
        finally
        {
            cts.Dispose();
        }
    }

    private static byte[] Pattern(int length)
    {
        var body = new byte[length];
        for (var i = 0; i < length; i++)
            body[i] = (byte)(i % 251);
        return body;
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

    private sealed class TrackingBufferPool : IBufferPool
    {
        private readonly object _gate = new();
        private readonly HashSet<byte[]> _outstanding = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<byte[]> _returned = new(ReferenceEqualityComparer.Instance);
        private int _doubleReturns;
        private int _unknownReturns;

        public int BufferSize => 8192;

        public int Outstanding
        {
            get
            {
                lock (_gate)
                    return _outstanding.Count;
            }
        }

        public int DoubleReturns => Volatile.Read(ref _doubleReturns);

        public int UnknownReturns => Volatile.Read(ref _unknownReturns);

        public byte[] GetBuffer() => Rent(BufferSize);

        public byte[] GetBuffer(int bufferSize) => Rent(bufferSize);

        private byte[] Rent(int size)
        {
            var buffer = new byte[Math.Max(size, 1)];
            if (size >= RelayBufferBytes)
            {
                lock (_gate)
                    _outstanding.Add(buffer);
            }

            return buffer;
        }

        public void ReturnBuffer(byte[] buffer)
        {
            if (buffer.Length < RelayBufferBytes)
                return;

            lock (_gate)
            {
                if (_outstanding.Remove(buffer))
                {
                    _returned.Add(buffer);
                    return;
                }

                if (_returned.Contains(buffer))
                    _doubleReturns++;
                else
                    _unknownReturns++;
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class ResettingSink : Stream
    {
        private readonly MemoryStream _request;
        private readonly MemoryStream _response = new();
        private readonly int _failAfter;
        private int _written;

        public ResettingSink(byte[] request, int failAfter)
        {
            _request = new MemoryStream(request);
            _failAfter = failAfter;
        }

        public bool Failed { get; private set; }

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
            _written += buffer.Length;
            if (_written > _failAfter)
            {
                Failed = true;
                throw new IOException("client reset");
            }

            _response.Write(buffer.Span);
            return default;
        }
    }

    private sealed class LargeOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _task;
        private readonly byte[] _header;
        private readonly byte[] _body;
        private readonly int _bodyBytesToSend;
        private readonly CancellationTokenSource _cts = new();

        public LargeOrigin(byte[] body, int bodyBytesToSend = -1)
        {
            _body = body;
            _bodyBytesToSend = bodyBytesToSend < 0 ? body.Length : Math.Min(bodyBytesToSend, body.Length);
            _header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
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

                await stream.WriteAsync(_header, _cts.Token);
                if (_bodyBytesToSend > 0)
                    await stream.WriteAsync(_body.AsMemory(0, _bodyBytesToSend), _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
            catch
            {
                // The proxy may close the connection on a reset or truncated body.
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
