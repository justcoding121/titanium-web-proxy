using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Streams;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class H1FlatWireRelayTests
{
    [TestMethod]
    public void Scanner_ParsesGetHeadPostAndVersions()
    {
        var get = Scan("GET /index?q=1 HTTP/1.1\r\nHost: example.test\r\n\r\n");
        Assert.AreEqual(H1FlatHeadKind.Ready, get.Kind);
        Assert.AreEqual(-1, get.ContentLength);
        Assert.IsTrue(get.IsIdempotent);
        Assert.IsFalse(get.IsHead);
        Assert.IsFalse(get.CloseAfter);
        Assert.IsTrue(get.HostValueLength > 0);

        var head = Scan("HEAD / HTTP/1.1\r\nHost: example.test\r\n\r\n");
        Assert.IsTrue(head.IsHead);
        Assert.IsTrue(head.IsIdempotent);

        var post = Scan("POST /submit HTTP/1.1\r\nHost: example.test\r\nContent-Length: 4\r\n\r\n");
        Assert.AreEqual(4, post.ContentLength);
        Assert.IsFalse(post.IsIdempotent);

        var http10 = Scan("GET / HTTP/1.0\r\nHost: example.test\r\n\r\n");
        Assert.IsTrue(http10.IsHttp10);
        Assert.IsTrue(http10.CloseAfter);

        var keep = Scan("GET / HTTP/1.0\r\nHost: example.test\r\nConnection: keep-alive\r\n\r\n");
        Assert.IsTrue(keep.ConnectionKeepAlive);
        Assert.IsFalse(keep.CloseAfter);

        var close = Scan("GET / HTTP/1.1\r\nHost: example.test\r\nConnection: close\r\n\r\n");
        Assert.IsTrue(close.CloseAfter);

        var options = Scan("OPTIONS / HTTP/1.1\r\nHost: example.test\r\n\r\n");
        Assert.IsTrue(options.IsIdempotent);
        var delete = Scan("DELETE /item HTTP/1.1\r\nHost: example.test\r\n\r\n");
        Assert.IsTrue(delete.IsIdempotent);
        var put = Scan("PUT /item HTTP/1.1\r\nHost: example.test\r\nContent-Length: 0\r\n\r\n");
        Assert.AreEqual(0, put.ContentLength);

        var chunked = Scan("POST / HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n");
        Assert.AreEqual(H1FlatHeadKind.Ready, chunked.Kind);
        Assert.IsTrue(chunked.IsChunked);
        Assert.AreEqual(-1, chunked.ContentLength);
    }

    [TestMethod]
    public void Scanner_RejectsSmugglingAndFraming()
    {
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1\r\nTransfer-Encoding: chunked\r\n\r\n");
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: gzip\r\n\r\n");
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n");
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: -1\r\n\r\n");
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: abc\r\n\r\n");
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1, 2\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\nHost: h\n\n");
        AssertFallback("GET / HTTP/1.1\r\nHost: h\r\n Fold: x\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\r\nHost : h\r\n\r\n");
        AssertFallback("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1\r\nExpect: 100-continue\r\n\r\n");
        AssertFallback("CONNECT h:443 HTTP/1.1\r\nHost: h\r\n\r\n");
        AssertFallback("GET / HTTP/2.0\r\nHost: h\r\n\r\n");

        var same = Scan("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 4\r\nContent-Length: 4\r\n\r\n");
        Assert.AreEqual(H1FlatHeadKind.Ready, same.Kind);
        Assert.AreEqual(4, same.ContentLength);

        var list = Scan("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 4, 4\r\n\r\n");
        Assert.AreEqual(H1FlatHeadKind.Ready, list.Kind);
        Assert.AreEqual(4, list.ContentLength);

        var partial = Scan("GET / HTTP/1.1\r\nHost: h\r\n");
        Assert.AreEqual(H1FlatHeadKind.NeedMore, partial.Kind);
    }

    [TestMethod]
    public void Scanner_AcceptsAWebSocketUpgradeAndRejectsOtherProtocolSwitches()
    {
        var head = Scan("GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
        Assert.AreEqual(H1FlatHeadKind.Ready, head.Kind);
        Assert.IsTrue(head.HasUpgrade);
        Assert.IsTrue(head.UpgradeWebSocket);
        Assert.IsTrue(head.IsWebSocketUpgrade);
        Assert.IsTrue(head.IsIdempotent);

        // A Connection: upgrade token alone is not a switch this relay carries.
        AssertFallback("GET /ws HTTP/1.1\r\nHost: h\r\nConnection: Upgrade\r\n\r\n");

        // h2c and any other protocol switch need the session path's handshake object graph.
        AssertFallback("GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: h2c\r\nConnection: Upgrade, HTTP2-Settings\r\n\r\n");
        AssertFallback("GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: websocket, h2c\r\nConnection: Upgrade\r\n\r\n");

        // The mixed-case the field arrives in must not matter.
        var lower = Scan("GET /ws HTTP/1.1\r\nHost: h\r\nupgrade: WebSocket\r\nconnection: upgrade\r\n\r\n");
        Assert.AreEqual(H1FlatHeadKind.Ready, lower.Kind);
        Assert.IsTrue(lower.IsWebSocketUpgrade);

        var plain = Scan("GET /ws HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.IsFalse(plain.HasUpgrade);
        Assert.IsFalse(plain.IsWebSocketUpgrade);
    }

    [TestMethod]
    public void Rewrite_KeepsTheWebSocketHandshakeFieldsIntact()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.OriginHttpVersionPolicy = OriginHttpVersionPolicy.NormalizeToHttp11;

        var head = Scan("GET /ws HTTP/1.1\r\nHost: client\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
        Assert.IsTrue(head.IsWebSocketUpgrade);

        // A transparent relay must not strip the Connection field or the hop-by-hop Upgrade token: doing
        // so would turn the handshake into an ordinary GET.
        var rewrite = H1FlatWireRelay.BaseRewrite(proxy, head, H1FlatModeKind.Transparent);
        Assert.IsFalse(rewrite.StripConnection);
        Assert.IsFalse(rewrite.StripHopByHop);
        Assert.IsFalse(H1FlatWireRelay.NeedsRequestRewrite(head, rewrite));

        var ordinary = Scan("GET /x HTTP/1.1\r\nHost: client\r\nConnection: keep-alive, x-hop\r\nX-Hop: 1\r\n\r\n");
        Assert.IsFalse(ordinary.IsWebSocketUpgrade);
        Assert.IsTrue(H1FlatWireRelay.BaseRewrite(proxy, ordinary, H1FlatModeKind.Transparent).StripConnection);
    }

    [TestMethod]
    public void Rewrite_NormalizesAnHttp10ClientWithoutTouchingAnUpgrade()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.OriginHttpVersionPolicy = OriginHttpVersionPolicy.NormalizeToHttp11;

        // The HTTP/1.0 close-after-response shape this whole policy exists for: the origin declaration
        // becomes HTTP/1.1 so the origin connection stays persistent and poolable.
        var close = Scan("GET / HTTP/1.0\r\nHost: h\r\nConnection: close\r\n\r\n");
        Assert.IsTrue(close.IsHttp10);
        Assert.IsTrue(close.CloseAfter);
        var rewrite = H1FlatWireRelay.BaseRewrite(proxy, close, H1FlatModeKind.Transparent);
        Assert.IsTrue(rewrite.ForceHttp11);
        Assert.IsTrue(H1FlatWireRelay.NeedsRequestRewrite(close, rewrite));

        // Client authority is kept when the policy is the library default.
        proxy.OriginHttpVersionPolicy = OriginHttpVersionPolicy.PreserveClientVersion;
        Assert.IsFalse(H1FlatWireRelay.BaseRewrite(proxy, close, H1FlatModeKind.Transparent).ForceHttp11);
    }

    [TestMethod]
    public void Scanner_ResponseHeads()
    {
        var ok = H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello"u8);
        Assert.AreEqual(H1FlatHeadKind.Ready, ok.Kind);
        Assert.AreEqual(200, ok.StatusCode);
        Assert.AreEqual(5, ok.ContentLength);
        Assert.IsFalse(ok.CloseAfter);

        var noBody = H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 204 No Content\r\n\r\n"u8);
        Assert.AreEqual(204, noBody.StatusCode);
        Assert.AreEqual(-1, noBody.ContentLength);

        var notModified = H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 304 Not Modified\r\n\r\n"u8);
        Assert.AreEqual(304, notModified.StatusCode);

        var chunked = H1FlatWireRelay.TryScanResponseHead(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 5\r\n\r\n"u8);
        Assert.IsTrue(chunked.IsChunked);
        Assert.AreEqual(-1, chunked.ContentLength);

        var http10 = H1FlatWireRelay.TryScanResponseHead("HTTP/1.0 200 OK\r\n\r\n"u8);
        Assert.IsTrue(http10.CloseAfter);
        var kept = H1FlatWireRelay.TryScanResponseHead("HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nContent-Length: 0\r\n\r\n"u8);
        Assert.IsFalse(kept.CloseAfter);

        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 200 OK\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip\r\n\r\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 200 OK\n\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.NeedMore, H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 200"u8).Kind);
        Assert.IsTrue(H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 100 Continue\r\n\r\n"u8).IsInterim);
    }

    [TestMethod]
    public async Task Scanner_CoversFramingEdgesAndAssemblerClamps()
    {
        AssertFallback("GET / HTTP/1.1\nHost: h\r\n\r\n");
        AssertFallback("POST / HTTP/1.0\r\nHost: h\r\n\r\n");
        AssertFallback("\r\n\r\n");
        AssertFallback("GET\r\n\r\n");
        AssertFallback("GET /\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\r\n: nope\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\r\nHost: h\r\nContent-Length:\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\r\nHost: h\r\nConnection: close, upgrade\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\r\nHost: h\r\nConnection: a, b, c, d, e\r\n\r\n");
        AssertFallback("GET / HTTP/1.2\r\nHost: h\r\n\r\n");
        AssertFallback("GET / HTTP/1.1\r\nHost: h\r\nExpect: 100-continue\r\n\r\n");

        var raw = "GET / HTTP/1.1\r\nHost: h\r\nConnection: close,, x-a, x-b, x-c, x-d\r\nX-A: 1\r\n\r\n"u8;
        var hops = H1FlatWireRelay.TryScanRequestHead(raw);
        Assert.AreEqual(H1FlatHeadKind.Ready, hops.Kind);
        Assert.AreEqual(4, hops.HopCount);
        Assert.IsTrue(hops.HopName(0, raw).SequenceEqual("x-a"u8));
        Assert.IsTrue(hops.HopName(3, raw).SequenceEqual("x-d"u8));
        Assert.IsTrue(hops.HopName(4, raw).IsEmpty);

        var closed = H1FlatWireRelay.TryScanResponseHead(
            "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8);
        Assert.IsTrue(closed.CloseAfter);
        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 OK\r\n\r\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("NOTHTTP/1.1 200 OK\r\n\r\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 20 OK\r\n\r\n"u8).Kind);
        Assert.AreEqual(H1FlatHeadKind.Fallback,
            H1FlatWireRelay.TryScanResponseHead("HTTP/1.1 2a0 OK\r\n\r\n"u8).Kind);
        var secondHop = Scan("GET / HTTP/1.1\r\nHost: h\r\nConnection: close, x-a, x-b\r\nX-A: 1\r\nX-B: 2\r\n\r\n");
        Assert.IsTrue(secondHop.HopCount >= 2);
        Assert.IsTrue(secondHop.HopName(1, "GET / HTTP/1.1\r\nHost: h\r\nConnection: close, x-a, x-b\r\nX-A: 1\r\nX-B: 2\r\n\r\n"u8).Length > 0);

        var post = Scan("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 4\r\n\r\n");
        var bytes = "POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 4\r\n\r\nBODYEXTRA"u8.ToArray();
        await using var dest = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(dest, bytes, ReadOnlyMemory<byte>.Empty, post, default, CancellationToken.None);
        await H1FlatWireRelay.WriteWireRequestAsync(
            dest, bytes.AsMemory(0, 8), "BODY"u8.ToArray(), post, new H1FlatRewrite { HostOverride = "h" }, CancellationToken.None);
        await H1FlatWireRelay.WriteWireResponseAsync(dest, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        Assert.IsTrue(dest.Length > 0);
    }

    [TestMethod]
    public async Task Assembler_ZeroCopyAndRewrites()
    {
        var raw = "GET /a HTTP/1.1\r\nHost: client\r\n\r\n"u8.ToArray();
        var head = H1FlatWireRelay.TryScanRequestHead(raw);
        await using var plain = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(plain, raw, ReadOnlyMemory<byte>.Empty, head, default, CancellationToken.None);
        CollectionAssert.AreEqual(raw, plain.ToArray());

        var withBody = Encoding.ASCII.GetBytes("POST /a HTTP/1.1\r\nHost: client\r\nContent-Length: 4\r\n\r\nBODY");
        var post = H1FlatWireRelay.TryScanRequestHead(withBody);
        var rewrite = new H1FlatRewrite
        {
            HostOverride = "127.0.0.1:9",
            StripConnection = false,
        };
        await using var hostOut = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(hostOut, withBody, ReadOnlyMemory<byte>.Empty, post, rewrite, CancellationToken.None);
        var hostText = Encoding.ASCII.GetString(hostOut.ToArray());
        StringAssert.Contains(hostText, "Host: 127.0.0.1:9\r\n");
        StringAssert.Contains(hostText, "BODY");

        var absolute = Encoding.ASCII.GetBytes("GET http://origin.test:8080/path?x=1 HTTP/1.1\r\nHost: origin.test:8080\r\nProxy-Connection: keep-alive\r\nProxy-Authorization: Basic abc\r\n\r\n");
        var absHead = H1FlatWireRelay.TryScanRequestHead(absolute);
        await using var originForm = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(originForm, absolute, ReadOnlyMemory<byte>.Empty, absHead,
            new H1FlatRewrite { ToOriginForm = true, StripProxyHeaders = true }, CancellationToken.None);
        var originText = Encoding.ASCII.GetString(originForm.ToArray());
        StringAssert.StartsWith(originText, "GET /path?x=1 HTTP/1.1\r\n");
        Assert.IsFalse(originText.Contains("Proxy-Connection", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(originText.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));

        var relative = Encoding.ASCII.GetBytes("GET /path HTTP/1.0\r\nHost: h\r\n\r\n");
        var relHead = H1FlatWireRelay.TryScanRequestHead(relative);
        await using var absOut = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(absOut, relative, ReadOnlyMemory<byte>.Empty, relHead,
            new H1FlatRewrite
            {
                AbsolutePrefix = "http://127.0.0.1:9",
                ForceHttp11 = true,
                AddKeepAlive = true,
                ProxyAuthorizationValue = "Basic dXNlcjpwYXNz",
                StripProxyHeaders = true,
            }, CancellationToken.None);
        var spliceRaw = Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: client\r\n\r\n");
        var spliceHead = H1FlatWireRelay.TryScanRequestHead(spliceRaw);
        var hostBytes = Encoding.ASCII.GetBytes("127.0.0.1:9");
        var hostOnly = new H1FlatRewrite { HostOverride = "127.0.0.1:9", HostOverrideBytes = hostBytes };
        Assert.IsTrue(H1FlatWireRelay.IsHostOnlyRewrite(spliceHead, hostOnly));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual(spliceRaw.AsSpan(spliceHead.HostValueOffset, spliceHead.HostValueLength), hostBytes));
        Assert.IsTrue(H1FlatWireRelay.HostBytesEqual("Example.Test"u8, "example.test"u8));
        Assert.IsTrue(H1FlatWireRelay.HostBytesEqual("example.test"u8, "Example.Test"u8));
        var spliced = new byte[spliceRaw.Length - spliceHead.HostValueLength + hostBytes.Length];
        var splicedCount = H1FlatWireRelay.SpliceHostValue(spliced, spliceRaw, spliceHead.HostValueOffset, spliceHead.HostValueLength, hostBytes);
        await using var splicedOut = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(splicedOut, spliceRaw, ReadOnlyMemory<byte>.Empty, spliceHead, hostOnly, CancellationToken.None);
        CollectionAssert.AreEqual(splicedOut.ToArray(), spliced.AsSpan(0, splicedCount).ToArray());
        hostOnly.StripConnection = true;
        Assert.IsFalse(H1FlatWireRelay.IsHostOnlyRewrite(spliceHead, hostOnly));

        var noHost = Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nAccept: */*\r\n\r\n");
        var noHostHead = H1FlatWireRelay.TryScanRequestHead(noHost);
        await using var inserted = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(inserted, noHost, ReadOnlyMemory<byte>.Empty, noHostHead,
            new H1FlatRewrite { HostOverride = "inserted.test" }, CancellationToken.None);
        StringAssert.Contains(Encoding.ASCII.GetString(inserted.ToArray()), "Host: inserted.test\r\n");

        var bare = Encoding.ASCII.GetBytes("GET via HTTP/1.1\r\nHost: h\r\n\r\n");
        var bareHead = H1FlatWireRelay.TryScanRequestHead(bare);
        await using var prefixed = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(prefixed, bare, ReadOnlyMemory<byte>.Empty, bareHead,
            new H1FlatRewrite { AbsolutePrefix = "http://127.0.0.1:9" }, CancellationToken.None);
        StringAssert.StartsWith(Encoding.ASCII.GetString(prefixed.ToArray()), "GET http://127.0.0.1:9/via HTTP/1.1\r\n");

        var absText = Encoding.ASCII.GetString(absOut.ToArray());
        StringAssert.StartsWith(absText, "GET http://127.0.0.1:9/path HTTP/1.1\r\n");
        StringAssert.Contains(absText, "Connection: keep-alive\r\n");
        StringAssert.Contains(absText, "Proxy-Authorization: Basic dXNlcjpwYXNz\r\n");

        var splitBody = Encoding.ASCII.GetBytes("POST /a HTTP/1.1\r\nHost: h\r\nContent-Length: 4\r\n\r\n");
        var splitHead = H1FlatWireRelay.TryScanRequestHead(splitBody);
        await using var tailOut = new MemoryStream();
        await H1FlatWireRelay.WriteWireRequestAsync(tailOut, splitBody, "WXYZ"u8.ToArray(), splitHead, default, CancellationToken.None);
        StringAssert.EndsWith(Encoding.ASCII.GetString(tailOut.ToArray()), "WXYZ");

        await using var response = new MemoryStream();
        await H1FlatWireRelay.WriteWireResponseAsync(response, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n"u8.ToArray(), "OK"u8.ToArray(), CancellationToken.None);
        Assert.AreEqual("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK", Encoding.ASCII.GetString(response.ToArray()));
    }

    [TestMethod]
    public void OriginForm_AndAbsoluteDetection()
    {
        Assert.IsTrue(H1FlatWireRelay.IsAbsoluteHttp("http://h/a"u8));
        Assert.IsFalse(H1FlatWireRelay.IsAbsoluteHttp("/a"u8));
        Assert.IsTrue(H1FlatWireRelay.OriginFormPath("http://h:9/a?b=1"u8).SequenceEqual("/a?b=1"u8));
        Assert.IsTrue(H1FlatWireRelay.OriginFormPath("http://[::1]:9"u8).SequenceEqual("/"u8));
        Assert.IsTrue(H1FlatWireRelay.OriginFormPath("/already"u8).SequenceEqual("/already"u8));
    }

    [TestMethod]
    public async Task WireWindow_PreservesLeftoverBytes()
    {
        using var proxy = new ProxyServer(false, false, false);
        var payload = Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: h\r\n\r\nGET /b HTTP/1.1\r\nHost: h\r\n\r\n");
        await using var transport = new MemoryStream(payload);
        await using var stream = new HttpStream(proxy, transport, proxy.BufferPool, CancellationToken.None);
        Assert.IsTrue(stream.TryPrepareFill(out var window));
        var read = await transport.ReadAsync(window);
        stream.CommitDirectFill(read);
        Assert.IsTrue(stream.DataAvailable);
        var head = H1FlatWireRelay.TryScanRequestHead(stream.UnreadSpan);
        stream.ConsumeUnread(head.HeadLength);
        Assert.IsTrue(stream.TryPrepareFill(out _));
        stream.ShiftUnreadToStart();
        var leftover = new byte[stream.UnreadCount];
        stream.UnreadSpan.CopyTo(leftover);
        Assert.IsTrue(Encoding.ASCII.GetString(leftover).StartsWith("GET /b ", StringComparison.Ordinal));
        Assert.AreEqual(leftover.Length, stream.Read(leftover, 0, leftover.Length));
        stream.ConsumeUnread(1);
        Assert.IsTrue(stream.TryPrepareFill(out _));
        stream.CommitDirectFill(0);
        stream.ConsumeUnread(0);
        stream.ConsumeUnread(100000);
        stream.ShiftUnreadToStart();
        await stream.FlushHeldHeadersAsync(CancellationToken.None);
        stream.MarkWriteClosed();
        Assert.IsTrue(stream.IsWriteClosed);
    }

    [TestMethod]
    public void Eligibility_GatesAndTopologies()
    {
        using var proxy = new ProxyServer(false, false, false);
        var transparent = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 9,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));

        proxy.Enable100ContinueBehaviour = true;
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));
        proxy.Enable100ContinueBehaviour = false;
        proxy.EnableWinAuth = true;
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));
        proxy.EnableWinAuth = false;
        proxy.GetCustomUpStreamProxyFunc = _ => Task.FromResult<IExternalProxy?>(null);
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));
        proxy.GetCustomUpStreamProxyFunc = null;
        proxy.ResponseHeaderContributor = static _ => { };
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));
        proxy.ResponseHeaderContributor = null;
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, UpstreamHttpProtocol.Http2));
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, UpstreamHttpProtocol.Http3));

        proxy.BeforeRequest += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));

        using var routed = new ProxyServer(false, false, false);
        routed.ReverseProxy = new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
        {
            Routes =
            [
                new Titanium.Web.Proxy.Abstractions.Routing.RouteConfig
                {
                    Id = "r",
                    ClusterId = "c",
                    Match = new Titanium.Web.Proxy.Abstractions.Routing.RouteMatch { Path = "/" },
                },
            ],
        };
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(routed, transparent, null, null));

        var explicitEp = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(new ProxyServer(false, false, false), explicitEp, null, null));

        var connect = new ConnectRequest((ByteString)"127.0.0.1:443") { IsHttps = true };
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(new ProxyServer(false, false, false), explicitEp, connect, null));
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(new ProxyServer(false, false, false), new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false), new ConnectRequest(default), null));
    }

    /// <summary>
    ///     A cleartext leg through a hop that may answer 407 must not be relayed: the relay only offers the
    ///     Basic credentials it injects itself, so it would forward that hop's Digest/Negotiate challenge to
    ///     the client instead of answering it. A CONNECT tunnel keeps the fast path.
    /// </summary>
    [TestMethod]
    public void Eligibility_CleartextBehindAuthenticatingUpstreamHop_StaysOnSessionPath()
    {
        using var proxy = new ProxyServer(false, false, false);
        var transparent = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));

        // Credentials alone make the hop able to challenge us.
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.9", 8080, "alice", "secret");
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));

        // A hop with no credential material cannot answer 407 itself, so the relay is still safe.
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.9", 8080);
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));

        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.9", 8080) { UseDefaultCredentials = true };
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, transparent, null, null));

        // TLS to the origin is a tunnel hop even when the same credentials are configured.
        var tlsForward = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
        };
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(proxy, tlsForward, null, null));

        // A CONNECT tunnel negotiates the hop's challenge in the connection factory, not in the relay.
        var connect = new ConnectRequest((ByteString)"127.0.0.1:443") { IsHttps = true };
        Assert.IsTrue(H1FlatWireRelay.IsConnectionEligible(proxy, new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false),
            connect, null));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_GetHeadPostKeepAlive_MatchTier2()
    {
        await using var origin = await Origin.Start();
        using var flat = StartTransparent(origin.Port);
        using var tier2 = StartTransparent(origin.Port, intercept: true);
        foreach (var raw in new[]
                 {
                     "GET /get HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n",
                     "HEAD /head HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n",
                     "DELETE /item HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n",
                     "OPTIONS /opt HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n",
                     "POST /post HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 5\r\n\r\nhello",
                     "PUT /put HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 3\r\n\r\nxyz",
                 })
        {
            var left = await RoundTrip(flat.Port, raw);
            var right = await RoundTrip(tier2.Port, raw);
            Assert.AreEqual(right.Status, left.Status, raw);
            CollectionAssert.AreEqual(right.Body, left.Body, raw);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_KnownLengthAbove64KiB_StaysFlat()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        H1FlatWireRelay.ResetCounters();
        var exact = new byte[H1FlatWireRelay.MaxFlatBodyBytes];
        exact.AsSpan().Fill((byte)'A');
        var exactRaw = BuildPost("/exact", exact);
        var exactResponse = await RoundTrip(proxy.Port, exactRaw);
        Assert.AreEqual(200, exactResponse.Status);
        Assert.AreEqual(exact.Length, exactResponse.Body.Length);
        Assert.IsTrue(H1FlatWireRelay.Exchanges >= 1);
        var handoffsAfterExact = H1FlatWireRelay.Handoffs;

        var bigger = new byte[H1FlatWireRelay.MaxFlatBodyBytes + 1];
        bigger.AsSpan().Fill((byte)'B');
        var biggerResponse = await RoundTrip(proxy.Port, BuildPost("/bigger", bigger));
        Assert.AreEqual(200, biggerResponse.Status);
        Assert.AreEqual(bigger.Length, biggerResponse.Body.Length);
        CollectionAssert.AreEqual(bigger, biggerResponse.Body);
        Assert.AreEqual(handoffsAfterExact, H1FlatWireRelay.Handoffs);
    }

    [TestMethod]
    public void StreamChunk_MatchesFourTls13RecordsAndStaysOffTheLargeObjectHeap()
    {
        var actual1 = H1FlatWireRelay.StreamChunkBytes;
        Assert.AreEqual(TlsStream.Tls13BatchPlaintext, actual1);
        Assert.IsTrue(actual1 <= 65536);
        Assert.IsTrue(actual1 < 85000);
        var rented = ArrayPool<byte>.Shared.Rent(actual1);
        try
        {
            Assert.AreEqual(65536, rented.Length);
            Assert.IsTrue(rented.Length < 85000);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_Early64K_StreamsContentLengthAndChunkedBeforeTheBodyFinishes()
    {
        await AssertEarly64K(contentLength: true);
        await AssertEarly64K(contentLength: false);
    }

    private static async Task AssertEarly64K(bool contentLength)
    {
        var payload = new byte[65536];
        payload.AsSpan().Fill((byte)'Q');
        payload[0] = (byte)'A';
        payload[^1] = (byte)'Z';
        await using var origin = await EarlyBodyOrigin.Start();
        using var proxy = StartTransparent(origin.Port);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        var head = contentLength
            ? $"POST /early HTTP/1.1\r\nHost: h\r\nContent-Length: {payload.Length}\r\n\r\n"
            : "POST /early HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        var first = contentLength
            ? payload.AsMemory(0, 8192)
            : ChunkBytes(payload.AsMemory(0, 8192));
        await stream.WriteAsync(first);
        await stream.FlushAsync();

        var early = await ReadHttpResponse(stream).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(200, early.Status, contentLength ? "content-length" : "chunked");
        Assert.AreEqual("pong", Encoding.ASCII.GetString(early.Body));

        if (contentLength)
            await stream.WriteAsync(payload.AsMemory(8192));
        else
        {
            await stream.WriteAsync(ChunkBytes(payload.AsMemory(8192)));
            await stream.WriteAsync("0\r\n\r\n"u8.ToArray());
        }

        await stream.WriteAsync("GET /next HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n"u8.ToArray());
        var next = await ReadHttpResponse(stream);
        Assert.AreEqual(200, next.Status);
        Assert.AreEqual("next", Encoding.ASCII.GetString(next.Body));
        Assert.AreEqual(65536, origin.BodyLength);
        Assert.AreEqual((byte)'A', origin.First);
        Assert.AreEqual((byte)'Z', origin.Last);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TlsClient_Early64K_Returns200BeforeTheBodyFinishesAndKeepsTheConnection()
    {
        using var cert = CreateOriginCert();
        await using var origin = await EarlyBodyOrigin.Start();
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
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");
            var payload = new byte[65536];
            payload.AsSpan().Fill((byte)'Q');
            payload[0] = (byte)'A';
            payload[^1] = (byte)'Z';
            var head = $"POST /early HTTP/1.1\r\nHost: localhost\r\nContent-Length: {payload.Length}\r\n\r\n";
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(head));
            await ssl.WriteAsync(payload.AsMemory(0, 8192));
            await ssl.FlushAsync();
            // The rest of the body is sent only after this read, so the response cannot have waited for it. No time limit is needed.
            var early = await ReadHttpResponse(ssl).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(200, early.Status);
            Assert.AreEqual("pong", Encoding.ASCII.GetString(early.Body));

            await ssl.WriteAsync(payload.AsMemory(8192));
            await ssl.WriteAsync("GET /next HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"u8.ToArray());
            var next = await ReadHttpResponse(ssl);
            Assert.AreEqual(200, next.Status);
            Assert.AreEqual("next", Encoding.ASCII.GetString(next.Body));
            Assert.AreEqual(65536, origin.BodyLength);
            Assert.AreEqual((byte)'A', origin.First);
            Assert.AreEqual((byte)'Z', origin.Last);
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task Transparent_StreamingPost_Returns502WhenTheClientClosesEarly()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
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
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        });
        try
        {
            using var proxy = StartTransparent(port);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            var stream = client.GetStream();
            await stream.WriteAsync("POST /early HTTP/1.1\r\nHost: h\r\nContent-Length: 10000\r\n\r\n"u8.ToArray());
            await stream.WriteAsync(new byte[100]);
            client.Client.Shutdown(SocketShutdown.Send);
            var response = await ReadHttpResponse(stream).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(502, response.Status);
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_StreamingPost_RejectsABadChunkAndALongChunkLine()
    {
        Assert.AreEqual(502, (await StreamingRoundTrip("POST /x HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\nZZ\r\n")).Status);
        Assert.AreEqual(502, (await StreamingRoundTrip("POST /x HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n" + new string('a', 5000))).Status);
        Assert.AreEqual(502, (await StreamingRoundTrip("POST /x HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n" + new string('t', 70000))).Status);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_StreamingPost_ClosesWhenTheOriginCloses()
    {
        var payload = new byte[65536];
        payload.AsSpan().Fill((byte)'B');
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var scratch = new byte[8192];
            if (await stream.ReadAsync(scratch) == 0)
                return;
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
            while (await stream.ReadAsync(scratch) > 0)
            {
            }
        });
        try
        {
            using var proxy = StartTransparent(port);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            var stream = client.GetStream();
            var head = $"POST /early HTTP/1.1\r\nHost: h\r\nContent-Length: {payload.Length}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(payload.AsMemory(0, 8192));
            var early = await ReadHttpResponse(stream).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(200, early.Status);
            Assert.AreEqual("ok", Encoding.ASCII.GetString(early.Body));
            await stream.WriteAsync(payload.AsMemory(8192));
            await accepted.WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<HttpResult> StreamingRoundTrip(string raw)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var scratch = new byte[8192];
                while (await stream.ReadAsync(scratch) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        });
        try
        {
            using var proxy = StartTransparent(port);
            return await RoundTrip(proxy.Port, raw);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static byte[] ChunkBytes(ReadOnlyMemory<byte> data)
    {
        var hex = Encoding.ASCII.GetBytes(data.Length.ToString("x") + "\r\n");
        var bytes = new byte[hex.Length + data.Length + 2];
        hex.CopyTo(bytes, 0);
        data.Span.CopyTo(bytes.AsSpan(hex.Length));
        bytes[^2] = (byte)'\r';
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_204_304_KeepAlive_Pipeline_Close_AndHttp10()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        var noContent = await RoundTrip(proxy.Port, "GET /204 HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(204, noContent.Status);
        Assert.AreEqual(0, noContent.Body.Length);
        var notModified = await RoundTrip(proxy.Port, "GET /304 HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(304, notModified.Status);

        using var socket = await Connect(proxy.Port);
        var two = Encoding.ASCII.GetBytes("GET /one HTTP/1.1\r\nHost: h\r\n\r\nGET /two HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
        await socket.WriteAsync(two);
        var first = await ReadHttpResponse(socket);
        var second = await ReadHttpResponse(socket);
        Assert.AreEqual(200, first.Status);
        Assert.AreEqual("one", Encoding.ASCII.GetString(first.Body));
        Assert.AreEqual(200, second.Status);
        Assert.AreEqual("two", Encoding.ASCII.GetString(second.Body));

        var closed = await RoundTrip(proxy.Port, "GET /close HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
        Assert.AreEqual(200, closed.Status);
        var http10Close = await RoundTrip(proxy.Port, "GET /old HTTP/1.0\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, http10Close.Status);
        var http10Keep = await RoundTrip(proxy.Port, "GET /old HTTP/1.0\r\nHost: h\r\nConnection: keep-alive\r\n\r\n");
        Assert.AreEqual(200, http10Keep.Status);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_ForwardCleartextRewritesHost()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        var response = await RoundTrip(proxy.Port, $"GET /host HTTP/1.1\r\nHost: 127.0.0.1:{proxy.Port}\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        var seen = origin.LastRequestText;
        StringAssert.Contains(seen, $"Host: 127.0.0.1:{origin.Port}\r\n");
        Assert.IsFalse(seen.Contains($"Host: 127.0.0.1:{proxy.Port}", StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_MatchingHost_ForwardsOriginalBytes()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        var host = $"127.0.0.1:{origin.Port}";
        var response = await RoundTrip(proxy.Port, $"GET /same HTTP/1.1\r\nHost: {host}\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        StringAssert.Contains(origin.LastRequestText, $"Host: {host}\r\n");
        StringAssert.Contains(origin.LastRequestText, "GET /same HTTP/1.1\r\n");

        var again = await RoundTrip(proxy.Port, $"GET /same2 HTTP/1.1\r\nHost: {host.ToUpperInvariant()}\r\n\r\n");
        Assert.AreEqual(200, again.Status);
        StringAssert.Contains(origin.LastRequestText, "GET /same2 HTTP/1.1\r\n");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task AdversarialRequests_HandOffWithoutLosingBytes()
    {
        await using var origin = await Origin.Start();
        using var flat = StartTransparent(origin.Port);
        using var tier2 = StartTransparent(origin.Port, intercept: true);

        foreach (var raw in new[]
                 {
                     "POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\nx",
                     "POST / HTTP/1.1\r\nHost: h\r\nContent-Length: nope\r\n\r\n",
                     "GET / HTTP/1.1\nHost: h\n\n",
                     "GET / HTTP/1.1\r\nHost: h\r\n Fold: x\r\n\r\n",
                     "GET / HTTP/1.1\r\nHost : h\r\n\r\n",
                     "POST /expect HTTP/1.1\r\nHost: h\r\nContent-Length: 4\r\nExpect: 100-continue\r\n\r\nbody",
                 })
        {
            var left = await RoundTrip(flat.Port, raw);
            var right = await RoundTrip(tier2.Port, raw);
            Assert.AreEqual(right.Status, left.Status, raw);
            CollectionAssert.AreEqual(right.Body, left.Body, raw);
        }

        await RoundTrip(flat.Port, "POST /chunk HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
        Assert.IsTrue(origin.Bodies.Exists(static body => body.Contains("hello", StringComparison.Ordinal)));
        Assert.IsTrue(origin.Bodies.Exists(static body => body.Contains("body", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Upgrade_HandsOffAndStillSwitchesProtocols()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        using var socket = await Connect(proxy.Port);
        var request = "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n";
        await socket.WriteAsync(Encoding.ASCII.GetBytes(request));
        var response = await ReadHttpResponse(socket, readBody: false);
        Assert.AreEqual(101, response.Status);
        var pong = new byte[4];
        var got = await ReadExact(socket, pong);
        Assert.AreEqual(4, got);
        Assert.AreEqual("pong", Encoding.ASCII.GetString(pong));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PartialReads_AndStalePool_RetryOnlyIdempotent()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        using var socket = await Connect(proxy.Port);
        var request = Encoding.ASCII.GetBytes("GET /slow HTTP/1.1\r\nHost: h\r\n\r\n");
        foreach (var b in request)
        {
            await socket.WriteAsync(new[] { b });
            await Task.Delay(2);
        }

        var response = await ReadHttpResponse(socket);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("slow", Encoding.ASCII.GetString(response.Body));

        await origin.CloseIdleAsync();
        var getsBefore = origin.GetCount;
        await socket.WriteAsync(Encoding.ASCII.GetBytes("GET /retry HTTP/1.1\r\nHost: h\r\n\r\n"));
        var retried = await ReadHttpResponse(socket);
        Assert.AreEqual(200, retried.Status);
        Assert.AreEqual("retry", Encoding.ASCII.GetString(retried.Body));
        Assert.IsTrue(origin.GetCount >= getsBefore + 1);

        await origin.CloseIdleAsync();
        var postsBefore = origin.PostCount;
        await socket.WriteAsync(Encoding.ASCII.GetBytes("POST /once HTTP/1.1\r\nHost: h\r\nContent-Length: 3\r\n\r\nxyz"));
        var posted = await ReadHttpResponse(socket);
        Assert.IsTrue(origin.PostCount - postsBefore <= 1, $"POST was forwarded {origin.PostCount - postsBefore} times");
        if (posted.Status == 200)
            Assert.AreEqual(1, origin.PostCount - postsBefore);
        else
            Assert.AreEqual(502, posted.Status);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Responses_ChunkedLargeAndEof()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        var chunked = await RoundTrip(proxy.Port, "GET /chunked HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, chunked.Status);
        Assert.AreEqual("hello-chunk", Encoding.ASCII.GetString(chunked.Body));

        H1FlatWireRelay.ResetCounters();
        var large = await RoundTrip(proxy.Port, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, large.Status);
        Assert.AreEqual(70 * 1024, large.Body.Length);
        Assert.AreEqual((byte)'Z', large.Body[0]);
        Assert.AreEqual((byte)'Z', large.Body[^1]);
        Assert.AreEqual(0, H1FlatWireRelay.Handoffs);
        Assert.IsTrue(H1FlatWireRelay.Exchanges >= 1);

        var chunkBig = await RoundTrip(proxy.Port, "GET /chunkbig HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, chunkBig.Status);
        Assert.AreEqual(10000, chunkBig.Body.Length);
        Assert.AreEqual((byte)'B', chunkBig.Body[0]);
        Assert.AreEqual((byte)'B', chunkBig.Body[^1]);

        var eof = await RoundTrip(proxy.Port, "GET /eof HTTP/1.0\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, eof.Status);
        Assert.AreEqual("until-close", Encoding.ASCII.GetString(eof.Body));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ReadHttpResponse_DecodesChunkedBodyReturnedWithHead()
    {
        var raw = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n6\r\nhello-\r\n5\r\nchunk\r\n0\r\n\r\n"u8.ToArray();
        using var stream = new MemoryStream(raw);
        var response = await ReadHttpResponse(stream);
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello-chunk", Encoding.ASCII.GetString(response.Body));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlatLoop_InterimSwitchChunkExtensionHandoffAndRewrite()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);

        using (var socket = await Connect(proxy.Port))
        {
            await socket.WriteAsync(Encoding.ASCII.GetBytes("GET /hop HTTP/1.1\r\nHost: h\r\nConnection: close, x-drop\r\nX-Drop: secret\r\n\r\n"));
            var hop = await ReadHttpResponse(socket);
            Assert.AreEqual(200, hop.Status);
        }

        Assert.IsFalse(origin.LastRequestText.Contains("X-Drop", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(origin.LastRequestText.Contains("secret", StringComparison.Ordinal));

        using (var socket = await Connect(proxy.Port))
        {
            await socket.WriteAsync(Encoding.ASCII.GetBytes("GET /interim HTTP/1.1\r\nHost: h\r\n\r\n"));
            var continueHead = new byte["HTTP/1.1 100 Continue\r\n\r\n".Length];
            Assert.AreEqual(continueHead.Length, await ReadExact(socket, continueHead));
            var final = await ReadHttpResponse(socket);
            Assert.AreEqual(200, final.Status);
            Assert.AreEqual("ok", Encoding.ASCII.GetString(final.Body));
        }

        using (var socket = await Connect(proxy.Port))
        {
            await socket.WriteAsync(Encoding.ASCII.GetBytes("GET /switch HTTP/1.1\r\nHost: h\r\n\r\n"));
            var switching = new byte["HTTP/1.1 101 Switching Protocols\r\n\r\n".Length];
            Assert.AreEqual(switching.Length, await ReadExact(socket, switching));
            Assert.IsTrue(Encoding.ASCII.GetString(switching).StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal));
        }

        var extended = await RoundTrip(proxy.Port, "GET /chext HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, extended.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(extended.Body));

        H1FlatWireRelay.ResetCounters();
        var star = await RoundTrip(proxy.Port, "OPTIONS * HTTP/1.1\r\nHost: h\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(star.Status is 200 or 400 or 501);
        Assert.IsTrue(H1FlatWireRelay.Handoffs >= 1);

        using var explicitProxy = StartExplicit();
        H1FlatWireRelay.ResetCounters();
        var bad = await RoundTrip(explicitProxy.Port, "GET noscheme HTTP/1.1\r\n\r\n");
        Assert.IsTrue(bad.Status is 0 or 400 or 502);
        Assert.IsTrue(H1FlatWireRelay.Handoffs >= 1);

        using var normalized = StartTransparent(origin.Port);
        normalized.Server.OriginHttpVersionPolicy = OriginHttpVersionPolicy.NormalizeToHttp11;
        var version = await RoundTrip(normalized.Port, "GET /norm HTTP/1.0\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, version.Status);
        StringAssert.StartsWith(origin.LastRequestText, "GET /norm HTTP/1.1\r\n");
        StringAssert.Contains(origin.LastRequestText, "Connection: keep-alive");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlatExchange_RecordsOneRequestMetric()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartTransparent(origin.Port);
        using var listener = new MeterListener();
        long requests = 0;
        long active = 0;
        string? protocol = null;
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == ProxyMetrics.MeterName &&
                instrument.Name is "twp.proxy.requests" or "twp.proxy.requests.active")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Name == "twp.proxy.requests")
            {
                requests += measurement;
                foreach (var tag in tags)
                {
                    if (tag.Key == "protocol")
                        protocol = tag.Value?.ToString();
                }
            }
            else if (instrument.Name == "twp.proxy.requests.active")
            {
                active += measurement;
            }
        });
        listener.Start();
        var enabled = false;
        for (var i = 0; i < 50 && !enabled; i++)
        {
            enabled = ProxyMetrics.RequestMetricsEnabled;
            if (!enabled)
                await Task.Delay(20);
        }

        Assert.IsTrue(enabled);
        var response = await RoundTrip(proxy.Port, "GET /metric HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        for (var i = 0; i < 50 && requests < 1; i++)
            await Task.Delay(20);
        Assert.AreEqual(1, requests);
        Assert.AreEqual("h1", protocol);
        Assert.AreEqual(0, active);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ExplicitProxy_RewritesAbsoluteFormAndStripsProxyHeaders()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartExplicit();
        var raw = $"GET http://127.0.0.1:{origin.Port}/abs?q=1 HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\nProxy-Connection: keep-alive\r\nProxy-Authorization: Basic bm9wZTpwYXNz\r\n\r\n";
        var response = await RoundTrip(proxy.Port, raw);
        Assert.AreEqual(200, response.Status);
        var seen = origin.LastRequestText;
        StringAssert.StartsWith(seen, "GET /abs?q=1 HTTP/1.1\r\n");
        Assert.IsFalse(seen.Contains("Proxy-Connection", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(seen.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamCleartextProxy_RewritesToAbsoluteForm()
    {
        await using var upstream = await Origin.Start();
        using var proxy = StartTransparent(9);
        proxy.Server.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstream.Port, "user", "pass");
        var response = await RoundTrip(proxy.Port, "GET /via HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        var seen = upstream.LastRequestText;
        StringAssert.StartsWith(seen, "GET http://127.0.0.1:9/via HTTP/1.1\r\n");
        StringAssert.Contains(seen, "Proxy-Authorization: Basic ");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ExplicitLane_ExercisesGeneralLoopBranches()
    {
        await using var origin = await Origin.Start();
        await using var other = await Origin.Start();
        using var proxy = StartExplicit();

        var noContent = await RoundTrip(proxy.Port, $"GET http://127.0.0.1:{origin.Port}/204 HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n");
        Assert.AreEqual(204, noContent.Status);

        var relative = await RoundTrip(proxy.Port, $"GET /rel HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n");
        Assert.AreEqual(200, relative.Status);
        StringAssert.Contains(origin.LastRequestText, "GET /rel ");

        using (var socket = await Connect(proxy.Port))
        {
            await socket.WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{origin.Port}/a HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"));
            Assert.AreEqual(200, (await ReadHttpResponse(socket)).Status);
            await socket.WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{other.Port}/b HTTP/1.1\r\nHost: 127.0.0.1:{other.Port}\r\n\r\n"));
            Assert.AreEqual(200, (await ReadHttpResponse(socket)).Status);
        }

        var eof = await RoundTrip(proxy.Port, $"GET http://127.0.0.1:{origin.Port}/eof HTTP/1.0\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n");
        Assert.AreEqual(200, eof.Status);

        var body = new byte[9000];
        var postHead = Encoding.ASCII.GetBytes($"POST http://127.0.0.1:{origin.Port}/bulk HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\nContent-Length: {body.Length}\r\n\r\n");
        var post = new byte[postHead.Length + body.Length];
        postHead.CopyTo(post, 0);
        var posted = await RoundTrip(proxy.Port, post);
        Assert.AreEqual(200, posted.Status);

        H1FlatWireRelay.ResetCounters();
        var bigger = new byte[H1FlatWireRelay.MaxFlatBodyBytes + 1];
        var bigHead = Encoding.ASCII.GetBytes($"POST http://127.0.0.1:{origin.Port}/bigger HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\nContent-Length: {bigger.Length}\r\n\r\n");
        var bigRaw = new byte[bigHead.Length + bigger.Length];
        bigHead.CopyTo(bigRaw, 0);
        var handed = await RoundTrip(proxy.Port, bigRaw);
        Assert.AreEqual(200, handed.Status);
        Assert.IsTrue(H1FlatWireRelay.Handoffs >= 1);

        var beforeStar = H1FlatWireRelay.Handoffs;
        await RoundTrip(proxy.Port, "OPTIONS * HTTP/1.1\r\nHost: h\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(H1FlatWireRelay.Handoffs > beforeStar);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Explicit_StalePooledSocket_RetriesIdempotentGet()
    {
        await using var origin = await Origin.Start();
        using var proxy = StartExplicit();
        using var socket = await Connect(proxy.Port);
        await socket.WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{origin.Port}/slow HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"));
        Assert.AreEqual(200, (await ReadHttpResponse(socket)).Status);
        await origin.CloseIdleAsync();
        await socket.WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{origin.Port}/retry HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n"));
        var retried = await ReadHttpResponse(socket);
        Assert.AreEqual(200, retried.Status);
        Assert.AreEqual("retry", Encoding.ASCII.GetString(retried.Body));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ExplicitUpstream_RewritesOriginFormToAbsolute()
    {
        await using var upstream = await Origin.Start();
        using var proxy = StartExplicit();
        proxy.Server.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstream.Port, "user", "pass");
        var response = await RoundTrip(proxy.Port, "GET /via HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        StringAssert.StartsWith(upstream.LastRequestText, "GET http://127.0.0.1:9/via HTTP/1.1\r\n");
        StringAssert.Contains(upstream.LastRequestText, "Proxy-Authorization: Basic ");

        using var open = StartExplicit();
        open.Server.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstream.Port);
        var anonymous = await RoundTrip(open.Port, "GET /open HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n");
        Assert.AreEqual(200, anonymous.Status);
        StringAssert.StartsWith(upstream.LastRequestText, "GET http://127.0.0.1:9/open HTTP/1.1\r\n");
        Assert.IsFalse(upstream.LastRequestText.Contains("Proxy-Authorization", StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_UnreachableOrigin_Returns502()
    {
        using var proxy = StartTransparent(1);
        var response = await RoundTrip(proxy.Port, "GET /down HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.IsTrue(response.Status is 0 or 502);
    }

    [TestMethod]
    [Timeout(40_000)]
    public async Task DecryptedConnectTunnel_ProxiesOriginForm()
    {
        using var cert = CreateOriginCert();
        await using var origin = await Origin.Start(cert);
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = true;
            return Task.CompletedTask;
        };
        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true);
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            using var socket = await Connect(endpoint.Port);
            var connect = $"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n";
            await socket.WriteAsync(Encoding.ASCII.GetBytes(connect));
            var established = await ReadHttpResponse(socket, readBody: false);
            Assert.AreEqual(200, established.Status);
            await using var ssl = new SslStream(socket, leaveInnerStreamOpen: true, static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("127.0.0.1");
            var request = "GET /tun HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n";
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(request));
            var response = await ReadHttpResponse(ssl);
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("tun", Encoding.ASCII.GetString(response.Body));
            StringAssert.StartsWith(origin.LastRequestText, "GET /tun HTTP/1.1\r\n");
        }
        finally
        {
            proxy.Stop();
        }
    }

    private static H1FlatRequestHead Scan(string raw) =>
        H1FlatWireRelay.TryScanRequestHead(Encoding.ASCII.GetBytes(raw));

    /// <summary>
    ///     The scanner records where the client's <c>Connection</c> line sits, because a cleartext relay removes exactly
    ///     that line to reproduce the session path. A wrong offset would delete head bytes or leave the header behind, and
    ///     neither shows up in a passing response.
    /// </summary>
    [TestMethod]
    public void Scanner_RecordsTheConnectionLineExtent()
    {
        const string raw = "GET / HTTP/1.1\r\nHost: h\r\nConnection: close\r\nX-A: 1\r\n\r\n";
        var head = Scan(raw);
        Assert.AreEqual(1, head.ConnectionLineCount);
        Assert.IsTrue(head.ConnectionLineOffset > 0);

        var line = raw.Substring(head.ConnectionLineOffset, head.ConnectionLineLength);
        Assert.AreEqual("Connection: close\r\n", line, "the recorded extent is the whole line including its CRLF");

        var none = Scan("GET / HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(0, none.ConnectionLineCount);
        Assert.AreEqual(-1, none.ConnectionLineOffset, "a head with no Connection header records no extent");

        var duplicate = Scan("GET / HTTP/1.1\r\nHost: h\r\nConnection: close\r\nConnection: close\r\n\r\n");
        Assert.AreEqual(2, duplicate.ConnectionLineCount,
            "a duplicate is counted, so a caller can refuse a head it would only half-remove");
        Assert.AreEqual("Connection: close\r\n",
            "GET / HTTP/1.1\r\nHost: h\r\nConnection: close\r\nConnection: close\r\n\r\n"
                .Substring(duplicate.ConnectionLineOffset, duplicate.ConnectionLineLength));
    }

    /// <summary>
    ///     The origin-head builder is what makes a relayed request byte-identical to the session path's, so it is
    ///     asserted directly over every combination it can be given rather than inferred from a passing exchange.
    /// </summary>
    [TestMethod]
    public void InlineOriginHead_LeavesARequestThatNeedsNoEditByteIdentical()
    {
        var raw = Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: h\r\n\r\nbody");
        var head = H1FlatWireRelay.TryScanRequestHead(raw);
        Assert.AreEqual(raw.Length, H1InlineOriginHead.Length(head, raw.Length, default, stripConnection: false),
            "with no edit the length is the request length");

        var destination = new byte[raw.Length];
        var written = H1InlineOriginHead.Write(destination, raw, head, default, stripConnection: false);
        Assert.AreEqual(raw.Length, written);
        CollectionAssert.AreEqual(raw, destination);
    }

    [TestMethod]
    public void InlineOriginHead_RemovesOnlyTheConnectionLine()
    {
        var raw = Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\nX-A: 1\r\n\r\n");
        var head = H1FlatWireRelay.TryScanRequestHead(raw);

        var expected = "GET /a HTTP/1.1\r\nHost: h\r\nX-A: 1\r\n\r\n";
        var expectedBytes = Encoding.ASCII.GetBytes(expected);
        Assert.AreEqual(expectedBytes.Length,
            H1InlineOriginHead.Length(head, raw.Length, default, stripConnection: true));

        var destination = new byte[expectedBytes.Length];
        var written = H1InlineOriginHead.Write(destination, raw, head, default, stripConnection: true);
        Assert.AreEqual(expectedBytes.Length, written);
        Assert.AreEqual(expected, Encoding.ASCII.GetString(destination, 0, written));
    }

    [TestMethod]
    public void InlineOriginHead_SubstitutesAHostValueOfAnyLength()
    {
        const string raw = "GET /a HTTP/1.1\r\nHost: short\r\n\r\nbody";
        var message = Encoding.ASCII.GetBytes(raw);
        var head = H1FlatWireRelay.TryScanRequestHead(message);

        foreach (var replacement in new[] { "s", "short", "a-much-longer-forward-target:8443" })
        {
            var bytes = Encoding.ASCII.GetBytes(replacement);
            var expected = raw.Replace("Host: short", "Host: " + replacement, StringComparison.Ordinal);
            var expectedBytes = Encoding.ASCII.GetBytes(expected);

            Assert.AreEqual(expectedBytes.Length, H1InlineOriginHead.Length(head, message.Length, bytes, false),
                $"length for '{replacement}'");

            var destination = new byte[expectedBytes.Length];
            var written = H1InlineOriginHead.Write(destination, message, head, bytes, false);
            Assert.AreEqual(expectedBytes.Length, written, $"written for '{replacement}'");
            Assert.AreEqual(expected, Encoding.ASCII.GetString(destination, 0, written), $"bytes for '{replacement}'");
        }
    }

    /// <summary>
    ///     Both edits at once is the shape an HTTP/1.0 close request to a forward target produces, and it is the one the
    ///     churn workload sends on every request. One forward pass has to apply both without shifting the other edit.
    /// </summary>
    [TestMethod]
    public void InlineOriginHead_AppliesBothEditsInOnePass()
    {
        const string raw = "GET /a HTTP/1.0\r\nHost: short\r\nConnection: close\r\n\r\nbody";
        var message = Encoding.ASCII.GetBytes(raw);
        var head = H1FlatWireRelay.TryScanRequestHead(message);
        var host = "127.0.0.1:8080"u8.ToArray();

        const string expected = "GET /a HTTP/1.0\r\nHost: 127.0.0.1:8080\r\n\r\nbody";
        var expectedBytes = Encoding.ASCII.GetBytes(expected);
        Assert.AreEqual(expectedBytes.Length, H1InlineOriginHead.Length(head, message.Length, host, true));

        var destination = new byte[expectedBytes.Length];
        var written = H1InlineOriginHead.Write(destination, message, head, host, true);
        Assert.AreEqual(expectedBytes.Length, written);
        Assert.AreEqual(expected, Encoding.ASCII.GetString(destination, 0, written));
    }

    /// <summary>
    ///     A Connection line that comes before the Host line puts the two edits in the opposite order, which is the case
    ///     a single forward pass can get wrong by advancing to the wrong offset.
    /// </summary>
    [TestMethod]
    public void InlineOriginHead_HandlesConnectionBeforeHost()
    {
        const string raw = "GET /a HTTP/1.1\r\nConnection: close\r\nHost: short\r\nX-B: 2\r\n\r\n";
        var message = Encoding.ASCII.GetBytes(raw);
        var head = H1FlatWireRelay.TryScanRequestHead(message);
        var host = "forward.test:9000"u8.ToArray();

        const string expected = "GET /a HTTP/1.1\r\nHost: forward.test:9000\r\nX-B: 2\r\n\r\n";
        var expectedBytes = Encoding.ASCII.GetBytes(expected);

        var destination = new byte[expectedBytes.Length];
        var written = H1InlineOriginHead.Write(destination, message, head, host, true);
        Assert.AreEqual(expectedBytes.Length, written);
        Assert.AreEqual(expected, Encoding.ASCII.GetString(destination, 0, written));
    }

    /// <summary>
    ///     A cleartext forward listener's lane is the only shape whose Connection removal the relay reproduces, and a
    ///     re-encrypting listener must never be reported as an inline lane at all.
    /// </summary>
    [TestMethod]
    public void TryGetInlineRelayLane_ReportsTheCleartextShapeAndVetoesAReencryptingOrigin()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };

        var cleartext = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H1FlatWireRelay.TryGetInlineRelayLane(server, cleartext, out var lane));
        Assert.IsFalse(lane.OriginHttps, "a cleartext forward listener relays to a cleartext origin");
        Assert.IsTrue(lane.StripsCloseConnection,
            "a cleartext forward listener is the shape whose Connection removal the relay reproduces");

        // The re-encrypting shape: refused outright rather than described as a cleartext lane.
        var reencrypt = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsFalse(H1FlatWireRelay.TryGetInlineRelayLane(server, reencrypt, out var refused));
        Assert.IsTrue(refused.OriginHttps, "a refused lane still reports the origin scheme it described");
    }

    [TestMethod]
    public void TryGetInlineRelayLane_RefusesAPassthroughListener()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };

        var passthrough = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            Passthrough = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        Assert.IsFalse(H1FlatWireRelay.TryGetInlineRelayLane(server, passthrough, out var lane),
            "a passthrough listener relays raw bytes and must never get an inline lane.");
        Assert.IsFalse(lane.OriginHttps, "a refused passthrough lane must stay at its default.");
    }

    [TestMethod]
    public void InlineRelayLane_SameBytesAsComparesTheOriginSchemeAndTheCloseEdit()
    {
        var host = "127.0.0.1:8080"u8.ToArray();
        var plain = new H1FlatWireRelay.InlineRelayLane(host, null, null);
        Assert.IsTrue(plain.SameBytesAs(new H1FlatWireRelay.InlineRelayLane(host, null, null)));

        Assert.IsFalse(plain.SameBytesAs(new H1FlatWireRelay.InlineRelayLane(host, null, null, OriginHttps: true)),
            "an origin scheme change alters the bytes, so the lane no longer applies");
        Assert.IsFalse(plain.SameBytesAs(new H1FlatWireRelay.InlineRelayLane(host, null, null,
                StripsCloseConnection: true)),
            "a change in the close-header edit alters the bytes, so the lane no longer applies");
    }

    [TestMethod]
    public void MethodToken_ReusesCommonVerbs()
    {
        Assert.AreSame("GET", H1FlatWireRelay.MethodToken("GET"u8));
        Assert.AreSame("POST", H1FlatWireRelay.MethodToken("POST"u8));
        Assert.AreSame("HEAD", H1FlatWireRelay.MethodToken("HEAD"u8));
        Assert.AreSame("PUT", H1FlatWireRelay.MethodToken("PUT"u8));
        Assert.AreSame("DELETE", H1FlatWireRelay.MethodToken("DELETE"u8));
        Assert.AreSame("OPTIONS", H1FlatWireRelay.MethodToken("OPTIONS"u8));
        Assert.AreEqual("PATCH", H1FlatWireRelay.MethodToken("PATCH"u8));
        Assert.AreEqual(string.Empty, H1FlatWireRelay.MethodToken(ReadOnlySpan<byte>.Empty));
    }

    [TestMethod]
    public void ClientHost_IsReusedWhenTheBytesDoNotChange()
    {
        var cache = new H1FlatWireRelay.FlatClientCache();
        var first = cache.RememberHost("app.test"u8);
        var second = cache.RememberHost("app.test"u8);
        Assert.AreEqual("app.test", first);
        Assert.AreSame(first, second);
        Assert.AreEqual("other.test", cache.RememberHost("other.test"u8));
        Assert.IsNull(cache.RememberHost(ReadOnlySpan<byte>.Empty));
        Assert.IsFalse(H1FlatWireRelay.NeedsClientHost(null, null));
        Assert.IsTrue(H1FlatWireRelay.NeedsClientHost(null, [new TransformConfig { Kind = TransformKinds.RequestHeaderOriginalHost }]));
        Assert.IsFalse(H1FlatWireRelay.NeedsClientHost(null, [new TransformConfig { Kind = TransformKinds.RequestHeaderSet }]));
        Assert.IsTrue(H1FlatWireRelay.NeedsClientHost(
            new ForwardedHeadersConfig { XForwardedHost = ForwardedHeaderAction.Set },
            null));

        var message = "GET / HTTP/1.1\r\nHost: app.test\r\n\r\n"u8.ToArray();
        H1FlatWireRelay.BindClientHost(cache, null, null, message, default, out var skipped, out var skippedKnown);
        Assert.IsFalse(skippedKnown);
        Assert.IsNull(skipped);

        var missing = new H1FlatRequestHead { HostValueOffset = -1, HostValueLength = 4 };
        var forwarded = new ForwardedHeadersConfig { XForwardedHost = ForwardedHeaderAction.Set };
        H1FlatWireRelay.BindClientHost(cache, forwarded, null, message, missing, out var absent, out var absentKnown);
        Assert.IsTrue(absentKnown);
        Assert.IsNull(absent);

        var pastEnd = new H1FlatRequestHead { HostValueOffset = message.Length, HostValueLength = 4 };
        H1FlatWireRelay.BindClientHost(cache, forwarded, null, message, pastEnd, out var overflow, out var overflowKnown);
        Assert.IsTrue(overflowKnown);
        Assert.IsNull(overflow);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ExplicitFlat_AppliesCachedForwardedHeaders()
    {
        await using var origin = await Origin.Start();
        using var started = StartExplicit();
        started.Server.ForwardedHeaders = new ForwardedHeadersConfig
        {
            XForwardedFor = ForwardedHeaderAction.Set,
            XForwardedHost = ForwardedHeaderAction.Set,
            TrustedProxies = ["127.0.0.0/8"],
        };
        var raw = $"GET http://127.0.0.1:{origin.Port}/ping HTTP/1.1\r\nHost: app.test\r\n\r\n";
        var response = await RoundTrip(started.Port, raw);
        Assert.AreEqual(200, response.Status);
        StringAssert.Contains(origin.LastRequestText, "X-Forwarded-For: 127.0.0.1");
        StringAssert.Contains(origin.LastRequestText, "X-Forwarded-Host: app.test");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlatCluster_SplicesForwardedHeadersTransformsAndLogs()
    {
        await using var origin = await Origin.Start();
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Destinations = [new DestinationConfig { Id = "d1", Address = "127.0.0.1", Port = origin.Port, UseDestinationHost = true }],
            },
        ]);
        using var started = StartTransparent(origin.Port);
        var proxy = started.Server;
        proxy.ForwardedHeaders = new ForwardedHeadersConfig
        {
            XForwardedFor = ForwardedHeaderAction.Append,
            XForwardedProto = ForwardedHeaderAction.Set,
            XForwardedHost = ForwardedHeaderAction.Set,
            TrustedProxies = ["127.0.0.0/8"],
        };
        proxy.ReverseProxy = new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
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
                            Kind = TransformKinds.RequestHeaderSet,
                            Parameters = new Dictionary<string, string> { ["name"] = "X-Route", ["value"] = "flat" },
                        },
                        new TransformConfig
                        {
                            Kind = TransformKinds.ResponseHeaderSet,
                            Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "yes" },
                        },
                    ],
                },
            ],
            ClusterManager = manager,
            LoadBalancer = new LoadBalancer(),
        };
        var logs = new List<LiteAccessLogRecord>();
        proxy.LiteAccessLogSink = new CollectingSink(logs);

        await using (var stream = await Connect(started.Port))
        {
            await stream.WriteAsync("GET /ping HTTP/1.1\r\nHost: app.test\r\nX-Forwarded-For: 198.51.100.4\r\n\r\n"u8.ToArray());
            var scratch = new byte[1024];
            var read = await stream.ReadAsync(scratch);
            var text = Encoding.ASCII.GetString(scratch, 0, read);
            StringAssert.Contains(text, "HTTP/1.1 200");
            StringAssert.Contains(text, "X-Out: yes");
        }

        StringAssert.Contains(origin.LastRequestText, "X-Route: flat");
        StringAssert.Contains(origin.LastRequestText, "X-Forwarded-For: 198.51.100.4, 127.0.0.1");
        var logged = DateTime.UtcNow.AddSeconds(2);
        while (logs.Count == 0 && DateTime.UtcNow < logged)
            await Task.Delay(20);
        Assert.IsTrue(logs.Count >= 1);
        Assert.AreEqual(200, logs[0].StatusCode);
        Assert.AreEqual("all", logs[0].RouteId);

        var chunked = await RoundTrip(started.Port, "GET /chunked HTTP/1.1\r\nHost: app.test\r\n\r\n");
        Assert.AreEqual(200, chunked.Status);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ExplicitCluster_RoundRobinAcrossTwoOrigins()
    {
        await using var first = await Origin.Start();
        await using var second = await Origin.Start();
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = first.Port },
                    new DestinationConfig { Id = "b", Address = "127.0.0.1", Port = second.Port },
                ],
            },
        ]);
        using var started = StartExplicit();
        started.Server.ReverseProxy = new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
        {
            Routes =
            [
                new RouteConfig
                {
                    Id = "all",
                    ClusterId = "c",
                    Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                },
            ],
            ClusterManager = manager,
            LoadBalancer = new LoadBalancer(),
        };

        Assert.AreEqual(200, (await RoundTrip(started.Port, "GET /one HTTP/1.1\r\nHost: app.test\r\n\r\n")).Status);
        Assert.AreEqual(200, (await RoundTrip(started.Port, "GET /two HTTP/1.1\r\nHost: app.test\r\n\r\n")).Status);
        Assert.AreEqual(1, first.GetCount);
        Assert.AreEqual(1, second.GetCount);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task EmptyForwardHost_RoundRobinAccessLog_StaysOnFlatRelayAndSessionLogsOnce()
    {
        await using var first = await Origin.Start();
        await using var second = await Origin.Start();
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = first.Port },
                    new DestinationConfig { Id = "b", Address = "127.0.0.1", Port = second.Port },
                ],
            },
        ]);

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        Assert.IsTrue(string.IsNullOrEmpty(endpoint.ForwardHost));
        proxy.ForwardedHeaders = new ForwardedHeadersConfig
        {
            XForwardedFor = ForwardedHeaderAction.Append,
            XForwardedProto = ForwardedHeaderAction.Set,
        };
        proxy.ReverseProxy = new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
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
                            Kind = TransformKinds.RequestHeaderSet,
                            Parameters = new Dictionary<string, string> { ["name"] = "X-Route", ["value"] = "flat" },
                        },
                    ],
                },
            ],
            ClusterManager = manager,
            LoadBalancer = new LoadBalancer(),
        };
        var logs = new LockedLog();
        proxy.LiteAccessLogSink = logs;
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            Assert.IsFalse(HasAfterResponseSubscriber(proxy));
            Assert.IsFalse(proxy.NeedsHttpInterception(endpoint));
            H1FlatWireRelay.ResetCounters();

            var one = await RoundTrip(endpoint.Port, "GET /one HTTP/1.1\r\nHost: app.test\r\n\r\n");
            var two = await RoundTrip(endpoint.Port, "GET /two HTTP/1.1\r\nHost: app.test\r\n\r\n");
            Assert.AreEqual(200, one.Status);
            Assert.AreEqual(200, two.Status);
            Assert.IsTrue(H1FlatWireRelay.Exchanges >= 2, "flat exchanges " + H1FlatWireRelay.Exchanges);
            Assert.AreEqual(1, first.GetCount);
            Assert.AreEqual(1, second.GetCount);
            StringAssert.Contains(first.LastRequestText + second.LastRequestText, "X-Route: flat");
            StringAssert.Contains(first.LastRequestText + second.LastRequestText, "X-Forwarded-For:");

            var flatLogged = DateTime.UtcNow.AddSeconds(2);
            while (logs.Count < 2 && DateTime.UtcNow < flatLogged)
                await Task.Delay(20);
            Assert.AreEqual(2, logs.Count, logs.Describe());
            var jsonl = string.Join('\n', logs.Snapshot().ConvertAll(FormatAccessJson));
            var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(2, lines.Length);
            var destinations = new HashSet<string>();
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                Assert.AreEqual("GET", doc.RootElement.GetProperty("method").GetString());
                Assert.AreEqual(200, doc.RootElement.GetProperty("status").GetInt32());
                Assert.AreEqual("all", doc.RootElement.GetProperty("route").GetString());
                Assert.AreEqual("c", doc.RootElement.GetProperty("cluster").GetString());
                destinations.Add(doc.RootElement.GetProperty("destination").GetString()!);
            }

            Assert.IsTrue(destinations.Contains("a") && destinations.Contains("b"));

            var flatExchanges = H1FlatWireRelay.Exchanges;
            proxy.RequestIdHeader = "X-Request-Id";
            Assert.IsTrue(proxy.NeedsHttpInterception(endpoint));
            await using (var stream = await Connect(endpoint.Port))
            {
                await stream.WriteAsync("GET /session HTTP/1.1\r\nHost: app.test\r\nConnection: keep-alive\r\n\r\nGET /again HTTP/1.1\r\nHost: app.test\r\nConnection: close\r\n\r\n"u8.ToArray());
                var firstSession = await ReadHttpResponse(stream);
                var secondSession = await ReadHttpResponse(stream);
                Assert.AreEqual(200, firstSession.Status);
                Assert.AreEqual(200, secondSession.Status);
            }

            Assert.AreEqual(flatExchanges, H1FlatWireRelay.Exchanges);
            var sessionLogged = DateTime.UtcNow.AddSeconds(2);
            while (logs.Count < 4 && DateTime.UtcNow < sessionLogged)
                await Task.Delay(20);
            var snapshot = logs.Snapshot();
            Assert.AreEqual(4, snapshot.Count, logs.Describe());
            Assert.AreEqual("/session", snapshot[2].Target);
            Assert.AreEqual("/again", snapshot[3].Target);
            Assert.IsFalse(string.IsNullOrEmpty(snapshot[2].RequestId));
            Assert.AreNotEqual(snapshot[2].RequestId, snapshot[3].RequestId);
            Assert.IsTrue(snapshot[2].DestinationId is "a" or "b");
            using (var sessionJson = JsonDocument.Parse(FormatAccessJson(snapshot[2])))
            {
                Assert.AreEqual(snapshot[2].RequestId, sessionJson.RootElement.GetProperty("requestId").GetString());
                Assert.AreEqual(JsonValueKind.Null, sessionJson.RootElement.GetProperty("error").ValueKind);
            }

            var beforeHook = logs.Count;
            proxy.AfterResponse += (_, _) => Task.CompletedTask;
            var hooked = await RoundTrip(endpoint.Port, "GET /hook HTTP/1.1\r\nHost: app.test\r\n\r\n");
            Assert.AreEqual(200, hooked.Status);
            var hookLogged = DateTime.UtcNow.AddSeconds(2);
            while (logs.Count < beforeHook + 1 && DateTime.UtcNow < hookLogged)
                await Task.Delay(20);
            var afterHook = logs.Snapshot();
            Assert.AreEqual(beforeHook + 1, afterHook.Count, logs.Describe());
            Assert.AreEqual("/hook", afterHook[^1].Target);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    public void FlatEligibility_RejectsConnectOnTransparent_AndSessionLogSurvivesClosedClient()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        Assert.IsFalse(H1FlatWireRelay.IsConnectionEligible(proxy, endpoint, new ConnectRequest(default), null));

        var logs = new LockedLog();
        proxy.LiteAccessLogSink = logs;
        using var session = Support.TestSessions.Create(proxy);
        session.ResetForKeepAlive(null, null);
        session.HttpClient.Request.Method = "GET";
        session.HttpClient.Request.RequestUriString = "/x";
        session.HttpClient.Request.HttpVersion = new Version(1, 0);
        session.HttpClient.Response.StatusCode = 204;
        session.MatchedRoute = new RouteConfig
        {
            Id = "all",
            ClusterId = "c",
            Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
        };
        session.UpstreamDestinationId = "d1";
        proxy.RecordSessionAccessLog(session);
        Assert.AreEqual(1, logs.Count);
        Assert.AreEqual("HTTP/1.0", logs.Snapshot()[0].Protocol);
        Assert.AreEqual("all", logs.Snapshot()[0].RouteId);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var closed = new TcpClientConnection(proxy, socket);
        socket.Dispose();
        using var cts = new CancellationTokenSource();
        var stream = new HttpClientStream(proxy, closed, Stream.Null, proxy.BufferPool, cts.Token);
        using var dropped = new SessionEventArgs(proxy, endpoint, stream, null, cts);
        dropped.HttpClient.Request.Method = "GET";
        dropped.HttpClient.Request.RequestUriString = "/closed";
        dropped.HttpClient.Response.StatusCode = 204;
        proxy.RecordSessionAccessLog(dropped);
        Assert.AreEqual(2, logs.Count);
        Assert.IsNull(logs.Snapshot()[1].ClientIp);
        closed.Dispose();
    }

    private sealed class LockedLog : ILiteAccessLogSink
    {
        private readonly List<LiteAccessLogRecord> _records = new();

        public int Count
        {
            get { lock (_records) return _records.Count; }
        }

        public void Record(in LiteAccessLogRecord record)
        {
            lock (_records) _records.Add(record);
        }

        public List<LiteAccessLogRecord> Snapshot()
        {
            lock (_records) return new List<LiteAccessLogRecord>(_records);
        }

        public string Describe()
        {
            var copy = Snapshot();
            return string.Join(" | ", copy.ConvertAll(static r => r.Method + " " + r.Target + " " + r.StatusCode + " " + r.DestinationId));
        }
    }

    private static bool HasAfterResponseSubscriber(ProxyServer proxy)
    {
        var field = typeof(ProxyServer).GetField(
            "AfterResponse",
            BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(proxy) is not null;
    }

    private static string FormatAccessJson(LiteAccessLogRecord record)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("method", record.Method);
            json.WriteString("url", record.Target);
            json.WriteNumber("status", record.StatusCode);
            json.WriteString("route", record.RouteId);
            json.WriteString("cluster", record.ClusterId);
            json.WriteString("destination", record.DestinationId);
            if (record.Error is null)
                json.WriteNull("error");
            else
                json.WriteString("error", record.Error);
            if (record.RequestId is null)
                json.WriteNull("requestId");
            else
                json.WriteString("requestId", record.RequestId);
            if (record.TraceId is null)
                json.WriteNull("traceId");
            else
                json.WriteString("traceId", record.TraceId);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HeaderOnlyCallbacks_SpliceOntoTheSessionPath()
    {
        await using var origin = await Origin.Start();
        using var started = StartExplicit();
        started.Server.BeforeRequest += (_, args) =>
        {
            args.HttpClient.Request.Headers.SetOrAddHeaderValue("X-Edit", "1");
            return Task.CompletedTask;
        };
        started.Server.BeforeResponse += (_, args) =>
        {
            args.HttpClient.Response.Headers.SetOrAddHeaderValue("X-Resp", "1");
            return Task.CompletedTask;
        };

        var raw = $"GET http://127.0.0.1:{origin.Port}/edited HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\n\r\n";
        await using var stream = await Connect(started.Port);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(raw));
        var buffered = new MemoryStream();
        var scratch = new byte[1024];
        var read = await stream.ReadAsync(scratch);
        buffered.Write(scratch, 0, read);
        var text = Encoding.ASCII.GetString(buffered.GetBuffer(), 0, (int)buffered.Length);
        StringAssert.Contains(origin.LastRequestText, "X-Edit: 1");
        StringAssert.Contains(text, "X-Resp: 1");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TerminateLite_LogsAndAppliesForwardedHeadersWhenFlatIsBlocked()
    {
        await using var origin = await Origin.Start();
        using var started = StartTransparent(origin.Port);
        started.Server.ResponseHeaderContributor = static _ => { };
        started.Server.ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Set };
        var logs = new List<LiteAccessLogRecord>();
        started.Server.LiteAccessLogSink = new CollectingSink(logs);

        var response = await RoundTrip(started.Port, "GET /ping HTTP/1.1\r\nHost: app.test\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        StringAssert.Contains(origin.LastRequestText, "X-Forwarded-For: 127.0.0.1");
        var logged = DateTime.UtcNow.AddSeconds(2);
        while (logs.Count == 0 && DateTime.UtcNow < logged)
            await Task.Delay(20);
        Assert.IsTrue(logs.Count >= 1);
        Assert.AreEqual("GET", logs[0].Method);
        Assert.AreEqual(200, logs[0].StatusCode);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlatCluster_AllUnhealthy_Returns503()
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = 9 },
                    new DestinationConfig { Id = "b", Address = "127.0.0.1", Port = 9 },
                ],
            },
        ]);
        manager.SetDestinationState("a", DestinationState.Unhealthy);
        manager.SetDestinationState("b", DestinationState.Maintenance);
        using var started = StartTransparent(9);
        started.Server.ReverseProxy = new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
        {
            Routes =
            [
                new RouteConfig
                {
                    Id = "all",
                    ClusterId = "c",
                    Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                },
            ],
            ClusterManager = manager,
            LoadBalancer = new LoadBalancer(),
        };

        var response = await RoundTrip(started.Port, "GET /ping HTTP/1.1\r\nHost: app.test\r\n\r\n");
        Assert.AreEqual(503, response.Status);
    }

    private sealed class CollectingSink : ILiteAccessLogSink
    {
        private readonly List<LiteAccessLogRecord> _records;

        public CollectingSink(List<LiteAccessLogRecord> records) => _records = records;

        public void Record(in LiteAccessLogRecord record) => _records.Add(record);
    }

    private static void AssertFallback(string raw) =>
        Assert.AreEqual(H1FlatHeadKind.Fallback, Scan(raw).Kind, raw);

    private static byte[] BuildPost(string path, byte[] body)
    {
        var head = Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: h\r\nContent-Length: {body.Length}\r\n\r\n");
        var raw = new byte[head.Length + body.Length];
        head.CopyTo(raw, 0);
        body.CopyTo(raw, head.Length);
        return raw;
    }

    [TestMethod]
    [Timeout(30_000)]
    public void OriginDialFault_ClassifiesTransportTlsAndRetryable()
    {
        Assert.IsTrue(H1FlatWireRelay.IsOriginDialFault(new IOException("Could not establish connection")));
        Assert.IsTrue(H1FlatWireRelay.IsOriginDialFault(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.IsTrue(H1FlatWireRelay.IsOriginDialFault(new AuthenticationException("handshake failed")));
        Assert.IsTrue(H1FlatWireRelay.IsOriginDialFault(new RetryableServerConnectionException("stale")));
        Assert.IsFalse(H1FlatWireRelay.IsOriginDialFault(new InvalidOperationException("not a dial")));
        Assert.IsFalse(H1FlatWireRelay.IsOriginDialFault(new OperationCanceledException()));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ExplicitAndTransparent_OriginRefusedOrUnknownHost_Returns502WithExplanation()
    {
        var refused = RefusedPort();
        using (var explicitProxy = StartExplicit())
        {
            var refusedResponse = await RoundTrip(
                explicitProxy.Port,
                $"GET http://127.0.0.1:{refused}/ HTTP/1.1\r\nHost: 127.0.0.1:{refused}\r\n\r\n");
            Assert.AreEqual(502, refusedResponse.Status);
            var refusedBody = Encoding.ASCII.GetString(refusedResponse.Body);
            Assert.IsFalse(string.IsNullOrWhiteSpace(refusedBody));
            StringAssert.Contains(refusedBody, "Bad Gateway");

            var dnsResponse = await RoundTrip(
                explicitProxy.Port,
                "GET http://no-such-host.invalid/ HTTP/1.1\r\nHost: no-such-host.invalid\r\n\r\n");
            Assert.AreEqual(502, dnsResponse.Status);
            Assert.IsFalse(string.IsNullOrWhiteSpace(Encoding.ASCII.GetString(dnsResponse.Body)));
        }

        using var transparent = StartTransparent(refused);
        var forwarded = await RoundTrip(transparent.Port, "GET / HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.AreEqual(502, forwarded.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(Encoding.ASCII.GetString(forwarded.Body)));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_WebSocketUpgrade_RelaysThe101AndBothDirectionsRaw()
    {
        // The origin answers the handshake and then echoes every frame it receives, which is what a
        // raw 101 tunnel has to carry without the session path ever materialising.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? seenRequest = null;
        bool originSawEof = false;
        Task originTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var stream = accepted.GetStream();
                var pending = new MemoryStream();
                var scratch = new byte[4096];
                byte[]? head = await ReadHeadersAsync(stream, pending, scratch);
                if (head is null)
                    return;

                seenRequest = Encoding.ASCII.GetString(head);
                const string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                                        "Upgrade: websocket\r\nConnection: Upgrade\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));

                byte[] frameScratch = new byte[4096];
                while (true)
                {
                    int read = await stream.ReadAsync(frameScratch);
                    if (read == 0)
                    {
                        // A real EOF on the origin's send side, which is what a half-close delivers.
                        // A pump that is merely cancelled never sets this.
                        originSawEof = true;
                        break;
                    }

                    await stream.WriteAsync(frameScratch.AsMemory(0, read));
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        });

        try
        {
            using var proxy = StartTransparent(port);
            await using var client = await Connect(proxy.Port);
            byte[] request = Encoding.ASCII.GetBytes(
                "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\n" +
                "Connection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
            await client.WriteAsync(request);

            var pending = new MemoryStream();
            var headScratch = new byte[4096];
            byte[]? responseHead = await ReadHeadersAsync(client, pending, headScratch);
            Assert.IsNotNull(responseHead, "The proxy closed before answering the upgrade.");
            StringAssert.StartsWith(Encoding.ASCII.GetString(responseHead), "HTTP/1.1 101");

            Assert.IsNotNull(seenRequest, "The origin never saw the handshake.");
            StringAssert.Contains(seenRequest, "Upgrade: websocket");

            // A frame written by the client must reach the origin and come back unmodified.
            byte[] frame = { 0x81, 0x03, (byte)'a', (byte)'b', (byte)'c' };
            await client.WriteAsync(frame);
            byte[] echoed = new byte[frame.Length];
            int filled = 0;
            while (filled < echoed.Length)
            {
                int read = await pending.ReadAsync(echoed.AsMemory(filled));
                if (read == 0)
                {
                    read = await client.ReadAsync(echoed.AsMemory(filled));
                    if (read == 0)
                        break;
                }

                filled += read;
            }

            CollectionAssert.AreEqual(frame, echoed);
        }
        finally
        {
            listener.Stop();

            // Waiting on the origin is the point of the test: it must end because it read EOF, not
            // because a pump was cancelled. The bounded wait turns a tunnel that never signals the
            // close into a failure instead of a hang.
            await originTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(originSawEof,
                "The origin never observed EOF: the 101 tunnel dropped the connection without half-closing it.");
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_WebSocketUpgrade_OriginEndsFirstStillHalfClosesOrigin()
    {
        // The origin answers the handshake, sends one frame, then half-closes its write side while
        // keeping its read side open. That makes originToClient complete first, which is the branch
        // where a single-peer half-close used to half-close only the client and leave the origin
        // waiting for a FIN that never came.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        bool originSawEof = false;
        Task originTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var stream = accepted.GetStream();
                var pending = new MemoryStream();
                var scratch = new byte[4096];
                byte[]? head = await ReadHeadersAsync(stream, pending, scratch);
                if (head is null)
                    return;

                const string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                                        "Upgrade: websocket\r\nConnection: Upgrade\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));

                byte[] frame = { 0x81, 0x03, (byte)'a', (byte)'b', (byte)'c' };
                await stream.WriteAsync(frame);

                // Half-close only the origin's write side: originToClient ends first while the origin
                // stays open to observe the FIN the proxy must deliver on its read side.
                accepted.Client.Shutdown(SocketShutdown.Send);

                byte[] tail = new byte[64];
                int read = await stream.ReadAsync(tail);
                if (read == 0)
                    originSawEof = true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        });

        try
        {
            using var proxy = StartTransparent(port);
            await using var client = await Connect(proxy.Port);
            byte[] request = Encoding.ASCII.GetBytes(
                "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\n" +
                "Connection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
            await client.WriteAsync(request);

            var pending = new MemoryStream();
            var headScratch = new byte[4096];
            byte[]? responseHead = await ReadHeadersAsync(client, pending, headScratch);
            Assert.IsNotNull(responseHead, "The proxy closed before answering the upgrade.");
            StringAssert.StartsWith(Encoding.ASCII.GetString(responseHead), "HTTP/1.1 101");

            // Keep the client open: the origin's half-close must be what ends originToClient, not a
            // client FIN that would let clientToOrigin win the race instead. The bounded wait is
            // shorter than the relay's 5s drain timeout so a single-peer half-close cannot pass by
            // waiting for the origin connection to be disposed later.
            await originTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsTrue(originSawEof,
                "The origin never observed EOF: the 101 tunnel half-closed only the client when the origin ended first.");
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Transparent_WebSocketUpgrade_KeepsTheOriginsFirstFramePastThe101Head()
    {
        // An origin may answer the handshake and start talking in the same segment. Those bytes are
        // already buffered when the relay switches to the raw copy, so a relay that consumed only the
        // head would drop the first frame of every tunnel that starts eagerly.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        byte[] frame = { 0x81, 0x03, (byte)'a', (byte)'b', (byte)'c' };
        Task originTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var stream = accepted.GetStream();
                var pending = new MemoryStream();
                var scratch = new byte[4096];
                byte[]? head = await ReadHeadersAsync(stream, pending, scratch);
                if (head is null)
                    return;

                const string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                                        "Upgrade: websocket\r\nConnection: Upgrade\r\n\r\n";
                byte[] headBytes = Encoding.ASCII.GetBytes(response);
                byte[] greeting = new byte[headBytes.Length + frame.Length];
                headBytes.CopyTo(greeting, 0);
                frame.CopyTo(greeting, headBytes.Length);

                // One write, so the frame is queued behind the head rather than after it.
                await stream.WriteAsync(greeting);

                // Hold the tunnel open long enough for the client to read the frame, then end. The read is bounded
                // rather than waiting for the client to close: teardown reaching the origin depends on the proxy
                // propagating a close it does not owe this test, and an unbounded wait turned a passing frame
                // assertion into a TimeoutException in the finally block.
                var tail = new byte[64];
                using var hold = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    _ = await stream.ReadAsync(tail, hold.Token);
                }
                catch (OperationCanceledException)
                {
                    // The client kept the tunnel open; the frame was already delivered, so end here.
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        });

        try
        {
            using var proxy = StartTransparent(port);
            await using var client = await Connect(proxy.Port);
            await client.WriteAsync(Encoding.ASCII.GetBytes(
                "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\n" +
                "Connection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"));

            var pending = new MemoryStream();
            var headScratch = new byte[4096];
            byte[]? responseHead = await ReadHeadersAsync(client, pending, headScratch);
            Assert.IsNotNull(responseHead, "The proxy closed before answering the upgrade.");
            StringAssert.StartsWith(Encoding.ASCII.GetString(responseHead), "HTTP/1.1 101");

            byte[] received = new byte[frame.Length];
            int filled = 0;
            while (filled < received.Length)
            {
                int read = await pending.ReadAsync(received.AsMemory(filled));
                if (read == 0)
                {
                    read = await client.ReadAsync(received.AsMemory(filled));
                    if (read == 0)
                        break;
                }

                filled += read;
            }

            CollectionAssert.AreEqual(frame, received,
                "The frame the origin sent behind the 101 head must reach the client.");
        }
        finally
        {
            listener.Stop();
            await originTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<byte[]?> ReadHeadersAsync(NetworkStream stream, MemoryStream pending, byte[] scratch)
    {
        while (true)
        {
            int end = IndexOf(pending.GetBuffer(), (int)pending.Length, "\r\n\r\n"u8);
            if (end >= 0)
            {
                int headLength = end + 4;
                byte[] head = pending.GetBuffer().AsSpan(0, headLength).ToArray();
                var rest = pending.GetBuffer().AsSpan(headLength, (int)pending.Length - headLength).ToArray();
                pending.SetLength(0);
                pending.Write(rest);
                pending.Position = 0;
                return head;
            }

            int read = await stream.ReadAsync(scratch);
            if (read == 0)
                return null;
            pending.Write(scratch, 0, read);
        }
    }

    private static int RefusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static StartedProxy StartTransparent(int originPort, bool intercept = false)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        if (intercept)
            proxy.BeforeRequest += static (_, _) => Task.CompletedTask;
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return new StartedProxy(proxy, endpoint.Port);
    }

    private static StartedProxy StartExplicit()
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return new StartedProxy(proxy, endpoint.Port);
    }

    private static async Task<NetworkStream> Connect(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        return client.GetStream();
    }

    private static async Task<HttpResult> RoundTrip(int port, string raw) =>
        await RoundTrip(port, Encoding.ASCII.GetBytes(raw));

    private static async Task<HttpResult> RoundTrip(int port, byte[] raw)
    {
        await using var stream = await Connect(port);
        await stream.WriteAsync(raw);
        return await ReadHttpResponse(stream);
    }

    private static async Task<HttpResult> ReadHttpResponse(Stream stream, bool readBody = true)
    {
        var buffer = new MemoryStream();
        var scratch = new byte[8192];
        var headEnd = -1;
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
                break;
            buffer.Write(scratch, 0, read);
            headEnd = IndexOf(buffer.GetBuffer(), (int)buffer.Length, "\r\n\r\n"u8);
        }

        if (headEnd < 0)
            return new HttpResult(0, Array.Empty<byte>());

        var headBytes = buffer.GetBuffer().AsSpan(0, headEnd);
        var head = Encoding.ASCII.GetString(headBytes);
        var status = ParseStatus(head);
        if (!readBody)
            return new HttpResult(status, Array.Empty<byte>());

        var bodyStart = headEnd + 4;
        var already = (int)buffer.Length - bodyStart;
        if (head.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
        {
            var raw = new MemoryStream();
            if (already > 0)
            {
                raw.Write(buffer.GetBuffer(), bodyStart, already);
                raw.Position = 0;
            }
            return new HttpResult(status, await ReadChunked(stream, raw));
        }

        if (TryContentLength(head, out var length))
        {
            var body = new byte[length];
            var copied = Math.Min(already, length);
            if (copied > 0)
                Buffer.BlockCopy(buffer.GetBuffer(), bodyStart, body, 0, copied);
            if (copied < length)
                await ReadExact(stream, body.AsMemory(copied));
            return new HttpResult(status, body);
        }

        if (already > 0)
        {
            var rest = new MemoryStream();
            rest.Write(buffer.GetBuffer(), bodyStart, already);
            await CopyRest(stream, rest);
            return new HttpResult(status, rest.ToArray());
        }

        var untilClose = new MemoryStream();
        await CopyRest(stream, untilClose);
        return new HttpResult(status, untilClose.ToArray());
    }

    private static async Task<byte[]> ReadChunked(Stream stream, MemoryStream raw)
    {
        var decoded = new MemoryStream();
        while (true)
        {
            var line = await ReadChunkLine(stream, raw);
            var semi = line.IndexOf(';');
            var sizeText = (semi < 0 ? line : line[..semi]).Trim();
            var size = Convert.ToInt32(sizeText, 16);
            if (size == 0)
            {
                while ((await ReadChunkLine(stream, raw)).Length > 0)
                {
                }

                return decoded.ToArray();
            }

            var chunk = new byte[size];
            await ReadFrom(stream, raw, chunk);
            decoded.Write(chunk);
            await ReadFrom(stream, raw, new byte[2]);
        }
    }

    private static async Task<string> ReadChunkLine(Stream stream, MemoryStream raw)
    {
        var line = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            await ReadFrom(stream, raw, one);
            if (one[0] == (byte)'\n')
                break;
            if (one[0] != (byte)'\r')
                line.WriteByte(one[0]);
        }

        return Encoding.ASCII.GetString(line.ToArray());
    }

    private static async Task ReadFrom(Stream stream, MemoryStream buffered, byte[] destination)
    {
        var filled = 0;
        if (buffered.Position < buffered.Length)
        {
            var take = (int)Math.Min(destination.Length, buffered.Length - buffered.Position);
            buffered.Read(destination, 0, take);
            filled = take;
        }

        while (filled < destination.Length)
        {
            var read = await stream.ReadAsync(destination.AsMemory(filled));
            if (read == 0)
                throw new IOException("response ended early");
            filled += read;
        }
    }

    private static async Task CopyRest(Stream stream, MemoryStream destination)
    {
        var scratch = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
                return;
            destination.Write(scratch, 0, read);
        }
    }

    private static async Task<int> ReadExact(Stream stream, Memory<byte> destination)
    {
        var filled = 0;
        while (filled < destination.Length)
        {
            var read = await stream.ReadAsync(destination[filled..]);
            if (read == 0)
                break;
            filled += read;
        }

        return filled;
    }

    private static int ParseStatus(string head)
    {
        var space = head.IndexOf(' ');
        if (space < 0 || space + 4 > head.Length)
            return 0;
        return int.Parse(head.Substring(space + 1, 3));
    }

    private static bool TryContentLength(string head, out int length)
    {
        length = 0;
        const string name = "Content-Length:";
        var index = head.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return false;
        var end = head.IndexOf('\r', index);
        if (end < 0)
            end = head.Length;
        var value = head.Substring(index + name.Length, end - index - name.Length).Trim();
        return int.TryParse(value, out length);
    }

    private static int IndexOf(byte[] buffer, int length, ReadOnlySpan<byte> pattern)
    {
        var span = buffer.AsSpan(0, length);
        return span.IndexOf(pattern);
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

    private readonly record struct HttpResult(int Status, byte[] Body);

    private sealed class StartedProxy : IDisposable
    {
        public StartedProxy(ProxyServer server, int port)
        {
            Server = server;
            Port = port;
        }

        public ProxyServer Server { get; }
        public int Port { get; }

        public void Dispose()
        {
            Server.Stop();
            Server.Dispose();
        }
    }

    private sealed class EarlyBodyOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private EarlyBodyOrigin()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }
        public int BodyLength { get; private set; }
        public byte First { get; private set; }
        public byte Last { get; private set; }

        public static Task<EarlyBodyOrigin> Start() => Task.FromResult(new EarlyBodyOrigin());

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
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var pending = new MemoryStream();
                var scratch = new byte[8192];
                while (!_stop.IsCancellationRequested)
                {
                    var request = await ReadHeadersAsync(stream, pending, scratch);
                    if (request == null)
                        return;
                    var text = Encoding.ASCII.GetString(request);
                    var headEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headEnd < 0)
                        return;
                    var head = text[..headEnd];
                    var path = head.Split(' ', 3)[1];
                    if (path == "/next")
                    {
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nnext"u8.ToArray());
                        return;
                    }

                    var prelude = request.Length - (headEnd + 4);
                    if (head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
                        await ReadChunkedAsync(stream, pending, scratch, prelude);
                    else
                    {
                        var length = HeaderInt(head, "Content-Length:");
                        await ReadFixedAsync(stream, pending, scratch, prelude, length);
                    }

                    if (path != "/early")
                        return;
                }
            }
        }

        private async Task ReadFixedAsync(NetworkStream stream, MemoryStream pending, byte[] scratch, int already, int length)
        {
            var prefix = Math.Min(already, length);
            if (prefix > 0)
            {
                NoteBytes(pending.GetBuffer().AsSpan(0, prefix));
                Drop(pending, prefix);
            }
            var got = prefix;
            var replied = got >= 8192;
            if (replied)
                await WritePongAsync(stream);
            while (got < length)
            {
                var n = await stream.ReadAsync(scratch.AsMemory(0, Math.Min(scratch.Length, length - got)));
                if (n == 0)
                    return;
                NoteBytes(scratch.AsSpan(0, n));
                got += n;
                if (!replied && got >= 8192)
                {
                    replied = true;
                    await WritePongAsync(stream);
                }
            }
        }

        private async Task ReadChunkedAsync(NetworkStream stream, MemoryStream pending, byte[] scratch, int already)
        {
            var window = new MemoryStream();
            if (already > 0)
            {
                window.Write(pending.GetBuffer(), (int)pending.Length - already, already);
                pending.SetLength(Math.Max(0, pending.Length - already));
            }
            var payload = 0;
            var replied = false;
            while (true)
            {
                var size = await ChunkSizeAsync(stream, window, scratch);
                if (size < 0)
                    return;
                if (size == 0)
                {
                    await ConsumeAsync(stream, window, scratch, 2);
                    // A read that finishes the last chunk can also contain the next request.
                    if (window.Length > 0)
                        pending.Write(window.GetBuffer(), 0, (int)window.Length);
                    return;
                }

                var data = await TakeAsync(stream, window, scratch, size);
                if (data == null)
                    return;
                NoteBytes(data);
                payload += data.Length;
                if (!replied && payload >= 8192)
                {
                    replied = true;
                    await WritePongAsync(stream);
                }

                if (await ConsumeAsync(stream, window, scratch, 2) < 2)
                    return;
            }
        }

        private void NoteBytes(ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                if (BodyLength == 0)
                    First = b;
                Last = b;
                BodyLength++;
            }
        }

        private static async Task WritePongAsync(NetworkStream stream)
        {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\npong"u8.ToArray());
            await stream.FlushAsync();
        }

        private static int HeaderInt(string head, string name)
        {
            var at = head.IndexOf(name, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                return 0;
            var start = at + name.Length;
            var end = head.IndexOf('\r', start);
            if (end < 0)
                end = head.IndexOf('\n', start);
            if (end < 0)
                end = head.Length;
            return int.Parse(head.AsSpan(start, end - start).Trim());
        }

        private static async Task<byte[]?> ReadHeadersAsync(NetworkStream stream, MemoryStream pending, byte[] scratch)
        {
            while (IndexOf(pending, "\r\n\r\n"u8) < 0)
            {
                var n = await stream.ReadAsync(scratch);
                if (n == 0)
                    return pending.Length == 0 ? null : pending.ToArray();
                pending.Write(scratch, 0, n);
                if (pending.Length > 1024 * 1024)
                    break;
            }

            var end = IndexOf(pending, "\r\n\r\n"u8);
            if (end < 0)
                return null;
            var request = pending.ToArray();
            var rest = request.Length - (end + 4);
            pending.SetLength(0);
            if (rest > 0)
                pending.Write(request, end + 4, rest);
            return request;
        }

        private static async Task<int> ChunkSizeAsync(NetworkStream stream, MemoryStream window, byte[] scratch)
        {
            while (true)
            {
                var line = IndexOf(window, "\r\n"u8);
                if (line >= 0)
                {
                    var text = Encoding.ASCII.GetString(window.GetBuffer(), 0, line);
                    var semi = text.IndexOf(';');
                    if (semi >= 0)
                        text = text[..semi];
                    var size = Convert.ToInt32(text.Trim(), 16);
                    Drop(window, line + 2);
                    return size;
                }

                var n = await stream.ReadAsync(scratch);
                if (n == 0)
                    return -1;
                window.Write(scratch, 0, n);
            }
        }

        private static async Task<byte[]?> TakeAsync(NetworkStream stream, MemoryStream window, byte[] scratch, int count)
        {
            while (window.Length < count)
            {
                var n = await stream.ReadAsync(scratch);
                if (n == 0)
                    return null;
                window.Write(scratch, 0, n);
            }

            var data = window.GetBuffer().AsSpan(0, count).ToArray();
            Drop(window, count);
            return data;
        }

        private static async Task<int> ConsumeAsync(NetworkStream stream, MemoryStream window, byte[] scratch, int count)
        {
            while (window.Length < count)
            {
                var n = await stream.ReadAsync(scratch);
                if (n == 0)
                    return (int)window.Length;
                window.Write(scratch, 0, n);
            }

            Drop(window, count);
            return count;
        }

        private static void Drop(MemoryStream window, int count)
        {
            var rest = (int)window.Length - count;
            if (rest > 0)
                Buffer.BlockCopy(window.GetBuffer(), count, window.GetBuffer(), 0, rest);
            window.SetLength(rest);
        }

        private static int IndexOf(MemoryStream data, ReadOnlySpan<byte> needle)
        {
            var buffer = data.GetBuffer().AsSpan(0, (int)data.Length);
            return buffer.IndexOf(needle);
        }
    }

    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource stop = new();
        private readonly X509Certificate2? certificate;
        private Task? accept;
        private TcpClient? idle;

        private Origin(TcpListener listener, X509Certificate2? certificate)
        {
            this.listener = listener;
            this.certificate = certificate;
        }

        public int Port { get; private init; }
        public string LastRequestText { get; private set; } = string.Empty;
        public List<string> Bodies { get; } = new();
        public int GetCount { get; private set; }
        public int PostCount { get; private set; }

        public static async Task<Origin> Start(X509Certificate2? certificate = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var origin = new Origin(listener, certificate)
            {
                Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            };
            origin.accept = origin.AcceptLoop();
            await Task.Yield();
            return origin;
        }

        public async Task CloseIdleAsync()
        {
            var client = idle;
            idle = null;
            if (client == null)
                return;
            client.Close();
            await Task.Delay(30);
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try
            {
                if (accept != null)
                    await accept;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            idle?.Close();
            certificate?.Dispose();
            stop.Dispose();
        }

        private async Task AcceptLoop()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => Handle(client));
            }
        }

        private async Task Handle(TcpClient client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (certificate != null)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(certificate);
                    stream = ssl;
                }

                while (client.Connected)
                {
                    var request = await ReadRawRequest(stream);
                    if (request.Length == 0)
                        break;
                    var text = Encoding.ASCII.GetString(request.ToArray());
                    LastRequestText = text;
                    if (text.StartsWith("GET ", StringComparison.Ordinal))
                        GetCount++;
                    if (text.StartsWith("POST ", StringComparison.Ordinal) || text.StartsWith("PUT ", StringComparison.Ordinal))
                    {
                        PostCount++;
                        var bodyStart = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (bodyStart >= 0)
                            Bodies.Add(text[(bodyStart + 4)..]);
                    }

                    if (text.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        var switching = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(switching));
                        await stream.WriteAsync("pong"u8.ToArray());
                        await stream.FlushAsync();
                        idle = client;
                        return;
                    }

                    var path = PathOf(text);
                    if (path == "/interim")
                    {
                        await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                        await stream.FlushAsync();
                        idle = client;
                        continue;
                    }

                    if (path == "/switch")
                    {
                        await stream.WriteAsync("HTTP/1.1 101 Switching Protocols\r\n\r\n"u8.ToArray());
                        await stream.WriteAsync("pong"u8.ToArray());
                        await stream.FlushAsync();
                        client.Close();
                        return;
                    }

                    if (path == "/chext")
                    {
                        var extended = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5;ext=1\r\nhello\r\n0\r\nX-Trail: 1\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(extended));
                        await stream.FlushAsync();
                        idle = client;
                        continue;
                    }

                    var response = path switch
                    {
                        "/204" => "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n",
                        "/304" => "HTTP/1.1 304 Not Modified\r\nContent-Length: 0\r\n\r\n",
                        "/chunked" => "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n6\r\nhello-\r\n5\r\nchunk\r\n0\r\n\r\n",
                        "/large" => null,
                        "/eof" => null,
                        _ => null,
                    };
                    if (path == "/large")
                    {
                        var body = new byte[70 * 1024];
                        body.AsSpan().Fill((byte)'Z');
                        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n");
                        await stream.WriteAsync(head);
                        await stream.WriteAsync(body);
                    }
                    else if (path == "/chunkbig")
                    {
                        var payload = new byte[10000];
                        payload.AsSpan().Fill((byte)'B');
                        var framed = new byte[6 + payload.Length + 7];
                        Encoding.ASCII.GetBytes("2710\r\n").CopyTo(framed, 0);
                        payload.CopyTo(framed, 6);
                        Encoding.ASCII.GetBytes("\r\n0\r\n\r\n").CopyTo(framed, 6 + payload.Length);
                        var head = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray();
                        var both = new byte[head.Length + framed.Length];
                        head.CopyTo(both, 0);
                        framed.CopyTo(both, head.Length);
                        await stream.WriteAsync(both);
                    }
                    else if (path == "/eof")
                    {
                        var eof = Encoding.ASCII.GetBytes("HTTP/1.0 200 OK\r\n\r\nuntil-close");
                        await stream.WriteAsync(eof);
                        client.Close();
                        return;
                    }
                    else if (response != null)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    }
                    else
                    {
                        var body = BodyOf(text);
                        var echoed = path is "/get" or "/head" or "/post" or "/put" or "/exact" or "/bigger" or "/once"
                            ? body
                            : Encoding.ASCII.GetBytes(path.Trim('/'));
                        if (path == "/head")
                            echoed = Array.Empty<byte>();
                        var head = $"HTTP/1.1 200 OK\r\nContent-Length: {echoed.Length}\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                        if (echoed.Length > 0)
                            await stream.WriteAsync(echoed);
                    }

                    await stream.FlushAsync();
                    idle = client;
                    if (text.Contains("Connection: close", StringComparison.OrdinalIgnoreCase)
                        || text.StartsWith("GET /old HTTP/1.0\r\n", StringComparison.Ordinal)
                        && !text.Contains("keep-alive", StringComparison.OrdinalIgnoreCase))
                    {
                        client.Close();
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        private static async Task<MemoryStream> ReadRawRequest(Stream stream)
        {
            var data = new MemoryStream();
            var scratch = new byte[8192];
            var headEnd = -1;
            while (headEnd < 0)
            {
                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                    return data;
                data.Write(scratch, 0, read);
                headEnd = IndexOf(data.GetBuffer(), (int)data.Length, "\r\n\r\n"u8);
                if (data.Length > 1024 * 1024)
                    break;
            }

            if (headEnd < 0)
                return data;
            var head = Encoding.ASCII.GetString(data.GetBuffer(), 0, headEnd);
            if (head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
                && head.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                while (IndexOf(data.GetBuffer(), (int)data.Length, "\r\n0\r\n\r\n"u8) < 0)
                {
                    var read = await stream.ReadAsync(scratch);
                    if (read == 0)
                        break;
                    data.Write(scratch, 0, read);
                    if (data.Length > 1024 * 1024)
                        break;
                }

                return data;
            }

            if (!TryContentLength(head, out var length))
                return data;
            while (data.Length < headEnd + 4 + length)
            {
                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                    break;
                data.Write(scratch, 0, read);
            }

            return data;
        }

        private static string PathOf(string request)
        {
            var line = request.Split("\r\n", 2)[0];
            var parts = line.Split(' ');
            if (parts.Length < 2)
                return "/";
            var target = parts[1];
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                var slash = target.IndexOf('/', "http://".Length);
                target = slash < 0 ? "/" : target[slash..];
            }

            var query = target.IndexOf('?');
            return query < 0 ? target : target[..query];
        }

        private static byte[] BodyOf(string request)
        {
            var split = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0)
                return Array.Empty<byte>();
            return Encoding.ASCII.GetBytes(request[(split + 4)..]);
        }
    }
}
