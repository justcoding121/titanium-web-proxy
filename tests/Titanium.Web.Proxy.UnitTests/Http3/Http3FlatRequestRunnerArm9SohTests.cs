#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests.Http3;

[TestClass]
[DoNotParallelize]
public sealed class Http3FlatRequestRunnerArm9SohTests
{
    [TestMethod]
    [Timeout(30000)]
    public async Task WriteH3BodyAsync_WithA64KiBBody_WritesExactFramesAndFinFromSohRents()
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        Task<ManagedQuicStream> accept = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        var stream = new Http3QuicStream(outbound);

        byte[] qpack = H3SessionlessDispatch.StatusBlock(200);
        byte[] body = new byte[64 * 1024];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)((i * 31) + (i >> 8));
        }

        int maxRent = 0;
        int rentCount = 0;
        H3FlatRequestRunner.OnBodyWireRentForTest = length =>
        {
            Interlocked.Increment(ref rentCount);
            int seen;
            while ((seen = Volatile.Read(ref maxRent)) < length
                   && Interlocked.CompareExchange(ref maxRent, length, seen) != seen)
            {
            }
        };

        try
        {
            await H3FlatRequestRunner.WriteBodyForTestAsync(stream, qpack, body);

            ManagedQuicStream inbound = await accept.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            byte[] expected = ExpectedH3Response(qpack, body);
            byte[] received = new byte[expected.Length + 16];
            int filled = 0;
            while (filled < received.Length)
            {
                int read = await inbound.ReadAsync(received.AsMemory(filled), cancel.Token);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            Assert.AreEqual(expected.Length, filled, "the peer must receive HEADERS + DATA followed by FIN");
            CollectionAssert.AreEqual(expected, received.AsSpan(0, expected.Length).ToArray());
            Assert.IsTrue(Volatile.Read(ref rentCount) >= 2, "the split path must rent the header and payload pieces");
            Assert.IsTrue(Volatile.Read(ref maxRent) <= H3FlatRequestRunner.MaxSohRentBytes,
                "every rent in WriteH3BodyAsync must stay at or below 65,536 bytes");
        }
        finally
        {
            H3FlatRequestRunner.OnBodyWireRentForTest = null;
        }
    }

    [TestMethod]
    public void ReturnToPool_ReturnsAGrownBufferAndResetsToTheSmallBuffer()
    {
        Assert.IsTrue(H3FlatRequestRunner.TryTake(out var runner));
        bool returned = false;
        try
        {
            Assert.IsFalse(runner.WideForTest);
            Assert.AreEqual(4096, runner.BufferLengthForTest);

            runner.GrowBufferForTest(9000);
            Assert.IsTrue(runner.WideForTest);
            int grown = runner.BufferLengthForTest;
            Assert.IsTrue(grown >= 9000, "the runner grew for a large frame");

            H3FlatRequestRunner.ReturnUnused(runner);
            returned = true;

            Assert.IsTrue(H3FlatRequestRunner.TryTake(out var again));
            returned = false;
            Assert.AreSame(runner, again, "the same runner returns from the pool");
            Assert.IsFalse(again.WideForTest, "a pooled runner must not keep a grown wide buffer");
            Assert.AreEqual(4096, again.BufferLengthForTest);
            Assert.AreNotEqual(grown, again.BufferLengthForTest);

            H3FlatRequestRunner.ReturnUnused(again);
            returned = true;
        }
        finally
        {
            if (!returned)
            {
                H3FlatRequestRunner.ReturnUnused(runner);
            }
        }
    }

    private static byte[] ExpectedH3Response(byte[] qpack, byte[] body)
    {
        using var expected = new MemoryStream();
        var headers = new byte[16 + qpack.Length];
        int headerLength = Titanium.Http3.Http3FrameCodec.Write(headers, Titanium.Http3.Http3FrameType.Headers, qpack);
        expected.Write(headers, 0, headerLength);
        var data = new byte[16 + body.Length];
        int dataLength = Titanium.Http3.Http3FrameCodec.Write(data, Titanium.Http3.Http3FrameType.Data, body);
        expected.Write(data, 0, dataLength);
        return expected.ToArray();
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
