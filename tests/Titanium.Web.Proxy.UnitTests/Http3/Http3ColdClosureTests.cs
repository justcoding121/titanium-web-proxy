using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
public sealed class Http3ColdClosureTests
{
    [TestMethod]
    public async Task ColdBodyClosuresRunAndAReceivedBodySkipsTheCopy()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        using var cts = new CancellationTokenSource();
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 9));
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        using var session = new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
        var state = new Http3StreamState(0, session, cts);
        var inbound = new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: false, atReadEnd: true);

        Http3RequestStream.InstallRequestBodyPumps(session, inbound, state, proxy);
        Assert.IsNotNull(session.Http3RequestBodyPump);
        await session.Http3RequestBodyPump!(static (_, _) => default, CancellationToken.None);
        Assert.IsTrue(state.RequestClosed);
        Assert.IsNull(session.Http3RequestBodyPump);

        state.RequestClosed = false;
        inbound = new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: false, atReadEnd: true);
        Http3RequestStream.InstallRequestBodyPumps(session, inbound, state, proxy);
        byte[] buffered = await session.Http3BufferedBodyReader!(CancellationToken.None);
        Assert.AreEqual(0, buffered.Length);
        Assert.IsTrue(state.RequestClosed);

        state.RequestClosed = false;
        session.HttpClient.Request.IsBodyReceived = false;
        session.HttpClient.Request.IsBodyRead = false;
        proxy.EnableRfc8441 = true;
        var framed = new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: true, atReadEnd: true);
        Http3RequestStream.BindColdForwardCallbacks(
            session, framed, state, proxy, endPoint, qpackContext: null,
            out var copy, out var interim);
        Assert.IsNotNull(copy);
        Assert.IsNotNull(interim);
        var origin = new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: true, atReadEnd: true);
        await copy!(origin, CancellationToken.None);
        Assert.IsTrue(state.RequestClosed);
        await interim!(new Response { StatusCode = 204, HttpVersion = HttpHeader.Version30 }, CancellationToken.None);

        session.HttpClient.Request.IsBodyReceived = true;
        proxy.EnableRfc8441 = false;
        Http3RequestStream.BindColdForwardCallbacks(
            session, framed, state, proxy, endPoint, qpackContext: null,
            out var skippedCopy, out var skippedInterim);
        Assert.IsNull(skippedCopy);
        Assert.IsNull(skippedInterim);
    }
}
