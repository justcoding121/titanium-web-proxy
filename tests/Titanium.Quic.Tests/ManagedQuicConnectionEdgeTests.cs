#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class ManagedQuicConnectionEdgeTests
{
    [TestMethod]
    public async Task AConnectWithoutAnEndpointOrATokenDoesNotOpen()
    {
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(async () => await ManagedQuicConnection.ConnectAsync(null!));
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(async () => await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions()));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await ManagedQuicConnection.ConnectAsync(
            new ManagedQuicClientConnectionOptions { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 9) },
            canceled.Token));
    }

    [TestMethod]
    public async Task OneConnectionOpensBidirectionalAndUnidirectionalStreams()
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
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int localPort = FreePort();
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            LocalEndPoint = new IPEndPoint(IPAddress.Loopback, localPort),
            HandshakeTimeout = TimeSpan.Zero,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = string.Empty, RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        Assert.AreEqual(localPort, client.LocalEndPoint.Port);
        await using ManagedQuicConnection server = await accepted;
        Assert.AreEqual("localhost", serverName);
        Assert.AreEqual(listener.LocalEndPoint, client.RemoteEndPoint);

        using var stopOpen = new CancellationTokenSource();
        stopOpen.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, stopOpen.Token));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await server.AcceptInboundStreamAsync(stopOpen.Token));
        ManagedQuicStream unidirectional = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream second = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        ManagedQuicStream secondAccept = await server.AcceptInboundStreamAsync(cancel.Token);
        ManagedQuicStream inboundUni = await server.AcceptInboundUnidirectionalStreamAsync(cancel.Token);
        Assert.AreEqual(2L, unidirectional.Id);
        Assert.AreEqual(0L, outbound.Id);
        Assert.AreEqual(4L, second.Id);
        Assert.AreEqual(0L, inbound.Id);
        Assert.AreEqual(4L, secondAccept.Id);
        Assert.AreEqual(2L, inboundUni.Id);

        using var closed = new CancellationTokenSource();
        closed.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await client.CloseAsync(1, closed.Token));
        await client.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task ASilentPeerTimesOutAndAnUnfinishedHandshakeOpensNothing()
    {
        using var sink = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)sink.LocalEndPoint!).Port;
        QuicException timed = await Assert.ThrowsExactlyAsync<QuicException>(async () => await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
            HandshakeTimeout = TimeSpan.FromMilliseconds(200),
        }));
        Assert.AreEqual(QuicError.ConnectionTimeout, timed.QuicError);
        Assert.AreEqual("The handshake timed out.", timed.Message);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        QuicException fast = await Assert.ThrowsExactlyAsync<QuicException>(async () => await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
            HandshakeTimeout = TimeSpan.FromMilliseconds(50),
        }, caller.Token));
        Assert.AreEqual(QuicError.ConnectionTimeout, fast.QuicError);

        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        using var transport = new IdleTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        await using var connection = new ManagedQuicConnection(session);
        QuicException open = await Assert.ThrowsExactlyAsync<QuicException>(async () => await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional));
        Assert.AreEqual("The handshake is not complete.", open.Message);
        QuicException accept = await Assert.ThrowsExactlyAsync<QuicException>(async () => await connection.AcceptInboundStreamAsync());
        Assert.AreEqual("The handshake is not complete.", accept.Message);
    }

    [TestMethod]
    public async Task AParkedReadCanBeCancelledAndTheStreamKeepsReading()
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
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(one, cancel.Token));

        // A read that is parked and then cancelled ends with the caller's token, and takes nothing from the next read.
        for (int round = 0; round < 3; round++)
        {
            using var stop = new CancellationTokenSource();
            Task<int> parked = inbound.ReadAsync(one, stop.Token).AsTask();
            await Task.Delay(30, cancel.Token);
            Assert.IsFalse(parked.IsCompleted);
            stop.Cancel();
            OperationCanceledException cancelled = await Assert.ThrowsAsync<OperationCanceledException>(async () => await parked);
            Assert.AreEqual(stop.Token, cancelled.CancellationToken);
        }

        // Reads that park and are woken by a write, over and over, on the one reused wait.
        for (byte value = 2; value < 60; value++)
        {
            Task<int> read = inbound.ReadAsync(one, cancel.Token).AsTask();
            await outbound.WriteAsync(new byte[] { value }, cancel.Token);
            Assert.AreEqual(1, await read);
            Assert.AreEqual(value, one[0]);
        }

        // A second reader at the same time is not supported, but both are woken and neither is lost.
        byte[] other = new byte[1];
        Task<int> firstReader = inbound.ReadAsync(one, cancel.Token).AsTask();
        Task<int> secondReader = inbound.ReadAsync(other, cancel.Token).AsTask();
        await Task.Delay(30, cancel.Token);
        await outbound.WriteAsync(new byte[] { 200 }, cancel.Token);
        await Task.WhenAny(firstReader, secondReader).WaitAsync(cancel.Token);
        await outbound.WriteAsync(new byte[] { 201 }, cancel.Token);
        Assert.AreEqual(1, await firstReader);
        Assert.AreEqual(1, await secondReader);

        await client.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AnIpv6LoopbackConnects()
    {
        using X509Certificate2 certificate = Certificate();
        string? serverName = null;
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.IPv6Loopback, 0),
            ConnectionOptionsCallback = (_, hello, _) =>
            {
                serverName = hello.ServerName;
                return ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                });
            },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "example.test", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Assert.AreEqual("example.test", serverName);
        Assert.AreEqual(AddressFamily.InterNetworkV6, client.LocalEndPoint.AddressFamily);
        await client.CloseAsync(0, cancel.Token);
        await server.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AFlushedStreamSendsItsBufferedBytes()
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
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "example.test", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 7 }, cancel.Token);
        await outbound.FlushBufferedAsync(cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(one, cancel.Token));
        Assert.AreEqual(7, one[0]);
        await client.CloseAsync(0, cancel.Token);
    }

    [TestMethod]
    public async Task AStalledFlushDoesNotIgnoreTheCloseToken()
    {
        using X509Certificate2 certificate = Certificate();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = ConnectedClientCore(certificate);
        using var transport = new StalledSendTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        await using var connection = new ManagedQuicConnection(session);

        // Park the actor turn inside a send so a second flush joins the in-flight turn.
        session.Close(0);
        Task firstFlush = session.FlushAsync().AsTask();
        await transport.SendStarted.WaitAsync(TimeSpan.FromSeconds(5));

        using var cancel = new CancellationTokenSource();
        Task close = connection.CloseAsync(0, cancel.Token).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(close.IsCompleted, "the close flush joins the in-flight actor turn");
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await close.WaitAsync(TimeSpan.FromSeconds(5)));

        transport.Release();
        await firstFlush.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static QuicConnectionCore ConnectedClientCore(X509Certificate2 certificate)
    {
        var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        byte[] clientId = [0xC1, 0xC1, 0xC1, 0xC1];
        byte[] serverId = [0x51, 0x51, 0x51, 0x51];
        var path = new PathInfo([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);
        client.StartClient(path, clientId, serverId, HandshakeParameters(client: true));
        server.StartServer(serverId, certificate, HandshakeParameters(client: false));
        byte[] buffer = new byte[16384];
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 16; i++)
        {
            int count = client.PollTransmit(now, buffer, out PathInfo sentPath);
            if (count > 0)
            {
                server.HandleDatagram(now, buffer.AsSpan(0, count), sentPath);
            }

            count = server.PollTransmit(now, buffer, out sentPath);
            if (count > 0)
            {
                client.HandleDatagram(now, buffer.AsSpan(0, count), sentPath);
            }
        }

        Assert.IsTrue(client.HandshakeComplete);
        return client;
    }

    private static byte[] HandshakeParameters(bool client)
    {
        byte[] clientId = [0xC1, 0xC1, 0xC1, 0xC1];
        byte[] serverId = [0x51, 0x51, 0x51, 0x51];
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? clientId : serverId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = serverId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static int FreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private sealed class StalledSendTransport : IUdpPacketTransport
    {
        private readonly TaskCompletionSource _sendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendStarted => _sendStarted.Task;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            _sendStarted.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            return datagram.Length;
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            SendAsync(datagrams.Span[0], destination, cancellationToken);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Release() => _release.TrySetResult();

        public void Dispose() => _release.TrySetResult();
    }

    private sealed class IdleTransport : IUdpPacketTransport
    {
        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) => ValueTask.FromResult(0);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) => ValueTask.FromResult(0);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
