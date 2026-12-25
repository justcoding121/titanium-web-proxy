using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class Http2OriginRegisterAfterFaultTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task DirectH1_SecondRequestQueuedAtGate_AfterOriginCloses_IsRetryable()
    {
        await using var peer = await OneStreamPeer.StartAsync();
        using var proxy = new ProxyServer(false, false, false);
        using var origin = await peer.ConnectAsync(proxy);

        var first = SendDirectGet(origin).AsTask();
        await peer.FirstHeadersSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = SendDirectGet(origin).AsTask();
        Assert.IsFalse(second.IsCompleted, "Second direct request must be waiting at the concurrency gate.");

        peer.CloseConnection();
        await AssertFirstFailsAsync(first);
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await second.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task PendingStream_SecondRequestQueuedAtGate_AfterOriginCloses_IsRetryable()
    {
        await using var peer = await OneStreamPeer.StartAsync();
        using var proxy = new ProxyServer(false, false, false);
        using var origin = await peer.ConnectAsync(proxy);

        var first = origin.SendAsync(NewGet("/first"), null, CancellationToken.None).AsTask();
        await peer.FirstHeadersSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = origin.SendAsync(NewGet("/second"), null, CancellationToken.None).AsTask();
        Assert.IsFalse(second.IsCompleted, "Second PendingStream request must be waiting at the concurrency gate.");

        peer.CloseConnection();
        await AssertFirstFailsAsync(first);
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await second.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DirectQpack_SecondRequestQueuedAtGate_AfterOriginCloses_IsRetryable()
    {
        await using var peer = await OneStreamPeer.StartAsync();
        using var proxy = new ProxyServer(false, false, false);
        using var origin = await peer.ConnectAsync(proxy);

        var firstMark = new H3SessionlessDispatch.OriginWriteMark();
        var first = origin.SendDirectQpackAsync(NewGet("/first"), default, firstMark, CancellationToken.None);
        await peer.FirstHeadersSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondMark = new H3SessionlessDispatch.OriginWriteMark();
        var second = origin.SendDirectQpackAsync(NewGet("/second"), default, secondMark, CancellationToken.None);
        Assert.IsFalse(second.IsCompleted, "Second DirectQpack request must be waiting at the concurrency gate.");

        peer.CloseConnection();
        await AssertFirstFailsAsync(first);
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await second.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsFalse(secondMark.Written, "A request rejected before HEADERS was queued must remain retryable.");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task OpenTunnel_SecondRequestQueuedAtGate_AfterOriginCloses_IsRetryable()
    {
        await using var peer = await OneStreamPeer.StartAsync();
        using var proxy = new ProxyServer(false, false, false);
        using var origin = await peer.ConnectAsync(proxy);

        var first = origin.OpenTunnelAsync(NewConnect(), CancellationToken.None);
        await peer.FirstHeadersSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = origin.OpenTunnelAsync(NewConnect(), CancellationToken.None);
        Assert.IsFalse(second.IsCompleted, "Second tunnel request must be waiting at the concurrency gate.");

        peer.CloseConnection();
        await AssertFirstFailsAsync(first);
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await second.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DirectH1_FailedRegisteredExchange_IsNotReturnedToPool()
    {
        var drained = DrainPool();
        try
        {
            await using var peer = await OneStreamPeer.StartAsync();
            using var proxy = new ProxyServer(false, false, false);
            using var origin = await peer.ConnectAsync(proxy);

            var first = SendDirectGet(origin).AsTask();
            await peer.FirstHeadersSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var old = GetRegisteredDirect(origin, 1);

            peer.CloseConnection();
            await AssertFirstFailsAsync(first);

            var next = DirectH1PendingStream.Rent();
            try
            {
                Assert.AreNotSame(old, next,
                    "A failed registered exchange must not return its pending object to the pool.");
                next.Prepare(false);
                next.AddHeader((ByteString)":status", (ByteString)"200", false);
                next.AddHeader((ByteString)"content-length", (ByteString)"0", false);
                next.FinishHeaders(true);
                old.Fail(new IOException("late failure"));
                Assert.IsTrue(await next.WaitAsync(),
                    "A late failure on the old pending object must not touch the next request.");
                Assert.AreEqual(200, next.Status);
            }
            finally
            {
                next.Return();
            }
        }
        finally
        {
            foreach (var pending in drained)
                pending.Return();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DirectH1_NormalExchange_ReturnsPendingToPool()
    {
        var drained = DrainPool();
        try
        {
            await using var peer = await OneStreamPeer.StartAsync(respondOk: true);
            using var proxy = new ProxyServer(false, false, false);
            using var origin = await peer.ConnectAsync(proxy);

            var send = SendDirectGet(origin).AsTask();
            await peer.FirstHeadersSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = GetRegisteredDirect(origin, 1);
            peer.AllowResponse();
            var result = await send.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(result.Exchange);
            Assert.AreEqual(200, result.Status);

            var next = DirectH1PendingStream.Rent();
            try
            {
                Assert.AreSame(pending, next,
                    "A normal exchange must return its pending object to the pool.");
            }
            finally
            {
                next.Return();
            }
        }
        finally
        {
            foreach (var pending in drained)
                pending.Return();
        }
    }

    private static DirectH1PendingStream GetRegisteredDirect(Http2OriginConnection origin, int streamId)
    {
        var tryGet = typeof(Http2OriginConnection).GetMethod("TryGetDirect",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object?[] { streamId, null };
        Assert.IsTrue((bool)tryGet.Invoke(origin, args)!);
        return (DirectH1PendingStream)args[1]!;
    }

    private static List<DirectH1PendingStream> DrainPool()
    {
        var drained = new List<DirectH1PendingStream>();
        while (DirectH1PendingStream.PooledForTests > 0)
            drained.Add(DirectH1PendingStream.Rent());
        return drained;
    }

    private static Request NewGet(string path) => new()
    {
        Method = "GET",
        RequestUriString = path,
        Host = "127.0.0.1",
        HttpVersion = HttpHeader.Version20,
    };

    private static Request NewConnect() => new()
    {
        Method = "CONNECT",
        RequestUriString = "/",
        Host = "127.0.0.1",
        HttpVersion = HttpHeader.Version20,
        ExtendedConnectProtocol = "websocket",
    };

    private static ValueTask<DirectH1Send> SendDirectGet(Http2OriginConnection origin)
    {
        var bytes = "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray();
        return origin.SendDirectH1Async(bytes, H1FlatWireRelay.TryScanRequestHead(bytes), 0, false,
            ReadOnlyMemory<byte>.Empty, CancellationToken.None);
    }

    private static async Task AssertFirstFailsAsync(Task first)
    {
        try
        {
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Fail("First request should fail when the origin closes.");
        }
        catch (TimeoutException)
        {
            Assert.Fail("First request did not fail after the origin closed.");
        }
        catch (Exception)
        {
            // Expected: the connection failure reaches the in-flight stream.
        }
    }

    private sealed class OneStreamPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _firstHeaders = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _serve;
        private Socket? _socket;
        private int _port;
        private bool _respondOk;

        internal TaskCompletionSource FirstHeadersSeen => _firstHeaders;

        internal static Task<OneStreamPeer> StartAsync(bool respondOk = false)
        {
            var peer = new OneStreamPeer { _respondOk = respondOk };
            peer._listener.Start();
            peer._port = ((IPEndPoint)peer._listener.LocalEndpoint).Port;
            peer._serve = peer.ServeAsync();
            return Task.FromResult(peer);
        }

        internal void AllowResponse() => _allowResponse.TrySetResult();

        internal async Task<Http2OriginConnection> ConnectAsync(ProxyServer proxy)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, _port);
            var stream = new HttpServerStream(proxy, new NetworkStream(socket, ownsSocket: true),
                proxy.BufferPool, CancellationToken.None);
            var server = new TcpServerConnection(proxy, socket, stream, "127.0.0.1", _port, false, default,
                HttpHeader.Version20, null, null, "h2");
            return await Http2OriginConnection.CreateAsync(server, NullLogger.Instance, CancellationToken.None);
        }

        internal void CloseConnection()
        {
            var socket = _socket;
            if (socket == null)
                return;
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception)
            {
            }

            socket.Dispose();
        }

        private async Task ServeAsync()
        {
            try
            {
                using var socket = await _listener.AcceptSocketAsync(_cts.Token);
                _socket = socket;
                using var stream = new NetworkStream(socket, ownsSocket: false);

                var settings = new byte[12];
                settings[1] = 3; // SETTINGS_MAX_CONCURRENT_STREAMS
                BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(2), 1);
                settings[7] = 8; // SETTINGS_ENABLE_CONNECT_PROTOCOL
                BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(8), 1);
                await WriteFrameAsync(stream, 4, 0, 0, settings);

                var preface = new byte[24];
                if (!await TryReadExactAsync(stream, preface))
                    return;

                var header = new byte[9];
                while (await TryReadExactAsync(stream, header))
                {
                    var length = (header[0] << 16) | (header[1] << 8) | header[2];
                    var type = header[3];
                    var streamId = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5)) & 0x7fffffff;
                    if (length > 0 && !await TryReadExactAsync(stream, new byte[length]))
                        return;
                    if (type == 1 && streamId != 0)
                    {
                        _firstHeaders.TrySetResult();
                        if (_respondOk)
                        {
                            await _allowResponse.Task.WaitAsync(_cts.Token);
                            await WriteFrameAsync(stream, 1, 0x5, streamId, new byte[] { 0x88 });
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static async Task<bool> TryReadExactAsync(Stream stream, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), CancellationToken.None);
                if (n <= 0)
                    return false;
                read += n;
            }

            return true;
        }

        private static async Task WriteFrameAsync(Stream stream, int type, int flags, int streamId,
            ReadOnlyMemory<byte> payload)
        {
            var header = new byte[9];
            header[0] = (byte)(payload.Length >> 16);
            header[1] = (byte)(payload.Length >> 8);
            header[2] = (byte)payload.Length;
            header[3] = (byte)type;
            header[4] = (byte)flags;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), streamId);
            await stream.WriteAsync(header);
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload);
            await stream.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            CloseConnection();
            if (_serve != null)
            {
                try
                {
                    await _serve;
                }
                catch (Exception)
                {
                }
            }

            _cts.Dispose();
        }
    }
}
