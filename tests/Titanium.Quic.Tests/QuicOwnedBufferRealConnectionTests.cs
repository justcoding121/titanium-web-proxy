#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Buffers;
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
public sealed class QuicOwnedBufferRealConnectionTests
{
    private const int OwnedPayloadBytes = 65_526;

    [TestMethod]
    [Timeout(30000)]
    public async Task OwnedBufferReturnsOnlyAfterThePeerAcknowledgement()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream response = await server.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task<ManagedQuicStream> accept = client.AcceptPeerInitiatedStreamAsync(cancel.Token).AsTask();

        byte[] payload = new byte[OwnedPayloadBytes];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31) + (i >> 8) + 3);
        }

        byte[] received = new byte[payload.Length];
        int returned = 0;
        byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(rented, 0);
        Action<byte[]> overwrite = buffer =>
        {
            Interlocked.Increment(ref returned);
            Array.Fill(buffer, (byte)0xEE);
        };

        var progress = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = new SemaphoreSlim(0, 1);
        server.SessionForTest.HoldForTest = hold;

        await response.WriteOwnedAsync(rented, 0, payload.Length, completeWrites: false, overwrite, cancel.Token);
        ManagedQuicStream outbound = await accept.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Task<int> read = ReadAll(outbound, received, progress, cancel.Token);
        int atLeastTwoPackets = await progress.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.IsTrue(atLeastTwoPackets >= 2 * QuicNewReno.MaxDatagramSize, "the client processed at least two packets");
        Assert.AreEqual(0, Volatile.Read(ref returned), "the owned buffer must not return while the acknowledgement is held");
        CollectionAssert.AreEqual(payload.AsSpan(0, atLeastTwoPackets).ToArray(), received.AsSpan(0, atLeastTwoPackets).ToArray());

        server.SessionForTest.HoldForTest = null;
        hold.Release();

        int total = await read.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
        Assert.AreEqual(payload.Length, total);
        byte[] trigger = new byte[1];
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref returned) == 0 && DateTime.UtcNow < deadline)
        {
            await response.WriteAsync(trigger, cancel.Token);
            if (Volatile.Read(ref returned) == 0)
            {
                await Task.Delay(5, cancel.Token);
            }
        }

        Assert.AreEqual(1, Volatile.Read(ref returned), "the owned buffer returns after the acknowledgement");
        CollectionAssert.AreEqual(payload, received);
        await response.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task UnacknowledgedOwnedBuffersReturnExactlyOnceOnClose()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        bool serverDisposed = false;
        using var release = new ManualResetEventSlim(false);
        using var held = new ManualResetEventSlim(false);
        Task hold = Task.Run(() =>
        {
            client.SessionForTest.RunWithGate(() =>
            {
                held.Set();
                release.Wait();
            });
        });
        try
        {
            ManagedQuicStream response = await server.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);

            const int bufferCount = 8;
            int[] returns = new int[bufferCount];

            Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(10)), "the client gate was acquired");
            response.FastForwardSendForTest((long)QuicFlow.ReceiveWindowBytes, 0);

            for (int index = 0; index < bufferCount; index++)
            {
                int slot = index;
                byte[] rented = ArrayPool<byte>.Shared.Rent(QuicBufferCache.StreamBytes);
                await response.WriteOwnedAsync(
                    rented,
                    0,
                    QuicBufferCache.StreamBytes,
                    completeWrites: false,
                    buffer =>
                    {
                        Interlocked.Increment(ref returns[slot]);
                        Array.Fill(buffer, (byte)0xEE);
                    },
                    cancel.Token);
            }

            Assert.AreEqual(0, ReturnedCount(returns, bufferCount), "nothing is acknowledged before the connection closes");

            serverDisposed = true;
            await server.DisposeAsync();

            Assert.IsTrue(
                SpinWait.SpinUntil(() => ReturnedCount(returns, bufferCount) == bufferCount, TimeSpan.FromSeconds(10)),
                "every owned buffer returned after the connection closed");
            for (int i = 0; i < bufferCount; i++)
            {
                Assert.AreEqual(1, Volatile.Read(ref returns[i]), "buffer " + i + " returned exactly once");
            }

            await response.DisposeAsync();
        }
        finally
        {
            release.Set();
            await hold;
            if (!serverDisposed)
            {
                await server.DisposeAsync();
            }
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AnOwnedSendThatThrowsBeforeAcceptanceReturnsTheBufferOnce()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);

        int returned = 0;
        byte[] rented = ArrayPool<byte>.Shared.Rent(8192);
        client.SessionForTest.CoreForTest.SendStreamOwnedThrowForTest = 1;
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () =>
            await outbound.WriteOwnedAsync(
                rented,
                0,
                8192,
                completeWrites: false,
                buffer =>
                {
                    Interlocked.Increment(ref returned);
                    ArrayPool<byte>.Shared.Return(buffer);
                },
                cancel.Token));
        client.SessionForTest.CoreForTest.SendStreamOwnedThrowForTest = 0;
        Assert.AreEqual(1, Volatile.Read(ref returned), "a send that threw before acceptance returned the buffer once");
        await outbound.DisposeAsync();
    }

    private static int ReturnedCount(int[] returns, int written)
    {
        int returned = 0;
        for (int i = 0; i < written; i++)
        {
            if (Volatile.Read(ref returns[i]) == 1)
            {
                returned++;
            }
        }

        return returned;
    }

    private static async Task<int> ReadAll(ManagedQuicStream stream, byte[] buffer, TaskCompletionSource<int> progress, CancellationToken cancellationToken)
    {
        int filled = 0;
        bool signaled = false;
        while (filled < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
            if (!signaled && filled >= 2 * QuicNewReno.MaxDatagramSize)
            {
                signaled = true;
                progress.TrySetResult(filled);
            }
        }

        if (!signaled)
        {
            progress.TrySetResult(filled);
        }

        return filled;
    }

    private static async Task<ManagedQuicListener> Listen(X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        return await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancellationToken);
    }

    private static Task<ManagedQuicConnection> Connect(ManagedQuicListener listener, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancellationToken).AsTask();

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
#pragma warning restore CA1416
