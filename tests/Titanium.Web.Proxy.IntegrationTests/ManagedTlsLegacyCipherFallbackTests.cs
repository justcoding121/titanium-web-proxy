using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
/// A CBC-only TLS 1.2 origin is retried on <c>SslStream</c> and remembered.
/// A certificate rejection is not.
/// </summary>
[TestClass]
public sealed class ManagedTlsLegacyCipherFallbackTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task CbcOnlyOriginFallsBackToSslStreamAndCachesTheHost()
    {
        using var certificate = TestCertificateAuthority.ServerCertificate;
        await using var origin = new Origin(certificate, selectUnsupportedCipher: true);
        using var proxy = StartProxy();
        using var client = TestHelper.GetHttpClient(proxy.ProxyEndPoints[0].Port);

        Assert.AreEqual("OK", await client.GetStringAsync(origin.Url));
        Assert.IsTrue(proxy.TcpConnectionFactory.IsLegacyCipherHostCached("localhost"));
        bool[] afterFirst = origin.Snapshot();
        Assert.IsTrue(afterFirst.Any(static grease => grease), "the managed hello was not attempted");
        Assert.IsTrue(afterFirst.Any(static grease => !grease), "SslStream did not retry");

        string again = await client.GetStringAsync(origin.Url);
        Assert.AreEqual("OK", again);
        bool[] afterSecond = origin.Snapshot();
        Assert.AreEqual(afterFirst.Count(static grease => grease), afterSecond.Count(static grease => grease));
        Assert.IsTrue(afterSecond.Length > afterFirst.Length);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task CertificateRejectionIsNotCached()
    {
        using var certificate = TestCertificateAuthority.ServerCertificate;
        await using var origin = new Origin(certificate, selectUnsupportedCipher: false);
        using var proxy = StartProxy(acceptOriginCertificate: false);
        using var client = TestHelper.GetHttpClient(proxy.ProxyEndPoints[0].Port);

        await AssertRejectedAsync(client, origin.Url);
        await AssertRejectedAsync(client, origin.Url);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (origin.CertificateAlerts < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.IsFalse(proxy.TcpConnectionFactory.IsLegacyCipherHostCached("localhost"));
        bool[] hellos = origin.Snapshot();
        Assert.IsTrue(hellos.Length >= 2, origin.Errors());
        Assert.IsTrue(hellos.All(static grease => grease), origin.Errors());
        Assert.IsTrue(origin.CertificateAlerts >= 2, origin.Errors());
    }

    private static async Task AssertRejectedAsync(HttpClient client, string url)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(url);
            Assert.IsFalse(response.IsSuccessStatusCode);
        }
        catch (HttpRequestException)
        {
        }
    }

    private static ProxyServer StartProxy(bool acceptOriginCertificate = true)
    {
        var proxy = new ProxyServer(false, false, false);
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.CheckCertificateRevocation = X509RevocationMode.NoCheck;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = acceptOriginCertificate
                && TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
        proxy.EnableHttp2 = false;
        proxy.EnableConnectionPool = false;
        proxy.UseManagedTlsStack = true;
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true));
        proxy.Start(changeSystemProxySettings: false);
        return proxy;
    }

    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly bool _selectUnsupportedCipher;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<bool> _grease = new();
        private readonly List<string> _errors = new();
        private readonly object _gate = new();
        private readonly Task _accept;
        private int _completedHandshakes;
        private int _certificateAlerts;

        internal Origin(X509Certificate2 certificate, bool selectUnsupportedCipher)
        {
            _certificate = certificate;
            _selectUnsupportedCipher = selectUnsupportedCipher;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _accept = AcceptAsync(_stop.Token);
        }

        internal string Url => "https://localhost:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";

        internal bool[] Snapshot()
        {
            lock (_gate)
            {
                return _grease.ToArray();
            }
        }

        internal int CompletedHandshakes => _completedHandshakes;

        internal int CertificateAlerts => Volatile.Read(ref _certificateAlerts);

        internal string Errors()
        {
            lock (_gate)
            {
                return string.Join(" | ", _errors);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _accept.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                _ = Task.Run(() => ServeAsync(client), cancellationToken);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream raw = client.GetStream();
                    byte[] hello = await ReadRecordAsync(raw).ConfigureAwait(false);
                    bool grease = HasGreaseCipher(hello);
                    lock (_gate)
                    {
                        _grease.Add(grease);
                    }

                    if (_selectUnsupportedCipher && grease)
                    {
                        await raw.WriteAsync(UnsupportedCipherHello).ConfigureAwait(false);
                        await raw.FlushAsync().ConfigureAwait(false);
                        return;
                    }

                    Stream replay = new ReplayStream(raw, hello);
                    if (_selectUnsupportedCipher)
                    {
                        await using var ssl = new SslStream(replay, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        }).ConfigureAwait(false);
                        Interlocked.Increment(ref _completedHandshakes);
                        await TryWriteOkAsync(ssl).ConfigureAwait(false);
                    }
                    else
                    {
                        await using var tls = new TlsStream(replay, new TlsStreamOptions { AllowManagedStackUnderFips = true });
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        }).ConfigureAwait(false);
                        Interlocked.Increment(ref _completedHandshakes);
                        await TryWriteOkAsync(tls).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    if (ex is TlsAlertException alert && alert.Description == 42)
                    {
                        Interlocked.Increment(ref _certificateAlerts);
                    }

                    lock (_gate)
                    {
                        string inner = ex.InnerException is null
                            ? string.Empty
                            : " / " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
                        _errors.Add(ex.GetType().Name + ": " + ex.Message + inner);
                    }
                }
            }
        }

        private static async Task<bool> TryWriteOkAsync(Stream ssl)
        {
            var buffer = new byte[1024];
            int got = 0;
            while (got < buffer.Length)
            {
                int count = await ssl.ReadAsync(buffer.AsMemory(got)).ConfigureAwait(false);
                if (count == 0)
                {
                    return false;
                }

                got += count;
                if (Encoding.ASCII.GetString(buffer, 0, got).Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }
            }

            byte[] response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray();
            await ssl.WriteAsync(response).ConfigureAwait(false);
            return true;
        }

        private static async Task<byte[]> ReadRecordAsync(Stream stream)
        {
            var header = new byte[5];
            await ReadExactAsync(stream, header).ConfigureAwait(false);
            int length = (header[3] << 8) | header[4];
            if (header[0] != 22 || length is <= 0 or > 16384)
            {
                throw new InvalidOperationException("The peer did not send a handshake record.");
            }

            var record = new byte[5 + length];
            header.CopyTo(record, 0);
            await ReadExactAsync(stream, record.AsMemory(5)).ConfigureAwait(false);
            return record;
        }

        private static async Task ReadExactAsync(Stream stream, Memory<byte> buffer)
        {
            int got = 0;
            while (got < buffer.Length)
            {
                int count = await stream.ReadAsync(buffer[got..]).ConfigureAwait(false);
                if (count == 0)
                {
                    throw new EndOfStreamException("The peer closed the connection.");
                }

                got += count;
            }
        }

        // Windows has no per-handshake cipher policy. A managed hello is answered with a TLS 1.2
        // ServerHello that selects TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA (0xC013). The platform retry
        // is a normal handshake on a fresh socket.
        private static readonly byte[] UnsupportedCipherHello = BuildUnsupportedCipherHello();

        private static byte[] BuildUnsupportedCipherHello()
        {
            var random = new byte[32];
            random.AsSpan().Fill(0x11);
            var body = new byte[38];
            body[0] = 0x03;
            body[1] = 0x03;
            random.CopyTo(body.AsSpan(2));
            body[35] = 0xC0;
            body[36] = 0x13;
            var handshake = new byte[4 + body.Length];
            handshake[0] = 2;
            handshake[3] = (byte)body.Length;
            body.CopyTo(handshake.AsSpan(4));
            var record = new byte[5 + handshake.Length];
            record[0] = 22;
            record[1] = 0x03;
            record[2] = 0x03;
            record[4] = (byte)handshake.Length;
            handshake.CopyTo(record.AsSpan(5));
            return record;
        }

        private static bool HasGreaseCipher(byte[] record)
        {
            if (record.Length < 46 || record[5] != 1)
            {
                return false;
            }

            int session = record[43];
            int pos = 44 + session;
            if (pos + 2 > record.Length)
            {
                return false;
            }

            int cipherBytes = (record[pos] << 8) | record[pos + 1];
            pos += 2;
            if (cipherBytes < 2 || pos + cipherBytes > record.Length)
            {
                return false;
            }

            for (int i = 0; i < cipherBytes; i += 2)
            {
                int value = (record[pos + i] << 8) | record[pos + i + 1];
                if ((value & 0x0F0F) == 0x0A0A)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class ReplayStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _prefix;
        private int _pos;

        internal ReplayStream(Stream inner, byte[] prefix)
        {
            _inner = inner;
            _prefix = prefix;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _prefix.Length)
            {
                int n = Math.Min(count, _prefix.Length - _pos);
                Buffer.BlockCopy(_prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }

            return _inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < _prefix.Length)
            {
                int n = Math.Min(buffer.Length, _prefix.Length - _pos);
                _prefix.AsSpan(_pos, n).CopyTo(buffer.Span);
                _pos += n;
                return ValueTask.FromResult(n);
            }

            return _inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);
    }
}
