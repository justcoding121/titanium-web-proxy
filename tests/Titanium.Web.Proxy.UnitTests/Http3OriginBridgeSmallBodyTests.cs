using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http3OriginBridgeSmallBodyTests
{
    private static readonly BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

    private static MethodInfo ForwardOverTcpAsync() =>
        typeof(Http3OriginBridge).GetMethod("ForwardOverTcpAsync", PrivateStatic)
        ?? throw new InvalidOperationException("ForwardOverTcpAsync was not found.");

    private static SessionEventArgs MakeSession(ProxyServer proxy, ProxyEndPoint endPoint)
    {
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        return new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
    }

    private static (HttpListener Http, int Port, List<byte[]> Received) StartEchoOrigin()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();

        var received = new List<byte[]>();
        _ = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                try
                {
                    var ctx = await http.GetContextAsync();
                    using var ms = new MemoryStream();
                    await ctx.Request.InputStream.CopyToAsync(ms);
                    lock (received)
                    {
                        received.Add(ms.ToArray());
                    }

                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                }
                catch
                {
                    return;
                }
            }
        });

        return (http, port, received);
    }

    private static void ConfigurePost(SessionEventArgs session, int port, long contentLength)
    {
        session.HttpClient.Request.Method = "POST";
        session.HttpClient.Request.IsHttps = false;
        session.HttpClient.Request.HttpVersion = HttpHeader.Version30;
        session.HttpClient.Request.Host = $"127.0.0.1:{port}";
        session.HttpClient.Request.Authority = $"127.0.0.1:{port}".GetByteString();
        session.HttpClient.Request.RequestUriString8 = "/".GetByteString();
        session.HttpClient.Request.ContentLength = contentLength;
        session.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
    }

    [TestMethod]
    public async Task ForwardOverTcp_SmallKnownLengthBody_BypassesRingIntoOneBuffer()
    {
        var (http, port, received) = StartEchoOrigin();
        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardCleartext = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = port
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

            var body = Encoding.UTF8.GetBytes("hello small body");
            using var session = MakeSession(proxy, ep);
            ConfigurePost(session, port, body.Length);
            session.Http3RequestBodyPump = (write, ct) => write(body, ct).AsTask();

            await (Task)ForwardOverTcpAsync().Invoke(null, [session, proxy, cts.Token, null, true])!;

            Assert.AreEqual(200, session.HttpClient.Response.StatusCode);
            Assert.AreEqual(1, received.Count);
            CollectionAssert.AreEqual(body, received[0]);
        }
        finally
        {
            try { http.Stop(); } catch { /* ignore */ }
            try { http.Close(); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public async Task ForwardOverTcp_LargeKnownLengthBody_StreamsThroughRing()
    {
        var (http, port, received) = StartEchoOrigin();
        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardCleartext = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = port
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

            var body = new byte[40 * 1024];
            for (var i = 0; i < body.Length; i++)
            {
                body[i] = (byte)(i % 251);
            }

            using var session = MakeSession(proxy, ep);
            ConfigurePost(session, port, body.Length);
            session.Http3RequestBodyPump = (write, ct) => write(body, ct).AsTask();

            await (Task)ForwardOverTcpAsync().Invoke(null, [session, proxy, cts.Token, null, true])!;

            Assert.AreEqual(200, session.HttpClient.Response.StatusCode);
            Assert.AreEqual(1, received.Count);
            CollectionAssert.AreEqual(body, received[0]);
        }
        finally
        {
            try { http.Stop(); } catch { /* ignore */ }
            try { http.Close(); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public async Task ForwardOverTcp_SmallBodyPumpThrows_ReturnsBufferAndRethrows()
    {
        using var proxy = new ProxyServer(false, false, false);
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardCleartext = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = 1
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        using var session = MakeSession(proxy, ep);
        ConfigurePost(session, 1, 16);
        session.Http3RequestBodyPump = (write, ct) => throw new InvalidOperationException("pump failed");

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            async () => await (Task)ForwardOverTcpAsync().Invoke(null, [session, proxy, cts.Token, null, true])!);
    }

    [TestMethod]
    public async Task ForwardOverTcp_LargeBodyPumpThrows_SurfacesErrorThroughRing()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();
        _ = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                try
                {
                    var ctx = await http.GetContextAsync();
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                }
                catch
                {
                    return;
                }
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardCleartext = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = port
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

            using var session = MakeSession(proxy, ep);
            ConfigurePost(session, port, 40 * 1024);
            session.Http3RequestBodyPump = async (write, ct) =>
            {
                await Task.Yield();
                throw new InvalidOperationException("pump failed");
            };

            try
            {
                await (Task)ForwardOverTcpAsync().Invoke(null, [session, proxy, cts.Token, null, true])!;
                Assert.Fail("expected the pump failure to surface through the ring");
            }
            catch (InvalidOperationException)
            {
                // expected: the ring surfaces the pump's error through the upload task
            }
        }
        finally
        {
            try { http.Stop(); } catch { /* ignore */ }
            try { http.Close(); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public async Task ReadSmallRequestBodyAsync_ReturnsExactLengthBody()
    {
        var body = new byte[1234];
        for (var i = 0; i < body.Length; i++)
            body[i] = (byte)(i % 251);

        using var wire = new MemoryStream();
        await Http3Frame.WriteAsync(wire, Http3FrameType.Data, body, CancellationToken.None);
        wire.Position = 0;

        using var proxy = new ProxyServer(false, false, false);
        var stream = new Http3QuicStream(wire, requiresExplicitFlush: false, atReadEnd: false);

        var method = typeof(Http3RequestStream).GetMethod("ReadSmallRequestBodyAsync", PrivateStatic)
            ?? throw new InvalidOperationException("ReadSmallRequestBodyAsync was not found.");

        var result = await (Task<byte[]>)method.Invoke(
            null, [stream, body.Length, proxy, CancellationToken.None])!;

        Assert.AreEqual(body.Length, result.Length);
        CollectionAssert.AreEqual(body, result);
    }
}