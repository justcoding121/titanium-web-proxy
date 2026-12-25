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

/// <summary>
///     A coalesced owned write hands its buffer to the large slot and returns it only after the actor copied the
///     bytes. The returner here overwrites the array the moment it is called, so a premature return would corrupt
///     the bytes the peer receives.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicOwnedCoalescedOverwriteTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task CoalescedOwnedLargeWriteKeepsTheBytesWhenTheReturnerOverwritesTheArray()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        ManagedQuicStream first = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream second = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);

        int returned = 0;
        byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(rented, 0);
        Action<byte[]> overwrite = buffer =>
        {
            Interlocked.Increment(ref returned);
            Array.Fill(buffer, (byte)0xFF);
        };

        await first.WriteOwnedAsync(rented, 0, payload.Length, completeWrites: false, overwrite, cancel.Token);

        ManagedQuicStream inboundFirst = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] got = new byte[payload.Length];
        Assert.AreEqual(payload.Length, await ReadAll(inboundFirst, got, cancel.Token));
        CollectionAssert.AreEqual(payload, got, "the coalesced large write must send the original bytes, not the overwritten array");
        Assert.AreEqual(1, Volatile.Read(ref returned), "the returner runs exactly once");

        await first.DisposeAsync();
        await second.DisposeAsync();
        await inboundFirst.DisposeAsync();
    }

    private static async Task<int> ReadAll(ManagedQuicStream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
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
