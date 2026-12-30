using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class InlineTlsHandoffTests
{
    private static bool IsInlineHost => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandleInlineTlsHandOff_ReencryptingListener_ForwardsToTlsOrigin()
    {
        using var cert = CreateOriginCert();
        await using var origin = await LoopbackOrigin.Start(cert, "tls-origin-ok");
        using var proxy = CreateProxy();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = false,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);

        var response = await SendDirectTlsHandoffAsync(proxy, endpoint, origin);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("tls-origin-ok", response.Body);
        Assert.IsTrue(origin.TlsHandshakeCompleted, "the proxy must dial the origin over TLS");
        Assert.IsTrue(origin.RequestReceived, "the origin must receive the forwarded request");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandleInlineTlsHandOff_CleartextListener_ForwardsToCleartextOrigin()
    {
        using var cert = CreateOriginCert();
        await using var origin = await LoopbackOrigin.Start(null, "plain-origin-ok");
        using var proxy = CreateProxy();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);

        var response = await SendDirectTlsHandoffAsync(proxy, endpoint, origin);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("plain-origin-ok", response.Body);
        Assert.IsFalse(origin.TlsHandshakeCompleted, "a cleartext listener must dial the origin in plaintext");
        Assert.IsTrue(origin.RequestReceived, "the origin must receive the forwarded request");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandleInlineTlsHandOff_NonBlockingDescriptor_CompletesHandoff()
    {
        using var cert = CreateOriginCert();
        await using var origin = await LoopbackOrigin.Start(cert, "nonblocking-ok");
        using var proxy = CreateProxy();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = false,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);

        var response = await SendDirectTlsHandoffAsync(proxy, endpoint, origin, nonBlockingServer: true);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("nonblocking-ok", response.Body);
        Assert.IsTrue(origin.RequestReceived, "the origin must receive the forwarded request");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HandleInlineTlsHandOff_PlaintextTail_DisposesDetachBuffersWithoutPoolError()
    {
        using var cert = CreateOriginCert();
        await using var origin = await LoopbackOrigin.Start(cert, "tail-origin-ok");
        using var proxy = CreateProxy();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = false,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);

        var response = await SendDirectTlsHandoffAsync(proxy, endpoint, origin,
            requestInHandoffPlaintext: true);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("tail-origin-ok", response.Body);
        Assert.IsTrue(origin.RequestReceived, "the origin must receive the forwarded request");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void NonBlockingDescriptor_GetStreamSucceedsAfterBlockingRestore()
    {
        (Socket client, Socket server) = PairSockets();
        using (client)
        {
            server.Blocking = false;
            int descriptor = (int)server.Handle;
            server.SafeHandle.SetHandleAsInvalid();

            using var adopted = new Socket(new SafeSocketHandle((IntPtr)descriptor, ownsHandle: true));
            adopted.Blocking = true;
            Assert.IsTrue(adopted.Blocking, "the restore must leave the adopted socket blocking");
            using var stream = new NetworkStream(adopted, ownsSocket: false);
            byte[] payload = [1, 2, 3, 4];
            client.Send(payload);
            byte[] buffer = new byte[payload.Length];
            int read = 0;
            while (read < buffer.Length)
            {
                read += stream.Read(buffer, read, buffer.Length - read);
            }

            CollectionAssert.AreEqual(payload, buffer);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ReencryptingInlineListener_NonWebSocketRequest_ForwardsToTlsOrigin()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await LoopbackOrigin.Start(cert, "tls-origin-ok");
        using var proxy = CreateProxy();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = false,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            H1InlineReactor.ResetCounters();
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");
            await WriteAsync(ssl, "GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
            var response = await ReadResponseAsync(ssl);
            origin.ReleaseResponseSent();

            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("tls-origin-ok", response.Body);
            Assert.IsTrue(origin.TlsHandshakeCompleted, "the proxy must dial the origin over TLS");
            Assert.IsTrue(origin.RequestReceived, "the origin must receive the forwarded request");
            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
                "the non-WebSocket exchange stays on the inline path");
            Assert.AreEqual(0, H1InlineReactor.Handoffs,
                "the origin-TLS HTTP phase must not hand off to the session path");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ReencryptingInlineListener_Tls12Origin_FallsBackToSessionPathWithWholeRequest()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
            return;
        }

        using var cert = CreateOriginCert();
        await using var origin = await LoopbackOrigin.Start(cert, "tls12-origin-ok", SslProtocols.Tls12);
        using var proxy = CreateProxy();
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = false,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            H1InlineReactor.ResetCounters();
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");
            await WriteAsync(ssl,
                "POST /echo?x=1 HTTP/1.1\r\nHost: localhost\r\nContent-Length: 11\r\n\r\nhello world");
            var response = await ReadResponseAsync(ssl);
            origin.ReleaseResponseSent();

            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("tls12-origin-ok", response.Body);
            Assert.IsTrue(origin.TlsHandshakeCompleted, "the proxy dials the origin over TLS 1.2");
            StringAssert.Contains(origin.LastRequestText, "POST /echo?x=1 HTTP/1.1",
                "the session path receives the request head after the fallback");
            StringAssert.EndsWith(origin.LastRequestText, "hello world",
                "no request byte is lost across the fallback");
            Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
                "a TLS 1.2 origin handshake falls back to the session path");
            Assert.AreEqual(0, H1InlineReactor.Exchanges,
                "the fallback exchange is not counted on the inline path");
        }
        finally
        {
            proxy.Stop();
        }
    }

    private static async Task<bool> WaitFor(Func<long> value, long expected, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (value() >= expected)
            {
                return true;
            }

            await Task.Delay(10);
        }

        return value() >= expected;
    }

    private static ProxyServer CreateProxy() => new(false, false, false)
    {
        EnableHttp2 = false,
        UseManagedTlsStack = true,
        IgnoreServerCertificateErrors = true,
    };

    private static async Task<InlineResponse> SendDirectTlsHandoffAsync(ProxyServer proxy,
        TransparentProxyEndPoint endpoint, LoopbackOrigin origin, bool nonBlockingServer = false,
        bool requestInHandoffPlaintext = false)
    {
        (Socket client, Socket server) = PairSockets();
        if (nonBlockingServer)
        {
            server.Blocking = false;
        }

        int descriptor = (int)server.Handle;
        server.SafeHandle.SetHandleAsInvalid();
        using (client)
        {
            byte[] key = new byte[16];
            byte[] iv = new byte[12];
            key[0] = 31;
            iv[0] = 32;
            var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            using var sender = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            using var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

            byte[] request = Encoding.ASCII.GetBytes("GET /ping HTTP/1.1\r\nHost: localhost\r\n\r\n");
            if (!requestInHandoffPlaintext)
            {
                byte[] ciphertext = ProtectRecord(sender, request);
                int sent = 0;
                while (sent < ciphertext.Length)
                {
                    sent += client.Send(ciphertext, sent, ciphertext.Length - sent, SocketFlags.None);
                }
            }

            client.Shutdown(SocketShutdown.Send);

            var handoff = new H1InlineTlsHandoff(
                new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
                Array.Empty<byte>(),
                requestInHandoffPlaintext ? request : Array.Empty<byte>(),
                SslProtocols.Tls13,
                TlsCipherSuite.TLS_AES_128_GCM_SHA256);

            var admit = typeof(ProxyServer).GetMethod("TryAdmitClientConnection",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.IsTrue((bool)admit.Invoke(proxy, [endpoint])!, "the connection must be admitted");
            var cancellationTokenSource = proxy.RentSessionCancellation();
            proxy.RegisterSessionCancellation(cancellationTokenSource);

            var method = typeof(ProxyServer).GetMethod("HandleInlineTlsHandOffAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var handoffTask = (Task)method.Invoke(proxy,
                [endpoint, descriptor, handoff, cancellationTokenSource])!;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var pending = new List<byte>();
            var plaintext = new MemoryStream();
            var raw = new byte[8192];
            while (!TryParseResponse(plaintext, out var response))
            {
                int readBytes = await client.ReceiveAsync(raw, SocketFlags.None, timeout.Token);
                if (readBytes == 0)
                {
                    break;
                }

                pending.AddRange(raw.AsSpan(0, readBytes).ToArray());
                DecryptRecords(pending, receiver, plaintext);
            }

            Assert.IsTrue(TryParseResponse(plaintext, out var parsed),
                "the client must receive a complete HTTP response");
            origin.ReleaseResponseSent();
            await handoffTask.WaitAsync(TimeSpan.FromSeconds(10));
            return parsed;
        }
    }

    private static byte[] ProtectRecord(TlsRecordProtector sender, byte[] plaintext)
    {
        var output = new byte[TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext];
        int written = sender.Protect(23, plaintext, output);
        return output.AsSpan(0, written).ToArray();
    }

    private static void DecryptRecords(List<byte> pending, TlsRecordProtector receiver, MemoryStream plaintext)
    {
        int offset = 0;
        while (pending.Count - offset >= TlsRecordProtector.HeaderLength)
        {
            int length = (pending[offset + 3] << 8) | pending[offset + 4];
            int total = TlsRecordProtector.HeaderLength + length;
            if (pending.Count - offset < total)
            {
                break;
            }

            byte[] record = pending.GetRange(offset, total).ToArray();
            RecordResult result = receiver.TryUnprotect(record);
            Assert.IsTrue(result.Success, "the proxy response record must decrypt");
            plaintext.Write(record, result.ContentOffset, result.ContentLength);
            offset += total;
        }

        if (offset > 0)
        {
            pending.RemoveRange(0, offset);
        }
    }

    private static bool TryParseResponse(MemoryStream plaintext, out InlineResponse response)
    {
        byte[] data = plaintext.ToArray();
        int headEnd = FindHeadEnd(data);
        if (headEnd < 0)
        {
            response = default;
            return false;
        }

        string head = Encoding.ASCII.GetString(data, 0, headEnd);
        string[] statusLine = head.Split("\r\n")[0].Split(' ');
        int status = statusLine.Length > 1 && int.TryParse(statusLine[1], out int parsed) ? parsed : 0;
        int contentLength = 0;
        foreach (string line in head.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line["Content-Length:".Length..].Trim(), out int length))
            {
                contentLength = length;
                break;
            }
        }

        int bodyStart = headEnd + 4;
        if (data.Length - bodyStart < contentLength)
        {
            response = default;
            return false;
        }

        response = new InlineResponse(status,
            Encoding.ASCII.GetString(data, bodyStart, contentLength));
        return true;
    }

    private static int FindHeadEnd(byte[] data)
    {
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static (Socket Client, Socket Server) PairSockets()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        client.Connect(listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.NoDelay = true;
        return (client, server);
    }

    private static X509Certificate2 CreateOriginCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(2));
        byte[] pfx = created.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task<InlineResponse> ReadResponseAsync(Stream stream)
    {
        var data = new MemoryStream();
        var scratch = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            data.Write(scratch, 0, read);
            if (TryParseResponse(data, out var response))
            {
                return response;
            }
        }

        Assert.IsTrue(TryParseResponse(data, out var final), "the origin response must be complete");
        return final;
    }

    private readonly record struct InlineResponse(int Status, string Body);

    private sealed class LoopbackOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;
        private readonly X509Certificate2? _certificate;
        private readonly SslProtocols? _protocols;
        private readonly string _body;
        private volatile bool _tlsHandshakeCompleted;
        private volatile bool _requestReceived;

        private LoopbackOrigin(X509Certificate2? certificate, string body, SslProtocols? protocols)
        {
            _certificate = certificate;
            _body = body;
            _protocols = protocols;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public bool TlsHandshakeCompleted => _tlsHandshakeCompleted;

        public bool RequestReceived => _requestReceived;

        public string LastRequestText { get; private set; } = string.Empty;

        public static Task<LoopbackOrigin> Start(X509Certificate2? certificate, string body,
            SslProtocols? protocols = null) =>
            Task.FromResult(new LoopbackOrigin(certificate, body, protocols));

        public void ReleaseResponseSent() => _release.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var accepted = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await HandleClientAsync(accepted);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException
                                           or ObjectDisposedException)
            {
            }
        }

        private async Task HandleClientAsync(TcpClient accepted)
        {
            try
            {
                Stream stream = accepted.GetStream();
                SslStream? ssl = null;
                try
                {
                    if (_certificate is not null)
                    {
                        ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                        var serverOptions = new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            ApplicationProtocols = [SslApplicationProtocol.Http11],
                        };
                        if (_protocols is { } protocols)
                        {
                            serverOptions.EnabledSslProtocols = protocols;
                        }

                        await ssl.AuthenticateAsServerAsync(serverOptions, _stop.Token);
                        _tlsHandshakeCompleted = true;
                        stream = ssl;
                    }

                    var head = new List<byte>();
                    var scratch = new byte[1024];
                    int headEnd;
                    while ((headEnd = FindHeadEnd(head.ToArray())) < 0)
                    {
                        int read = await stream.ReadAsync(scratch, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        head.AddRange(scratch.AsSpan(0, read).ToArray());
                    }

                    var headText = Encoding.ASCII.GetString(head.ToArray(), 0, headEnd);
                    var contentLength = 0;
                    foreach (string line in headText.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(line["Content-Length:".Length..].Trim(), out int length))
                        {
                            contentLength = length;
                            break;
                        }
                    }

                    while (head.Count < headEnd + 4 + contentLength)
                    {
                        int read = await stream.ReadAsync(scratch, _stop.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        head.AddRange(scratch.AsSpan(0, read).ToArray());
                    }

                    LastRequestText = Encoding.ASCII.GetString(head.ToArray());
                    _requestReceived = true;
                    byte[] response = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {_body.Length}\r\n\r\n{_body}");
                    await stream.WriteAsync(response, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                    await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException
                                               or OperationCanceledException or ObjectDisposedException
                                               or TimeoutException)
                {
                }
                finally
                {
                    if (ssl is not null)
                    {
                        await ssl.DisposeAsync();
                    }
                    else
                    {
                        stream.Dispose();
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException
                                           or ObjectDisposedException)
            {
            }
        }
    }
}
