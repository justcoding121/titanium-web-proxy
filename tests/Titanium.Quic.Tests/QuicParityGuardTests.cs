#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
///     Detects a bulk transfer whose cost grows with how many bytes the connection has already moved.
///     The unit job skips <c>TestCategory=Perf</c>.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicParityGuardTests
{
    [TestMethod]
    [TestCategory("Perf")]
    [Timeout(35000)]
    public async Task BulkEcho_DoesNotGetMoreExpensiveAsTheConnectionLives()
    {
        const int bytes = 64 * 1024;
        const int groups = 4;
        const int perGroup = 50;
        var payload = new byte[bytes];
        var clientReceived = new byte[bytes];
        var serverReceived = new byte[bytes];
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        AssertEphemeral(listener.LocalEndPoint.Port);
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        AssertEphemeral(client.LocalEndPoint.Port);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        Task echo = Echo(inbound, serverReceived, bytes, groups * perGroup, cancel.Token);
        var allocated = new long[groups];
        var ticks = new long[groups];
        try
        {
            for (int group = 0; group < groups; group++)
            {
                long beforeBytes = GC.GetTotalAllocatedBytes(precise: true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < perGroup; i++)
                {
                    await WriteAndRead(outbound, payload, clientReceived, cancel.Token);
                }

                watch.Stop();
                allocated[group] = GC.GetTotalAllocatedBytes(precise: true) - beforeBytes;
                ticks[group] = watch.ElapsedTicks;
            }

            await echo;
        }
        catch (OperationCanceledException)
        {
            string diagnostics = "HANG_DIAG client{" + outbound.HangDiagnostics()
                + "} server{" + inbound.HangDiagnostics()
                + "} " + listener.HangDiagnosticsForTest()
                + " echoCompleted=" + echo.IsCompleted + " echoStatus=" + (echo.IsCompleted ? echo.Status.ToString() : "pending")
                + " serverStreamClose{" + inbound.CloseDiagnostics() + "} clientStreamClose{" + outbound.CloseDiagnostics() + "}";
            Console.WriteLine(diagnostics);
            Assert.Fail(diagnostics);
        }

        Assert.IsTrue(allocated[3] <= allocated[0] * 11 / 10, "last group allocated " + allocated[3] + " bytes, first group " + allocated[0]);
        Assert.IsTrue(ticks[3] <= Math.Max(ticks[0], 1) * 11 / 10, "last group took " + ticks[3] + " ticks, first group " + ticks[0]);
    }

    // The same echo as the test above, run long enough to meet a lost datagram that only a probe timeout can recover. A tail loss leaves the
    // sender waiting for an acknowledgement that never comes, and the listener's loop must wake on its timer even though its receive was posted
    // on the previous pass. On a Linux loopback the stall used to come after 500 to 2,300 round trips, so 8,000 is several times past it.
    [TestMethod]
    [TestCategory("Slow")]
    [Timeout(150000)]
    public async Task BulkEcho_DoesNotStallOverManyRoundTrips()
    {
        const int bytes = 64 * 1024;
        const int rounds = 8000;
        var payload = new byte[bytes];
        var clientReceived = new byte[bytes];
        var serverReceived = new byte[bytes];
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        AssertEphemeral(listener.LocalEndPoint.Port);
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        AssertEphemeral(client.LocalEndPoint.Port);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        Task echo = Echo(inbound, serverReceived, bytes, rounds, cancel.Token);
        int done = 0;
        try
        {
            for (; done < rounds; done++)
            {
                // A round that makes no progress for 20 seconds is a stall. The whole run is far shorter than that on a healthy connection.
                using var round = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                round.CancelAfter(TimeSpan.FromSeconds(20));
                await WriteAndRead(outbound, payload, clientReceived, round.Token);
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("stalled after " + done + " of " + rounds + " round trips; " + outbound.CloseDiagnostics());
        }

        await echo;
    }

    /// <summary>
    ///     The managed stack must not allocate more per 64 KiB bulk transfer than the platform stack on the same machine.
    ///     The limit is what the platform stack measures in the same run, not a constant. It runs only where the platform listener is allowed:
    ///     not on Windows, and only with <c>TITANIUM_QUIC_PLATFORM_LISTENER=1</c>. Anywhere else it reports itself inconclusive, with the reason.
    ///     It also needs the AES-GCM policy at its default, because the opt-in managed cipher allocates differently.
    /// </summary>
    [TestMethod]
    [TestCategory("Perf")]
    [Timeout(240000)]
    public async Task Bulk_AllocatesNoMoreThanThePlatformStack()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The platform QUIC listener opens a wildcard UDP socket, so it does not run on Windows.");
            return;
        }

        if (!string.Equals(Environment.GetEnvironmentVariable("TITANIUM_QUIC_PLATFORM_LISTENER"), "1", StringComparison.Ordinal))
        {
            Assert.Inconclusive("TITANIUM_QUIC_PLATFORM_LISTENER is not 1, so the platform QUIC listener is not allowed to start.");
            return;
        }

        if (!QuicListener.IsSupported)
        {
            Assert.Inconclusive("Platform QUIC is not supported on this machine.");
            return;
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TITANIUM_MANAGED_AESGCM")))
        {
            Assert.Inconclusive("TITANIUM_MANAGED_AESGCM is set. The comparison is for the default cipher policy.");
            return;
        }

        const int rounds = 3;
        using X509Certificate2 certificate = Certificate();
        var managed = new List<long>();
        var platform = new List<long>();
        for (int round = 0; round < rounds; round++)
        {
            managed.Add(await BytesPerTransfer(managed: true, certificate));
            platform.Add(await BytesPerTransfer(managed: false, certificate));
        }

        long managedBytes = managed.OrderBy(static value => value).ElementAt(rounds / 2);
        long platformBytes = platform.OrderBy(static value => value).ElementAt(rounds / 2);
        Console.WriteLine("bytes per 64 KiB transfer: managed " + managedBytes + " (" + string.Join(", ", managed) + "), platform " + platformBytes + " (" + string.Join(", ", platform) + ")");
        Assert.IsTrue(
            managedBytes <= platformBytes,
            "managed allocated " + managedBytes + " bytes per 64 KiB transfer (" + string.Join(", ", managed) + "), platform " + platformBytes + " (" + string.Join(", ", platform) + ")");
    }

    // The shape of the benchmark's repeated bulk cell: the client writes 64 KiB in 8 KiB chunks and the peer reads all of it, one way, one stream.
    private static async Task<long> BytesPerTransfer(bool managed, X509Certificate2 certificate)
    {
        const int bytes = 64 * 1024;
        const int chunk = 8 * 1024;
        const int transfers = 300;

        // Long enough for the runtime to tier the hot paths up. Code that is still at its first tier allocates several times what it does at its last.
        var warmupBudget = TimeSpan.FromSeconds(3);
        var payload = new byte[chunk];
        var received = new byte[bytes];
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using Pair pair = managed ? await OpenManaged(certificate, cancel.Token) : await OpenPlatform(certificate, cancel.Token);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < warmupBudget)
        {
            await Transfer(pair, payload, received, cancel.Token);
        }

        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < transfers; i++)
        {
            await Transfer(pair, payload, received, cancel.Token);
        }

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        return allocated / transfers;
    }

    private static async Task Transfer(Pair pair, byte[] chunk, byte[] received, CancellationToken cancellationToken)
    {
        Task read = ReadExactStream(pair.Inbound, received, received.Length, cancellationToken);
        for (int written = 0; written < received.Length; written += chunk.Length)
        {
            await pair.Outbound.WriteAsync(chunk, cancellationToken);
        }

        await read;
    }
    private static async Task ReadExactStream(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("The transfer ended at offset " + offset + " of " + count + ".");
            }

            offset += read;
        }
    }

    private static async Task<Pair> OpenManaged(X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancellationToken);
        try
        {
            AssertEphemeral(listener.LocalEndPoint.Port);
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
            ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
            }, cancellationToken);
            ManagedQuicConnection server = await accepted;
            ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
            return new Pair(outbound, inbound, async () =>
            {
                await client.DisposeAsync();
                await server.DisposeAsync();
                await listener.DisposeAsync();
            });
        }
        catch
        {
            await listener.DisposeAsync();
            throw;
        }
    }

    private static async Task<Pair> OpenPlatform(X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        var protocol = new SslApplicationProtocol("test");
        QuicListener listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 0,
                IdleTimeout = TimeSpan.FromMinutes(1),
                MaxInboundBidirectionalStreams = 4,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
                },
            }),
        }, cancellationToken);
        try
        {
            AssertEphemeral(listener.LocalEndPoint.Port);
            Task<QuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
            QuicConnection client = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 0,
                IdleTimeout = TimeSpan.FromMinutes(1),
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                },
            }, cancellationToken);
            QuicConnection server = await accepted;
            Task<QuicStream> inboundTask = server.AcceptInboundStreamAsync(cancellationToken).AsTask();
            QuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);

            // The platform peer learns of a stream when its first byte arrives.
            await outbound.WriteAsync(new byte[] { 1 }, cancellationToken);
            QuicStream inbound = await inboundTask;
            var one = new byte[1];
            await ReadExactStream(inbound, one, 1, cancellationToken);
            return new Pair(outbound, inbound, async () =>
            {
                await client.DisposeAsync();
                await server.DisposeAsync();
                await listener.DisposeAsync();
            });
        }
        catch
        {
            await listener.DisposeAsync();
            throw;
        }
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly Func<Task> _close;

        internal Pair(Stream outbound, Stream inbound, Func<Task> close)
        {
            Outbound = outbound;
            Inbound = inbound;
            _close = close;
        }

        internal Stream Outbound { get; }

        internal Stream Inbound { get; }

        public async ValueTask DisposeAsync() => await _close();
    }
    private static async Task Echo(ManagedQuicStream inbound, byte[] buffer, int bytes, int rounds, CancellationToken cancellationToken)
    {
        for (int i = 0; i < rounds; i++)
        {
            await ReadExact(inbound, buffer, bytes, cancellationToken);
            await inbound.WriteAsync(buffer.AsMemory(0, bytes), cancellationToken);
        }
    }

    private static async Task WriteAndRead(ManagedQuicStream stream, byte[] payload, byte[] received, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(payload, cancellationToken);
        await ReadExact(stream, received, payload.Length, cancellationToken);
    }

    private static async Task ReadExact(ManagedQuicStream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken);
            if (read == 0)
            {
                Assert.Fail("stream " + stream.Id + " read 0 bytes at offset " + offset + " of " + count + "; " + stream.CloseDiagnostics());
            }

            offset += read;
        }
    }

    private static void AssertEphemeral(int port)
    {
        Assert.AreNotEqual(0, port);
        Assert.AreNotEqual(8000, port);
        Assert.AreNotEqual(8866, port);
        Assert.AreNotEqual(9080, port);
        Assert.AreNotEqual(9464, port);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
