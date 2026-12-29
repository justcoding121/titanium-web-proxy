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
///     Streamed Content-Length POST/PUT on the H3 flat runner: the body must be forwarded exactly
///     as declared, with truncation and over-length rejected rather than treated as complete.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3FlatKnownLengthPostTests
{
    [TestMethod]
    [DataRow(64 * 1024)]
    [DataRow(4 * 1024 * 1024)]
    public async Task KnownLengthPost_StreamsExactlyTheDeclaredBody_OnTheFlatPath(int size)
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var body = new byte[size];
            Array.Fill(body, (byte)'Q');
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/upload"),
                ("content-length", size.ToString()));
            await request.WriteAsync(Frame(0x0, body));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(size, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions, "the known-length POST must stay on the flat path");
            Assert.AreEqual(0, handoffs, "the known-length POST must not hand off");
            Assert.AreEqual(200, await ReadStatusAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TruncatedBody_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/truncated"),
                ("content-length", "100"));
            await request.WriteAsync(Frame(0x0, new byte[50]));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(50, origin.ReceivedBodyBytes);
            Assert.AreEqual(0, completions, "a truncated body must not complete the exchange");
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_OverLongDataFrame_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/overlong"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[20]));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(0, origin.ReceivedBodyBytes, "no bytes beyond the declared length may reach the origin");
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_ExtraDataAfterDeclaredBody_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/extra"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[10]));
            await request.WriteAsync(Frame(0x0, new byte[5]));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(10, origin.ReceivedBodyBytes, "only the declared length may reach the origin");
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TrailersAndEmptyDataAfterBody_Completes()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/trailers"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[10]));
            await request.WriteAsync(Frame(0x0, Array.Empty<byte>()));
            await WriteHeadersFrame(request, ("x-trailer", "done"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(10, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TrailersBeforeBody_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/early-trailers"),
                ("content-length", "10"));
            await WriteHeadersFrame(request, ("x-trailer", "early"));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(0, origin.ReceivedBodyBytes);
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_UnexpectedFrameBeforeBody_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/unexpected"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x4, Array.Empty<byte>()));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(0, origin.ReceivedBodyBytes);
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_UnexpectedFrameAfterBody_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/unexpected-after"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[10]));
            await request.WriteAsync(Frame(0x4, Array.Empty<byte>()));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(10, origin.ReceivedBodyBytes);
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TruncatedFrameHeader_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/truncated-header"),
                ("content-length", "10"));
            await request.WriteAsync(new byte[] { 0x40 });

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(0, origin.ReceivedBodyBytes);
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TruncatedFramePayload_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/truncated-payload"),
                ("content-length", "10"));
            var frame = Frame(0x0, new byte[10]);
            await request.WriteAsync(frame.AsMemory(0, frame.Length - 5));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TruncatedTrailerPayload_IsRejected()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/truncated-trailer"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[10]));
            var trailer = Frame(0x1, new byte[10]);
            await request.WriteAsync(trailer.AsMemory(0, trailer.Length - 5));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(10, origin.ReceivedBodyBytes);
            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_LargeTrailerPayload_IsDrained()
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/large-trailer"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[10]));
            await request.WriteAsync(Frame(0x1, new byte[20 * 1024]));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(10, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_InvalidContentLength_HandsOff()
    {
        using var proxy = new ProxyServer(false, false, false);
        var port = FreePort();
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{port}"),
                (":path", "/duplicate"),
                ("content-length", "10"),
                ("content-length", "10"));
            await request.WriteAsync(Frame(0x0, new byte[10]));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions);
            Assert.AreEqual(1, handoffs, "a duplicate content-length must hand off to the full path");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TransferEncoding_HandsOff()
    {
        using var proxy = new ProxyServer(false, false, false);
        var port = FreePort();
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{port}"),
                (":path", "/transfer-encoding"),
                ("transfer-encoding", "chunked"));
            await request.WriteAsync(Frame(0x0, new byte[10]));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions);
            Assert.AreEqual(1, handoffs, "transfer-encoding must hand off to the full path");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_ChunkedOriginResponse_IsRelayedToClient()
    {
        await using var origin = new Origin(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            "5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n");
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/chunked-response"),
                ("content-length", "7"));
            await request.WriteAsync(Frame(0x0, "payload"u8.ToArray()));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(7, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions, "the streamed POST must stay on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual("hello world", await ReadBodyAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TruncatedChunkedOriginResponse_RelaysPartialBodyAndClosesOrigin()
    {
        await using var origin = new Origin(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            "5\r\nhello\r\n");
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/truncated-chunked-response"),
                ("content-length", "7"));
            await request.WriteAsync(Frame(0x0, "payload"u8.ToArray()));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(7, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual("hello", await ReadBodyAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_LargeKnownLengthOriginResponse_IsRelayedToClient()
    {
        var body = new string('R', 200 * 1024);
        await using var origin = new Origin(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/large-response"),
                ("content-length", "7"));
            await request.WriteAsync(Frame(0x0, "payload"u8.ToArray()));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(7, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions, "the streamed POST must stay on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual(body, await ReadBodyAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task KnownLengthPost_TruncatedLargeKnownLengthOriginResponse_RelaysPartialBodyAndClosesOrigin()
    {
        var body = new string('R', 200 * 1024);
        var partial = body.Substring(0, 100 * 1024);
        await using var origin = new Origin(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{partial}");
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{origin.Port}"),
                (":path", "/truncated-large-response"),
                ("content-length", "7"));
            await request.WriteAsync(Frame(0x0, "payload"u8.ToArray()));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);
            await origin.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(7, origin.ReceivedBodyBytes);
            Assert.AreEqual(1, completions, "the streamed POST must stay on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual(partial, await ReadBodyAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    private static async Task<string> ReadBodyAsync(byte[] response)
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

        return Encoding.UTF8.GetString(body.ToArray());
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

    private static byte[] Frame(ulong type, byte[] payload)
    {
        var prefix = new byte[16];
        var n = Http3VarInt.Write(prefix, type);
        n += Http3VarInt.Write(prefix.AsSpan(n), (ulong)payload.Length);
        var framed = new byte[n + payload.Length];
        prefix.AsSpan(0, n).CopyTo(framed);
        payload.CopyTo(framed.AsSpan(n));
        return framed;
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

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _task;
        private readonly byte[] _response;

        public Origin()
            : this("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok")
        {
        }

        public Origin(string response)
        {
            _response = Encoding.ASCII.GetBytes(response);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _task = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public int ReceivedBodyBytes { get; private set; }

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var header = new MemoryStream();
                var buf = new byte[4096];
                var headerEnd = -1;
                while (headerEnd < 0)
                {
                    var n = await stream.ReadAsync(buf);
                    if (n == 0)
                        break;
                    header.Write(buf, 0, n);
                    headerEnd = FindHeaderEnd(header.GetBuffer(), (int)header.Length);
                }

                var contentLength = headerEnd >= 0 ? ParseContentLength(header.GetBuffer(), headerEnd) : 0;
                var already = headerEnd >= 0 ? (int)header.Length - headerEnd : 0;
                var bodyRead = Math.Min(already, contentLength);
                var bodyBuf = new byte[8192];

                // Counted as it arrives: the proxy may reset this connection right after the body, and the next read then throws.
                ReceivedBodyBytes = bodyRead;
                while (bodyRead < contentLength)
                {
                    var want = Math.Min(bodyBuf.Length, contentLength - bodyRead);
                    var n = await stream.ReadAsync(bodyBuf.AsMemory(0, want));
                    if (n == 0)
                        break;
                    bodyRead += n;
                    ReceivedBodyBytes = bodyRead;
                }

                await stream.WriteAsync(_response);
                await stream.FlushAsync();
            }
            catch
            {
                // The proxy may close the connection on a rejected body.
            }
            finally
            {
                Done.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Best effort.
            }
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

        private static int ParseContentLength(byte[] buffer, int headerEnd)
        {
            var text = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            foreach (var line in text.Split("\r\n"))
            {
                if (line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line.AsSpan("content-length:".Length).Trim(), out var length))
                    return length;
            }

            return 0;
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
