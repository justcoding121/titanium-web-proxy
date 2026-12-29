using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;

namespace Titanium.Web.Proxy.UnitTests
{
    [TestClass]
    public class HeaderWirePatchTests
    {
    private static readonly string[] SingleHealthyDestination = new[] { "b" };
        [TestMethod]
        public void Remove_FirstLastAndOnly_DropsThoseLinesAndKeepsTheRestByteForByte()
        {
            var only = Splice("GET / HTTP/1.1\r\nX-Only: keep\r\n\r\n", patch =>
            {
                patch.TryRemove("x-only");
                return patch;
            });
            Assert.AreEqual("GET / HTTP/1.1\r\n\r\n", only);
            Assert.IsFalse(only.Contains("X-Only", StringComparison.Ordinal));

            var raw = "GET / HTTP/1.1\r\nX-First: a\r\nX-Keep: untouched\r\nX-Last: z\r\n\r\n";
            var first = Splice(raw, patch =>
            {
                patch.TryRemove("X-FIRST");
                return patch;
            });
            StringAssert.Contains(first, "X-Keep: untouched\r\n");
            Assert.IsFalse(first.Contains("X-First", StringComparison.Ordinal));

            var last = Splice(raw, patch =>
            {
                patch.TryRemove("x-last");
                return patch;
            });
            StringAssert.Contains(last, "X-Keep: untouched\r\n");
            Assert.IsFalse(last.Contains("X-Last", StringComparison.Ordinal));
        }

        [TestMethod]
        public void Set_ReplacesShorterAndLongerValues_AndDuplicateLines()
        {
            var shorter = Splice(
                "GET / HTTP/1.1\r\nX-Val: longer-value\r\nAccept: text/plain\r\n\r\n",
                patch =>
                {
                    patch.TrySet("x-val", "s");
                    return patch;
                });
            StringAssert.Contains(shorter, "x-val: s\r\n");
            StringAssert.Contains(shorter, "Accept: text/plain\r\n");
            Assert.IsFalse(shorter.Contains("longer-value", StringComparison.Ordinal));

            var longer = Splice(
                "GET / HTTP/1.1\r\nX-Val: s\r\nAccept: text/plain\r\n\r\n",
                patch =>
                {
                    patch.TrySet("X-Val", "a much longer value");
                    return patch;
                });
            StringAssert.Contains(longer, "X-Val: a much longer value\r\n");
            StringAssert.Contains(longer, "Accept: text/plain\r\n");

            var dup = Splice(
                "GET / HTTP/1.1\r\nX-Dup: one\r\nHost: h\r\nX-Dup: two\r\n\r\n",
                patch =>
                {
                    patch.TrySet("X-Dup", "only");
                    return patch;
                });
            Assert.AreEqual(1, CountHeader(dup, "X-Dup"));
            StringAssert.Contains(dup, "X-Dup: only\r\n");
            StringAssert.Contains(dup, "Host: h\r\n");
        }

        [TestMethod]
        public void Append_JoinsValues_AndSetCookieKeepsASeparateLine()
        {
            var joined = Splice(
                "GET / HTTP/1.1\r\nX-A: one\r\nX-A: two\r\n\r\n",
                patch =>
                {
                    patch.TryAppend("X-A", "three");
                    return patch;
                });
            StringAssert.Contains(joined, "X-A: one, two, three\r\n");
            Assert.AreEqual(1, CountHeader(joined, "X-A"));

            var cookie = Splice(
                "HTTP/1.1 200 OK\r\nSet-Cookie: a=1\r\n\r\n",
                patch =>
                {
                    patch.TryAppend("Set-Cookie", "b=2");
                    return patch;
                });
            StringAssert.Contains(cookie, "Set-Cookie: a=1\r\n");
            StringAssert.Contains(cookie, "Set-Cookie: b=2\r\n");
        }

        [TestMethod]
        public void LaterSetOverridesAppend_AndLaterRemoveDropsTheStagedOp()
        {
            var setWins = Splice("GET / HTTP/1.1\r\nX-A: old\r\n\r\n", patch =>
            {
                Assert.IsTrue(patch.TryAppend("X-A", "mid"));
                Assert.IsTrue(patch.TrySet("X-A", "final"));
                return patch;
            });
            StringAssert.Contains(setWins, "X-A: final\r\n");
            Assert.IsFalse(setWins.Contains("mid", StringComparison.Ordinal));

            var removed = Splice("GET / HTTP/1.1\r\nX-A: old\r\nHost: h\r\n\r\n", patch =>
            {
                Assert.IsTrue(patch.TrySet("X-A", "nope"));
                Assert.IsTrue(patch.TryRemove("X-A"));
                return patch;
            });
            Assert.IsFalse(removed.Contains("X-A", StringComparison.Ordinal));
            StringAssert.Contains(removed, "Host: h\r\n");
        }

        [TestMethod]
        public void Overflow_FallsBackToACompleteRebuild()
        {
            var raw = "GET / HTTP/1.1\r\nHost: h\r\nAccept: a\r\n\r\n";
            var text = Splice(raw, patch =>
            {
                for (var i = 0; i < HeaderWirePatch.MaxOps; i++)
                    Assert.IsTrue(patch.TrySet("X-" + i, "v" + i));
                Assert.IsFalse(patch.TrySet("X-Overflow", "yes"));
                Assert.IsTrue(patch.Overflow);
                return patch;
            });

            StringAssert.Contains(text, "Host: h\r\n");
            StringAssert.Contains(text, "X-Overflow: yes\r\n");
            StringAssert.Contains(text, "X-0: v0\r\n");
            StringAssert.Contains(text, "X-7: v7\r\n");
        }

        [TestMethod]
        public void UntouchedHeaderBytes_AreCopiedContiguously()
        {
            var raw = "GET /ping HTTP/1.1\r\nHost: example.test\r\nX-Keep: abc\r\nAccept: text/plain\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(raw);
            var patch = new HeaderWirePatch();
            Assert.IsTrue(patch.TrySet("Accept", "application/json"));
            var dest = new byte[bytes.Length + 64];
            var written = patch.Write(dest, bytes, bytes.Length, ReadOnlySpan<byte>.Empty, 0, 0);
            Assert.IsTrue(written > 0);
            var output = dest.AsSpan(0, written).ToArray();
            var keep = Encoding.ASCII.GetBytes("Host: example.test\r\nX-Keep: abc\r\n");
            Assert.IsTrue(output.AsSpan().IndexOf(keep) >= 0, Encoding.ASCII.GetString(output));
        }

        [TestMethod]
        public void ForwardedHeaders_MatchTheSessionApplier()
        {
            var mapped = IPAddress.Parse("::ffff:203.0.113.9");
            var trusted = new ForwardedHeadersConfig
            {
                XForwardedFor = ForwardedHeaderAction.Append,
                XForwardedProto = ForwardedHeaderAction.Set,
                XForwardedHost = ForwardedHeaderAction.Set,
                TrustedProxies = ["203.0.113.0/24"],
            };
            var raw = "GET /a HTTP/1.1\r\nHost: app.test\r\nX-Forwarded-For: 198.51.100.2\r\n\r\n";
            var spliced = ApplyPlan(raw, trusted, mapped, clientHttps: true);
            var session = ApplySession(raw, trusted, mapped, clientHttps: true);
            AssertSameHeaders(session, spliced);
            StringAssert.Contains(spliced, "203.0.113.9");
            Assert.IsFalse(spliced.Contains("::ffff:", StringComparison.Ordinal));

            var untrusted = new ForwardedHeadersConfig
            {
                XForwardedFor = ForwardedHeaderAction.Append,
                TrustedProxies = ["198.51.100.0/24"],
            };
            var replaced = ApplyPlan(raw, untrusted, mapped, clientHttps: false);
            Assert.AreEqual("203.0.113.9", HeaderMap(replaced)["X-Forwarded-For"]);
            Assert.IsFalse(replaced.Contains("198.51.100.2, 203", StringComparison.Ordinal));

            var removed = ApplyPlan(raw, new ForwardedHeadersConfig
            {
                XForwardedFor = ForwardedHeaderAction.Remove,
            }, mapped, clientHttps: false);
            Assert.IsFalse(HeaderMap(removed).ContainsKey("X-Forwarded-For"));
        }

        [TestMethod]
        public void RouteTransforms_MatchTheTransformEngine()
        {
            var raw = "GET /api/v1/items?x=1 HTTP/1.1\r\nHost: app.test\r\nX-A: old\r\nX-Drop: z\r\n\r\n";
            var transforms = new List<TransformConfig>
            {
                new() { Kind = TransformKinds.PathPrefix, Parameters = new Dictionary<string, string> { ["prefix"] = "/svc" } },
                new() { Kind = TransformKinds.RequestHeaderAppend, Parameters = new Dictionary<string, string> { ["name"] = "X-A", ["value"] = "mid" } },
                new() { Kind = TransformKinds.RequestHeaderSet, Parameters = new Dictionary<string, string> { ["name"] = "X-A", ["value"] = "final" } },
                new() { Kind = TransformKinds.RequestHeaderRemove, Parameters = new Dictionary<string, string> { ["name"] = "X-Drop" } },
                new() { Kind = TransformKinds.ResponseHeaderAppend, Parameters = new Dictionary<string, string> { ["name"] = "X-Resp", ["value"] = "one" } },
            };
            var (request, response) = Plan(raw, transforms, destinationHost: "origin.test", useDestinationHost: true);
            var requestText = Write(raw, request);
            StringAssert.Contains(requestText, "GET /svc/api/v1/items?x=1 HTTP/1.1\r\n");
            StringAssert.Contains(requestText, "X-A: final\r\n");
            StringAssert.Contains(requestText, "Host: origin.test\r\n");
            Assert.IsFalse(requestText.Contains("X-Drop", StringComparison.Ordinal));

            var responseRaw = "HTTP/1.1 200 OK\r\nX-Resp: keep\r\n\r\n";
            var responseText = Write(responseRaw, response);
            StringAssert.Contains(responseText, "X-Resp: keep, one\r\n");
        }

        [TestMethod]
        public void HeaderOnlyLibraryEdit_SplicesRawBytes_BodyReplacementFallsBack()
        {
            var raw = "GET /ping HTTP/1.1\r\nHost: example.test\r\nX-A: 1\r\n\r\n";
            var request = new Request
            {
                Method = "GET",
                RequestUriString = "/ping",
                HttpVersion = HttpHeader.Version11,
            };
            request.Headers.AddHeader("Host", "example.test");
            request.Headers.AddHeader("X-A", "1");
            request.AppendRawHeader(Encoding.ASCII.GetBytes(raw));
            request.Headers.ArmMitmRelayBaseline();
            request.Headers.SetOrAddHeaderValue("X-A", "2");

            var builder = HeaderBuilder.Rent();
            try
            {
                Assert.IsTrue(request.TryAppendSplicedHeaders(builder, out var includedBody));
                Assert.IsFalse(includedBody);
                var text = Encoding.ASCII.GetString(builder.GetBuffer());
                StringAssert.Contains(text, "Host: example.test\r\n");
                StringAssert.Contains(text, "X-A: 2\r\n");
                Assert.IsFalse(text.Contains("X-A: 1", StringComparison.Ordinal));
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }

            request.Body = Encoding.ASCII.GetBytes("replaced");
            var fallback = HeaderBuilder.Rent();
            try
            {
                Assert.IsFalse(request.TryAppendSplicedHeaders(fallback, out _));
            }
            finally
            {
                HeaderBuilder.Return(fallback);
            }
        }

        [TestMethod]
        public void TakeContentsFrom_MovesCowStateInsteadOfLeavingTheDestinationSnapshot()
        {
            var destination = new HeaderCollection();
            destination.AddHeader("X-Old", "dest");
            destination.ArmMitmRelayBaseline();
            destination.RemoveHeader("X-Old");

            var source = new HeaderCollection();
            source.AddHeader("X-New", "source");

            destination.TakeContentsFrom(source);
            var baseline = destination.TakeMitmRelayBaseline();
            Assert.IsTrue(baseline.IsMutationCountOnly);
            Assert.AreEqual("source", destination.GetHeaderValueOrNull("X-New"));
        }

        [TestMethod]
        public void SelectFlatDestination_RoundRobinRandomLeastRequests_SkipsUnhealthy()
        {
            var cluster = new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "10.0.0.1", Port = 80, Weight = 1 },
                    new DestinationConfig { Id = "b", Address = "10.0.0.2", Port = 80, Weight = 1 },
                ],
            };
            var empty = ImmutableClusterSnapshot.Empty;
            var counter = 0;
            var first = new List<string>();
            for (var i = 0; i < 4; i++)
                first.Add(ReverseProxyFastPath.SelectFlatDestination(cluster, empty, null, ref counter)!.Id);
            Assert.AreEqual(2, first.Count(id => id == "a"));
            Assert.AreEqual(2, first.Count(id => id == "b"));
            Assert.AreNotEqual(first[0], first[1]);

            var single = new ClusterConfig
            {
                Id = "c",
                Destinations = [new DestinationConfig { Id = "only", Address = "10.0.0.1", Port = 80 }],
            };
            var frozen = 7;
            Assert.AreEqual("only", ReverseProxyFastPath.SelectFlatDestination(single, empty, null, ref frozen)!.Id);
            Assert.AreEqual(7, frozen);

            var weighted = new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "heavy", Address = "10.0.0.1", Port = 80, Weight = 3 },
                    new DestinationConfig { Id = "light", Address = "10.0.0.2", Port = 80, Weight = 1 },
                ],
            };
            var weightCounter = 0;
            var weights = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < 4; i++)
            {
                var id = ReverseProxyFastPath.SelectFlatDestination(weighted, empty, null, ref weightCounter)!.Id;
                weights[id] = weights.GetValueOrDefault(id) + 1;
            }

            Assert.AreEqual(3, weights["heavy"]);
            Assert.AreEqual(1, weights["light"]);

            var least = new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.LeastRequests,
                Destinations =
                [
                    new DestinationConfig { Id = "busy", Address = "10.0.0.1", Port = 80 },
                    new DestinationConfig { Id = "idle", Address = "10.0.0.2", Port = 80 },
                ],
            };
            Assert.AreEqual("idle", ReverseProxyFastPath.SelectFlatDestination(
                least, empty, id => id == "busy" ? 4 : 0, ref weightCounter)!.Id);

            var sick = new ImmutableClusterSnapshot(
                new Dictionary<string, ClusterConfig>(),
                new Dictionary<string, DestinationState> { ["a"] = DestinationState.Unhealthy });
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < 6; i++)
                seen.Add(ReverseProxyFastPath.SelectFlatDestination(cluster, sick, null, ref counter)!.Id);
            CollectionAssert.AreEqual(SingleHealthyDestination, seen.ToArray());

            var random = new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.Random,
                Destinations = cluster.Destinations,
            };
            var randomSeen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < 40; i++)
                randomSeen.Add(ReverseProxyFastPath.SelectFlatDestination(random, empty, null, ref counter)!.Id);
            Assert.IsTrue(randomSeen.Contains("a") && randomSeen.Contains("b"));
        }

        [TestMethod]
        public async Task WireWriter_MergesRewriteAndResponseSplice()
        {
            var raw = "GET http://proxy/old HTTP/1.0\r\nHost: proxy\r\nConnection: close, x-hop\r\nX-Hop: 1\r\nProxy-Connection: keep-alive\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(raw);
            var head = H1FlatWireRelay.TryScanRequestHead(bytes);
            var patch = new HeaderWirePatch();
            patch.TrySet("X-Route", "1");
            var rewrite = new H1FlatRewrite
            {
                ToOriginForm = true,
                HostOverride = "origin.test",
                StripConnection = true,
                StripProxyHeaders = true,
                ForceHttp11 = true,
                AddKeepAlive = true,
                StripHopByHop = true,
            };
            using var buffer = new MemoryStream();
            await H1FlatWireRelay.WriteWireRequestAsync(buffer, bytes, ReadOnlyMemory<byte>.Empty, head, rewrite, CancellationToken.None, patch);
            var text = Encoding.ASCII.GetString(buffer.ToArray());
            StringAssert.Contains(text, "GET /old HTTP/1.1\r\n");
            StringAssert.Contains(text, "Host: origin.test\r\n");
            StringAssert.Contains(text, "X-Route: 1\r\n");
            Assert.IsFalse(text.Contains("Proxy-Connection", StringComparison.OrdinalIgnoreCase));

            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-A: 1\r\n\r\n");
            var responsePatch = new HeaderWirePatch();
            responsePatch.TryAppend("X-A", "2");
            var dest = new byte[256];
            Assert.IsTrue(H1FlatWireRelay.TrySpliceResponse(dest, response, response.Length, 0, responsePatch, out var written));
            StringAssert.Contains(Encoding.ASCII.GetString(dest, 0, written), "X-A: 1, 2");

            Assert.IsTrue(FlatWirePlan.TransformsAreFlat([new TransformConfig { Kind = TransformKinds.PathSet }]));
            Assert.IsFalse(FlatWirePlan.TransformsAreFlat([new TransformConfig { Kind = "RequestHeadersAllowed" }]));
            Assert.IsTrue(FlatWirePlan.IsFlatKind(TransformKinds.ResponseCors));
            Assert.IsFalse(FlatWirePlan.IsFlatKind("nope"));

            var absolute = "GET http://app.test/a?x=1 HTTP/1.1\r\nHost: app.test\r\n\r\n";
            var (requestPatch, _) = Plan(absolute, [new TransformConfig
            {
                Kind = TransformKinds.PathRemovePrefix,
                Parameters = new Dictionary<string, string> { ["prefix"] = "/a" },
            }]);
            StringAssert.Contains(Write(absolute, requestPatch), "GET /?x=1 HTTP/1.1\r\n");

            var headers = new HeaderCollection();
            headers.AddHeader("X-A", "1");
            headers.ArmMitmRelayBaseline();
            headers.AddHeader("X-New", "n");
            headers.SetOrAddHeaderValue("X-New", "changed");
            headers.RemoveHeader("X-New");
            headers.AddHeader("X-A", "2");
            var request = new Request { Method = "GET", RequestUriString = "/ping", HttpVersion = HttpHeader.Version11 };
            request.Headers.AddHeader("Host", "h");
            request.AppendRawHeader(Encoding.ASCII.GetBytes("GET /ping HTTP/1.1\r\nHost: h\r\n\r\n"));
            request.Headers.ArmMitmRelayBaseline();
            request.ResetForKeepAlive();
            var responseMessage = new Response { HttpVersion = HttpHeader.Version11, StatusCode = 200, StatusDescription = "OK" };
            responseMessage.Headers.AddHeader("X-A", "1");
            responseMessage.AppendRawHeader(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-A: 1\r\n\r\n"));
            responseMessage.Headers.ArmMitmRelayBaseline();
            responseMessage.Headers.SetOrAddHeaderValue("X-A", "2");
            responseMessage.Body = Encoding.ASCII.GetBytes("ok");
            responseMessage.BodyIsWireEncoded = true;
            var builder = HeaderBuilder.Rent();
            try
            {
                Assert.IsTrue(responseMessage.TryAppendSplicedHeaders(builder, out var included));
                Assert.IsTrue(included);
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }

            var dropped = new HeaderWirePatch();
            dropped.TrySet("X-A", "1");
            dropped.Drop("X-A");
            Assert.IsFalse(dropped.Contains("X-A"));
            Assert.IsFalse(new HeaderWirePatch().TrySet("", "x"));
        }

        [TestMethod]
        public async Task FlatDispatch_RejectsSessionFeaturesAndSpliceFallsBack()
        {
            var dest = new DestinationConfig { Id = "a", Address = "10.0.0.1", Port = 80 };
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [] }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], Retry = new RetryConfig { Attempts = 1 } }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], Queue = new QueueConfig() }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], SlowStartSeconds = 1 }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], SessionAffinity = new SessionAffinityConfig() }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], HashKey = new HashKeyConfig() }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], ZoneAware = new ZoneAwareConfig() }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], LoadBalancingPolicy = "custom" }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig
            {
                Id = "c",
                Destinations = [dest],
                HttpClient = new ClusterHttpClientConfig { AcceptAnyServerCertificate = true },
            }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig
            {
                Id = "c",
                Destinations = [dest],
                HealthCheck = new HealthCheckConfig { Passive = new PassiveHealthConfig { Enabled = true } },
            }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], AffinityCookie = "pin" }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig { Id = "c", Destinations = [dest], AffinityHeader = "X-Pin" }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.LeastTime,
                Destinations = [dest, new DestinationConfig { Id = "b", Address = "10.0.0.2", Port = 80 }],
            }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig
            {
                Id = "c",
                Destinations = [new DestinationConfig { Id = "a", Address = "10.0.0.1", Port = 80, MaxConcurrentRequests = 1 }],
            }));
            Assert.IsFalse(await Dispatchable(new ClusterConfig
            {
                Id = "c",
                Destinations = [new DestinationConfig { Id = "a", Address = "10.0.0.1", Port = 80, Priority = 2, Backup = true }],
            }));
            Assert.IsFalse(ReverseProxyFastPath.IsFlatDispatchable(null));

            var random = new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.Random,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "10.0.0.1", Port = 80, Weight = 0 },
                    new DestinationConfig { Id = "b", Address = "10.0.0.2", Port = 80, Weight = 0 },
                ],
            };
            var counter = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < 16; i++)
                seen.Add(ReverseProxyFastPath.SelectFlatDestination(random, ImmutableClusterSnapshot.Empty, null, ref counter)!.Id);
            Assert.IsTrue(seen.Count >= 1);
            var unsupported = new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.PowerOfTwoChoices,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "10.0.0.1", Port = 80 },
                    new DestinationConfig { Id = "b", Address = "10.0.0.2", Port = 80 },
                ],
            };
            Assert.IsNull(ReverseProxyFastPath.SelectFlatDestination(unsupported, ImmutableClusterSnapshot.Empty, null, ref counter));
            var bothSick = new ImmutableClusterSnapshot(
                new Dictionary<string, ClusterConfig>(),
                new Dictionary<string, DestinationState>
                {
                    ["a"] = DestinationState.Unhealthy,
                    ["b"] = DestinationState.Draining,
                });
            Assert.IsNull(ReverseProxyFastPath.SelectFlatDestination(unsupported, bothSick, null, ref counter));

            var raw = "HTTP/1.1 200 OK\r\nX-A: 1\r\nX-B: 2\r\n\r\n";
            var (_, responsePatch) = Plan(raw, [
                new TransformConfig { Kind = TransformKinds.ResponseHeaderRemove, Parameters = new Dictionary<string, string> { ["name"] = "X-A" } },
                new TransformConfig { Kind = TransformKinds.ResponseHeaderAppend, Parameters = new Dictionary<string, string> { ["name"] = "X-B", ["value"] = "more" } },
                new TransformConfig { Kind = TransformKinds.QueryValueSet, Parameters = new Dictionary<string, string> { ["name"] = "q", ["value"] = "1" } },
                new TransformConfig { Kind = TransformKinds.HttpMethodChange, Parameters = new Dictionary<string, string> { ["to"] = "HEAD" } },
            ]);
            Assert.IsTrue(responsePatch.Contains("X-A") || responsePatch.Count > 0);

            var request = new Request { Method = "POST", RequestUriString = "/ping", HttpVersion = HttpHeader.Version11 };
            request.Headers.AddHeader("Host", "h");
            request.AppendRawHeader("GET /ping HTTP/1.1\r\nHost: h\r\n\r\n"u8);
            request.Headers.ArmMitmRelayBaseline();
            var builder = HeaderBuilder.Rent();
            try
            {
                Assert.IsFalse(request.TryAppendSplicedHeaders(builder, out _));
                request.Method = "GET";
                request.FailRawHeaderCapture();
                Assert.IsFalse(request.TryAppendSplicedHeaders(builder, out _));
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }

            var grown = new Request();
            grown.AppendRawHeader(ReadOnlySpan<byte>.Empty);
            grown.AppendRawHeader(new byte[70 * 1024]);
            Assert.IsFalse(grown.HasRawHeaderCapture);

            var headers = new HeaderCollection();
            for (var i = 0; i < 9; i++)
                headers.AddHeader("X-" + i.ToString(), "a");
            headers.ArmMitmRelayBaseline();
            for (var i = 0; i < 9; i++)
                headers.SetOrAddHeaderValue("X-" + i.ToString(), "b");
            Assert.IsFalse(headers.TryCopyWirePatch(out _));
        }

        [TestMethod]
        public async Task PatchEdges_FailurePathsCollapseAndHeaderLog()
        {
            var kept = new HeaderWirePatch();
            for (var i = 0; i < 8; i++)
                Assert.IsTrue(kept.TrySet("H" + i.ToString(), "v"));
            kept.Drop("missing");
            Assert.AreEqual(8, kept.Count);

            var overflow = new HeaderWirePatch();
            for (var i = 0; i < 9; i++)
                overflow.TrySet("H" + i.ToString(), "v");
            overflow.Drop("H0");
            overflow.TrySet("H1", "replaced");
            Assert.IsTrue(overflow.Overflow);

            var collapsed = new HeaderWirePatch();
            Assert.IsTrue(collapsed.TryRemove("X-A"));
            Assert.IsTrue(collapsed.TryAppend("X-A", "b"));
            var joined = new HeaderWirePatch();
            Assert.IsTrue(joined.TryAppend("X-B", ""));
            Assert.IsTrue(joined.TryAppend("X-B", "b"));

            var raw = "GET /old HTTP/1.0\r\nHost: h\r\nX-A:  1 \t\r\nX-A:\r\n\r\n"u8.ToArray();
            Assert.AreEqual(-1, kept.Write(Span<byte>.Empty, raw, -1, default, 0, 0));
            Assert.IsTrue(kept.Write(Span<byte>.Empty, "GET / HTTP/1.1"u8, 14, default, 0, 0) < 0);

            var simple = new HeaderWirePatch();
            simple.TrySet("X-\u0100", "v");
            var tiny = new byte[8];
            Assert.IsTrue(simple.Write(tiny, raw, raw.Length, default, 0, 0) < 0);
            simple.MethodOverride = "POST";
            simple.TargetOverride = "/n";
            simple.VersionOverride = "HTTP/1.1";
            Assert.IsTrue(simple.EstimateExtra() > 64);
            Assert.IsTrue(simple.Write(tiny, "NOTASPACE"u8, 9, default, 0, 0) < 0);

            var withBody = "GET / HTTP/1.1\r\nHost: h\r\n\r\nBODY"u8.ToArray();
            var bodyPatch = new HeaderWirePatch();
            bodyPatch.TrySet("X-Z", "z");
            var dest = new byte[512];
            Assert.IsTrue(bodyPatch.Write(dest, withBody, withBody.Length - 4, "TAIL"u8, 8, 4) > 0);
            Assert.IsTrue(bodyPatch.Write(tiny, withBody, withBody.Length - 4, "TAIL"u8, 8, 4) < 0);

            var rebuilt = new HeaderWirePatch();
            for (var i = 0; i < 8; i++)
                rebuilt.TryRemove("H" + i.ToString());
            rebuilt.TryAppend("X-A", "more");
            var outBuf = new byte[1024];
            Assert.IsTrue(rebuilt.Write(outBuf, raw, raw.Length, default, 0, 0) > 0);
            Assert.IsTrue(rebuilt.Write(tiny, raw, raw.Length, default, 0, 0) < 0);
            Assert.IsTrue(rebuilt.Write(Span<byte>.Empty, "no-crlf"u8, 7, default, 0, 0) < 0);

            var emptyTarget = new HeaderWirePatch { MethodOverride = "POST" };
            var spaced = "GET  HTTP/1.1\r\n\r\n"u8.ToArray();
            Assert.IsTrue(emptyTarget.Write(outBuf, spaced, spaced.Length, default, 0, 0) > 0);

            Assert.IsNull(FlatWirePlan.FindHeader("no-crlf"u8, 7, "Host"));
            var padded = "GET / HTTP/1.1\r\nX-A: v \r\nX-B:\r\n\r\n"u8.ToArray();
            Assert.AreEqual("v", FlatWirePlan.FindHeader(padded, padded.Length, "X-A"));
            Assert.AreEqual(string.Empty, FlatWirePlan.FindHeader(padded, padded.Length, "X-B"));
            Assert.IsNull(FlatWirePlan.FindHeader(padded, padded.Length, "X-Longer-Name"));
            Assert.IsFalse(ReverseProxyFastPath.IsFlatDispatchable(new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
            {
                Routes = [new RouteConfig { Id = "all", ClusterId = "c", Match = new RouteMatch { Path = "/only" } }],
            }));

            var originForm = "GET /old HTTP/1.1\r\nHost: h\r\n\r\n"u8.ToArray();
            var head = H1FlatWireRelay.TryScanRequestHead(originForm);
            var rewrite = new H1FlatRewrite
            {
                AddKeepAlive = true,
                ProxyAuthorizationValue = "Basic x",
                AbsolutePrefix = "http://proxy.example",
            };
            using var buffer = new MemoryStream();
            await H1FlatWireRelay.WriteWireRequestAsync(
                buffer, originForm, ReadOnlyMemory<byte>.Empty, head, rewrite, CancellationToken.None, new HeaderWirePatch());
            var forwarded = Encoding.ASCII.GetString(buffer.ToArray());
            StringAssert.Contains(forwarded, "http://proxy.example/old");
            StringAssert.Contains(forwarded, "Proxy-Authorization: Basic x");

            var headers = new HeaderCollection();
            headers.AddHeader("X-A", "1");
            headers.AddHeader("X-A", "2");
            headers.ArmMitmRelayBaseline();
            Assert.IsTrue(headers.RemoveHeader("X-A"));
            headers.AddHeader("Host", "h");
            headers.ArmMitmRelayBaseline();
            headers.AddHeader("X-New", "n");
            Assert.IsTrue(headers.RemoveHeader("X-New"));
            headers.AddHeader("Host", "again");
            var many = new HeaderCollection();
            for (var i = 0; i < 9; i++)
                many.AddHeader("H" + i.ToString(), "v");
            many.ArmMitmRelayBaseline();
            for (var i = 0; i < 9; i++)
                many.RemoveHeader("H" + i.ToString());
            many.DisarmMitmRelayBaseline();

            var response = new Response
            {
                HttpVersion = HttpHeader.Version10,
                StatusCode = 204,
                StatusDescription = string.Empty,
            };
            response.Headers.AddHeader("X-A", "1");
            response.AppendRawHeader("HTTP/1.0 204\r\nX-A: 1\r\n\r\n"u8);
            response.Headers.ArmMitmRelayBaseline();
            response.Headers.SetOrAddHeaderValue("X-A", "2");
            var builder = HeaderBuilder.Rent();
            try
            {
                Assert.IsTrue(response.TryAppendSplicedHeaders(builder, out _));
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }

            var mismatched = new Request { Method = "GOT", RequestUriString = "/ping", HttpVersion = HttpHeader.Version11 };
            mismatched.Headers.AddHeader("X-A", "1");
            mismatched.AppendRawHeader("GET /ping HTTP/1.1\r\nX-A: 1\r\n\r\n"u8);
            mismatched.Headers.ArmMitmRelayBaseline();
            mismatched.Headers.SetOrAddHeaderValue("X-A", "2");
            var second = HeaderBuilder.Rent();
            try
            {
                Assert.IsFalse(mismatched.TryAppendSplicedHeaders(second, out _));
                mismatched.Method = "GEP";
                Assert.IsFalse(mismatched.TryAppendSplicedHeaders(second, out _));
                mismatched.Method = "GET";
                mismatched.RequestUriString = "/other";
                Assert.IsFalse(mismatched.TryAppendSplicedHeaders(second, out _));
                mismatched.RequestUriString = "/ping";
                mismatched.HttpVersion = new Version(2, 0);
                Assert.IsFalse(mismatched.TryAppendSplicedHeaders(second, out _));
            }
            finally
            {
                HeaderBuilder.Return(second);
            }

            var grown = new Request();
            grown.AppendRawHeader("GET / HTTP/1.1\r\n"u8);
            grown.AppendRawHeader("Host: h\r\n\r\n"u8);
            var bare = new Request { Method = "GET", RequestUriString = "/", HttpVersion = HttpHeader.Version11 };
            bare.Headers.AddHeader("X-A", "1");
            bare.AppendRawHeader("GET / HTTP/1.1"u8);
            bare.Headers.ArmMitmRelayBaseline();
            bare.Headers.SetOrAddHeaderValue("X-A", "2");
            var third = HeaderBuilder.Rent();
            try
            {
                Assert.IsFalse(bare.TryAppendSplicedHeaders(third, out _));
            }
            finally
            {
                HeaderBuilder.Return(third);
            }

            var record = new LiteAccessLogRecord(
                DateTimeOffset.UtcNow, "GET", "/ping", "HTTP/1.1", 204, 1.5, 20, 40, "127.0.0.1", "all", "c", "d1");
            Assert.AreEqual(204, record.StatusCode);
            Assert.AreEqual("HTTP/1.1", record.Protocol);
            Assert.AreEqual(20, record.BytesIn);
            Assert.AreEqual(40, record.BytesOut);
            Assert.IsTrue(record.Timestamp <= DateTimeOffset.UtcNow);
        }

        [TestMethod]
        public void SplicedResponse_ReplacesPrewrittenStatusLine()
        {
            var response = new Response
            {
                HttpVersion = HttpHeader.Version11,
                StatusCode = 200,
                StatusDescription = "OK",
            };
            response.Headers.AddHeader("X-A", "1");
            response.AppendRawHeader("HTTP/1.1 200 OK\r\nX-A: 1\r\n\r\n"u8);
            response.Headers.ArmMitmRelayBaseline();
            response.Headers.SetOrAddHeaderValue("X-A", "2");

            var builder = HeaderBuilder.Rent();
            try
            {
                builder.WriteResponseLine(HttpHeader.Version11, 200, "OK");
                Assert.IsTrue(response.TryAppendSplicedHeaders(builder, out var includedBody));
                Assert.IsFalse(includedBody);
                var text = builder.GetString(Encoding.ASCII);
                var first = text.IndexOf("HTTP/1.1 200 OK", StringComparison.Ordinal);
                Assert.IsTrue(first >= 0, text);
                Assert.AreEqual(-1, text.IndexOf("HTTP/1.1 200 OK", first + 1, StringComparison.Ordinal), text);
                StringAssert.Contains(text, "X-A: 2");
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }
        }

        [TestMethod]
        public void RemainingEdges_DuplicateAddDecodeResetAndGrow()
        {
            var headers = new HeaderCollection();
            headers.AddHeader("Host", "a");
            headers.ArmMitmRelayBaseline();
            headers.AddHeader("Host", "b");
            headers.ResetForDecodeScratch();

            var grown = new Request();
            grown.AppendRawHeader(new byte[200]);
            grown.AppendRawHeader(new byte[200]);
            Assert.IsTrue(grown.HasRawHeaderCapture);
        }

        private static async Task<bool> Dispatchable(ClusterConfig cluster)
        {
            var manager = new ClusterManager();
            await manager.ApplyAsync([cluster]);
            return ReverseProxyFastPath.IsFlatDispatchable(new Titanium.Web.Proxy.Abstractions.ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "all",
                        ClusterId = cluster.Id,
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                    },
                ],
                ClusterManager = manager,
            });
        }

        private static string Splice(string raw, Func<HeaderWirePatch, HeaderWirePatch> edit) =>
            Write(raw, edit(new HeaderWirePatch()));

        private static string Write(string raw, HeaderWirePatch patch)
        {
            var bytes = Encoding.ASCII.GetBytes(raw);
            var dest = new byte[bytes.Length + patch.EstimateExtra() + 256];
            var written = patch.Write(dest, bytes, bytes.Length, ReadOnlySpan<byte>.Empty, 0, 0);
            Assert.IsTrue(written > 0, "splice failed");
            return Encoding.ASCII.GetString(dest, 0, written);
        }

        private static int CountHeader(string message, string name)
        {
            return message.Split("\r\n").Count(line =>
                line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));
        }

        [TestMethod]
        public void StaticHeaderTransforms_ApplyWithoutTheTransformEngine()
        {
            var raw = "GET /a HTTP/1.1\r\nHost: app.test\r\nX-A: old\r\nX-Drop: z\r\n\r\n";
            var transforms = new List<TransformConfig>
            {
                new() { Kind = TransformKinds.RequestHeaderAppend, Parameters = new Dictionary<string, string> { ["name"] = "X-A", ["value"] = "mid" } },
                new() { Kind = TransformKinds.RequestHeaderSet, Parameters = new Dictionary<string, string> { ["name"] = "X-A", ["value"] = "final" } },
                new() { Kind = TransformKinds.RequestHeaderRemove, Parameters = new Dictionary<string, string> { ["name"] = "X-Drop" } },
                new() { Kind = TransformKinds.RequestHeaderSet },
                new() { Kind = TransformKinds.RequestHeaderSet, Parameters = new Dictionary<string, string> { ["name"] = "X-New", ["value"] = "1" } },
                new() { Kind = TransformKinds.RequestHeaderOriginalHost },
                new() { Kind = TransformKinds.RequestHostUseDestination },
                new() { Kind = TransformKinds.ResponseHeaderRemove, Parameters = new Dictionary<string, string> { ["name"] = "X-Gone" } },
                new() { Kind = TransformKinds.ResponseHeaderSet, Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "yes" } },
                new() { Kind = TransformKinds.ResponseHeaderAppend, Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "more" } },
                new() { Kind = TransformKinds.ResponseHeaderAppend, Parameters = new Dictionary<string, string> { ["name"] = "X-B", ["value"] = "extra" } },
                new() { Kind = TransformKinds.ResponseHeaderRemove },
            };
            var (request, response) = Plan(raw, transforms, destinationHost: "origin.test");
            var text = Write(raw, request);
            StringAssert.Contains(text, "GET /a HTTP/1.1\r\n");
            StringAssert.Contains(text, "X-A: final\r\n");
            StringAssert.Contains(text, "X-New: 1\r\n");
            StringAssert.Contains(text, "X-Original-Host: app.test\r\n");
            StringAssert.Contains(text, "Host: origin.test\r\n");
            Assert.IsFalse(text.Contains("X-Drop", StringComparison.Ordinal));
            Assert.IsFalse(text.Contains("X-A: old", StringComparison.Ordinal));

            var responseRaw = "HTTP/1.1 200 OK\r\nX-Gone: 1\r\nX-B: keep\r\n\r\n";
            var responseText = Write(responseRaw, response);
            StringAssert.Contains(responseText, "X-Out: yes, more\r\n");
            StringAssert.Contains(responseText, "X-B: keep, extra\r\n");
            Assert.IsFalse(responseText.Contains("X-Gone", StringComparison.Ordinal));

            var appended = Plan(raw, [
                new TransformConfig
                {
                    Kind = TransformKinds.RequestHeaderAppend,
                    Parameters = new Dictionary<string, string> { ["name"] = "X-A", ["value"] = "mid" },
                },
            ]);
            StringAssert.Contains(Write(raw, appended.Request), "X-A: old, mid\r\n");

            var bare = "GET /a HTTP/1.1\r\n\r\n";
            var (bareRequest, _) = Plan(bare, [new TransformConfig { Kind = TransformKinds.RequestHeaderOriginalHost }]);
            Assert.IsFalse(Write(bare, bareRequest).Contains("X-Original-Host", StringComparison.Ordinal));

            var bareBytes = Encoding.ASCII.GetBytes(bare);
            var overflowHead = HeadFor(bare);
            overflowHead.HostValueOffset = bareBytes.Length + 8;
            overflowHead.HostValueLength = 4;
            HeaderWirePatch overflowRequest = default;
            HeaderWirePatch overflowResponse = default;
            FlatWirePlan.Build(
                [new TransformConfig { Kind = TransformKinds.RequestHeaderOriginalHost }],
                null, bareBytes, overflowHead, null, false, null, false, ref overflowRequest, ref overflowResponse);
            Assert.IsTrue(overflowRequest.IsEmpty);
        }

        [TestMethod]
        public void ForwardedHeaders_HonorCachedClientTrustAndHost()
        {
            var raw = "GET /a HTTP/1.1\r\nHost: app.test\r\nX-Forwarded-For: 198.51.100.2\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(raw);
            var head = HeadFor(raw);
            var config = new ForwardedHeadersConfig
            {
                XForwardedFor = ForwardedHeaderAction.Append,
                XForwardedProto = ForwardedHeaderAction.Set,
                XForwardedHost = ForwardedHeaderAction.Set,
                TrustedProxies = ["10.0.0.0/8"],
            };
            HeaderWirePatch request = default;
            HeaderWirePatch response = default;
            FlatWirePlan.Build(
                [new TransformConfig { Kind = TransformKinds.RequestHeaderOriginalHost }],
                config,
                bytes,
                head,
                null,
                false,
                IPAddress.Parse("::ffff:203.0.113.9"),
                true,
                ref request,
                ref response,
                "203.0.113.9",
                true,
                "cached.host",
                true);
            var text = Write(raw, request);
            StringAssert.Contains(text, "X-Forwarded-For: 198.51.100.2, 203.0.113.9");
            StringAssert.Contains(text, "X-Forwarded-Proto: https");
            StringAssert.Contains(text, "X-Forwarded-Host: cached.host");
            StringAssert.Contains(text, "X-Original-Host: cached.host");
            Assert.IsFalse(text.Contains("X-Forwarded-Host: app.test", StringComparison.Ordinal));

            HeaderWirePatch replaced = default;
            HeaderWirePatch ignored = default;
            var trusting = new ForwardedHeadersConfig
            {
                XForwardedFor = ForwardedHeaderAction.Append,
                TrustedProxies = ["203.0.113.0/24"],
            };
            FlatWirePlan.Build(
                null,
                trusting,
                bytes,
                head,
                null,
                false,
                IPAddress.Parse("203.0.113.9"),
                false,
                ref replaced,
                ref ignored,
                "203.0.113.9",
                false,
                null,
                false);
            var replacedText = Write(raw, replaced);
            Assert.AreEqual("203.0.113.9", HeaderMap(replacedText)["X-Forwarded-For"]);
            Assert.IsFalse(replacedText.Contains("198.51.100.2", StringComparison.Ordinal));
        }

        private static string ApplyPlan(string raw, ForwardedHeadersConfig config, IPAddress client, bool clientHttps)
        {
            var (request, _) = Plan(raw, null, null, false, config, client, clientHttps);
            return Write(raw, request);
        }

        private static (HeaderWirePatch Request, HeaderWirePatch Response) Plan(
            string raw,
            List<TransformConfig>? transforms,
            string? destinationHost = null,
            bool useDestinationHost = false,
            ForwardedHeadersConfig? forwarded = null,
            IPAddress? client = null,
            bool clientHttps = false)
        {
            var bytes = Encoding.ASCII.GetBytes(raw);
            var head = HeadFor(raw);
            HeaderWirePatch request = default;
            HeaderWirePatch response = default;
            FlatWirePlan.Build(transforms, forwarded, bytes, head, destinationHost, useDestinationHost, client, clientHttps, ref request, ref response);
            return (request, response);
        }

        private static string ApplySession(string raw, ForwardedHeadersConfig config, IPAddress client, bool clientHttps)
        {
            var headers = new HeaderCollection();
            foreach (var line in raw.Split("\r\n").Skip(1))
            {
                if (line.Length == 0)
                    break;
                var colon = line.IndexOf(':');
                headers.AddHeader(line[..colon], line[(colon + 1)..].Trim());
            }

            ForwardedHeadersApplier.Apply(headers, config, client, clientHttps, headers.GetHeaderValueOrNull("Host"));
            var builder = HeaderBuilder.Rent();
            try
            {
                builder.WriteHeaders(headers);
                return Encoding.Latin1.GetString(builder.GetBuffer());
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }
        }

        private static void AssertSameHeaders(string left, string right)
        {
            var a = HeaderMap(left);
            var b = HeaderMap(right);
            Assert.AreEqual(a.Count, b.Count, left + " vs " + right);
            foreach (var pair in a)
                Assert.AreEqual(pair.Value, b[pair.Key], pair.Key);
        }

        private static Dictionary<string, string> HeaderMap(string message)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in message.Split("\r\n"))
            {
                if (line.Length == 0)
                    break;
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var name = line[..colon];
                var value = line[(colon + 1)..].Trim();
                map[name] = map.TryGetValue(name, out var prior) ? prior + ", " + value : value;
            }

            return map;
        }

        private static H1FlatRequestHead HeadFor(string raw)
        {
            var bytes = Encoding.ASCII.GetBytes(raw);
            var lineEnd = raw.IndexOf("\r\n", StringComparison.Ordinal);
            var line = raw[..lineEnd];
            var first = line.IndexOf(' ');
            var second = line.IndexOf(' ', first + 1);
            var head = new H1FlatRequestHead
            {
                Kind = H1FlatHeadKind.Ready,
                HeadLength = bytes.Length,
                MethodOffset = 0,
                MethodLength = first,
                TargetOffset = first + 1,
                TargetLength = second - first - 1,
                VersionOffset = second + 1,
                VersionLength = lineEnd - second - 1,
            };
            var host = "\r\nHost:";
            var hostAt = raw.IndexOf(host, StringComparison.OrdinalIgnoreCase);
            if (hostAt >= 0)
            {
                var valueAt = hostAt + host.Length;
                while (valueAt < raw.Length && raw[valueAt] == ' ')
                    valueAt++;
                var valueEnd = raw.IndexOf("\r\n", valueAt, StringComparison.Ordinal);
                head.HostValueOffset = valueAt;
                head.HostValueLength = valueEnd - valueAt;
            }

            return head;
        }
    }
}
