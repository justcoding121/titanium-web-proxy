#pragma warning disable TWP001
#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
public class H3Commit9DTests
{
    [TestMethod]
    public void HeaderListReturnsToTheSharedPool()
    {
        var rented = Http3RequestStream.RentHeaderList();
        rented.Add(("x", "1"));
        Http3RequestStream.ReturnHeaderList(rented);
        var again = Http3RequestStream.RentHeaderList();
        Assert.AreSame(rented, again);
        Assert.AreEqual(0, again.Count);
        Http3RequestStream.ReturnHeaderList(again);

        var wide = new List<(string Name, string Value)>(128);
        Http3RequestStream.ReturnHeaderList(wide);
        var afterWide = Http3RequestStream.RentHeaderList();
        Assert.AreNotSame(wide, afterWide);
        Http3RequestStream.ReturnHeaderList(afterWide);
    }

    [TestMethod]
    public async Task WireWindowReadsASingleFillAndASplitHeaderBlock()
    {
        using var proxy = new ProxyServer(false, false, false);
        var whole = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        var single = new HttpServerStream(proxy, new ScriptedStream(whole), proxy.BufferPool, CancellationToken.None);
        Assert.IsFalse(Http3OriginBridge.HeaderBlockReady(single));
        Assert.IsTrue(single.TryPrepareFill(out var oneWindow));
        var oneRead = await single.Transport.ReadAsync(oneWindow);
        single.CommitDirectFill(oneRead);
        Assert.IsTrue(Http3OriginBridge.HeaderBlockReady(single));
        var oneStatusTask = single.ReadResponseStatus().AsTask();
        Assert.IsTrue(oneStatusTask.IsCompletedSuccessfully);
        Assert.IsTrue(oneStatusTask.Result.HasValue);
        Assert.AreEqual(200, oneStatusTask.Result.Value.StatusCode);
        var oneParsedTask = H3H1QpackResponseReader.TryReadAsync(single, 200, qpackContext: null, CancellationToken.None).AsTask();
        Assert.IsTrue(oneParsedTask.IsCompletedSuccessfully);
        Assert.IsTrue(oneParsedTask.Result.HasValue);
        Assert.AreEqual(4, oneParsedTask.Result.Value.ContentLength);
        Assert.IsTrue(single.UnreadCount >= 4);

        var split = new HttpServerStream(
            proxy,
            new ScriptedStream("HTTP/1.1 200 OK\r\nCont"u8.ToArray(), "ent-Length: 4\r\n\r\nping"u8.ToArray()),
            proxy.BufferPool,
            CancellationToken.None);
        Assert.IsTrue(split.TryPrepareFill(out var splitWindow));
        split.CommitDirectFill(await split.Transport.ReadAsync(splitWindow));
        Assert.IsFalse(Http3OriginBridge.HeaderBlockReady(split));
        Assert.IsTrue(await Http3OriginBridge.FillUntilHeaderBlockAsync(split, CancellationToken.None));
        var splitStatusTask = split.ReadResponseStatus().AsTask();
        Assert.IsTrue(splitStatusTask.IsCompletedSuccessfully);
        Assert.IsTrue(splitStatusTask.Result.HasValue);
        var splitParsedTask = H3H1QpackResponseReader.TryReadAsync(split, 200, null, CancellationToken.None).AsTask();
        Assert.IsTrue(splitParsedTask.IsCompletedSuccessfully);
        Assert.IsTrue(splitParsedTask.Result.HasValue);
        Assert.AreEqual(4, splitParsedTask.Result.Value.ContentLength);

        var reset = new HttpServerStream(
            proxy,
            new ScriptedStream(throwOnLaterReads: true, "HTTP/1.1 200 OK\r\nCont"u8.ToArray()),
            proxy.BufferPool,
            CancellationToken.None);
        Assert.IsTrue(reset.TryPrepareFill(out var resetWindow));
        reset.CommitDirectFill(await reset.Transport.ReadAsync(resetWindow));
        Assert.IsFalse(await Http3OriginBridge.FillUntilHeaderBlockAsync(reset, CancellationToken.None));
    }

    [TestMethod]
    public async Task FlatOriginPoolHitsOnTheSecondRequestAndRetriesAStaleEof()
    {
        var ok = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepts = 0;
        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref accepts);
            await using var stream = client.GetStream();
            var buffer = new byte[4096];
            for (var i = 0; i < 2; i++)
            {
                if (await ReadHeadersAsync(stream, buffer) == 0)
                    return;
                await stream.WriteAsync(ok);
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var client = Client(proxy, port);
            var headers = new List<(string Name, string Value)> { ("x-trace", "pool") };
            var authority = $"127.0.0.1:{port}";

            var first = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", authority, "/", false, headers, null,
                proxy, NullLogger.Instance, cts.Token, null, client, Auth(proxy, port));
            Assert.AreEqual(4, first.BodyLength);
            Assert.AreEqual("ping", Encoding.ASCII.GetString(first.Body!, 0, first.BodyLength));
            Assert.IsNotNull(client.FlatOriginCache);
            Assert.IsNotNull(client.FlatOriginCache!.Bucket);
            Assert.IsFalse(string.IsNullOrEmpty(ep.CachedHttp11PoolKey));
            ReturnFlat(proxy, first);

            var second = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", authority, "/again", false, headers, null,
                proxy, NullLogger.Instance, cts.Token, null, client, Auth(proxy, port));
            Assert.AreEqual(4, second.BodyLength);
            ReturnFlat(proxy, second);
            await served.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(1, accepts);
        }
        finally
        {
            listener.Stop();
        }

        accepts = 0;
        using var staleListener = new TcpListener(IPAddress.Loopback, 0);
        staleListener.Start();
        var stalePort = ((IPEndPoint)staleListener.LocalEndpoint).Port;
        var staleServed = Task.Run(async () =>
        {
            using (var dead = await staleListener.AcceptTcpClientAsync())
            {
                Interlocked.Increment(ref accepts);
                await using var deadStream = dead.GetStream();
                var buffer = new byte[1024];
                _ = await ReadHeadersAsync(deadStream, buffer);
            }

            using var live = await staleListener.AcceptTcpClientAsync();
            Interlocked.Increment(ref accepts);
            await using var liveStream = live.GetStream();
            var liveBuffer = new byte[1024];
            _ = await ReadHeadersAsync(liveStream, liveBuffer);
            await liveStream.WriteAsync(ok);
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var client = Client(proxy, stalePort);
            var recovered = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{stalePort}", "/", false, [], null,
                proxy, NullLogger.Instance, cts.Token, null, client, Auth(proxy, stalePort));
            Assert.AreEqual("ping", Encoding.ASCII.GetString(recovered.Body!, 0, recovered.BodyLength));
            ReturnFlat(proxy, recovered);
            await staleServed.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(2, accepts);
        }
        finally
        {
            staleListener.Stop();
        }
    }

    [TestMethod]
    public async Task FlatPostWritesTheBodyWithTheHeaders()
    {
        var ok = "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[2048];
                var count = 0;
                while (count < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(count));
                    if (n == 0)
                        break;
                    count += n;
                    if (count >= 4)
                    {
                        var text = Encoding.ASCII.GetString(buffer, 0, count);
                        if (text.Contains("\r\n\r\n", StringComparison.Ordinal) && text.EndsWith("ping", StringComparison.Ordinal))
                        {
                            seen.TrySetResult(text);
                            await stream.WriteAsync(ok);
                            return;
                        }
                    }
                }

                seen.TrySetResult(Encoding.ASCII.GetString(buffer, 0, count));
            }
            catch (Exception ex)
            {
                seen.TrySetException(ex);
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var headers = new List<(string Name, string Value)> { ("content-length", "4") };
            var flat = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "POST", $"127.0.0.1:{port}", "/submit", false, headers, "ping"u8.ToArray(),
                proxy, NullLogger.Instance, cts.Token, null, Client(proxy, port), Auth(proxy, port));
            Assert.IsNotNull(flat.QpackHeaders);
            Assert.AreEqual(0, flat.BodyLength);
            ReturnFlat(proxy, flat);
            var request = await seen.Task.WaitAsync(TimeSpan.FromSeconds(8));
            StringAssert.Contains(request, "POST /submit HTTP/1.1\r\n");
            StringAssert.Contains(request, "ping");
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task FlatRespondPathSwallowsAClientQuicAbort()
    {
        var ok = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[1024];
                _ = await ReadHeadersAsync(stream, buffer);
                await stream.WriteAsync(ok);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await using var respond = new Http3QuicStream(new QuicAbortStream(), requiresExplicitFlush: false, atReadEnd: true);
            var flat = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/", false, [], null,
                proxy, NullLogger.Instance, cts.Token, null, Client(proxy, port), Auth(proxy, port),
                respond, (_, _) => { });
            Assert.IsNull(flat.QpackHeaders);
            Assert.IsNull(flat.Body);
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task AuthorityPortsAndABareLineFeedHeaderBlockResolve()
    {
        using var proxy = new ProxyServer(false, false, false);
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        var v6 = Http3OriginBridge.ResolveFlatOriginTarget(ep, "[::1]:9", false);
        Assert.AreEqual("::1", v6.Host);
        Assert.AreEqual(9, v6.Port);
        var plain = Http3OriginBridge.ResolveFlatOriginTarget(ep, "example.com", false);
        Assert.AreEqual("example.com", plain.Host);
        Assert.AreEqual(80, plain.Port);

        var lf = "HTTP/1.1 200 OK\nContent-Length: 0\n\n"u8.ToArray();
        var stream = new HttpServerStream(proxy, new ScriptedStream(lf), proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(stream.TryPrepareFill(out var window));
        stream.CommitDirectFill(await stream.Transport.ReadAsync(window));
        Assert.IsTrue(Http3OriginBridge.HeaderBlockReady(stream));

        var leading = new HttpServerStream(
            proxy, new ScriptedStream("\n\n"u8.ToArray()), proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(leading.TryPrepareFill(out var leadingWindow));
        leading.CommitDirectFill(await leading.Transport.ReadAsync(leadingWindow));
        Assert.IsFalse(Http3OriginBridge.HeaderBlockReady(leading),
            "leading blank lines are not a finished origin header block");

        var afterBlanks = new HttpServerStream(
            proxy,
            new ScriptedStream("\n\nHTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray()),
            proxy.BufferPool,
            CancellationToken.None);
        Assert.IsTrue(afterBlanks.TryPrepareFill(out var afterWindow));
        afterBlanks.CommitDirectFill(await afterBlanks.Transport.ReadAsync(afterWindow));
        Assert.IsTrue(Http3OriginBridge.HeaderBlockReady(afterBlanks),
            "a full head after leading blank lines is ready");

        var bareCrLine = new HttpServerStream(
            proxy,
            new ScriptedStream("\r\r\n\r\n"u8.ToArray()),
            proxy.BufferPool,
            CancellationToken.None);
        Assert.IsTrue(bareCrLine.TryPrepareFill(out var bareCrWindow));
        bareCrLine.CommitDirectFill(await bareCrLine.Transport.ReadAsync(bareCrWindow));
        Assert.IsTrue(Http3OriginBridge.HeaderBlockReady(bareCrLine),
            "a bare CR is not a blank line and starts the status line");

        var closedAfterHead = new HttpServerStream(
            proxy,
            new ScriptedStream("\n\nHTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray()),
            proxy.BufferPool,
            CancellationToken.None);
        Assert.IsTrue(closedAfterHead.TryPrepareFill(out var closedWindow));
        closedAfterHead.CommitDirectFill(await closedAfterHead.Transport.ReadAsync(closedWindow));
        var closedStatusTask = closedAfterHead.ReadResponseStatus().AsTask();
        Assert.IsTrue(closedStatusTask.IsCompletedSuccessfully);
        Assert.IsTrue(closedStatusTask.Result.HasValue);
        Assert.AreEqual(200, closedStatusTask.Result.Value.StatusCode);

        var lfOnly = new HttpServerStream(
            proxy, new ScriptedStream("HTTP/1.1 200 OK\nContent-Length: 0\n\n"u8.ToArray()), proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(lfOnly.TryPrepareFill(out var lfWindow));
        lfOnly.CommitDirectFill(await lfOnly.Transport.ReadAsync(lfWindow));
        Assert.IsTrue(Http3OriginBridge.HeaderBlockReady(lfOnly),
            "LF-only header lines still form a finished origin head");

        var incomplete = new HttpServerStream(
            proxy, new ScriptedStream("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n"u8.ToArray()), proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(incomplete.TryPrepareFill(out var incompleteWindow));
        incomplete.CommitDirectFill(await incomplete.Transport.ReadAsync(incompleteWindow));
        Assert.IsFalse(Http3OriginBridge.HeaderBlockReady(incomplete),
            "a status line without the terminating blank line is not ready");

        var empty = new HttpServerStream(
            proxy, new ScriptedStream(Array.Empty<byte>()), proxy.BufferPool, CancellationToken.None);
        Assert.IsFalse(Http3OriginBridge.HeaderBlockReady(empty),
            "an empty unread window is not a finished origin head");

        var crOnly = new HttpServerStream(
            proxy, new ScriptedStream("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r"u8.ToArray()), proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(crOnly.TryPrepareFill(out var crWindow));
        crOnly.CommitDirectFill(await crOnly.Transport.ReadAsync(crWindow));
        Assert.IsFalse(Http3OriginBridge.HeaderBlockReady(crOnly),
            "a head that ends on a bare CR is not ready");
    }

    [TestMethod]
    public void OneThreadDriverReturnsToThePoolAndTheSameThreadTakesItAgain()
    {
        Assert.IsTrue(H3OneThreadHttpDriver.TryTakeForTest(out var first));
        first.ReturnToPoolForTest();
        first.ReturnToPoolForTest();
        Assert.IsTrue(H3OneThreadHttpDriver.TryTakeForTest(out var second));
        Assert.AreSame(first, second, "the shard that parked the driver must hand the same instance back");
        second.ReturnToPoolForTest();
        Assert.IsTrue(H3OneThreadHttpDriver.DriverPooled >= 1);
        var poolCapacity = H3OneThreadHttpDriver.PoolCapacity;
        Assert.IsTrue(poolCapacity >= 128);
    }

    [TestMethod]
    public void OriginStillOpen_RejectsAClosedStreamAndANegativeDescriptor()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var serverStream = new HttpServerStream(
            proxy, new ScriptedStream(Array.Empty<byte>()), proxy.BufferPool, CancellationToken.None);
        var connection = new TcpServerConnection(
            proxy, socket, serverStream, "127.0.0.1", 9, false, SslApplicationProtocol.Http11,
            HttpVersion.Version11, null, null, "origin-still-open");
        try
        {
            Assert.IsFalse(H3OneThreadHttpDriver.OriginStillOpen(-1, connection),
                "a negative descriptor is not an open origin");
            serverStream.MarkTransportClosed();
            Assert.IsTrue(connection.IsClosed, "marking the transport closed must close the origin");
            Assert.IsFalse(H3OneThreadHttpDriver.OriginStillOpen(0, connection),
                "a closed origin stream is not still open");
        }
        finally
        {
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task FillUntilStopsOnEofAndOnAFullWindow()
    {
        using var proxy = new ProxyServer(false, false, false);
        var eof = new HttpServerStream(
            proxy, new ScriptedStream("HTTP/1.1 200 "u8.ToArray()), proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(eof.TryPrepareFill(out var eofWindow));
        eof.CommitDirectFill(await eof.Transport.ReadAsync(eofWindow));
        Assert.IsFalse(await Http3OriginBridge.FillUntilHeaderBlockAsync(eof, CancellationToken.None));

        var stuffed = new byte[64 * 1024];
        Array.Fill(stuffed, (byte)'A');
        var full = new HttpServerStream(proxy, new ScriptedStream(stuffed), proxy.BufferPool, CancellationToken.None);
        while (full.TryPrepareFill(out var fullWindow))
        {
            var read = await full.Transport.ReadAsync(fullWindow);
            if (read == 0)
                break;
            full.CommitDirectFill(read);
        }

        Assert.IsFalse(await Http3OriginBridge.FillUntilHeaderBlockAsync(full, CancellationToken.None));
    }

    [TestMethod]
    public async Task FlatOriginDiscardsADirtyPooledSocketAndReadsASplitHeader()
    {
        var dirty = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\npingEXTRA"u8.ToArray();
        var clean = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepts = 0;
        var served = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync())
            {
                Interlocked.Increment(ref accepts);
                await using var stream = first.GetStream();
                var buffer = new byte[2048];
                _ = await ReadHeadersAsync(stream, buffer);
                await stream.WriteAsync(dirty);
            }

            using var second = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref accepts);
            await using var secondStream = second.GetStream();
            var secondBuffer = new byte[2048];
            _ = await ReadHeadersAsync(secondStream, secondBuffer);
            var head = "HTTP/1.1 200 OK\r\nCont"u8.ToArray();
            var tail = "ent-Length: 4\r\n\r\nping"u8.ToArray();
            await secondStream.WriteAsync(head);
            await secondStream.FlushAsync();
            await Task.Delay(200);
            await secondStream.WriteAsync(tail);
            _ = clean;
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var client = Client(proxy, port);
            var authority = $"127.0.0.1:{port}";
            var first = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", authority, "/", false, [], null,
                proxy, NullLogger.Instance, cts.Token, null, client, Auth(proxy, port));
            ReturnFlat(proxy, first);
            var second = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", authority, "/split", false, [], null,
                proxy, NullLogger.Instance, cts.Token, null, client, Auth(proxy, port));
            Assert.AreEqual(4, second.BodyLength);
            ReturnFlat(proxy, second);
            await served.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(2, accepts);
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task FlatPostDoesNotRetryAfterTheBodyAndAResetReadDoes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[2048];
            _ = await ReadHeadersAsync(stream, buffer);
        });

        using var proxy = new ProxyServer(false, false, false);
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var headers = new List<(string Name, string Value)> { ("content-length", "4") };
        await Assert.ThrowsExactlyAsync<ProxyHttpException>(async () =>
            await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "POST", $"127.0.0.1:{port}", "/", false, headers, "ping"u8.ToArray(),
                proxy, NullLogger.Instance, cts.Token, null, Client(proxy, port), Auth(proxy, port)));
        listener.Stop();

        var ok = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var resetListener = new TcpListener(IPAddress.Loopback, 0);
        resetListener.Start();
        var resetPort = ((IPEndPoint)resetListener.LocalEndpoint).Port;
        var accepts = 0;
        var served = Task.Run(async () =>
        {
            using (var dead = await resetListener.AcceptTcpClientAsync())
            {
                Interlocked.Increment(ref accepts);
                var buffer = new byte[1024];
                _ = await ReadHeadersAsync(dead.GetStream(), buffer);
                dead.Client.LingerState = new LingerOption(true, 0);
                dead.Close();
            }

            using var live = await resetListener.AcceptTcpClientAsync();
            Interlocked.Increment(ref accepts);
            await using var stream = live.GetStream();
            var liveBuffer = new byte[1024];
            _ = await ReadHeadersAsync(stream, liveBuffer);
            await stream.WriteAsync(ok);
        });

        try
        {
            using var resetProxy = new ProxyServer(false, false, false);
            var resetEp = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var resetCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var recovered = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                resetEp, "GET", $"127.0.0.1:{resetPort}", "/", false, [], null,
                resetProxy, NullLogger.Instance, resetCts.Token, null, Client(resetProxy, resetPort), Auth(resetProxy, resetPort));
            Assert.AreEqual(4, recovered.BodyLength);
            ReturnFlat(resetProxy, recovered);
            await served.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(2, accepts);
        }
        finally
        {
            resetListener.Stop();
        }
    }

    [TestMethod]
    public async Task FlatRespondDrainsAClientThatIsNotAtReadEnd()
    {
        var ok = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[1024];
            _ = await ReadHeadersAsync(stream, buffer);
            await stream.WriteAsync(ok);
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await using var respond = new Http3QuicStream(Stream.Null, requiresExplicitFlush: false, atReadEnd: false);
            var flat = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/", false, [], null,
                proxy, NullLogger.Instance, cts.Token, null, Client(proxy, port), Auth(proxy, port),
                respond, (_, _) => { });
            Assert.IsNull(flat.QpackHeaders);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static QuicClientConnection Client(ProxyServer proxy, int port) =>
        new(proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, port));

    private static BeforeQuicAuthenticateEventArgs Auth(ProxyServer proxy, int port)
    {
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
            new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        return auth;
    }

    private static async Task<int> ReadHeadersAsync(NetworkStream stream, byte[] buffer)
    {
        var count = 0;
        while (count + 4 < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(count));
            if (n == 0)
                return count;
            count += n;
            if (buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8) >= 0)
                return count;
        }

        return count;
    }

    private static void ReturnFlat(ProxyServer proxy, Http3OriginBridge.FlatTcpResult flat)
    {
        if (flat.BodyRented && flat.Body != null)
            proxy.BufferPool.ReturnBuffer(flat.Body);
        if (flat.QpackRented && flat.QpackHeaders != null)
        {
            var len = flat.QpackLength > 0 ? Math.Min(flat.QpackLength, flat.QpackHeaders.Length) : flat.QpackHeaders.Length;
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(flat.QpackHeaders.AsSpan(0, len));
            System.Buffers.ArrayPool<byte>.Shared.Return(flat.QpackHeaders);
        }
    }

    private sealed class ScriptedStream : Stream
    {
        private readonly byte[][] _chunks;
        private readonly bool _throwOnLaterReads;
        private int _index;
        private int _offset;

        public ScriptedStream(params byte[][] chunks)
            : this(false, chunks)
        {
        }

        public ScriptedStream(bool throwOnLaterReads, params byte[][] chunks)
        {
            _throwOnLaterReads = throwOnLaterReads;
            _chunks = chunks;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index >= _chunks.Length)
            {
                if (_throwOnLaterReads)
                    throw new IOException("origin reset");
                return new ValueTask<int>(0);
            }

            var chunk = _chunks[_index];
            var count = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            if (_offset >= chunk.Length)
            {
                _offset = 0;
                _index++;
            }

            return new ValueTask<int>(count);
        }
    }

    private sealed class QuicAbortStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new QuicException(QuicError.OperationAborted, 0, "The stream was aborted.");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new QuicException(QuicError.OperationAborted, 0, "The stream was aborted.");
    }
}
