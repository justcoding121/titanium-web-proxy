using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Tls;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class TitaniumHttpHandlerFipsPolicyTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task Http11SucceedsWithFipsApprovedOnlyPolicy()
    {
        using X509Certificate2 certificate = CreateCertificate();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task serverTask = ServeOneHttp11Async(listener, certificate, cancel.Token);
        try
        {
            using TitaniumHttpHandler handler = Handler(TlsAlgorithmPolicy.FipsApprovedOnly);
            using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            using HttpRequestMessage request = Request(port, HttpVersion.Version11);
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        }
        finally
        {
            listener.Stop();
            await cancel.CancelAsync();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
        }
    }

[TestMethod]
    [Timeout(60000)]
    public async Task Http3SucceedsWithFipsApprovedOnlyPolicy()
    {
        using X509Certificate2 certificate = CreateCertificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler(TlsAlgorithmPolicy.FipsApprovedOnly);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(
            HttpMethod.Get,
            "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        await using ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        byte[] block = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, block, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3SucceedsWithQuicOptionsFipsApprovedOnlyPolicy()
    {
        using X509Certificate2 certificate = CreateCertificate();
        await using ManagedQuicListener listener = await ListenAsync(certificate);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        using TitaniumHttpHandler handler = Handler(TlsAlgorithmPolicy.Default);
        handler.QuicOptions = new ManagedQuicClientConnectionOptions
        {
            AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly,
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        using HttpRequestMessage request = new(
            HttpMethod.Get,
            "https://127.0.0.1:" + listener.LocalEndPoint.Port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        Task<HttpResponseMessage> pending = client.SendAsync(request, cancel.Token);
        await using ManagedQuicConnection server = await accepted.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        await using ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        while (await ReadFrameAsync(inbound, cancel.Token) is not null)
        {
        }

        byte[] block = QpackEncoder.Encode([(":status", "200")]);
        await WriteFrameAsync(inbound, Http3FrameType.Headers, block, cancel.Token);
        await WriteFrameAsync(inbound, Http3FrameType.Data, "ok"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        using HttpResponseMessage response = await pending.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync(cancel.Token));
        Assert.AreEqual(3, response.Version.Major);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11FailsClosedWhenServerOffersOnlyChaCha20()
    {
        await AssertHandshakeFailsAsync(static () => new TlsStreamOptions { CipherSuites = [0x1303] });
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http11FailsClosedWhenServerOffersOnlyX25519()
    {
        await AssertHandshakeFailsAsync(static () => new TlsStreamOptions { Groups = [NamedGroup.X25519] });
    }

    private static async Task ServeOneHttp11Async(TcpListener listener, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        using TcpClient peer = await listener.AcceptTcpClientAsync(cancellationToken);
        peer.NoDelay = true;
        await using NetworkStream stream = peer.GetStream();
        await using TlsStream tls = new(stream, new TlsStreamOptions { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly });
        await tls.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            },
            cancellationToken);
        await ReadRequestHeadAsync(tls, cancellationToken);
        await tls.WriteAsync(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(),
            cancellationToken);
        await tls.FlushAsync(cancellationToken);
    }

    private static async Task ReadRequestHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] window = new byte[4];
        int filled = 0;
        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return;
            }

            for (int i = 0; i < read; i++)
            {
                if (filled == 4)
                {
                    window[0] = window[1];
                    window[1] = window[2];
                    window[2] = window[3];
                    filled = 3;
                }

                window[filled++] = buffer[i];
                if (filled == 4
                    && window[0] == (byte)'\r'
                    && window[1] == (byte)'\n'
                    && window[2] == (byte)'\r'
                    && window[3] == (byte)'\n')
                {
                    return;
                }
            }
        }
    }

    private static async Task AssertHandshakeFailsAsync(Func<TlsStreamOptions> serverOptions)
    {
        using X509Certificate2 certificate = CreateCertificate();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accepting = listener.AcceptTcpClientAsync();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(15));
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient peer = await accepting.WaitAsync(cancel.Token);
            await using NetworkStream stream = peer.GetStream();
            await using TlsStream tls = new(stream, serverOptions());
            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                },
                cancel.Token);
        });

        using TitaniumHttpHandler handler = Handler(TlsAlgorithmPolicy.FipsApprovedOnly);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
        using HttpRequestMessage request = Request(port, HttpVersion.Version11);
        Exception? error = null;
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancel.Token);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        try
        {
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException)
        {
        }

        Assert.IsNotNull(error, "The FIPS client accepted a server that offered only a non-FIPS algorithm.");
        Assert.IsFalse(error is OperationCanceledException, "The handshake timed out instead of failing closed.");
    }

    private static TitaniumHttpHandler Handler(TlsAlgorithmPolicy policy)
    {
        TitaniumHttpHandler handler = new()
        {
            AllowManagedStackUnderFips = true,
            AlgorithmPolicy = policy,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        return handler;
    }

    private static HttpRequestMessage Request(int port, Version version) =>
        new(HttpMethod.Get, "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/hello")
        {
            Version = version,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

    private static async Task<ManagedQuicListener> ListenAsync(X509Certificate2 certificate) =>
        await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            AllowManagedStackUnderFips = true,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                AllowManagedStackUnderFips = true,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { new("h3") },
                },
            }),
        });

    private static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken);
        if (type is null)
        {
            return null;
        }

        ulong? length = await Http3VarInt.ReadAsync(stream, cancellationToken);
        if (length is null)
        {
            return null;
        }

        byte[] payload = new byte[(int)length.Value];
        int read = 0;
        while (read < payload.Length)
        {
            int count = await stream.ReadAsync(payload.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                return null;
            }

            read += count;
        }

        return payload;
    }

    private static async Task WriteFrameAsync(Stream stream, ulong type, byte[] payload, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[payload.Length + 16];
        int written = Http3FrameCodec.Write(frame, type, payload);
        await stream.WriteAsync(frame.AsMemory(0, written), cancellationToken);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
