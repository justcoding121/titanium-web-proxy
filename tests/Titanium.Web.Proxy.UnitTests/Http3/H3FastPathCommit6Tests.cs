using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.Transforms;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
public class H3FastPathCommit6Tests
{
    [TestMethod]
    public void DirectCapture_EncodesStatus_StripsMixedCaseAndForbidden_AppliesPatch_AndTrailers()
    {
        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TrySet("X-Out", "yes"));
        Assert.IsTrue(patch.TryRemove("etag"));
        Assert.IsTrue(patch.TryAppend("X-Add", "tail"));

        var capture = new H3H2QpackCapture();
        capture.Begin(patch);
        Add(capture, ":status", "200");
        Add(capture, "etag", "\"gone\"");
        Add(capture, "X-Mixed", "keep-me-not");
        Add(capture, "connection", "close");
        Add(capture, "content-type", "text/plain");
        Add(capture, "content-length", "3");
        capture.Finish();

        var headers = QpackDecoder.Decode(capture.Block);
        Assert.AreEqual("200", Value(headers, ":status"));
        Assert.AreEqual("text/plain", Value(headers, "content-type"));
        Assert.AreEqual("yes", Value(headers, "x-out"));
        Assert.AreEqual("tail", Value(headers, "x-add"));
        Assert.IsFalse(Has(headers, "etag"));
        Assert.IsFalse(Has(headers, "x-mixed"));
        Assert.IsFalse(Has(headers, "connection"));
        Assert.AreEqual(3, capture.ContentLength);

        capture.Begin(default);
        Add(capture, "grpc-status", "0");
        capture.Finish();
        Assert.IsTrue(capture.IsTrailer);
        var trailers = QpackDecoder.Decode(capture.Block!);
        Assert.AreEqual("0", Value(trailers, "grpc-status"));
        Assert.IsFalse(Has(trailers, ":status"));
    }

    [TestMethod]
    public void DirectCapture_KeepsInterimThenFinal()
    {
        var capture = new H3H2QpackCapture();
        capture.Begin(default);
        Add(capture, ":status", "103");
        Add(capture, "link", "</style.css>");
        capture.Finish();
        Assert.IsTrue(capture.IsInterim);
        Assert.AreEqual(1, capture.Interims!.Count);
        Assert.AreEqual("103", Value(QpackDecoder.Decode(capture.Interims[0]), ":status"));

        capture.Begin(default);
        Add(capture, ":status", "200");
        Add(capture, "content-length", "0");
        capture.Finish();
        Assert.IsFalse(capture.IsInterim);
        Assert.AreEqual("200", Value(QpackDecoder.Decode(capture.Block), ":status"));
        Assert.AreEqual(1, capture.Interims.Count);
    }

    [TestMethod]
    public void SmallContentLength_IncludesExact16KiB_AndRejectsTheNextByte()
    {
        Assert.IsTrue(H3SessionlessDispatch.TrySmallContentLength([("content-length", "0")], out var zero));
        Assert.AreEqual(0, zero);
        Assert.IsTrue(H3SessionlessDispatch.TrySmallContentLength([("Content-Length", "16384")], out var edge));
        Assert.AreEqual(16384, edge);
        Assert.IsFalse(H3SessionlessDispatch.TrySmallContentLength([("content-length", "16385")], out _));
        Assert.IsFalse(H3SessionlessDispatch.TrySmallContentLength([("content-length", "1"), ("content-length", "1")], out _));
        Assert.IsFalse(H3SessionlessDispatch.TrySmallContentLength([("host", "a")], out _));
        Assert.IsFalse(H3SessionlessDispatch.TrySmallContentLength([("content-length", "nope")], out _));
    }

    [TestMethod]
    public void Replay_AllowsIdempotentAfterWrite_AndBlocksPost()
    {
        Assert.IsTrue(H3SessionlessDispatch.ReplayAfterOriginWrite("POST", false));
        Assert.IsFalse(H3SessionlessDispatch.ReplayAfterOriginWrite("POST", true));
        Assert.IsFalse(H3SessionlessDispatch.ReplayAfterOriginWrite("PUT", true));
        Assert.IsTrue(H3SessionlessDispatch.ReplayAfterOriginWrite("GET", true));
        Assert.IsTrue(H3SessionlessDispatch.ReplayAfterOriginWrite("HEAD", true));
        Assert.IsTrue(H3SessionlessDispatch.ReplayAfterOriginWrite("DELETE", true));
        Assert.IsTrue(H3SessionlessDispatch.ReplayAfterOriginWrite("OPTIONS", true));
    }

    [TestMethod]
    public void ListenerScheme_FollowsCleartextFlag_NotDestinationUseHttps()
    {
        var tls = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        Assert.IsTrue(H1H2SessionlessFastPath.ListenerOriginHttps(tls));
        var clear = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false) { ForwardCleartext = true };
        Assert.IsFalse(H1H2SessionlessFastPath.ListenerOriginHttps(clear));
    }

    [TestMethod]
    public void SessionlessGate_StaysOpenWithoutRoutes_AndForFlatClusters()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H3SessionlessDispatch.AllowsSessionless(proxy, endPoint));
    }

    [TestMethod]
    public async Task FlatPrepare_SelectsADestination_AppliesConnectOverride_AndLogsH3()
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = 18001 },
                    new DestinationConfig { Id = "b", Address = "127.0.0.1", Port = 18002 },
                ],
            },
        ]);

        using var proxy = new ProxyServer(false, false, false);
        proxy.ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Append };
        proxy.ReverseProxy = new ReverseProxyOptions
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
                            Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "yes" },
                        },
                    ],
                },
            ],
            ClusterManager = manager,
            RouteMatcher = new RouteMatcher(),
            LoadBalancer = new LoadBalancer(),
            TransformEngine = new TransformEngine(),
        };

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "10.9.8.7",
            ForwardPort = 9,
            ForwardCleartext = true,
        };
        var request = new Request
        {
            Method = "GET",
            RequestUriString = "/lb",
            HttpVersion = HttpHeader.Version20,
            Host = "app.test",
        };
        var fwd = new H3H2FastForward { Request = request, ProxyEndPoint = endPoint };
        Assert.IsTrue(H3SessionlessDispatch.TryPrepare(proxy, endPoint, request, IPAddress.Parse("203.0.113.8"), fwd));
        Assert.AreEqual("127.0.0.1", fwd.FlatConnectHost);
        Assert.IsTrue(fwd.FlatConnectPort is 18001 or 18002);
        Assert.AreEqual("all", fwd.RouteId);
        Assert.AreEqual("c", fwd.ClusterId);
        Assert.IsFalse(fwd.ResponsePatch.IsEmpty);

        var sink = new ListSink();
        H3SessionlessDispatch.NoteAccess(sink, request, fwd, IPAddress.Loopback, 0, 204, null);
        Assert.AreEqual(1, sink.Records.Count);
        Assert.AreEqual("h3", sink.Records[0].Protocol);
        Assert.AreEqual(204, sink.Records[0].StatusCode);
        Assert.AreEqual("all", sink.Records[0].RouteId);
        Assert.AreEqual(fwd.DestinationId, sink.Records[0].DestinationId);
        fwd.ActiveRequest?.Dispose();
    }

    [TestMethod]
    public async Task H1Reader_AppliesStaticResponsePatch()
    {
        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TrySet("X-Out", "yes"));
        Assert.IsTrue(patch.TryRemove("X-Drop"));
        Assert.IsTrue(patch.TrySet("Content-Type", "text/html"));
        Assert.IsTrue(patch.TryAppend("X-Add", "tail"));
        Assert.IsTrue(patch.TrySet("Content-Length", "4"));
        Assert.IsTrue(patch.TryRemove("Not-There"));
        var bytes = Encoding.ASCII.GetBytes(
            "Content-Length: 0\r\nX-Drop: no\r\nContent-Type: text/plain\r\nX-Add: head\r\n\r\n");
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream(bytes),
            new DefaultBufferPool(), CancellationToken.None);
        var parsed = await H3H1QpackResponseReader.TryReadAsync(stream, 200, null, CancellationToken.None, null, patch);
        Assert.IsTrue(parsed.HasValue);
        Assert.AreEqual(4, parsed.Value.ContentLength);
        var headers = QpackDecoder.Decode(parsed.Value.QpackHeaders.AsSpan(0, parsed.Value.QpackLength));
        Assert.AreEqual("200", Value(headers, ":status"));
        Assert.AreEqual("yes", Value(headers, "x-out"));
        Assert.AreEqual("text/html", Value(headers, "content-type"));
        Assert.AreEqual("4", Value(headers, "content-length"));
        Assert.AreEqual("head", headers.First(h => h.Name.Equals("x-add", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.AreEqual("tail", headers.Last(h => h.Name.Equals("x-add", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.IsFalse(Has(headers, "x-drop"));
    }

    [TestMethod]
    public async Task H1Reader_LongLineUsesTheStringPatchPath()
    {
        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TryRemove("X-Drop"));
        Assert.IsTrue(patch.TrySet("Content-Type", "text/html"));
        Assert.IsTrue(patch.TryAppend("X-Add", "tail"));
        Assert.IsTrue(patch.TrySet("Content-Length", "12"));
        Assert.IsTrue(patch.TrySet("X-Out", "yes"));
        var pad = new string('a', 9000);
        var text =
            "X-Drop: " + pad + "\r\n" +
            "Content-Type: " + pad + "\r\n" +
            "X-Add: " + pad + "\r\n" +
            "Content-Length:" + new string(' ', 9000) + "3\r\n" +
            "Connection:" + new string(' ', 9000) + "close\r\n" +
            "Transfer-Encoding:" + new string(' ', 9000) + "chunked\r\n" +
            "Server:" + new string(' ', 9000) + "unit\r\n" +
            "\r\n";
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream(Encoding.ASCII.GetBytes(text)),
            new DefaultBufferPool(), CancellationToken.None);
        var parsed = await H3H1QpackResponseReader.TryReadAsync(stream, 200, null, CancellationToken.None, null, patch);
        Assert.IsTrue(parsed.HasValue);
        Assert.AreEqual(12, parsed.Value.ContentLength);
        Assert.IsTrue(parsed.Value.IsChunked);
        Assert.IsTrue(parsed.Value.ConnectionClose);
        var headers = QpackDecoder.Decode(parsed.Value.QpackHeaders.AsSpan(0, parsed.Value.QpackLength));
        Assert.AreEqual("text/html", Value(headers, "content-type"));
        Assert.AreEqual("yes", Value(headers, "x-out"));
        Assert.IsFalse(Has(headers, "x-drop"));
        Assert.IsFalse(Has(headers, "connection"));
        Assert.IsFalse(Has(headers, "transfer-encoding"));
        Assert.AreEqual("unit", Value(headers, "server"));
        Assert.IsTrue(headers.Any(h => h.Name.Equals("x-add", StringComparison.OrdinalIgnoreCase)
                                       && h.Value == "tail"));
    }

    [TestMethod]
    public async Task H1Reader_EofWithoutABlankLine_FinishesTheBlock()
    {
        var bytes = Encoding.ASCII.GetBytes("Content-Length: 0\r\nContent-Type: text/plain\r\n");
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream(bytes),
            new DefaultBufferPool(), CancellationToken.None);
        var parsed = await H3H1QpackResponseReader.TryReadAsync(stream, 204, null, CancellationToken.None);
        Assert.IsTrue(parsed.HasValue);
        Assert.AreEqual("text/plain", Value(QpackDecoder.Decode(parsed.Value.QpackHeaders.AsSpan(0, parsed.Value.QpackLength)), "content-type"));
    }

    [TestMethod]
    public async Task H1Reader_LongLineWithoutAColon_Throws()
    {
        var text = "NotAHeader" + new string('b', 9000) + "\r\n\r\n";
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream(Encoding.ASCII.GetBytes(text)),
            new DefaultBufferPool(), CancellationToken.None);
        await Assert.ThrowsExceptionAsync<FormatException>(() =>
            H3H1QpackResponseReader.TryReadAsync(stream, 200, null, CancellationToken.None).AsTask());
    }

    [TestMethod]
    public void QpackPatch_StripsMixedCase_AppliesSetRemoveAppend_AndReadsStatus()
    {
        var status = H3SessionlessDispatch.StatusBlock(503);
        Assert.AreEqual(503, H3SessionlessDispatch.ReadStatus(status));
        Assert.AreEqual(0, H3SessionlessDispatch.ReadStatus(QpackEncoder.Encode([("server", "x")])));
        Assert.AreEqual(0, H3SessionlessDispatch.ReadStatus(QpackEncoder.Encode([(":status", "nope")])));

        var block = QpackEncoder.Encode(
        [
            (":status", "200"),
            ("X-Mixed", "no"),
            ("connection", "close"),
            ("keep-alive", "timeout=1"),
            ("content-type", "text/plain"),
            ("etag", "old"),
            ("cache-control", "a"),
            ("x-blank", "old"),
            ("server", "unit"),
        ]);
        var empty = H3SessionlessDispatch.PatchQpack(block, default);
        Assert.AreEqual("200", Value(QpackDecoder.Decode(empty), ":status"));

        var lineOnly = default(HeaderWirePatch);
        lineOnly.MethodOverride = "HEAD";
        Assert.AreEqual("unit", Value(QpackDecoder.Decode(H3SessionlessDispatch.PatchQpack(block, lineOnly)), "server"));

        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TryRemove("etag"));
        Assert.IsTrue(patch.TrySet("Content-Type", "text/html"));
        Assert.IsTrue(patch.TryAppend("cache-control", "b"));
        Assert.IsTrue(patch.TrySet("X-Out", "yes"));
        Assert.IsTrue(patch.TryAppend("x-lower", "z"));
        Assert.IsTrue(patch.TrySet("x-blank", ""));
        Assert.IsTrue(patch.TryRemove("missing"));
        var patched = QpackDecoder.Decode(H3SessionlessDispatch.PatchQpack(block, patch));
        Assert.AreEqual("text/html", Value(patched, "content-type"));
        Assert.AreEqual("yes", Value(patched, "x-out"));
        Assert.AreEqual("z", Value(patched, "x-lower"));
        Assert.AreEqual("a", patched.First(h => h.Name == "cache-control").Value);
        Assert.AreEqual("b", patched.Last(h => h.Name == "cache-control").Value);
        Assert.AreEqual("unit", Value(patched, "server"));
        Assert.IsFalse(Has(patched, "etag"));
        Assert.IsFalse(Has(patched, "x-mixed"));
        Assert.IsFalse(Has(patched, "connection"));
        Assert.IsFalse(Has(patched, "x-blank"));
    }

    [TestMethod]
    public void DirectCapture_SetAndAppendReplaceAPresentHeader_AndRejectsABadLength()
    {
        var bad = new H3H2QpackCapture();
        bad.Begin(default);
        Add(bad, ":status", "200");
        Add(bad, "content-length", "nope");
        bad.Finish();
        Assert.AreEqual(-1, bad.ContentLength);

        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TrySet("Content-Type", "text/html"));
        Assert.IsTrue(patch.TryAppend("cache-control", "b"));
        Assert.IsTrue(patch.TrySet("content-length", "8"));
        Assert.IsTrue(patch.TrySet("x-blank", ""));
        Assert.IsTrue(patch.TryAppend("x-lower", "z"));
        Assert.IsTrue(patch.TryRemove("missing"));
        var capture = new H3H2QpackCapture();
        capture.Begin(patch);
        Add(capture, ":status", "201");
        Add(capture, "content-type", "text/plain");
        Add(capture, "cache-control", "a");
        Add(capture, "content-length", "3");
        Add(capture, "x-blank", "old");
        capture.Finish();
        var headers = QpackDecoder.Decode(capture.Block);
        Assert.AreEqual("text/html", Value(headers, "content-type"));
        Assert.AreEqual("a", headers.First(h => h.Name == "cache-control").Value);
        Assert.AreEqual("b", headers.Last(h => h.Name == "cache-control").Value);
        Assert.AreEqual("8", Value(headers, "content-length"));
        Assert.AreEqual(8, capture.ContentLength);
        Assert.AreEqual("z", Value(headers, "x-lower"));
        Assert.IsFalse(Has(headers, "x-blank"));

        var badLength = default(HeaderWirePatch);
        Assert.IsTrue(badLength.TrySet("content-length", "nope"));
        var rejected = new H3H2QpackCapture();
        rejected.Begin(badLength);
        Add(rejected, ":status", "200");
        Add(rejected, "content-length", "3");
        rejected.Finish();
        Assert.AreEqual(-1, rejected.ContentLength);

        var high = default(HeaderWirePatch);
        var weird = "abcdefghijk" + "\u0100";
        Assert.AreEqual(12, weird.Length);
        Assert.IsTrue(high.TrySet(weird, "z"));
        var compared = new H3H2QpackCapture();
        compared.Begin(high);
        Add(compared, ":status", "200");
        Add(compared, "abcdefghijkl", "v");
        compared.Finish();
        Assert.IsFalse(Has(QpackDecoder.Decode(compared.Block), weird));
        Assert.AreEqual("v", Value(QpackDecoder.Decode(compared.Block), "abcdefghijkl"));

        // An operation kind outside set/append/remove is ignored rather than emitted.
        var odd = default(HeaderWirePatch);
        Assert.IsTrue(odd.TrySet("X-Odd", "kept"));
        var boxed = (object)odd;
        var slot = typeof(HeaderWirePatch).GetField("_0", BindingFlags.Instance | BindingFlags.NonPublic);
        var op = (HeaderWireOp)slot!.GetValue(boxed)!;
        op.Kind = 0;
        slot.SetValue(boxed, op);
        odd = (HeaderWirePatch)boxed;
        var ignored = new H3H2QpackCapture();
        ignored.Begin(odd);
        Add(ignored, ":status", "200");
        ignored.Finish();
        Assert.IsFalse(Has(QpackDecoder.Decode(ignored.Block), "x-odd"));
    }

    [TestMethod]
    public async Task FlatPrepare_RewritesRequestHeaders_AndSkipsAnUnsupportedMethod()
    {
        var (proxy, endPoint) = await FlatProxyAsync(explicitEndPoint: true, transforms:
        [
            new TransformConfig
            {
                Kind = TransformKinds.HttpMethodChange,
                Parameters = new Dictionary<string, string> { ["from"] = "GET", ["to"] = "POST" },
            },
            new TransformConfig
            {
                Kind = TransformKinds.PathSet,
                Parameters = new Dictionary<string, string> { ["path"] = "/rewritten" },
            },
            new TransformConfig
            {
                Kind = TransformKinds.RequestHeaderSet,
                Parameters = new Dictionary<string, string> { ["name"] = "Host", ["value"] = "dest.example" },
            },
            new TransformConfig
            {
                Kind = TransformKinds.RequestHeaderRemove,
                Parameters = new Dictionary<string, string> { ["name"] = "X-Drop" },
            },
            new TransformConfig
            {
                Kind = TransformKinds.RequestHeaderSet,
                Parameters = new Dictionary<string, string> { ["name"] = "X-Mark", ["value"] = "flat" },
            },
            new TransformConfig
            {
                Kind = TransformKinds.RequestHeaderAppend,
                Parameters = new Dictionary<string, string> { ["name"] = "X-Add", ["value"] = "tail" },
            },
            new TransformConfig
            {
                Kind = TransformKinds.ResponseHeaderSet,
                Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "yes" },
            },
        ]);
        using (proxy)
        {
            var request = new Request
            {
                Method = "GET",
                RequestUriString = "/lb",
                HttpVersion = HttpHeader.Version20,
                Host = "app.test",
            };
            request.Headers.AddHeader("Connection", "close");
            request.Headers.AddHeader("Keep-Alive", "timeout=1");
            request.Headers.AddHeader("Proxy-Connection", "keep-alive");
            request.Headers.AddHeader("Transfer-Encoding", "chunked");
            request.Headers.AddHeader("Upgrade", "websocket");
            request.Headers.AddHeader("X-Drop", "gone");
            request.Headers.AddHeader("X-Add", "head");
            var fwd = new H3H2FastForward { Request = request, ProxyEndPoint = endPoint };
            Assert.IsTrue(H3SessionlessDispatch.TryPrepare(proxy, endPoint, request, IPAddress.Loopback, fwd));
            Assert.AreEqual("127.0.0.1", fwd.FlatConnectHost);
            Assert.AreEqual("POST", request.Method);
            Assert.AreEqual("/rewritten", request.RequestUriString);
            Assert.AreEqual("dest.example", request.Host);
            Assert.IsTrue(request.Headers.Any(h => h.Name.Equals("X-Add", StringComparison.OrdinalIgnoreCase)
                                                    && h.Value.Contains("tail", StringComparison.Ordinal)));
            Assert.IsFalse(request.Headers.Any(h => h.Name.Equals("X-Drop", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(request.Headers.Any(h => h.Name.Equals("X-Mark", StringComparison.OrdinalIgnoreCase)
                                                    && h.Value == "flat"));
            Assert.IsFalse(fwd.ResponsePatch.IsEmpty);
            fwd.ActiveRequest?.Dispose();

            var trace = new Request
            {
                Method = "TRACE",
                RequestUriString = "/x",
                HttpVersion = HttpHeader.Version11,
                Host = "app.test",
            };
            var skipped = new H3H2FastForward { Request = trace, ProxyEndPoint = endPoint };
            Assert.IsTrue(H3SessionlessDispatch.TryPrepare(proxy, endPoint, trace, null, skipped));
            Assert.IsTrue(skipped.ResponsePatch.IsEmpty);
            skipped.ActiveRequest?.Dispose();
        }
    }

    [TestMethod]
    public async Task FlatPrepare_SingleMatchSkipsConnect_UnhealthyReturnsFalse()
    {
        var (matchProxy, matchEp) = await FlatProxyAsync(explicitEndPoint: false, transforms: null, port: 80);
        using (matchProxy)
        {
            var request = new Request
            {
                Method = "GET",
                RequestUriString = "/",
                HttpVersion = HttpHeader.Version20,
                Host = "app.test",
            };
            var fwd = new H3H2FastForward { Request = request, ProxyEndPoint = matchEp };
            Assert.IsTrue(H3SessionlessDispatch.TryPrepare(matchProxy, matchEp, request, null, fwd));
            Assert.IsNull(fwd.FlatConnectHost);
            fwd.ActiveRequest?.Dispose();
        }

        var (deadProxy, deadEp) = await FlatProxyAsync(explicitEndPoint: false, transforms: null, port: 80, unhealthy: true);
        using (deadProxy)
        {
            var request = new Request
            {
                Method = "GET",
                RequestUriString = "/",
                HttpVersion = HttpHeader.Version20,
                Host = "app.test",
            };
            var fwd = new H3H2FastForward { Request = request, ProxyEndPoint = deadEp };
            Assert.IsFalse(H3SessionlessDispatch.TryPrepare(deadProxy, deadEp, request, null, fwd));
        }
    }

    [TestMethod]
    public void NonFlatSelect_UsesTheClientName_AndTheConnectOverride()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        var state = new H1H2SessionlessFastPath.RelayState();
        Assert.IsTrue(H1H2SessionlessFastPath.TrySelect(
            proxy, endPoint, "example.test", 443, null, null, state, out var named));
        Assert.AreEqual("example.test", named.Host);
        Assert.AreEqual(443, named.Port);
        Assert.IsTrue(named.Https);
        Assert.IsNull(named.ConnectHost);

        Assert.IsTrue(H1H2SessionlessFastPath.TrySelect(
            proxy, endPoint, "", 0, "origin.internal", 8443, state, out var connected));
        Assert.AreEqual("origin.internal", connected.Host);
        Assert.AreEqual(8443, connected.Port);
        Assert.AreEqual("origin.internal", connected.ConnectHost);

        Assert.IsFalse(H1H2SessionlessFastPath.TrySelect(
            proxy, endPoint, "example.test", 0, null, null, state, out _));
        Assert.IsFalse(H1H2SessionlessFastPath.TrySelect(
            proxy, endPoint, "", 0, null, null, state, out _));
    }

    [TestMethod]
    public void PlanHost_PrefersTheConnectTarget_WhenTheClientAddressIsMissing()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        var raw = Encoding.ASCII.GetBytes("GET /x HTTP/1.1\r\nHost: app.test\r\n\r\n");
        var head = H1FlatWireRelay.TryScanRequestHead(raw);
        Assert.AreEqual(H1FlatHeadKind.Ready, head.Kind);
        var target = new H1H2SessionlessFastPath.Target
        {
            Host = "app.test",
            Port = 443,
            ConnectHost = "10.0.0.8",
            ConnectPort = 8443,
            Https = true,
            UseDestinationHost = true,
        };
        var request = H1H2SessionlessFastPath.BuildRequest(
            raw, head, 0, target, proxy, null, endPoint, out _);
        StringAssert.Contains(request.Host, "10.0.0.8");
    }

    [TestMethod]
    public void FastHttp2Origin_UsesTheFlatConnectTarget()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "localhost",
            ForwardPort = 443,
        };
        var request = new Request
        {
            Method = "GET",
            RequestUriString = "/",
            HttpVersion = HttpHeader.Version20,
            Host = "app.test",
            IsHttps = true,
        };
        var flat = new H3H2FastForward
        {
            Request = request,
            ProxyEndPoint = endPoint,
            FlatConnectHost = "10.1.2.3",
            FlatConnectPort = 8443,
        };
        var resolved = Http3OriginBridge.ResolveFastHttp2Origin(flat, request, proxy);
        Assert.AreEqual("10.1.2.3", resolved.ConnectHost);
        Assert.AreEqual(8443, resolved.ConnectPort);

        var forwarded = new H3H2FastForward { Request = request, ProxyEndPoint = endPoint };
        var viaListener = Http3OriginBridge.ResolveFastHttp2Origin(forwarded, request, proxy);
        Assert.AreEqual("localhost", viaListener.ConnectHost);
        Assert.AreEqual(443, viaListener.ConnectPort);
    }

    [TestMethod]
    public void FirstResponseHeaders_PatchAndStatusCapture()
    {
        var block = H3SessionlessDispatch.StatusBlock(204);
        var request = new Request { Method = "GET", RequestUriString = "/", HttpVersion = HttpHeader.Version20 };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        var plain = new H3H2FastForward { Request = request, ProxyEndPoint = endPoint };
        var same = Http3OriginBridge.AdjustFirstResponseHeaders(plain, block);
        Assert.AreEqual(0, plain.OriginStatus);
        Assert.AreEqual(block.Length, same.Length);

        var statusOnly = new H3H2FastForward
        {
            Request = request,
            ProxyEndPoint = endPoint,
            CaptureOriginStatus = true,
        };
        Http3OriginBridge.AdjustFirstResponseHeaders(statusOnly, block);
        Assert.AreEqual(204, statusOnly.OriginStatus);

        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TrySet("X-Out", "yes"));
        var patchedFwd = new H3H2FastForward
        {
            Request = request,
            ProxyEndPoint = endPoint,
            ResponsePatch = patch,
            CaptureOriginStatus = true,
        };
        var patched = Http3OriginBridge.AdjustFirstResponseHeaders(patchedFwd, block);
        Assert.AreEqual(204, patchedFwd.OriginStatus);
        Assert.AreEqual("yes", Value(QpackDecoder.Decode(patched.Span), "x-out"));
    }

    private static async Task<(ProxyServer Proxy, ProxyEndPoint EndPoint)> FlatProxyAsync(
        bool explicitEndPoint,
        List<TransformConfig>? transforms,
        int port = 18001,
        bool unhealthy = false)
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = port },
                ],
            },
        ]);
        if (unhealthy)
            manager.SetDestinationState("a", DestinationState.Unhealthy);

        var proxy = new ProxyServer(false, false, false)
        {
            ReverseProxy = new ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "all",
                        ClusterId = "c",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                        Transforms = transforms,
                    },
                ],
                ClusterManager = manager,
                RouteMatcher = new RouteMatcher(),
                LoadBalancer = new LoadBalancer(),
                TransformEngine = new TransformEngine(),
            },
        };
        ProxyEndPoint endPoint = explicitEndPoint
            ? new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false)
            : new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = true,
            };
        return (proxy, endPoint);
    }

    [TestMethod]
    public void DirectCapture_ReturnResetsEveryPerRequestFieldBeforeReuse()
    {
        var capture = H3H2QpackCapture.Rent();
        capture.Begin(default);
        Add(capture, ":status", "200");
        Add(capture, "content-length", "42");
        Add(capture, "x-a", "1");
        capture.Finish();
        Assert.AreEqual(200, capture.StatusCode);
        Assert.AreEqual(42, capture.ContentLength);
        Assert.IsNotNull(capture.Block);

        capture.Return();

        Assert.AreEqual(0, capture.StatusCode, "status must reset");
        Assert.AreEqual(-1, capture.ContentLength, "content-length must reset");
        Assert.IsNull(capture.Block, "block must reset");
        Assert.IsNull(capture.Interims, "interims must reset");
        Assert.IsFalse(capture.IsInterim);
        Assert.IsFalse(capture.IsTrailer);
    }

    [TestMethod]
    public void DirectCapture_ReturnClearsInterimsSoTheyDoNotLeakAcrossRequests()
    {
        var capture = H3H2QpackCapture.Rent();
        capture.Begin(default);
        Add(capture, ":status", "103");
        Add(capture, "link", "</a>; rel=preload");
        capture.Finish();
        Assert.IsNotNull(capture.Interims);
        Assert.AreEqual(1, capture.Interims!.Count);

        capture.Return();

        Assert.IsNull(capture.Interims, "interims must not leak into the next request");
    }

    [TestMethod]
    public void DirectCapture_PoolIsBoundedAndRentReturnsCleanInstances()
    {
        var rented = new List<H3H2QpackCapture>();
        for (int i = 0; i < 100; i++)
            rented.Add(H3H2QpackCapture.Rent());
        foreach (var capture in rented)
            capture.Return();

        Assert.IsTrue(H3H2QpackCapture.PooledCount <= 64,
            $"pool grew past its cap: {H3H2QpackCapture.PooledCount}");

        var reused = H3H2QpackCapture.Rent();
        Assert.AreEqual(0, reused.StatusCode);
        Assert.IsNull(reused.Block);
        Assert.IsNull(reused.Interims);

        // Drain the pool so other tests start from a clean slate.
        while (H3H2QpackCapture.PooledCount > 0)
            H3H2QpackCapture.Rent();
    }

    private static void Add(H3H2QpackCapture capture, string name, string value) =>
        capture.AddHeader(
            new ByteString(Encoding.ASCII.GetBytes(name)),
            new ByteString(Encoding.ASCII.GetBytes(value)),
            false);

    private static string? Value(List<(string Name, string Value)> headers, string name) =>
        headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static bool Has(List<(string Name, string Value)> headers, string name) =>
        headers.Any(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private sealed class ListSink : ILiteAccessLogSink
    {
        public List<LiteAccessLogRecord> Records { get; } = new();

        public void Record(in LiteAccessLogRecord record)
        {
            Records.Add(record);
        }
    }
}
