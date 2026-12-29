#pragma warning disable CA1416
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

public sealed partial class H3OneThreadLoopTests
{
    [TestMethod]
    [Timeout(30000)]
    public async Task BatchedOneRttReceiveStillAcknowledgesAndKeepsTheIdleTimer()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                IdleTimeout = TimeSpan.FromSeconds(30),
            }),
        });
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        await using ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await accept;

        const int messages = 48;
        var payload = new byte[64];
        var sink = new byte[64];
        for (int i = 0; i < messages; i++)
        {
            payload[0] = (byte)i;
            await outbound.WriteAsync(payload, cancel.Token);
            int read = await inbound.ReadAsync(sink, cancel.Token);
            Assert.AreEqual(payload.Length, read);
            Assert.AreEqual(payload[0], sink[0]);
        }

        Assert.IsFalse(pair.Server.SessionForTest.HasPendingHello, "an established connection has no pending hello");
        Assert.AreNotEqual(0, pair.Server.SessionForTest.NextTimeoutTicksFast(), "idle or loss timer stays armed after a receive batch");
        await outbound.CompleteWritesAsync(cancel.Token);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task VolatilePeerStopAndHelloFlagsMatchTheLockedState()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.IsFalse(pair.Server.SessionForTest.HasPendingHello);
        Assert.IsFalse(pair.Client.SessionForTest.HasPendingHello);

        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        await using ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await accept;
        var buffer = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(buffer, cancel.Token));
        Assert.IsFalse(outbound.PeerStoppedSending);
        Assert.IsFalse(inbound.ClientResetObserved);

        inbound.Abort(QuicAbortDirection.Read, 0x10c);
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (!outbound.PeerStoppedSending && DateTime.UtcNow < until)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(outbound.PeerStoppedSending, "STOP_SENDING is visible without relying on a stale clear flag");
        Assert.IsTrue(outbound.PeerStoppedSending, "a second volatile read still reports the peer stop");
        Assert.IsFalse(pair.Server.SessionForTest.HasPendingHello);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ReusedClientStreamShellDoesNotKeepThePreviousPeerStop()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        await using Pair pair = await Connect(listener);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicStream> accept = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await accept;
        var buffer = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(buffer, cancel.Token));

        inbound.Abort(QuicAbortDirection.Read, 0x10c);
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (!outbound.PeerStoppedSending && DateTime.UtcNow < until)
        {
            await Task.Delay(10, cancel.Token);
        }

        Assert.IsTrue(outbound.PeerStoppedSending, "the first stream observed STOP_SENDING");
        inbound.Dispose();
        outbound.Dispose();
        Assert.IsTrue(pair.Server.SessionForTest.PooledStreamShells >= 1, "the aborted server shell returned to the pool");

        Task<ManagedQuicStream> acceptNext = pair.Server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        await using ManagedQuicStream nextOutbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await nextOutbound.WriteAsync(new byte[] { 2 }, cancel.Token);
        ManagedQuicStream nextInbound = await acceptNext;
        Assert.AreEqual(1, await nextInbound.ReadAsync(buffer, cancel.Token));
        Assert.AreEqual(2, buffer[0]);
        Assert.IsFalse(nextInbound.PeerStoppedSending, "a reused shell must not inherit the previous stream stop");
        Assert.IsFalse(nextInbound.ClientResetObserved, "a reused shell must not inherit the previous stream reset");
        nextInbound.Dispose();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task OneThreadLoopFollowsAReboundSourceAddress()
    {
        RequireLinuxLoop();
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var relay = new LoopbackRebindRelay(listener.LocalEndPoint);
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = relay.FrontEnd,
            ClientAuthenticationOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 3, 1, 4 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        var echo = new byte[3];
        Assert.AreEqual(3, await inbound.ReadAsync(echo, cancel.Token));
        await inbound.WriteAsync(echo, cancel.Token);
        Assert.AreEqual(3, await outbound.ReadAsync(echo, cancel.Token));

        IPEndPoint before = server.RemoteEndPoint;
        relay.Rebind();
        Assert.AreNotEqual(before, relay.ServerSideEndPoint);

        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (!server.RemoteEndPoint.Equals(relay.ServerSideEndPoint) && DateTime.UtcNow < until)
        {
            await outbound.WriteAsync(new byte[] { 1, 5, 9 }, cancel.Token);
            Assert.AreEqual(3, await inbound.ReadAsync(echo, cancel.Token));
            await inbound.WriteAsync(echo, cancel.Token);
            Assert.AreEqual(3, await outbound.ReadAsync(echo, cancel.Token));
        }

        Assert.AreEqual(relay.ServerSideEndPoint, server.RemoteEndPoint, "RFC 9000 migration updates the stored peer address");
        await outbound.WriteAsync(new byte[] { 2, 6, 5 }, completeWrites: true, cancel.Token);
        Assert.AreEqual(3, await inbound.ReadAsync(echo, cancel.Token));
        CollectionAssert.AreEqual(new byte[] { 2, 6, 5 }, echo);
    }

    private sealed class LoopbackRebindRelay : IDisposable
    {
        private readonly IPEndPoint _listener;
        private readonly System.Net.Sockets.Socket _front = new(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        private readonly CancellationTokenSource _stop = new();
        private readonly System.Collections.Generic.List<System.Net.Sockets.Socket> _sockets = [];
        private readonly object _gate = new();
        private System.Net.Sockets.Socket _current;
        private EndPoint? _client;

        internal LoopbackRebindRelay(IPEndPoint listener)
        {
            _listener = listener;
            _front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            FrontEnd = (IPEndPoint)_front.LocalEndPoint!;
            _current = NewServerSide();
            _ = ForwardFromClientAsync();
        }

        internal IPEndPoint FrontEnd { get; }

        internal IPEndPoint ServerSideEndPoint
        {
            get
            {
                lock (_gate)
                {
                    return (IPEndPoint)_current.LocalEndPoint!;
                }
            }
        }

        internal void Rebind()
        {
            lock (_gate)
            {
                _current = NewServerSide();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _front.Dispose();
            lock (_gate)
            {
                foreach (System.Net.Sockets.Socket socket in _sockets)
                {
                    socket.Dispose();
                }
            }

            _stop.Dispose();
        }

        private System.Net.Sockets.Socket NewServerSide()
        {
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            lock (_gate)
            {
                _sockets.Add(socket);
            }

            _ = ForwardFromServerAsync(socket);
            return socket;
        }

        private async Task ForwardFromClientAsync()
        {
            var buffer = new byte[65536];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    System.Net.Sockets.SocketReceiveFromResult received = await _front.ReceiveFromAsync(buffer, System.Net.Sockets.SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    _client = received.RemoteEndPoint;
                    System.Net.Sockets.Socket current;
                    lock (_gate)
                    {
                        current = _current;
                    }

                    await current.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), System.Net.Sockets.SocketFlags.None, _listener, _stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
            }
        }

        private async Task ForwardFromServerAsync(System.Net.Sockets.Socket socket)
        {
            var buffer = new byte[65536];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    System.Net.Sockets.SocketReceiveFromResult received = await socket.ReceiveFromAsync(buffer, System.Net.Sockets.SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    EndPoint? client = _client;
                    if (client is not null)
                    {
                        await _front.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), System.Net.Sockets.SocketFlags.None, client, _stop.Token);
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
            }
        }
    }
}
