#pragma warning disable CA1416 // QuicException and QuicAbortDirection are the BCL stream types. These tests do not start the platform stack.
#pragma warning disable CA2022 // Every read asserts its count, or asserts a zero return, and loops until the payload is complete.
using System;
using System.IO;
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
/// A read pulls a slab out of the connection on its first call and serves the reads that follow from it, so an HTTP/3 response
/// (frame type, frame length, header block, DATA payload) does not take the connection gate once per field. These tests cover the
/// behaviour that buffering must not change: byte-exactness across a short read, the slab boundary, a FIN that rides the last
/// bytes, a read abort that must not hand back buffered bytes, cancellation both while parked and while buffered, and the two
/// cases where a read may not skip the pull: a connection that closed before the first read, and an accepted stream that already
/// had bytes.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicStreamReadAheadTests
{
    // Matches ManagedQuicStream's slab. A payload above it forces the pull path to hand out the first slab-full and keep the rest.
    private const int SlabBytes = 512;

    [TestMethod]
    [Timeout(30000)]
    public async Task AOneByteReaderTakesEveryByteAndThenTheEnd()
    {
        byte[] payload = Pattern(1536);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task<byte[]> reading = ReadOneByteAtATime(pair.Server, payload.Length, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

        CollectionAssert.AreEqual(payload, await reading, "a 1-byte reader over a read-ahead slab");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task TheSlabBoundaryAndOnePastItAreBothExact()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        foreach (int length in new[] { SlabBytes - 1, SlabBytes, SlabBytes + 1, SlabBytes * 4 })
        {
            byte[] payload = Pattern(length);
            ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);
            await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

            byte[] exact = new byte[length];
            int read = 0;
            while (read < length)
            {
                int count = await inbound.ReadAsync(exact.AsMemory(read), cancel.Token);
                Assert.AreNotEqual(0, count, "length " + length + ": ended at " + read);
                read += count;
            }

            CollectionAssert.AreEqual(payload, exact, "length " + length);
            Assert.AreEqual(0, await inbound.ReadAsync(new byte[4], cancel.Token), "length " + length + ": end of stream");
            await inbound.DisposeAsync();
            await outbound.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ABufferedReadSmallerThanTheSlabIsServedThenTheRestFollows()
    {
        // The first read is small, so the pull keeps the remainder in the slab and the reads after it never take the gate.
        byte[] payload = Pattern(SlabBytes * 3 / 2);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

        byte[] got = new byte[payload.Length];
        int first = await inbound.ReadAsync(got.AsMemory(0, 7), cancel.Token);
        Assert.AreEqual(7, first, "the small read is answered from the slab");
        int filled = first;
        while (filled < payload.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(filled, Math.Min(11, payload.Length - filled)), cancel.Token);
            Assert.AreNotEqual(0, count, "ended at " + filled);
            filled += count;
        }

        CollectionAssert.AreEqual(payload, got, "small reads across a slab");
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[4], cancel.Token));
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AFinOnTheLastBytesEndsTheStreamWithoutAnotherGate()
    {
        // The write and the FIN travel in one STREAM frame, so the read that takes the last bytes already knows the stream
        // ended, and the read after it returns zero without pulling.
        byte[] payload = Pattern(23);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

        byte[] got = new byte[payload.Length];
        int filled = 0;
        while (filled < payload.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(filled), cancel.Token);
            Assert.AreNotEqual(0, count, "ended at " + filled);
            filled += count;
        }

        CollectionAssert.AreEqual(payload, got);
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[8], quick.Token), "the end after the last bytes");
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[8], quick.Token), "the end is stable");
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AReadAbortDiscardsBufferedBytesAndThrows()
    {
        // The slab is filled beyond what the reader asked for, then the read side is aborted. The buffered bytes are given up, so
        // the next read reports the abort instead of handing them back.
        byte[] payload = Pattern(SlabBytes * 2);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);

        byte[] first = new byte[3];
        Assert.AreEqual(3, await inbound.ReadAsync(first, cancel.Token), "the first small read");

        inbound.Abort(QuicAbortDirection.Read, 11);
        QuicException aborted = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => await inbound.ReadAsync(new byte[16], cancel.Token));
        Assert.AreEqual(QuicError.OperationAborted, aborted.QuicError);
        Assert.AreEqual(11L, aborted.ApplicationErrorCode);
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ACancelWhileNothingHasArrivedReturnsAndLeavesTheStreamReadable()
    {
        // The client has sent its request and nothing has come back, so the read parks. A cancel ends that read, and the answer
        // that arrives afterwards is still readable: a cancelled read leaves the stream at the same offset for the next one.
        byte[] payload = Pattern(64);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);

        using (var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                async () => await outbound.ReadAsync(new byte[8], giveUp.Token));
        }

        await inbound.WriteAsync(payload, completeWrites: true, cancel.Token);
        byte[] echo = await ReadExact(outbound, payload.Length, cancel.Token);
        CollectionAssert.AreEqual(payload, echo, "the answer after a cancelled read");
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ACancelWhileBytesAreBufferedReturnsTheCancel()
    {
        // Bytes are in the slab and a cancelled token is passed. The cancel is reported, not the bytes.
        byte[] payload = Pattern(SlabBytes);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);

        byte[] first = new byte[5];
        Assert.AreEqual(5, await inbound.ReadAsync(first, cancel.Token));

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await inbound.ReadAsync(new byte[8], stopped.Token));

        // The buffered bytes are still there for the reads that follow.
        byte[] rest = await ReadExact(inbound, payload.Length - 5, cancel.Token);
        CollectionAssert.AreEqual(payload.AsSpan(5).ToArray(), rest, "the rest after a cancelled read");
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AConnectionClosedBeforeTheFirstReadDoesNotHangTheFastPark()
    {
        // A freshly opened client stream has no generation yet, so its first read parks without the gate. A connection that closed
        // first must not be waited on: the closed flag sends the read to the pull, which reports the close.
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await pair.Client.CloseAsync(0, cancel.Token);

        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        QuicException closed = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => await outbound.ReadAsync(new byte[8], quick.Token));
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AnAcceptedStreamWithBytesAlreadyDeliveredDoesNotFastPark()
    {
        // The peer writes before the server accepts. The accepted stream pulls what the connection already delivered, so the very
        // first read returns bytes instead of parking on a generation that was never zero.
        byte[] payload = Pattern(97);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

        // Let the bytes land before the accept, so the stream object is created after them.
        await Task.Delay(100, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);

        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] got = await ReadExact(inbound, payload.Length, quick.Token);
        CollectionAssert.AreEqual(payload, got);
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AConnectionClosedWithoutFinThrowsAfterDeliveringData()
    {
        byte[] payload = Pattern(37);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        await pair.Client.CloseAsync(0, cancel.Token);

        byte[] got = new byte[payload.Length];
        int filled = 0;
        while (filled < payload.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(filled), cancel.Token);
            Assert.AreNotEqual(0, count, "data delivered before the close is read first");
            filled += count;
        }

        CollectionAssert.AreEqual(payload, got);
        QuicException error = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => await inbound.ReadAsync(new byte[8], cancel.Token));
        Assert.AreEqual(QuicError.ConnectionAborted, error.QuicError);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AFinBeforeConnectionCloseStillEndsNormally()
    {
        byte[] payload = Pattern(37);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        await pair.Client.CloseAsync(1, cancel.Token);

        byte[] got = new byte[payload.Length];
        int filled = 0;
        while (filled < payload.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(filled), cancel.Token);
            Assert.AreNotEqual(0, count, "the finished stream still delivers its data");
            filled += count;
        }

        CollectionAssert.AreEqual(payload, got);
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[8], cancel.Token), "FIN already arrived");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ALocalCloseWithUnfinishedInboundStreamThrowsAfterDeliveringData()
    {
        byte[] payload = Pattern(37);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0xA5 }, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        byte[] head = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(head, cancel.Token));
        Assert.AreEqual(0xA5, head[0]);

        await inbound.WriteAsync(payload, cancel.Token);
        byte[] got = await ReadExact(outbound, payload.Length, cancel.Token);
        CollectionAssert.AreEqual(payload, got);

        await pair.Client.CloseAsync(0, cancel.Token);

        QuicException closed = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => await outbound.ReadAsync(new byte[8], cancel.Token));
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AParkedReadThrowsWhenTheConnectionClosesLocally()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0xA5 }, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        byte[] head = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(head, cancel.Token));
        Assert.AreEqual(0xA5, head[0]);

        ValueTask<int> parked = outbound.ReadAsync(new byte[8], cancel.Token);
        Assert.IsFalse(parked.IsCompleted, "the read parks before the local close");
        await Task.Delay(30, cancel.Token);

        await pair.Client.CloseAsync(0, cancel.Token);

        QuicException closed = await Assert.ThrowsExactlyAsync<QuicException>(async () => await parked);
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AProtocolErrorDetectedLocallyThrowsAfterDeliveringData()
    {
        byte[] payload = Pattern(37);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        byte[] got = await ReadExact(inbound, payload.Length, cancel.Token);
        CollectionAssert.AreEqual(payload, got);

        byte[] encoded = new byte[16];
        var frame = new QuicFrame { Kind = QuicFrameKind.Datagram, Data = [9, 9, 9] };
        int written = QuicFrameWriter.Write(frame, [], encoded);
        pair.Server.SessionForTest.CoreForTest.InjectApplicationPayload(encoded.AsSpan(0, written));
        Assert.IsTrue(pair.Server.SessionForTest.IsClosed, "the protocol error closes our own connection");
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, pair.Server.SessionForTest.CoreForTest.CloseError);
        pair.Server.SessionForTest.NotifyStreams();

        QuicException closed = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => await inbound.ReadAsync(new byte[8], cancel.Token));
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AParkedBulkReadThrowsWhenTheConnectionClosesWithoutFin()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0xA5 }, cancel.Token);
        ManagedQuicStream inbound = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        byte[] head = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(head, cancel.Token));
        Assert.AreEqual(0xA5, head[0]);

        ValueTask<int> parked = outbound.ReadAsync(new byte[SlabBytes], cancel.Token);
        Assert.IsFalse(parked.IsCompleted, "the bulk read parks before the close");
        await Task.Delay(30, cancel.Token);

        await pair.Client.CloseAsync(0, cancel.Token);

        QuicException closed = await Assert.ThrowsExactlyAsync<QuicException>(async () => await parked);
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AZeroLengthReadReturnsWithoutWaiting()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);

        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, await inbound.ReadAsync(Memory<byte>.Empty, quick.Token), "an empty read is answered at once");
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    private static async Task<ManagedQuicStream> OpenEchoStart(
        ManagedQuicConnection server, ManagedQuicStream outbound, CancellationToken cancellationToken)
    {
        // One byte brings the stream up on the server so the accept does not wait, and the reader consumes it.
        await outbound.WriteAsync(new byte[] { 0xA5 }, cancellationToken);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        byte[] head = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(head, cancellationToken), "the byte that opened the stream");
        Assert.AreEqual(0xA5, head[0]);
        return inbound;
    }

    private static async Task<byte[]> ReadExact(ManagedQuicStream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        Assert.AreEqual(length, filled, "the payload arrived whole");
        return buffer;
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ACountedReadStopsAtTheCountAndLeavesTheTailUntouched()
    {
        byte[] payload = Pattern(1536);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await OpenEchoStart(pair.Server, outbound, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);

        byte[] buffer = new byte[payload.Length + 64];
        Array.Fill(buffer, (byte)0xA5);
        int first = await inbound.ReadCore(buffer, 700, cancel.Token);
        Assert.IsTrue(first > 0 && first <= 700, "counted read returned " + first);
        CollectionAssert.AreEqual(payload.AsSpan(0, first).ToArray(), buffer.AsSpan(0, first).ToArray());
        for (int i = first; i < buffer.Length; i++)
        {
            Assert.AreEqual((byte)0xA5, buffer[i], "tail byte " + i);
        }

        int filled = first;
        while (filled < payload.Length)
        {
            Memory<byte> destination = buffer.AsMemory(filled, payload.Length - filled);
            int count = await inbound.ReadCore(destination, destination.Length, cancel.Token);
            Assert.AreNotEqual(0, count, "ended at " + filled);
            filled += count;
        }

        CollectionAssert.AreEqual(payload, buffer.AsSpan(0, payload.Length).ToArray());
        for (int i = payload.Length; i < buffer.Length; i++)
        {
            Assert.AreEqual((byte)0xA5, buffer[i], "tail byte " + i);
        }

        Assert.AreEqual(0, await inbound.ReadCore(buffer, 1, cancel.Token));
        await inbound.DisposeAsync();
        await outbound.DisposeAsync();
    }

    private static async Task<byte[]> ReadOneByteAtATime(ManagedQuicConnection server, int length, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        byte[] buffer = new byte[length];
        for (int i = 0; i < length; i++)
        {
            int count = await inbound.ReadAsync(buffer.AsMemory(i, 1), cancellationToken);
            Assert.AreEqual(1, count, "byte " + i);
        }

        Assert.AreEqual(0, await inbound.ReadAsync(new byte[1], cancellationToken), "the end after a 1-byte reader");
        await inbound.DisposeAsync();
        return buffer;
    }

    private static byte[] Pattern(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i * 31 + 7) & 0x7F);
        }

        return bytes;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    // The listener owns the server connection's socket, so the listener has to outlive both connections and go last.
    private sealed class Pair : IAsyncDisposable
    {
        private readonly ManagedQuicListener _listener;

        private Pair(ManagedQuicListener listener, ManagedQuicConnection client, ManagedQuicConnection server)
        {
            _listener = listener;
            Client = client;
            Server = server;
        }

        internal ManagedQuicConnection Client { get; }

        internal ManagedQuicConnection Server { get; }

        internal static async Task<Pair> OpenAsync(CancellationToken cancellationToken)
        {
            X509Certificate2 certificate = Certificate();
            ManagedQuicListener listener;
            try
            {
                listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                    {
                        ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                    }),
                }, cancellationToken);
            }
            catch
            {
                certificate.Dispose();
                throw;
            }

            // The listener keeps the certificate for the connections it serves, so it is not disposed here.
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
            ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
            }, cancellationToken);
            ManagedQuicConnection server = await accepted;
            return new Pair(listener, client, server);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().ConfigureAwait(false);
            await Server.DisposeAsync().ConfigureAwait(false);
            await _listener.DisposeAsync().ConfigureAwait(false);
        }
    }
}
#pragma warning restore CA1416
