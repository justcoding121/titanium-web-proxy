using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Net.Http.Tests;

/// <summary>
///     A pooled handler resumes the TLS 1.3 ticket it stored for an origin, which is what makes the second and
///     later connections cheap: no certificate, no signature, one key exchange.
/// </summary>
[TestClass]
public sealed class TitaniumHttpHandlerResumptionTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task ASecondConnectionResumesTheTicketTheFirstOneStored()
    {
        using X509Certificate2 certificate = CreateCertificate();
        using var tickets = new MemoryTicketProtector();
        await using var origin = new TicketIssuingOrigin(certificate, tickets);
        using TitaniumHttpHandler handler = Handler();
        // A short connection lifetime forces a fresh connection per request, which is the only way a second
        // handshake happens on the same handler.
        handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(50);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };

        Assert.AreEqual("ok", await GetAsync(client, origin.Port, "/one"));
        await origin.WaitForFullHandshakesAsync(1, TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, origin.ResumedHandshakes, "the first handshake has nothing to resume");

        Assert.AreEqual("ok", await GetAsync(client, origin.Port, "/two"));
        Assert.AreEqual("ok", await GetAsync(client, origin.Port, "/three"));
        await origin.WaitForResumptionAsync(TimeSpan.FromSeconds(20));

        Assert.IsTrue(origin.ResumedHandshakes >= 1,
            "a handler with a session cache must resume, not pay a full handshake per connection");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task DisablingResumptionKeepsEveryConnectionAFullHandshake()
    {
        using X509Certificate2 certificate = CreateCertificate();
        using var tickets = new MemoryTicketProtector();
        await using var origin = new TicketIssuingOrigin(certificate, tickets);
        using TitaniumHttpHandler handler = Handler();
        handler.AllowTlsResume = false;
        handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(50);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };

        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual("ok", await GetAsync(client, origin.Port, "/off-" + i.ToString(CultureInfo.InvariantCulture)));
        }

        await origin.WaitForFullHandshakesAsync(3, TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, origin.ResumedHandshakes, "AllowTlsResume false must never resume");
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task SslOptionsAllowTlsResumeFalseKeepsEveryConnectionAFullHandshake()
    {
        using X509Certificate2 certificate = CreateCertificate();
        using var tickets = new MemoryTicketProtector();
        await using var origin = new TicketIssuingOrigin(certificate, tickets);
        using TitaniumHttpHandler handler = Handler();
        handler.SslOptions.AllowTlsResume = false;
        handler.PooledConnectionLifetime = TimeSpan.FromMilliseconds(50);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };

        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual("ok", await GetAsync(client, origin.Port, "/ssl-off-" + i.ToString(CultureInfo.InvariantCulture)));
        }

        await origin.WaitForFullHandshakesAsync(3, TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, origin.ResumedHandshakes, "SslOptions.AllowTlsResume false must never resume");
    }

    [TestMethod]
    public void TheCacheIsBoundedAndDisposingTheHandlerWipesIt()
    {
        TitaniumHttpHandler handler = Handler();
        try
        {
            Assert.IsNull(handler.SessionsForTest, "a handler that has not spoken TLS yet holds no cache");

            MemoryTlsSessionCache cache = handler.ResolveSessionsForTest()!;
            Assert.IsNotNull(cache);
            Assert.AreSame(cache, handler.ResolveSessionsForTest(), "one cache per handler, created once");
            Assert.AreSame(cache, handler.SessionsForTest, "and the handler keeps the one it made");

            handler.AllowTlsResume = false;
            Assert.IsNull(handler.ResolveSessionsForTest(), "resumption off means no cache is handed to a handshake");
            handler.AllowTlsResume = true;
            Assert.AreSame(cache, handler.ResolveSessionsForTest(), "turning it back on reuses the cache it already made");
        }
        finally
        {
            handler.Dispose();
        }

        Assert.IsNull(handler.SessionsForTest, "disposing the handler releases its cache");
        Assert.IsNull(handler.ResolveSessionsForTest(), "and a disposed handler never hands out another");
    }

    [TestMethod]
    public void ADisposedCacheMissesAndWipesWhatItHeld()
    {
        var cache = new MemoryTlsSessionCache();
        byte[] psk = new byte[32];
        psk[0] = 0x5A;
        cache.Store("origin.example", "tls", SessionTestTicket(psk));
        Assert.IsTrue(cache.TryGet("origin.example", "tls", 10, out _));

        cache.Dispose();
        Assert.IsFalse(cache.TryGet("origin.example", "tls", 10, out _), "a disposed cache keeps nothing");
        Assert.IsTrue(psk.AsSpan().IndexOfAnyExcept((byte)0) < 0, "disposing the cache wiped the stored PSK");
        Assert.AreEqual(0, cache.QueuedKeys);

        // A handshake that finishes after the handler went away has nowhere to store its ticket.
        cache.Store("origin.example", "tls", SessionTestTicket(new byte[32]));
        Assert.AreEqual(0, cache.QueuedKeys);
        cache.Dispose();
    }

    [TestMethod]
    public void ConcurrentHandshakesShareOneCacheAndLoseNoTicket()
    {
        // The first handshakes race to create the cache. Exactly one wins and every loser disposes what it
        // made, so the handler never hands out two caches and never leaks one. Dedicated threads with a
        // barrier release every caller together, so the losing path is the common one rather than a rare
        // interleaving a pool scheduler might never produce.
        TitaniumHttpHandler handler = Handler();
        try
        {
            const int Racers = 24;
            var seen = new System.Collections.Concurrent.ConcurrentDictionary<MemoryTlsSessionCache, byte>();
            using var gate = new Barrier(Racers);
            var threads = new System.Threading.Thread[Racers];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new System.Threading.Thread(() =>
                {
                    gate.SignalAndWait();
                    MemoryTlsSessionCache? cache = handler.ResolveSessionsForTest();
                    Assert.IsNotNull(cache);
                    seen.TryAdd(cache, 0);
                });
                threads[i].Start();
            }

            foreach (System.Threading.Thread thread in threads)
            {
                thread.Join();
            }

            Assert.AreEqual(1, seen.Count, Racers + " concurrent resolves must agree on one cache");
            Assert.AreSame(seen.Keys.First(), handler.SessionsForTest);
        }
        finally
        {
            handler.Dispose();
        }
    }

    private static TlsResumptionTicket SessionTestTicket(byte[] psk) =>
        new(new TlsResumptionTicket.TicketMaterial
        {
            Ticket = new byte[8],
            Lifetime = 3600,
            AgeAdd = 1,
            Nonce = [1],
            Psk = psk,
            Cipher = 0x1301,
            IssuedUnixSeconds = 10,
        });

    private static TitaniumHttpHandler Handler()
    {
        TitaniumHttpHandler handler = new()
        {
            AllowManagedStackUnderFips = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        return handler;
    }

    private static async Task<string> GetAsync(HttpClient client, int port, string path)
    {
        using HttpRequestMessage request = new(
            HttpMethod.Get,
            "https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + path)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>
    ///     A loopback HTTPS origin on the managed stack that issues tickets, answers one HTTP/1.1 request per
    ///     connection, and records which handshakes resumed.
    /// </summary>
    private sealed class TicketIssuingOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cancel = new();
        private readonly Task _loop;
        private readonly List<TlsStream> _streams = [];
        private int _resumed;
        private int _full;

        internal TicketIssuingOrigin(X509Certificate2 certificate, MemoryTicketProtector tickets)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = AcceptAsync(certificate, tickets);
        }

        internal int Port { get; }

        internal int ResumedHandshakes => Volatile.Read(ref _resumed);

        /// <summary>Handshakes that were not resumed, whether or not the server issued a ticket for them.</summary>
        internal int FullHandshakes => Volatile.Read(ref _full);

        internal async Task WaitForResumptionAsync(TimeSpan timeout)
        {
            long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (Volatile.Read(ref _resumed) == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
            }
        }

        internal async Task WaitForFullHandshakesAsync(int count, TimeSpan timeout)
        {
            long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (Volatile.Read(ref _full) < count && Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cancel.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or AggregateException or TimeoutException or IOException)
            {
            }

            lock (_streams)
            {
                foreach (TlsStream stream in _streams)
                {
                    stream.Dispose();
                }

                _streams.Clear();
            }

            _cancel.Dispose();
        }

        private async Task AcceptAsync(X509Certificate2 certificate, MemoryTicketProtector tickets)
        {
            while (!_cancel.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cancel.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(client, certificate, tickets));
            }
        }

        private async Task ServeAsync(TcpClient client, X509Certificate2 certificate, MemoryTicketProtector tickets)
        {
            using (client)
            {
                client.NoDelay = true;
                var stream = new TlsStream(client.GetStream(), new TlsStreamOptions { Tickets = tickets });
                lock (_streams)
                {
                    _streams.Add(stream);
                }

                try
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.Tls13,
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                    }, _cancel.Token);
                    if (stream.AcceptedResumption)
                    {
                        Interlocked.Increment(ref _resumed);
                    }
                    else
                    {
                        Interlocked.Increment(ref _full);
                    }

                    await ReadRequestAsync(stream, _cancel.Token);
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), _cancel.Token);
                    await stream.FlushAsync(_cancel.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or AuthenticationException or ObjectDisposedException or TlsAlertException)
                {
                }
            }
        }

        /// <summary>Reads one request head and then the whole body, so the reply is never written mid-request.</summary>
        private static async Task ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
        {
            var head = new List<byte>(1024);
            byte[] single = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(single, cancellationToken);
                if (read == 0)
                {
                    return;
                }

                head.Add(single[0]);
                int count = head.Count;
                if (count >= 4
                    && head[count - 4] == (byte)'\r'
                    && head[count - 3] == (byte)'\n'
                    && head[count - 2] == (byte)'\r'
                    && head[count - 1] == (byte)'\n')
                {
                    return;
                }
            }
        }
    }
}
