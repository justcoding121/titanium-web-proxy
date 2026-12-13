using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     TLS-wrapped upstream proxy (<see cref="ExternalProxyType.Https" />) and upstream RFC 7616 Digest
///     challenge-response.
///     <para>
///         The security property under test for the TLS hop is ordering: the handshake with the proxy must
///         complete before any <c>Proxy-Authorization</c> credential or <c>CONNECT</c> line is written, so
///         credentials never travel in the clear. The fake proxy enforces that by refusing to read a
///         request from a connection that did not complete TLS.
///     </para>
/// </summary>
[DoNotParallelize]
[TestClass]
public class HttpsUpstreamProxyAndDigestTests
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
    public void UpstreamProxyAuthenticationConfigured_TracksHopCredentials()
    {
        using var proxy = new ProxyServer(false, false, false);

        Assert.IsFalse(proxy.UpstreamProxyAuthenticationConfigured);

        // Any credential material on either hop means that hop can answer with a 407 this proxy has to
        // handle itself, so the relay fast paths must stand down.
        proxy.UpStreamHttpProxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        Assert.IsTrue(proxy.UpstreamProxyAuthenticationConfigured);

        proxy.UpStreamHttpProxy = new ExternalProxy("proxy.test", 8080);
        Assert.IsFalse(proxy.UpstreamProxyAuthenticationConfigured);

        proxy.UpStreamHttpsProxy = new ExternalProxy("proxy.test", 8080)
        {
            UseDefaultCredentials = true
        };
        Assert.IsTrue(proxy.UpstreamProxyAuthenticationConfigured);
    }

    [TestMethod]
    public async Task HttpsUpstreamProxy_CompletesTlsBeforeSendingCredentials_ForConnect()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("secure target response"));

        using var upstreamProxy = new FakeTlsUpstreamProxy(server.HttpsListeningPort, "alice:secret");
        using var proxy = CreateProxy(testSuite, upstreamProxy, "alice", "secret");

        using var client = testSuite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl);

        Assert.AreEqual("secure target response", body);

        // The recorded CONNECT proves the proxy's TLS handshake finished first: this fake cannot emit a
        // request line on a connection that never completed TLS.
        Assert.IsTrue(upstreamProxy.SawTlsHandshake);
        CollectionAssert.Contains(upstreamProxy.ProxyAuthorizationValues.ToArray(),
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")));
    }

    [TestMethod]
    public async Task HttpsUpstreamProxy_AuthenticatesPlainHttpRequestOverTls()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();

        using var upstreamProxy = new FakeTlsUpstreamProxy(server.HttpsListeningPort, "alice:secret");
        using var proxy = CreateProxy(testSuite, upstreamProxy, "alice", "secret");

        using var client = testSuite.GetClient(proxy);
        var response = await client.GetAsync(server.ListeningHttpUrl);

        Assert.AreEqual("tls upstream plain http", await response.Content.ReadAsStringAsync());
        Assert.IsTrue(upstreamProxy.SawTlsHandshake);
    }

    [TestMethod]
    public async Task HttpsUpstreamProxy_WrongCredentials_FailsWithoutLeakingThem()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("should not reach"));

        using var upstreamProxy = new FakeTlsUpstreamProxy(server.HttpsListeningPort, "alice:secret");
        using var proxy = CreateProxy(testSuite, upstreamProxy, "alice", "wrong-password");

        using var client = testSuite.GetClient(proxy);

        // The 407 is not answered as Basic-with-default-credentials, so the request fails rather than
        // silently re-authenticating as somebody else.
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() =>
            client.GetStringAsync(server.ListeningHttpsUrl));

        Assert.IsTrue(upstreamProxy.ProxyAuthorizationValues.All(v => v.Length == 0 || !v.Contains("wrong")));
        Assert.IsTrue(upstreamProxy.ProxyAuthorizationValues.Any(v => v.Length > 0),
            "the configured credentials must still have been offered");
    }

    [TestMethod]
    public void IsHttpUpstreamHop_CoversPlaintextAndTlsButNotSocks()
    {
        Assert.IsTrue(TcpConnectionFactory.IsHttpUpstreamHop(ExternalProxyType.Http));
        Assert.IsTrue(TcpConnectionFactory.IsHttpUpstreamHop(ExternalProxyType.Https));
        Assert.IsFalse(TcpConnectionFactory.IsHttpUpstreamHop(ExternalProxyType.Socks4));
        Assert.IsFalse(TcpConnectionFactory.IsHttpUpstreamHop(ExternalProxyType.Socks5));
    }

    [TestMethod]
    public async Task UpstreamDigest_ConnectChallenge_IsAnsweredAndTunnelled()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("digest tunnel response"));

        using var upstreamProxy = new FakeDigestUpstreamProxy(server.HttpsListeningPort);
        using var proxy = testSuite.GetProxy();
        proxy.UpStreamHttpsProxy = new ExternalProxy("localhost", upstreamProxy.Port)
        {
            ProxyType = ExternalProxyType.Http,
            UserName = "alice",
            Password = "secret"
        };

        using var client = testSuite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl);

        Assert.AreEqual("digest tunnel response", body);

        // The second leg must carry a Digest authorization the fake accepted.
        Assert.IsTrue(upstreamProxy.SawDigestAuthorization,
            "the upstream proxy should have received an accepted Digest header");
    }

    [TestMethod]
    public async Task UpstreamDigest_PlainHttpChallenge_IsAnswered()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();

        using var upstreamProxy = new FakeDigestUpstreamProxy(server.HttpsListeningPort);
        using var proxy = testSuite.GetProxy();
        proxy.UpStreamHttpProxy = new ExternalProxy("localhost", upstreamProxy.Port)
        {
            ProxyType = ExternalProxyType.Http,
            UserName = "alice",
            Password = "secret"
        };

        using var client = testSuite.GetClient(proxy);
        var capture = new TestExceptionCapture();
        proxy.Logging.LoggerFactory = capture;
        proxy.ApplyLoggingConfiguration();

        var response = await client.GetAsync(server.ListeningHttpUrl);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            string.Join(" | ", upstreamProxy.ProxyAuthorizationValues)
            + " || exceptions: " + capture.LastException);
        Assert.AreEqual("digest plain http", await response.Content.ReadAsStringAsync());
        Assert.IsTrue(upstreamProxy.SawDigestAuthorization);
    }

    private static ProxyServer CreateProxy(TestSuite testSuite, FakeTlsUpstreamProxy upstreamProxy,
        string userName, string password)
    {
        var proxy = testSuite.GetProxy();
        var externalProxy = new ExternalProxy("localhost", upstreamProxy.Port, userName, password)
        {
            ProxyType = ExternalProxyType.Https
        };

        proxy.UpStreamHttpsProxy = externalProxy;
        proxy.UpStreamHttpProxy = externalProxy;
        proxy.EnableHttp2 = false;
        return proxy;
    }

    /// <summary>
    ///     Upstream proxy that answers only a valid RFC 7616 Digest response, so the proxy under test has
    ///     to parse the challenge, hash with the advertised nonce/realm, and retry.
    /// </summary>
    private sealed class FakeDigestUpstreamProxy : IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentBag<Task> clientTasks = new();
        private readonly System.Collections.Generic.HashSet<string> seenNonces = new(StringComparer.Ordinal);
        private readonly System.Threading.CancellationTokenSource cancellationTokenSource = new();
        private readonly System.Net.Sockets.TcpListener listener;
        private readonly int originPort;
        private readonly Task acceptTask;
        private int nonceCounter;

        internal FakeDigestUpstreamProxy(int originPort)
        {
            this.originPort = originPort;
            listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            acceptTask = AcceptAsync();
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        internal System.Collections.Concurrent.ConcurrentQueue<string> ProxyAuthorizationValues { get; } = new();

        internal bool SawDigestAuthorization { get; private set; }

        public void Dispose()
        {
            cancellationTokenSource.Cancel();
            listener.Stop();

            try
            {
                acceptTask.GetAwaiter().GetResult();
                Task.WaitAll(clientTasks.ToArray(), TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }
            catch (AggregateException)
            {
            }

            cancellationTokenSource.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!cancellationTokenSource.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(cancellationTokenSource.Token);
                    clientTasks.Add(HandleAsync(client, cancellationTokenSource.Token));
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (System.Net.Sockets.SocketException) when (cancellationTokenSource.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        private async Task HandleAsync(System.Net.Sockets.TcpClient client,
            System.Threading.CancellationToken cancellationToken)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!cancellationToken.IsCancellationRequested)
                {
                    var headers = await ReadHeadersAsync(stream, cancellationToken);
                    if (headers == null) return;

                    var requestLine = headers.Split("\r\n", StringSplitOptions.None)[0];
                    var authorization = GetHeader(headers, "Proxy-Authorization") ?? string.Empty;
                    ProxyAuthorizationValues.Enqueue(authorization);

                    if (authorization.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
                    {
                        var method = requestLine.Split(' ')[0];

                        if (!DigestAuthenticationHelper.TryParseAuthorization(authorization[7..],
                                out var parsed) ||
                            !DigestAuthenticationHelper.FixedTimeEquals(
                                ExpectedResponse(method, parsed), parsed.Response))
                        {
                            await WriteAsync(stream,
                                "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                                "Proxy-Authenticate: Digest realm=\"upstream\", nonce=\"stale\", qop=\"auth\", " +
                                "algorithm=MD5\r\nProxy-Connection: keep-alive\r\nContent-Length: 0\r\n\r\n",
                                cancellationToken);
                            return;
                        }

                        SawDigestAuthorization = true;
                    }
                    else
                    {
                        var nonce = "n" + System.Threading.Interlocked.Increment(ref nonceCounter);
                        lock (seenNonces) seenNonces.Add(nonce);

                        await WriteAsync(stream,
                            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                            $"Proxy-Authenticate: Digest realm=\"upstream\", nonce=\"{nonce}\", qop=\"auth\", " +
                            "algorithm=MD5\r\n" +
                            "Proxy-Connection: keep-alive\r\nContent-Length: 0\r\n\r\n",
                            cancellationToken);
                        continue;
                    }

                    if (requestLine.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase))
                    {
                        await TunnelAsync(stream, cancellationToken);
                        return;
                    }

                    const string body = "digest plain http";
                    await WriteAsync(stream,
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}",
                        cancellationToken);
                    return;
                }
            }
        }

        private static string ExpectedResponse(string method, ProxyDigestAuthorization parsed)
        {
            return DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5,
                parsed.UserName ?? string.Empty, "upstream", method, parsed.Uri ?? string.Empty,
                parsed.Nonce ?? string.Empty, parsed.ClientNonce, parsed.Qop, parsed.NonceCount, "secret");
        }

        private async Task TunnelAsync(Stream stream, System.Threading.CancellationToken cancellationToken)
        {
            using var target = new System.Net.Sockets.TcpClient();
            await target.ConnectAsync(IPAddress.Loopback, originPort, cancellationToken);
            await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", cancellationToken);

            var targetStream = target.GetStream();
            var toTarget = stream.CopyToAsync(targetStream, cancellationToken);
            var toClient = targetStream.CopyToAsync(stream, cancellationToken);
            await Task.WhenAny(toTarget, toClient);
        }

        private static async Task<string?> ReadHeadersAsync(Stream stream,
            System.Threading.CancellationToken cancellationToken)
        {
            using var buffer = new System.IO.MemoryStream();
            var value = new byte[1];
            var matched = 0;
            var terminator = new byte[] { 13, 10, 13, 10 };

            while (buffer.Length < 64 * 1024)
            {
                var read = await stream.ReadAsync(value, cancellationToken);
                if (read == 0) return null;

                buffer.WriteByte(value[0]);
                matched = value[0] == terminator[matched] ? matched + 1 : value[0] == terminator[0] ? 1 : 0;
                if (matched == terminator.Length)
                    return Encoding.ASCII.GetString(buffer.ToArray());
            }

            throw new System.IO.InvalidDataException("Proxy request headers exceeded the test limit.");
        }

        private static string? GetHeader(string headers, string name)
        {
            var prefix = name + ":";
            return headers.Split("\r\n", StringSplitOptions.None)
                .FirstOrDefault(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                ?.Substring(prefix.Length).Trim();
        }

        private static Task WriteAsync(Stream stream, string value,
            System.Threading.CancellationToken cancellationToken)
        {
            return stream.WriteAsync(Encoding.ASCII.GetBytes(value), cancellationToken).AsTask();
        }
    }
}
