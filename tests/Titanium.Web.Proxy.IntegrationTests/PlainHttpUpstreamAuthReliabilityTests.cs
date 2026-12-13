using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Phase 1 plain-HTTP upstream-proxy 407 handling: a challenge that arrives with
///     <c>Connection: close</c> must not be answered on the dead socket, and a multi-leg
///     (<c>&gt;2</c> round) Negotiate continuation must be carried to completion on one socket.
/// </summary>
[DoNotParallelize]
[TestClass]
public class PlainHttpUpstreamAuthReliabilityTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassSetup(TestContext _)
    {
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
    }

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup()
    {
        sharedServer?.Dispose();
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task PlainHttp407_WithConnectionClose_ReconnectsInsteadOfReusingDeadSocket()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("after-reconnect"));

        using var upstream = new ScriptedUpstreamProxy
        {
            // First leg: challenge, then the upstream closes the socket with it.
            Legs =
            {
                new UpstreamLeg("Negotiate", ClosesConnection: true),
                // Second leg must arrive on a NEW connection, re-starting the initial exchange.
                new UpstreamLeg("OK", ClosesConnection: false)
            }
        };

        var proxy = testSuite.GetProxy();
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstream.Port)
        {
            UseDefaultCredentials = true
        };
        proxy.EnableWinAuth = true;
        proxy.UpstreamProxyWinAuthTokenGenerator = (_, _, challenge, _) =>
            challenge == null ? " t1" : " t2";

        using var client = testSuite.GetClient(proxy);
        var response = await client.GetAsync(server.ListeningHttpUrl);
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            "captured Proxy-Authorization: " + string.Join(" | ", upstream.AuthorizationValues));
        Assert.AreEqual("authenticated-ok", body);

        // The retry re-ran the initial leg: it did NOT replay a continuation token on the new socket.
        CollectionAssert.AreEqual(new[] { string.Empty, "Negotiate t1" },
            upstream.AuthorizationValues.ToArray());

        Assert.IsTrue(upstream.ConnectionCount >= 2,
            "the 407 announced Connection: close, so a fresh socket was required");
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task PlainHttp407_MultiLegNegotiate_ContinuesBeyondTwoRounds()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("multi-leg-ok"));

        using var upstream = new ScriptedUpstreamProxy
        {
            // Three consecutive challenges, each carrying a token: an initial challenge plus two
            // continuations. The old state machine capped the handshake at the second round.
            Legs =
            {
                new UpstreamLeg("Negotiate", ClosesConnection: false),
                new UpstreamLeg("Negotiate s2", ClosesConnection: false),
                new UpstreamLeg("Negotiate s3", ClosesConnection: false),
                new UpstreamLeg("OK", ClosesConnection: false)
            }
        };

        var proxy = testSuite.GetProxy();
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstream.Port)
        {
            UseDefaultCredentials = true
        };
        proxy.EnableWinAuth = true;

        // The default cap (3 rounds) is exactly what stops a >2-leg continuation, so raise it for
        // this test: the point here is that a long continuation can COMPLETE, not that it is capped.
        proxy.ResourceLimits = proxy.ResourceLimits.WithAuthenticationBounds(
            maxAuthChallengeRounds: 10,
            maxUpstreamProxyAuthenticationAttempts: 10,
            maxWinAuthTokenBytes: 12288);

        // Echo the server token back so each leg is distinguishable in the capture.
        proxy.UpstreamProxyWinAuthTokenGenerator = (_, _, challenge, _) =>
            challenge == null ? " t1" : $" {challenge}-out";

        using var client = testSuite.GetClient(proxy);
        var response = await client.GetAsync(server.ListeningHttpUrl);
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            "captured Proxy-Authorization: " + string.Join(" | ", upstream.AuthorizationValues));
        Assert.AreEqual("authenticated-ok", body);

        CollectionAssert.AreEqual(
            new[] { string.Empty, "Negotiate t1", "Negotiate s2-out", "Negotiate s3-out" },
            upstream.AuthorizationValues.ToArray());

        // Every leg of a connection-oriented handshake must stay on one socket.
        Assert.AreEqual(1, upstream.ConnectionCount,
            "a Negotiate continuation is only valid on the socket the context was built on");
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task PlainHttp407_ExceedingRoundCap_StopsAndReportsFailure()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(ctx => ctx.Response.WriteAsync("should not be reached"));

        var legs = new System.Collections.Generic.List<UpstreamLeg>();
        // Far more challenges than MaxAuthChallengeRounds (3) so the cap must engage.
        for (var i = 0; i < 8; i++)
            legs.Add(new UpstreamLeg("Negotiate next", ClosesConnection: false));
        using var upstream = new ScriptedUpstreamProxy();
        upstream.Legs.AddRange(legs);

        var proxy = testSuite.GetProxy();
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstream.Port)
        {
            UseDefaultCredentials = true
        };
        proxy.EnableWinAuth = true;
        proxy.UpstreamProxyWinAuthTokenGenerator = (_, _, _, _) => " tok";

        // A raw single request: HttpClient retries a 407 on its own, which would multiply the
        // handshake legs across separate sessions and hide whether one session is bounded.
        var response = await SendRawGetAsync(proxy.ProxyEndPoints[0].Port, server.ListeningHttpUrl);

        StringAssert.StartsWith(response, "HTTP/1.1 407", "the cap must end the handshake, not loop");
        Assert.IsTrue(upstream.AuthorizationValues.Count <= 4,
            $"round cap must bound one session's handshake, saw {upstream.AuthorizationValues.Count} legs");
    }

    /// <summary>Sends one absolute-form GET through the proxy and returns the raw response head.</summary>
    private static async Task<string> SendRawGetAsync(int proxyPort, string url)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        using var stream = client.GetStream();

        var request = $"GET {url}/ HTTP/1.1\r\nHost: localhost\r\nProxy-Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var read = await stream.ReadAsync(buffer, cts.Token);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    // -------------------------------------------------------------------------------------

    private sealed record UpstreamLeg(string Reply, bool ClosesConnection);

    /// <summary>
    ///     Scripted upstream HTTP proxy: replays one scripted leg per request, asserting the
    ///     <c>Proxy-Authorization</c> value it receives, and records what it saw.
    /// </summary>
    private sealed class ScriptedUpstreamProxy : IDisposable
    {
        private static readonly byte[] HeaderTerminator = { 13, 10, 13, 10 };

        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptTask;
        private int connectionCount;
        private int legIndex;

        internal ScriptedUpstreamProxy()
        {
            listener.Start();
            acceptTask = AcceptAsync();
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        internal System.Collections.Generic.List<UpstreamLeg> Legs { get; } = new();

        internal ConcurrentQueue<string> AuthorizationValues { get; } = new();

        internal int ConnectionCount => Volatile.Read(ref connectionCount);

        private async Task AcceptAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                catch (Exception)
                {
                    return;
                }

                Interlocked.Increment(ref connectionCount);
                _ = ServeAsync(client);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!cts.IsCancellationRequested)
                {
                    var headers = await ReadHeadersAsync(stream);
                    if (headers == null) return;

                    var authorization = GetHeader(headers, "Proxy-Authorization") ?? string.Empty;
                    AuthorizationValues.Enqueue(authorization);

                    var index = Interlocked.Increment(ref legIndex) - 1;
                    var leg = index < Legs.Count
                        ? Legs[index]
                        : new UpstreamLeg("Negotiate overflow", ClosesConnection: false);

                    if (leg.Reply == "OK")
                    {
                        const string body = "authenticated-ok";
                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: " + body.Length +
                                                 "\r\nConnection: close\r\n\r\n" + body);
                        return;
                    }

                    var close = leg.ClosesConnection;
                    await WriteAsync(stream,
                        "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                        $"Proxy-Authenticate: {leg.Reply}\r\n" +
                        (close ? "Connection: close\r\n" : "Connection: keep-alive\r\n") +
                        "Content-Length: 0\r\n\r\n");

                    if (close) return;
                }
            }
        }

        private static async Task<string?> ReadHeadersAsync(NetworkStream stream)
        {
            var buffer = new MemoryStream();
            var matched = 0;
            var one = new byte[1];

            while (buffer.Length < 64 * 1024)
            {
                var read = await stream.ReadAsync(one);
                if (read == 0) return null;

                buffer.WriteByte(one[0]);
                matched = one[0] == HeaderTerminator[matched] ? matched + 1
                    : one[0] == HeaderTerminator[0] ? 1 : 0;
                if (matched == HeaderTerminator.Length) return Encoding.ASCII.GetString(buffer.ToArray());
            }

            throw new InvalidDataException("upstream request headers exceeded the test limit");
        }

        private static string? GetHeader(string headers, string name)
        {
            var prefix = name + ":";
            foreach (var line in headers.Split("\r\n", StringSplitOptions.None))
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(prefix.Length).Trim();
            return null;
        }

        private static Task WriteAsync(NetworkStream stream, string value) =>
            stream.WriteAsync(Encoding.ASCII.GetBytes(value)).AsTask();

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            try
            {
                acceptTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // shutdown
            }

            cts.Dispose();
        }
    }
}
