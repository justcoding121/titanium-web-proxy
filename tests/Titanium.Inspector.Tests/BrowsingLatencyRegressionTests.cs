using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Passive Decrypt-on browsing must not scan the OS process table or store-and-forward
/// known-length bodies on the proxy hot path.
/// </summary>
[TestClass]
public class BrowsingLatencyRegressionTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [TestMethod]
    public void ProcessNameCache_DoesNotBlockConnectAndSkipsRepeatedNameLookup()
    {
        using var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        var queries = 0;
        interception.ProcessNameQuery = pid =>
        {
            Interlocked.Increment(ref queries);
            return pid == 4242 ? "browser" : null;
        };

        var stamp = typeof(InterceptionService).GetMethod("StampClientProcess", PrivateInstance)!;
        var apply = typeof(InterceptionService).GetMethod("ApplyResolvedProcess", PrivateInstance)!;
        var workType = typeof(InterceptionService).GetNestedType("ProcessResolveWork", BindingFlags.NonPublic)!;

        var entered = 0;
        using var gate = new ManualResetEventSlim(false);
        var blocking = new Lazy<int>(() =>
        {
            Interlocked.Increment(ref entered);
            if (!gate.Wait(TimeSpan.FromSeconds(2)))
            {
                throw new TimeoutException("hot path blocked on an unresolved process id");
            }

            return 1;
        });
        var connect = new SessionSnapshot { Id = 1, ConnectionId = 77, Method = "CONNECT", IsTunnel = true };
        var elapsed = Stopwatch.StartNew();
        stamp.Invoke(interception, [connect, blocking]);
        elapsed.Stop();

        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromMilliseconds(200), $"CONNECT stamp blocked for {elapsed.Elapsed}");
        Assert.AreEqual(0, entered, "unresolved PID must be queued, not evaluated on CONNECT");
        Assert.IsFalse(blocking.IsValueCreated);
        Assert.AreEqual(0, queries);
        Assert.AreEqual(0, connect.ProcessId);

        var first = new SessionSnapshot { Id = 2, ConnectionId = 77 };
        var resolved = new Lazy<int>(() => 4242);
        apply.Invoke(interception, [Activator.CreateInstance(workType, first, resolved)!]);
        Assert.AreEqual(1, queries);
        Assert.AreEqual(4242, first.ProcessId);
        Assert.AreEqual("browser", first.ProcessName);

        apply.Invoke(interception, [Activator.CreateInstance(workType, first, resolved)!]);
        Assert.AreEqual(1, queries, "a cached process name must not query the process again");

        var secondEntered = 0;
        var second = new SessionSnapshot { Id = 3, ConnectionId = 77, Method = "GET" };
        var secondLazy = new Lazy<int>(() =>
        {
            Interlocked.Increment(ref secondEntered);
            return 9999;
        });
        stamp.Invoke(interception, [second, secondLazy]);
        Assert.AreEqual(0, secondEntered, "a connection with a cached PID must not scan on BeforeRequest");
        Assert.IsFalse(secondLazy.IsValueCreated);
        Assert.AreEqual(1, queries);
        Assert.AreEqual(4242, second.ProcessId);
        Assert.AreEqual("browser", second.ProcessName);
        gate.Set();
    }

    [TestMethod]
    public void OwnDecryptCheck_StampsProcessNameWithoutBlockingLookup()
    {
        using var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        var queries = 0;
        interception.ProcessNameQuery = _ =>
        {
            Interlocked.Increment(ref queries);
            return "should-not-run";
        };

        var stamp = typeof(InterceptionService).GetMethod("StampClientProcess", PrivateInstance)!;
        var expected = Process.GetCurrentProcess().ProcessName;
        var lookedUp = 0;
        var blocking = new Lazy<int>(() =>
        {
            Interlocked.Increment(ref lookedUp);
            throw new InvalidOperationException("lookup raced");
        });

        var probe = new SessionSnapshot
        {
            Id = 1,
            ConnectionId = 9,
            Method = "GET",
            Url = "https://example.com/",
            Host = "example.com",
            IsInternalProbe = true,
        };
        stamp.Invoke(interception, [probe, blocking]);
        Assert.AreEqual(0, lookedUp, "the decrypt-check header must not scan the TCP table");
        Assert.IsFalse(blocking.IsValueCreated);
        Assert.AreEqual(0, queries);
        Assert.AreEqual(Environment.ProcessId, probe.ProcessId);
        Assert.AreEqual(expected, probe.ProcessName);

        var connect = new SessionSnapshot
        {
            Id = 2,
            ConnectionId = 10,
            Method = "CONNECT",
            Url = "example.com:443",
            Host = "example.com",
            IsTunnel = true,
        };
        var connectLazy = new Lazy<int>(() =>
        {
            Interlocked.Increment(ref lookedUp);
            return 0;
        });
        stamp.Invoke(interception, [connect, connectLazy]);
        Assert.AreEqual(0, lookedUp);
        Assert.IsFalse(connectLazy.IsValueCreated);
        Assert.AreEqual(0, connect.ProcessId, "a user CONNECT to example.com is not Inspector's check");
        Assert.IsNull(connect.ProcessName);

        interception.NoteOwnProbeActive(true);
        try
        {
            var other = new SessionSnapshot
            {
                Id = 3,
                ConnectionId = 11,
                Method = "CONNECT",
                Url = "other.test:443",
                Host = "other.test",
                IsTunnel = true,
            };
            var otherLazy = new Lazy<int>(() =>
            {
                Interlocked.Increment(ref lookedUp);
                return 0;
            });
            stamp.Invoke(interception, [other, otherLazy]);
            Assert.AreEqual(0, lookedUp);
            Assert.AreEqual(0, other.ProcessId);

            var browser = new SessionSnapshot
            {
                Id = 4,
                ConnectionId = 12,
                Method = "CONNECT",
                Url = "example.com:443",
                Host = "example.com",
                IsTunnel = true,
            };
            var browserPid = new Lazy<int>(() => 4242);
            _ = browserPid.Value;
            stamp.Invoke(interception, [browser, browserPid]);
            Assert.AreEqual(4242, browser.ProcessId, "a resolved foreign PID must stay the client's");
            Assert.IsNull(browser.ProcessName);
            Assert.AreEqual(0, queries);

            stamp.Invoke(interception, [connect, connectLazy]);
            Assert.AreEqual(0, lookedUp, "the in-flight decrypt check must not scan the TCP table");
            Assert.IsFalse(connectLazy.IsValueCreated);
            Assert.AreEqual(Environment.ProcessId, connect.ProcessId);
            Assert.AreEqual(expected, connect.ProcessName);
        }
        finally
        {
            interception.NoteOwnProbeActive(false);
        }

        var local = new SessionSnapshot { Id = 5, ConnectionId = 13, Url = "https://other.test/" };
        var localPid = new Lazy<int>(() => Environment.ProcessId);
        _ = localPid.Value;
        stamp.Invoke(interception, [local, localPid]);
        Assert.AreEqual(0, queries, "this process's name is cached and must not be queried again");
        Assert.AreEqual(Environment.ProcessId, local.ProcessId);
        Assert.AreEqual(expected, local.ProcessName);
    }

    [TestMethod]
    public void PassiveBrowsing_DoesNotRequireBufferedBodies()
    {
        using var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
            ThrottleProfile = NetworkThrottle.None,
        };
        var needsRequest = typeof(InterceptionService).GetMethod("NeedsBufferedRequestBody", PrivateInstance)!;
        var needsResponse = typeof(InterceptionService).GetMethod("NeedsBufferedResponseBody", PrivateInstance)!;
        var (proxy, session, cts) = CreateBareSession();
        using var _proxy = proxy;
        using var _cts = cts;
        using var _session = session;

        Assert.IsFalse((bool)needsRequest.Invoke(interception, [session])!);
        Assert.IsFalse((bool)needsResponse.Invoke(interception, [session])!);

        interception.Breakpoints = new BreakpointViewModel { Enabled = true };
        Assert.IsTrue((bool)needsRequest.Invoke(interception, [session])!);
        Assert.IsFalse((bool)needsResponse.Invoke(interception, [session])!);

        interception.BreakpointOnResponse = true;
        Assert.IsTrue((bool)needsResponse.Invoke(interception, [session])!);

        interception.Breakpoints.Enabled = false;
        interception.BreakpointOnResponse = false;
        interception.ScriptOnResponse = "set-header X-Inspect: 1";
        Assert.IsTrue((bool)needsResponse.Invoke(interception, [session])!);
        interception.ScriptOnResponse = "# comment only";
        Assert.IsFalse((bool)needsResponse.Invoke(interception, [session])!);

        interception.ThrottleProfile = NetworkThrottle.LTE;
        Assert.IsTrue((bool)needsRequest.Invoke(interception, [session])!);
        Assert.IsTrue((bool)needsResponse.Invoke(interception, [session])!);
        interception.ThrottleProfile = NetworkThrottle.None;
        Assert.IsFalse((bool)needsResponse.Invoke(interception, [session])!);

        var auto = new AutoResponderViewModel { Enabled = true };
        auto.Rules.Add(new AutoResponderRule
        {
            Enabled = true,
            MatchUrl = "*",
            GraphQlOperationName = "GetUser",
            StatusCode = 200,
            Body = "{}",
        });
        interception.AutoResponder = auto;
        Assert.IsTrue((bool)needsRequest.Invoke(interception, [session])!);
    }

    [TestMethod]
    public async Task PassiveCapture_KnownLengthResponse_StreamsHeadersAndKeepsPreview()
    {
        var body = "preview-body-ok"u8.ToArray();
        var clock = new Stopwatch();
        var headerSentMs = 0L;
        var bodySentMs = 0L;
        using var origin = DelayedBodyOrigin.Start(body, TimeSpan.FromMilliseconds(1500), clock, ms => headerSentMs = ms, ms => bodySentMs = ms);
        using var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
            DecryptHttps = true,
            Capturing = true,
            ThrottleProfile = NetworkThrottle.None,
        };
        SessionSnapshot? snap = null;
        interception.SessionCaptured += (_, s) => snap = s;
        interception.SessionUpdated += (_, s) => snap = s;
        await interception.StartAsync(IPAddress.Loopback, 0);
        try
        {
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{interception.BoundPort}"),
                UseProxy = true,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            clock.Start();
            using var response = await http.GetAsync(
                $"http://127.0.0.1:{origin.Port}/page",
                HttpCompletionOption.ResponseHeadersRead);
            var headersSeenMs = clock.ElapsedMilliseconds;

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var received = await response.Content.ReadAsByteArrayAsync();
            var doneMs = clock.ElapsedMilliseconds;
            Assert.IsTrue(
                headersSeenMs - headerSentMs < 400,
                $"headers waited for the body (client {headersSeenMs} ms, origin headers {headerSentMs} ms, origin body {bodySentMs} ms, done {doneMs} ms)");
            Assert.IsTrue(
                doneMs - headersSeenMs > 800,
                $"body was already finished when headers arrived (client {headersSeenMs} ms, origin headers {headerSentMs} ms, origin body {bodySentMs} ms, done {doneMs} ms)");
            CollectionAssert.AreEqual(body, received);

            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (snap?.ResponseBodyBytes is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.IsNotNull(snap);
            Assert.AreEqual(BodyCaptureState.Complete, snap!.ResponseBodyCapture);
            CollectionAssert.AreEqual(body, snap.ResponseBodyBytes);
            Assert.AreEqual("preview-body-ok", snap.ResponseBodyText);
        }
        finally
        {
            interception.EnsureShutdown();
        }
    }

    private static (ProxyServer Proxy, SessionEventArgs Session, CancellationTokenSource Cts) CreateBareSession()
    {
        var proxy = new ProxyServer(userTrustRootCertificate: false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        var session = new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
        session.HttpClient.Request.Method = "GET";
        return (proxy, session, cts);
    }

    private sealed class DelayedBodyOrigin : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public int Port { get; }

        private DelayedBodyOrigin(TcpListener listener, int port)
        {
            _listener = listener;
            Port = port;
        }

        public static DelayedBodyOrigin Start(
            byte[] body,
            TimeSpan bodyDelay,
            Stopwatch clock,
            Action<long> headerSent,
            Action<long> bodySent)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var origin = new DelayedBodyOrigin(listener, port);
            _ = Task.Run(() => origin.ServeAsync(body, bodyDelay, clock, headerSent, bodySent));
            return origin;
        }

        private async Task ServeAsync(
            byte[] body,
            TimeSpan bodyDelay,
            Stopwatch clock,
            Action<long> headerSent,
            Action<long> bodySent)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                client.NoDelay = true;
                using var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = 0;
                while (read < 4 || !HeaderDone(buffer, read))
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(read), _cts.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    read += n;
                    if (read == buffer.Length)
                    {
                        return;
                    }
                }

                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/plain\r\n" +
                    $"Content-Length: {body.Length}\r\n" +
                    "Connection: close\r\n" +
                    "\r\n");
                await stream.WriteAsync(header, _cts.Token);
                await stream.FlushAsync(_cts.Token);
                headerSent(clock.ElapsedMilliseconds);
                await Task.Delay(bodyDelay, _cts.Token);
                await stream.WriteAsync(body, _cts.Token);
                bodySent(clock.ElapsedMilliseconds);
                await stream.FlushAsync(_cts.Token);
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
                // listener stopped
            }
            catch (IOException)
            {
                // client closed after the response
            }
        }

        private static bool HeaderDone(byte[] buffer, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    return true;
                }
            }

            return false;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
