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
/// A stream offset past <see cref="int.MaxValue"/> used to be narrowed to <see cref="int"/> on the way from the stream
/// to the receive ring, so a read returned zero forever. These tests move a stream to a 2 GiB offset through a test
/// hook and cross the boundary with a few bytes, instead of moving 2 GiB on the wire.
/// </summary>
[TestClass]
public sealed class QuicStreamOffsetOverflowTests
{
    private const long NearTheLimit = int.MaxValue - 20;

    [TestMethod]
    public void FlowDeliversExtendsTheWindowAndDetectsCloseAcrossTwoGiB()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(), client: false);
        flow.SetPeer(Parameters());
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));
        flow.FastForwardReceiveForTest(id, NearTheLimit, ahead: 1000);

        byte[] first = Pattern(0, 16);
        byte[] second = Pattern(16, 16);
        Assert.IsTrue(flow.AcceptStream(id, (ulong)NearTheLimit, first, out _));
        Assert.IsTrue(flow.AcceptStream(id, (ulong)NearTheLimit + 16, second, out _));

        // Delivery: the second read starts beyond int.MaxValue, where an int offset is negative.
        byte[] buffer = new byte[16];
        Assert.AreEqual(16, flow.CopyDelivered(id, NearTheLimit, buffer));
        CollectionAssert.AreEqual(first, buffer);
        Assert.AreEqual(16, flow.CopyDelivered(id, NearTheLimit + 16, buffer));
        CollectionAssert.AreEqual(second, buffer);
        long consumed = NearTheLimit + 32;
        Assert.IsTrue(consumed > int.MaxValue);
        Assert.AreEqual(0, flow.CopyDelivered(id, consumed, buffer));

        // Read-window extension: the credit is granted from the 64-bit consumed count.
        Assert.IsTrue(flow.TryExtendReadWindow(id, consumed, out ulong streamLimit, out ulong connectionLimit));
        Assert.AreEqual((ulong)consumed + QuicFlow.StreamReceiveWindowBytes, streamLimit);
        Assert.IsTrue(connectionLimit > (ulong)consumed);
        Assert.IsFalse(flow.TryExtendReadWindow(id, consumed, out _, out _));

        // Close detection: open until the FIN, then closed at the final size.
        Assert.IsFalse(flow.IsStreamReadClosed(id, consumed));
        Assert.IsTrue(flow.AcceptStream(id, (ulong)consumed, [], out _, fin: true));
        Assert.IsTrue(flow.IsStreamReadClosed(id, consumed));
        Assert.IsFalse(flow.IsStreamReadClosed(id, consumed - 1));
    }

    [TestMethod]
    public async Task StreamReadsAndClosesAcrossTwoGiBWithoutMovingTwoGiB()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);

        // One byte brings the stream up on the server, then both sides jump to the same offset.
        await outbound.WriteAsync(new byte[] { 0x5a }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] head = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(head, cancel.Token));

        // A 1000-byte window is tight, so the reads below must extend it from an offset past int.MaxValue.
        inbound.FastForwardReceiveForTest(NearTheLimit, ahead: 1000);
        outbound.FastForwardSendForTest(NearTheLimit, ahead: 1000);

        const int total = 5000;
        byte[] payload = Pattern(0, total);
        Task write = Task.Run(async () =>
        {
            await outbound.WriteAsync(payload, cancel.Token);
            await outbound.CompleteWritesAsync(cancel.Token);
        }, cancel.Token);

        byte[] received = new byte[total];
        int read = 0;
        while (true)
        {
            int count = await inbound.ReadAsync(received.AsMemory(read), cancel.Token);
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        await write;
        Assert.AreEqual(total, read);
        Assert.IsTrue(NearTheLimit + (long)read > int.MaxValue);
        CollectionAssert.AreEqual(payload, received);

        // Close detection: the stream reports the end, again, after the final size passed int.MaxValue.
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[8], cancel.Token));
    }

    private static byte[] Pattern(int start, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)((start + i) * 7 + 3);
        }

        return bytes;
    }

    private static QuicTransportParameters Parameters()
    {
        return new QuicTransportParameters
        {
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
