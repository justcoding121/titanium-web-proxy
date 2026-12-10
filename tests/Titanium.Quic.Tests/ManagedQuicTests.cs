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

[TestClass]
public sealed class ManagedQuicTests
{
    [TestMethod]
    public async Task LoopbackConnectsOneBidirectionalStreamAndCloses()
    {
        using X509Certificate2 certificate = Certificate();
        string? serverName = null;
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, hello, _) =>
            {
                serverName = hello.ServerName;
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                    },
                });
            },
        });
        AssertEphemeral(listener.LocalEndPoint.Port);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.AreEqual("localhost", serverName);
        AssertEphemeral(client.LocalEndPoint.Port);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] payload = RandomNumberGenerator.GetBytes(64);
        await outbound.WriteAsync(payload, cancel.Token);
        byte[] got = new byte[payload.Length];
        int read = 0;
        while (read < got.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0);
            read += count;
        }

        byte[] expected = SHA256.HashData(payload);
        byte[] actual = SHA256.HashData(got);
        Assert.IsTrue(expected.AsSpan().SequenceEqual(actual));
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task TwoStreamsKeepTheirBytesAndAFinEndsTheRead()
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream first = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream second = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream control = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        await first.WriteAsync("one"u8.ToArray(), cancel.Token);
        await first.CompleteWritesAsync(cancel.Token);
        await second.WriteAsync("two"u8.ToArray(), cancel.Token);
        await second.CompleteWritesAsync(cancel.Token);
        await control.WriteAsync("uni"u8.ToArray(), cancel.Token);
        await control.CompleteWritesAsync(cancel.Token);

        ManagedQuicStream readFirst = await server.AcceptInboundStreamAsync(cancel.Token);
        ManagedQuicStream readSecond = await server.AcceptInboundStreamAsync(cancel.Token);
        ManagedQuicStream readUni = await server.AcceptInboundUnidirectionalStreamAsync(cancel.Token);
        Assert.AreEqual("one", await ReadUntilEndAsync(readFirst, cancel.Token));
        Assert.AreEqual("two", await ReadUntilEndAsync(readSecond, cancel.Token));
        Assert.AreEqual("uni", await ReadUntilEndAsync(readUni, cancel.Token));
    }

    [TestMethod]
    public async Task PeerAcceptWaitsForTheStreamThePeerOpens()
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        using var stop = new CancellationTokenSource();
        Task<ManagedQuicStream> cancelled = server.AcceptPeerInitiatedStreamAsync(stop.Token).AsTask();
        await Task.Delay(30, cancel.Token);
        Assert.IsFalse(cancelled.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled);

        Task<ManagedQuicStream> waiting = server.AcceptPeerInitiatedStreamAsync(cancel.Token).AsTask();
        await Task.Delay(30, cancel.Token);
        Assert.IsFalse(waiting.IsCompleted);
        ManagedQuicStream uni = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        await uni.WriteAsync("u"u8.ToArray(), cancel.Token);
        await uni.CompleteWritesAsync(cancel.Token);
        ManagedQuicStream inboundUni = await waiting;
        Assert.AreEqual(QuicStreamType.Unidirectional, inboundUni.Type);
        Assert.AreEqual(2L, inboundUni.Id);

        ManagedQuicStream bidi = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await bidi.WriteAsync("b"u8.ToArray(), cancel.Token);
        await bidi.CompleteWritesAsync(cancel.Token);
        ManagedQuicStream inboundBidi = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(QuicStreamType.Bidirectional, inboundBidi.Type);
        Assert.AreEqual(0L, inboundBidi.Id);
        Assert.AreEqual("u", await ReadUntilEndAsync(inboundUni, cancel.Token));
        Assert.AreEqual("b", await ReadUntilEndAsync(inboundBidi, cancel.Token));
    }

    [TestMethod]
    public async Task AServerRepliesWhenTheClientAcceptsNoInboundBidirectionalStreams()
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            MaxInboundBidirectionalStreams = 0,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync("ping"u8.ToArray(), cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] request = new byte[4];
        int read = 0;
        while (read < request.Length)
        {
            int count = await inbound.ReadAsync(request.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0);
            read += count;
        }

        Assert.AreEqual("ping", System.Text.Encoding.UTF8.GetString(request));
        await inbound.WriteAsync("pong"u8.ToArray(), cancel.Token);
        await inbound.CompleteWritesAsync(cancel.Token);
        byte[] reply = new byte[4];
        read = 0;
        while (read < reply.Length)
        {
            int count = await outbound.ReadAsync(reply.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0);
            read += count;
        }

        Assert.AreEqual("pong", System.Text.Encoding.UTF8.GetString(reply));
    }

    [TestMethod]
    public async Task AWriteLargerThanTheCongestionWindowIsDelivered()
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] payload = RandomNumberGenerator.GetBytes(32 * 1024);
        await outbound.WriteAsync(payload, cancel.Token);
        byte[] got = new byte[payload.Length];
        int read = 0;
        while (read < got.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0);
            read += count;
        }

        Assert.IsTrue(SHA256.HashData(payload).AsSpan().SequenceEqual(SHA256.HashData(got)));
    }

    private static async Task<string> ReadUntilEndAsync(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        byte[] chunk = new byte[16];
        int total = 0;
        while (total < chunk.Length)
        {
            int count = await stream.ReadAsync(chunk.AsMemory(total), cancellationToken);
            if (count == 0)
            {
                break;
            }

            total += count;
        }

        return System.Text.Encoding.UTF8.GetString(chunk, 0, total);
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
