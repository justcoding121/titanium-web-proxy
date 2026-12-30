#pragma warning disable CA1416 // QuicStreamType and QuicAbortDirection are the BCL value types. These tests open no platform listeners.
using System;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The coalesced-write burst is deferred by handing the actor turn back to the pool, not by spinning on a pool worker.
/// These cover the decision itself: an uncoalesced connection never defers, a burst that already has every writer defers none,
/// and a burst that is still growing defers at most <c>MaxBurstDeferrals</c> times so the turn always ends.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicCoalescedBurstTests
{
    private static readonly IPEndPoint Local = new(IPAddress.Loopback, 9);

    private static readonly IPEndPoint Remote = new(IPAddress.Loopback, 10);

    [TestMethod]
    public void AnUncoalescedConnectionNeverDefersItsTurn()
    {
        using var session = NewSession();
        ManagedQuicStream left = AddBidirectional(session, 0);
        ManagedQuicStream right = AddBidirectional(session, 4);
        session.EnqueueDirty(left);
        session.EnqueueDirty(right);

        Assert.IsFalse(session.CoalesceWrites);
        Assert.IsFalse(session.ShouldDeferCoalescedBurstForTest(), "a connection without coalescing runs its turn at once");
    }

    [TestMethod]
    public void ASingleWriterNeverDefersItsTurn()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream only = AddBidirectional(session, 0);
        session.EnqueueDirty(only);

        Assert.AreEqual(1, session.ActiveBidirectionalStreams);
        Assert.IsFalse(session.ShouldDeferCoalescedBurstForTest(), "one stream's turn packs itself");
    }

    [TestMethod]
    public void ABurstWithEveryWriterStagedDefersNothing()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream left = AddBidirectional(session, 0);
        ManagedQuicStream right = AddBidirectional(session, 4);
        session.EnqueueDirty(left);
        session.EnqueueDirty(right);

        Assert.AreEqual(2, session.DirtyCountForTest());
        Assert.IsFalse(session.ShouldDeferCoalescedBurstForTest(), "nothing is still landing, so this turn packs the burst");
    }

    [TestMethod]
    public void ABurstThatIsStillGrowingDefersAndThenRunsWhenTheCapIsReached()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream[] streams = new ManagedQuicStream[6];
        for (int i = 0; i < streams.Length; i++)
        {
            streams[i] = AddBidirectional(session, 4 * i);
        }

        // Each turn finds one more writer staged than the last, which is a burst that is still growing. It is handed back until
        // the cap is reached, so a stream that never lands cannot hold the actor open and the loop is always finite.
        session.EnqueueDirty(streams[0]);
        int deferrals = 0;
        while (true)
        {
            Assert.IsTrue(deferrals < 8, "the burst decision did not terminate");
            if (!session.ShouldDeferCoalescedBurstForTest())
            {
                break;
            }

            deferrals++;
            if (deferrals < streams.Length)
            {
                session.EnqueueDirty(streams[deferrals]);
            }
        }

        Assert.AreEqual(4, deferrals, "the cap bounds the deferrals instead of the turn looping on the worker");
    }

    [TestMethod]
    public void ABurstThatStopsGrowingRunsWithoutWaitingOutTheCap()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream first = AddBidirectional(session, 0);
        AddBidirectional(session, 4);
        AddBidirectional(session, 8);
        session.EnqueueDirty(first);

        Assert.IsTrue(session.ShouldDeferCoalescedBurstForTest(), "the first turn finds writers still staging");

        // No writer landed between the two turns, so the burst has stopped growing and this turn packs it. The old spin loop
        // waited for the same conclusion by burning thirty-two iterations of Thread.SpinWait plus Thread.Yield.
        Assert.IsFalse(session.ShouldDeferCoalescedBurstForTest(), "a burst that stopped growing is packed by the next turn");

        // The next burst starts its own count, so a later write is not held by the previous burst's bookkeeping.
        ManagedQuicStream second = AddBidirectional(session, 12);
        ManagedQuicStream third = AddBidirectional(session, 16);
        session.EnqueueDirty(third);
        session.EnqueueDirty(second);
        Assert.IsTrue(session.ShouldDeferCoalescedBurstForTest(), "a fresh burst defers again");
    }

    [TestMethod]
    public void AnEmptyBurstRunsImmediately()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        AddBidirectional(session, 0);
        AddBidirectional(session, 4);

        Assert.AreEqual(0, session.DirtyCountForTest());
        Assert.IsFalse(session.ShouldDeferCoalescedBurstForTest(), "a turn with nothing staged does not defer");
    }

    [TestMethod]
    public void DeferringATurnDoesNotSpinTheWorker()
    {
        // The old implementation called Thread.SpinWait(64) + Thread.Yield() up to thirty-two times inside a pool turn. This
        // measures the decision itself: sixteen deferrals of one burst cost no CPU time, which a spin of the same shape could
        // not claim.
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream first = AddBidirectional(session, 0);
        for (int i = 1; i < 8; i++)
        {
            AddBidirectional(session, 4 * i);
        }

        session.EnqueueDirty(first);
        var stopwatch = Stopwatch.StartNew();
        int deferrals = 0;
        for (int round = 0; round < 4; round++)
        {
            while (session.ShouldDeferCoalescedBurstForTest())
            {
                deferrals++;
                Assert.IsTrue(deferrals <= 64, "the burst decision did not terminate");
            }
        }

        stopwatch.Stop();
        Assert.IsTrue(deferrals > 0, "the burst was deferred at least once");
        Assert.IsTrue(
            stopwatch.ElapsedMilliseconds < 500,
            "the decision took " + stopwatch.ElapsedMilliseconds + " ms; it must not wait on a clock at all");
    }

    [TestMethod]
    public async Task ADeferredTurnHandsBackToTheReactorAndStillRuns()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream first = AddBidirectional(session, 0);
        AddBidirectional(session, 4);
        session.EnqueueDirty(first);

        int beforeRuns = session.ReactorRunsForTest;
        session.RequestFlush();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.DirtyCountForTest() != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.ReactorRunsForTest > beforeRuns, "the reactor ran the deferred turn");
        Assert.AreEqual(0, session.DirtyCountForTest(), "the deferred turn still drained the staged stream");
    }

    [TestMethod]
    public async Task TheReactorBlocksWhenIdleInsteadOfSpinning()
    {
        using var session = NewSession();
        session.EnableCoalesceForTest();
        ManagedQuicStream first = AddBidirectional(session, 0);
        AddBidirectional(session, 4);
        session.EnqueueDirty(first);

        int beforeRuns = session.ReactorRunsForTest;
        session.RequestFlush();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.ReactorRunsForTest == beforeRuns && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.ReactorRunsForTest > beforeRuns, "the reactor ran");
        await Task.Delay(100);
        int settled = session.ReactorRunsForTest;
        await Task.Delay(200);
        Assert.AreEqual(settled, session.ReactorRunsForTest, "an idle reactor must block on its signal, not spin");
    }
    [TestMethod]
    public void AnActorTurnThatCannotTakeTheStagedBytesRequeuesTheStream()
    {
        using var session = NewSession();
        ManagedQuicStream stream = AddBidirectional(session, 0);
        SetField(stream, "_stage", new byte[] { 1, 2, 3 });
        SetField(stream, "_stageLen", 3);
        SetField(stream, "_stageGate", 1);
        try
        {
            Assert.IsNull(AcceptOneDirty(session, stream));
            Assert.AreEqual(1, ActorState(stream), "the actor gave up ownership but kept the queued mark");
            Assert.IsTrue(stream.IsActorQueued, "the stream stays on the actor queue for a later turn");
            Assert.AreEqual(1, session.DirtyCountForTest(), "the turn pushed the stream back onto the dirty stack");
        }
        finally
        {
            SetField(stream, "_stageGate", 0);
            stream.ClearQueued();
        }
    }

    [TestMethod]
    public void AnActorFailureReleasesTheActiveMarkWhileKeepingAQueuedWriter()
    {
        using var session = NewSession();
        ManagedQuicStream stream = AddBidirectional(session, 0);
        SetField(stream, "_stageFin", 1);
        stream.AfterStagedFinTakenForTest = () =>
        {
            Assert.IsTrue(stream.TryMarkQueued(), "a writer queued while the actor was taking the staged FIN");
            throw new InvalidOperationException("injected accept failure");
        };
        try
        {
            Assert.IsNull(AcceptOneDirty(session, stream));
        }
        finally
        {
            stream.AfterStagedFinTakenForTest = null;
        }

        Assert.AreEqual(1, ActorState(stream), "the actor released its active bit and kept the queued bit");
        Assert.IsTrue(stream.IsActorQueued);
        stream.ClearQueued();
    }

    [TestMethod]
    public void AnAcceptedActorRequeuesAStreamWithNewlyStagedBytes()
    {
        using var session = NewSession();
        ManagedQuicStream stream = AddBidirectional(session, 0);
        stream.BeginActor();
        SetField(stream, "_stage", new byte[] { 9 });
        SetField(stream, "_stageLen", 1);
        try
        {
            typeof(QuicConnectionSession)
                .GetMethod("CompleteAcceptedActor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(session, new object?[] { stream });
            Assert.AreEqual(1, ActorState(stream), "the actor handed ownership back to the dirty stack");
            Assert.IsTrue(stream.IsActorQueued);
            Assert.AreEqual(1, session.DirtyCountForTest(), "the newly staged bytes are queued for the next turn");
        }
        finally
        {
            stream.ClearQueued();
        }
    }

    private static int ActorState(ManagedQuicStream stream) =>
        (int)typeof(ManagedQuicStream)
            .GetField("_actorQueued", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(stream)!;

    private static void SetField(ManagedQuicStream stream, string name, object? value) =>
        typeof(ManagedQuicStream)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(stream, value);

    private static ManagedQuicStream? AcceptOneDirty(QuicConnectionSession session, ManagedQuicStream stream) =>
        (ManagedQuicStream?)typeof(QuicConnectionSession)
            .GetMethod("AcceptOneDirty", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, new object?[] { stream });

    private static QuicConnectionSession NewSession()
    {
        var core = new QuicConnectionCore();
        return new QuicConnectionSession(core, new NullTransport(), Local, Remote, ownsTransport: true);
    }

    private static ManagedQuicStream AddBidirectional(QuicConnectionSession session, long id)
    {
        var stream = new ManagedQuicStream(session, id, QuicStreamType.Bidirectional);
        session.AddStream(stream);
        return stream;
    }

    private sealed class NullTransport : IUdpPacketTransport
    {
        public IPEndPoint LocalEndpoint { get; } = Local;

        public int MaximumDatagramSize => 1200;

        public int PathProbeLimit => 0;

        public int ReceiveBufferBytes => 0;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken) =>
            new(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint remote, CancellationToken cancellationToken) =>
            new(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, LocalEndpoint));

        public int ReceiveQueued(int maximum) => 0;

        public ReadOnlySpan<byte> QueuedDatagram(int index) => default;

        public void ReleaseQueued()
        {
        }

        public bool DatagramPending => false;

        public void Dispose()
        {
        }
    }
}
