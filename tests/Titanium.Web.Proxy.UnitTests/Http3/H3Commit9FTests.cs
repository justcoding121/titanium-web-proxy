#pragma warning disable TWP001
#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Quic;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
[DoNotParallelize]
public sealed class H3Commit9FTests
{
    [TestMethod]
    public void AuthorityCacheHitsMissesPortsIpv6AndHuffman()
    {
        var cache = new Http3AuthorityCache();
        Assert.AreEqual(string.Empty, Http3AuthorityCache.HostOf(string.Empty));
        Assert.AreEqual("example.com", Http3AuthorityCache.HostOf("example.com"));
        Assert.AreEqual("example.com", Http3AuthorityCache.HostOf("example.com:443"));
        Assert.AreEqual("example.com:abc", Http3AuthorityCache.HostOf("example.com:abc"));
        Assert.AreEqual("::1", Http3AuthorityCache.HostOf("[::1]"));
        Assert.AreEqual("::1", Http3AuthorityCache.HostOf("[::1]:8443"));
        Assert.AreEqual("[", Http3AuthorityCache.HostOf("["));

        byte[] plain = "example.com:443"u8.ToArray();
        List<(string Name, string Value)> first = DecodeAuthority(AuthorityBlock(plain, huffman: false), cache);
        Assert.AreEqual("example.com:443", Value(first));
        Assert.IsTrue(cache.TryGetHost(Value(first), out string host));
        Assert.AreEqual("example.com", host);
        string firstAuthority = Value(first);

        List<(string Name, string Value)> second = DecodeAuthority(AuthorityBlock(plain, huffman: false), cache);
        Assert.IsTrue(ReferenceEquals(firstAuthority, Value(second)));
        Assert.IsTrue(cache.TryResolve(plain, false, out string resolved, out string resolvedHost));
        Assert.IsTrue(ReferenceEquals(firstAuthority, resolved));
        Assert.AreEqual("example.com", resolvedHost);

        byte[] changed = "other.example:9"u8.ToArray();
        List<(string Name, string Value)> third = DecodeAuthority(AuthorityBlock(changed, huffman: false), cache);
        Assert.AreEqual("other.example:9", Value(third));
        Assert.IsFalse(ReferenceEquals(firstAuthority, Value(third)));
        Assert.IsFalse(cache.TryResolve(plain, false, out _, out _));
        Assert.IsTrue(cache.TryGetHost(Value(third), out string changedHost));
        Assert.AreEqual("other.example", changedHost);

        byte[] v6 = "[::1]:8443"u8.ToArray();
        List<(string Name, string Value)> v6Fields = DecodeAuthority(AuthorityBlock(v6, huffman: true), cache);
        Assert.AreEqual("[::1]:8443", Value(v6Fields));
        Assert.IsTrue(cache.TryGetHost(Value(v6Fields), out string v6Host));
        Assert.AreEqual("::1", v6Host);
        List<(string Name, string Value)> v6Again = DecodeAuthority(AuthorityBlock(v6, huffman: true), cache);
        Assert.IsTrue(ReferenceEquals(Value(v6Fields), Value(v6Again)));
        Assert.IsFalse(cache.TryResolve(v6, false, out _, out _));

        List<(string Name, string Value)> empty = DecodeAuthority(AuthorityBlock(Array.Empty<byte>(), huffman: false), cache);
        Assert.AreEqual(string.Empty, Value(empty));
        List<(string Name, string Value)> emptyAgain = DecodeAuthority(AuthorityBlock(Array.Empty<byte>(), huffman: false), cache);
        Assert.IsTrue(ReferenceEquals(Value(empty), Value(emptyAgain)));

        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        Http3OriginBridge.FlatOriginTarget target = Http3OriginBridge.ResolveFlatOriginTarget(ep, Value(v6Fields), false, cache);
        Assert.AreEqual("::1", target.Host);
        Assert.AreEqual(8443, target.Port);
        Http3OriginBridge.FlatOriginTarget plainTarget = Http3OriginBridge.ResolveFlatOriginTarget(ep, "example.com", false);
        Assert.AreEqual("example.com", plainTarget.Host);
        Assert.AreEqual(80, plainTarget.Port);
    }

    [TestMethod]
    public void FlatOriginTokenSkipsAPrivateSourceUntilATimeoutIsConfigured()
    {
        Assert.IsFalse(Http3OriginBridge.FlatOriginTimeoutActive(0, 0, 0));
        Assert.IsFalse(Http3OriginBridge.FlatOriginTimeoutActive(Timeout.Infinite, 0, -1));
        Assert.IsTrue(Http3OriginBridge.FlatOriginTimeoutActive(2, 0, 0));
        Assert.AreEqual(0, Http3OriginBridge.FlatOriginTimeoutMilliseconds(0, 0, 0));
        Assert.AreEqual(2000, Http3OriginBridge.FlatOriginTimeoutMilliseconds(5, 2, 9));
        Assert.AreEqual(CancellationToken.None, Http3OriginBridge.SharedFlatReadToken(CancellationToken.None));

        using var caller = new CancellationTokenSource();
        Assert.IsTrue(Http3OriginBridge.SharedFlatReadToken(caller.Token).CanBeCanceled);

        using var proxy = new ProxyServer(false, false, false);
        proxy.RequestTimeoutSeconds = 30;
        proxy.IdleReadTimeoutSeconds = 2;
        proxy.ResponseHeaderTimeoutSeconds = 0;
        CancellationTokenSource rented = Http3OriginBridge.BindFlatOriginTimeout(proxy, caller.Token, out CancellationToken token, out CancellationTokenRegistration link);
        try
        {
            Assert.IsTrue(token.CanBeCanceled);
            caller.Cancel();
            Assert.IsTrue(token.IsCancellationRequested);
        }
        finally
        {
            link.Dispose();
            proxy.ReturnSessionCancellation(rented);
        }
    }

    [TestMethod]
    public async Task FlatForwardSharesTheCallerTokenAndStillCancels()
    {
        var ok = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[1024];
            _ = await ReadHeadersAsync(stream, buffer);
            await stream.WriteAsync(ok);
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            var authority = $"127.0.0.1:{port}";
            var cache = new Http3AuthorityCache();
            cache.Remember(Encoding.ASCII.GetBytes(authority), false, authority);
            var qpack = new QpackContext(0) { AuthorityCache = cache };
            using var sink = new MemoryStream();
            var respond = new Http3QuicStream(sink, requiresExplicitFlush: false);
            var created = false;
            Http3OriginBridge.FlatTcpResult flat = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", authority, "/", false, new List<(string, string)>(), null,
                proxy, NullLogger.Instance, CancellationToken.None, qpack, Client(proxy, port), Auth(proxy, port),
                respond, (_, _) => created = true);
            Assert.IsFalse(created);
            Assert.AreEqual(default, flat);
            Assert.IsTrue(sink.Length > 0);
            Assert.IsTrue(cache.TryGetHost(authority, out string host));
            Assert.AreEqual("127.0.0.1", host);
            await served.WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task FlatForwardWithATimeoutCancelsThroughTheLinkedSource()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[1024];
                _ = await ReadHeadersAsync(stream, buffer);
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // The client side of this stall is cancelled by the test.
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            proxy.RequestTimeoutSeconds = 30;
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var caller = new CancellationTokenSource();
            using var sink = new MemoryStream();
            var respond = new Http3QuicStream(sink, requiresExplicitFlush: false);
            var created = false;
            ValueTask<Http3OriginBridge.FlatTcpResult> forward = Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/", false, new List<(string, string)>(), null,
                proxy, NullLogger.Instance, caller.Token, null, Client(proxy, port), Auth(proxy, port),
                respond, (_, _) => created = true);
            await Task.Delay(50);
            caller.Cancel();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () => await forward);
            Assert.IsTrue(created);
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task FlatForwardWithATimeoutRecordsTheStreamClosed()
    {
        var ok = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[1024];
            _ = await ReadHeadersAsync(stream, buffer);
            await stream.WriteAsync(ok);
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            proxy.RequestTimeoutSeconds = 5;
            proxy.IdleReadTimeoutSeconds = 5;
            var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
            using var sink = new MemoryStream();
            var respond = new Http3QuicStream(sink, requiresExplicitFlush: false);
            var created = false;
            Http3OriginBridge.FlatTcpResult flat = await Http3OriginBridge.ForwardOverTcpFlatAsync(
                ep, "GET", $"127.0.0.1:{port}", "/", false, new List<(string, string)>(), null,
                proxy, NullLogger.Instance, CancellationToken.None, null, Client(proxy, port), Auth(proxy, port),
                respond, (_, _) => created = true);
            Assert.IsTrue(created);
            Assert.AreEqual(default, flat);
            Assert.IsTrue(sink.Length > 0);
            await served.WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    public async Task ManagedAcceptReturnsAQueuedStreamAndWaitsForTheNext()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        var http = new ManagedHttp3Connection(server);
        ManagedQuicStream queued = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await queued.WriteAsync("q"u8.ToArray(), cancel.Token);
        await Task.Delay(200, cancel.Token);
        ValueTask<Http3QuicStream> immediate = http.AcceptInboundStreamAsync(CancellationToken.None);
        Assert.IsTrue(immediate.IsCompletedSuccessfully);
        Http3QuicStream first = immediate.Result;
        Assert.AreEqual(QuicStreamType.Bidirectional, first.Type);

        ValueTask<Http3QuicStream> waiting = http.AcceptInboundStreamAsync(CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);
        ManagedQuicStream next = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        await next.WriteAsync("n"u8.ToArray(), cancel.Token);
        Http3QuicStream second = await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(QuicStreamType.Unidirectional, second.Type);
    }

    [TestMethod]
    public async Task BackgroundValueTasksDrainOnExit()
    {
        var work = new Http2PendingWork();
        Http3Connection.TrackBackground(work, () => Completed(work));
        Assert.IsTrue(work.IsEmpty);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Http3Connection.TrackBackground(work, () => Hold(work, gate.Task));
        Assert.IsFalse(work.IsEmpty);
        gate.SetResult();
        await work.DrainAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(work.IsEmpty);

        Http3Connection.TrackBackground(work, () => Boom(work));
        await work.DrainAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(work.IsEmpty);
    }

    private static async ValueTask Completed(Http2PendingWork work)
    {
        try
        {
            await Task.CompletedTask;
        }
        finally
        {
            work.Exit();
        }
    }

    private static async ValueTask Hold(Http2PendingWork work, Task gate)
    {
        try
        {
            await gate;
        }
        finally
        {
            work.Exit();
        }
    }

    private static async ValueTask Boom(Http2PendingWork work)
    {
        try
        {
            await Task.Yield();
            throw new InvalidOperationException("background");
        }
        finally
        {
            work.Exit();
        }
    }

    private static List<(string Name, string Value)> DecodeAuthority(byte[] block, Http3AuthorityCache cache)
    {
        var headers = new List<(string Name, string Value)>();
        QpackDecoder.DecodeInto(block, null, headers, cache);
        return headers;
    }

    private static byte[] AuthorityBlock(byte[] raw, bool huffman)
    {
        var body = new List<byte> { 0x00, 0x00, 0x50 };
        if (!huffman)
        {
            body.Add((byte)raw.Length);
            body.AddRange(raw);
            return body.ToArray();
        }

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.Latin1, leaveOpen: true))
            HuffmanEncoder.Instance.Encode(writer, raw);
        byte[] encoded = stream.ToArray();
        body.Add((byte)(0x80 | encoded.Length));
        body.AddRange(encoded);
        return body.ToArray();
    }

    private static string Value(List<(string Name, string Value)> fields)
    {
        foreach (var (name, value) in fields)
        {
            if (name == ":authority")
                return value;
        }

        return string.Empty;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static QuicClientConnection Client(ProxyServer proxy, int port) =>
        new(proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, port));

    private static BeforeQuicAuthenticateEventArgs Auth(ProxyServer proxy, int port)
    {
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
            new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        return auth;
    }

    private static async Task<int> ReadHeadersAsync(NetworkStream stream, byte[] buffer)
    {
        var count = 0;
        while (count + 4 < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(count));
            if (n == 0)
                return count;
            count += n;
            if (buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8) >= 0)
                return count;
        }

        return count;
    }
}
