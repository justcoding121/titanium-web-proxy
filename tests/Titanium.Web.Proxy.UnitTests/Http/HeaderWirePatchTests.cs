using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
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
            CollectionAssert.AreEqual(new[] { "b" }, seen.ToArray());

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
