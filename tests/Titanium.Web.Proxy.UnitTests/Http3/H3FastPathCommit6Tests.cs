using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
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
        var bytes = Encoding.ASCII.GetBytes(
            "Content-Length: 0\r\nX-Drop: no\r\nContent-Type: text/plain\r\n\r\n");
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream(bytes),
            new DefaultBufferPool(), CancellationToken.None);
        var parsed = await H3H1QpackResponseReader.TryReadAsync(stream, 200, null, CancellationToken.None, null, patch);
        Assert.IsTrue(parsed.HasValue);
        var headers = QpackDecoder.Decode(parsed.Value.QpackHeaders);
        Assert.AreEqual("200", Value(headers, ":status"));
        Assert.AreEqual("yes", Value(headers, "x-out"));
        Assert.AreEqual("text/plain", Value(headers, "content-type"));
        Assert.IsFalse(Has(headers, "x-drop"));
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
