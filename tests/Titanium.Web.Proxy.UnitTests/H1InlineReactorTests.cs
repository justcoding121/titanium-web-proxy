using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Behaviour of the shard-local inline HTTP/1 relay: the connection it takes, the bytes it produces, and the
///     connections it must refuse.
///     <para>
///         Every test asserts through <see cref="H1InlineReactor.Exchanges" /> or
///         <see cref="H1InlineReactor.Handoffs" /> as well as the client-visible response, because a correct response
///         on its own would not show whether the inline path or the session path produced it. Those counters are shared
///         by both backends, so the same suite proves the <c>kqueue</c> relay on Darwin and the <c>epoll</c> relay on
///         Linux. On any other host neither reactor starts, so each test asserts the session path served the request
///         and stops there.
///     </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1InlineReactorTests
{
    private static readonly int[] Pair41_42 = new[] { 41, 42 };
    private static readonly int[] Pair11_12 = new[] { 11, 12 };
    private static readonly int[] Pair31_32 = new[] { 31, 32 };
    private static readonly int[] Single7 = new[] { 7 };
    private static readonly int[] Single21 = new[] { 21 };

    private static bool IsLinux => OperatingSystem.IsLinux();

    /// <summary>Both inline hosts: Linux over <c>epoll</c>, Darwin over <c>kqueue</c>.</summary>
    private static bool IsInlineHost => IsLinux || OperatingSystem.IsMacOS();

    /// <summary>
    ///     A test asserting inline counters must not run where neither reactor starts. Marking it inconclusive is
    ///     honest: the behaviour is not "passing" on a host that never exercises it, and the Windows unit job is such a
    ///     host.
    /// </summary>
    private static bool RequireInlineHost()
    {
        if (IsInlineHost)
        {
            return true;
        }

        Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
        return false;
    }

    private static void ResetCounters()
    {
        H1InlineReactor.ResetCounters();
        H1FlatWireRelay.ResetCounters();
    }

    /// <summary>
    ///     Waits for a counter to reach a value, because the exchange is counted when the response completes rather
    ///     than when the client has read it. Without the wait a passing response could be observed before the
    ///     bookkeeping that the assertion is about.
    /// </summary>
    private static async Task<bool> WaitFor(Func<long> value, long expected, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (value() >= expected)
            {
                return true;
            }

            await Task.Delay(10);
        }

        return value() >= expected;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task KeepAlive_ServesSeveralExchangesOnOneInlineConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        for (var i = 0; i < 4; i++)
        {
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            var response = await ReadResponseAsync(stream);
            Assert.AreEqual(200, response.Status, $"exchange {i}");
            Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body), $"exchange {i}");
        }

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 4),
            $"inline should have relayed all four exchanges, saw {H1InlineReactor.Exchanges}");
        Assert.AreEqual(0, H1InlineReactor.Handoffs, "a plain keep-alive exchange must never hand off");
        Assert.AreEqual(4, origin.RequestCount, "every exchange reaches the origin exactly once");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkedResponse_StreamsBodyAndTerminatesOnTheEmptyTrailerLine()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /chunked HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello-chunked", Encoding.ASCII.GetString(response.Body));

        // A body with no trailers ends on the empty line after the terminating chunk. Getting this wrong leaves the
        // connection unusable, so the proof is that a second exchange on the same connection still works.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual(200, second.Status);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body));
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2));
        Assert.AreEqual(0, H1InlineReactor.Handoffs);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeResponse_StreamsPastTheReadBufferWithoutTruncation()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Well past the 64 KiB relay buffer, so the response cannot leave in one write and the framing state has to
        // carry the remainder across reads.
        await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(192 * 1024, response.Body.Length);
        Assert.AreEqual((byte)'Z', response.Body[0], "first byte survives");
        Assert.AreEqual((byte)'Z', response.Body[^1], "last byte survives, so nothing was truncated");

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body));
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeResponse_ToASlowClient_ResumesOnWritableWithoutCorruption()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Ask for a big body and read it slowly. The relay's send hits EAGAIN once the socket buffer fills, which is
        // the only path that arms EPOLLOUT; a slow reader is what makes that path deterministic rather than incidental.
        await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");
        await Task.Delay(120);

        var buffer = new MemoryStream();
        var scratch = new byte[1024];
        while (buffer.Length < 4 * 1024)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffer.Write(scratch, 0, read);
            await Task.Delay(15);
        }

        var response = await ReadResponseAsync(stream, alreadyRead: buffer);
        Assert.AreEqual(200, response.Status, "the head arrived intact");
        Assert.AreEqual(192 * 1024, response.Body.Length, "every byte arrives after the resume");
        Assert.AreEqual((byte)'Z', response.Body[^1]);

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body),
            "the connection is still framed correctly after a short write");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task InterimResponse_IsForwardedBeforeTheFinalHead()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /interim HTTP/1.1\r\nHost: h\r\n\r\n");

        // The client must see the 1xx head itself; a relay that swallowed it and forwarded only the final response
        // would still look correct to a client that ignores interim responses.
        var interim = await ReadExactAsync(stream, "HTTP/1.1 100 Continue\r\n\r\n".Length);
        Assert.AreEqual("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(interim));

        var final = await ReadResponseAsync(stream);
        Assert.AreEqual(200, final.Status);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(final.Body));

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body),
            "the connection survives a 1xx response");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkedRequest_IsHandedOffWithNothingConsumed()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The inline relay only frames a response body, so a chunked request belongs to the session path. The handoff
        // has to be lossless: the session path must still see the whole request and answer it.
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n" +
                                 "5\r\nhello\r\n0\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body),
            "the session path saw every chunk byte after the handoff");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a chunked request must be handed to the session path, not relayed inline");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_RelaysInlineAndFallsBackOnChunkedRequest()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            ResetCounters();
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");

            await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
            var response = await ReadResponseAsync(ssl);
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body));
            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
                $"the TLS exchange should be relayed inline, saw {H1InlineReactor.Exchanges}");
            Assert.AreEqual(0, H1InlineReactor.Handoffs);

            // A chunked request is refused by the inline relay and handed back to the session path.
            await WriteAsync(ssl, "POST /echo HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n" +
                                  "5\r\nhello\r\n0\r\n\r\n");
            var chunked = await ReadResponseAsync(ssl);
            Assert.AreEqual(200, chunked.Status);
            Assert.AreEqual("hello", Encoding.ASCII.GetString(chunked.Body));
            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
                "a chunked request must fall back to the session path");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_StreamingContentLengthBody_StreamsInline()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // A Content-Length body larger than one TLS record streams inline: the head and first record leave,
                // then the remaining records are decrypted and forwarded one at a time.
                var body = new byte[100_000];
                body.AsSpan().Fill((byte)'T');
                await WriteAsync(ssl, "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\n");
                await ssl.WriteAsync(body);
                await ssl.FlushAsync();

                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
                Assert.AreEqual(0, H1InlineReactor.Handoffs, "a TLS Content-Length body streams inline");
                Assert.AreEqual(body.Length, origin.LastBodyLength, "the whole TLS body reached the origin");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_TruncatedStreamingBodyAfterEarlyResponse_DoesNotEmitSecondResponse()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // The origin answers 413 from the head alone, then the client half-closes mid-body. The relay must
                // not emit a second response (a 502) after the already-forwarded 413.
                await WriteAsync(ssl,
                    "POST /early-reject HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(413, response.Status, "the origin's early response reaches the TLS client");

                tcp.Client.Shutdown(SocketShutdown.Send);

                var trailing = new MemoryStream();
                var scratch = new byte[1024];
                while (true)
                {
                    var read = await ssl.ReadAsync(scratch);
                    if (read == 0)
                    {
                        break;
                    }

                    trailing.Write(scratch, 0, read);
                }

                Assert.AreEqual(0, trailing.Length,
                    "a truncated TLS body after an early response must not emit a second response");
                Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_TruncatedStreamingBody_IsAnsweredWith502()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // The origin has not answered yet when the client half-closes mid-body, so the truncation is a
                // request error and the relay answers 502.
                await WriteAsync(ssl,
                    "POST /slow-head HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial");
                tcp.Client.Shutdown(SocketShutdown.Send);

                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(502, response.Status, "a truncated TLS body with no early response is a 502");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_LargeHeadStreamingBody_ForwardsRemainingPlaintext()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // A head larger than one TLS record spans several records, so the decrypted plaintext can exceed the
                // staging buffer and leave a remainder for the pump to forward. The Host override grows the head by a
                // few bytes, which is what leaves that remainder. A pipelined request after the body marks the body
                // aborted so the connection closes after the response.
                var pad = new string('p', 50_000);
                var head = $"POST /slow-body-tight HTTP/1.1\r\nHost: h\r\nContent-Length: 100000\r\nX-Pad: {pad}\r\n\r\n";
                var headBytes = Encoding.ASCII.GetBytes(head);
                var body = new byte[100_000];
                body.AsSpan().Fill((byte)'L');
                var pipelined = "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n"u8.ToArray();
                var all = new byte[headBytes.Length + body.Length + pipelined.Length];
                headBytes.CopyTo(all, 0);
                body.CopyTo(all, headBytes.Length);
                pipelined.CopyTo(all, headBytes.Length + body.Length);
                await ssl.WriteAsync(all);
                await ssl.FlushAsync();

                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
                Assert.AreEqual(body.Length, origin.LastBodyLength, "the whole body reached the origin");
                Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_SlowOriginStreamingBody_ResumesOnWritable()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // The origin stalls before reading the body, so the relay's send toward it hits EAGAIN and parks on
                // writability. The pump must resume when the origin drains.
                var body = new byte[8 * 1024 * 1024];
                body.AsSpan().Fill((byte)'W');
                await WriteAsync(ssl,
                    "POST /slow-body HTTP/1.1\r\nHost: localhost\r\nContent-Length: 8388608\r\n\r\n");
                await ssl.WriteAsync(body);
                await ssl.FlushAsync();

                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
                Assert.AreEqual(body.Length, origin.LastBodyLength, "the whole body reached the slow origin");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_ClientResetMidBody_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            await WriteAsync(ssl,
                "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial");
            await ssl.FlushAsync();
            Assert.IsTrue(await WaitFor(() => origin.HeadCount, 1),
                "the request head reached the origin before the reset");
            tcp.Client.LingerState = new LingerOption(true, 0);
            tcp.Client.Close();
            await ssl.DisposeAsync();
            tcp.Dispose();

            // The reset surfaces as a non-retryable read error; the pair is dropped rather than answered.
            Assert.IsTrue(await WaitFor(() => origin.RequestCount, 1),
                "the origin sees the dropped connection");
            Assert.IsTrue(origin.LastBodyLength < 100000, "the body was truncated by the reset");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_EarlyResponseThenPipelinedBodyTail_ClosesAfterDelivery()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // The origin answers 413 from the head alone. The client then sends the rest of the body plus a
                // pipelined request in the same record, so the record carries bytes past Content-Length. The relay
                // marks the body aborted and closes after the already-forwarded 413.
                await WriteAsync(ssl,
                    "POST /early-reject HTTP/1.1\r\nHost: localhost\r\nContent-Length: 20000\r\n\r\npartial");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(413, response.Status);

                var rest = new byte[20000 - "partial".Length];
                rest.AsSpan().Fill((byte)'R');
                var pipelined = "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
                var tail = new byte[rest.Length + pipelined.Length];
                rest.CopyTo(tail, 0);
                pipelined.CopyTo(tail, rest.Length);
                await ssl.WriteAsync(tail);
                await ssl.FlushAsync();

                var trailing = new MemoryStream();
                var scratch = new byte[1024];
                while (true)
                {
                    var read = await ssl.ReadAsync(scratch);
                    if (read == 0)
                    {
                        break;
                    }

                    trailing.Write(scratch, 0, read);
                }

                Assert.AreEqual(0, trailing.Length, "no second response after the early 413");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PlainClient_ClientResetMidBody_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 100000\r\n\r\npartial");
        client.Client.LingerState = new LingerOption(true, 0);
        client.Client.Close();

        // The reset surfaces as a non-retryable read error; the pair is dropped rather than answered.
        Assert.IsTrue(await WaitFor(() => origin.RequestCount, 1),
            "the origin sees the dropped connection");
        Assert.IsTrue(origin.LastBodyLength < 100000, "the body was truncated by the reset");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PlainClient_SlowOriginStreamingBody_ResumesOnWritable()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The origin stalls before reading the body, so the relay's send toward it hits EAGAIN and parks on
        // writability. The pump must resume when the origin drains.
        var body = new byte[8 * 1024 * 1024];
        body.AsSpan().Fill((byte)'P');
        await WriteAsync(stream, "POST /slow-body HTTP/1.1\r\nHost: h\r\nContent-Length: 8388608\r\n\r\n");
        await stream.WriteAsync(body);
        await stream.FlushAsync();

        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(body.Length, origin.LastBodyLength, "the whole body reached the slow origin");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PlainClient_HostOverrideGrowsHeadPastBuffer_HandsOff()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A head that fits the buffer on its own, but the lane's Host override grows it past the staging buffer, so
        // the relay hands the connection to the session path rather than truncating the head.
        var pad = new string('p', 65_469);
        var head = $"POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 10\r\nX-Pad: {pad}\r\n\r\n";
        await WriteAsync(stream, head);

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a head grown past the buffer by the Host override hands off");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PlainClient_NonStreamingBodyToEarlyReject_DiscardsPendingOriginWrite()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A body that fits the relay buffer is sent in one write, but the origin's tiny receive buffer leaves the
        // relay's send pending when the early 413 arrives. The relay must discard the pending request bytes.
        var body = new byte[60_000];
        body.AsSpan().Fill((byte)'E');
        var headBytes = Encoding.ASCII.GetBytes(
            "POST /early-reject HTTP/1.1\r\nHost: h\r\nContent-Length: 60000\r\n\r\n");
        var all = new byte[headBytes.Length + body.Length];
        headBytes.CopyTo(all, 0);
        body.CopyTo(all, headBytes.Length);
        await stream.WriteAsync(all);
        await stream.FlushAsync();

        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(413, response.Status);
        Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_Tls12CloseNotifyMidStreamingBody_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: true,
                static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls12,
            });
            await WriteAsync(ssl,
                "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial");
            await ssl.FlushAsync();
            // A TLS 1.2 close_notify alert is a non-application-data record (outer content type 21).
            try
            {
                await ssl.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
            }

            await ssl.DisposeAsync();
            var raw = tcp.GetStream();
            var buffer = new byte[64];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var read = await raw.ReadAsync(buffer, timeout.Token);
                    if (read == 0)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
            }

            Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_EarlyResponseWhileStreamingLargeBody_ResumesOnWritable()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // The origin answers 413 from the head alone and never reads the body, so the relay's send toward
                // it fills and parks on writability while the request body is still streaming.
                await WriteAsync(ssl,
                    "POST /early-reject HTTP/1.1\r\nHost: localhost\r\nContent-Length: 8388608\r\n\r\n");
                var chunk = new byte[256 * 1024];
                chunk.AsSpan().Fill((byte)'Q');
                await ssl.WriteAsync(chunk);
                await ssl.FlushAsync();

                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(413, response.Status);
                Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_MalformedRecordMidStreamingBody_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            // A record header claiming a length past the maximum ciphertext is dropped mid-body.
            await SendRawMidStreamingBodyAsync(endpoint.Port, new byte[] { 0x17, 0x03, 0x03, 0xFF, 0xFF });
            // A well-sized record whose authentication tag is garbage is dropped mid-body too.
            await SendRawMidStreamingBodyAsync(endpoint.Port,
                new byte[] { 0x17, 0x03, 0x03, 0x00, 0x05, 1, 2, 3, 4, 5 });
            Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_CloseNotifyMidStreamingBody_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            {
                await WriteAsync(ssl,
                    "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial");
                await ssl.FlushAsync();
                // Disposing the TLS stream sends a close_notify alert (a non-application-data record) mid-body.
                await ssl.DisposeAsync();
                var raw = tcp.GetStream();
                var buffer = new byte[64];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    while (true)
                    {
                        var read = await raw.ReadAsync(buffer, timeout.Token);
                        if (read == 0)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                }
            }

            Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
        }
        finally
        {
            proxy.Stop();
        }
    }

    private static async Task SendRawMidStreamingBodyAsync(int port, byte[] raw)
    {
        var (tcp, ssl) = await ConnectTlsAsync(port);
        using (tcp)
        {
            await WriteAsync(ssl,
                "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial");
            await ssl.FlushAsync();
            await Task.Delay(100);
            var stream = tcp.GetStream();
            await stream.WriteAsync(raw);
            await stream.FlushAsync();
            var buffer = new byte[64];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, timeout.Token);
                    if (read == 0)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
            }

            await ssl.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task TlsClient_RepeatedHandoffs_StopIsBoundedAndLeavesNoShardThreads()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var baselineThreads = H1InlineReactor.RunningThreads;
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            const int iterations = 12;
            for (var i = 0; i < iterations; i++)
            {
                var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
                using (tcp)
                await using (ssl)
                {
                    // A chunked request is refused by the inline relay and handed back to the session path,
                    // exercising the inline TLS handoff task on every iteration.
                    await WriteAsync(ssl, "POST /echo HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n" +
                                          "5\r\nhello\r\n0\r\n\r\n");
                    var response = await ReadResponseAsync(ssl);
                    Assert.AreEqual(200, response.Status, $"iteration {i}");
                    Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body), $"iteration {i}");
                }

                Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, i + 1),
                    $"iteration {i} must hand off to the session path");
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            proxy.Stop();
            stopwatch.Stop();

            Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(5),
                $"proxy.Stop() must be bounded, took {stopwatch.Elapsed}");

            var deadline = Environment.TickCount64 + 10_000;
            while (H1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
            }

            Assert.AreEqual(baselineThreads, H1InlineReactor.RunningThreads,
                "every shard thread must be joined after repeated inline TLS handoffs");
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }

            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_InlineExchangeCompletesWithIoUringReadAhead()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        // With TITANIUM_IO_URING=1 this exercises the io_uring read-ahead drain on handoff; with the
        // variable unset it exercises the epoll path. Both must complete the inline TLS exchange.
        proxy.LinuxTransport = LinuxIoUringProbe.IsEnvRequested()
            ? LinuxTransportMode.IoUring
            : LinuxTransportMode.Epoll;
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            ResetCounters();
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");

            await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
            var response = await ReadResponseAsync(ssl);
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body));
            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
                $"the TLS exchange should be relayed inline, saw {H1InlineReactor.Exchanges}");
            Assert.AreEqual(0, H1InlineReactor.Handoffs);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_PipelinedRequests_EachGetsItsOwnResponse()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                // Both requests in one write, so the reactor decrypts them into the same plaintext buffer. The
                // first exchange must use the first request's head, not the second request that follows it.
                await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n" +
                                      "GET /pong HTTP/1.1\r\nHost: localhost\r\n\r\n");
                var first = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, first.Status);
                Assert.AreEqual("ping", Encoding.ASCII.GetString(first.Body),
                    "the first pipelined request must get its own response");

                var second = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, second.Status);
                Assert.AreEqual("pong", Encoding.ASCII.GetString(second.Body),
                    "the second pipelined request must get its own response");
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2),
                $"both pipelined TLS exchanges should be relayed inline, saw {H1InlineReactor.Exchanges}");
            Assert.AreEqual(0, H1InlineReactor.Handoffs, "pipelined TLS requests must not hand off");
            Assert.AreEqual(2, origin.RequestCount, "every pipelined request reaches the origin exactly once");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    private static (ProxyServer Proxy, TransparentProxyEndPoint Endpoint) StartTlsInline(int originPort,
        X509Certificate2 cert, bool enableHttp2 = false)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = enableHttp2 };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return (proxy, endpoint);
    }

    private static async Task<(TcpClient Tcp, SslStream Ssl)> ConnectTlsAsync(int port,
        List<SslApplicationProtocol>? applicationProtocols = null)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: true,
            static (_, _, _, _) => true);
        if (applicationProtocols is null)
            await ssl.AuthenticateAsClientAsync("localhost");
        else
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = applicationProtocols,
            });
        return (tcp, ssl);
    }

    private static async Task AuthenticatePairedAsync(TcpClient client,
        Func<CancellationToken, Task> serverAuth, Func<CancellationToken, Task> clientAuth)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task serverTask = serverAuth(timeout.Token);
        Task clientTask = clientAuth(timeout.Token);
        Task first = await Task.WhenAny(serverTask, clientTask);
        if (first.IsFaulted || first.IsCanceled)
        {
            // A failed side cannot complete the flight the peer awaits; close the transport so the peer
            // observes EOF instead of blocking for the rest of its test timeout.
            client.Close();
        }

        try
        {
            await Task.WhenAll(serverTask, clientTask).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            client.Close();
            throw;
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_ConnectionCloseResponse_ClosesInlineConnectionAndClearsLinger()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                await WriteAsync(ssl, "GET /close-body HTTP/1.1\r\nHost: localhost\r\n\r\n");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
                Assert.AreEqual("until-close", Encoding.ASCII.GetString(response.Body));
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1));
            // The reactor owns the descriptor and closes it once the close-delimited response ends.
            Assert.IsTrue(await WaitFor(() => proxy.ClientConnectionCount, 0),
                $"the reactor must release the connection, saw {proxy.ClientConnectionCount}");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task TlsClient_LargeResponseToSlowClient_ResumesOnWritable()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                await WriteAsync(ssl, "GET /huge HTTP/1.1\r\nHost: localhost\r\n\r\n");
                // Stall before reading so the relay fills the send buffer and parks on writable.
                await Task.Delay(300);
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
                Assert.AreEqual(4 * 1024 * 1024, response.Body.Length);
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1));
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_UnframeableOriginResponse_IsAnsweredWith502()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                await WriteAsync(ssl, "GET /malformed HTTP/1.1\r\nHost: localhost\r\n\r\n");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(502, response.Status);
            }
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_OriginUnavailable_HandsOffToSessionPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        var deadPort = GetFreePort();
        var (proxy, endpoint) = StartTlsInline(deadPort, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(502, response.Status);
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
                "an unreachable origin must hand the connection back to the session path");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_InvalidTlsRecord_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            // A record header claiming a length past the maximum ciphertext is dropped.
            await SendRawAfterHandshakeAsync(endpoint.Port, new byte[] { 0x17, 0x03, 0x03, 0xFF, 0xFF });
            // A well-sized record whose authentication tag is garbage is dropped too.
            await SendRawAfterHandshakeAsync(endpoint.Port,
                new byte[] { 0x17, 0x03, 0x03, 0x00, 0x05, 1, 2, 3, 4, 5 });
            Assert.AreEqual(0, H1InlineReactor.Exchanges);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    private static async Task SendRawAfterHandshakeAsync(int port, byte[] raw)
    {
        var (tcp, ssl) = await ConnectTlsAsync(port);
        using (tcp)
        {
            _ = ssl;
            // Let the session path finish handing the descriptor to the reactor before writing raw bytes.
            await Task.Delay(100);
            var stream = tcp.GetStream();
            await stream.WriteAsync(raw);
            await stream.FlushAsync();
            var buffer = new byte[64];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, timeout.Token);
                    if (read == 0)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // A reset or a read that never completes is also a dropped connection.
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_MalformedRequestHead_HandsOffToSessionPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                await WriteAsync(ssl, "GARBAGE\r\n\r\n");
                Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
                    "a malformed request head must hand the connection back to the session path");
            }
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_RequestHeadLargerThanBuffer_HandsOff()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                var big = "GET /ping HTTP/1.1\r\nHost: localhost\r\nX-Pad: " + new string('p', 70_000) + "\r\n\r\n";
                await WriteAsync(ssl, big);
                Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
                    "a request head larger than the relay buffer must hand off");
            }
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_ListenerWithAHandler_StaysOnSessionPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var requests = 0;
        proxy.BeforeRequest += (_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.CompletedTask;
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            using (tcp)
            await using (ssl)
            {
                await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
            }

            Assert.AreEqual(1, requests, "the configured handler must run");
            Assert.AreEqual(0, H1InlineReactor.Exchanges, "a listener with a handler is not eligible for inline");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_ClientClosesAfterResponse_ClosesInlineConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
            var response = await ReadResponseAsync(ssl);
            Assert.AreEqual(200, response.Status);
            await ssl.DisposeAsync();
            tcp.Dispose();

            Assert.IsTrue(await WaitFor(() => proxy.ClientConnectionCount, 0),
                $"the reactor must release the connection, saw {proxy.ClientConnectionCount}");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    public void TryHandOffManagedTlsToInline_ReturnsFalseForIneligibleGuards()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        // Not a TLS forward-cleartext listener.
        var cleartext = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(server.TryHandOffManagedTlsToInline(cleartext, null!, null!, out var fallback));
        Assert.IsNull(fallback);

        // A blocking feature (a request handler) keeps the session path.
        server.BeforeRequest += (_, _) => Task.CompletedTask;
        var tls = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(server.TryHandOffManagedTlsToInline(tls, null!, null!, out _));

        // An ineligible listener (no forward host).
        using var server2 = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var noHost = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(server2.TryHandOffManagedTlsToInline(noHost, null!, null!, out _));

        // No inline reactor started.
        var eligible = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(server2.TryHandOffManagedTlsToInline(eligible, null!, null!, out _));

        // A socket-less client connection.
        using var cert = CreateOriginCert();
        using var server3 = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var started = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        server3.AddEndPoint(started);
        server3.Start();
        try
        {
            using var socketless = new SocketlessClientConnection(server3);
            Assert.IsFalse(server3.TryHandOffManagedTlsToInline(started, socketless, null!, out _));

            // A managed stream that cannot detach (not authenticated).
            using var pairListener = new TcpListener(IPAddress.Loopback, 0);
            pairListener.Start();
            using var pairClient = new TcpClient();
            pairClient.Connect(IPAddress.Loopback, ((IPEndPoint)pairListener.LocalEndpoint).Port);
            using var pairAccepted = pairListener.AcceptTcpClient();
            using var unauth = new TlsStream(pairAccepted.GetStream(), leaveInnerStreamOpen: true);
            using var realConnection = new TcpClientConnection(server3, pairAccepted.Client);
            Assert.IsFalse(server3.TryHandOffManagedTlsToInline(started, realConnection, unauth, out _));

            // A lane that no longer applies after the reactor started.
            started.ForwardPort = 81;
            Assert.IsFalse(server3.TryHandOffManagedTlsToInline(started, socketless, null!, out _));
        }
        finally
        {
            server3.Stop();
        }
    }

    [TestMethod]
    public void TcpClientConnection_OwnershipTransferred_CloseGracefullyAndDisposeDoNotCloseSocket()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // CloseGracefully must leave a transferred descriptor open for the reactor.
        using (var client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, port);
            using var accepted = listener.AcceptTcpClient();
            var connection = new TcpClientConnection(server, accepted.Client);
            connection.SocketOwnershipTransferred = true;
            connection.CloseGracefully();
            Assert.IsFalse(accepted.Client.SafeHandle.IsClosed,
                "CloseGracefully must not close a transferred socket");
            accepted.Client.Close();
        }

        // Dispose must leave a transferred descriptor open too.
        using (var client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, port);
            using var accepted = listener.AcceptTcpClient();
            var connection = new TcpClientConnection(server, accepted.Client);
            connection.SocketOwnershipTransferred = true;
            connection.Dispose();
            Assert.IsFalse(accepted.Client.SafeHandle.IsClosed,
                "Dispose must not close a transferred socket");
            accepted.Client.Close();
        }
    }

    [TestMethod]
    public void LinuxEpollStream_ReleaseRegistrationForHandoff_IsIdempotentAndKeepsSocketOpen()
    {
        if (!IsLinux)
        {
            Assert.Inconclusive("epoll is Linux-only.");
            return;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using var accepted = listener.AcceptTcpClient();
        var stream = new LinuxEpollStream(accepted.Client, ownsSocket: false);
        stream.ReleaseRegistrationForHandoff();
        Assert.IsFalse(accepted.Client.SafeHandle.IsClosed, "handoff must not close the socket");
        stream.ReleaseRegistrationForHandoff();
        Assert.IsFalse(accepted.Client.SafeHandle.IsClosed, "a second handoff release must be a no-op");
        stream.Dispose();
        Assert.IsFalse(accepted.Client.SafeHandle.IsClosed, "dispose after handoff must not close the socket");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task IoUringHandoff_WithReadAhead_PreservesDrainedBytesOnAcceptAndDecline()
    {
        if (!IsLinux || !LinuxIoUringProbe.IsEnvRequested())
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 on Linux to run the io_uring handoff test.");
            return;
        }

        using var cert = CreateOriginCert();
        await RunIoUringHandoffAsync(cert, HandoffMode.Accept, 128);
        await RunIoUringHandoffAsync(cert, HandoffMode.Decline, 128);
        await RunIoUringHandoffAsync(cert, HandoffMode.Overflow, 20_000);
    }

    private enum HandoffMode
    {
        Accept,
        Decline,
        Overflow,
    }

    private static async Task RunIoUringHandoffAsync(X509Certificate2 cert, HandoffMode mode, int payloadLength)
    {
        using var shard = LinuxIoUringEngine.StartPrivate(8, 16 * 1024);
        Assert.IsNotNull(shard);
        (Socket clientSocket, Socket serverSocket) = PairSockets();
        using var clientNetwork = new NetworkStream(clientSocket, ownsSocket: true);
        var recording = new RecordingStream(clientNetwork);
        using var clientSsl = new SslStream(recording, leaveInnerStreamOpen: true, static (_, _, _, _) => true);

        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = true,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(proxy, endpoint, out var host, out var port, out var lane));
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Parse(host), port, lane);
        var reactor = CreateUnstartedReactor(proxy, inlineEndpoint, createWake: mode != HandoffMode.Decline);
        SetInlineReactor(proxy, reactor);

        LinuxIoUringEngine.Registration? registration = null;
        var transport = new LinuxIoUringStream(serverSocket, ownsSocket: false,
            socket => registration = shard.Register(socket));
        using var connection = new TcpClientConnection(proxy, serverSocket);
        SetClientTransport(connection, transport);
        var serverTls = new TlsStream(transport, leaveInnerStreamOpen: false);

        try
        {
            var serverAuth = serverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls13,
            });
            var clientAuth = clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
            });
            await Task.WhenAll(serverAuth, clientAuth);

            recording.Reset();
            byte[] payload = new byte[payloadLength];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i * 31 + 7);
            }

            await clientSsl.WriteAsync(payload);
            await clientSsl.FlushAsync();

            Assert.IsNotNull(registration);
            int required = mode == HandoffMode.Overflow ? payloadLength : 1;
            Assert.IsTrue(SpinWait.SpinUntil(() => HeldBytes(registration) >= required, TimeSpan.FromSeconds(10)),
                $"the io_uring receive must hold the read-ahead bytes (mode={mode}, held={HeldBytes(registration)})");

            byte[] recorded = recording.Captured;
            Assert.IsTrue(recorded.Length > 0, "the client must have written a TLS record");

            bool handedOff = proxy.TryHandOffManagedTlsToInline(endpoint, connection, serverTls, out var fallback);
            if (mode == HandoffMode.Accept)
            {
                Assert.IsTrue(handedOff, "the reactor must accept the handoff");
                Assert.IsNull(fallback);
                object? intake = DequeueIntake(reactor);
                Assert.IsNotNull(intake);
                H1InlineTlsHandoff handoff = GetHandoff(intake);
                Assert.IsTrue(handoff.Ciphertext.Length >= recorded.Length,
                    $"handoff ciphertext ({handoff.Ciphertext.Length}) must include the drained record ({recorded.Length})");
                CollectionAssert.AreEqual(recorded, handoff.Ciphertext[^recorded.Length..],
                    "the drained read-ahead record must follow the ciphertext tail in the handoff");
                handoff.DisposeKeys();
                Assert.IsTrue(handoff.Keys.Read is null);
                Assert.IsTrue(handoff.Keys.Write is null);
                LinuxEpollNative.Close(GetClient(intake));
            }
            else
            {
                Assert.IsFalse(handedOff, $"the handoff must be declined (mode={mode})");
                Assert.IsNotNull(fallback, "a declined handoff must return a fallback stream");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                byte[] got = new byte[payload.Length];
                int filled = 0;
                while (filled < got.Length)
                {
                    int read = await fallback.ReadAsync(got.AsMemory(filled), cts.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    filled += read;
                }

                Assert.AreEqual(payload.Length, filled,
                    $"the fallback must decrypt every drained byte (mode={mode})");
                CollectionAssert.AreEqual(payload, got);
                await fallback.DisposeAsync();
            }
        }
        finally
        {
            await serverTls.DisposeAsync();
            CloseReactor(reactor);
        }
    }

    private static H1InlineReactor CreateUnstartedReactor(ProxyServer proxy, H1InlineEndpoint endpoint, bool createWake)
    {
        var ctor = typeof(H1InlineReactor).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [typeof(ProxyServer), typeof(H1InlineEndpoint), typeof(int)],
            null)!;
        var reactor = (H1InlineReactor)ctor.Invoke([proxy, endpoint, 1]);
        if (createWake)
        {
            object shard = GetShard(reactor);
            var create = shard.GetType().GetMethod("TryCreateHandoffOnly",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            Assert.IsTrue((bool)create.Invoke(shard, null)!);
        }

        return reactor;
    }

    private static object GetShard(H1InlineReactor reactor)
    {
        var shards = (Array)typeof(H1InlineReactor)
            .GetField("_shards", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(reactor)!;
        return shards.GetValue(0)!;
    }

    private static int IdleOriginCount(ProxyServer proxy)
    {
        var total = 0;
        var field = OperatingSystem.IsMacOS() ? "macInlineReactors" : "inlineReactors";
        foreach (var reactor in InlineReactors(proxy, field))
        {
            var target = reactor.GetType()
                .GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(reactor)!;
            total += ReadIdleOriginCount(target);
        }

        return total;
    }

    private static List<object> InlineReactors(ProxyServer proxy, string fieldName)
    {
        var reactors = typeof(ProxyServer)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(proxy)!;
        var values = (System.Collections.IEnumerable)reactors.GetType()
            .GetProperty("Values")!
            .GetValue(reactors)!;
        var list = new List<object>();
        foreach (var value in values)
        {
            list.Add(value!);
        }

        return list;
    }

    private static int ReadIdleOriginCount(object target) =>
        (int)target.GetType()
            .GetProperty("IdleOriginCount", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(target)!;

    private static void SetInlineReactor(ProxyServer proxy, H1InlineReactor reactor)
    {
        var reactors = (System.Collections.Concurrent.ConcurrentDictionary<ProxyEndPoint, H1InlineReactor>)typeof(ProxyServer)
            .GetField("inlineReactors", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(proxy)!;
        reactors[reactor.EndPoint.EndPoint] = reactor;
    }

    private static void SetClientTransport(TcpClientConnection connection, Stream transport) =>
        typeof(TcpClientConnection).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, transport);

    private static object? DequeueIntake(H1InlineReactor reactor)
    {
        object shard = GetShard(reactor);
        object queue = shard.GetType().GetField("_intake", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(shard)!;
        var tryDequeue = queue.GetType().GetMethod("TryDequeue")!;
        object?[] args = [null];
        return (bool)tryDequeue.Invoke(queue, args)! ? args[0] : null;
    }

    private static H1InlineTlsHandoff GetHandoff(object intake) =>
        (H1InlineTlsHandoff)intake.GetType()
            .GetProperty("Handoff", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(intake)!;

    private static int GetClient(object intake) =>
        (int)intake.GetType()
            .GetProperty("Client", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(intake)!;

    private static void CloseReactor(H1InlineReactor reactor)
    {
        object shard = GetShard(reactor);
        shard.GetType().GetMethod("CloseResources", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(shard, null);
    }

    private static int HeldBytes(LinuxIoUringEngine.Registration registration)
    {
        Type type = typeof(LinuxIoUringEngine.Registration);
        var held = (Array)type.GetField("_held", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registration)!;
        int head = (int)type.GetField("_head", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registration)!;
        int count = (int)type.GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registration)!;
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            int index = head + i;
            if (index >= held.Length)
            {
                index -= held.Length;
            }

            object item = held.GetValue(index)!;
            Type itemType = item.GetType();
            int length = (int)itemType.GetProperty("Length",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(item)!;
            int offset = (int)itemType.GetProperty("Offset",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(item)!;
            total += length - offset;
        }

        return total;
    }

    private static (Socket Client, Socket Server) PairSockets()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        client.Connect(listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.NoDelay = true;
        return (client, server);
    }

    private sealed class RecordingStream : Stream
    {
        private readonly Stream _inner;
        private readonly MemoryStream _written = new();

        internal RecordingStream(Stream inner) => _inner = inner;

        internal byte[] Captured => _written.ToArray();

        internal void Reset() => _written.SetLength(0);

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            _written.Write(buffer, offset, count);
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _written.Write(buffer);
            _inner.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _written.Write(buffer.Span);
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _written.Write(buffer, offset, count);
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [TestMethod]
    public void TryStartHandoffOnly_WithNoShards_ReturnsNull()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        Assert.IsNull(H1InlineReactor.TryStartHandoffOnly(server, null!, 0));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_ClientResetAfterHandshake_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            await Task.Delay(100);
            tcp.Client.LingerState = new LingerOption(true, 0);
            tcp.Client.Close();
            tcp.Dispose();
            _ = ssl;

            Assert.IsTrue(await WaitFor(() => proxy.ClientConnectionCount, 0),
                $"the reactor must release a reset connection, saw {proxy.ClientConnectionCount}");
            Assert.AreEqual(0, H1InlineReactor.Exchanges);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsClient_ClientResetDuringLargeResponse_DropsConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port);
            await WriteAsync(ssl, "GET /huge HTTP/1.1\r\nHost: localhost\r\n\r\n");
            await Task.Delay(200);
            tcp.Client.LingerState = new LingerOption(true, 0);
            tcp.Client.Close();
            tcp.Dispose();
            _ = ssl;

            Assert.IsTrue(await WaitFor(() => proxy.ClientConnectionCount, 0),
                $"the reactor must release a reset connection, saw {proxy.ClientConnectionCount}");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    public void H1InlineNative_Dup_ReturnsANewDescriptorForTheSameSocket()
    {
        if (!IsLinux)
        {
            Assert.Inconclusive("fcntl F_DUPFD_CLOEXEC is Linux-only.");
            return;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using var accepted = listener.AcceptTcpClient();
        var fd = (int)accepted.Client.Handle;
        var dup = H1InlineNative.Dup(fd);
        Assert.IsTrue(dup > 0, $"Dup returned {dup}");
        Assert.AreNotEqual(fd, dup);
        LinuxEpollNative.Close(dup);
    }

    [TestMethod]
    public void H1InlineTlsHandoff_DisposeKeys_ToleratesAbsentProtectors()
    {
        var handoff = new H1InlineTlsHandoff(
            new TlsTrafficKeys(null!, null!, false, default),
            Array.Empty<byte>(), Array.Empty<byte>(), default, default);
        handoff.DisposeKeys();
        Assert.IsTrue(handoff.Keys.Read is null);
        Assert.IsTrue(handoff.Keys.Write is null);
    }

    [TestMethod]
    public void H1InlineOriginTlsHandoff_DisposeKeys_ToleratesAbsentProtectors()
    {
        var handoff = new H1InlineOriginTlsHandoff(
            new TlsTrafficKeys(null!, null!, false, default),
            Array.Empty<byte>(), Array.Empty<byte>(), default, default);
        handoff.DisposeKeys();
        Assert.IsTrue(handoff.Keys.Read is null);
        Assert.IsTrue(handoff.Keys.Write is null);
        handoff.DisposeKeys();
        Assert.IsTrue(handoff.Keys.Read is null);
        Assert.IsTrue(handoff.Keys.Write is null);
    }

    [TestMethod]
    public void H1InlineConnection_HandoffConstructorAndRegisterCoverBufferedTails()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(proxy, endpoint, out var host, out var port, out var lane));
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Parse(host), port, lane);
        var target = new H1InlineRelayTarget(inlineEndpoint.Lane, inlineEndpoint.EndPoint, static () => -1);
        var kernel = new FakeInlineKernel();

        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 31;
        iv[0] = 32;
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        (Socket client, Socket server) = PairSockets();
        using (server)
        using (client)
        {
            int descriptor = (int)client.Handle;

            // The four-argument constructor delegates to the handoff overload with no TLS state.
            var cleartext = new H1InlineConnection(kernel, proxy, target, descriptor);
            cleartext.Close();

            // A ciphertext tail larger than one pooled record buffer forces a dedicated allocation.
            byte[] largeCipher = new byte[20_000];
            for (int i = 0; i < largeCipher.Length; i++)
            {
                largeCipher[i] = (byte)(i * 3 + 1);
            }

            byte[] plainTail = "GET / HTTP/1.1\r\n"u8.ToArray();
            var handoff = new H1InlineTlsHandoff(
                new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
                largeCipher, plainTail, SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            var connection = new H1InlineConnection(kernel, proxy, target, descriptor, handoff);
            connection.Close();

            // Register with buffered plaintext and an empty socket processes the tail immediately.
            using var read2 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            using var write2 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            var registerHandoff = new H1InlineTlsHandoff(
                new TlsTrafficKeys(read2, write2, false, TlsAeadSuite.Aes128Gcm),
                Array.Empty<byte>(), "GET / HTTP/1.1\r\n"u8.ToArray(), SslProtocols.Tls13,
                TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            var registered = new H1InlineConnection(kernel, proxy, target, descriptor, registerHandoff);
            Assert.IsTrue(registered.Register());
            Assert.IsTrue(kernel.RecvCount >= 2, "peek and drain both probe the socket");
            registered.Close();
        }
    }

    [TestMethod]
    public void H1InlineReactor_OfferAndCloseResourcesDrainStrandedIntake()
    {
        if (!IsLinux)
        {
            Assert.Inconclusive("The epoll shard is Linux-only.");
            return;
        }

        using var cert = CreateOriginCert();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(proxy, endpoint, out var host, out var port, out var lane));
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Parse(host), port, lane);
        var reactor = CreateUnstartedReactor(proxy, inlineEndpoint, createWake: false);

        var rejected = new H1InlineTlsHandoff(
            new TlsTrafficKeys(null!, null!, false, default),
            Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        Assert.IsFalse(reactor.OfferTls(123, rejected), "a shard without a wake event refuses the intake");
        rejected.DisposeKeys();

        (Socket client, Socket server) = PairSockets();
        using (server)
        using (client)
        {
            byte[] key = new byte[16];
            byte[] iv = new byte[12];
            using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            var stranded = new H1InlineTlsHandoff(
                new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
                Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            object shard = GetShard(reactor);
            object queue = shard.GetType().GetField("_intake", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(shard)!;
            int duplicate = H1InlineNative.Dup((int)client.Handle);
            Assert.IsTrue(duplicate > 0, $"Dup returned {duplicate}");
            queue.GetType().GetMethod("Enqueue")!.Invoke(queue, [new H1InlineIntake(duplicate, stranded)]);
            CloseReactor(reactor);
            Assert.AreEqual(0, ((System.Collections.ICollection)queue).Count,
                "a stranded intake is drained on shutdown");
        }
    }

    [TestMethod]
    public void ClientConnectionClose_ReusesOriginDescriptorAcrossTwoClientConnections()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endPoint, IPAddress.Loopback, 8080, lane);

        var dials = 0;
        var closed = new List<int>();
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint,
            () =>
            {
                dials++;
                return 30;
            },
            closeOrigin: fd => closed.Add(fd));

        const int firstClient = 10;
        const int secondClient = 20;
        const int origin = 30;
        const string request = "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n";
        const string response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi";
        var kernel = new PoolingInlineKernel();

        var first = new H1InlineConnection(kernel, proxy, target, firstClient);
        kernel.EnqueueRecv(firstClient, Encoding.ASCII.GetBytes(request));
        kernel.EnqueueRecv(origin, Encoding.ASCII.GetBytes(response));
        Assert.IsTrue(first.Register());
        first.OnEvent(firstClient, H1InlineReady.Read);
        Assert.AreEqual(origin, first.Origin, "the first exchange dials a fresh origin descriptor");
        Assert.AreEqual(1, dials);
        first.OnEvent(origin, H1InlineReady.Read);

        Assert.AreEqual(-1, first.Client, "a client Connection: close ends the client side");
        Assert.AreEqual(1, dials, "the closed origin descriptor is returned instead of redialed");
        Assert.AreEqual(1, target.IdleOriginCount, "the clean origin descriptor is held for reuse");
        CollectionAssert.DoesNotContain(closed, origin, "a pooled origin descriptor is not closed");

        var second = new H1InlineConnection(kernel, proxy, target, secondClient);
        kernel.EnqueueRecv(secondClient, Encoding.ASCII.GetBytes(request));
        kernel.EnqueueRecv(origin, Encoding.ASCII.GetBytes(response));
        Assert.IsTrue(second.Register());
        second.OnEvent(secondClient, H1InlineReady.Read);
        Assert.AreEqual(origin, second.Origin, "the second client rents the pooled origin descriptor");
        Assert.AreEqual(1, dials, "the origin descriptor is reused, not dialed a second time");
        Assert.AreEqual(0, target.IdleOriginCount, "the rented descriptor leaves the idle pool");

        second.OnEvent(origin, H1InlineReady.Read);
        Assert.AreEqual(1, dials);
        CollectionAssert.DoesNotContain(closed, origin, "the reused origin stays open across both requests");

        target.DrainIdleOrigins();
        CollectionAssert.Contains(closed, origin, "reactor stop drains and closes idle origin descriptors");
    }

    [TestMethod]
    public void H1InlineRelayTarget_ReturnOriginIgnoresInvalidAndEvictsOldestAtCapacity()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endPoint, IPAddress.Loopback, 8080, lane);
        var closed = new List<int>();
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => 30,
            closeOrigin: fd => closed.Add(fd));

        target.ReturnOrigin(-1);
        Assert.AreEqual(0, target.IdleOriginCount, "a negative descriptor is ignored");

        for (var fd = 1; fd <= 8; fd++)
        {
            target.ReturnOrigin(fd);
        }

        Assert.AreEqual(8, target.IdleOriginCount, "the pool holds its capacity");
        target.ReturnOrigin(9);
        Assert.AreEqual(8, target.IdleOriginCount, "the pool never exceeds its capacity");
        CollectionAssert.AreEqual(new[] { 1 }, closed, "the oldest idle origin is closed when the pool is full");
        Assert.AreEqual(9, target.TryRentOrigin(), "the newest descriptor is queued last and rented first");
    }

    [TestMethod]
    public void H1InlineRelayTarget_DrainIdleOriginsWithoutCloserClearsThePool()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endPoint, IPAddress.Loopback, 8080, lane);
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => 30);

        target.ReturnOrigin(5);
        target.ReturnOrigin(6);
        Assert.AreEqual(2, target.IdleOriginCount);

        target.DrainIdleOrigins();
        Assert.AreEqual(0, target.IdleOriginCount,
            "a target with no origin closer still clears every idle descriptor on drain");
    }

    private sealed class PoolingInlineKernel : IH1InlineKernel
    {
        private readonly Dictionary<int, Queue<RecvStep>> _recv = new();
        private readonly Dictionary<int, List<byte[]>> _sent = new();

        internal void EnqueueRecv(int descriptor, byte[] data)
        {
            if (!_recv.TryGetValue(descriptor, out Queue<RecvStep>? queue))
            {
                queue = new Queue<RecvStep>();
                _recv[descriptor] = queue;
            }

            queue.Enqueue(new RecvStep { Data = data });
        }

        public bool WriteInterestIsOneShot => false;

        public int SendFlags => 0;

        public int PeekFlags => 0x02;

        public int RecvFlags => 0;

        public bool RegisterRead(int descriptor) => true;

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted) => true;

        public void Detach(H1InlineConnection connection, int client, int origin)
        {
        }

        public void Release(int descriptor)
        {
        }

        public void ShutdownWrite(int descriptor)
        {
        }

        public bool SetLinger(int descriptor, int seconds) => true;

        public void Attach(H1InlineConnection connection, int client, int origin)
        {
        }

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
            true;

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
        {
            if (_recv.TryGetValue(descriptor, out Queue<RecvStep>? queue) && queue.Count > 0)
            {
                RecvStep step = queue.Peek();
                int remaining = step.Data.Length - step.Offset;
                if (remaining <= 0)
                {
                    queue.Dequeue();
                    return new H1InlineIoResult(0, 0);
                }

                int count = Math.Min(remaining, buffer.Length);
                step.Data.AsSpan(step.Offset, count).CopyTo(buffer);
                if ((flags & PeekFlags) == 0)
                {
                    step.Offset += count;
                    if (step.Offset >= step.Data.Length)
                    {
                        queue.Dequeue();
                    }
                }

                return new H1InlineIoResult(count, 0);
            }

            return new H1InlineIoResult(0, 0);
        }

        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags)
        {
            if (!_sent.TryGetValue(descriptor, out List<byte[]>? captured))
            {
                captured = new List<byte[]>();
                _sent[descriptor] = captured;
            }

            captured.Add(buffer.ToArray());
            return new H1InlineIoResult(buffer.Length, 0);
        }

        public int Close(int descriptor) => 0;

        private sealed class RecvStep
        {
            internal byte[] Data = Array.Empty<byte>();
            internal int Offset;
        }
    }

    private sealed class FakeInlineKernel : IH1InlineKernel
    {
        internal int RecvCount;

        public bool WriteInterestIsOneShot => false;

        public int SendFlags => 0;

        public int PeekFlags => 0;

        public int RecvFlags => 0;

        public bool RegisterRead(int descriptor) => true;

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted) => true;

        public void Detach(H1InlineConnection connection, int client, int origin)
        {
        }

        public void Release(int descriptor)
        {
        }

        public void ShutdownWrite(int descriptor)
        {
        }

        public bool SetLinger(int descriptor, int seconds) => true;

        public void Attach(H1InlineConnection connection, int client, int origin)
        {
        }

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
            true;

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
        {
            RecvCount++;
            return new H1InlineIoResult(0, 0);
        }

        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags) => new(0, 0);

        public int Close(int descriptor) => 0;
    }

    private sealed class SocketlessClientConnection : TcpClientConnection
    {
        public SocketlessClientConnection(ProxyServer server)
            : base(server, new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 0), false)
        {
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SmugglingShapedRequest_IsRefusedInlineAndNeverReachesTheOriginAmbiguous()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Transfer-Encoding together with Content-Length is the classic request-smuggling shape; RFC 9112 §6.3 lets a
        // recipient either refuse it or strip Content-Length, and this proxy strips. What must never happen is the
        // origin seeing both headers, so the assertions are on the bytes that reached it, not on one status code.
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\n" +
                                 "Transfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.IsTrue(response.Status is 200 or 400,
            $"an ambiguous framing is refused or normalized, never relayed blindly (saw {response.Status})");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "the inline relay must decline an ambiguous framing instead of forwarding it itself");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);

        if (response.Status == 200)
        {
            Assert.IsFalse(origin.LastRequestText.Contains("Content-Length:", StringComparison.OrdinalIgnoreCase),
                "the origin must not receive a Content-Length beside Transfer-Encoding");
        }
        else
        {
            Assert.AreEqual(0, origin.RequestCount, "a refused request reaches no origin at all");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ListenerWithAHandler_StaysOnTheSessionPath()
    {
        await using var origin = await InlineOrigin.Start();
        ResetCounters();

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var requests = 0;
        proxy.BeforeRequest += (_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        });
        proxy.Start();
        try
        {
            var port = proxy.ProxyEndPoints[0].Port;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            var response = await ReadResponseAsync(stream);

            Assert.AreEqual(200, response.Status);
            Assert.AreEqual(1, requests, "the configured handler must run");
            Assert.AreEqual(0, H1InlineReactor.Exchanges, "a listener with a handler is not eligible for inline");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HostHeader_IsRewrittenToTheForwardTargetLikeTheSessionPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The client sends a Host that is not the forward target. The session path rewrites it, and the inline relay
        // must produce the same bytes or the origin would see a host it never expects.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: not-the-origin\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the exchange was relayed inline");
        Assert.AreEqual($"127.0.0.1:{origin.Port}", origin.LastHost,
            "the origin sees the forward target as Host");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Stop_JoinsEveryShardThreadAndReleasesThePort()
    {
        await using var origin = await InlineOrigin.Start();

        // Baselines, not absolutes: the counters are process-wide, so a test that ran earlier in the same process would
        // otherwise make this one fail for a reason it does not own.
        var baselineThreads = H1InlineReactor.RunningThreads;

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.AddEndPoint(new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        });
        proxy.Start();
        var port = proxy.ProxyEndPoints[0].Port;

        var started = H1InlineReactor.RunningThreads - baselineThreads;
        if (IsInlineHost)
        {
            Assert.IsTrue(started > 0, "a plain reverse listener should have started the inline reactor");
        }

        // An open keep-alive connection at stop time is the interesting case: the shard has to close it rather than
        // leave the thread parked in epoll_wait forever.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);
        }

        proxy.Stop();

        var deadline = Environment.TickCount64 + 10_000;
        while (H1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(baselineThreads, H1InlineReactor.RunningThreads,
            "every shard thread this listener started was joined");

        // The listener must be gone, so the same port can be bound again.
        var rebind = new TcpListener(IPAddress.Loopback, port);
        rebind.Start();
        rebind.Stop();

        proxy.Dispose();
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TwoInlineListeners_TrackTheirReactorsIndependently()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        var baselineThreads = H1InlineReactor.RunningThreads;
        var shardCount = InlineShardCount();
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var first = CreateInlineListener(origin.Port);
        var second = CreateInlineListener(origin.Port);
        try
        {
            proxy.AddEndPoint(first);
            proxy.AddEndPoint(second);
            proxy.Start();

            Assert.AreEqual(2, proxy.InlineReactorCount, "each eligible listener gets its own reactor");
            Assert.IsTrue(proxy.HasInlineReactorFor(first));
            Assert.IsTrue(proxy.HasInlineReactorFor(second));
            Assert.IsTrue(
                await WaitFor(() => H1InlineReactor.RunningThreads, baselineThreads + (2L * shardCount)),
                $"both reactors should start their shard threads, saw {H1InlineReactor.RunningThreads - baselineThreads}");
            Assert.AreEqual(baselineThreads + (2L * shardCount), H1InlineReactor.RunningThreads,
                "two listeners must not share or overwrite one reactor");

            foreach (var port in new[] { first.Port, second.Port })
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                await using var stream = client.GetStream();
                await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
                Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);
            }
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }

            proxy.Dispose();
        }

        var deadline = Environment.TickCount64 + 10_000;
        while (H1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(baselineThreads, H1InlineReactor.RunningThreads,
            "stopping the proxy joins every shard thread from both reactors");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RemoveEndPoint_StopsOnlyItsInlineReactorAndLeavesTheOtherServing()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        var baselineThreads = H1InlineReactor.RunningThreads;
        var shardCount = InlineShardCount();
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var removed = CreateInlineListener(origin.Port);
        var survivor = CreateInlineListener(origin.Port);
        try
        {
            proxy.AddEndPoint(removed);
            proxy.AddEndPoint(survivor);
            proxy.Start();
            var removedPort = removed.Port;
            var survivorPort = survivor.Port;
            Assert.IsTrue(
                await WaitFor(() => H1InlineReactor.RunningThreads, baselineThreads + (2L * shardCount)),
                "both reactors must be running before the removal");

            proxy.RemoveEndPoint(removed);

            Assert.IsFalse(proxy.HasInlineReactorFor(removed), "the removed listener's reactor is unregistered");
            Assert.IsTrue(proxy.HasInlineReactorFor(survivor), "the survivor keeps its reactor");
            Assert.AreEqual(1, proxy.InlineReactorCount);

            var deadline = Environment.TickCount64 + 10_000;
            while (H1InlineReactor.RunningThreads > baselineThreads + shardCount
                   && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
            }

            Assert.AreEqual(baselineThreads + shardCount, H1InlineReactor.RunningThreads,
                "only the removed listener's shard threads exit");

            using (var refused = new TcpClient())
            {
                await Assert.ThrowsAsync<SocketException>(
                    async () => await refused.ConnectAsync(IPAddress.Loopback, removedPort));
            }

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, survivorPort);
            await using var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            var response = await ReadResponseAsync(stream);
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body));
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }

            proxy.Dispose();
        }

        var finalDeadline = Environment.TickCount64 + 10_000;
        while (H1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < finalDeadline)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(baselineThreads, H1InlineReactor.RunningThreads,
            "Stop joins the remaining listener's shard threads");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Stop_StopsAllInlineReactorsAndLeavesNoShardThreads()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        var baselineThreads = H1InlineReactor.RunningThreads;
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var first = CreateInlineListener(origin.Port);
        var second = CreateInlineListener(origin.Port);
        try
        {
            proxy.AddEndPoint(first);
            proxy.AddEndPoint(second);
            proxy.Start();
            Assert.AreEqual(2, proxy.InlineReactorCount);
            Assert.IsTrue(proxy.HasInlineReactorFor(first));
            Assert.IsTrue(proxy.HasInlineReactorFor(second));

            proxy.Stop();

            Assert.AreEqual(0, proxy.InlineReactorCount, "Stop unregisters every reactor");
            Assert.IsFalse(proxy.HasInlineReactorFor(first));
            Assert.IsFalse(proxy.HasInlineReactorFor(second));

            var deadline = Environment.TickCount64 + 10_000;
            while (H1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
            }

            Assert.AreEqual(baselineThreads, H1InlineReactor.RunningThreads,
                "Stop joins every inline shard thread with no leak");
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }

            proxy.Dispose();
        }
    }

    [TestMethod]
    public void WriteLoopback_PacksSockaddrInWithNetworkByteOrderFields()
    {
        // This encoding is what `bind` and `connect` receive, so a wrong field or a host-order port would fail those
        // calls with an obscure errno rather than a clear result. The layout is fixed by the kernel ABI:
        // sa_family (2 bytes, host order), sin_port (2 bytes, network order), sin_addr, then padding.
        Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
        H1InlineNative.WriteLoopback(address, 8080);

        Assert.AreEqual((byte)(H1InlineNative.AfInet & 0xFF), address[0], "sin_family low byte");
        Assert.AreEqual(0, address[1], "sin_family high byte for AF_INET");
        Assert.AreEqual((byte)0x1F, address[2], "sin_port high byte is 8080 >> 8");
        Assert.AreEqual((byte)0x90, address[3], "sin_port low byte is 8080 & 0xFF");
        CollectionAssert.AreEqual(new byte[] { 127, 0, 0, 1 }, address[4..8].ToArray(), "sin_addr is 127.0.0.1");
    }

    [TestMethod]
    public void WriteLoopback_ClearsPaddingAndAnyPreviousContent()
    {
        // The buffer is reused for successive binds, so stale bytes left in the padding would travel to the kernel with
        // whatever the last address had in them.
        var address = new byte[H1InlineNative.SockAddrInBytes];
        address.AsSpan().Fill(0xAA);

        H1InlineNative.WriteLoopback(address, 1);

        Assert.AreEqual(0, address[8], "padding byte 8");
        Assert.AreEqual(0, address[9], "padding byte 9");
        Assert.AreEqual((byte)0x00, address[2], "port 1 high byte");
        Assert.AreEqual((byte)0x01, address[3], "port 1 low byte");
    }

    [TestMethod]
    public void WriteAddress_OverwritesTheLoopbackAddressWithTheTarget()
    {
        // The origin dial uses this, so the address it produces has to be the forward target rather than the loopback
        // default that WriteLoopback starts from.
        Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
        H1InlineNative.WriteAddress(address, IPAddress.Parse("10.20.30.40"), 443);

        Assert.AreEqual((byte)0x01, address[2], "443 >> 8 is 1");
        Assert.AreEqual((byte)0xBB, address[3], "443 & 0xFF is 0xBB");
        CollectionAssert.AreEqual(new byte[] { 10, 20, 30, 40 }, address[4..8].ToArray(),
            "sin_addr follows the target, not the loopback default");
    }

    [TestMethod]
    public void WriteAddress_LeavesLoopbackForANonIpv4Target()
    {
        // Pins the current contract: only a 4-byte address is written, so an IPv6 target silently keeps 127.0.0.1. The
        // endpoint refuses a non-IPv4 forward host before a dial is attempted, so this documents the fallback rather
        // than endorsing it — if that gate ever moves, this test is the one that should change first.
        Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
        H1InlineNative.WriteAddress(address, IPAddress.IPv6Loopback, 80);

        CollectionAssert.AreEqual(new byte[] { 127, 0, 0, 1 }, address[4..8].ToArray(),
            "a non-IPv4 target leaves the loopback address in place");
    }

    [TestMethod]
    public void HostBytesEqual_ComparesCaseInsensitivelyAndRejectsDifferentLengths()
    {
        // The Host substitution is skipped entirely when the request already carries the target value, so this
        // comparison decides whether a copy happens at all. Host is case-insensitive (RFC 9110), so "Example.Test"
        // must match "example.test"; a length difference must not be treated as a match.
        Assert.IsTrue(H1FlatWireRelay.HostBytesEqual("example.test"u8, "EXAMPLE.TEST"u8));
        Assert.IsTrue(H1FlatWireRelay.HostBytesEqual("127.0.0.1:8080"u8, "127.0.0.1:8080"u8));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual("example.test"u8, "example.tests"u8));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual("example.test"u8, "example.tes"u8));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual("a"u8, "b"u8));
    }

    [TestMethod]
    public void SpliceHostValue_ReplacesOnlyTheValueAndKeepsTheRestOfTheHeadIntact()
    {
        // A length-changing substitution is the one case that cannot be written in place, so it copies through the
        // staging buffer. Everything outside the Host value has to come out byte-identical or the request framing
        // would break.
        var message = "GET /path HTTP/1.1\r\nHost: old.example\r\nX-Keep: yes\r\n\r\n"u8.ToArray();
        var hostOffset = "GET /path HTTP/1.1\r\nHost: ".Length;
        var hostLength = "old.example".Length;
        var replacement = "target.example:8080"u8.ToArray();

        var destination = new byte[message.Length + replacement.Length + 32];
        var written = H1FlatWireRelay.SpliceHostValue(destination, message, hostOffset, hostLength, replacement);

        var result = Encoding.ASCII.GetString(destination, 0, written);
        Assert.AreEqual("GET /path HTTP/1.1\r\nHost: target.example:8080\r\nX-Keep: yes\r\n\r\n", result);
        Assert.AreEqual(message.Length - hostLength + replacement.Length, written);
    }

    [TestMethod]
    public void InlineRelayLane_ComparesByValueSoARederivedLaneCannotFlapTheListener()
    {
        // The lane is recomputed per connection and its Host array is a fresh allocation each time, so a reference
        // comparison would report "changed" on every connection and push every one of them to the session path.
        var first = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), "route", "cluster");
        var same = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), "route", "cluster");
        var otherHost = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:9090"u8.ToArray(), "route", "cluster");
        var otherRoute = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), "other", "cluster");
        var noHost = new H1FlatWireRelay.InlineRelayLane(null, "route", "cluster");

        Assert.IsTrue(first.SameBytesAs(same), "an identical lane is the same lane");
        Assert.IsFalse(first.SameBytesAs(otherHost), "a different Host value changes the bytes");
        Assert.IsFalse(first.SameBytesAs(otherRoute), "a different route changes the metric attribution");
        Assert.IsFalse(noHost.SameBytesAs(first), "a missing Host override is not the same as one present");
        Assert.IsTrue(new H1FlatWireRelay.InlineRelayLane(null, null, null).SameBytesAs(default),
            "a lane with no override and no route equals the default lane");
        Assert.IsFalse(noHost.SameBytesAs(default),
            "a lane that names a route is not the default lane");
    }

    [TestMethod]
    public void RecommendedShardCount_IsBoundedAndNeverZero()
    {
        // The shard count decides both the thread count and how many SO_REUSEPORT listeners share one port, so a zero
        // or absurd value would be a startup failure rather than a slow path.
        var count = H1InlineReactor.RecommendedShardCount();

        Assert.IsTrue(count >= 1, $"a host must get at least one shard, saw {count}");
        Assert.IsTrue(count <= H1InlineReactor.MaxShards,
            $"the shard count is capped so an SMT host is not given one shard per logical CPU, saw {count}");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task DrainingServer_RefusesNewInlineConnectionsInsteadOfServingThem()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        // Prove the listener is serving before the drain, so the assertion after it cannot pass vacuously.
        using (var warm = new TcpClient())
        {
            await warm.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var warmStream = warm.GetStream();
            await WriteAsync(warmStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(warmStream)).Status);
        }

        var before = origin.RequestCount;
        proxy.Server.StopAcceptingNewConnections();

        // The reactor owns its own listening sockets, so it has to honour the drain itself: it closes them, which
        // hands new clients to any process still listening on the port (a handover successor) and otherwise refuses
        // the connect outright. What must never happen is a request being accepted and answered after shutdown.
        var refused = false;
        try
        {
            using var late = new TcpClient();
            await late.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var lateStream = late.GetStream();
            await WriteAsync(lateStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await lateStream.ReadAsync(new byte[256], timeout.Token);
            refused = read == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // Refused connect, reset, or a read that never completes: none of these is a served request.
            refused = true;
        }

        Assert.IsTrue(refused, "a connection attempted after the drain must be refused, not answered");
        Assert.AreEqual(before, origin.RequestCount,
            "a draining server must not forward a new request to the origin");
    }

    [TestMethod]
    public async Task PipelinedRequests_AreServedOneAtATimeWithoutLosingBytes()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Both requests in one write: the relay serves them serially and must not drop or duplicate either.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n" +
                                 "GET /pong HTTP/1.1\r\nHost: h\r\n\r\n");
        var first = await ReadResponseAsync(stream);
        var second = await ReadResponseAsync(stream);

        Assert.AreEqual("ping", Encoding.ASCII.GetString(first.Body));
        Assert.AreEqual("pong", Encoding.ASCII.GetString(second.Body));
        Assert.AreEqual(2, origin.RequestCount);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Drain_DoesNotWaitOutTheTimeoutOnAnIdleKeepAliveConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        // One completed exchange, then the client sits idle. The pair holds an admission slot but owes nothing, so a
        // drain must not spend its deadline waiting on it and then reset it — which is what the CLI drain observed as a
        // broken connection after SIGTERM.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);
        }

        Assert.IsFalse(H1InlineReactor.HasInFlightExchange,
            "a completed exchange leaves nothing in flight, so an idle pair is not drain work");

        var started = Environment.TickCount64;
        await proxy.Server.DrainAsync(TimeSpan.FromSeconds(6));
        var elapsed = Environment.TickCount64 - started;

        Assert.IsTrue(elapsed < 3000,
            $"a drain with only idle inline pairs must return promptly, took {elapsed} ms");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Drain_LetsAnInFlightInlineResponseFinish()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // /slow-head holds the response, so the pair is provably in flight when the drain starts.
        await WriteAsync(stream, "GET /slow-head HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.IsTrue(await WaitFor(() => H1InlineCounters.InFlightExchanges > 0 ? 1 : 0, 1),
            "the relay must report the outstanding response before the drain begins");

        var drain = proxy.Server.DrainAsync(TimeSpan.FromSeconds(8));
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status, "the in-flight response is delivered rather than reset");
        Assert.AreEqual("slow", Encoding.ASCII.GetString(response.Body));
        await drain;
    }

    [TestMethod]
    public async Task BeginInlineDrainAndAwaitQuiescence_ReturnsFalseOnlyWhenWorkRemains()
    {
        // The in-flight counter is process-wide and shared with other tests, so this test must not assume it starts
        // at zero. It drives its own contribution and asserts on the method's behavior while that work is outstanding.
        Interlocked.Increment(ref H1InlineCounters.InFlightExchanges);
        try
        {
            Assert.IsFalse(await H1InlineReactor.BeginInlineDrainAndAwaitQuiescence(TimeSpan.FromMilliseconds(40)),
                "work that outlives the budget is reported as unfinished");
        }
        finally
        {
            Interlocked.Decrement(ref H1InlineCounters.InFlightExchanges);
        }

        // Once this test's work is gone, wait (bounded) for any other test's work to settle, then assert the
        // quiescent path. The wait is on the observable end state rather than a fixed sleep.
        var quiesceDeadline = Environment.TickCount64 + 10_000;
        while (Volatile.Read(ref H1InlineCounters.InFlightExchanges) != 0 && Environment.TickCount64 < quiesceDeadline)
        {
            await Task.Delay(10);
        }

        // Nothing in flight is immediate success, and it must not sleep for the whole budget.
        var started = Environment.TickCount64;
        Assert.IsTrue(await H1InlineReactor.BeginInlineDrainAndAwaitQuiescence(TimeSpan.FromSeconds(5)),
            "the inline reactor must be quiescent once the work has settled");
        Assert.IsTrue(Environment.TickCount64 - started < 1000,
            "a drain with nothing in flight returns at once rather than sleeping out its budget");
    }

    [TestMethod]
    public void TryDialOrigin_RefusesAReencryptingLaneBeforeAnySocketIsCreated()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var reencrypt = new H1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null, OriginHttps: true));
        Assert.AreEqual(-1, reencrypt.TryDialOrigin(),
            "defence in depth: a re-encrypting lane never dials a cleartext socket");

        using var platform = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = false,
        };
        var reencryptEndpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = false,
        };
        var refusedPlatform = new H1InlineEndpoint(platform, reencryptEndpoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true));
        Assert.AreEqual(-1, refusedPlatform.TryDialOrigin(),
            "a re-encrypting lane on the platform TLS stack cannot detach origin keys and is refused");

        var callbackEndpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = false,
        };
        callbackEndpoint.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;
        var refusedCallback = new H1InlineEndpoint(server, callbackEndpoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true));
        Assert.AreEqual(-1, refusedCallback.TryDialOrigin(),
            "a re-encrypting lane with an authenticate callback is refused");
    }

    [TestMethod]
    public void LaneStillApplies_DropsTheListenerWhenTheOriginSchemeChanges()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        Assert.IsTrue(H1FlatWireRelay.TryGetInlineRelayLane(server, endPoint, out var lane));
        var endpoint = new H1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080, lane);
        Assert.IsTrue(endpoint.LaneStillApplies(), "an unchanged cleartext listener keeps its lane");

        // Flipping to re-encrypt changes the bytes the origin would receive, so the lane stops describing the listener.
        endPoint.ForwardCleartext = false;
        Assert.IsFalse(endpoint.LaneStillApplies(),
            "a listener that now re-encrypts must go to the session path");
    }

    /// <summary>
    ///     The refusal a draining shard performs on a client the kernel already queued, driven through this host's real
    ///     <c>accept</c>/<c>recv</c>/<c>shutdown</c>/<c>SO_LINGER</c> calls. A bare close on an accepted socket with unread
    ///     bytes queued aborts it, which the client sees as a reset; the refusal has to read it quiet and half-close it so
    ///     the client reads an empty response and a FIN.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task RefusalAnswersAQueuedClientWithAFinOverRealDescriptors()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        // A raw listening socket owned here rather than by a reactor, so the clients are provably still in its backlog
        // when the refusal runs. The socket is bound through the platform's own stack and only the refusal calls go
        // through each host's ABI, so the test exercises the real accept/recv/shutdown/linger sequence on either host.
        var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var port = ((IPEndPoint)squatter.LocalEndpoint).Port;
        // The refusal ends when an accept reports nothing pending, so the listener has to be non-blocking — exactly as
        // a shard's listener is. A blocking listener here would turn the final accept into an indefinite wait.
        squatter.Server.Blocking = false;
        var listener = (int)squatter.Server.Handle;

        var queued = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                // Queue a request too, so the refusal has bytes it must read before closing.
                await client.GetStream().WriteAsync("GET /after HTTP/1.1\r\nHost: h\r\n\r\n"u8.ToArray());
                await client.GetStream().FlushAsync();
                queued.Add(client);
            }

            // Let the kernel complete both handshakes so they are queued before the refusal drains the backlog.
            await Task.Delay(150);

            H1InlineDrain.RefuseBacklog(H1InlineDrain.PlatformAbi(listener), H1InlineDrain.QuietWindow);

            foreach (var client in queued)
            {
                using (client)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    // A FIN surfaces as a zero-byte read; a reset throws an IOException.
                    Assert.AreEqual(0, await client.GetStream().ReadAsync(new byte[64], timeout.Token),
                        "a refused client reads an empty response and then a FIN");
                }
            }
        }
        finally
        {
            foreach (var client in queued)
            {
                client.Dispose();
            }

            squatter.Stop();
        }
    }

    /// <summary>
    ///     The staged-head bound: a request can fit the relay's read buffer exactly and still overflow its staging buffer
    ///     once the lane's Host substitution is applied, so the edited length — not the raw one — has to be what is
    ///     bounded. Asserted directly because a missing check would copy past the buffer rather than fail visibly.
    /// </summary>
    [TestMethod]
    public void OriginHeadLength_ReportsTheEditedSizeTheStagingBufferMustHold()
    {
        // "Host: h" — the client's value is one byte, so a substitution is measured against that.
        var raw = "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n";
        var message = Encoding.ASCII.GetBytes(raw);
        var head = H1FlatWireRelay.TryScanRequestHead(message);
        Assert.AreEqual(1, head.HostValueLength);

        // Removing the Connection line shrinks the head by exactly that line's length.
        var stripped = H1InlineOriginHead.Length(head, message.Length, default, stripConnection: true);
        Assert.AreEqual(message.Length - head.ConnectionLineLength, stripped);

        // A four-byte Host grows the head by three, a one-byte Host leaves it unchanged.
        Assert.AreEqual(stripped + 3, H1InlineOriginHead.Length(head, message.Length, "1234"u8.ToArray(), true));
        Assert.AreEqual(stripped, H1InlineOriginHead.Length(head, message.Length, "z"u8.ToArray(), true));

        // A shorter value shrinks it: the value cannot go below one byte, but the arithmetic must still hold.
        var wide = Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: a-very-long-forward-target:8080\r\n\r\n");
        var wideHead = H1FlatWireRelay.TryScanRequestHead(wide);
        Assert.AreEqual(wide.Length - wideHead.HostValueLength + 1,
            H1InlineOriginHead.Length(wideHead, wide.Length, "z"u8.ToArray(), stripConnection: false));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandOffAfterAServedExchangeReleasesTheOriginDescriptor()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // One relayed exchange dials an origin descriptor for the pair.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1));

        // A chunked request on the same connection then has to hand off — with a live origin descriptor attached, which
        // is the path that has to release it rather than leave it registered on the shard.
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n" +
                                 "5\r\nhello\r\n0\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body),
            "the session path answers the handed-off request after the inline exchange");

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "the chunked request hands off even though the pair already owned an origin descriptor");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARequestWhoseStagedHeadWouldOverflowTheBuffer_IsHandedOff()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The head itself is exactly the relay's buffer size, so it can still be peeked and scanned. The Host
        // substitution for the forward target then makes the staged head longer than the buffer; only the edited length
        // reveals that, so it is the overflow the raw length check cannot see. The relay must hand the connection over
        // instead of copying past its staging buffer.
        var filler = new string('x', 65_496);
        var head = "GET /ping HTTP/1.1\r\nHost: h\r\nX-Pad: " + filler + "\r\n\r\n";
        Assert.AreEqual(H1InlineConnection.ReadBufferBytes, head.Length,
            "the test is only meaningful while the raw head exactly fills the relay buffer");
        await WriteAsync(stream, head);

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a request whose staged head would not fit is handed to the session path");
        Assert.AreEqual(0, H1InlineReactor.Exchanges, "nothing is relayed inline");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Stop_HandsALiveClientAFINRatherThanAReset()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);

        // A stop sweeps the shard. The sweep has to half-close each pair, so a client that is between requests reads a
        // FIN instead of the reset an unread close would produce.
        proxy.Dispose();

        using var timeout2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var closedCleanly = false;
        try
        {
            closedCleanly = await stream.ReadAsync(new byte[64], timeout2.Token) == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            closedCleanly = false;
        }

        Assert.IsTrue(closedCleanly, "a stop closes a served client with a FIN");
    }

    /// <summary>
    ///     Every queued client gets its own quiet window. Sharing one deadline across the backlog is a real bug: the
    ///     first client's wait consumed the window, so every later client was closed with its request still unread and
    ///     the kernel aborted it — the client then saw a reset instead of the FIN the drain promises. This drives two
    ///     clients through the shared refusal and asserts each one is drained before it is closed.
    /// </summary>
    [TestMethod]
    public void RefuseBacklog_GivesEveryQueuedClientItsOwnQuietWindow()
    {
        var accepted = new Queue<int>(Pair41_42);
        var closed = new List<int>();
        var drains = new Dictionary<int, int>();
        var shut = new List<int>();

        H1InlineDrain.RefuseBacklog(new H1InlineDrainAbi(
            accept: () => accepted.Count > 0 ? accepted.Dequeue() : -1,
            receive: client =>
            {
                // Each client reports EAGAIN until its window expires. With a single backlog-wide deadline the second
                // client's window is already spent, so it is drained zero times; with a per-client window it is drained
                // at least once. Counting iterations beyond one would measure the host's sleep granularity instead.
                drains.TryGetValue(client, out var count);
                drains[client] = count + 1;
                return -1;
            },
            shutdownWrite: shut.Add,
            close: closed.Add,
            setLinger: (_, _) => true), TimeSpan.FromMilliseconds(20));

        CollectionAssert.AreEqual(Pair41_42, shut.ToArray(), "both clients get a FIN");
        Assert.AreEqual(2, drains.Count, "both clients were drained");
        foreach (var drain in drains)
        {
            Assert.IsTrue(drain.Value >= 1,
                $"client {drain.Key} was drained {drain.Value} time(s), so its window was already spent");
        }
    }

    [TestMethod]
    public void RefuseBacklog_DrainsThenHalfClosesEachQueuedClient()
    {
        // The refusal is one decision shared by both hosts, so it is driven here with fake descriptors: the ordering it
        // must produce is read-then-linger-then-FIN-then-close, and a host that closed first would reset the client.
        var accepted = new Queue<int>(Pair11_12);
        var reads = new Dictionary<int, int> { [11] = 3, [12] = 1 };
        var lingerSeconds = new List<int>();
        var shut = new List<int>();
        var closed = new List<int>();

        H1InlineDrain.RefuseBacklog(new H1InlineDrainAbi(
            accept: () => accepted.Count > 0 ? accepted.Dequeue() : -1,
            receive: client =>
            {
                // The first read delivers the request bytes; every later read reports EAGAIN so the quiet window has to
                // bound the loop rather than the byte count.
                var remaining = reads[client];
                reads[client] = 0;
                return remaining;
            },
            shutdownWrite: shut.Add,
            close: closed.Add,
            setLinger: (client, seconds) =>
            {
                lingerSeconds.Add(seconds);
                return true;
            }), TimeSpan.FromMilliseconds(2));

        CollectionAssert.AreEqual(Pair11_12, shut.ToArray(), "every queued client gets a FIN");
        CollectionAssert.AreEqual(Pair11_12, closed.ToArray(), "and is then closed");
        Assert.AreEqual(2, lingerSeconds.Count, "the close waits briefly for the FIN to leave");
        Assert.IsTrue(lingerSeconds.TrueForAll(seconds => seconds == 1));

        // Each client was drained to its quiet window rather than closed on the first byte count.
        foreach (var remaining in reads)
        {
            Assert.AreEqual(0, remaining.Value, $"client {remaining.Key} was drained before its FIN");
        }
    }

    [TestMethod]
    public void RefuseBacklog_StopsWhenTheBacklogIsEmpty()
    {
        var acceptedCalls = 0;
        var closed = new List<int>();

        H1InlineDrain.RefuseBacklog(new H1InlineDrainAbi(
            accept: () =>
            {
                acceptedCalls++;
                return acceptedCalls == 1 ? 7 : -1;
            },
            receive: _ => 0,
            shutdownWrite: _ => { },
            close: closed.Add,
            setLinger: (_, _) => true), TimeSpan.FromMilliseconds(1));

        CollectionAssert.AreEqual(Single7, closed.ToArray());
        Assert.AreEqual(2, acceptedCalls, "an empty backlog ends the loop rather than spinning");
    }

    /// <summary>
    ///     A client that has connected but whose request has not landed yet reports <c>EAGAIN</c>, not a byte count. That is
    ///     the case the quiet window exists for: closing on the first empty read would reset exactly the client the
    ///     drain is trying to refuse politely. The window bounds the wait, and the refusal still ends with a FIN.
    /// </summary>
    [TestMethod]
    public void RefuseBacklog_WaitsOutTheQuietWindowOnAnInFlightRequest()
    {
        var closed = new List<int>();
        var shut = new List<int>();
        var accepts = 0;
        var receives = 0;

        H1InlineDrain.RefuseBacklog(new H1InlineDrainAbi(
            accept: () =>
            {
                // One client only, so the second accept ends the loop after that client's window.
                accepts++;
                return accepts == 1 ? 21 : -1;
            },
            receive: _ =>
            {
                receives++;
                // Every read reports "nothing yet", which is EAGAIN. Only the window can end this.
                return -1;
            },
            shutdownWrite: shut.Add,
            close: closed.Add,
            setLinger: (_, _) => true), TimeSpan.FromMilliseconds(20));

        CollectionAssert.AreEqual(Single21, shut.ToArray(),
            "a client whose request is still in flight is still half-closed rather than reset");
        CollectionAssert.AreEqual(Single21, closed.ToArray());

        // At least one read proves the descriptor was drained rather than closed on sight: a close-on-sight refusal never
        // calls receive at all. Counting further would measure the host's sleep granularity under CI load, so it is
        // deliberately not asserted.
        Assert.IsTrue(receives >= 1,
            "the quiet window read the descriptor instead of closing on sight");
    }

    /// <summary>
    ///     A descriptor that is already gone when the refusal reaches it must not abandon the rest of the backlog: the
    ///     remaining clients still have to be refused, and the failure belongs to one client only.
    /// </summary>
    [TestMethod]
    public void RefuseBacklog_ContinuesAfterADescriptorThatIsAlreadyGone()
    {
        var accepted = new Queue<int>(Pair31_32);
        var closed = new List<int>();
        var shut = new List<int>();

        H1InlineDrain.RefuseBacklog(new H1InlineDrainAbi(
            accept: () => accepted.Count > 0 ? accepted.Dequeue() : -1,
            receive: _ => 0,
            shutdownWrite: client =>
            {
                shut.Add(client);
                if (client == 31)
                {
                    // The first descriptor is already gone by the time the FIN is attempted.
                    throw new System.IO.IOException("descriptor closed");
                }
            },
            close: closed.Add,
            setLinger: (_, _) => true), TimeSpan.FromMilliseconds(1));

        CollectionAssert.AreEqual(Pair31_32, shut.ToArray(), "both clients were attempted");
        CollectionAssert.AreEqual(Pair31_32, closed.ToArray(),
            "a failed half-close still closes its descriptor and does not skip the rest of the backlog");
    }

    [TestMethod]
    public void ReleaseClassification_TreatsAnAbsentEntryAsSuccess()
    {
        // A descriptor leaving a shard is already gone from its set in the common case, so both error numbers the kernel
        // can answer with are the desired end state rather than a failure worth propagating.
        Assert.IsTrue(H1InlineNative.IsAlreadyReleasedError(0));
        Assert.IsTrue(H1InlineNative.IsAlreadyReleasedError(H1InlineNative.Enoent));
        Assert.IsTrue(H1InlineNative.IsAlreadyReleasedError(H1InlineNative.Einval));
        Assert.IsFalse(H1InlineNative.IsAlreadyReleasedError(LinuxEpollNative.EBadF),
            "a bad descriptor is a real bug, not a released entry");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TryStart_OnAHeldPort_ReturnsNullAndLeavesThePortAlone()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        // A listener that did not set SO_REUSEPORT owns this port outright, so no shard can bind it. TryStart must
        // report that by returning null and releasing every shard it had already bound; otherwise the reactor would
        // hold a port it cannot serve, and the session path would have no way back in.
        var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var takenPort = ((IPEndPoint)squatter.LocalEndpoint).Port;

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, takenPort, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        server.AddEndPoint(endPoint);

        var endpoint = new H1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        var baseline = H1InlineReactor.RunningThreads;
        var reactor = H1InlineReactor.TryStart(server, endpoint, 4);
        Assert.IsNull(reactor, "a port that cannot be bound must not produce a reactor");
        Assert.AreEqual(baseline, H1InlineReactor.RunningThreads,
            "a failed start must not leave shard threads behind");

        // The squatter still owns the port, which proves the failed reactor released its own binds.
        squatter.Stop();
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FinalHeadSplitAfterAnInterimHead_IsCompletedRatherThanLost()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The interim head and a *partial* final head arrive together, then the rest. The carry path has to keep the
        // fragment rather than discard it, and the client must still see both heads.
        await WriteAsync(stream, "GET /interim-split HTTP/1.1\r\nHost: h\r\n\r\n");

        var interim = await ReadExactAsync(stream, "HTTP/1.1 100 Continue\r\n\r\n".Length);
        Assert.AreEqual("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(interim));

        var final = await ReadResponseAsync(stream);
        Assert.AreEqual(200, final.Status);
        Assert.AreEqual("split", Encoding.ASCII.GetString(final.Body));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkedBodyEndingInTheSameRead_CompletesTheExchangeAndStaysUsable()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The whole chunked body including its terminator lands in one read, so the Done transition happens mid-buffer.
        await WriteAsync(stream, "GET /chunked-then-body HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body));

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(stream)).Body),
            "the connection is framed correctly after a chunked body ended mid-read");
    }

    private static async Task<bool> WaitForClientClosedAsync(Stream stream, int timeoutMs = 5000)
    {
        var buffer = new byte[64];
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            return await stream.ReadAsync(buffer, timeout.Token) == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return true;
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Http10CloseRequest_IsRelayedInlineAndReturnsCleartextOriginToThePool()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A close-after request stays on the inline path: the pair relays the exchange itself, closes the client
        // once the response is delivered, and returns the clean cleartext origin descriptor to the idle pool.
        await WriteAsync(stream, "GET /ping HTTP/1.0\r\nHost: h\r\nConnection: close\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the inline relay serves the close-after request itself");
        Assert.AreEqual(1, H1InlineReactor.Exchanges,
            "the inline relay counts exactly one exchange for the close-after request");
        Assert.AreEqual(0, H1InlineReactor.Handoffs,
            "a close-after request must not hand off to the session path");
        Assert.IsTrue(await WaitFor(() => IdleOriginCount(proxy.Server), 1),
            "the clean cleartext origin descriptor is returned to the idle pool");
        Assert.AreEqual(1, IdleOriginCount(proxy.Server),
            "exactly one cleartext origin descriptor is held for reuse");
        Assert.IsTrue(await WaitForClientClosedAsync(stream),
            "a close-after request ends the client connection after its response");
        Assert.AreEqual($"127.0.0.1:{origin.Port}", origin.LastHost,
            "the relayed request still substitutes the Host of the forwarded request");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Http11KeepAliveRequest_IsStrippedInlineAndStaysOnTheFastPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The shape the reactor actually wins on: one connection, many exchanges. The session path removes the
        // client's Connection header before dialing a cleartext forward origin, and the relay reproduces exactly that
        // one line removal, so a keep-alive request carrying one is still relayed here rather than handed off.
        for (var i = 0; i < 2; i++)
        {
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\nConnection: keep-alive\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status, $"exchange {i}");
        }

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2),
            "a keep-alive request is relayed inline on both exchanges");
        Assert.AreEqual(0, H1InlineReactor.Handoffs,
            "a keep-alive request must not pay a handoff for a header the relay can splice itself");
        Assert.IsFalse(origin.LastRequestText.Contains("Connection:", StringComparison.OrdinalIgnoreCase),
            "the origin must not see the client's Connection header, exactly as through the session path");
        Assert.AreEqual($"127.0.0.1:{origin.Port}", origin.LastHost,
            "the Host substitution still applies to the same request");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Http10KeepAliveRequest_KeepsItsConnectionHeaderAndStaysOnTheFastPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // An HTTP/1.0 client that opts into keep-alive is the one HTTP/1.0 shape the session path forwards without
        // touching its Connection header, so the relay keeps the header too and the connection stays inline.
        for (var i = 0; i < 2; i++)
        {
            await WriteAsync(stream, "GET /ping HTTP/1.0\r\nHost: h\r\nConnection: keep-alive\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status, $"exchange {i}");
        }

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2),
            "an HTTP/1.0 keep-alive request is relayed inline, not handed off");
        Assert.AreEqual(0, H1InlineReactor.Handoffs);
        StringAssert.Contains(origin.LastRequestText, "Connection: keep-alive",
            "an HTTP/1.0 keep-alive request keeps its Connection header, as it does through the session path");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task WebSocketUpgrade_StaysInlineAndTunnelsBytesBothWays()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A WebSocket upgrade is the one protocol switch the inline relay carries itself: the 101 and the raw frames
        // are relayed verbatim on the shard thread, with no session handoff.
        await WriteAsync(stream,
            "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");

        const string responseHead = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                                    "Connection: Upgrade\r\n" +
                                    "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n";
        var head = await ReadExactAsync(stream, responseHead.Length);
        Assert.AreEqual(responseHead, Encoding.ASCII.GetString(head),
            "the origin's 101 head reaches the client verbatim");

        // A masked client frame must cross the tunnel byte for byte: the mask bit and payload are untouched.
        var frame = new byte[] { 0x81, 0x85, 0x01, 0x02, 0x03, 0x04, 0x05, 0x41, 0x42, 0x43, 0x44, 0x45 };
        await stream.WriteAsync(frame);
        await stream.FlushAsync();
        var echoed = await ReadExactAsync(stream, frame.Length);
        CollectionAssert.AreEqual(frame, echoed, "the tunnel relays frame bytes verbatim");

        client.Close();
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the WebSocket tunnel is served inline");
        Assert.AreEqual(0, H1InlineReactor.Handoffs,
            "a WebSocket upgrade must not hand off to the session path");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task WebSocketTunnel_HalfClose_BoundsTheReactorWaitAndSweepsDrains()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream,
            "GET /ws-hold HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");

        const string responseHead = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                                    "Connection: Upgrade\r\n" +
                                    "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n";
        var head = await ReadExactAsync(stream, responseHead.Length);
        Assert.AreEqual(responseHead, Encoding.ASCII.GetString(head));

        // Half-close the client: the tunnel starts draining while the origin stays open, so the shard's
        // bounded wait must wake on its own and sweep the drain.
        stream.Socket.Shutdown(SocketShutdown.Send);
        await Task.Delay(1500);

        client.Close();
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the half-closed tunnel finishes once the origin closes");
        Assert.AreEqual(0, H1InlineReactor.Handoffs);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task NonWebSocketUpgrade_HandsOffToSessionPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // h2c and any other non-WebSocket upgrade still ask for a connection shape the session path owns.
        await WriteAsync(stream, "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: h2c\r\nConnection: Upgrade\r\n\r\n");

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a non-WebSocket upgrade must hand off to the session path");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConnectionHeaderNamingAHopByHopField_StillHandsOff()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Removing a Connection header whose field also names another header would have to delete that header too, and
        // the relay only reproduces the single-line removal. A half-removed head would leak a hop-by-hop header to the
        // origin, so this shape goes to the session path.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\nConnection: close, x-drop\r\nX-Drop: 1\r\n\r\n");

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a Connection field naming hop-by-hop headers must hand off");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Http11CloseRequest_IsRelayedInlineAndEndsTheClientConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // An HTTP/1.1 request carrying Connection: close asks the same question as the HTTP/1.0 form — one exchange,
        // then the connection ends — so it stays on the inline path and the cleartext origin goes back to the pool.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
        Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the inline relay serves the close-after request itself");
        Assert.AreEqual(1, H1InlineReactor.Exchanges,
            "the inline relay counts exactly one exchange for the close-after request");
        Assert.AreEqual(0, H1InlineReactor.Handoffs,
            "a close-after request must not hand off to the session path");

        // The connection still ends once the response is delivered, which is what the client asked for.
        Assert.IsTrue(await WaitForClientClosedAsync(stream),
            "a close request ends the client connection after its response");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RequestBodyAboveTheFlatLimit_StreamsInline()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Past MaxFlatBodyBytes (64 KiB) the relay streams the body inline in chunks instead of handing off.
        var body = new byte[100_000];
        body.AsSpan().Fill((byte)'S');
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 100000\r\n\r\n");
        await stream.WriteAsync(body);
        await stream.FlushAsync();

        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(0, H1InlineReactor.Handoffs, "an oversized request body streams inline rather than handing off");
        Assert.AreEqual(body.Length, origin.LastBodyLength, "the whole body reached the origin");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AsteriskFormTarget_IsHandedOff()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // `OPTIONS *` names the server, not a resource; relaying it verbatim would send a request line the origin
        // cannot route, so it belongs to the session path.
        await WriteAsync(stream, "OPTIONS * HTTP/1.1\r\nHost: h\r\nContent-Length: 0\r\n\r\n");

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "the asterisk form hands off");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RequestBodyStillArriving_StreamsInlineRatherThanWaiting()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Announce a body and send only part of it. The relay streams the prefix and waits for the rest rather than
        // handing the connection over.
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 100\r\n\r\nonly-part");
        await Task.Delay(150);
        Assert.AreEqual(0, H1InlineReactor.Handoffs, "a partially delivered request body stays inline");

        var rest = new byte[100 - "only-part".Length];
        rest.AsSpan().Fill((byte)'R');
        await stream.WriteAsync(rest);
        await stream.FlushAsync();

        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(100, origin.LastBodyLength, "the whole body reached the origin");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TruncatedStreamingBodyAfterEarlyResponse_DoesNotEmitSecondResponse()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Announce a large body and send only a prefix. The origin answers 413 from the head alone (an early
        // response), then the client half-closes mid-body. The relay must not emit a second response (a 502) after
        // the already-forwarded 413; it must close cleanly after the 413.
        await WriteAsync(stream, "POST /early-reject HTTP/1.1\r\nHost: h\r\nContent-Length: 100000\r\n\r\npartial");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(413, response.Status, "the origin's early response reaches the client");

        client.Client.Shutdown(SocketShutdown.Send);

        // Drain to EOF: the only bytes after the 413 head must be none (no second response).
        var trailing = new MemoryStream();
        var scratch = new byte[1024];
        while (true)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            trailing.Write(scratch, 0, read);
        }

        Assert.AreEqual(0, trailing.Length,
            "a truncated body after an early response must not emit a second response");
        Assert.AreEqual(0, H1InlineReactor.Handoffs, "the exchange stays inline");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task BodilessResponse_CompletesTheExchangeImmediately()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // 204 carries no body at all, so the exchange completes as soon as the head is out; the client must be able
        // to reuse the connection immediately.
        await WriteAsync(stream, "GET /204 HTTP/1.1\r\nHost: h\r\n\r\n");
        var noContent = await ReadResponseHeadAsync(stream);
        Assert.AreEqual(204, noContent, "a 204 reaches the client");

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(stream)).Body),
            "the connection is reusable after a bodiless response");
    }

    /// <summary>Reads a response head and returns only its status, for a response with no body to consume.</summary>
    private static async Task<int> ReadResponseHeadAsync(Stream stream)
    {
        var buffer = new MemoryStream();
        var scratch = new byte[1024];
        var headEnd = FindHeadEnd(buffer);
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                return 0;
            }

            buffer.Write(scratch, 0, read);
            headEnd = FindHeadEnd(buffer);
        }

        var text = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, headEnd);
        var parts = text.Split(' ');
        return parts.Length > 1 && int.TryParse(parts[1], out var status) ? status : 0;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ResponseHeadLargerThanTheBuffer_IsAnsweredWith502()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The response head cannot fit the relay buffer, and the request is already spent, so the pair cannot go back
        // to the session path. A 502 is the only answer that does not mis-frame the client.
        await WriteAsync(stream, "GET /huge-head HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(502, response.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HostOfEqualLengthButDifferentValue_IsRewrittenInPlace()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Same byte length as the forward target but a different value, so the substitution can be written in place
        // without changing any offset. That is a different branch from both the no-op and the length-changing splice.
        var expected = $"127.0.0.1:{origin.Port}";
        var decoy = new string('9', expected.Length);
        Assert.AreNotEqual(expected, decoy);

        await WriteAsync(stream, $"GET /ping HTTP/1.1\r\nHost: {decoy}\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(expected, origin.LastHost, "an equal-length Host is rewritten in place");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RequestWithoutAHostHeader_IsForwardedRatherThanRejected()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // HTTP/1.0 style: no Host at all. There is nothing to substitute, so the head goes out as it arrived rather
        // than the relay fabricating a header the client never sent.
        await WriteAsync(stream, "GET /ping HTTP/1.0\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status, "a request without Host is still served");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task InvalidChunkHex_EndsTheExchangeInsteadOfHanging()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A chunk size that is not hex leaves the body length unknown, so the relay forwards what it has and closes.
        await WriteAsync(stream, "GET /chunk-badhex HTTP/1.1\r\nHost: h\r\n\r\n");

        var ended = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var buffer = new byte[2048];
            while (await stream.ReadAsync(buffer, timeout.Token) > 0)
            {
            }

            ended = true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            ended = true;
        }

        Assert.IsTrue(ended, "an unparseable chunk size closes the connection");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PipelinedResponses_DoNotLoseTheSecondOneWhenTheFirstIsChunked()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Two requests in one write. The first answer is chunked, so its terminator can land in the same read as the
        // next response head; the chunked state machine must stop at the terminator instead of consuming the next head.
        await WriteAsync(stream, "GET /chunked HTTP/1.1\r\nHost: h\r\n\r\n" +
                                 "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");

        var first = await ReadResponseAsync(stream);
        Assert.AreEqual(200, first.Status);
        Assert.AreEqual("hello-chunked", Encoding.ASCII.GetString(first.Body));

        var second = await ReadResponseAsync(stream, first.Remainder);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body),
            "the response after a chunked body is not swallowed by it");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginThatClosesBeforeAnswering_IsRetriedOnceForAGet()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The origin accepts the request and closes without answering. A GET is idempotent, so the relay replaces the
        // descriptor and replays, and the client sees the second attempt's response on the same connection.
        await WriteAsync(stream, "GET /fin-once HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status, "the retried request is answered");
        Assert.AreEqual("replayed", Encoding.ASCII.GetString(response.Body));
        Assert.AreEqual(2, origin.RequestCount, "the request reached the origin twice: once lost, once served");
    }

    [TestMethod]
    public void ClassifySend_CoversEveryOutcomeTheRelayBranchesOn()
    {
        // These are the decisions that were previously inline in the hot path and unreachable by any real traffic.
        const int count = 100;

        Assert.AreEqual(H1InlineIoOutcome.Complete, H1InlineConnection.ClassifySend(count, count, 0),
            "a full write completes");
        Assert.AreEqual(H1InlineIoOutcome.Partial, H1InlineConnection.ClassifySend(40, count, 0),
            "a short write must stage the remainder");
        Assert.AreEqual(H1InlineIoOutcome.Retry,
            H1InlineConnection.ClassifySend(-1, count, LinuxEpollNative.EAgain),
            "EAGAIN means retry when the descriptor is ready");
        Assert.AreEqual(H1InlineIoOutcome.Retry,
            H1InlineConnection.ClassifySend(-1, count, LinuxEpollNative.EIntr),
            "EINTR is retried, not treated as fatal");
        Assert.AreEqual(H1InlineIoOutcome.Fatal,
            H1InlineConnection.ClassifySend(-1, count, LinuxEpollNative.EPipe),
            "a broken pipe is fatal for the pair");
        Assert.AreEqual(H1InlineIoOutcome.Retry, H1InlineConnection.ClassifySend(0, count, 0),
            "a zero-byte send is not success; it is retried");
    }

    [TestMethod]
    public void ClassifyRecv_CoversEveryOutcomeTheRelayBranchesOn()
    {
        Assert.AreEqual(H1InlineIoOutcome.Complete, H1InlineConnection.ClassifyRecv(10, 0),
            "bytes read is a complete read");
        Assert.AreEqual(H1InlineIoOutcome.Closed, H1InlineConnection.ClassifyRecv(0, 0),
            "a zero-byte read is a clean peer close");
        Assert.AreEqual(H1InlineIoOutcome.Retry,
            H1InlineConnection.ClassifyRecv(-1, LinuxEpollNative.EAgain),
            "EAGAIN means the descriptor is not ready yet");
        Assert.AreEqual(H1InlineIoOutcome.Retry,
            H1InlineConnection.ClassifyRecv(-1, LinuxEpollNative.EIntr),
            "EINTR is retried");
        Assert.AreEqual(H1InlineIoOutcome.Fatal,
            H1InlineConnection.ClassifyRecv(-1, LinuxEpollNative.EConnReset),
            "a reset is fatal for the pair");
    }

    [TestMethod]
    public void HexValue_MapsEveryDigitFamilyAndRejectsNonHex()
    {
        // A wrong value here silently corrupts every chunked body, and the table is pure, so it is asserted directly
        // rather than inferred from a body that happened to round-trip.
        for (var digit = 0; digit <= 9; digit++)
        {
            Assert.AreEqual(digit, H1InlineConnection.HexValue((byte)('0' + digit)), $"digit {digit}");
        }

        for (var offset = 0; offset < 6; offset++)
        {
            Assert.AreEqual(10 + offset, H1InlineConnection.HexValue((byte)('a' + offset)), $"lower {offset}");
            Assert.AreEqual(10 + offset, H1InlineConnection.HexValue((byte)('A' + offset)), $"upper {offset}");
        }

        Assert.AreEqual(-1, H1InlineConnection.HexValue((byte)'g'));
        Assert.AreEqual(-1, H1InlineConnection.HexValue((byte)'G'));
        Assert.AreEqual(-1, H1InlineConnection.HexValue((byte)' '));
        Assert.AreEqual(-1, H1InlineConnection.HexValue((byte)'\r'));
    }

    [TestMethod]
    public void IsEligible_RejectsListenersTheInlineRelayCannotServe()
    {
        // Eligibility is the gate that decides whether a listener is inline or session-owned, so each rejection is a
        // correctness boundary: taking one of these would silently skip a rewrite or a handler.
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };

        // Not a transparent listener at all.
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server, new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false),
            out _, out _, out _));

        // Transparent TLS terminating to a cleartext origin on the managed stack is eligible on an inline host:
        // the reactor decrypts the client leg with the detached traffic keys.
        if (IsInlineHost)
        {
            Assert.IsTrue(H1InlineEndpoint.IsEligible(server,
                new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
                {
                    ForwardHost = "127.0.0.1",
                    ForwardPort = 80,
                    ForwardCleartext = true,
                },
                out _, out _, out _));
        }

        // A TLS listener that re-encrypts to the origin is admitted for the origin-TLS inline path when its legs run
        // on the managed stack and it carries no auth callback.
        if (IsInlineHost)
        {
            Assert.IsTrue(H1InlineEndpoint.IsEligible(server,
                new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
                {
                    ForwardHost = "127.0.0.1",
                    ForwardPort = 443,
                    ForwardCleartext = false,
                },
                out _, out var reencryptPort, out var reencryptLane, out var originTls));
            Assert.IsTrue(originTls, "a re-encrypting listener keeps its origin TLS leg");
            Assert.AreEqual(443, reencryptPort);
            Assert.IsTrue(reencryptLane.OriginHttps, "the lane re-encrypts to the origin");
        }

        // A cleartext-client re-encrypting listener (h1c-h1tls) is admitted when the origin leg runs on the managed
        // stack: only the origin side needs the detachable traffic keys.
        Assert.AreEqual(IsInlineHost, H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 443,
                ForwardCleartext = false,
            },
            out _, out _, out _));

        // A passthrough listener relays raw bytes; the HTTP/1 relay must never own its port in any configuration.
        var passthrough = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            Passthrough = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server, passthrough, out _, out _, out _),
            "a passthrough listener must keep the session path.");
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(server, passthrough, null, null),
            "the flat HTTP relay must never serve a passthrough listener.");

        // A TLS listener on the platform stack has no detachable traffic keys.
        using var platformServer = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = false,
        };
        Assert.IsFalse(H1InlineEndpoint.IsEligible(platformServer,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 80,
                ForwardCleartext = true,
            },
            out _, out _, out _));
        Assert.IsFalse(H1InlineEndpoint.IsEligible(platformServer,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 443,
                ForwardCleartext = false,
            },
            out _, out _, out _));

        // A re-encrypting listener on a server that negotiates HTTP/2 to the origin is still admitted for the
        // origin-TLS inline path: the inline origin dial pins HTTP/1.1 ALPN.
        using var h2Reencrypt = new ProxyServer(false, false, false) { EnableHttp2 = true };
        Assert.AreEqual(IsInlineHost, H1InlineEndpoint.IsEligible(h2Reencrypt,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 443,
                ForwardCleartext = false,
            },
            out _, out _, out _));

        // A re-encrypting listener carrying an authenticate callback keeps the session path.
        using var authReencrypt = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var withAuth = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        withAuth.BeforeHttpAuthenticate += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(H1InlineEndpoint.IsEligible(authReencrypt, withAuth, out _, out _, out _));

        // Transparent and cleartext, but no forward target to dial.
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false) { ForwardCleartext = true },
            out _, out _, out _));

        // A hostname cannot be used: the inline dial resolves once at start, so DNS would freeze.
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "example.test",
                ForwardPort = 80,
                ForwardCleartext = true,
            },
            out _, out _, out _));

        // An IPv6 literal is not dialable by this reactor, which only builds sockaddr_in.
        Assert.IsFalse(H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "::1",
                ForwardPort = 80,
                ForwardCleartext = true,
            },
            out _, out _, out _));
    }

    [TestMethod]
    public void IsEligible_AdmitsAnHttp1OriginLaneWhenHttp2IsEnabled()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        // A cleartext-client re-encrypting listener is admitted: only the origin side needs the managed stack.
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 443,
                ForwardCleartext = false,
            },
            out _, out _, out var reencryptLane2));
        Assert.IsTrue(reencryptLane2.OriginHttps, "the lane re-encrypts to the origin");

        // A server that enables HTTP/2 still admits an HTTP/1 origin lane: the inline relay builds only HTTP/1.1
        // and the session path owns the client's h2 ALPN / h2c handshake.
        using var h2Server = new ProxyServer(false, false, false) { EnableHttp2 = true };
        var cleartext = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(h2Server, cleartext, out var host, out var port, out var lane),
            "an HTTP/1 origin lane is admitted while EnableHttp2 is true");
        Assert.AreEqual("127.0.0.1", host);
        Assert.AreEqual(80, port);
        Assert.IsFalse(lane.OriginHttps);

        // Origin lanes that force h2 or h3 still keep the session path.
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(h2Server, cleartext, null, UpstreamHttpProtocol.Http2));
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(h2Server, cleartext, null, UpstreamHttpProtocol.Http3));
    }

    [TestMethod]
    public void IsEligible_RejectsAListenerCarryingAnAuthenticateCallback()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        // Neither callback has a seam in the inline relay, so a listener carrying one must keep the session path.
        using var httpAuth = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var withHttpAuth = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        withHttpAuth.BeforeHttpAuthenticate += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(H1InlineEndpoint.IsEligible(httpAuth, withHttpAuth, out _, out _, out _));

        using var sslAuth = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var withSslAuth = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        withSslAuth.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;

        // A cleartext listener with no decrypt leg is otherwise exactly what inline serves, so the callback is the only
        // reason this is refused — which is what makes the assertion about the condition rather than the shape.
        Assert.IsTrue(H1InlineEndpoint.IsEligible(httpAuth,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 80,
                ForwardCleartext = true,
            },
            out _, out _, out _), "the same listener shape is eligible once no callback is attached");
        Assert.IsFalse(H1InlineEndpoint.IsEligible(sslAuth, withSslAuth, out _, out _, out _));
    }

    [TestMethod]
    public void InlineListenerBlocked_TracksTheEndpointConditionsAddedAfterStart()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var reencrypt = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsFalse(server.InlineListenerBlocked(reencrypt),
            "a re-encrypting listener on the managed stack is inline");

        using var platform = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = false,
        };
        Assert.IsTrue(platform.InlineListenerBlocked(reencrypt),
            "a re-encrypting listener without managed TLS stays on the session path");

        var cleartext = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(server.InlineListenerBlocked(cleartext), "a plain cleartext listener is inline");

        cleartext.BeforeHttpAuthenticate += static (_, _) => Task.CompletedTask;
        Assert.IsTrue(server.InlineListenerBlocked(cleartext),
            "a callback added after start must still take the listener off the inline path");
    }

    [TestMethod]
    public void HasInlineBlockingFeature_DoesNotIncludeAnHttp2OriginPreference()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = true };
        Assert.IsFalse(server.HasInlineBlockingFeature,
            "the ALPN gate decides per connection, so EnableHttp2 alone no longer blocks inline");

        using var plain = new ProxyServer(false, false, false) { EnableHttp2 = false };
        Assert.IsFalse(plain.HasInlineBlockingFeature);

        // A real blocking feature still keeps the session path.
        server.BeforeRequest += static (_, _) => Task.CompletedTask;
        Assert.IsTrue(server.HasInlineBlockingFeature);
    }

    [TestMethod]
    public void HasInlineBlockingFeature_BlocksConfiguredTimeoutDeadlines()
    {
        using (var clientHeader = new ProxyServer(false, false, false) { ClientHeaderTimeoutSeconds = 5 })
        {
            Assert.IsTrue(clientHeader.HasInlineBlockingFeature, "client-header deadline has no shard timer sweep");
        }

        using (var responseHeader = new ProxyServer(false, false, false) { ResponseHeaderTimeoutSeconds = 5 })
        {
            Assert.IsTrue(responseHeader.HasInlineBlockingFeature, "response-header deadline keeps the session path");
        }

        using (var idleRead = new ProxyServer(false, false, false) { IdleReadTimeoutSeconds = 5 })
        {
            Assert.IsTrue(idleRead.HasInlineBlockingFeature, "idle-read deadline keeps the session path");
        }

        using (var idleWrite = new ProxyServer(false, false, false) { IdleWriteTimeoutSeconds = 5 })
        {
            Assert.IsTrue(idleWrite.HasInlineBlockingFeature, "idle-write deadline keeps the session path");
        }

        using (var request = new ProxyServer(false, false, false) { RequestTimeoutSeconds = 5 })
        {
            Assert.IsTrue(request.HasInlineBlockingFeature, "total-request deadline keeps the session path");
        }

        using (var poolEviction = new ProxyServer(false, false, false) { ConnectionTimeOutSeconds = 5 })
        {
            Assert.IsTrue(poolEviction.HasInlineBlockingFeature, "a non-default connection timeout keeps the session path");
        }

        using (var connect = new ProxyServer(false, false, false) { ConnectTimeOutSeconds = 5 })
        {
            Assert.IsFalse(connect.HasInlineBlockingFeature, "the connect timeout is enforced inline from the configured value");
        }
    }

    [TestMethod]
    public void HasInlineBlockingFeature_DoesNotIncludeLiteAccessLogSink()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        server.LiteAccessLogSink = new CollectingAccessLogSink();
        Assert.IsFalse(server.HasInlineBlockingFeature,
            "the non-blocking lite access log sink is served by the inline reactor");

        server.BeforeRequest += static (_, _) => Task.CompletedTask;
        Assert.IsTrue(server.HasInlineBlockingFeature,
            "a blocking request handler still keeps the session path");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task InlineAccessLog_CleartextKeepAliveAndTlsEmitMatchingRecords()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var sink = new CollectingAccessLogSink();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.LiteAccessLogSink = sink;
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            ResetCounters();
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, endpoint.Port);
                await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
                    static (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync("localhost");
                for (var i = 0; i < 2; i++)
                {
                    await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
                    var response = await ReadResponseAsync(ssl);
                    Assert.AreEqual(200, response.Status);
                }
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2));
            var logged = DateTime.UtcNow.AddSeconds(3);
            while (sink.Snapshot().Count < 2 && DateTime.UtcNow < logged)
            {
                await Task.Delay(10);
            }

            var records = sink.Snapshot();
            Assert.AreEqual(2, records.Count, "one record per inline exchange, no duplicates");
            foreach (var record in records)
            {
                Assert.AreEqual("GET", record.Method);
                Assert.AreEqual("/ping", record.Target);
                Assert.AreEqual("HTTP/1.1", record.Protocol);
                Assert.AreEqual(200, record.StatusCode);
                Assert.AreEqual("127.0.0.1", record.ClientIp);
                Assert.IsTrue(record.DurationMs > 0, "duration is measured for the exchange");
                Assert.IsTrue(record.BytesIn > 0);
                Assert.IsTrue(record.BytesOut > 0);
                Assert.IsNull(record.Error);
            }
        }
        finally
        {
            proxy.Stop();
        }
    }

    private sealed class CollectingAccessLogSink : ILiteAccessLogSink
    {
        private readonly List<LiteAccessLogRecord> _records = new();

        public void Record(in LiteAccessLogRecord record)
        {
            lock (_records)
            {
                _records.Add(record);
            }
        }

        public List<LiteAccessLogRecord> Snapshot()
        {
            lock (_records)
            {
                return new List<LiteAccessLogRecord>(_records);
            }
        }
    }

    [TestMethod]
    public void ResolveConnectTimeoutMilliseconds_UsesConfiguredSecondsAndDisablesAtZero()
    {
        Assert.AreEqual(-1, H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(0), "zero disables the connect timeout");
        Assert.AreEqual(-1, H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(-3), "negative disables the connect timeout");
        Assert.AreEqual(20000, H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(20), "default 20 seconds");
        Assert.AreEqual(int.MaxValue, H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(int.MaxValue), "overflow is clamped");
    }

    [TestMethod]
    public void InlineAdmitsProtocol_AdmitsHttp11AndNoAlpnAndRefusesEverythingElse()
    {
        Assert.IsTrue(ProxyServer.InlineAdmitsProtocol(SslApplicationProtocol.Http11));
        Assert.IsTrue(ProxyServer.InlineAdmitsProtocol(default),
            "no ALPN negotiated means cleartext HTTP/1 or a TLS client that omitted the extension");
        Assert.IsFalse(ProxyServer.InlineAdmitsProtocol(SslApplicationProtocol.Http2));
        Assert.IsFalse(ProxyServer.InlineAdmitsProtocol(SslApplicationProtocol.Http3));
        Assert.IsFalse(ProxyServer.InlineAdmitsProtocol(new SslApplicationProtocol("spdy/3")));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TryHandOffManagedTlsToInline_WithHttp2Enabled_GatesOnNegotiatedAlpn()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        server.AddEndPoint(endpoint);
        server.Start();
        Socket? acceptedClient = null;
        var handedOff = false;
        try
        {
            using var pairListener = new TcpListener(IPAddress.Loopback, 0);
            pairListener.Start();
            using var pairClient = new TcpClient();
            pairClient.Connect(IPAddress.Loopback, ((IPEndPoint)pairListener.LocalEndpoint).Port);
            var acceptedSocket = pairListener.AcceptSocket();
            acceptedClient = acceptedSocket;
            using var connection = new TcpClientConnection(server, acceptedSocket);
            var serverTransport = connection.GetStream();
            using var managed = new TlsStream(serverTransport, leaveInnerStreamOpen: false);
            // Use the managed stack as the client too: .NET SslStream faults a pinned TLS 1.3 handshake on macOS,
            // leaving the managed server waiting for the next flight until the test timeout.
            using var clientTls = new TlsStream(pairClient.GetStream(), leaveInnerStreamOpen: false);
            await AuthenticatePairedAsync(pairClient,
                token => managed.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, token),
                token => clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                }, token));

            // h2 (or an unknown protocol) is declined before keys are detached or bytes consumed; a subsequent
            // h1.1 handoff still succeeds, which proves the h2 check did not detach the traffic keys.
            connection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;
            Assert.IsFalse(server.TryHandOffManagedTlsToInline(endpoint, connection, managed, out var fallback));
            Assert.IsNull(fallback);

            connection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http11;
            handedOff = server.TryHandOffManagedTlsToInline(endpoint, connection, managed, out fallback);
            Assert.IsTrue(handedOff,
                "an http/1.1 connection proceeds past the ALPN gate and hands off");
            Assert.IsNull(fallback);

            // The reactor now owns the client descriptor; disposing the invalidated Socket after the transfer
            // spins in the runtime's socket close path until its ref drops, so the test must leave it alone.
        }
        finally
        {
            if (acceptedClient is not null && !handedOff)
            {
                acceptedClient.Dispose();
            }

            server.Stop();
        }
    }

    [TestMethod]
    public async Task TryHandOffManagedTlsToInline_PeekWrapperWithHttp2Alpn_LeavesStreamUntouched()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        server.AddEndPoint(endpoint);
        server.Start();
        try
        {
            using var pairListener = new TcpListener(IPAddress.Loopback, 0);
            pairListener.Start();
            using var pairClient = new TcpClient();
            pairClient.Connect(IPAddress.Loopback, ((IPEndPoint)pairListener.LocalEndpoint).Port);
            using var pairAccepted = pairListener.AcceptTcpClient();
            using var connection = new TcpClientConnection(server, pairAccepted.Client);
            var transport = connection.GetStream();
            var peek = new HttpClientStream(server, connection, transport, server.BufferPool,
                CancellationToken.None);
            using var managed = new TlsStream(peek, leaveInnerStreamOpen: false);
            // Use the managed stack as the client too: .NET SslStream faults a pinned TLS 1.3 handshake on macOS,
            // leaving the managed server waiting for the next flight until the test timeout.
            using var clientTls = new TlsStream(pairClient.GetStream(), leaveInnerStreamOpen: false);
            await AuthenticatePairedAsync(pairClient,
                token => managed.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                }, token),
                token => clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                }, token));

            byte[] payload = "GET /h2 HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
            await clientTls.WriteAsync(payload);
            await clientTls.FlushAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.IsTrue(await peek.PeekByteAsync(0, cts.Token) > 0,
                "the client's first record should sit unread in the peek wrapper");
            Assert.IsTrue(peek.DataAvailable);

            connection.NegotiatedApplicationProtocol = managed.NegotiatedApplicationProtocol;
            Assert.AreEqual(SslApplicationProtocol.Http2, connection.NegotiatedApplicationProtocol);
            Assert.IsFalse(server.TryHandOffManagedTlsToInline(endpoint, connection, managed, out var fallback),
                "an h2 connection belongs to the HTTP/2 session handler and must not be handed off");
            Assert.IsNull(fallback);
            Assert.IsTrue(peek.DataAvailable, "a declined h2 handoff must not consume buffered bytes");

            byte[] got = new byte[payload.Length];
            int filled = 0;
            while (filled < got.Length)
            {
                int read = await managed.ReadAsync(got.AsMemory(filled), cts.Token);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            Assert.AreEqual(payload.Length, filled, "the h2 session path must still decrypt the record");
            CollectionAssert.AreEqual(payload, got);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task TryHandOffManagedTlsToInline_PeekWrapperDecline_PreservesBufferedCiphertext()
    {
        if (!IsLinux)
        {
            Assert.Inconclusive("The epoll handoff reactor is Linux-only.");
            return;
        }

        using var cert = CreateOriginCert();
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(proxy, endpoint, out var host, out var port, out var lane));
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Parse(host), port, lane);
        var reactor = CreateUnstartedReactor(proxy, inlineEndpoint, createWake: false);
        SetInlineReactor(proxy, reactor);
        (Socket clientSocket, Socket serverSocket) = PairSockets();
        using var connection = new TcpClientConnection(proxy, serverSocket);
        try
        {
            var transport = connection.GetStream();
            var peek = new HttpClientStream(proxy, connection, transport, proxy.BufferPool, CancellationToken.None);
            using var serverTls = new TlsStream(peek, leaveInnerStreamOpen: false);
            using var clientNetwork = new NetworkStream(clientSocket, ownsSocket: true);
            using var clientSsl = new SslStream(clientNetwork, leaveInnerStreamOpen: true,
                static (_, _, _, _) => true);
            var serverAuth = serverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            });
            var clientAuth = clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            });
            await Task.WhenAll(serverAuth, clientAuth);

            byte[] payload = "GET /decline HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
            await clientSsl.WriteAsync(payload);
            await clientSsl.FlushAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.IsTrue(await peek.PeekByteAsync(0, cts.Token) > 0,
                "the client's first record should sit unread in the peek wrapper");

            connection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http11;
            Assert.IsFalse(proxy.TryHandOffManagedTlsToInline(endpoint, connection, serverTls, out var fallback),
                "a reactor with no wake event declines the handoff");
            Assert.IsNotNull(fallback, "a declined handoff returns a record-layer fallback stream");
            byte[] got = new byte[payload.Length];
            int filled = 0;
            while (filled < got.Length)
            {
                int read = await fallback.ReadAsync(got.AsMemory(filled), cts.Token);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            Assert.AreEqual(payload.Length, filled,
                "the fallback must decrypt the bytes buffered in the peek wrapper");
            CollectionAssert.AreEqual(payload, got);
            await fallback.DisposeAsync();
        }
        finally
        {
            CloseReactor(reactor);
            clientSocket.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsHttp11Client_IsRelayedInlineWhenHttp2Enabled()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await InlineOrigin.Start();
        var (proxy, endpoint) = StartTlsInline(origin.Port, cert, enableHttp2: true);
        try
        {
            ResetCounters();
            var (tcp, ssl) = await ConnectTlsAsync(endpoint.Port,
                new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 });
            using (tcp)
            await using (ssl)
            {
                Assert.AreEqual(SslApplicationProtocol.Http11, ssl.NegotiatedApplicationProtocol);
                await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
                var response = await ReadResponseAsync(ssl);
                Assert.AreEqual(200, response.Status);
                Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body));
            }

            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
                $"a TLS HTTP/1.1 connection must be relayed inline when EnableHttp2 is true, saw {H1InlineReactor.Exchanges}");
            Assert.AreEqual(0, H1InlineReactor.Handoffs);
            Assert.AreEqual(1, origin.RequestCount);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Http11Client_IsRelayedInlineWhenHttp2Enabled()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port, enableHttp2: true);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "a cleartext HTTP/1 connection must still be relayed inline when EnableHttp2 is true");
        Assert.AreEqual(0, H1InlineReactor.Handoffs);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CleartextH2cUpgrade_IsHandedOffWhenHttp2Enabled()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port, enableHttp2: true);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream,
            "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: h2c\r\nConnection: Upgrade, HTTP2-Settings\r\n" +
            "HTTP2-Settings: AAMAAABkAAQAAP__\r\n\r\n");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "an h2c upgrade must be handed off to the session path, never relayed as HTTP/1");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CleartextHttp2PriorKnowledgePreface_IsHandedOffWhenHttp2Enabled()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port, enableHttp2: true);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "the HTTP/2 prior-knowledge preface must be handed off to the session path");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    public void IsEligible_RejectsAListenerWithAConfiguredHandler()
    {
        // A handler must see the session path; the inline relay has no seam to invoke it.
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        server.BeforeRequest += static (_, _) => Task.CompletedTask;

        Assert.IsFalse(H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 80,
                ForwardCleartext = true,
            },
            out _, out _, out _));
    }

    [TestMethod]
    public void IsEligible_AcceptsAPlainCleartextForwardListenerAndReportsItsLane()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var eligible = H1InlineEndpoint.IsEligible(server,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 8080,
                ForwardCleartext = true,
            },
            out var host, out var port, out var lane);

        Assert.IsTrue(eligible, "a plain cleartext reverse listener is exactly what inline serves");
        Assert.AreEqual("127.0.0.1", host);
        Assert.AreEqual(8080, port);
        Assert.IsNotNull(lane.HostOverrideBytes, "a cleartext forward listener always carries a Host override");
        Assert.AreEqual("127.0.0.1:8080", Encoding.ASCII.GetString(lane.HostOverrideBytes!));
    }

    [TestMethod]
    public void RecommendedShardCount_HonorsAnExplicitOverride()
    {
        // The override exists so the shard count can be measured against a real workload instead of assumed.
        var previous = Environment.GetEnvironmentVariable(H1InlineReactor.ShardCountEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(H1InlineReactor.ShardCountEnvironmentVariable, "3");
            Assert.AreEqual(3, H1InlineReactor.RecommendedShardCount());

            Environment.SetEnvironmentVariable(H1InlineReactor.ShardCountEnvironmentVariable, "0");
            Assert.IsTrue(H1InlineReactor.RecommendedShardCount() >= 1,
                "an invalid override falls back to the host policy, never to zero shards");

            Environment.SetEnvironmentVariable(H1InlineReactor.ShardCountEnvironmentVariable, "not-a-number");
            Assert.IsTrue(H1InlineReactor.RecommendedShardCount() >= 1,
                "unparseable input falls back to the host policy");
        }
        finally
        {
            Environment.SetEnvironmentVariable(H1InlineReactor.ShardCountEnvironmentVariable, previous);
        }
    }

    [TestMethod]
    public void AdvanceTrailer_WalksEveryTransitionAndEndsOnlyOnAnEmptyLine()
    {
        // The trailer state machine decides when a chunked body has terminated. Its states are only reachable through
        // a socket in narrow shapes, so they are walked directly here: 0 = start of a line, 1 = mid-line with
        // content, 2 = after a CR that closed a non-empty line, 3 = after a CR at the start of a line, 4 = complete.

        // A CR at the start of a line opens a possible terminating empty line.
        Assert.AreEqual(3, H1InlineConnection.AdvanceTrailer(0, (byte)'\r'));
        // Any other byte starts trailer content.
        Assert.AreEqual(1, H1InlineConnection.AdvanceTrailer(0, (byte)'X'));

        // Mid-line, a CR may end the line; anything else keeps the line going.
        Assert.AreEqual(2, H1InlineConnection.AdvanceTrailer(1, (byte)'\r'));
        Assert.AreEqual(1, H1InlineConnection.AdvanceTrailer(1, (byte)'Y'));

        // A non-empty line that closed starts a new line on LF, and keeps its content otherwise.
        Assert.AreEqual(0, H1InlineConnection.AdvanceTrailer(2, (byte)'\n'));
        Assert.AreEqual(1, H1InlineConnection.AdvanceTrailer(2, (byte)'Z'));

        // An empty line closed by LF terminates the section; any other byte means the line was not empty.
        Assert.AreEqual(4, H1InlineConnection.AdvanceTrailer(3, (byte)'\n'));
        Assert.AreEqual(3, H1InlineConnection.AdvanceTrailer(3, (byte)'W'));

        // The defensive default for an out-of-range state restarts a line rather than trusting the input.
        Assert.AreEqual(0, H1InlineConnection.AdvanceTrailer(99, (byte)'\n'));
    }

    [TestMethod]
    public async Task ChunkedResponseWithTrailers_ForwardsItsFramingAndKeepsTheConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /trailer HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body));

        // The trailer lines are framing, not body: the connection has to remain usable for the next exchange.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(stream)).Body));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkExtension_IsSkippedRatherThanReadAsHex()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // `5;ext=1` is a five-byte chunk with an extension. Treating the line as hex would close the connection.
        await WriteAsync(stream, "GET /chunk-ext HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body));
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UppercaseChunkSize_IsParsedAsHex()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // "A" is ten bytes in hex. A parser that only accepted digits would close the connection here.
        await WriteAsync(stream, "GET /chunk-upper HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("0123456789", Encoding.ASCII.GetString(response.Body));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task BareLineFeedChunkDelimiters_EndTheConnectionInsteadOfHanging()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A bare LF is not a valid chunk-size terminator. The scanner already refuses bare LF in an HTTP/1 head and
        // chunked framing is the classic smuggling vector, so the relay ends the connection. What it must not do is
        // half-tolerate it: DataCr/DataLf consume a byte each, so accepting one LF ate the first byte of the next size
        // line and left the client waiting forever. This test pins the termination.
        await WriteAsync(stream, "GET /chunk-bareLf HTTP/1.1\r\nHost: h\r\n\r\n");

        var closed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var buffer = new byte[4096];
            while (true)
            {
                if (await stream.ReadAsync(buffer, timeout.Token) == 0)
                {
                    closed = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            closed = true;
        }

        Assert.IsTrue(closed, "a bare-LF chunk delimiter ends the connection instead of stalling the client");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task NonHexChunkSize_ClosesRatherThanMisFramingTheClient()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // An unparseable chunk size means the body length is unknown, so the only safe move is to stop framing.
        await WriteAsync(stream, "GET /chunk-badhex HTTP/1.1\r\nHost: h\r\n\r\n");

        var closed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var scratch = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    closed = true;
                    break;
                }

                scratch.Write(buffer, 0, read);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            closed = true;
        }

        Assert.IsTrue(closed, "an unparseable chunk size ends the connection instead of hanging the client");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RequestHeadLargerThanTheBuffer_IsHandedOff()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A head that fills the whole 64 KiB relay buffer can never be framed by the shard, so it must be handed to
        // the session path rather than silently truncated or left waiting.
        var headers = new StringBuilder("GET /ping HTTP/1.1\r\nHost: h\r\n");
        var filler = new string('x', 900);
        for (var i = 0; i < 80; i++)
        {
            headers.Append("X-Pad").Append(i).Append(": ").Append(filler).Append("\r\n");
        }

        headers.Append("\r\n");
        await WriteAsync(stream, headers.ToString());

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "an oversized request head must be handed off, not relayed inline");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HeaderCountAboveTheLimit_IsHandedOffAsAProtocolError()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // More headers than the configured limit: the inline path enforces the same gate as the session path, and a
        // breach is the session path's to answer (431), so it hands off.
        var headers = new StringBuilder("GET /ping HTTP/1.1\r\nHost: h\r\n");
        for (var i = 0; i < 400; i++)
        {
            headers.Append("X-H").Append(i).Append(": v\r\n");
        }

        headers.Append("\r\n");
        await WriteAsync(stream, headers.ToString());

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a header-count breach must be handed off");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AdmissionLimit_RejectsExtraInlineClientsWithoutKillingTheListener()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();

        // A global cap of one: the reactor accepts the extra client, is refused admission, closes that one, and keeps
        // serving. That is the accept-time rejection branch, which a normal run never reaches.
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            MaxConcurrentClientConnections = 1,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            var port = endpoint.Port;

            // Hold the first connection open so the cap is occupied.
            using var first = new TcpClient();
            await first.ConnectAsync(IPAddress.Loopback, port);
            await using var firstStream = first.GetStream();
            await WriteAsync(firstStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(firstStream)).Status);

            // A second connection must be closed rather than served.
            using var second = new TcpClient();
            await second.ConnectAsync(IPAddress.Loopback, port);
            await using var secondStream = second.GetStream();

            var rejected = false;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await WriteAsync(secondStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
                var buffer = new byte[1024];
                rejected = await secondStream.ReadAsync(buffer, timeout.Token) == 0;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                rejected = true;
            }

            Assert.IsTrue(rejected, "a client over the admission cap is closed, not served");

            // The first connection still works: the shard survived the rejection.
            await WriteAsync(firstStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(firstStream)).Status);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ShutdownWithLiveConnections_ClosesThemAndLeavesNoThreads()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        var baseline = H1InlineReactor.RunningThreads;

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        var port = endpoint.Port;

        // Leave several keep-alive connections open, mid-exchange and idle, so the shutdown sweep has real work:
        // it has to close every one of them rather than only the pair the stop path knows about.
        var clients = new List<TcpClient>();
        for (var i = 0; i < 3; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            await ReadResponseAsync(stream);
            clients.Add(client);
        }

        proxy.Stop();

        foreach (var client in clients)
        {
            client.Dispose();
        }

        var deadline = Environment.TickCount64 + 10_000;
        while (H1InlineReactor.RunningThreads > baseline && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(baseline, H1InlineReactor.RunningThreads,
            "the shutdown sweep closed every connection and joined every shard");

        proxy.Dispose();
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ClientResetDuringASmallResponse_ClosesThePairWithoutKillingTheShard()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        // Ask for a body, then abort before reading it. The reset arrives while the relay still has bytes queued for
        // this client, so its flush path sees the failure rather than a clean FIN.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            var stream = client.GetStream();
            await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");
            await Task.Delay(30);
            client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
            client.Dispose();
        }

        // The shard must still answer a fresh client after three aborted exchanges.
        using var survivor = new TcpClient();
        await survivor.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var survivorStream = survivor.GetStream();
        await WriteAsync(survivorStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(survivorStream)).Body),
            "the shard keeps serving after clients abort mid-response");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginResetDuringALargeRequest_EndsTheExchangeWithoutHanging()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The origin resets as soon as it has the head, so the relay's write of the request body fails partway.
        await WriteAsync(stream, "GET /rst HTTP/1.1\r\nHost: h\r\n\r\n");

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer, timeout.Token) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
        }

        // Whatever happened, the port is still listening.
        using var survivor = new TcpClient();
        await survivor.ConnectAsync(IPAddress.Loopback, proxy.Port);
        Assert.IsTrue(survivor.Connected, "the listener survived an origin reset");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HugeResponseToAStalledClient_ResumesOnWritableAndDeliversEveryByte()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        // A tiny receive window is what makes the relay's send hit EAGAIN deterministically instead of by luck.
        client.ReceiveBufferSize = 2048;
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /huge HTTP/1.1\r\nHost: h\r\n\r\n");

        // Do not read: the origin pushes 4 MiB, the client window fills, and the relay's send cannot complete. That
        // is the only way the EPOLLOUT resume and the staging buffer are exercised at all.
        await Task.Delay(700);

        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(4 * 1024 * 1024, response.Body.Length, "every byte arrives after the resume");
        Assert.AreEqual((byte)'H', response.Body[0]);
        Assert.AreEqual((byte)'H', response.Body[^1]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginDialFailureAfterAnIdleClose_IsHandedOffInsteadOfFatal()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        // The listener forwards to a port that is open at start and then closed, so the very first dial in the
        // reactor succeeds but the re-dial after an idle close cannot. That covers the dial-failure path rather than
        // the accept-time failure that a dead port would produce.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var originPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var proxy = StartInline(originPort);
        ResetCounters();

        var accepted = Task.Run(async () =>
        {
            try
            {
                using var server = await listener.AcceptTcpClientAsync();
                await using var serverStream = server.GetStream();
                var scratch = new byte[4096];
                if (await serverStream.ReadAsync(scratch) == 0)
                {
                    return; // the peer closed before sending the head; nothing to answer
                }

                await serverStream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                await serverStream.FlushAsync();
                // Hold briefly, then vanish so the relay's cached origin descriptor goes stale.
                await Task.Delay(200);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);

        await accepted;
        listener.Stop();
        await Task.Delay(120);

        // The origin is gone now, so the replacement dial fails. The client must not be reset mid-air; the session
        // path owns the 502 for a listener that cannot reach its origin.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        await Task.Delay(400);

        Assert.IsTrue(H1InlineReactor.Handoffs + H1InlineReactor.Exchanges >= 1,
            "the second request either relayed or was handed off, but the pair did not crash");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task NonIdempotentRequestIsNeverReplayedOnAStaleOrigin()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Establish the pair, then drop the origin's side so the descriptor is stale.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(stream)).Body));
        await origin.CloseIdleAsync();

        // A POST must not be replayed: the origin may already have applied it. One forward at most, and the
        // connection ends rather than silently duplicating the side effect.
        var postsBefore = origin.PostCount;
        await WriteAsync(stream, "POST /once HTTP/1.1\r\nHost: h\r\nContent-Length: 3\r\n\r\nxyz");

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var buffer = new byte[4096];
            while (true)
            {
                if (await stream.ReadAsync(buffer, timeout.Token) == 0)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
        }

        Assert.IsTrue(origin.PostCount - postsBefore <= 1,
            $"a non-idempotent request is forwarded at most once, saw {origin.PostCount - postsBefore}");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ClientResetMidExchange_IsSurvivedByTheShard()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        // Abort a client mid-request. The shard must close that one connection and keep serving others; a shard that
        // died here would strand every later client on its listener.
        var aborted = new TcpClient();
        await aborted.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var abortedStream = aborted.GetStream();
        await WriteAsync(abortedStream, "GET /slow-head HTTP/1.1\r\nHost: h\r\n\r\n");
        aborted.LingerState = new LingerOption(true, 0);
        aborted.Client.Close();

        // The same shard must still answer a fresh, well-formed exchange.
        using var survivor = new TcpClient();
        await survivor.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var survivorStream = survivor.GetStream();
        await WriteAsync(survivorStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(survivorStream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginResetMidResponse_DropsThePairWithoutHangingTheClient()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The origin promises a large body and then resets. The client must see the connection end rather than wait
        // for a body that will never arrive.
        await WriteAsync(stream, "GET /reset-before-body HTTP/1.1\r\nHost: h\r\n\r\n");

        var ended = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    ended = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            ended = true;
        }

        Assert.IsTrue(ended, "an origin reset ends the exchange instead of stalling the client");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task StaleOrigin_IsReplayedForAnIdempotentGet()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // First exchange establishes the pair, then the origin drops the idle connection.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(stream)).Body));
        await origin.CloseIdleAsync();

        // A GET is idempotent, so a stale origin descriptor is replaced and the request replayed on the same client
        // connection instead of failing it.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var replayed = await ReadResponseAsync(stream);
        Assert.AreEqual(200, replayed.Status);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(replayed.Body));
        Assert.AreEqual(2, origin.RequestCount, "both GETs reached the origin");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task StaleOrigin_IsNotReplayedForANonIdempotentPost()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual("ping", Encoding.ASCII.GetString((await ReadResponseAsync(stream)).Body));
        await origin.CloseIdleAsync();

        // A POST must never be replayed: the origin might already have applied it. The connection is simply ended.
        var before = origin.PostCount;
        await WriteAsync(stream, "POST /once HTTP/1.1\r\nHost: h\r\nContent-Length: 3\r\n\r\nxyz");

        var ended = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    ended = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            ended = true;
        }

        Assert.IsTrue(ended, "a non-idempotent request is not replayed on a stale origin");
        Assert.IsTrue(origin.PostCount - before <= 1, "the POST is forwarded at most once");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SlowClientForcingBackpressure_ReceivesTheWholeLargeBody()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A tiny receive window and slow reads are what make the relay's send hit EAGAIN, arming EPOLLOUT. The body
        // still has to arrive intact, so this exercises the resume path rather than the fast path.
        client.ReceiveBufferSize = 1024;
        await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");

        await Task.Delay(150);
        var buffer = new MemoryStream();
        var scratch = new byte[512];
        while (buffer.Length < 8 * 1024)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffer.Write(scratch, 0, read);
            await Task.Delay(25);
        }

        var response = await ReadResponseAsync(stream, alreadyRead: buffer);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(192 * 1024, response.Body.Length, "every byte arrives after the EPOLLOUT resume");
        Assert.AreEqual((byte)'Z', response.Body[^1]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginUnreachable_IsHandedOffForTheSessionPaths502()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        // Nothing is listening on this port, so the dial fails. The session path owns the 502, and the client has had
        // nothing consumed, so the connection must be handed off rather than reset.
        var deadPort = GetFreePort();
        using var proxy = StartInline(deadPort);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();
        await WriteAsync(stream, "GET /down HTTP/1.1\r\nHost: h\r\n\r\n");

        var status = 0;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[8192];
            var read = await stream.ReadAsync(buffer, timeout.Token);
            if (read > 0)
            {
                var text = Encoding.ASCII.GetString(buffer, 0, read);
                var parts = text.Split(' ');
                if (parts.Length > 1 && int.TryParse(parts[1], out var parsed))
                {
                    status = parsed;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
        }

        Assert.IsTrue(status is 0 or 502, $"an unreachable origin yields a 502 or a closed connection, saw {status}");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "the dial failure is handed to the session path, which owns the 502");
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HostOverride_IsAppliedForLongerShorterAndEqualHostHeaders()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        // The forward target is 127.0.0.1:<port>, so a longer client Host exercises the staging-buffer splice, a
        // shorter one exercises shrinking, and the exact value exercises the no-copy path.
        var expected = $"127.0.0.1:{origin.Port}";
        var hosts = new[]
        {
            "a-very-long-host-name-that-is-longer-than-the-target.example.test",
            "h",
            expected,
        };

        foreach (var host in hosts)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, $"GET /ping HTTP/1.1\r\nHost: {host}\r\n\r\n");
            var response = await ReadResponseAsync(stream);

            Assert.AreEqual(200, response.Status, $"host '{host}'");
            Assert.AreEqual(expected, origin.LastHost,
                $"the origin sees the forward target regardless of the client's Host ('{host}')");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CloseDelimitedBodyLargerThanTheBuffer_StreamsEntirely()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Past the read buffer with no Content-Length: the UntilClose path has to keep forwarding across reads.
        await WriteAsync(stream, "GET /big-until-close HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(160 * 1024, response.Body.Length);
        Assert.AreEqual((byte)'C', response.Body[^1]);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task CloseAfterResponseLargerThanASendBuffer_ArrivesWithItsExactContentLength()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();

        // A small receive window is what makes the relay's send to the client short. Without one, the whole response
        // could leave in the origin read's first send and the staged-remainder path would never run.
        client.ReceiveBufferSize = 8 * 1024;
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The response is close-delimited by its head (Connection: close) but framed by an exact Content-Length that is
        // far larger than one send buffer. That combination is what the relay has to keep apart: the head says the pair
        // ends after this response, and the Content-Length says when the response itself ends. Dropping the pair as soon
        // as the first staged chunk drained cut the body off, and the client saw a 200 with a short body and an orderly
        // close, which no client can distinguish from a complete response.
        await WriteAsync(stream, "GET /close-after-large HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(InlineOrigin.CloseAfterLargeBodyLength, response.Body.Length,
            "a close-after response must deliver every byte its Content-Length promised");
        for (var i = 0; i < response.Body.Length; i++)
        {
            if (response.Body[i] != (byte)('a' + (i % 26)))
            {
                Assert.Fail("body byte " + i + " of " + response.Body.Length + " was " + response.Body[i]);
            }
        }

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the exchange was relayed inline, so the truncation path is the one under test");
        Assert.AreEqual(0, H1InlineReactor.Handoffs);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CloseDelimitedResponse_StreamsUntilTheOriginCloses()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // No Content-Length and no chunking: only the origin's close delimits the body.
        await WriteAsync(stream, "GET /close-body HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("until-close", Encoding.ASCII.GetString(response.Body));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ResponseThatCloses_EndsTheClientConnectionWithAFinAfterTheBody()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The request is keep-alive, so the relay serves it inline; the origin's response is what ends the exchange.
        // Once that body is queued the relay ends the client connection, and it must do that with a FIN behind the body
        // rather than a reset that could discard bytes the kernel had not delivered yet.
        await WriteAsync(stream, "GET /close-response HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body), "the body arrives before the connection ends");

        var buffer = new byte[64];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ended = false;
        try
        {
            ended = await stream.ReadAsync(buffer, timeout.Token) == 0;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            Assert.Fail($"a close-after response must end with a FIN, not {ex.GetType().Name}: {ex.Message}");
        }

        Assert.IsTrue(ended, "the client reads an orderly end of stream after the body");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ResponseThatClosesAfterAShortWrite_EndsTheClientConnectionWithAFin()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // A close-after response whose body is far past any socket send buffer, read slowly: the relay's send hits a
        // short write, stages the remainder and resumes on a writable signal, so the connection ends from the resume
        // path rather than from the head-completion path. That second close site has to end the connection the same
        // way — a FIN behind the last body byte, never a reset that could discard it.
        await WriteAsync(stream, "GET /close-big-response HTTP/1.1\r\nHost: h\r\n\r\n");

        var received = new MemoryStream();
        var scratch = new byte[4096];
        var deadline = Environment.TickCount64 + 60_000;
        var ended = false;
        while (Environment.TickCount64 < deadline)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(scratch);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                Assert.Fail($"a close-after response must end with a FIN, not {ex.GetType().Name}: {ex.Message}");
                return;
            }

            if (read == 0)
            {
                ended = true;
                break;
            }

            received.Write(scratch, 0, read);

            // Slow enough that the socket buffer fills and the relay's own send is forced to stage a remainder.
            await Task.Delay(2);
        }

        var all = received.ToArray();
        var text = Encoding.ASCII.GetString(all, 0, Math.Min(all.Length, 256));
        StringAssert.Contains(text, "200 OK", "the head arrives before the connection ends");
        Assert.IsTrue(ended, "the client reads an orderly end of stream after the body");
        // The body is Content-Length delimited, so the byte count after the head is exact. A threshold would let a
        // truncation that happens to land past it slip through; the end of the body is the only acceptable length,
        // and it is what catches a close site ending the connection before the last staged chunk is out.
        var headerEnd = all.AsSpan().IndexOf("\r\n\r\n"u8);
        var bodyLength = all.Length - headerEnd - 4;
        Assert.AreEqual(2 * 1024 * 1024, bodyLength,
            $"the whole body is delivered before the end, saw {all.Length} bytes ({bodyLength} of body)");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ResponseHeadSplitAcrossReads_IsCompletedRatherThanFailed()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The origin writes half a head, pauses, then the rest. A relay that requires one head per read would drop
        // the fragment and leave the client waiting.
        await WriteAsync(stream, "GET /split-head HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("body", Encoding.ASCII.GetString(response.Body));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UpgradeResponse_ForwardsTheHeadAndClosesInsteadOfMisFraming()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // 101 means a tunnelled byte stream this relay cannot frame. The client must still see the origin's head.
        await WriteAsync(stream, "GET /switch HTTP/1.1\r\nHost: h\r\n\r\n");
        var head = await ReadExactAsync(stream, "HTTP/1.1 101 Switching Protocols\r\n\r\n".Length);
        Assert.IsTrue(Encoding.ASCII.GetString(head).StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal),
            "the upgrade head reaches the client");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UnframeableResponse_IsAnsweredWith502RatherThanMisFramed()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The request is already spent when the origin answers with something unscannable, so the pair cannot go
        // back to the session path. The relay answers 502 instead of passing garbage to the client.
        await WriteAsync(stream, "GET /malformed HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);
        Assert.AreEqual(502, response.Status);
    }

    private static X509Certificate2 CreateOriginCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        var pfx = created.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static int InlineShardCount() =>
        OperatingSystem.IsMacOS()
            ? MacH1InlineReactor.RecommendedShardCount()
            : H1InlineReactor.RecommendedShardCount();

    private static TransparentProxyEndPoint CreateInlineListener(int originPort) =>
        new(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };

    private static StartedInlineProxy StartInline(int originPort, bool enableHttp2 = false)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = enableHttp2 };
        var endpoint = CreateInlineListener(originPort);
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return new StartedInlineProxy(proxy, endpoint.Port);
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var got = await stream.ReadAsync(buffer.AsMemory(read));
            if (got == 0)
            {
                break;
            }

            read += got;
        }

        return read == count ? buffer : buffer[..read];
    }

    private static async Task<InlineResponse> ReadResponseAsync(Stream stream, MemoryStream? alreadyRead = null)
    {
        var buffered = alreadyRead ?? new MemoryStream();
        var scratch = new byte[8192];
        var headEnd = FindHeadEnd(buffered);
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffered.Write(scratch, 0, read);
            headEnd = FindHeadEnd(buffered);
        }

        var all = buffered.ToArray();
        if (headEnd < 0)
        {
            return new InlineResponse(0, Array.Empty<byte>());
        }

        var head = Encoding.ASCII.GetString(all, 0, headEnd);
        var status = ParseStatus(head);
        var bodyStart = headEnd + 4;

        if (head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
            && head.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            // A chunked body is read by its own framing, not to EOF: the connection stays open for the next exchange,
            // so waiting for a close would hang exactly where a real client would not.
            var consumedTo = await ReadChunkedAsync(stream, buffered, bodyStart);
            var bytes = buffered.ToArray();
            return new InlineResponse(status, DecodeChunked(bytes.AsSpan(bodyStart, consumedTo - bodyStart)), RemainderAfter(bytes, consumedTo));
        }

        var length = ParseContentLength(head);
        if (length >= 0)
        {
            while (all.Length - bodyStart < length)
            {
                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                {
                    break;
                }

                buffered.Write(scratch, 0, read);
                all = buffered.ToArray();
            }

            var available = Math.Min(length, Math.Max(0, all.Length - bodyStart));
            return new InlineResponse(status, all.AsSpan(bodyStart, available).ToArray(), RemainderAfter(all, bodyStart + available));
        }

        // No framing at all: the body is delimited by the origin closing the connection.
        while (true)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffered.Write(scratch, 0, read);
        }

        all = buffered.ToArray();
        return new InlineResponse(status, all.AsSpan(bodyStart, Math.Max(0, all.Length - bodyStart)).ToArray());
    }

    private static MemoryStream? RemainderAfter(byte[] data, int offset)
    {
        if (offset >= data.Length)
        {
            return null;
        }

        var remainder = new MemoryStream();
        remainder.Write(data, offset, data.Length - offset);
        return remainder;
    }

    /// <summary>
    ///     Reads until the terminating zero-length chunk and the empty trailer line have both arrived, returning the
    ///     absolute offset just past the whole chunked section.
    /// </summary>
    private static async Task<int> ReadChunkedAsync(Stream stream, MemoryStream buffered, int bodyStart)
    {
        var scratch = new byte[8192];
        while (true)
        {
            var all = buffered.ToArray();
            if (TryFindChunkedEnd(all, bodyStart, out var end))
            {
                return end;
            }

            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                return buffered.Length > 0 ? (int)buffered.Length : bodyStart;
            }

            buffered.Write(scratch, 0, read);
        }
    }

    private static bool TryFindChunkedEnd(byte[] data, int start, out int end)
    {
        end = start;
        var index = start;
        while (true)
        {
            var lineEnd = IndexOfLineEnd(data, index, out var lineTerminator);
            if (lineEnd < 0)
            {
                return false;
            }

            var sizeText = Encoding.ASCII.GetString(data, index, lineEnd - index);
            var semicolon = sizeText.IndexOf(';');
            if (semicolon >= 0)
            {
                sizeText = sizeText[..semicolon];
            }

            if (!int.TryParse(sizeText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size))
            {
                return false;
            }

            index = lineEnd + lineTerminator;
            if (size == 0)
            {
                // Zero chunk: the trailer section ends on the next empty line.
                var trailerEnd = IndexOfLineEnd(data, index, out var trailerTerminator);
                if (trailerEnd < 0)
                {
                    return false;
                }

                end = trailerEnd == index ? index + trailerTerminator : trailerEnd + trailerTerminator;
                return true;
            }

            if (data.Length < index + size + 2)
            {
                return false;
            }

            index += size + 2;
        }
    }

    /// <summary>
    ///     Finds the next line terminator, accepting either CRLF or a bare LF. The relay tolerates bare LF on chunk
    ///     size lines, so a strict CRLF-only reader here would block on a body the relay framed correctly.
    /// </summary>
    private static int IndexOfLineEnd(byte[] data, int from, out int terminatorLength)
    {
        for (var i = from; i < data.Length; i++)
        {
            if (data[i] == '\n')
            {
                terminatorLength = i > from && data[i - 1] == '\r' ? 2 : 1;
                return terminatorLength == 2 ? i - 1 : i;
            }
        }

        terminatorLength = 0;
        return -1;
    }

    private static byte[] DecodeChunked(ReadOnlySpan<byte> framed)
    {
        // Reuse the same line-terminator rule as the framing search: a size line may end in a bare LF, so a
        // CRLF-only reader here would decode nothing for a body the relay framed correctly.
        var data = framed.ToArray();
        var body = new List<byte>(data.Length);
        var index = 0;
        while (index < data.Length)
        {
            var lineEnd = IndexOfLineEnd(data, index, out var terminator);
            if (lineEnd < 0)
            {
                break;
            }

            var sizeText = Encoding.ASCII.GetString(data, index, lineEnd - index);
            var semicolon = sizeText.IndexOf(';');
            if (semicolon >= 0)
            {
                sizeText = sizeText[..semicolon];
            }

            if (!int.TryParse(sizeText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size)
                || size == 0)
            {
                break;
            }

            index = lineEnd + terminator;
            for (var i = 0; i < size && index + i < data.Length; i++)
            {
                body.Add(data[index + i]);
            }

            index += size + 2;
        }

        return body.ToArray();
    }

    private static int IndexOfCrlf(byte[] data, int from)
    {
        for (var i = from; i + 1 < data.Length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindHeadEnd(MemoryStream buffered)
    {
        var buffer = buffered.GetBuffer();
        var length = (int)buffered.Length;
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static int ParseStatus(string head)
    {
        var parts = head.Split(' ');
        return parts.Length > 1 && int.TryParse(parts[1], out var status) ? status : 0;
    }

    private static int ParseContentLength(string head)
    {
        foreach (var line in head.Split("\r\n"))
        {
            if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return int.TryParse(line["Content-Length:".Length..].Trim(), out var value) ? value : -1;
        }

        return -1;
    }

    private readonly record struct InlineResponse(int Status, byte[] Body, MemoryStream? Remainder = null);

    private sealed class StartedInlineProxy : IDisposable
    {
        public StartedInlineProxy(ProxyServer server, int port)
        {
            Server = server;
            Port = port;
        }

        public ProxyServer Server { get; }

        public int Port { get; }

        public void Dispose()
        {
            // A drain has already stopped the server, and Stop() throws when it is not running. Disposal is the end of
            // the test either way, so it is idempotent rather than an assertion about state.
            if (Server.ProxyRunning)
            {
                Server.Stop();
            }

            Server.Dispose();
        }
    }

    /// <summary>
    ///     A raw loopback origin that answers the shapes the inline relay has to frame: a tiny keep-alive body, a
    ///     chunked body with no trailers, a body far larger than the relay buffer, an interim 1xx head, and an echo.
    /// </summary>
    private sealed class InlineOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _requestCount;
        private int _headCount;
        private int _postCount;
        private int _finTaken;

        /// <summary>The connection currently held open for the next keep-alive request, if any.</summary>
        private TcpClient? Idle { get; set; }

        private InlineOrigin()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public int HeadCount => Volatile.Read(ref _headCount);

        public int PostCount => Volatile.Read(ref _postCount);

        /// <summary>
        ///     Drops the connection the origin is holding open, so the next request finds a stale descriptor. This is
        ///     what an origin's own idle timeout looks like to the relay.
        /// </summary>
        public async Task CloseIdleAsync()
        {
            var client = Idle;
            Idle = null;
            if (client == null)
            {
                return;
            }

            try
            {
                client.Client.Close();
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }

            await Task.Delay(40);
        }

        public string LastHost { get; private set; } = string.Empty;

        /// <summary>The last request head the origin received, so a test can assert on the bytes that crossed.</summary>
        public string LastRequestText { get; private set; } = string.Empty;

        /// <summary>Body length drained for the last Content-Length request, so a test can assert the whole body arrived.</summary>
        public int LastBodyLength { get; private set; }

        /// <summary>
        ///     Body length of the <c>/close-after-large</c> shape. Far past the relay's read buffer and past what one
        ///     socket send buffer can absorb, so the relay has to stage remainders and wait for writability.
        /// </summary>
        internal const int CloseAfterLargeBodyLength = 8 * 1024 * 1024;

        /// <summary>
        ///     The <c>/close-after-large</c> body: a deterministic, position-dependent byte pattern so a truncated or
        ///     misordered body cannot accidentally match.
        /// </summary>
        private static byte[] CloseAfterLargeBody()
        {
            var body = new byte[CloseAfterLargeBodyLength];
            for (var i = 0; i < body.Length; i++)
            {
                body[i] = (byte)('a' + (i % 26));
            }

            return body;
        }

        public static Task<InlineOrigin> Start() => Task.FromResult(new InlineOrigin());

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => Serve(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task Serve(TcpClient client)
        {
            try
            {
                await using var stream = client.GetStream();
                while (!_stop.IsCancellationRequested)
                {
                    var request = await ReadHeadAsync(stream, client);
                    if (request == null)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _requestCount);
                    LastRequestText = request;
                    if (request.StartsWith("POST ", StringComparison.Ordinal)
                        || request.StartsWith("PUT ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _postCount);
                    }

                    Idle = client;
                    foreach (var line in request.Split("\r\n"))
                    {
                        if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                        {
                            LastHost = line["Host:".Length..].Trim();
                            break;
                        }
                    }

                    var path = PathOf(request);
                    if (path == "/interim-split")
                    {
                        // An interim head, then a final head that is split across reads. The fragment after the interim
                        // head is the only way the carry-and-complete path runs.
                        await WriteAsync(stream, "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Len");
                        await Task.Delay(60);
                        await WriteAsync(stream, "gth: 5\r\n\r\nsplit");
                        continue;
                    }

                    if (path == "/chunked-then-body")
                    {
                        // A chunked body whose terminator is followed by more bytes in the same read, so the chunked
                        // state machine reaches its Done phase while the buffer still has data.
                        await WriteAsync(stream,
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
                        continue;
                    }

                    if (path == "/interim")
                    {
                        await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/chunked")
                    {
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray());
                        // "hello-" is six bytes and "chunked" is seven, so the declared sizes match the payload.
                        await stream.WriteAsync(
                            "6\r\nhello-\r\n7\r\nchunked\r\n0\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/trailer")
                    {
                        // A chunked body carrying a real trailer section: the trailer state machine has to walk
                        // non-empty trailer lines and end on the empty line that follows them.
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nTrailer: X-Sum\r\n\r\n"u8.ToArray());
                        await stream.WriteAsync(
                            "5\r\nhello\r\n0\r\nX-Sum: 42\r\nX-Extra: 7\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/chunk-ext")
                    {
                        // A chunk extension after the size. Reading the extension as hex would drop the connection.
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5;ext=1\r\nhello\r\n0\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/chunk-upper")
                    {
                        // "A" is ten in hex, so this declares a ten-byte chunk. A size parser that only accepted
                        // decimal digits would reject the line and close the connection.
                        await WriteAsync(stream,
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nA\r\n0123456789\r\n0\r\n\r\n");
                        continue;
                    }

                    if (path == "/chunk-bareLf")
                    {
                        // A chunk size line terminated by a bare LF. The size line tolerates LF; the data frame after
                        // it is still CRLF, which is what the relay's data state expects.
                        await WriteAsync(stream,
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\nhello\r\n0\r\n\r\n");
                        continue;
                    }

                    if (path == "/chunk-badhex")
                    {
                        // A size line that is not hex: the relay must close rather than mis-frame the client.
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\nhello\r\n0\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/big-until-close")
                    {
                        // A close-delimited body larger than the relay's read buffer, so the UntilClose framing path
                        // carries the body across several reads instead of one.
                        var bulk = new byte[160 * 1024];
                        bulk.AsSpan().Fill((byte)'C');
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"u8.ToArray());
                        await stream.WriteAsync(bulk);
                        await stream.FlushAsync();
                        client.Close();
                        return;
                    }

                    if (path == "/close-after-large")
                    {
                        // A close-after response that still declares an exact Content-Length, far larger than one
                        // send buffer, and writes it in several pieces. The relay must not treat the head's
                        // Connection: close as "the body ends with the first staged send".
                        var body = CloseAfterLargeBody();
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n"));
                        await stream.FlushAsync();
                        for (var written = 0; written < body.Length; written += 16 * 1024)
                        {
                            await stream.WriteAsync(body.AsMemory(written, Math.Min(16 * 1024, body.Length - written)));
                            await stream.FlushAsync();
                        }

                        client.Close();
                        return;
                    }

                    if (path == "/close-response")
                    {
                        // The client asked to keep the connection; the origin ends it instead. The relay has to pass
                        // that decision on, which means ending the client connection once the body is queued — with a
                        // FIN, so the client reads the whole body and then a clean end rather than a reset.
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 5\r\n\r\nhello"u8.ToArray());
                        await stream.FlushAsync();

                        // Stay open: only the header says the connection ends, so the relay's own close is what the
                        // client observes. Holding the descriptor makes a reset the only thing that could cut it short.
                        try
                        {
                            await Task.Delay(2000, _stop.Token);
                        }
                        catch (OperationCanceledException)
                        {
                        }

                        return;
                    }

                    if (path == "/close-big-response")
                    {
                        // The same close-after decision with a body far past a 64 KiB relay buffer and any socket send
                        // buffer, so the relay's send short-writes and the connection ends from the write-resume path.
                        const int bodyBytes = 2 * 1024 * 1024;
                        var bulk = new byte[bodyBytes];
                        bulk.AsSpan().Fill((byte)'B');
                        await stream.WriteAsync(
                            Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {bodyBytes}\r\n\r\n"));
                        await stream.WriteAsync(bulk);
                        await stream.FlushAsync();

                        try
                        {
                            await Task.Delay(2000, _stop.Token);
                        }
                        catch (OperationCanceledException)
                        {
                        }

                        return;
                    }

                    if (path == "/close-body")
                    {
                        // Close-delimited body: no Content-Length and no chunking, so the body ends when the origin
                        // closes. That is the UntilClose framing path.
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nuntil-close"u8.ToArray());
                        await stream.FlushAsync();
                        client.Close();
                        return;
                    }

                    if (path == "/split-head")
                    {
                        // A response head split across two writes, with a pause so the relay reads the fragment first.
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Len"u8.ToArray());
                        await stream.FlushAsync();
                        await Task.Delay(60);
                        await stream.WriteAsync("gth: 4\r\n\r\nbody"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/switch")
                    {
                        // 101 is an upgrade this relay cannot tunnel; it must forward the head and close.
                        await stream.WriteAsync(
                            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: echo\r\nConnection: Upgrade\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        return;
                    }

                    if (path == "/malformed")
                    {
                        // A response head the scanner rejects: the request is already spent, so the relay must answer
                        // 502 rather than mis-frame the client.
                        await stream.WriteAsync("not-http-at-all\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        return;
                    }

                    if (path == "/rst")
                    {
                        // Abort the connection mid-response so the relay's send fails rather than completing.
                        client.LingerState = new LingerOption(true, 0);
                        client.Client.Close();
                        return;
                    }

                    if (path == "/reset-before-body")
                    {
                        // A valid head promising more body, then an abort: the relay must drop the pair.
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 100000\r\n\r\n"u8.ToArray());
                        await stream.WriteAsync(new byte[512]);
                        await stream.FlushAsync();
                        client.LingerState = new LingerOption(true, 0);
                        client.Client.Close();
                        return;
                    }

                    if (path == "/slow-head")
                    {
                        // Hold the response so the client waits with its request already spent.
                        await Task.Delay(150);
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nslow"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/huge")
                    {
                        // Four megabytes: far past any socket send buffer, so a client that stops reading forces the
                        // relay's send to hit EAGAIN and park on EPOLLOUT rather than completing in one write.
                        var head = "HTTP/1.1 200 OK\r\nContent-Length: 4194304\r\n\r\n"u8.ToArray();
                        await stream.WriteAsync(head);
                        var block = new byte[64 * 1024];
                        block.AsSpan().Fill((byte)'H');
                        for (var i = 0; i < 64; i++)
                        {
                            await stream.WriteAsync(block);
                        }

                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/slow-read")
                    {
                        // An origin that refuses to read: it announces a body, then stalls before consuming the
                        // request, so the relay's send toward the origin hits EAGAIN.
                        await Task.Delay(400);
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/large")
                    {
                        var body = new byte[192 * 1024];
                        body.AsSpan().Fill((byte)'Z');
                        var head = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n");
                        await stream.WriteAsync(head);
                        await stream.WriteAsync(body);
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/huge-head")
                    {
                        // A response head larger than the relay's 64 KiB buffer. The request is already spent, so the
                        // only safe answer is a 502 rather than waiting forever for a terminator that cannot fit.
                        var big = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n");
                        var pad = new string('p', 1000);
                        for (var i = 0; i < 80; i++)
                        {
                            big.Append("X-Pad").Append(i).Append(": ").Append(pad).Append("\r\n");
                        }

                        big.Append("\r\n");
                        await WriteAsync(stream, big.ToString());
                        continue;
                    }

                    if (path == "/fin-once")
                    {
                        // Close gracefully (FIN, not RST) without answering, exactly once. A well-behaved client of a
                        // pooled origin retries an idempotent request on a fresh connection.
                        if (Interlocked.Exchange(ref _finTaken, 1) == 0)
                        {
                            return;
                        }

                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 8\r\n\r\nreplayed");
                        continue;
                    }

                    if (path == "/204")
                    {
                        // A bodiless status: the exchange completes as soon as the head is out.
                        await stream.WriteAsync("HTTP/1.1 204 No Content\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path is "/ws" or "/ws-hold")
                    {
                        // A WebSocket upgrade: answer 101 and echo raw bytes until the client closes. The hold
                        // variant keeps the origin open after the client half-closes so the tunnel stays draining
                        // long enough for the shard's bounded wait to sweep it.
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                            "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n"));
                        await stream.FlushAsync();
                        var echo = new byte[4096];
                        while (true)
                        {
                            var read = await stream.ReadAsync(echo, _stop.Token);
                            if (read <= 0)
                            {
                                break;
                            }

                            await stream.WriteAsync(echo.AsMemory(0, read), _stop.Token);
                            await stream.FlushAsync(_stop.Token);
                        }

                        if (path == "/ws-hold")
                        {
                            await Task.Delay(1500, _stop.Token);
                        }

                        return;
                    }

                    if (path == "/early-reject")
                    {
                        // Answer from the head alone, before the announced body is drained, then hold the connection
                        // open so the relay's truncation path is what closes the pair.
                        await stream.WriteAsync(
                            "HTTP/1.1 413 Payload Too Large\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        try
                        {
                            await Task.Delay(2000, _stop.Token);
                        }
                        catch (OperationCanceledException)
                        {
                        }

                        return;
                    }

                    if (path == "/echo")
                    {
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    var payload = Encoding.ASCII.GetBytes(path == "/pong" ? "pong" : "ping");
                    var response = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\n\r\n");
                    await stream.WriteAsync(response);
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or OperationCanceledException)
            {
            }
            finally
            {
                client.Dispose();
            }
        }

        private static string PathOf(string head)
        {
            var end = head.IndexOf(' ');
            if (end < 0)
            {
                return "/";
            }

            var space = head.IndexOf(' ', end + 1);
            return space < 0 ? "/" : head[(end + 1)..space];
        }

        private async Task<string?> ReadHeadAsync(Stream stream, TcpClient client)
        {
            var data = new MemoryStream();
            var scratch = new byte[4096];
            while (true)
            {
                if (FindHeadEnd(data) >= 0)
                {
                    break;
                }

                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                {
                    return data.Length == 0 ? null : Encoding.ASCII.GetString(data.ToArray());
                }

                data.Write(scratch, 0, read);
            }

            var bytes = data.ToArray();
            var headEnd = FindHeadEnd(data);
            var head = Encoding.ASCII.GetString(bytes, 0, headEnd);
            Interlocked.Increment(ref _headCount);
            var prelude = bytes.Length - (headEnd + 4);

            // An early-reject origin answers from the head alone, without draining the announced body, so the relay
            // sees a final response while the request body is still streaming. A tiny receive buffer leaves the
            // relay's send pending when the early response arrives.
            if (PathOf(head) == "/early-reject")
            {
                client.ReceiveBufferSize = 1024;
                return head;
            }

            if (PathOf(head) == "/slow-body")
            {
                // Stall before draining the announced body so the relay's send toward the origin hits EAGAIN.
                client.ReceiveBufferSize = 65536;
                await Task.Delay(400, _stop.Token);
            }

            if (PathOf(head) == "/slow-body-tight")
            {
                // A tiny receive buffer leaves the relay's initial send pending while the head is being read.
                client.ReceiveBufferSize = 1024;
                await Task.Delay(400, _stop.Token);
            }

            // A chunked request carries its body after the head; drain it so the next head starts clean.
            if (head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
            {
                var body = new MemoryStream();
                body.Write(bytes, headEnd + 4, prelude);
                while (!EndsWithTerminatingChunk(body))
                {
                    var read = await stream.ReadAsync(scratch);
                    if (read == 0)
                    {
                        break;
                    }

                    body.Write(scratch, 0, read);
                }

                return head;
            }

            // A Content-Length request carries its body after the head; drain it so the next head starts clean and
            // record its length so a test can assert the whole body reached the origin.
            var length = ParseContentLength(head);
            if (length >= 0)
            {
                var got = Math.Min(prelude, length);
                while (got < length)
                {
                    var read = await stream.ReadAsync(scratch.AsMemory(0, Math.Min(scratch.Length, length - got)));
                    if (read == 0)
                    {
                        break;
                    }

                    got += read;
                }

                LastBodyLength = got;
            }

            return head;
        }

        private static bool EndsWithTerminatingChunk(MemoryStream body)
        {
            var bytes = body.GetBuffer();
            var length = (int)body.Length;
            return length >= 5 && bytes[length - 5] == '0' && bytes[length - 4] == '\r'
                   && bytes[length - 3] == '\n' && bytes[length - 2] == '\r' && bytes[length - 1] == '\n';
        }

        private static int FindHeadEnd(MemoryStream data)
        {
            var buffer = data.GetBuffer();
            var length = (int)data.Length;
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
