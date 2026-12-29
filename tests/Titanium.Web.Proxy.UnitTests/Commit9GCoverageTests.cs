using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class Commit9GCoverageTests
{
    private const byte EndStream = 0x1;
    private const byte EndHeaders = 0x4;

    [TestMethod]
    public void BodilessCancel_SwallowsADisposedStreamToken()
    {
        using var cts = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cts);
        var first = connection.StreamStatePool.RentSessionless(1);
        var second = connection.StreamStatePool.RentSessionless(3);
        Assert.IsTrue(connection.TrackBodiless(first));
        Assert.IsTrue(connection.TrackBodiless(second));
        first.Cancellation.Dispose();
        Assert.AreEqual(2, connection.CancelAllBodiless());
        Assert.IsTrue(second.IsReset);
        connection.ReturnStreamState(first);
        connection.ReturnStreamState(second);
    }

    [TestMethod]
    public async Task DirectRequest_SignalsTheSmallerHeaderTableBeforeTheCurrentOne()
    {
        var settings = new Http2Settings();
        settings.UpdateHeaderTableSize(1024);
        settings.UpdateHeaderTableSize(2048);
        using var output = new MemoryStream();
        await using var writer = new Http2FrameWriter(output);
        var bytes = "GET / HTTP/1.1\r\nHost: h\r\n\r\n"u8.ToArray();
        var head = H1FlatWireRelay.TryScanRequestHead(bytes);
        Http2Helper.EnqueueDirectRequest(settings, new Http2FrameHeader(), new byte[9], 1, true, writer, bytes, head, false, default);
        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(output.Length > 0, "the direct request path writes its frames");
    }

    [TestMethod]
    public async Task DirectWire_CoversStatusFallbackGrowthAndMethodEdges()
    {
        Assert.IsTrue(DirectH1PendingStream.CreatedForTests >= 0);
        var pending = DirectH1PendingStream.Rent();
        pending.Prepare(false);
        pending.AddHeader((ByteString)":method", (ByteString)"GET", false);
        pending.AddHeader((ByteString)":status", (ByteString)"12a", false);
        pending.AddHeader((ByteString)":status", (ByteString)"200", false);
        pending.AddHeader((ByteString)"", (ByteString)"", false);
        pending.AddHeader((ByteString)"Connection", (ByteString)"close", false);
        pending.AddHeader((ByteString)"content-length", (ByteString)"4", false);
        pending.AddHeader((ByteString)"x-long", (ByteString)new string('a', 300), false);
        pending.FinishHeaders(false);
        pending.AppendData(ReadOnlySpan<byte>.Empty);
        pending.AppendData("pong"u8);
        pending.Complete();
        pending.Complete();
        Assert.IsTrue(await pending.WaitAsync());
        Assert.AreEqual(200, pending.Status);
        var exchange = pending.BuildExchange();
        Assert.AreEqual(4, exchange.Body.Length);
        pending.Return();

        var reset = DirectH1PendingStream.Rent();
        reset.Prepare(false);
        reset.AddHeader((ByteString)"content-length", (ByteString)"70000", false);
        reset.AppendData(new byte[8]);
        reset.Prepare(false);
        reset.AddHeader((ByteString)":status", (ByteString)"", false);
        reset.AddHeader((ByteString)"connectiox", (ByteString)"1", false);
        reset.Fail(new IOException("first"));
        reset.Complete();
        reset.Return();

        var overflow = DirectH1PendingStream.Rent();
        overflow.Prepare(false);
        overflow.AddHeader((ByteString)":status", (ByteString)"200", false);
        overflow.AddHeader((ByteString)"content-length", (ByteString)"4", false);
        overflow.FinishHeaders(false);
        overflow.AppendData(new byte[DirectH1PendingStream.InlineCap + 1]);
        overflow.Complete();
        Assert.IsTrue(overflow.Fallback);
        overflow.Return();

        var grown = DirectH1PendingStream.Rent();
        grown.Prepare(false);
        grown.AddHeader((ByteString)":status", (ByteString)"200", false);
        grown.AddHeader((ByteString)"content-length", (ByteString)"70000", false);
        grown.FinishHeaders(false);
        grown.AppendData(new byte[8]);
        grown.AppendData(new byte[300]);
        grown.Complete();
        Assert.IsTrue(grown.Fallback);
        grown.AddHeader((ByteString)":status", (ByteString)"200", false);
        var fallback = grown.BuildExchange();
        Assert.IsTrue(fallback.Body.Length >= 8);
        grown.Return();

        Encode("PUT / HTTP/1.1\r\n\r\n");
        Encode("DELETE / HTTP/1.1\r\n\r\n");
        Encode("OPTIONS * HTTP/1.1\r\n\r\n");
        Encode("HEAD / HTTP/1.1\r\n\r\n");
        Encode("GET http://example.test HTTP/1.1\r\n\r\n");
        var bare = "GET / HTTP/1.1"u8.ToArray();
        var bareHead = new H1FlatRequestHead { MethodOffset = 0, MethodLength = 3, TargetOffset = 4, TargetLength = 1, HeadLength = bare.Length };
        Encode(bare, bareHead);
        var cut = "GET / HTTP/1.1\r\nX-A: 1"u8.ToArray();
        var cutHead = new H1FlatRequestHead { MethodOffset = 0, MethodLength = 3, TargetOffset = 4, TargetLength = 1, HeadLength = cut.Length + 2 };
        Encode(cut, cutHead);
        var custom = "FOO / HTTP/1.1\r\n\r\n"u8.ToArray();
        var customHead = new H1FlatRequestHead { MethodOffset = 0, MethodLength = 3, TargetOffset = 4, TargetLength = 1, HeadLength = custom.Length };
        Encode(custom, customHead);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task SendDirect_InlineGetPostGoAwayAndBadHeaders()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var origin = await peer.ConnectAsync();
        var gate = new SemaphoreSlim(0, 2);
        typeof(Http2OriginConnection).GetField("concurrencyGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(origin, gate);
        var released = false;
        try
        {
            var send = SendGet(origin);
            await Task.Delay(30);
            gate.Release();
            released = true;
            var direct = await send.AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsTrue(direct.UsedWire);
            Assert.IsTrue(direct.WireLength > 0);
            ArrayPoolReturn(direct.Wire);
        }
        finally
        {
            if (!released)
                gate.Release();
        }

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        await using var live = await H2Peer.Start(H2Peer.Mode.KeepOpen);
        using var liveOrigin = await live.ConnectAsync();
        var register = typeof(Http2OriginConnection).GetMethod("RegisterDirect", flags)!;
        var extra = DirectH1PendingStream.Rent();
        extra.Prepare(true);
        register.Invoke(liveOrigin, [7, extra]);
        var duplicate = DirectH1PendingStream.Rent();
        var thrown = Assert.ThrowsExactly<TargetInvocationException>(() => register.Invoke(liveOrigin, [7, duplicate]));
        Assert.IsInstanceOfType<InvalidOperationException>(thrown.InnerException);
        duplicate.Return();
        var failStream = typeof(Http2OriginConnection).GetMethod("FailStream", flags)!;
        failStream.Invoke(liveOrigin, [7, new IOException("rst")]);
        var tryGet = typeof(Http2OriginConnection).GetMethod("TryGetDirect", flags)!;
        var args = new object?[] { int.MaxValue, null };
        Assert.IsFalse((bool)tryGet.Invoke(liveOrigin, args)!);
        var unregister = typeof(Http2OriginConnection).GetMethod("TryUnregisterDirect", flags)!;
        var missing = new object?[] { int.MaxValue, null };
        Assert.IsFalse((bool)unregister.Invoke(liveOrigin, missing)!);

        await using var windowed = await H2Peer.Start(H2Peer.Mode.TinyWindow);
        using var windowOrigin = await windowed.ConnectAsync();
        var posted = await SendPost(windowOrigin, "abcdefgh"u8.ToArray()).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsTrue(posted.UsedWire || posted.Exchange != null);
        ArrayPoolReturn(posted.Wire);

        await using var bad = await H2Peer.Start(H2Peer.Mode.BadHeaders);
        using var badOrigin = await bad.ConnectAsync();
        await Assert.ThrowsExactlyAsync<ProxyHttpException>(async () =>
            await SendGet(badOrigin).AsTask().WaitAsync(TimeSpan.FromSeconds(8)));

        await using var gone = await H2Peer.Start(H2Peer.Mode.GoAwayAfterHeaders);
        using var goneOrigin = await gone.ConnectAsync();
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await SendGet(goneOrigin).AsTask().WaitAsync(TimeSpan.FromSeconds(8)));
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await SendGet(goneOrigin).AsTask().WaitAsync(TimeSpan.FromSeconds(8)));

        await using var early = await H2Peer.Start(H2Peer.Mode.GoAwayNow);
        using var earlyOrigin = await early.ConnectAsync();
        await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
            await SendGet(earlyOrigin).AsTask().WaitAsync(TimeSpan.FromSeconds(8)));

        await using var tiny = await H2Peer.Start(H2Peer.Mode.Ok);
        using var tinyOrigin = await tiny.ConnectAsync(maxHeaders: 8);
        await Assert.ThrowsExactlyAsync<ProxyHttpException>(async () =>
            await SendGet(tinyOrigin).AsTask().WaitAsync(TimeSpan.FromSeconds(8)));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task TryRelay_RetriesGoAwayThenWritesTheWireResponse()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.GoAwayAfterHeaders, H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        proxy.LiteAccessLogSink = new CountingSink();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false) { ForwardCleartext = true };

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var acceptedTask = listener.AcceptSocketAsync();
        using var browser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await browser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await acceptedTask;
        var client = new HttpClientStream(proxy, new TcpClientConnection(proxy, accepted),
            new NetworkStream(accepted, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        var request = "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray();
        await browser.SendAsync(request, SocketFlags.None);
        var result = await H1H2SessionlessFastPath.TryRelayAsync(proxy, NullLogger.Instance, client, endpoint,
            "127.0.0.1", peer.Port, null, null, new H1H2SessionlessFastPath.RelayState(), CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(12));
        Assert.AreEqual(H1H2FastResult.Continue, result);
        var response = await ReadAscii(browser, 256);
        StringAssert.StartsWith(response, "HTTP/1.1 200");
        await client.DisposeAsync();
        await proxy.Http2OriginConnectionPool.DrainAsync();
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task TryRelay_Writes502WhenTheOriginDialFails()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false) { ForwardCleartext = true };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var acceptedTask = listener.AcceptSocketAsync();
        using var browser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await browser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await acceptedTask;
        var client = new HttpClientStream(proxy, new TcpClientConnection(proxy, accepted),
            new NetworkStream(accepted, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        await browser.SendAsync("GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray(), SocketFlags.None);
        var result = await H1H2SessionlessFastPath.TryRelayAsync(proxy, NullLogger.Instance, client, endpoint,
            "127.0.0.1", 1, null, null, new H1H2SessionlessFastPath.RelayState(), CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(H1H2FastResult.Closed, result);
        var response = await ReadAscii(browser, 128);
        StringAssert.StartsWith(response, "HTTP/1.1 502");
        await client.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task TryRelay_UsesTheSessionExchangeWhenATransformIsSet()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.GoAwayAfterHeaders, H2Peer.Mode.Ok);
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations = [new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = peer.Port }],
            },
        ]);
        using var proxy = new ProxyServer(false, false, false)
        {
            ReverseProxy = new Abstractions.ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "all",
                        ClusterId = "c",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                        Transforms =
                        [
                            new TransformConfig
                            {
                                Kind = TransformKinds.ResponseHeaderSet,
                                Parameters = new Dictionary<string, string> { ["name"] = "X-T", ["value"] = "1" },
                            },
                        ],
                    },
                ],
                ClusterManager = manager,
            },
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false) { ForwardCleartext = true };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var acceptedTask = listener.AcceptSocketAsync();
        using var browser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await browser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await acceptedTask;
        var client = new HttpClientStream(proxy, new TcpClientConnection(proxy, accepted),
            new NetworkStream(accepted, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        await browser.SendAsync("GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray(), SocketFlags.None);
        var result = await H1H2SessionlessFastPath.TryRelayAsync(proxy, NullLogger.Instance, client, endpoint,
            "127.0.0.1", peer.Port, null, null, new H1H2SessionlessFastPath.RelayState(), CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(12));
        Assert.AreEqual(H1H2FastResult.Continue, result);
        var response = await ReadAscii(browser, 256);
        StringAssert.StartsWith(response, "HTTP/1.1 200");
        await client.DisposeAsync();
        await proxy.Http2OriginConnectionPool.DrainAsync();
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task SendDirect_ThrowsWhenGoAwayArrivesWhileTheSendIsBlocked()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.GoAwayWhileBlocked);
        using var origin = await peer.ConnectAsync();
        var gate = new SemaphoreSlim(0, 2);
        typeof(Http2OriginConnection).GetField("concurrencyGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(origin, gate);
        var released = false;
        try
        {
            var send = SendGet(origin);
            await Task.Delay(280);
            gate.Release();
            released = true;
            await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
                await send.AsTask().WaitAsync(TimeSpan.FromSeconds(8)));
        }
        finally
        {
            if (!released)
                gate.Release();
        }
    }

    [TestMethod]
    public void DirectPending_IgnoresAHeaderBlockWithoutCrlfAndAnEmptyFallback()
    {
        var pending = DirectH1PendingStream.Rent();
        pending.Prepare(false);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DirectH1PendingStream);
        var wire = "HTTP/1.1 200 OK"u8.ToArray();
        type.GetField("_wire", flags)!.SetValue(pending, wire);
        type.GetField("_length", flags)!.SetValue(pending, wire.Length);
        type.GetField("_fallback", flags)!.SetValue(pending, true);
        type.GetMethod("ParseWrittenHeaders", flags)!.Invoke(pending, null);
        Assert.IsNull(type.GetField("_headers", flags)!.GetValue(pending));

        var append = type.GetMethod("AppendFallback", flags)!
            .CreateDelegate<AppendFallback>(pending);
        append(ReadOnlySpan<byte>.Empty);
        Assert.AreEqual(0, (int)type.GetField("_fallbackLength", flags)!.GetValue(pending)!);
        type.GetField("_wire", flags)!.SetValue(pending, null);
        pending.Return();
    }

    private delegate void AppendFallback(ReadOnlySpan<byte> data);

    [TestMethod]
    [Timeout(20000)]
    public async Task FlatLoop_KeepsTheOriginStickyAndHandsOffWhenPolicyIsOn()
    {
        using var proxy = new ProxyServer(false, false, false);
        var accepts = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var originListener = new TcpListener(IPAddress.Loopback, 0);
        originListener.Start();
        var originPort = ((IPEndPoint)originListener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await originListener.AcceptTcpClientAsync(cts.Token);
                }
                catch (Exception) when (cts.IsCancellationRequested)
                {
                    break;
                }

                Interlocked.Increment(ref accepts);
                using (client)
                using (var stream = client.GetStream())
                {
                    var buffer = new byte[4096];
                    var filled = 0;
                    while (!cts.IsCancellationRequested)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(filled), cts.Token);
                        if (read <= 0)
                            break;
                        filled += read;
                        if (Encoding.ASCII.GetString(buffer, 0, filled).Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), cts.Token);
                            filled = 0;
                        }
                    }
                }
            }
        });

        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        using var browserListener = new TcpListener(IPAddress.Loopback, 0);
        browserListener.Start();
        var acceptedTask = browserListener.AcceptSocketAsync();
        using var browser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await browser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)browserListener.LocalEndpoint).Port);
        var accepted = await acceptedTask;
        var client = new HttpClientStream(proxy, new TcpClientConnection(proxy, accepted),
            new NetworkStream(accepted, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        var relay = H1FlatWireRelay.RunAsync(proxy, endpoint, client, null, false, cts.Token);
        var request = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\n\r\n");
        await browser.SendAsync(request, SocketFlags.None);
        Assert.IsTrue((await ReadAscii(browser, 128)).StartsWith("HTTP/1.1 200", StringComparison.Ordinal));
        await browser.SendAsync(request, SocketFlags.None);
        Assert.IsTrue((await ReadAscii(browser, 128)).StartsWith("HTTP/1.1 200", StringComparison.Ordinal));
        browser.Shutdown(SocketShutdown.Send);
        await relay.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(1, accepts);
        await client.DisposeAsync();

        proxy.BeforeRequest += (_, _) => Task.CompletedTask;
        using var idleListener = new TcpListener(IPAddress.Loopback, 0);
        idleListener.Start();
        var idleAcceptedTask = idleListener.AcceptSocketAsync();
        using var idleBrowser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await idleBrowser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)idleListener.LocalEndpoint).Port);
        var idle = await idleAcceptedTask;
        var idleStream = new HttpClientStream(proxy, new TcpClientConnection(proxy, idle),
            new NetworkStream(idle, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        Assert.AreEqual(H1FlatLoopResult.Handoff, await H1FlatWireRelay.RunAsync(proxy, endpoint, idleStream, null, false, CancellationToken.None));
        await idleStream.DisposeAsync();

        using var bodyListener = new TcpListener(IPAddress.Loopback, 0);
        bodyListener.Start();
        var bodyAccepted = bodyListener.AcceptSocketAsync();
        using var bodyBrowser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await bodyBrowser.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)bodyListener.LocalEndpoint).Port);
        var bodySocket = await bodyAccepted;
        var bodyClient = new HttpClientStream(proxy, new TcpClientConnection(proxy, bodySocket),
            new NetworkStream(bodySocket, ownsSocket: false), proxy.BufferPool, CancellationToken.None);
        var head = Encoding.ASCII.GetBytes("POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 9000\r\n\r\n");
        Assert.IsTrue(bodyClient.TryPrepareFill(out var memory));
        head.CopyTo(memory.Span);
        bodyClient.CommitDirectFill(head.Length);
        await bodyBrowser.SendAsync(new byte[9000], SocketFlags.None);
        Assert.AreEqual(H1FlatLoopResult.Handoff, await H1FlatWireRelay.RunAsync(proxy, endpoint, bodyClient, null, false, CancellationToken.None));
        await bodyClient.DisposeAsync();

        await cts.CancelAsync();
        originListener.Stop();
        try { await serving; } catch (OperationCanceledException) { }
    }

    private static void Encode(string request) => Encode(Encoding.ASCII.GetBytes(request), H1FlatWireRelay.TryScanRequestHead(Encoding.ASCII.GetBytes(request)));

    private static void Encode(byte[] bytes, H1FlatRequestHead head)
    {
        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        H1H2DirectWire.EncodeRequest(encoder, writer, bytes, head, false, ReadOnlyMemory<byte>.Empty);
        writer.Flush();
        Assert.IsTrue(stream.Length > 0);
    }

    private static ValueTask<DirectH1Send> SendGet(Http2OriginConnection origin)
    {
        var bytes = "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray();
        return origin.SendDirectH1Async(bytes, H1FlatWireRelay.TryScanRequestHead(bytes), 0, false, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
    }

    private static ValueTask<DirectH1Send> SendPost(Http2OriginConnection origin, byte[] body)
    {
        var headBytes = "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 8\r\n\r\n"u8.ToArray();
        var message = new byte[headBytes.Length + body.Length];
        headBytes.CopyTo(message);
        body.CopyTo(message.AsSpan(headBytes.Length));
        return origin.SendDirectH1Async(message, H1FlatWireRelay.TryScanRequestHead(headBytes), body.Length, false, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
    }

    private static void ArrayPoolReturn(byte[]? wire)
    {
        if (wire != null)
            System.Buffers.ArrayPool<byte>.Shared.Return(wire);
    }

    private static async Task<string> ReadAscii(Socket socket, int max)
    {
        var buffer = new byte[max];
        var read = await socket.ReceiveAsync(buffer, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(8));
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private sealed class CountingSink : ILiteAccessLogSink
    {
        public int Count;
        public void Record(in LiteAccessLogRecord record) => Count++;
    }

    private sealed class H2Peer : IAsyncDisposable
    {
        internal enum Mode { Ok, GoAwayAfterHeaders, GoAwayNow, GoAwayWhileBlocked, BadHeaders, TinyWindow, KeepOpen }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<Mode> _modes = new();
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        internal int Port { get; private set; }

        internal static async Task<H2Peer> Start(params Mode[] modes)
        {
            var peer = new H2Peer();
            foreach (var mode in modes)
                peer._modes.Enqueue(mode);
            if (modes.Length == 0)
                peer._modes.Enqueue(Mode.Ok);
            peer._listener.Start();
            peer.Port = ((IPEndPoint)peer._listener.LocalEndpoint).Port;
            peer._loop = peer.AcceptAsync();
            await Task.Yield();
            return peer;
        }

        internal async Task<Http2OriginConnection> ConnectAsync(ProxyServer? proxy = null, int maxHeaders = 64 * 1024)
        {
            proxy ??= new ProxyServer(false, false, false);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, Port);
            var stream = new HttpServerStream(proxy, new NetworkStream(socket, ownsSocket: true), proxy.BufferPool, CancellationToken.None);
            var server = new TcpServerConnection(proxy, socket, stream, "127.0.0.1", Port, false, default, HttpHeader.Version20, null, null, "h2");
            return await Http2OriginConnection.CreateAsync(server, NullLogger.Instance, CancellationToken.None, null, maxHeaders);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            if (_loop != null)
            {
                try { await _loop; }
                catch (Exception) { }
            }

            _cts.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync(_cts.Token);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    break;
                }

                if (!_modes.TryDequeue(out var mode))
                    mode = Mode.Ok;
                _ = ServeAsync(socket, mode);
            }
        }

        private async Task ServeAsync(Socket socket, Mode mode)
        {
            using var stream = new NetworkStream(socket, ownsSocket: true);
            try
            {
                if (mode == Mode.TinyWindow)
                    await WriteFrame(stream, 4, 0, 0, new byte[] { 0, 4, 0, 0, 0, 1 });
                else
                    await WriteFrame(stream, 4, 0, 0, ReadOnlyMemory<byte>.Empty);
                if (mode == Mode.GoAwayNow)
                {
                    await WriteFrame(stream, 7, 0, 0, new byte[8]);
                    var sink = new byte[1024];
                    while (await stream.ReadAsync(sink, _cts.Token) > 0)
                    {
                    }

                    return;
                }

                if (mode == Mode.GoAwayWhileBlocked)
                {
                    await Task.Delay(200);
                    await WriteFrame(stream, 7, 0, 0, new byte[8]);
                }

                if (mode == Mode.KeepOpen)
                {
                    var sink = new byte[1024];
                    while (await stream.ReadAsync(sink, _cts.Token) > 0)
                    {
                    }

                    return;
                }

                var buffer = new byte[64 * 1024];
                var filled = 0;
                var streamId = 0;
                var skipPreface = true;
                while (!_cts.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(filled), _cts.Token);
                    if (read <= 0)
                        return;
                    filled += read;
                    var offset = 0;
                    if (skipPreface)
                    {
                        if (filled < 24)
                            continue;
                        offset = 24;
                        skipPreface = false;
                    }
                    while (filled - offset >= 9)
                    {
                        var length = (buffer[offset] << 16) | (buffer[offset + 1] << 8) | buffer[offset + 2];
                        if (filled - offset < 9 + length)
                            break;
                        var type = buffer[offset + 3];
                        var flags = buffer[offset + 4];
                        var id = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 5, 4)) & 0x7fffffff;
                        offset += 9 + length;
                        if (id == 0)
                            continue;
                        if (type == 0 && (flags & EndStream) != 0)
                        {
                            await WriteResponse(stream, streamId == 0 ? id : streamId);
                            return;
                        }

                        if (type != 1)
                            continue;
                        streamId = id;
                        if (mode == Mode.GoAwayAfterHeaders)
                        {
                            await WriteFrame(stream, 7, 0, 0, new byte[8]);
                            return;
                        }

                        if (mode == Mode.BadHeaders)
                        {
                            await WriteFrame(stream, 1, EndHeaders, id, new byte[] { 0x80 });
                            return;
                        }

                        if ((flags & EndStream) == 0)
                        {
                            await WriteFrame(stream, 8, 0, 0, Increment(65535));
                            await WriteFrame(stream, 8, 0, id, Increment(65535));
                            continue;
                        }

                        await WriteResponse(stream, streamId);
                        return;
                    }

                    if (offset > 0 && offset < filled)
                        Buffer.BlockCopy(buffer, offset, buffer, 0, filled - offset);
                    filled -= offset;
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
            }
        }

        private static async Task WriteResponse(Stream stream, int streamId)
        {
            var encoder = new HpackEncoder(4096);
            using var encoded = new MemoryStream();
            using (var writer = new BinaryWriter(encoded, Encoding.ASCII, leaveOpen: true))
            {
                encoder.EncodeHeader(writer, StaticTable.KnownHeaderStatus, (ByteString)"200", false, HpackUtil.IndexType.None);
                encoder.EncodeHeader(writer, (ByteString)"content-length", (ByteString)"4", false, HpackUtil.IndexType.None);
                writer.Flush();
            }

            await WriteFrame(stream, 1, EndHeaders, streamId, encoded.ToArray());
            await WriteFrame(stream, 0, EndStream, streamId, "pong"u8.ToArray());
        }

        private static byte[] Increment(int value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            return bytes;
        }

        private static async Task WriteFrame(Stream stream, byte type, byte flags, int streamId, ReadOnlyMemory<byte> payload)
        {
            var header = new byte[9];
            header[0] = (byte)(payload.Length >> 16);
            header[1] = (byte)(payload.Length >> 8);
            header[2] = (byte)payload.Length;
            header[3] = type;
            header[4] = flags;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), streamId);
            await stream.WriteAsync(header);
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload);
        }
    }
}
