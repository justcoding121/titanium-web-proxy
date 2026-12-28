#pragma warning disable CA1416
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

[TestClass]
[DoNotParallelize]
public sealed class QuicConnectionSessionArm9RssTests
{
    private const int PayloadBytes = QuicBufferCache.StreamBytes + 8192;

    [TestMethod]
    [Timeout(30000)]
    public async Task SendAndScheduleFlush_SplitsAboveTheStreamSlot_AndDeliversExactBytesAndFin()
    {
        var (listener, client, server, certificate, cancel) = await ConnectAsync();
        try
        {
            Task<ManagedQuicStream> accept = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
            ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            ManagedQuicStream inbound = await accept.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            byte[] payload = Pattern(PayloadBytes);

            int maxRent = 0;
            int rentCount = 0;
            QuicBufferCache.OnStreamRentForTest = minimum =>
            {
                Interlocked.Increment(ref rentCount);
                int seen;
                while ((seen = Volatile.Read(ref maxRent)) < minimum
                       && Interlocked.CompareExchange(ref maxRent, minimum, seen) != seen)
                {
                }
            };

            try
            {
                bool completed = false;
                ulong written = 0;
                Assert.IsTrue(outbound.Session!.SendAndScheduleFlush(
                    outbound, payload, completeWrites: true, ref completed, ref written));
                Assert.IsTrue(completed, "the final chunk must complete the send side");
                Assert.AreEqual((ulong)payload.Length, written);

                Assert.IsTrue(Volatile.Read(ref rentCount) >= 2,
                    "a payload past the stream slot must be queued as more than one chunk");
                Assert.IsTrue(Volatile.Read(ref maxRent) <= QuicBufferCache.StreamBytes,
                    "no stream rent may exceed the 64 KiB stream slot");

                byte[] received = await ReadToFinAsync(inbound, payload.Length, cancel.Token);
                CollectionAssert.AreEqual(payload, received);
            }
            finally
            {
                QuicBufferCache.OnStreamRentForTest = null;
                await outbound.DisposeAsync();
            }
        }
        finally
        {
            await DisposeAsync(server, client, listener, certificate, cancel);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ManagedStreamWrite_AboveTheStreamSlot_DeliversExactBytesAndFinFromSohRents()
    {
        var (listener, client, server, certificate, cancel) = await ConnectAsync();
        try
        {
            Task<ManagedQuicStream> accept = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
            ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            ManagedQuicStream inbound = await accept.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            byte[] payload = Pattern(PayloadBytes);

            int maxRent = 0;
            int rentCount = 0;
            QuicBufferCache.OnStreamRentForTest = minimum =>
            {
                Interlocked.Increment(ref rentCount);
                int seen;
                while ((seen = Volatile.Read(ref maxRent)) < minimum
                       && Interlocked.CompareExchange(ref maxRent, minimum, seen) != seen)
                {
                }
            };

            try
            {
                await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

                Assert.IsTrue(Volatile.Read(ref rentCount) >= 2,
                    "the stream write must be sliced into more than one SOH chunk");
                Assert.IsTrue(Volatile.Read(ref maxRent) <= QuicBufferCache.StreamBytes,
                    "no stream rent may exceed the 64 KiB stream slot");

                byte[] received = await ReadToFinAsync(inbound, payload.Length, cancel.Token);
                CollectionAssert.AreEqual(payload, received);
            }
            finally
            {
                QuicBufferCache.OnStreamRentForTest = null;
                await outbound.DisposeAsync();
            }
        }
        finally
        {
            await DisposeAsync(server, client, listener, certificate, cancel);
        }
    }

    private static async Task<byte[]> ReadToFinAsync(ManagedQuicStream inbound, int expectedLength, CancellationToken token)
    {
        byte[] received = new byte[expectedLength];
        int filled = 0;
        while (true)
        {
            int read = await inbound.ReadAsync(received.AsMemory(filled), token);
            if (read == 0)
            {
                break;
            }

            filled += read;
            Assert.IsTrue(filled <= expectedLength, "the peer received more bytes than were written");
        }

        Assert.AreEqual(expectedLength, filled, "the peer must observe FIN right after the payload");
        return received;
    }

    private static byte[] Pattern(int length)
    {
        var payload = new byte[length];
        for (int i = 0; i < length; i++)
        {
            payload[i] = (byte)((i * 31) + (i >> 8));
        }

        return payload;
    }

    private static async Task<(ManagedQuicListener Listener, ManagedQuicConnection Client, ManagedQuicConnection Server, X509Certificate2 Certificate, CancellationTokenSource Cancel)> ConnectAsync()
    {
        X509Certificate2 certificate = Certificate();
        var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        ManagedQuicConnection server = await accepted;
        return (listener, client, server, certificate, cancel);
    }

    private static async Task DisposeAsync(
        ManagedQuicConnection server, ManagedQuicConnection client, ManagedQuicListener listener, X509Certificate2 certificate, CancellationTokenSource cancel)
    {
        await server.DisposeAsync();
        await client.DisposeAsync();
        await listener.DisposeAsync();
        certificate.Dispose();
        cancel.Dispose();
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
