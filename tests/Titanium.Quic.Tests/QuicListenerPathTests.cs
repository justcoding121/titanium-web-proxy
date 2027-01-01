#pragma warning disable CA1416 // The test names the BCL error type. It does not open a platform listener.
using System;
using System.Collections.Generic;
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

/// <summary>The listener's receive path with several peers on one socket.</summary>
[TestClass]
public sealed class QuicListenerPathTests
{
    [TestMethod]
    public async Task TwoPeersSendingAtOnceKeepTheirOwnBytes()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task<ManagedQuicConnection> acceptFirst = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection first = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
        await using ManagedQuicConnection firstServer = await acceptFirst;
        Task<ManagedQuicConnection> acceptSecond = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection second = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
        await using ManagedQuicConnection secondServer = await acceptSecond;

        const int total = 384 * 1024;
        Task<byte[]> firstRead = ReceiveAsync(firstServer, total, cancel.Token);
        Task<byte[]> secondRead = ReceiveAsync(secondServer, total, cancel.Token);
        await Task.WhenAll(SendAsync(first, total, seed: 1, cancel.Token), SendAsync(second, total, seed: 2, cancel.Token));
        byte[] fromFirst = await firstRead;
        byte[] fromSecond = await secondRead;

        AssertPattern(fromFirst, seed: 1);
        AssertPattern(fromSecond, seed: 2);
    }

    [TestMethod]
    public async Task PeersThatConnectTogetherEachGetTheirOwnConnectionAndAddress()
    {
        // Sixteen first flights reach the socket within microseconds of each other, so on a batch read several of them
        // are taken by one call. Each connection must still be keyed by its own source address.
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        const int peers = 16;
        var accepts = new Task<ManagedQuicConnection>[peers];
        for (int i = 0; i < peers; i++)
        {
            accepts[i] = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        }

        var connects = new Task<ManagedQuicConnection>[peers];
        for (int i = 0; i < peers; i++)
        {
            ManagedQuicClientConnectionOptions options = Client(listener.LocalEndPoint);
            connects[i] = ManagedQuicConnection.ConnectAsync(options, cancel.Token).AsTask();
        }

        ManagedQuicConnection[] clients = await Task.WhenAll(connects);
        ManagedQuicConnection[] servers = await Task.WhenAll(accepts);
        try
        {
            var remotes = new HashSet<IPEndPoint>();
            foreach (ManagedQuicConnection server in servers)
            {
                Assert.IsTrue(remotes.Add(server.RemoteEndPoint), "two connections share a remote address");
            }

            foreach (ManagedQuicConnection client in clients)
            {
                Assert.IsTrue(remotes.Contains(client.LocalEndPoint), "a client's own address is the remote of one server connection");
            }

            // Each client sends its own pattern and its server connection must hold exactly those bytes.
            var reads = new Task<byte[]>[peers];
            var sends = new Task[peers];
            var byRemote = new Dictionary<IPEndPoint, ManagedQuicConnection>();
            foreach (ManagedQuicConnection server in servers)
            {
                byRemote[server.RemoteEndPoint] = server;
            }

            for (int i = 0; i < peers; i++)
            {
                reads[i] = ReceiveAsync(byRemote[clients[i].LocalEndPoint], 20_000, cancel.Token);
                sends[i] = SendAsync(clients[i], 20_000, seed: i + 1, cancel.Token);
            }

            await Task.WhenAll(sends);
            for (int i = 0; i < peers; i++)
            {
                AssertPattern(await reads[i], seed: i + 1);
            }
        }
        finally
        {
            foreach (ManagedQuicConnection client in clients)
            {
                await client.DisposeAsync();
            }

            foreach (ManagedQuicConnection server in servers)
            {
                await server.DisposeAsync();
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task AStalledConnectionDoesNotStopTheNextDatagram()
    {
        // One connection's worker is held inside Handle for a datagram that arrives after the handshake. The listener must still
        // post its next receive promptly and route another connection's datagram while the first is stuck. Before the short-header
        // queue, every established datagram was handled on the listener thread, so the whole listener stopped behind one worker.
        // Disable the Linux one-thread loop for this test because HoldForTest blocks Handle() synchronously on the calling thread,
        // which would freeze a shared one-thread shard loop if both connections hash to the same shard.
        int previous = H3OneThreadGate.DisableForTest();
        try
        {
            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromSeconds(10));
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            Task<ManagedQuicConnection> acceptStalled = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection stalledClient = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
            await using ManagedQuicConnection stalledServer = await acceptStalled;
            Task<ManagedQuicConnection> acceptOther = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection otherClient = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
            await using ManagedQuicConnection otherServer = await acceptOther;

            // Now hold the first connection's worker. A gate with no credit makes the next short-header datagram for it block.
            using var hold = new SemaphoreSlim(0, 1);
            stalledServer.SessionForTest.HoldForTest = hold;
            ManagedQuicStream stalledStream = await stalledClient.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await stalledStream.WriteAsync("held"u8.ToArray(), cancel.Token);

            // The stalled connection's datagram is now parked in its own queue, off the listener. The listener must still take and
            // answer an ordinary request on the other connection.
            ManagedQuicStream otherStream = await otherClient.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            Task<byte[]> otherRead = ReceiveAsync(otherServer, 4, cancel.Token);
            Task otherWrite = Task.Run(async () =>
            {
                await otherStream.WriteAsync("free"u8.ToArray(), cancel.Token);
                await otherStream.CompleteWritesAsync(cancel.Token);
            }, cancel.Token);

            byte[] received = await otherRead.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);
            await otherWrite;
            CollectionAssert.AreEqual("free"u8.ToArray(), received);

            // Release the stalled worker so the test's connections can be disposed normally.
            hold.Release();
        }
        finally
        {
            H3OneThreadGate.RestoreForTest(previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    public void AQueuedBatchKeepsEachSourceAddress()
    {
        using var receiver = new UdpSocketTransport();
        using var first = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var second = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        first.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        second.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.AreEqual(0, receiver.ReceiveQueued(32));
        for (int i = 0; i < 6; i++)
        {
            (i % 2 == 0 ? first : second).SendTo(new byte[] { (byte)i, 7, 7 }, receiver.LocalEndpoint);
        }

        if (OperatingSystem.IsMacOS())
        {
            // SendTo returns before a loopback datagram is queued, and a pending report covers only one of them. Take the
            // non-blocking drain one datagram at a time until all six have arrived or the wait times out.
            long deadline = Environment.TickCount64 + 2000;
            var sources = new List<(byte First, IPEndPoint Remote)>();
            while (sources.Count < 6 && Environment.TickCount64 < deadline)
            {
                if (receiver.ReceiveQueued(1) == 1)
                {
                    sources.Add((receiver.QueuedDatagram(0)[0], receiver.QueuedRemote(0)));
                    continue;
                }

                Thread.Sleep(1);
            }

            Assert.AreEqual(6, sources.Count);
            for (int i = 0; i < sources.Count; i++)
            {
                Assert.AreEqual(i, sources[i].First);
                Assert.AreEqual((IPEndPoint)(i % 2 == 0 ? first : second).LocalEndPoint!, sources[i].Remote);
            }

            Assert.AreEqual(0, receiver.ReceiveQueued(32));
            return;
        }

        int count = receiver.ReceiveQueued(32);
        // Linux drains with recvmmsg when the offload is on, and returns nothing when it is off. Windows and macOS drain with a non-blocking
        // ReceiveFrom whether or not the send offload is on. Anywhere else the listener still takes these one at a time.
        bool drains = OperatingSystem.IsWindows()
            || OperatingSystem.IsMacOS()
            || (OperatingSystem.IsLinux() && System.Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD") != "0");
        if (!drains)
        {
            Assert.AreEqual(0, count);
            return;
        }

        Assert.AreEqual(6, count);
        for (int i = 0; i < count; i++)
        {
            Assert.AreEqual(i, receiver.QueuedDatagram(i)[0]);
            Assert.AreEqual((IPEndPoint)(i % 2 == 0 ? first : second).LocalEndPoint!, receiver.QueuedRemote(i));
        }

        Assert.AreEqual(0, receiver.ReceiveQueued(32));
    }

    [TestMethod]
    public async Task TheHandshakeTimerStillFiresWhileAnotherPeerKeepsTheSocketBusy()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromMilliseconds(600));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task<ManagedQuicConnection> acceptBusy = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection busy = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
        await using ManagedQuicConnection busyServer = await acceptBusy;

        // A real client Initial, captured from a socket that never answers the server, is replayed from a socket that
        // never reads the server's reply. That connection's handshake cannot finish, so only the listener's timers can end it.
        byte[] initial = await CaptureInitialAsync(cancel.Token);
        Task<ManagedQuicConnection> acceptStalled = listener.AcceptConnectionAsync(cancel.Token).AsTask();

        long delivered = 0;
        using var stop = new CancellationTokenSource();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, stop.Token);
        Task drain = Task.Run(async () =>
        {
            ManagedQuicStream inbound = await busyServer.AcceptInboundStreamAsync(cancel.Token);
            var buffer = new byte[64 * 1024];
            while (!stop.IsCancellationRequested)
            {
                int read = await inbound.ReadAsync(buffer, work.Token);
                if (read == 0)
                {
                    return;
                }

                Interlocked.Add(ref delivered, read);
            }
        }, cancel.Token);
        await using ManagedQuicStream outbound = await busy.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task flood = Task.Run(async () =>
        {
            var chunk = new byte[8 * 1024];
            while (!stop.IsCancellationRequested)
            {
                await outbound.WriteAsync(chunk, work.Token);
                await Task.Yield();
            }
        }, cancel.Token);

        using var replay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        replay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        while (Interlocked.Read(ref delivered) < 256 * 1024)
        {
            await Task.Delay(5, cancel.Token);
        }

        long before = Interlocked.Read(ref delivered);
        replay.SendTo(initial, listener.LocalEndPoint);
        QuicException timedOut = await Assert.ThrowsExactlyAsync<QuicException>(async () => await acceptStalled.WaitAsync(TimeSpan.FromSeconds(20)));
        long after = Interlocked.Read(ref delivered);
        stop.Cancel();
        try
        {
            await Task.WhenAll(flood, drain);
        }
        catch (Exception exception) when (exception is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }

        Assert.AreEqual(QuicError.ConnectionTimeout, timedOut.QuicError);
        Assert.IsTrue(after > before, "the busy peer kept moving data while the other handshake timed out");
    }

    [TestMethod]
    public async Task OneBusyPeerDoesNotStarveAnotherOnTheSameListener()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task<ManagedQuicConnection> acceptBusy = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection busy = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
        await using ManagedQuicConnection busyServer = await acceptBusy;
        Task<ManagedQuicConnection> acceptQuiet = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection quiet = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
        await using ManagedQuicConnection quietServer = await acceptQuiet;

        using var stop = new CancellationTokenSource();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, stop.Token);
        Task drain = Task.Run(async () =>
        {
            ManagedQuicStream inbound = await busyServer.AcceptInboundStreamAsync(cancel.Token);
            var buffer = new byte[64 * 1024];
            while (!stop.IsCancellationRequested && await inbound.ReadAsync(buffer, work.Token) > 0)
            {
            }
        }, cancel.Token);
        await using ManagedQuicStream busyStream = await busy.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task flood = Task.Run(async () =>
        {
            var chunk = new byte[8 * 1024];
            while (!stop.IsCancellationRequested)
            {
                await busyStream.WriteAsync(chunk, work.Token);
                await Task.Yield();
            }
        }, cancel.Token);

        await using ManagedQuicStream quietStream = await quiet.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        var request = new byte[100];
        for (int b = 0; b < request.Length; b++)
        {
            request[b] = (byte)(b + 1);
        }

        await quietStream.WriteAsync(request, cancel.Token);
        ManagedQuicStream quietInbound = await quietServer.AcceptInboundStreamAsync(cancel.Token);
        var echo = new byte[100];
        for (int i = 0; i < 40; i++)
        {
            if (i > 0)
            {
                await quietStream.WriteAsync(request, cancel.Token);
            }

            await ReadExactlyAsync(quietInbound, echo, cancel.Token);
            await quietInbound.WriteAsync(echo, cancel.Token);
            await ReadExactlyAsync(quietStream, echo, cancel.Token);
            CollectionAssert.AreEqual(request, echo);
        }

        stop.Cancel();
        try
        {
            await Task.WhenAll(flood, drain);
        }
        catch (Exception exception) when (exception is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }
    }

    [TestMethod]
    public async Task APeerThatRebindsItsSourceAddressKeepsItsConnection()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var relay = new RebindingRelay(listener.LocalEndPoint);
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(Client(relay.FrontEnd), cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        var request = new byte[100];
        await outbound.WriteAsync(request, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        var echo = new byte[100];
        for (int i = 0; i < 10; i++)
        {
            if (i > 0)
            {
                await outbound.WriteAsync(request, cancel.Token);
            }

            await ReadExactlyAsync(inbound, echo, cancel.Token);
            await inbound.WriteAsync(echo, cancel.Token);
            await ReadExactlyAsync(outbound, echo, cancel.Token);
        }

        IPEndPoint before = relay.ServerSideEndPoint;
        relay.Rebind();
        Assert.AreNotEqual(before, relay.ServerSideEndPoint);

        // RFC 9000 section 9: the new source address is observed and replies follow the peer.
        DateTime migratedUntil = DateTime.UtcNow.AddSeconds(5);
        while (!server.RemoteEndPoint.Equals(relay.ServerSideEndPoint) && DateTime.UtcNow < migratedUntil)
        {
            await outbound.WriteAsync(request, cancel.Token);
            await ReadExactlyAsync(inbound, echo, cancel.Token);
            await inbound.WriteAsync(echo, cancel.Token);
            await ReadExactlyAsync(outbound, echo, cancel.Token);
        }

        Assert.AreEqual(relay.ServerSideEndPoint, server.RemoteEndPoint, "the listener records the rebound source address");

        // Both directions keep working from the new source address, for small exchanges and for a transfer.
        for (int i = 0; i < 10; i++)
        {
            await outbound.WriteAsync(request, cancel.Token);
            await ReadExactlyAsync(inbound, echo, cancel.Token);
            await inbound.WriteAsync(echo, cancel.Token);
            await ReadExactlyAsync(outbound, echo, cancel.Token);
        }

        const int total = 128 * 1024;
        Task<byte[]> read = ReadAllAsync(inbound, total, cancel.Token);
        await SendOnAsync(outbound, total, seed: 7, cancel.Token);
        AssertPattern(await read, seed: 7);
        Task<byte[]> back = ReadAllAsync(outbound, total, cancel.Token);
        await SendOnAsync(inbound, total, seed: 9, cancel.Token);
        AssertPattern(await back, seed: 9);
    }

    [TestMethod]
    public async Task ABurstOfShortHeaderDatagramsArrivesInOrder()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task<ManagedQuicConnection> accept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
        await using ManagedQuicConnection server = await accept;

        const int messages = 64;
        const int messageBytes = 64;
        Task<byte[]> read = ReceiveAsync(server, messages * messageBytes, cancel.Token);
        await using ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        for (int i = 0; i < messages; i++)
        {
            var message = new byte[messageBytes];
            for (int b = 0; b < message.Length; b++)
            {
                message[b] = (byte)((i * 17) + b);
            }

            await outbound.WriteAsync(message, cancel.Token);
        }

        await outbound.CompleteWritesAsync(cancel.Token);
        byte[] received = await read;
        for (int i = 0; i < messages; i++)
        {
            for (int b = 0; b < messageBytes; b++)
            {
                Assert.AreEqual((byte)((i * 17) + b), received[(i * messageBytes) + b], "byte " + b + " of message " + i);
            }
        }
    }

    private static async Task<byte[]> CaptureInitialAsync(CancellationToken cancellationToken)
    {
        using var sink = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        ManagedQuicClientConnectionOptions options = Client((IPEndPoint)sink.LocalEndPoint!);
        options.HandshakeTimeout = TimeSpan.FromMilliseconds(300);
        Task connect = Task.Run(async () =>
        {
            try
            {
                await using ManagedQuicConnection never = await ManagedQuicConnection.ConnectAsync(options, cancellationToken);
            }
            catch (QuicException)
            {
            }
        }, cancellationToken);
        var buffer = new byte[2048];
        SocketReceiveFromResult received = await sink.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
        await connect;
        return buffer.AsSpan(0, received.ReceivedBytes).ToArray();
    }

    private static async Task SendAsync(ManagedQuicConnection connection, int total, int seed, CancellationToken cancellationToken)
    {
        await using ManagedQuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        await SendOnAsync(stream, total, seed, cancellationToken);
        await stream.CompleteWritesAsync(cancellationToken);
    }

    private static async Task SendOnAsync(ManagedQuicStream stream, int total, int seed, CancellationToken cancellationToken)
    {
        var chunk = new byte[8 * 1024];
        for (int offset = 0; offset < total; offset += chunk.Length)
        {
            int count = Math.Min(chunk.Length, total - offset);
            for (int i = 0; i < count; i++)
            {
                chunk[i] = Pattern(seed, offset + i);
            }

            await stream.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }
    }

    private static async Task<byte[]> ReceiveAsync(ManagedQuicConnection server, int total, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        return await ReadAllAsync(inbound, total, cancellationToken);
    }

    private static async Task<byte[]> ReadAllAsync(ManagedQuicStream stream, int total, CancellationToken cancellationToken)
    {
        var all = new byte[total];
        await ReadExactlyAsync(stream, all, cancellationToken);
        return all;
    }

    private static async Task ReadExactlyAsync(ManagedQuicStream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                throw new System.IO.EndOfStreamException("The stream ended after " + read + " of " + buffer.Length + " bytes.");
            }

            read += count;
        }
    }

    private static byte Pattern(int seed, int index) => (byte)((index * 31) + (index >> 8) + seed);

    private static void AssertPattern(byte[] bytes, int seed)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != Pattern(seed, i))
            {
                Assert.Fail("Byte " + i + " of " + bytes.Length + " does not belong to stream " + seed + ".");
            }
        }
    }

    private static ManagedQuicClientConnectionOptions Client(IPEndPoint remote) => new()
    {
        RemoteEndPoint = remote,
        HandshakeTimeout = TimeSpan.FromSeconds(5),
        ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "example.test", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
    };

    private static ValueTask<ManagedQuicListener> Listen(X509Certificate2 certificate, TimeSpan handshakeTimeout) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = handshakeTimeout,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>
    /// A UDP relay between one client and a listener. The client sees one fixed address. The listener sees the relay's
    /// server-side socket, and <see cref="Rebind"/> moves that to a new socket, the way a NAT mapping changes.
    /// </summary>
    private sealed class RebindingRelay : IDisposable
    {
        private readonly IPEndPoint _listener;

        private readonly Socket _front = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        private readonly CancellationTokenSource _stop = new();

        private readonly List<Socket> _sockets = [];

        private readonly object _gate = new();

        private Socket _current;

        private EndPoint? _client;

        internal RebindingRelay(IPEndPoint listener)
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
                foreach (Socket socket in _sockets)
                {
                    socket.Dispose();
                }
            }

            _stop.Dispose();
        }

        private Socket NewServerSide()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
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
                    SocketReceiveFromResult received = await _front.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    _client = received.RemoteEndPoint;
                    Socket current;
                    lock (_gate)
                    {
                        current = _current;
                    }

                    await current.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, _listener, _stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ForwardFromServerAsync(Socket socket)
        {
            var buffer = new byte[65536];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    SocketReceiveFromResult received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    EndPoint? client = _client;
                    if (client is not null)
                    {
                        await _front.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, client, _stop.Token);
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }
}
