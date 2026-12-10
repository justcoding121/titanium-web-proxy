#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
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
/// Multiplexed streams reading in small buffers past the connection receive window. This shape is what a proxied HTTP/3
/// response looks like at concurrency: many streams, each read a few hundred bytes at a time, so the connection window is
/// crossed every few thousand reads. A credit update that is deferred out of the connection gate stalls exactly here, a
/// little past the window size, so this test is the guard for that defect on both the baseline and the receive handoff.
/// It does not use any API the baseline lacks, so the same file runs on either tree.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicMultiplexedWindowTests
{
    private const int Streams = 8;
    private const int PerStream = 768 * 1024;

    [TestMethod]
    [Timeout(120000)]
    public async Task EightStreamsReadingSmallPassTheConnectionWindowRepeatedly()
    {
        // 8 x 768 KiB is 6 MiB through one connection, so the 1 MiB connection window is crossed six times.
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancel.Token);

        listener.AdvertisedBidirectionalStreams = Streams;
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(
            new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
            }, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] body = new byte[PerStream];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)i;
        }

        // Each stream answers a small request with a large body, which is what a proxied HTTP/3 response is. The reader
        // never writes again, so no stream can be blocked behind its own unread echo, and the only way the transfer stops
        // is a credit update that did not leave. One accept runs at a time: the connection queues peer streams in order.
        Task serving = Task.Run(async () =>
        {
            var accepted = new ManagedQuicStream[Streams];
            for (int i = 0; i < Streams; i++)
            {
                accepted[i] = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            }

            var answering = new Task[Streams];
            for (int i = 0; i < Streams; i++)
            {
                int index = i;
                answering[index] = Answer(accepted[index], body, cancel.Token);
            }

            await Task.WhenAll(answering);
        }, cancel.Token);

        var opened = new ManagedQuicStream[Streams];
        for (int i = 0; i < Streams; i++)
        {
            opened[i] = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        }

        var reading = new Task[Streams];
        for (int i = 0; i < Streams; i++)
        {
            int index = i;
            reading[index] = Task.Run(async () =>
            {
                ManagedQuicStream stream = opened[index];
                await stream.WriteAsync(new byte[] { 0x01 }, completeWrites: true, cancel.Token);
                int got = await ReadSmall(stream, PerStream, cancel.Token);
                Assert.AreEqual(PerStream, got, "response length on stream " + index);
                Assert.AreEqual(0, await stream.ReadAsync(new byte[1], cancel.Token), "end of stream on stream " + index);
                await stream.DisposeAsync();
            }, cancel.Token);
        }

        await Task.WhenAll(reading);
        await serving;
    }

    private static async Task Answer(ManagedQuicStream inbound, byte[] body, CancellationToken cancellationToken)
    {
        byte[] request = new byte[8];
        while (await inbound.ReadAsync(request, cancellationToken) > 0)
        {
        }

        const int chunk = 1024;
        int sent = 0;
        while (sent < body.Length)
        {
            int take = Math.Min(chunk, body.Length - sent);
            bool last = sent + take == body.Length;
            await inbound.WriteAsync(body.AsMemory(sent, take), completeWrites: last, cancellationToken);
            sent += take;
        }

        await inbound.DisposeAsync();
    }

    private static async Task<int> ReadSmall(ManagedQuicStream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[256];
        int filled = 0;
        while (filled < length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, length - filled)), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        return filled;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
#pragma warning restore CA1416
