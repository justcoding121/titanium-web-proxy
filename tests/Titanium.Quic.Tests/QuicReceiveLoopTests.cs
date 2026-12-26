#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
public sealed class QuicReceiveLoopTests
{
    [TestMethod]
    public async Task ABlockedSendDoesNotStallTheTimeoutFlush()
    {
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listenerLocal = new IPEndPoint(IPAddress.Loopback, 443);
        var clientLocal = new IPEndPoint(IPAddress.Loopback, 50000);
        PathInfo path = QuicConnectionSession.PathOf(clientLocal, listenerLocal);
        var inbox = new Queue<byte[]>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hold = 0;
        int blockedSends = 0;
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            Options(certificate),
            listenerLocal,
            (datagram, _, _) =>
            {
                if (Volatile.Read(ref hold) != 0)
                {
                    Interlocked.Increment(ref blockedSends);
                    return new ValueTask(release.Task);
                }

                var copy = new byte[datagram.Length];
                datagram.Span.CopyTo(copy);
                lock (inbox)
                {
                    inbox.Enqueue(copy);
                }

                return ValueTask.CompletedTask;
            });

        using var client = new QuicConnectionCore();
        client.StartClient(path, ClientId, ServerId, Parameters(ClientId));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await PumpAsync(client, listener, inbox, clientLocal, path, cancel.Token);
        Assert.IsTrue(client.HandshakeComplete, "client closed " + client.CloseError);
        await using ManagedQuicConnection server = await accepted;

        // An ack-eliciting packet left in flight arms the loss timer. The peer never sees it.
        ManagedQuicStream outbound = await server.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x7E }, cancel.Token);
        var sent = Stopwatch.StartNew();
        while (sent.ElapsedMilliseconds < 500)
        {
            lock (inbox)
            {
                if (inbox.Count > 0)
                {
                    break;
                }
            }

            await Task.Delay(1, cancel.Token);
        }

        lock (inbox)
        {
            Assert.IsTrue(inbox.Count > 0, "the stream packet was not sent before the socket was blocked");
            inbox.Clear();
        }

        int sentBeforeBlock = Volatile.Read(ref blockedSends);
        Volatile.Write(ref hold, 1);

        var started = Stopwatch.StartNew();
        bool probed = false;
        while (started.Elapsed < TimeSpan.FromSeconds(3))
        {
            Task drive = listener.DriveAsync(cancel.Token).AsTask();
            Task finished = await Task.WhenAny(drive, Task.Delay(TimeSpan.FromMilliseconds(400), cancel.Token));
            Assert.AreSame(drive, finished, "the timeout flush waited on the blocked send");
            await drive;
            if (Volatile.Read(ref blockedSends) > sentBeforeBlock)
            {
                probed = true;
                break;
            }

            await Task.Delay(40, cancel.Token);
        }

        Assert.IsTrue(probed, "the loss timer never queued a send");
        Assert.IsFalse(release.Task.IsCompleted, "the send was waited out instead of queued");
        release.TrySetResult();
    }

    [TestMethod]
    public async Task ShortHeadersResolveByConnectionIdLength()
    {
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listenerLocal = new IPEndPoint(IPAddress.Loopback, 443);
        var longRemote = new IPEndPoint(IPAddress.Loopback, 50001);
        var shortRemote = new IPEndPoint(IPAddress.Loopback, 50002);
        var inbox = new List<(int Port, byte[] Datagram)>();
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            Options(certificate),
            listenerLocal,
            (datagram, destination, _) =>
            {
                var copy = new byte[datagram.Length];
                datagram.Span.CopyTo(copy);
                lock (inbox)
                {
                    inbox.Add((destination.Port, copy));
                }

                return ValueTask.CompletedTask;
            });

        using var longClient = new QuicConnectionCore();
        using var shortClient = new QuicConnectionCore();
        PathInfo longPath = QuicConnectionSession.PathOf(longRemote, listenerLocal);
        PathInfo shortPath = QuicConnectionSession.PathOf(shortRemote, listenerLocal);
        longClient.StartClient(longPath, LongClientId, LongServerId, Parameters(LongClientId));
        shortClient.StartClient(shortPath, ShortClientId, ShortServerId, Parameters(ShortClientId));
        Task<ManagedQuicConnection> firstAccept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        Task<ManagedQuicConnection> secondAccept = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await PumpPairAsync(longClient, shortClient, listener, inbox, longRemote, shortRemote, longPath, shortPath, cancel.Token);
        Assert.IsTrue(longClient.HandshakeComplete, "long client closed " + longClient.CloseError);
        Assert.IsTrue(shortClient.HandshakeComplete, "short client closed " + shortClient.CloseError);
        await using ManagedQuicConnection first = await firstAccept;
        await using ManagedQuicConnection second = await secondAccept;
        ManagedQuicConnection longServer = first.RemoteEndPoint.Port == longRemote.Port ? first : second;
        ManagedQuicConnection shortServer = first.RemoteEndPoint.Port == shortRemote.Port ? first : second;
        Assert.AreNotSame(longServer, shortServer);

        longClient.SendStreamByte(0x11);
        shortClient.SendStreamByte(0x22);
        await DeliverClientAsync(longClient, listener, longRemote, cancel.Token);
        await DeliverClientAsync(shortClient, listener, shortRemote, cancel.Token);

        Task<byte> longRead = ReadOneAsync(longServer, cancel.Token);
        Task<byte> shortRead = ReadOneAsync(shortServer, cancel.Token);
        Assert.AreEqual((byte)0x11, await longRead);
        Assert.AreEqual((byte)0x22, await shortRead);

        await listener.HandleDatagramAsync(new byte[] { 0x40 }, new IPEndPoint(IPAddress.Loopback, 50009), cancel.Token);
        await listener.HandleDatagramAsync(new byte[32], new IPEndPoint(IPAddress.Loopback, 50009), cancel.Token);
        Assert.IsFalse(longClient.IsClosed);
        Assert.IsFalse(shortClient.IsClosed);
    }

    [TestMethod]
    public async Task AnIdleListenerTickDoesNotPostAFlush()
    {
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listenerLocal = new IPEndPoint(IPAddress.Loopback, 443);
        var clientLocal = new IPEndPoint(IPAddress.Loopback, 50000);
        PathInfo path = QuicConnectionSession.PathOf(clientLocal, listenerLocal);
        var inbox = new Queue<byte[]>();
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            Options(certificate),
            listenerLocal,
            (datagram, _, _) =>
            {
                var copy = new byte[datagram.Length];
                datagram.Span.CopyTo(copy);
                lock (inbox)
                {
                    inbox.Enqueue(copy);
                }

                return ValueTask.CompletedTask;
            });

        using var client = new QuicConnectionCore();
        client.StartClient(path, ClientId, ServerId, Parameters(ClientId));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await PumpAsync(client, listener, inbox, clientLocal, path, cancel.Token);
        Assert.IsTrue(client.HandshakeComplete, "client closed " + client.CloseError);
        await using ManagedQuicConnection server = await accepted;

        // The client acknowledges the server's HANDSHAKE_DONE on its delayed-ack timer. Deliver any reply still
        // in the inbox, let that timer fire, and drive the acknowledgement into the listener so no server PTO
        // remains armed before the idle-tick loop begins.
        byte[][] pending;
        lock (inbox)
        {
            pending = inbox.ToArray();
            inbox.Clear();
        }

        foreach (byte[] datagram in pending)
        {
            client.HandleDatagram(DateTimeOffset.UtcNow, datagram, path);
        }

        await Task.Delay(50, cancel.Token);
        client.HandleTimeout(DateTimeOffset.UtcNow);
        await DeliverClientAsync(client, listener, clientLocal, cancel.Token);
        for (int i = 0; i < 4; i++)
        {
            await listener.DriveAsync(cancel.Token);
            await Task.Delay(100, cancel.Token);
        }

        int posts = server.SessionForTest.FlushPostsForTest;
        await listener.DriveAsync(cancel.Token);
        Assert.AreEqual(posts, server.SessionForTest.FlushPostsForTest, "an idle timeout tick queued a flush");
    }

    [TestMethod]
    public async Task AClosedConnectionStillWakesAParkedReadOnTheListenerTick()
    {
        using X509Certificate2 certificate = Certificate();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listenerLocal = new IPEndPoint(IPAddress.Loopback, 443);
        var clientLocal = new IPEndPoint(IPAddress.Loopback, 50000);
        PathInfo path = QuicConnectionSession.PathOf(clientLocal, listenerLocal);
        var inbox = new Queue<byte[]>();
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            Options(certificate),
            listenerLocal,
            (datagram, _, _) =>
            {
                var copy = new byte[datagram.Length];
                datagram.Span.CopyTo(copy);
                lock (inbox)
                {
                    inbox.Enqueue(copy);
                }

                return ValueTask.CompletedTask;
            });

        using var client = new QuicConnectionCore();
        client.StartClient(path, ClientId, ServerId, Parameters(ClientId));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await PumpAsync(client, listener, inbox, clientLocal, path, cancel.Token);
        Assert.IsTrue(client.HandshakeComplete, "client closed " + client.CloseError);
        await using ManagedQuicConnection server = await accepted;

        client.SendStreamByte(0x33);
        await DeliverClientAsync(client, listener, clientLocal, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        var buffer = new byte[8];
        Assert.AreEqual(1, await inbound.ReadAsync(buffer, cancel.Token));

        // The next read has nothing to copy and parks. Closing the connection plus the listener's
        // timeout tick must wake the parked read (whether CloseAsync's own flush or DriveAsync wakes it first).
        Task<int> parked = inbound.ReadAsync(buffer, cancel.Token).AsTask();
        Assert.IsFalse(parked.IsCompleted, "the empty read must park before close");
        await server.CloseAsync(0, cancel.Token);
        await listener.DriveAsync(cancel.Token);
        Task finished = await Task.WhenAny(parked, Task.Delay(TimeSpan.FromSeconds(5), cancel.Token));
        Assert.AreSame(parked, finished, "the listener tick did not wake the parked read");
        try
        {
            Assert.AreEqual(0, await parked);
        }
        catch (QuicException)
        {
            // A closed connection may report the close instead of a clean end of stream.
        }
    }

    private static async Task PumpAsync(
        QuicConnectionCore client,
        ManagedQuicListener listener,
        Queue<byte[]> inbox,
        IPEndPoint remote,
        PathInfo path,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        // The client finishes when it reads the server's flight. The server finishes only after it reads the
        // client's reply, so a few more exchanges still have to run once the client is done.
        int trailing = 0;
        for (int round = 0; round < 32 && trailing < 4; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (true)
            {
                int count = client.PollTransmit(DateTimeOffset.UtcNow, buffer, out _);
                if (count <= 0)
                {
                    break;
                }

                var copy = new byte[count];
                buffer.AsSpan(0, count).CopyTo(copy);
                await listener.HandleDatagramAsync(copy, remote, cancellationToken);
            }

            await WaitForReplyAsync(inbox, cancellationToken);
            byte[][] ready;
            lock (inbox)
            {
                ready = inbox.ToArray();
                inbox.Clear();
            }

            foreach (byte[] datagram in ready)
            {
                client.HandleDatagram(DateTimeOffset.UtcNow, datagram, path);
            }

            trailing = client.HandshakeComplete ? trailing + 1 : 0;
        }
    }

    private static async Task PumpPairAsync(
        QuicConnectionCore longClient,
        QuicConnectionCore shortClient,
        ManagedQuicListener listener,
        List<(int Port, byte[] Datagram)> inbox,
        IPEndPoint longRemote,
        IPEndPoint shortRemote,
        PathInfo longPath,
        PathInfo shortPath,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        int trailing = 0;
        for (int round = 0; round < 32 && trailing < 4; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await OfferAsync(longClient, listener, longRemote, buffer, cancellationToken);
            await OfferAsync(shortClient, listener, shortRemote, buffer, cancellationToken);
            await WaitForReplyAsync(inbox, cancellationToken);
            List<(int Port, byte[] Datagram)> taken;
            lock (inbox)
            {
                taken = new List<(int, byte[])>(inbox);
                inbox.Clear();
            }

            foreach ((int port, byte[] datagram) in taken)
            {
                if (port == longRemote.Port)
                {
                    longClient.HandleDatagram(DateTimeOffset.UtcNow, datagram, longPath);
                }
                else if (port == shortRemote.Port)
                {
                    shortClient.HandleDatagram(DateTimeOffset.UtcNow, datagram, shortPath);
                }
            }

            trailing = longClient.HandshakeComplete && shortClient.HandshakeComplete ? trailing + 1 : 0;
        }
    }

    // The receive loop posts the send to the pool, so a reply is not in the inbox when handle returns.
    private static async Task WaitForReplyAsync(Queue<byte[]> inbox, CancellationToken cancellationToken)
    {
        var start = Stopwatch.StartNew();
        while (start.ElapsedMilliseconds < 50)
        {
            lock (inbox)
            {
                if (inbox.Count > 0)
                {
                    return;
                }
            }

            await Task.Delay(1, cancellationToken);
        }
    }

    private static async Task WaitForReplyAsync(List<(int Port, byte[] Datagram)> inbox, CancellationToken cancellationToken)
    {
        var start = Stopwatch.StartNew();
        while (start.ElapsedMilliseconds < 50)
        {
            lock (inbox)
            {
                if (inbox.Count > 0)
                {
                    return;
                }
            }

            await Task.Delay(1, cancellationToken);
        }
    }

    private static async Task OfferAsync(QuicConnectionCore client, ManagedQuicListener listener, IPEndPoint remote, byte[] buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            int count = client.PollTransmit(DateTimeOffset.UtcNow, buffer, out _);
            if (count <= 0)
            {
                return;
            }

            var copy = new byte[count];
            buffer.AsSpan(0, count).CopyTo(copy);
            await listener.HandleDatagramAsync(copy, remote, cancellationToken);
        }
    }

    [TestMethod]
    public async Task APostedFlushAfterTheSocketClosesDoesNotEscapeThePool()
    {
        var transport = new UdpSocketTransport(new IPEndPoint(IPAddress.Loopback, 0));
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var core = new QuicConnectionCore();
        var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        try
        {
            byte[] localId = QuicConnectionSession.NewConnectionId();
            byte[] remoteId = QuicConnectionSession.NewConnectionId();
            core.StartClient(
                QuicConnectionSession.PathOf(transport.LocalEndpoint, remote),
                localId,
                remoteId,
                QuicConnectionSession.Parameters(client: true, localId));
            transport.Dispose();
            session.RequestFlush();
            await Task.Delay(200);
            Assert.IsFalse(session.Handshake.IsCompletedSuccessfully);
        }
        finally
        {
            session.Dispose();
        }
    }

    private static async Task DeliverClientAsync(QuicConnectionCore client, ManagedQuicListener listener, IPEndPoint remote, CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        for (int i = 0; i < 4; i++)
        {
            int count = client.PollTransmit(DateTimeOffset.UtcNow, buffer, out _);
            if (count <= 0)
            {
                return;
            }

            var copy = new byte[count];
            buffer.AsSpan(0, count).CopyTo(copy);
            await listener.HandleDatagramAsync(copy, remote, cancellationToken);
        }
    }

    private static async Task<byte> ReadOneAsync(ManagedQuicConnection server, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        var buffer = new byte[1];
        int read = await inbound.ReadAsync(buffer, cancellationToken);
        Assert.AreEqual(1, read);
        return buffer[0];
    }

    private static ManagedQuicListenerOptions Options(X509Certificate2 certificate) => new()
    {
        ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        AllowManagedStackUnderFips = true,
        ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
        {
            ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
        }),
    };

    private static byte[] Parameters(byte[] sourceId)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = sourceId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
        var buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static readonly byte[] ClientId = [1, 2, 3, 4, 5, 6, 7, 8];

    private static readonly byte[] ServerId = [8, 7, 6, 5, 4, 3, 2, 1];

    private static readonly byte[] LongClientId = [9, 9, 9, 9, 9, 9, 9, 9];

    private static readonly byte[] LongServerId = [1, 2, 3, 4, 5, 6, 7, 8];

    private static readonly byte[] ShortClientId = [4, 4, 4, 4, 4, 4, 4, 4];

    private static readonly byte[] ShortServerId = [1, 2, 3, 4];
}
