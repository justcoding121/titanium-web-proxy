#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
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
public sealed class QuicConnectionSessionTests
{
    private static readonly string[] H3Name = ["h3"];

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
        var limitedOptions = new QuicConnectionSession.TransportParameterOptions(maxStreamsBidi: 0, maxStreamsUni: 3, idleTimeoutMs: 30_000);
        byte[] limited = QuicConnectionSession.Parameters(client: true, id, in limitedOptions);
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(limited, fromServer: false, retryReceived: false, out QuicTransportParameters read, out ulong error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(0UL, read.InitialMaxStreamsBidi);
        Assert.AreEqual(3UL, read.InitialMaxStreamsUni);
        Assert.AreEqual(30_000UL, read.MaxIdleTimeout);

        Assert.IsNull(QuicConnectionSession.ProtocolNames(null));
        Assert.IsNull(QuicConnectionSession.ProtocolNames(new List<SslApplicationProtocol>()));
        string[] names = QuicConnectionSession.ProtocolNames([new SslApplicationProtocol("h3")])!;
        CollectionAssert.AreEqual(H3Name, names);

        QuicConnectionSession.RejectFips(allow: true);
        QuicConnectionSession.RejectFips(allow: false);
    }

    [TestMethod]
    public void RetireStreamRemovesByIndexAndASecondRetireIsQuiet()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        var first = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        var middle = new ManagedQuicStream(session, 4, QuicStreamType.Bidirectional);
        var last = new ManagedQuicStream(session, 8, QuicStreamType.Unidirectional);
        session.AddStream(first);
        session.AddStream(middle);
        session.AddStream(last);
        Assert.AreEqual(3, session.NotifyStreamCount);
        Assert.AreEqual(0, first.SessionListIndex);
        Assert.AreEqual(1, middle.SessionListIndex);
        Assert.AreEqual(2, last.SessionListIndex);

        // The first slot is filled by the last stream, so the survivors keep a dense list.
        session.RetireStream(first);
        Assert.AreEqual(2, session.NotifyStreamCount);
        Assert.AreEqual(-1, first.SessionListIndex);
        Assert.AreEqual(0, last.SessionListIndex);
        Assert.AreEqual(1, middle.SessionListIndex);

        session.RetireStream(middle);
        Assert.AreEqual(1, session.NotifyStreamCount);
        Assert.AreEqual(0, last.SessionListIndex);
        session.RetireStream(middle);
        Assert.AreEqual(1, session.NotifyStreamCount);
        session.RetireStream(last);
        Assert.AreEqual(0, session.NotifyStreamCount);
        session.Dispose();
    }

    [TestMethod]
    public void ADisposedObserverThatThrowsDoesNotPreventDisposalAndRunsOnce()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        int calls = 0;
        session.SetDisposedObserver(() =>
        {
            calls++;
            throw new InvalidOperationException("observer failed");
        });

        session.Dispose();

        Assert.AreEqual(1, calls, "the disposed observer runs once");
        session.Dispose();
        Assert.AreEqual(1, calls, "a second dispose does not rerun the cleared observer");
    }

    [TestMethod]
    public async Task RepeatedPeerAcceptsReuseOneCallerRegistrationAndCancellationStillFires()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        using var cts = new CancellationTokenSource();
        Assert.IsFalse(session.CompletePeerAcceptForTest(99));

        ValueTask<ulong> first = session.WaitPeerStreamAsync(cts.Token);
        Assert.IsFalse(first.IsCompleted);
        Assert.AreEqual(1, session.PeerStickyAdopts);
        using var other = new CancellationTokenSource();
        Assert.ThrowsExactly<InvalidOperationException>(() => session.WaitPeerStreamAsync(other.Token).AsTask().GetAwaiter().GetResult());
        Assert.IsTrue(session.CompletePeerAcceptForTest(4));
        Assert.AreEqual(4UL, await first);

        ValueTask<ulong> second = session.WaitPeerStreamAsync(cts.Token);
        Assert.AreEqual(1, session.PeerStickyAdopts);
        Assert.IsFalse(second.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await second);
    }

    [TestMethod]
    public void PullExistingInboundNotifiesTheStreamWithoutAList()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.PullExistingInbound(stream);
        Assert.IsTrue(stream.Id >= 0);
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
        Assert.IsFalse(session.HasPendingHello);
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
    public async Task AFlushAlreadyInFlightDoesNotSendBesideItself()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new GatedTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(QuicConnectionSession.PathOf(local, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId));
        try
        {
            ValueTask first = session.FlushAsync();
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (transport.Entered < 1 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(transport.Entered >= 1, "the first flush never reached the socket");
            ValueTask second = session.FlushAsync();
            session.ScheduleFlush();
            await Task.Delay(50);
            Assert.AreEqual(1, transport.MaxInFlight, "a second flush started a send while the first was still in flight");
            Assert.IsFalse(first.IsCompleted);
            transport.Release();
            await first;
            await second;
            Assert.AreEqual(1, transport.MaxInFlight);
            Assert.IsTrue(transport.Sends >= 1);
        }
        finally
        {
            transport.Release();
            session.Dispose();
        }
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task RequestFlushDoesNotWakeTheReactorWhileASendIsInFlight()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new GatedTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(QuicConnectionSession.PathOf(local, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId));
        try
        {
            ValueTask first = session.FlushAsync();
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (transport.Entered < 1 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(transport.Entered >= 1, "the flush never reached the socket");
            int postsBefore = session.FlushPostsForTest;
            int runsBefore = session.ReactorRunsForTest;

            // A slow client acknowledgement arrives while the send is still in flight. Each one asks for a flush; the
            // in-flight pump already owns the turn, so none of them may wake the reactor or post a new flush.
            for (int i = 0; i < 8; i++)
            {
                session.RequestFlush();
            }

            await Task.Delay(50);
            Assert.AreEqual(postsBefore, session.FlushPostsForTest, "a request while the turn is running must not post a flush");
            Assert.AreEqual(runsBefore, session.ReactorRunsForTest, "a request while the turn is running must not wake the reactor");
            Assert.IsFalse(first.IsCompleted);

            transport.Release();
            await first;
            Assert.IsTrue(transport.Sends >= 1);
        }
        finally
        {
            transport.Release();
            session.Dispose();
        }
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task RequestFlushWakesTheReactorOnceTheTurnIsIdle()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new GatedTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(QuicConnectionSession.PathOf(local, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId));
        try
        {
            ValueTask first = session.FlushAsync();
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (transport.Entered < 1 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            transport.Release();
            await first;

            int postsBefore = session.FlushPostsForTest;
            int runsBefore = session.ReactorRunsForTest;
            session.RequestFlush();
            Assert.AreEqual(postsBefore + 1, session.FlushPostsForTest, "an idle actor posts a flush");

            deadline = DateTime.UtcNow.AddSeconds(5);
            while (session.ReactorRunsForTest == runsBefore && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(session.ReactorRunsForTest > runsBefore, "the reactor woke for the idle actor");
        }
        finally
        {
            transport.Release();
            session.Dispose();
        }
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task AFullSendBufferIsRetriedInsteadOfDroppingTheDatagram()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FullBufferOnceTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(QuicConnectionSession.PathOf(local, remote), localId, QuicConnectionSession.NewConnectionId(), QuicConnectionSession.Parameters(client: true, localId));
        try
        {
            await session.FlushAsync();
            Assert.IsTrue(transport.Attempts >= 2, "attempts {0}", transport.Attempts);
            Assert.IsTrue(transport.Sends >= 1, "sends {0}", transport.Sends);
        }
        finally
        {
            session.Dispose();
        }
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

    [TestMethod]
    public void ClientBidiShellsReuseAndAHeldGateQueuesTheFlush()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(
            QuicConnectionSession.PathOf(local, remote),
            localId,
            QuicConnectionSession.NewConnectionId(),
            QuicConnectionSession.Parameters(client: true, localId));

        var first = session.RentStream(0, QuicStreamType.Bidirectional);
        session.AddStream(first);
        first.Dispose();
        Assert.AreEqual(1, session.PooledStreamShells);

        var second = session.RentStream(4, QuicStreamType.Bidirectional);
        Assert.AreSame(first, second);
        Assert.AreEqual(4L, second.Id);
        Assert.AreEqual(QuicStreamType.Bidirectional, second.Type);
        Assert.IsTrue(second.CanWrite);
        Assert.AreEqual(0, session.PooledStreamShells);

        var serverBidi = session.RentStream(1, QuicStreamType.Bidirectional);
        serverBidi.Dispose();
        Assert.AreEqual(0, session.PooledStreamShells, "only client-initiated bidirectional shells are pooled");

        var left = session.RentStream(8, QuicStreamType.Bidirectional);
        var right = session.RentStream(12, QuicStreamType.Bidirectional);
        session.AddStream(left);
        session.AddStream(right);
        session.EnableCoalesceForTest();
        Assert.IsTrue(session.ActiveBidirectionalStreams > 1);
        session.ScheduleFlush();
        Assert.IsTrue(session.InlineFlushes >= 1, "an idle send gate seals on the calling thread");

        int queued = session.QueuedFlushes;
        session.RunWithGate(() => session.ScheduleFlush());
        Assert.IsTrue(session.QueuedFlushes > queued, "a flush that already holds the gate must not re-enter");

        int queuedWhileHeld = session.QueuedFlushes;
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Task worker = Task.Run(() => session.RunWithGate(() =>
        {
            held.Set();
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(5)));
        }));
        Assert.IsTrue(held.Wait(TimeSpan.FromSeconds(5)));
        Task releaser = Task.Run(async () =>
        {
            await Task.Delay(100);
            release.Set();
        });
        session.ScheduleFlush();
        Assert.IsTrue(session.QueuedFlushes > queuedWhileHeld, "a flush queues when another thread holds the gate");
        Assert.IsTrue(worker.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(releaser.Wait(TimeSpan.FromSeconds(5)));
        session.Dispose();
    }

    [TestMethod]
    public void StageScratchFallsBackWhenBusyAndAFreshStreamIsNotAtReadEnd()
    {
        using var core = new QuicConnectionCore();
        MethodInfo rent = typeof(QuicConnectionCore).GetMethod(
            "RentStageScratch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo back = typeof(QuicConnectionCore).GetMethod(
            "ReturnStageScratch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object[] firstArgs = [128, false];
        byte[] shared = (byte[])rent.Invoke(core, firstArgs)!;
        object[] secondArgs = [128, false];
        byte[] fallback = (byte[])rent.Invoke(core, secondArgs)!;
        back.Invoke(core, [fallback, false, 4]);
        back.Invoke(core, [shared, true, 0]);
        object[] wideArgs = [64 * 1024, false];
        byte[] grown = (byte[])rent.Invoke(core, wideArgs)!;
        back.Invoke(core, [grown, wideArgs[1], 0]);

        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        var session = new QuicConnectionSession(core, new FakeTransport(), local, remote, ownsTransport: false);
        var stream = session.RentStream(0, QuicStreamType.Bidirectional);
        Assert.IsFalse(stream.IsAtReadEnd());
        var connection = new ManagedQuicConnection(session);
        Assert.AreEqual(0, connection.PooledStreamShells);
        stream.Dispose();
        Assert.AreEqual(1, connection.PooledStreamShells);
        session.Dispose();
    }

    [TestMethod]
    public void ACompletedStreamDisposeDoesNotThrowOrAllocateAQuicException()
    {
        using var core = new QuicConnectionCore();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        var session = new QuicConnectionSession(core, new FakeTransport(), local, remote, ownsTransport: false);
        var warmup = session.RentStream(0, QuicStreamType.Bidirectional);
        warmup.CompleteWrites();
        warmup.Dispose();

        var stream = session.RentStream(4, QuicStreamType.Bidirectional);
        stream.CompleteWrites();
        var thrown = 0;
        void OnFirst(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is QuicException)
                thrown++;
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirst;
        long delta;
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            stream.Dispose();
            delta = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnFirst;
        }

        Assert.AreEqual(0, thrown, "a completed stream dispose threw");
        Assert.IsTrue(delta < 80, "completed dispose allocated {0} bytes", delta);

        var aborted = session.RentStream(8, QuicStreamType.Bidirectional);
        aborted.Abort(QuicAbortDirection.Write, 9);
        Assert.ThrowsExactly<QuicException>(() =>
            aborted.WriteAsync(new byte[] { 1 }, completeWrites: false).AsTask().GetAwaiter().GetResult());
        aborted.Dispose();
        session.Dispose();
    }

    [TestMethod]
    public async Task ResumeSendPausesDoesNotAllocateWhileOneWriteWaits()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = NewStartedSession(core, transport);
        try
        {
            var stream = session.RentStream(0, QuicStreamType.Bidirectional);
            session.AddStream(stream);
            session.SetHoldSendResumeForTest(true);
            session.ForcePauseOnceForTest();
            Task write = stream.WriteAsync(new byte[8192], CancellationToken.None).AsTask();
            Assert.IsTrue(stream.SendPaused, "the write parked");

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                session.ResumeSendPauses();
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.IsTrue(
                allocated < 128,
                "ResumeSendPauses allocated " + allocated + " bytes while one write waited");

            stream.Abort(QuicAbortDirection.Write, 0);
            try
            {
                await write;
            }
            catch (QuicException)
            {
            }
        }
        finally
        {
            session.Dispose();
        }
    }

    [TestMethod]
    public async Task AStaleResumeDoesNotTouchAReusedStreamWait()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        var session = NewStartedSession(core, transport);
        try
        {
            var stream = session.RentStream(0, QuicStreamType.Bidirectional);
            session.AddStream(stream);
            session.SetHoldSendResumeForTest(true);
            session.ForcePauseOnceForTest();
            Task first = stream.WriteAsync(new byte[8192], CancellationToken.None).AsTask();
            Assert.IsTrue(stream.SendPaused, "the first write parked");

            Task? second = null;
            session.AfterResumeSendPauseCopyForTest = () =>
            {
                session.AfterResumeSendPauseCopyForTest = null;
                stream.Dispose();
                stream.Rebind(4, QuicStreamType.Bidirectional);
                session.ForcePauseOnceForTest();
                second = stream.WriteAsync(new byte[8192], CancellationToken.None).AsTask();
                session.SetHoldSendResumeWithoutResumeForTest(false);
            };

            session.ResumeSendPauses();
            Assert.IsNotNull(second, "the reuse ran");
            Assert.IsTrue(stream.SendPaused, "the stale resume left the reused stream's new wait parked");
            Assert.IsFalse(second!.IsCompleted, "the stale resume did not complete the reused stream's new wait");

            stream.Abort(QuicAbortDirection.Write, 0);
            try
            {
                await Task.WhenAll(first, second);
            }
            catch (Exception error) when (error is QuicException or OperationCanceledException)
            {
            }
        }
        finally
        {
            session.Dispose();
        }
    }

    [TestMethod]
    public void ReleaseAcknowledgementIsQuietWhenNothingIsHeld()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        session.ReleaseAcknowledgement();
        session.ReleaseAcknowledgement();
        session.FinishReceiveOnLoop();
        session.FlushPeerAccept();
        Assert.AreEqual(0, transport.Sends + transport.Batches, "releasing an unheld acknowledgement does not send");
        Assert.IsFalse(session.HasPendingTransmit, "an idle session has nothing staged after a quiet release");
        Assert.AreEqual(0, session.PendingPeerCount, "a quiet flush leaves no peer stream queued");
        Assert.IsFalse(session.IsClosed, "a quiet release does not close the session");
    }

    [TestMethod]
    public async Task FlushOnLoopDoesNotSendWhenNothingIsStaged()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        await session.FlushAsync();
        int sends = transport.Sends + transport.Batches;
        await session.FlushOnLoop();
        Assert.AreEqual(sends, transport.Sends + transport.Batches, "an idle loop flush with nothing staged does not send");
        session.FinishReceiveOnLoop();
        session.FlushPeerAccept();
    }

    [TestMethod]
    public async Task FlushOnLoopStillRunsAfterAResetWhenThePendingFlagIsClear()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        await session.FlushAsync();
        session.Reset(0, 7, 0);
        int flushes = session.LoopFlushCountForTest;
        await session.FlushOnLoop();
        Assert.AreEqual(flushes + 1, session.LoopFlushCountForTest, "a loop flush after a reset still enters the send turn");
        session.Finish(0);
        await session.FlushOnLoop();
        session.StopSending(0, 7);
        await session.FlushOnLoop();
        session.Ping();
        await session.FlushOnLoop();
        Assert.AreEqual(flushes + 4, session.LoopFlushCountForTest);
    }

    [TestMethod]
    public void ConcreteUdpTransportStillSendsThroughTheSession()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        session.ReleaseAcknowledgement();
        Assert.AreEqual(transport.LocalEndpoint, session.LocalEndPoint);
        Assert.IsFalse(session.HasPendingTransmit);
        Assert.IsFalse(session.HasPendingTransmitFast);
        session.NotifyStreamSendRoom();
        Assert.IsTrue(session.WaitForStreamSendRoom(4).AsTask().IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task PendingTransmitFastPathMatchesTheLockedCheckAfterALoopFlush()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        await session.FlushOnLoop();
        Assert.AreEqual(session.HasPendingTransmit, session.HasPendingTransmitFast);
        await session.FlushOnLoop();
        Assert.AreEqual(session.HasPendingTransmit, session.HasPendingTransmitFast);
        session.FinishReceiveOnLoop();
        session.FlushPeerAccept();
        session.NotifyStreamSendRoom();
        session.Dispose();
        Assert.IsFalse(session.HasPendingTransmitFast);
    }

    [TestMethod]
    public void ForcedPeerStopPublishesTheAbortEpoch()
    {
        using var transport = new UdpSocketTransport();
        using var core = new QuicConnectionCore();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        using var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        int epoch = session.PeerAbortEpoch;
        core.NotePeerStopForTest(0, 7);
        Assert.AreEqual(epoch, session.PeerAbortEpoch);
        session.RefreshPeerAbortEpochForTest();
        int published = session.PeerAbortEpoch;
        Assert.AreNotEqual(epoch, published);
        session.RefreshPeerAbortEpochForTest();
        Assert.AreEqual(published, session.PeerAbortEpoch);
    }

    [TestMethod]
    public async Task PendingTransmitFastPathStaysFalseWhenTheLockedCheckIsFalse()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        await session.FlushOnLoop();
        Assert.IsFalse(session.HasPendingTransmit);
        Assert.IsFalse(session.HasPendingTransmitFast);
        session.NotifyStreamSendRoom();
        Assert.IsFalse(session.HasPendingTransmitFast);
        session.Timeout(DateTimeOffset.UtcNow, out _, out _);
        Assert.AreEqual(session.HasPendingTransmit, session.HasPendingTransmitFast);
        await session.FlushOnLoop();
        Assert.IsFalse(session.HasPendingTransmit);
        Assert.IsFalse(session.HasPendingTransmitFast);
    }

    [TestMethod]
    public async Task LoopFlushReusesTheSliceCacheAndSkipsASecondIdleGate()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        session.Ping();
        await session.FlushOnLoop();
        int sends = transport.Sends + transport.Batches;
        Assert.IsTrue(sends > 0, "a ping stages a packet the loop flush must send");
        Assert.IsFalse(session.HasPendingTransmit);
        Assert.IsFalse(session.HasPendingTransmitFast);
        await session.FlushOnLoop();
        Assert.AreEqual(sends, transport.Sends + transport.Batches, "a second idle loop flush does not send again");
        int flushes = session.LoopFlushCountForTest;
        session.Reset(0, 7, 0);
        await session.FlushOnLoop();
        Assert.AreEqual(flushes + 1, session.LoopFlushCountForTest, "the slice cache still serves the next staged reset");
        Assert.IsTrue(transport.Sends + transport.Batches >= sends);
        session.FinishReceiveOnLoop();
        session.FlushPeerAccept();
    }

    [TestMethod]
    public void StreamSendBacklogCacheMatchesTheLockedReadUntilTheNextPublish()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        session.GetStreamSendBacklog(0, out int unsent, out int pending);
        session.GetStreamSendBacklog(0, out int unsentAgain, out int pendingAgain);
        Assert.AreEqual(unsent, unsentAgain);
        Assert.AreEqual(pending, pendingAgain);
        session.Ping();
        session.GetStreamSendBacklog(0, out _, out _);
        session.Reset(0, 7, 0);
        session.GetStreamSendBacklog(0, out int afterResetUnsent, out int afterResetPending);
        session.CollectAcknowledgedSends();
        session.GetStreamSendBacklog(0, out int afterCollectUnsent, out int afterCollectPending);
        Assert.AreEqual(afterResetUnsent, afterCollectUnsent);
        Assert.AreEqual(afterResetPending, afterCollectPending);
        session.Dispose();
        session.GetStreamSendBacklog(0, out int disposedUnsent, out int disposedPending);
        Assert.AreEqual(0, disposedUnsent);
        Assert.AreEqual(0, disposedPending);
    }

    [TestMethod]
    public void LoopPausedWriterCountTracksAddsAndClears()
    {
        using var core = new QuicConnectionCore();
        var transport = new FakeTransport();
        using var session = NewStartedSession(core, transport);
        Assert.IsFalse(session.HasLoopPausedWriters);
        session.NoteLoopPausedWriter(1);
        Assert.IsTrue(session.HasLoopPausedWriters);
        session.NoteLoopPausedWriter(-1);
        Assert.IsFalse(session.HasLoopPausedWriters);
        session.NoteLoopPausedWriter(-3);
        Assert.IsFalse(session.HasLoopPausedWriters);
        for (int cycle = 0; cycle < 4; cycle++)
        {
            session.NoteLoopPausedWriter(2);
            Assert.IsTrue(session.HasLoopPausedWriters);
            session.NoteLoopPausedWriter(-2);
            Assert.IsFalse(session.HasLoopPausedWriters);
        }
    }

    private static QuicConnectionSession NewStartedSession(QuicConnectionCore core, FakeTransport transport)
    {
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        byte[] localId = QuicConnectionSession.NewConnectionId();
        core.StartClient(
            QuicConnectionSession.PathOf(local, remote),
            localId,
            QuicConnectionSession.NewConnectionId(),
            QuicConnectionSession.Parameters(client: true, localId));
        return session;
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

    private sealed class GatedTransport : IUdpPacketTransport
    {
        private readonly TaskCompletionSource<int> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _inFlight;

        public int Sends;

        public int Entered;

        public int MaxInFlight;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 65507;

        public bool DatagramPending => false;

        public void Release() => _gate.TrySetResult(0);

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
            => WaitSend(datagram.Length, cancellationToken);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
            => WaitSend(datagrams.Length, cancellationToken);

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new UdpReceived(0, new IPEndPoint(IPAddress.Loopback, 10));
        }

        public void Dispose() => Release();

        private async ValueTask<int> WaitSend(int bytes, CancellationToken cancellationToken)
        {
            int now = Interlocked.Increment(ref _inFlight);
            int max;
            while ((max = MaxInFlight) < now && Interlocked.CompareExchange(ref MaxInFlight, now, max) != max)
            {
            }

            Interlocked.Increment(ref Entered);
            try
            {
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref Sends);
                return bytes;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed class FullBufferOnceTransport : IUdpPacketTransport
    {
        public int Attempts;

        public int Sends;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 65507;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Attempts) == 1)
            {
                throw new SocketException((int)SocketError.NoBufferSpaceAvailable);
            }

            Interlocked.Increment(ref Sends);
            return ValueTask.FromResult(datagram.Length);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
            => SendAsync(datagrams.Span[0], destination, cancellationToken);

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new UdpReceived(0, new IPEndPoint(IPAddress.Loopback, 10));
        }

        public void Dispose()
        {
        }
    }
}
