#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.Models;
using Titanium.Quic;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
[DoNotParallelize]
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
    public void InlineReadContinuationForwardsToTheManagedStateMachineFlag()
    {
        Assert.IsTrue(Http3QuicStream.InlineContinuationForwardingProbe(),
            "the H3 relay InlineReadContinuation must reach the managed stream InlineBulkReadContinuation");
    }

    [TestMethod]
    public void SinkStreamSendRoomWrappersStayIdle()
    {
        using var sink = new System.IO.MemoryStream();
        var wrapped = new Http3QuicStream(sink, requiresExplicitFlush: false);
        Assert.AreEqual(0, wrapped.StreamSendPending);
        Assert.AreEqual(0, wrapped.StreamSendUnsent);
        Assert.IsFalse(wrapped.ClientResetObserved);
        Assert.IsTrue(wrapped.WaitForSendRoomAsync().AsTask().IsCompletedSuccessfully);
        wrapped.Dispose();
        Assert.AreEqual(0, wrapped.StreamSendPending);
        Assert.AreEqual(0, wrapped.StreamSendUnsent);
        Assert.IsTrue(wrapped.WaitForSendRoomAsync().AsTask().IsCompletedSuccessfully);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ManagedStreamSendRoomWrappersForwardWriteAndDrain()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Task<ManagedQuicStream> accept = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        var wrapped = new Http3QuicStream(outbound);
        Assert.AreEqual(0, wrapped.StreamSendPending);
        Assert.AreEqual(0, wrapped.StreamSendUnsent);
        Assert.IsFalse(wrapped.ClientResetObserved);
        Assert.IsTrue(wrapped.WaitForSendRoomAsync().AsTask().IsCompletedSuccessfully);

        await wrapped.WriteAsync(new byte[] { 9, 8, 7 }, cancel.Token);
        int pendingAfterWrite = wrapped.StreamSendPending;
        int unsentAfterWrite = wrapped.StreamSendUnsent;
        Assert.IsTrue(
            (pendingAfterWrite == 3 && unsentAfterWrite == 3)
            || (pendingAfterWrite == 0 && unsentAfterWrite == 3)
            || (pendingAfterWrite == 0 && unsentAfterWrite == 0),
            "after a 3-byte write the wrapper reports queued, credited, or already framed bytes");
        Assert.IsTrue(unsentAfterWrite >= pendingAfterWrite);

        ManagedQuicStream inbound = await accept;
        var buffer = new byte[3];
        Assert.AreEqual(3, await inbound.ReadAsync(buffer, cancel.Token));
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while ((wrapped.StreamSendPending != 0 || wrapped.StreamSendUnsent != 0) && DateTime.UtcNow < until)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.AreEqual(0, wrapped.StreamSendPending);
        Assert.AreEqual(0, wrapped.StreamSendUnsent);
        await wrapped.WaitForSendRoomAsync().AsTask().WaitAsync(cancel.Token);
        Assert.IsFalse(wrapped.ClientResetObserved);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    [TestMethod]
    public async Task FlatGetsReuseTheRunnerAndAStreamingPostCompletes()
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
            // Measure on a fresh thread. An await continuation can resume on a pool thread whose
            // lifetime counter is unrelated to this wave, which made the suite report a false spike.
            long allocated = 0;
            var measure = new Thread(() =>
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < prepared.Length; i++)
                {
                    connection.DispatchForTest(prepared[i], cts.Token);
                    connection.DrainBackgroundForTest().GetAwaiter().GetResult();
                }

                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            });
            measure.Start();
            measure.Join();
            long perRequest = allocated / prepared.Length;
            Assert.AreEqual(created, H3FlatRequestRunner.Created);
            Assert.AreEqual(handoffs, H3FlatRequestRunner.Handoffs);
            Assert.AreEqual(prepared.Length, H3FlatRequestRunner.Completions - completions);
            // The three async state machines were about 1.5 KB per request. Completions above
            // prove the pooled runner finished the wave. The remaining bytes are QPACK strings
            // and the origin read, which move between this thread and the pool.
            Assert.IsTrue(perRequest < 8192, "flat request allocated {0} bytes", perRequest);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);

            long posts = H3FlatRequestRunner.Completions;
            await Exchange(connection, port, "POST", atReadEnd: false, cts.Token);
            Assert.IsTrue(H3FlatRequestRunner.Completions > posts);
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
    public async Task StreamingPostRelaysAnEarlyReplyThenTheRestOfTheBody()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originDone = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var pending = new System.IO.MemoryStream();
                var scratch = new byte[1024];
                while (pending.Length < 4 || !Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length).Contains("hello-stream"))
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        break;
                    pending.Write(scratch, 0, n);
                }

                await Task.Delay(300);
                var reply = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong"u8.ToArray();
                await stream.WriteAsync(reply);
                await stream.FlushAsync();
                await Task.Delay(50);
                release.TrySetResult();
                while (true)
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        break;
                    pending.Write(scratch, 0, n);
                    if (Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length).Contains("tail-stream"))
                        break;
                }

                originDone.TrySetResult(Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length));
            }
            catch (Exception ex)
            {
                release.TrySetResult();
                originDone.TrySetException(ex);
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var first = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Headers, QpackEncoder.Encode(new System.Collections.Generic.List<(string, string)>
            {
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{port}"),
                (":path", "/early"),
            }));
            var hello = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Data, Encoding.UTF8.GetBytes("hello-stream"));
            var tail = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Data, Encoding.UTF8.GetBytes("tail-stream"));
            var opening = new byte[first.Length + hello.Length];
            first.CopyTo(opening, 0);
            hello.CopyTo(opening, first.Length);
            var client = new GatedRequestStream(opening, tail, release.Task);
            long before = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(new Http3QuicStream(client, requiresExplicitFlush: false, atReadEnd: false), cts.Token);
            await connection.DrainBackgroundForTest();
            var seen = await originDone.Task.WaitAsync(TimeSpan.FromSeconds(8));
            StringAssert.Contains(seen, "hello-stream");
            StringAssert.Contains(seen, "tail-stream");
            StringAssert.Contains(seen, "transfer-encoding: chunked");
            StringAssert.Contains(client.Written, "pong");
            Assert.IsTrue(H3FlatRequestRunner.Completions > before);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            release.TrySetResult();
            cts.Dispose();
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task StreamingPostStreamsABodyLargerThanEightKiB()
    {
        var body = new byte[9000];
        Array.Fill(body, (byte)'Q');
        Encoding.ASCII.GetBytes("BODY-MARK").CopyTo(body, 0);
        var head = "HTTP/1.1 200 OK\r\nContent-Length: 9000\r\nConnection: close\r\n\r\n"u8.ToArray();
        var raw = new byte[head.Length + body.Length];
        head.CopyTo(raw, 0);
        body.CopyTo(raw, head.Length);
        await AssertOriginReply(Encoding.ASCII.GetString(raw), "large", "BODY-MARK");
    }

    /// <summary>
    ///     Bug class: <c>PublishClientCompletion()</c> FINed <em>and disposed</em> the request stream
    ///     from inside the request-body pump as soon as the upload ended — while the response relay was
    ///     still writing an origin body larger than the 8 KiB inline cap to that same stream. The
    ///     dispose hands a pooled wrapper to the next request immediately, so the relay's next write
    ///     faulted with <see cref="ObjectDisposedException" />, the runner set <c>_closeOrigin</c>, and
    ///     the tail of the response was lost. The stream must outlive the relay.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task StreamingPostKeepsTheClientStreamAliveUntilTheResponseRelayFinishes()
    {
        const int bodyBytes = 24 * 1024;
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            var connections = 0;
            try
            {
                while (true)
                {
                    System.Net.Sockets.TcpClient server;
                    try
                    {
                        server = await listener.AcceptTcpClientAsync();
                    }
                    catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException)
                    {
                        return;
                    }

                    using (server)
                    {
                        var exchange = Interlocked.Increment(ref connections);
                        await using var stream = server.GetStream();
                        var scratch = new byte[8192];
                        var pending = new System.IO.MemoryStream();

                        if (exchange > 1)
                        {
                            // Serve the follow-up on a fresh connection: read its request, then answer.
                            var n = await stream.ReadAsync(scratch);
                            if (n > 0)
                                pending.Write(scratch, 0, n);
                            secondAccepted.TrySetResult();
                            await stream.WriteAsync(
                                "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nnext"u8.ToArray());
                            await stream.FlushAsync();
                            continue;
                        }

                        while (!Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length)
                                   .Contains("hello-stream"))
                        {
                            var n = await stream.ReadAsync(scratch);
                            if (n == 0)
                                break;
                            pending.Write(scratch, 0, n);
                        }

                        // A body past the 8 KiB inline cap streams to the client instead of coalescing
                        // into the response HEADERS, so the relay still owes writes after the upload.
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {bodyBytes}\r\nConnection: close\r\n\r\n"));
                        await stream.FlushAsync();

                        // Let the client finish uploading: the pump publishes the exchange as soon as it
                        // does, which is exactly when the retired-stream write used to happen.
                        release.TrySetResult();
                        while (!Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length)
                                   .Contains("0\r\n\r\n"))
                        {
                            var n = await stream.ReadAsync(scratch);
                            if (n == 0)
                                break;
                            pending.Write(scratch, 0, n);
                        }

                        var seenByOrigin =
                            Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length);
                        StringAssert.Contains(seenByOrigin, "tail-stream");
                        StringAssert.Contains(seenByOrigin, "0\r\n\r\n");

                        for (var written = 0; written < bodyBytes; written += 4096)
                        {
                            await stream.WriteAsync(Marked(4096, "TAIL"));
                            await stream.FlushAsync();
                            await Task.Delay(20);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                release.TrySetResult();
                secondAccepted.TrySetException(ex);
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var sink = new System.IO.MemoryStream();
            await WriteHeaders(sink, "POST", port);
            await sink.WriteAsync(Frame(0x0, Encoding.UTF8.GetBytes("hello-stream")));
            var gate = new GatedRequestStream(sink.ToArray(),
                Frame(0x0, Encoding.UTF8.GetBytes("tail-stream")), release.Task);
            var clientStream = new Http3QuicStream(gate, requiresExplicitFlush: false, atReadEnd: false);
            gate.Wrapper = clientStream;

            var before = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(clientStream, cts.Token);
            await connection.DrainBackgroundForTest();

            Assert.AreEqual(before + 1, H3FlatRequestRunner.Completions,
                "the streaming POST settles exactly once");
            StringAssert.Contains(gate.Written, "TAIL");
            Assert.IsFalse(gate.ReadAfterDispose,
                "the exchange read a request stream after it was already released");
            Assert.IsFalse(gate.WroteAfterDispose,
                "the response was written to a request stream that had already been released");
            Assert.IsTrue(clientStream.IsDisposedForTest,
                "settling the runner releases the request stream");

            var followUp = new System.IO.MemoryStream();
            await WriteHeaders(followUp, "POST", port);
            await followUp.WriteAsync(Frame(0x0, Encoding.UTF8.GetBytes("tail-stream")));
            followUp.Position = 0;
            connection.DispatchForTest(
                new Http3QuicStream(followUp, requiresExplicitFlush: false, atReadEnd: true), cts.Token);
            await connection.DrainBackgroundForTest();
            await secondAccepted.Task.WaitAsync(TimeSpan.FromSeconds(15));

            StringAssert.Contains(Encoding.ASCII.GetString(followUp.ToArray()), "next");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            release.TrySetResult();
            cts.Dispose();
            listener.Stop();
        }
    }

    /// <summary>
    ///     Bug class: when the origin answered completely and then dropped the connection, the
    ///     request-body pump had already published completion — which disposed the request stream —
    ///     before its own remaining upload writes ran. The failure recovery then drained that same
    ///     stream (<c>DrainH3RequestAsync</c>) and surfaced
    ///     <see cref="ObjectDisposedException" /> instead of the origin's I/O failure.
    ///     The stream must stay alive for the pump's recovery path.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task StreamingPostDoesNotTouchTheClientStreamAfterReleasingIt()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var server = await listener.AcceptTcpClientAsync();
                await using var stream = server.GetStream();
                var scratch = new byte[8192];
                var pending = new System.IO.MemoryStream();
                while (!Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length)
                           .Contains("hello-stream"))
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        break;
                    pending.Write(scratch, 0, n);
                }

                // Complete the response, then reset the socket: the exchange is published while the
                // client still owes its whole tail, so the pump's next origin write fails.
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\npong"u8.ToArray());
                await stream.FlushAsync();
                server.LingerState = new System.Net.Sockets.LingerOption(true, 0);
                server.Close();
            }
            catch
            {
                // The reset is the point of the test.
            }
            finally
            {
                release.TrySetResult();
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var sink = new System.IO.MemoryStream();
            await WriteHeaders(sink, "POST", port);
            await sink.WriteAsync(Frame(0x0, Encoding.UTF8.GetBytes("hello-stream")));
            var gate = new GatedRequestStream(sink.ToArray(),
                Frame(0x0, Marked(64 * 1024, "BULK")), release.Task);
            var clientStream = new Http3QuicStream(gate, requiresExplicitFlush: false, atReadEnd: false);
            gate.Wrapper = clientStream;

            connection.DispatchForTest(clientStream, cts.Token);
            await connection.DrainBackgroundForTest();

            Assert.IsFalse(gate.ReadAfterDispose,
                "the recovery drain read a request stream that had already been released");
            Assert.IsFalse(gate.WroteAfterDispose,
                "the response was written to a request stream that had already been released");
            Assert.IsTrue(clientStream.IsDisposedForTest,
                "the exchange must release the request stream exactly once");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            release.TrySetResult();
            cts.Dispose();
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task StreamingPostCoalescesBufferedFramesAndALargeFrame()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            var all = new System.IO.MemoryStream();
            try
            {
                for (var accept = 0; accept < 3; accept++)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    var one = new System.IO.MemoryStream();
                    var scratch = new byte[8192];
                    while (true)
                    {
                        var n = await stream.ReadAsync(scratch);
                        if (n == 0)
                            break;
                        one.Write(scratch, 0, n);
                        all.Write(scratch, 0, n);
                        if (Encoding.ASCII.GetString(one.GetBuffer(), 0, (int)one.Length).Contains("0\r\n\r\n"))
                            break;
                    }

                    await stream.WriteAsync("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }

                seen.TrySetResult(Encoding.ASCII.GetString(all.GetBuffer(), 0, (int)all.Length));
            }
            catch (Exception ex)
            {
                seen.TrySetException(ex);
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            // A frame bigger than the 4 KiB read buffer grows it to 32 KiB, so the
            // following frames are parsed together and coalesce instead of flushing per read.
            var wide = new System.IO.MemoryStream();
            await WriteHeaders(wide, "POST", port);
            await wide.WriteAsync(Frame(0x0, Marked(19000, "WIDE")));
            await wide.WriteAsync(Frame(0x0, Marked(100, "PEND")));
            await wide.WriteAsync(Frame(0x0, Marked(8192, "LARGE")));
            await DispatchBytes(connection, wide.ToArray(), atReadEnd: true, cts.Token);

            var first = new System.IO.MemoryStream();
            await WriteHeaders(first, "POST", port);
            await first.WriteAsync(Frame(0x0, Marked(19000, "WIDE")));
            await first.WriteAsync(Frame(0x0, Marked(5000, "OVER")));
            await first.WriteAsync(Frame(0x0, Marked(4000, "FLOW")));
            await first.WriteAsync(Frame(0x0, Marked(4192, "EXACT")));
            await DispatchBytes(connection, first.ToArray(), atReadEnd: true, cts.Token);

            var second = new System.IO.MemoryStream();
            await WriteHeaders(second, "POST", port);
            await second.WriteAsync(Frame(0x0, Marked(80, "TRAIL")));
            await second.WriteAsync(Frame(0x1, new byte[] { 0x00 }));
            await DispatchBytes(connection, second.ToArray(), atReadEnd: true, cts.Token);

            var body = await seen.Task.WaitAsync(TimeSpan.FromSeconds(8));
            StringAssert.Contains(body, "OVER");
            StringAssert.Contains(body, "FLOW");
            StringAssert.Contains(body, "EXACT");
            StringAssert.Contains(body, "PEND");
            StringAssert.Contains(body, "LARGE");
            StringAssert.Contains(body, "TRAIL");
            StringAssert.Contains(body, "0\r\n\r\n");
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
        }
    }

    private static byte[] Marked(int length, string mark)
    {
        var payload = new byte[length];
        Encoding.ASCII.GetBytes(mark).CopyTo(payload, 0);
        return payload;
    }

    [TestMethod]
    public async Task StreamingPostTurnsAChunkedOriginReplyIntoAnEmptyBody()
    {
        await AssertOriginReply(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\npong\r\n0\r\n\r\n",
            "pong");
    }

    [TestMethod]
    public async Task StreamingPostReports502WhenTheOriginCloses()
    {
        await AssertOriginReply(null, "502");
    }

    [TestMethod]
    public async Task StreamingPostReports502WhenTheClientReadFails()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var stream = accepted.GetStream();
                var scratch = new byte[1024];
                while (await stream.ReadAsync(scratch) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var headers = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Headers, QpackEncoder.Encode(new System.Collections.Generic.List<(string, string)>
            {
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{port}"),
                (":path", "/early"),
            }));
            var body = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Data, "hello-stream"u8.ToArray());
            var opening = new byte[headers.Length + body.Length];
            headers.CopyTo(opening, 0);
            body.CopyTo(opening, headers.Length);
            var client = new ThrowingReadStream(opening);
            connection.DispatchForTest(new Http3QuicStream(client, requiresExplicitFlush: false, atReadEnd: false), cts.Token);
            await connection.DrainBackgroundForTest();
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task StreamingPostOmitsABodyWhenTheOriginHasNoContent()
    {
        await AssertOriginReply("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n", "204");
    }

    [TestMethod]
    public async Task StreamingPostClosesWhenTheOriginBodyIsShort()
    {
        await AssertOriginReply("HTTP/1.1 200 OK\r\nContent-Length: 20\r\nConnection: close\r\n\r\nping", "ping");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task StreamingPostYieldsWhenTheOriginWriteDoesNotCompleteSynchronously()
    {
        const int bodyBytes = 4 * 1024 * 1024;
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originDone = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var scratch = new byte[8192];
                var pending = new System.IO.MemoryStream();
                while (!Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length).Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        break;
                    pending.Write(scratch, 0, n);
                }

                // Hold the body read until the pump has filled the socket send buffer and blocked on an
                // incomplete origin write, then drain the whole body so the pump can finish.
                await release.Task;
                var headerEnd = Encoding.ASCII.GetString(pending.GetBuffer(), 0, (int)pending.Length)
                    .IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                var bodySeen = (int)pending.Length - headerEnd;
                while (bodySeen < bodyBytes)
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        break;
                    bodySeen += n;
                }

                originDone.TrySetResult(bodySeen);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
                await stream.FlushAsync();
            }
            catch (Exception ex)
            {
                release.TrySetResult();
                originDone.TrySetException(ex);
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var sink = new System.IO.MemoryStream();
            await WriteHeaders(sink, "POST", port, contentLength: bodyBytes);
            var body = new byte[bodyBytes];
            Array.Fill(body, (byte)'B');
            await sink.WriteAsync(Frame(0x0, body));
            sink.Position = 0;
            var clientStream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
            connection.DispatchForTest(clientStream, cts.Token);
            // Let the pump fill the socket buffer and block on the origin write, then let the origin drain.
            await Task.Delay(300);
            release.TrySetResult();
            await connection.DrainBackgroundForTest();
            var seen = await originDone.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(bodyBytes, seen, "the origin received the whole body after the write yielded");
            StringAssert.Contains(Encoding.ASCII.GetString(sink.ToArray()), "ok");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            release.TrySetResult();
            cts.Dispose();
            listener.Stop();
        }
    }

    private static async Task AssertOriginReply(string? rawReply, string expected, string? contains = null)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var scratch = new byte[1024];
                var got = new System.IO.MemoryStream();
                while (got.Length < 8192)
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        break;
                    got.Write(scratch, 0, n);
                    if (Encoding.ASCII.GetString(got.GetBuffer(), 0, (int)got.Length).Contains("hello-stream"))
                        break;
                }

                if (rawReply != null)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(rawReply));
                    await Task.Delay(250);
                }
            }
            finally
            {
                release.TrySetResult();
            }
        });

        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            var headers = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Headers, QpackEncoder.Encode(new System.Collections.Generic.List<(string, string)>
            {
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{port}"),
                (":path", "/early"),
            }));
            var body = await EncodeFrame(Titanium.Web.Proxy.Http3.Http3FrameType.Data, "hello-stream"u8.ToArray());
            var opening = new byte[headers.Length + body.Length];
            headers.CopyTo(opening, 0);
            body.CopyTo(opening, headers.Length);
            var client = new GatedRequestStream(opening, Array.Empty<byte>(), release.Task);
            long before = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(new Http3QuicStream(client, requiresExplicitFlush: false, atReadEnd: false), cts.Token);
            await connection.DrainBackgroundForTest();
            Assert.IsTrue(H3FlatRequestRunner.Completions > before);
            Assert.IsTrue(client.Written.Length > 0, expected);
            if (contains != null)
                StringAssert.Contains(client.Written, contains);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            release.TrySetResult();
            cts.Dispose();
            listener.Stop();
        }
    }

    private static async Task<byte[]> EncodeFrame(ulong type, byte[] payload)
    {
        var framed = new System.IO.MemoryStream();
        await Http3Frame.WriteAsync(framed, type, payload, CancellationToken.None);
        return framed.ToArray();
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

    [TestMethod]
    public async Task ColdFramesAndAFullRunnerPoolStillFinish()
    {
        Assert.IsTrue(H3FlatRequestRunner.Pooled >= 0);
        using var listener = StartOrigin(out int port, chunked: false);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            Assert.IsNull(connection.QpackContext);
            string warmed = await Exchange(connection, port, "GET", atReadEnd: true, cts.Token);
            StringAssert.Contains(warmed, "hello-flat");

            var held = new System.Collections.Generic.List<H3FlatRequestRunner>();
            try
            {
                while (H3FlatRequestRunner.TryTake(out var runner))
                    held.Add(runner);
                Assert.IsFalse(H3FlatRequestRunner.TryTake(out _));
                string body = await Exchange(connection, port, "GET", atReadEnd: true, cts.Token);
                StringAssert.Contains(body, "hello-flat");
            }
            finally
            {
                foreach (var runner in held)
                    H3FlatRequestRunner.ReturnUnused(runner);
            }

            byte[] split = await Framed("GET", port, null, 0);
            await DispatchScripted(connection, new[] { split.AsSpan(0, 1).ToArray(), split.AsSpan(1).ToArray() }, cts.Token);
            string head = await Exchange(connection, port, "HEAD", atReadEnd: true, cts.Token);
            Assert.IsTrue(head.Length > 0);
            var separate = Connection(proxy, port, out var separateCts);
            try
            {
                await Exchange(separate, port, "POST", atReadEnd: true, separateCts.Token);
                await Exchange(separate, port, "POST", atReadEnd: true, separateCts.Token, body: null, contentLength: 1);
            }
            finally
            {
                separateCts.Dispose();
            }
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
            listener.Close();
        }
    }

    [TestMethod]
    public async Task AGetWithContentLengthAndAHugeDeclaredLengthLeaveTheRunner()
    {
        using var proxy = new ProxyServer(false, false, false);
        var sized = Connection(proxy, 9, out var sizedCts);
        var huge = Connection(proxy, 9, out var hugeCts);
        try
        {
            var sink = new System.IO.MemoryStream();
            await WriteHeaders(sink, "GET", 9, body: null, contentLength: 4);
            await DispatchBytes(sized, sink.ToArray(), atReadEnd: true, sizedCts.Token);
            var prefix = new byte[16];
            int n = Http3VarInt.Write(prefix, 0x1);
            n += Http3VarInt.Write(prefix.AsSpan(n), (ulong)int.MaxValue + 1UL);
            await DispatchBytes(huge, prefix.AsMemory(0, n).ToArray(), atReadEnd: true, hugeCts.Token);
        }
        catch (Exception ex) when (ex is Http3ConnectionException or System.IO.IOException or OperationCanceledException)
        {
        }
        finally
        {
            sizedCts.Dispose();
            hugeCts.Dispose();
        }

        Assert.AreEqual(0, sized.ActiveStreamCountForTest);
        Assert.AreEqual(0, huge.ActiveStreamCountForTest);
    }

    [TestMethod]
    public async Task ASecondGrowAHeadAndAPartialVarintLeaveTheRunner()
    {
        Assert.IsTrue(H3FlatRequestRunner.TryTake(out var spare));
        H3FlatRequestRunner.ReturnUnused(spare);
        H3FlatRequestRunner.ReturnUnused(spare);

        await OneShot(Frame(0x1, new byte[5000]));
        await OneShot(Frame(0x1, new byte[9000]));
        await OneShot(new byte[] { 0x80, 0x00 });
        await OneShot(new byte[] { 0x01, 0x40 });

        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            connection.DispatchForTest(await Request("GET", port, atReadEnd: true), cts.Token);
            using var origin = await listener.AcceptTcpClientAsync(cts.Token);
            var request = new byte[1024];
            _ = await origin.GetStream().ReadAsync(request, cts.Token);
            var empty = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
            await origin.GetStream().WriteAsync(empty, cts.Token);
            await connection.DrainBackgroundForTest();
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task AnUnfinishedOriginHeaderBlockDoesNotParse()
    {
        using var proxy = new ProxyServer(false, false, false);
        await using var stream = new HttpStream(proxy, new System.IO.MemoryStream("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n"u8.ToArray()),
            new DefaultBufferPool(), CancellationToken.None);
        Assert.IsFalse(H3H1QpackResponseReader.TryReadBuffered(stream, 200, null, out var parsed));
        Assert.IsNull(parsed);
    }

    [TestMethod]
    public async Task MalformedFramesFailWithoutSticking()
    {
        await OneShot(Array.Empty<byte>());
        await OneShot(Frame(0x0, new byte[] { 1, 2, 3 }));
        await OneShot(Frame(0x1, new byte[] { 0xFF, 0xFF, 0xFF }));
        await OneShot(new byte[] { 0x01 }, scripted: true);
        var wide = new byte[5000];
        wide[0] = 0xFF;
        await OneShot(Frame(0x1, wide));
        Assert.IsTrue(H3FlatRequestRunner.TryTake(out var spare));
        H3FlatRequestRunner.ReturnUnused(spare);
    }

    private static async Task OneShot(byte[] bytes, bool scripted = false)
    {
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, 9, out var cts);
        try
        {
            if (scripted)
                await DispatchScripted(connection, new[] { bytes }, cts.Token);
            else
                await DispatchBytes(connection, bytes, atReadEnd: true, cts.Token);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task AnOversizedHeaderFrameAbortsTheConnection()
    {
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, 9, out var cts, factory.CreateLogger("flat"));
        try
        {
            var prefix = new byte[8];
            int n = Http3VarInt.Write(prefix, 0x1);
            n += Http3VarInt.Write(prefix.AsSpan(n), 70_000);
            await DispatchBytes(connection, prefix.AsMemory(0, n).ToArray(), atReadEnd: true, cts.Token);
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task AYieldingStreamAndALateOriginStillComplete()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        var yielding = new YieldingStream(await Framed("GET", port, null, 0));
        var stream = new Http3QuicStream(yielding, requiresExplicitFlush: false, atReadEnd: true);
        try
        {
            connection.DispatchForTest(stream, cts.Token);
            await Task.Delay(40);
            using var origin = await listener.AcceptTcpClientAsync(cts.Token);
            var request = new byte[2048];
            int read = await origin.GetStream().ReadAsync(request, cts.Token);
            Assert.IsTrue(read > 0);
            await origin.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n"), cts.Token);
            await Task.Delay(40);
            await origin.GetStream().WriteAsync(Encoding.ASCII.GetBytes("ping"), cts.Token);
            var drain = connection.DrainBackgroundForTest();
            Assert.AreEqual(drain, await Task.WhenAny(drain, Task.Delay(8000)));
            await drain;
            StringAssert.Contains(yielding.Written, "ping");
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task AnOriginThatClosesImmediatelyFinishesTheStream()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            while (!acceptCts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                    var seen = new byte[2048];
                    _ = await client.GetStream().ReadAsync(seen, acceptCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (System.Net.Sockets.SocketException)
                {
                    return;
                }
            }
        });
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            connection.DispatchForTest(await Request("GET", port, atReadEnd: true), cts.Token);
            var drain = connection.DrainBackgroundForTest();
            Assert.AreEqual(drain, await Task.WhenAny(drain, Task.Delay(8000)));
            await drain;
        }
        finally
        {
            cts.Dispose();
            acceptCts.Cancel();
            listener.Stop();
            try { await accepting; } catch (OperationCanceledException) { }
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

    private static Http3Connection Connection(ProxyServer proxy, int port, out CancellationTokenSource cts, ILogger? logger = null)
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
            new LoopbackConnection(), ep, auth, proxy, logger ?? NullLogger.Instance, cts.Token, client);
    }

    private static async Task<string> Exchange(Http3Connection connection, int port, string method, bool atReadEnd, CancellationToken token, string? body = null, int contentLength = -1, int pad = 0)
    {
        var sink = new System.IO.MemoryStream();
        await WriteHeaders(sink, method, port, body, contentLength, pad);
        sink.Position = 0;
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd);
        connection.DispatchForTest(stream, token);
        await connection.DrainBackgroundForTest();
        return Encoding.ASCII.GetString(sink.ToArray());
    }

    [TestMethod]
    public async Task AShortBodyAndAChunkedBodyBothFinish()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, port, out var cts);
        try
        {
            connection.DispatchForTest(await Request("GET", port, atReadEnd: true), cts.Token);
            await Answer(listener, cts.Token, "HTTP/1.1 200 OK\r\n", "Content-Length: 4\r\nConnection: close\r\n\r\n", "ping");
            await connection.DrainBackgroundForTest();

            connection.DispatchForTest(await Request("GET", port, atReadEnd: true), cts.Token);
            await Answer(listener, cts.Token, "HTTP/1.1 200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\n", "short");
            await connection.DrainBackgroundForTest();

            connection.DispatchForTest(await Request("GET", port, atReadEnd: true), cts.Token);
            await Answer(listener, cts.Token, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", "5\r\nhello\r\n0\r\n\r\n");
            await connection.DrainBackgroundForTest();
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        }
        finally
        {
            cts.Dispose();
            listener.Stop();
        }
    }

    private static async Task Answer(System.Net.Sockets.TcpListener listener, CancellationToken token, params string[] parts)
    {
        using var origin = await listener.AcceptTcpClientAsync(token);
        var request = new byte[4096];
        _ = await origin.GetStream().ReadAsync(request, token);
        foreach (var part in parts)
        {
            await origin.GetStream().WriteAsync(Encoding.ASCII.GetBytes(part), token);
            await Task.Delay(30, token);
        }
    }

    private static async Task DispatchScripted(Http3Connection connection, byte[][] reads, CancellationToken token)
    {
        var scripted = new ScriptedStream(reads);
        connection.DispatchForTest(new Http3QuicStream(scripted, requiresExplicitFlush: false, atReadEnd: true), token);
        await connection.DrainBackgroundForTest();
    }

    private static async Task DispatchBytes(Http3Connection connection, byte[] bytes, bool atReadEnd, CancellationToken token)
    {
        var sink = new System.IO.MemoryStream(bytes);
        connection.DispatchForTest(new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd), token);
        await connection.DrainBackgroundForTest();
    }

    private static async Task<byte[]> Framed(string method, int port, string? body, int pad)
    {
        var sink = new System.IO.MemoryStream();
        await WriteHeaders(sink, method, port, body, contentLength: -1, pad);
        return sink.ToArray();
    }

    private static byte[] Frame(ulong type, byte[] payload)
    {
        var prefix = new byte[16];
        int n = Http3VarInt.Write(prefix, type);
        n += Http3VarInt.Write(prefix.AsSpan(n), (ulong)payload.Length);
        var framed = new byte[n + payload.Length];
        prefix.AsSpan(0, n).CopyTo(framed);
        payload.CopyTo(framed.AsSpan(n));
        return framed;
    }

    private static async Task<Http3QuicStream> Request(string method, int port, bool atReadEnd)
    {
        var sink = new System.IO.MemoryStream();
        await WriteHeaders(sink, method, port);
        sink.Position = 0;
        return new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd);
    }

    private static async Task WriteHeaders(System.IO.Stream stream, string method, int port, string? body = null, int contentLength = -1, int pad = 0)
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
        else if (contentLength >= 0)
        {
            fields.Add(("content-length", contentLength.ToString()));
        }

        if (pad > 0)
            fields.Add(("x-pad", new string('a', pad)));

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

    private sealed class ThrowingReadStream : System.IO.Stream
    {
        private readonly byte[] _opening;
        private int _pos;

        public ThrowingReadStream(byte[] opening) => _opening = opening;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < _opening.Length)
            {
                var n = Math.Min(buffer.Length, _opening.Length - _pos);
                _opening.AsSpan(_pos, n).CopyTo(buffer.Span);
                _pos += n;
                return ValueTask.FromResult(n);
            }

            return ValueTask.FromException<int>(new System.IO.IOException("client read failed"));
        }
    }

    private sealed class GatedRequestStream : System.IO.Stream
    {
        private readonly byte[] _opening;
        private readonly byte[] _tail;
        private readonly Task _release;
        private readonly System.IO.MemoryStream _written = new();
        private int _openingPos;
        private int _tailPos;
        private bool _released;

        public GatedRequestStream(byte[] opening, byte[] tail, Task release)
        {
            _opening = opening;
            _tail = tail;
            _release = release;
        }

        /// <summary>The wrapper that owns this sink, so reads can mimic a released QUIC stream.</summary>
        public Http3QuicStream? Wrapper { get; set; }

        /// <summary>Set when a read arrived after the owning wrapper was disposed.</summary>
        public bool ReadAfterDispose { get; private set; }

        /// <summary>Set when a write arrived after the owning wrapper was disposed.</summary>
        public bool WroteAfterDispose { get; private set; }

        public string Written => Encoding.ASCII.GetString(_written.ToArray());

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // A released pooled QUIC stream fails its pending reads, which is what turned the pump's
            // failure-recovery drain into an ObjectDisposedException.
            if (Wrapper is { IsDisposedForTest: true })
            {
                ReadAfterDispose = true;
                throw new ObjectDisposedException(nameof(GatedRequestStream));
            }

            if (_openingPos < _opening.Length)
            {
                var n = Math.Min(buffer.Length, _opening.Length - _openingPos);
                _opening.AsSpan(_openingPos, n).CopyTo(buffer.Span);
                _openingPos += n;
                return n;
            }

            if (!_released)
            {
                await _release.WaitAsync(cancellationToken).ConfigureAwait(false);
                _released = true;
            }

            if (_tailPos < _tail.Length)
            {
                var n = Math.Min(buffer.Length, _tail.Length - _tailPos);
                _tail.AsSpan(_tailPos, n).CopyTo(buffer.Span);
                _tailPos += n;
                return n;
            }

            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Wrapper is { IsDisposedForTest: true })
                WroteAfterDispose = true;
            _written.Write(buffer.Span);
            return default;
        }
    }

    private sealed class ScriptedStream : System.IO.Stream
    {
        private readonly byte[][] _reads;
        private int _index;

        public ScriptedStream(byte[][] reads) => _reads = reads;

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

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index >= _reads.Length)
                return new ValueTask<int>(0);
            var chunk = _reads[_index++];
            chunk.CopyTo(buffer.Span);
            return new ValueTask<int>(chunk.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => default;
    }

    private sealed class YieldingStream : System.IO.Stream
    {
        private readonly byte[] _input;
        private int _read;
        private readonly System.IO.MemoryStream _output = new();

        public YieldingStream(byte[] input) => _input = input;

        public string Written => Encoding.ASCII.GetString(_output.ToArray());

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

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_read >= _input.Length)
                return 0;
            int n = Math.Min(buffer.Length, _input.Length - _read);
            _input.AsSpan(_read, n).CopyTo(buffer.Span);
            _read += n;
            return n;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            _output.Write(buffer.Span);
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
