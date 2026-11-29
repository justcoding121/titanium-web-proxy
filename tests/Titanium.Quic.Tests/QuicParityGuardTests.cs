#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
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
    [Timeout(180000)]
    public async Task BulkEcho_DoesNotGetMoreExpensiveAsTheConnectionLives()
    {
        const int bytes = 64 * 1024;
        const int groups = 4;
        const int perGroup = 50;
        var payload = new byte[bytes];
        var clientReceived = new byte[bytes];
        var serverReceived = new byte[bytes];
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(150));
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
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost" },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        AssertEphemeral(client.LocalEndPoint.Port);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        Task echo = Echo(inbound, serverReceived, bytes, groups * perGroup, cancel.Token);
        var allocated = new long[groups];
        var ticks = new long[groups];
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
        Assert.IsTrue(allocated[3] <= allocated[0] * 11 / 10, "last group allocated " + allocated[3] + " bytes, first group " + allocated[0]);
        Assert.IsTrue(ticks[3] <= Math.Max(ticks[0], 1) * 11 / 10, "last group took " + ticks[3] + " ticks, first group " + ticks[0]);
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
