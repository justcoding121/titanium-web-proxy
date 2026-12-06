#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Collections.Generic;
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
public sealed class QuicConnectionSessionTests
{
    [TestMethod]
    public void StaticHelpersKeepTheIdLengthAndTheServerParameter()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        PathInfo path = QuicConnectionSession.PathOf(local, remote);
        Assert.IsTrue(path.Equals(new PathInfo(local.Address.GetAddressBytes(), 9, remote.Address.GetAddressBytes(), 10)));
        Assert.IsFalse(path.Equals(new PathInfo(remote.Address.GetAddressBytes(), 10, local.Address.GetAddressBytes(), 9)));

        byte[] id = QuicConnectionSession.NewConnectionId();
        Assert.AreEqual(QuicConnectionSession.ConnectionIdLength, id.Length);
        byte[] client = QuicConnectionSession.Parameters(client: true, id);
        byte[] server = QuicConnectionSession.Parameters(client: false, id);
        Assert.IsTrue(client.Length > 0);
        Assert.IsTrue(server.Length > client.Length);
        byte[] limited = QuicConnectionSession.Parameters(client: true, id, maxStreamsBidi: 0, maxStreamsUni: 3, idleTimeoutMs: 30_000);
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(limited, fromServer: false, retryReceived: false, out QuicTransportParameters read, out ulong error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(0UL, read.InitialMaxStreamsBidi);
        Assert.AreEqual(3UL, read.InitialMaxStreamsUni);
        Assert.AreEqual(30_000UL, read.MaxIdleTimeout);

        Assert.IsNull(QuicConnectionSession.ProtocolNames(null));
        Assert.IsNull(QuicConnectionSession.ProtocolNames(new List<SslApplicationProtocol>()));
        string[] names = QuicConnectionSession.ProtocolNames([new SslApplicationProtocol("h3")])!;
        CollectionAssert.AreEqual(new[] { "h3" }, names);

        QuicConnectionSession.RejectFips(allow: true);
        QuicConnectionSession.RejectFips(allow: false);
    }

    [TestMethod]
    public async Task AClosedSessionRejectsAWriteAndASecondDisposeIsQuiet()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(QuicConnectionSession.PathOf(local, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId));

        session.SetRemote(new IPEndPoint(IPAddress.Loopback, 11));
        Assert.AreEqual(11, session.RemoteEndPoint.Port);
        Assert.IsFalse(session.TakePendingHello(out string serverName));
        Assert.IsTrue(string.IsNullOrEmpty(serverName));
        using X509Certificate2 certificate = Certificate();
        Assert.IsFalse(session.CompleteHello(certificate));
        Assert.IsFalse(session.IsClosed);
        Assert.AreEqual(0, session.CopyReceived(0, []));
        Assert.AreEqual(0, session.CopyReceived(4, new byte[8]));
        session.Timeout(DateTimeOffset.MinValue);

        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);
        session.NotifyStreams();
        await session.FlushAsync();
        DateTimeOffset? due = session.NextTimeout();
        Assert.IsTrue(due.HasValue);
        session.Timeout(due.Value);
        await session.FlushAsync();
        Assert.IsTrue(transport.Sends >= 2);
        Assert.AreEqual(0, transport.Batches);

        QuicException rejected = Assert.ThrowsExactly<QuicException>(() => session.Send(0, [1, 2, 3]));
        Assert.AreEqual(QuicError.InternalError, rejected.QuicError);
        Assert.AreEqual("The stream did not accept the write.", rejected.Message);
        session.Close(-1);
        Assert.IsTrue(session.IsClosed);
        session.SignalClosedHandshake();
        Assert.IsTrue(session.Handshake.IsFaulted);
        Assert.AreEqual("The connection closed before the handshake completed (local transport 0x0).", session.Handshake.Exception!.InnerException!.Message);
        QuicException closed = Assert.ThrowsExactly<QuicException>(() => session.Send(0, [1]));
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
        Assert.AreEqual("The connection closed with error 0x0.", closed.Message);

        session.Dispose();
        session.Dispose();
        Assert.AreEqual(0, transport.Disposed);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task TheClientLoopStopsWhenTheSessionStops()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: true);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(QuicConnectionSession.PathOf(local, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId));
        session.StartClientLoop();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (transport.Receives < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        // The loop posts one receive, takes the datagram the fake transport returns, and posts the next. The second receive
        // stays posted: a timer no longer cancels a read that the socket may already have satisfied, it races the delay. So the
        // loop takes two receives and keeps the third outstanding instead of restarting the read on every deadline.
        Assert.IsTrue(transport.Receives >= 2, "receives {0}", transport.Receives);
        await session.StopAsync();
        Assert.IsTrue(transport.Sends >= 1);
        Assert.AreEqual(1, transport.Disposed);
        Assert.AreEqual(2, transport.Receives, "the posted receive stayed posted until the session stopped");
        session.Dispose();
    }

    [TestMethod]
    [Timeout(10000)]
    public void AStreamWakesOnlyForTheStreamADatagramDelivered()
    {
        // The flow keeps the wake list; the session drains it. Driving the flow directly pins the unit that changed: a
        // datagram that delivers on stream 4 must not queue stream 0 or 8 for a wake.
        var flow = new QuicFlow();
        byte[] parameters = QuicConnectionSession.Parameters(client: true, QuicConnectionSession.NewConnectionId());
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(parameters, fromServer: false, retryReceived: false,
            out QuicTransportParameters local, out _));
        flow.SetLocal(local, client: true);
        flow.SetPeer(local);

        // Three locally initiated bidirectional streams, as a client opens them: ids 0, 4, and 8.
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong first));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong second));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong third));
        Assert.AreEqual(0UL, first);
        Assert.AreEqual(4UL, second);
        Assert.AreEqual(8UL, third);

        var wake = new List<ulong>();
        flow.DrainWake(wake);
        Assert.AreEqual(0, wake.Count, "opening a stream wakes no reader");

        // A STREAM frame with bytes on the middle stream.
        Assert.IsTrue(flow.AcceptStream(second, 0, new byte[] { 0x42 }, out ulong error));
        Assert.AreEqual(0UL, error);
        flow.DrainWake(wake);
        CollectionAssert.AreEqual(new[] { second }, wake, "only the stream that received bytes is queued");

        // The queue is drained, so a second pass with nothing new queues nobody.
        wake.Clear();
        flow.DrainWake(wake);
        Assert.AreEqual(0, wake.Count, "a drained pass queues no reader again");

        // A FIN with no new bytes still has to wake the parked reader so it observes end of stream.
        Assert.IsTrue(flow.AcceptStream(third, 0, ReadOnlySpan<byte>.Empty, out error, fin: true));
        flow.DrainWake(wake);
        CollectionAssert.AreEqual(new[] { third }, wake, "a FIN on an empty stream still wakes its reader");
    }

    private static async Task<string> ReadUntilEndAsync(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        byte[] chunk = new byte[32];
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

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class FakeTransport : IUdpPacketTransport
    {
        public int Sends;

        public int Batches;

        public int Receives;

        public int Disposed;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 65507;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            Sends++;
            return ValueTask.FromResult(datagram.Length);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            Batches++;
            return ValueTask.FromResult(datagrams.Length);
        }

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            Receives++;
            if (Receives == 1 && buffer.Length > 0)
            {
                buffer.Span[0] = 0;
                return new UdpReceived(1, new IPEndPoint(IPAddress.Loopback, 10));
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new UdpReceived(0, new IPEndPoint(IPAddress.Loopback, 10));
        }

        public void Dispose() => Disposed++;
    }
}
