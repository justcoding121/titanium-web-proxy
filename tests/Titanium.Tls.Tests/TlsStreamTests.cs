using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsStreamTests
{
    [TestMethod]
    public async Task OneByteTransportReadsStillReturnThePlaintext()
    {
        using X509Certificate2 certificate = Certificate();
        using TcpListener listener = Listen();
        byte[] payload = [4, 5, 6, 7];
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var stream = new TlsStream(new OneByteTransport(accepted.GetStream()));
            await stream.AuthenticateAsServerAsync(ServerOptions(certificate));
            var buffer = new byte[payload.Length];
            Assert.AreEqual(payload.Length, await stream.ReadAsync(buffer));
            CollectionAssert.AreEqual(payload, buffer);
        });

        using TcpClient clientTcp = Connect(listener);
        await using var client = new TlsStream(new OneByteTransport(clientTcp.GetStream()));
        await client.AuthenticateAsClientAsync(ClientOptions());
        await client.WriteAsync(payload);
        await server;
    }

    [TestMethod]
    public async Task ByteAtATimeReadReturnsTheSamePlaintext()
    {
        using X509Certificate2 certificate = Certificate();
        using TcpListener listener = Listen();
        byte[] payload = [9, 8, 7, 6, 5];
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var stream = new TlsStream(accepted.GetStream());
            await stream.AuthenticateAsServerAsync(ServerOptions(certificate));
            var buffer = new byte[1];
            for (var i = 0; i < payload.Length; i++)
            {
                Assert.AreEqual(1, await stream.ReadAsync(buffer));
                Assert.AreEqual(payload[i], buffer[0]);
            }
        });

        using TcpClient clientTcp = Connect(listener);
        await using var client = new TlsStream(clientTcp.GetStream());
        await client.AuthenticateAsClientAsync(ClientOptions());
        await client.WriteAsync(payload);
        await server;
    }

    [TestMethod]
    public void SynchronousAuthenticationMovesOneRecord()
    {
        using X509Certificate2 certificate = Certificate();
        using TcpListener listener = Listen();
        byte[] payload = [1, 2, 3, 4];
        Task server = Task.Run(() =>
        {
            using TcpClient accepted = listener.AcceptTcpClient();
            using var stream = new TlsStream(accepted.GetStream());
            stream.AuthenticateAsServer(ServerOptions(certificate));
            byte[] buffer = new byte[4];
            Assert.AreEqual(4, stream.Read(buffer));
            stream.Write(buffer);
        });

        using TcpClient clientTcp = Connect(listener);
        using var client = new TlsStream(clientTcp.GetStream());
        client.AuthenticateAsClient(ClientOptions());
        client.Write(payload);
        byte[] echoed = new byte[4];
        Assert.AreEqual(4, client.Read(echoed));
        CollectionAssert.AreEqual(payload, echoed);
        server.GetAwaiter().GetResult();
    }

    [TestMethod]
    public async Task TransferMatchesOnBothSides()
    {
        byte[] outbound = Random(10 * 1024 * 1024);
        byte[] inbound = Random(10 * 1024 * 1024);
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        Task writeOut = client.WriteAsync(outbound).AsTask();
        Task writeIn = server.WriteAsync(inbound).AsTask();
        Task<byte[]> readOut = ReadExact(server, outbound.Length);
        Task<byte[]> readIn = ReadExact(client, inbound.Length);
        await Task.WhenAll(writeOut, writeIn, readOut, readIn);
        byte[] gotOut = await readOut;
        byte[] gotIn = await readIn;
        CollectionAssert.AreEqual(SHA256.HashData(outbound), SHA256.HashData(gotOut));
        CollectionAssert.AreEqual(SHA256.HashData(inbound), SHA256.HashData(gotIn));
        Assert.AreEqual(SslProtocols.Tls13, client.SslProtocol);
        Assert.AreEqual(TlsCipherSuite.TLS_AES_128_GCM_SHA256, client.NegotiatedCipherSuite);
        Assert.AreEqual("h2", client.NegotiatedApplicationProtocol.ToString());
        Assert.IsTrue(client.IsAuthenticated);
        Assert.IsTrue(client.IsEncrypted);
        Assert.IsTrue(server.IsServer);
        byte[] left = new byte[32];
        byte[] right = new byte[32];
        client.ExportKeyingMaterial(left, "EXPERIMENTAL", "ctx"u8);
        server.ExportKeyingMaterial(right, "EXPERIMENTAL", "ctx"u8);
        CollectionAssert.AreEqual(left, right);
    }

    [TestMethod]
    public async Task ZeroLengthReadDoesNotConsumeTheRecord()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.WriteAsync(new byte[] { 9, 8, 7, 6 });
        Assert.AreEqual(0, server.Read(Span<byte>.Empty));
        byte[] buffer = new byte[4];
        Assert.AreEqual(4, server.Read(buffer));
        CollectionAssert.AreEqual(new byte[] { 9, 8, 7, 6 }, buffer);
        client.Write([]);
    }

    [TestMethod]
    public async Task TransportEndWithoutCloseNotifyReturnsZero()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await pair.Server.DisposeAsync();
        Assert.AreEqual(0, client.Read(new byte[4]));
    }

    [TestMethod]
    public async Task StrictTransportEndWithoutCloseNotifyThrows()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null, new TlsStreamOptions { StrictCloseNotify = true });
        await using TlsStream client = pair.Client;
        await pair.Server.DisposeAsync();
        IOException error = Assert.Throws<IOException>(() => client.Read(new byte[4]));
        Assert.AreEqual("The remote party closed the connection without a close_notify alert.", error.Message);
    }

    [TestMethod]
    public async Task ReadAfterDisposeThrows()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await pair.Server.DisposeAsync();
        await pair.Client.DisposeAsync();
        Assert.ThrowsExactly<ObjectDisposedException>(() => pair.Client.Read(new byte[1]));
    }

    [TestMethod]
    public async Task WriteAfterShutdownThrows()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.ShutdownAsync();
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => client.Write(new byte[] { 1 }));
        Assert.AreEqual("Write operations are not allowed after the channel was shutdown.", error.Message);
        byte[] buffer = new byte[1];
        Assert.AreEqual(0, server.Read(buffer));
    }

    [TestMethod]
    public async Task ConcurrentWriteAndReadMovesFourBytes()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        byte[] payload = [4, 5, 6, 7];
        byte[] got = new byte[4];
        Task<int> reading = server.ReadAsync(got).AsTask();
        await client.WriteAsync(payload);
        Assert.AreEqual(4, await reading);
        CollectionAssert.AreEqual(payload, got);
    }

    [TestMethod]
    public async Task CancelledReadThrows()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            int read = await client.ReadAsync(new byte[4], cancellation.Token);
            Assert.AreEqual(-1, read);
        });
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            int read = await client.ReadAsync(new byte[1]);
            Assert.AreEqual(-1, read);
        });
    }

    [TestMethod]
    public async Task SlowPathWriteAndReadRoundTripThenCancelRead()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        byte[] payload = new byte[TlsRecordProtector.MaxPlaintext + 64];
        payload[0] = 9;
        payload[^1] = 7;
        byte[] got = new byte[payload.Length];
        Task reader = Task.Run(async () =>
        {
            int total = 0;
            while (total < got.Length)
            {
                int n = await server.ReadAsync(got.AsMemory(total));
                Assert.IsTrue(n > 0, "the slow read path returned no plaintext");
                total += n;
            }
        });
        await client.WriteAsync(payload);
        await reader;
        CollectionAssert.AreEqual(payload, got);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            int read = await client.ReadAsync(new byte[8], cancellation.Token);
            Assert.AreEqual(-1, read);
        });
    }

    [TestMethod]
    public async Task KeyUpdateSurvivesConcurrentTraffic()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        for (int i = 0; i < 8; i++)
        {
            client.UpdateKeys();
            byte[] payload = [(byte)i, 2, 3, 4];
            byte[] got = new byte[4];
            Task<int> reading = server.ReadAsync(got).AsTask();
            await Task.Delay(1);
            await client.WriteAsync(payload);
            Assert.AreEqual(4, await reading);
            CollectionAssert.AreEqual(payload, got);
            server.UpdateKeys();
            byte[] reply = [(byte)(i + 10), 6, 7, 8];
            byte[] echoed = new byte[4];
            Task<int> clientRead = client.ReadAsync(echoed).AsTask();
            await server.WriteAsync(reply);
            Assert.AreEqual(4, await clientRead);
            CollectionAssert.AreEqual(reply, echoed);
        }
    }

    [TestMethod]
    public async Task MultiRecordWritesStayInOrderAcrossKeyUpdates()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        int[] sizes = [16385, 65536, 4 * 16384 + 1, 300_000];
        foreach (int size in sizes)
        {
            foreach (bool async in new[] { false, true })
            {
                client.UpdateKeys();
                byte[] payload = Random(size);
                Task<byte[]> reading = ReadExact(server, size);
                if (async)
                {
                    await client.WriteAsync(payload);
                }
                else
                {
                    await Task.Run(() => client.Write(payload));
                }

                CollectionAssert.AreEqual(SHA256.HashData(payload), SHA256.HashData(await reading));
            }
        }
    }

    [TestMethod]
    public async Task ThreeFullRecordsAreOneTransportWrite()
    {
        await AssertTransportWrites(3 * 16384, 1);
    }

    [TestMethod]
    public async Task FourBatchedRecordsAreOneTransportWrite()
    {
        await AssertTransportWrites(TlsStream.Tls13BatchPlaintext, 1);
        await AssertTransportWrites(TlsStream.Tls13BatchPlaintext + 1, 2);
    }

    [TestMethod]
    public async Task SixtyFourKiBPlaintextStaysOffTheLargeObjectHeap()
    {
        // 65,536 bytes of plaintext is four full batched records plus a short tail: two sends,
        // and the batch rent stays in the 65,536-byte pool bucket.
        await AssertTransportWrites(65536, 2);
    }

    private static async Task AssertTransportWrites(int length, int writes)
    {
        using X509Certificate2 certificate = Certificate();
        TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptServer(listener, certificate, null, null);
        TcpClient tcp = Connect(listener);
        var counter = new CountingSyscall(tcp.GetStream());
        await using var client = new TlsStream(counter);
        await client.AuthenticateAsClientAsync(ClientOptions());
        await using TlsStream server = await accepted;
        listener.Stop();
        counter.Writes = 0;
        byte[] payload = new byte[length];
        payload[0] = 9;
        payload[^1] = 8;
        Task<byte[]> reading = ReadExact(server, payload.Length);
        await client.WriteAsync(payload);
        CollectionAssert.AreEqual(payload, await reading);
        Assert.AreEqual(writes, counter.Writes);
    }

    [TestMethod]
    public async Task KeyUpdateKeepsTheFollowingRecordReadable()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, null);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.WriteAsync(new byte[] { 1 });
        Assert.AreEqual(1, server.Read(new byte[1]));
        client.UpdateKeys();
        await client.WriteAsync(new byte[] { 2 });
        byte[] second = new byte[1];
        Assert.AreEqual(1, server.Read(second));
        Assert.AreEqual(2, second[0]);
        server.UpdateKeys();
        await server.WriteAsync(new byte[] { 3 });
        byte[] reply = new byte[1];
        Assert.AreEqual(1, client.Read(reply));
        Assert.AreEqual(3, reply[0]);
    }

    [TestMethod]
    public async Task ClientSpeaksToAnSslStreamServer()
    {
        PlatformSsl.RequireTls13();
        using X509Certificate2 certificate = Certificate();
        using TcpListener listener = Listen();
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var stream = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false, static (_, _, _, _) => true);
            await stream.AuthenticateAsServerAsync(ServerOptions(certificate));
            byte[] buffer = new byte[4];
            Assert.AreEqual(4, await stream.ReadAsync(buffer));
            await stream.WriteAsync(buffer);
        });

        using TcpClient clientTcp = Connect(listener);
        await using var client = new TlsStream(clientTcp.GetStream());
        await client.AuthenticateAsClientAsync(ClientOptions());
        await client.WriteAsync(new byte[] { 1, 2, 3, 4 });
        byte[] echoed = new byte[4];
        Assert.AreEqual(4, await client.ReadAsync(echoed));
        server.GetAwaiter().GetResult();
    }

    [TestMethod]
    public async Task ServerSpeaksToAnSslStreamClient()
    {
        PlatformSsl.RequireTls13();
        using X509Certificate2 certificate = Certificate();
        using TcpListener listener = Listen();
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var stream = new TlsStream(accepted.GetStream());
            await stream.AuthenticateAsServerAsync(ServerOptions(certificate));
            byte[] buffer = new byte[4];
            Assert.AreEqual(4, await stream.ReadAsync(buffer));
            await stream.WriteAsync(buffer);
        });

        using TcpClient clientTcp = Connect(listener);
        await using var client = new SslStream(clientTcp.GetStream());
        await client.AuthenticateAsClientAsync(ClientOptions());
        await client.WriteAsync(new byte[] { 5, 6, 7, 8 });
        byte[] echoed = new byte[4];
        Assert.AreEqual(4, await client.ReadAsync(echoed));
        server.GetAwaiter().GetResult();
    }

    [TestMethod]
    public async Task TheSelectionCallbackSuppliesTheClientCertificate()
    {
        using X509Certificate2 serverCertificate = Certificate();
        using X509Certificate2 clientCertificate = ClientCertificate();
        string[]? seenIssuers = ["unset"];
        X509Certificate? seenRemote = null;
        TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptServer(listener, serverCertificate, options =>
        {
            options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }, new TlsStreamOptions { RequestClientCertificate = true });
        TcpClient clientTcp = Connect(listener);
        await using var client = new TlsStream(clientTcp.GetStream());
        var clientOptions = ClientOptions();
        clientOptions.LocalCertificateSelectionCallback = (_, host, _, remote, issuers) =>
        {
            Assert.AreEqual("localhost", host);
            seenIssuers = issuers;
            seenRemote = remote;
            return clientCertificate;
        };
        await client.AuthenticateAsClientAsync(clientOptions);
        await using TlsStream server = await accepted;
        listener.Stop();

        Assert.AreEqual(0, seenIssuers!.Length);
        Assert.IsNotNull(seenRemote);
        Assert.AreEqual(serverCertificate.Subject, seenRemote!.Subject);
        Assert.IsTrue(server.IsMutuallyAuthenticated);
        Assert.AreEqual(clientCertificate.Subject, server.RemoteCertificate!.Subject);
        Assert.AreEqual(clientCertificate.Subject, client.LocalCertificate!.Subject);
    }

    [TestMethod]
    public async Task ANullSelectionReplacesTheCertificateCollection()
    {
        using X509Certificate2 serverCertificate = Certificate();
        using X509Certificate2 clientCertificate = ClientCertificate();
        TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptServer(listener, serverCertificate, options =>
        {
            options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }, new TlsStreamOptions { RequestClientCertificate = true });
        TcpClient clientTcp = Connect(listener);
        await using var client = new TlsStream(clientTcp.GetStream());
        var clientOptions = ClientOptions();
        clientOptions.ClientCertificates = [clientCertificate];
        clientOptions.LocalCertificateSelectionCallback = static (_, _, _, _, _) => null!;
        await client.AuthenticateAsClientAsync(clientOptions);
        await using TlsStream server = await accepted;
        listener.Stop();

        Assert.IsFalse(server.IsMutuallyAuthenticated);
        Assert.IsNull(client.LocalCertificate);
    }

    [TestMethod]
    public void CertificateAuthoritiesUseTheIssuerString()
    {
        using X509Certificate2 certificate = ClientCertificate();
        byte[] name = certificate.SubjectName.RawData;
        var body = new byte[2 + 2 + name.Length];
        body[1] = (byte)(2 + name.Length);
        body[3] = (byte)name.Length;
        name.CopyTo(body, 4);

        string[]? issuers = TlsEngine.ReadCertificateAuthorities(Extension(body));
        Assert.IsNotNull(issuers);
        Assert.AreEqual(1, issuers!.Length);
        Assert.AreEqual(certificate.Issuer, issuers[0]);
        Assert.IsNull(TlsEngine.ReadCertificateAuthorities(ReadOnlySpan<byte>.Empty));
    }

    private static byte[] Extension(byte[] body)
    {
        var encoded = new byte[4 + body.Length];
        encoded[0] = (byte)(ExtensionType.CertificateAuthorities >> 8);
        encoded[1] = (byte)ExtensionType.CertificateAuthorities;
        encoded[2] = (byte)(body.Length >> 8);
        encoded[3] = (byte)body.Length;
        body.CopyTo(encoded, 4);
        return encoded;
    }

    private static Task<(TlsStream Client, TlsStream Server)> Pair(X509Certificate2 certificate, Action<SslServerAuthenticationOptions>? configure)
    {
        return Pair(certificate, configure, null);
    }

    private static async Task<(TlsStream Client, TlsStream Server)> Pair(X509Certificate2 certificate, Action<SslServerAuthenticationOptions>? configure, TlsStreamOptions? clientOptions)
    {
        TcpListener listener = Listen();
        Task<TlsStream> accepted = AcceptServer(listener, certificate, configure, null);
        TcpClient clientTcp = Connect(listener);
        var client = new TlsStream(clientTcp.GetStream(), clientOptions);
        await client.AuthenticateAsClientAsync(ClientOptions());
        TlsStream server = await accepted;
        listener.Stop();
        return (client, server);
    }

    private static async Task<TlsStream> AcceptServer(TcpListener listener, X509Certificate2 certificate, Action<SslServerAuthenticationOptions>? configure, TlsStreamOptions? streamOptions)
    {
        TcpClient accepted = await listener.AcceptTcpClientAsync();
        var stream = new TlsStream(accepted.GetStream(), streamOptions);
        SslServerAuthenticationOptions options = ServerOptions(certificate);
        configure?.Invoke(options);
        await stream.AuthenticateAsServerAsync(options);
        return stream;
    }

    private sealed class CountingSyscall : Stream, ISyscallTransport
    {
        private readonly Stream _inner;
        public CountingSyscall(Stream inner) => _inner = inner;
        public int Writes;
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes++;
            _inner.Write(buffer, offset, count);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return _inner.WriteAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class OneByteTransport : Stream
    {
        private readonly Stream inner;
        public OneByteTransport(Stream inner) => this.inner = inner;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
                return new ValueTask<int>(0);
            return inner.ReadAsync(buffer.Slice(0, 1), cancellationToken);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static TcpClient Connect(TcpListener listener)
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        return client;
    }

    private static SslClientAuthenticationOptions ClientOptions() => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        ApplicationProtocols = [SslApplicationProtocol.Http2],
    };

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate) => new()
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = SslProtocols.Tls13,
        ApplicationProtocols = [SslApplicationProtocol.Http2],
    };

    private static async Task<byte[]> ReadExact(Stream stream, int count)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset));
            Assert.AreNotEqual(0, read);
            offset += read;
        }

        return buffer;
    }

    private static byte[] Random(int count)
    {
        var buffer = new byte[count];
        RandomNumberGenerator.Fill(buffer);
        return buffer;
    }

    private static X509Certificate2 ClientCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=client", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
