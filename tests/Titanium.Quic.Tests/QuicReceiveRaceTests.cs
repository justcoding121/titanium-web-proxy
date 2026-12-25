using System;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicReceiveRaceTests
{
    [TestMethod]
    [Timeout(10000)]
    public async Task DataCompletesTheWaitAndLeavesTheReceiveRunnable()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var posted = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<UdpReceived> receive = new(posted.Task);
        ValueTask<bool> wait = race.WaitForReceiveAsync(receive, TimeSpan.FromSeconds(5), CancellationToken.None);
        posted.SetResult(new UdpReceived(4, new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.IsTrue(await wait);
        UdpReceived taken = race.Take();
        Assert.AreEqual(4, taken.Count);
        Assert.IsFalse(posted.Task.IsCanceled);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ADatagramResumesInlineAndTheTimerStaysAsynchronous()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var posted = new TaskCompletionSource<UdpReceived>();
        ValueTask<bool> wait = race.WaitForReceiveAsync(new ValueTask<UdpReceived>(posted.Task), TimeSpan.FromSeconds(5), CancellationToken.None);
        posted.SetResult(new UdpReceived(4, new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.IsTrue(wait.IsCompleted, "a datagram must resume the wait on the thread that completed the receive");
        Assert.IsFalse(RunsContinuationsAsynchronously(race), "a datagram signal queued the waiter");
        Assert.IsTrue(wait.IsCompleted ? wait.Result : await wait);
        Assert.AreEqual(4, race.Take().Count);

        var hanging = new TaskCompletionSource<UdpReceived>();
        ValueTask<bool> timed = race.WaitForReceiveAsync(new ValueTask<UdpReceived>(hanging.Task), TimeSpan.FromMilliseconds(40), CancellationToken.None);
        Assert.IsFalse(await timed);
        Assert.IsTrue(RunsContinuationsAsynchronously(race), "the timer resumed the wait on its own callback");
        Assert.IsFalse(hanging.Task.IsCompleted, "the timer cancelled the posted receive");
        Assert.IsFalse(race.Ready);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task TheTimerWakesTheWaitWithoutCancellingTheReceive()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var posted = new TaskCompletionSource<UdpReceived>();
        ValueTask<UdpReceived> receive = new(posted.Task);
        bool data = await race.WaitForReceiveAsync(receive, TimeSpan.FromMilliseconds(40), CancellationToken.None);
        Assert.IsFalse(data);
        Assert.IsFalse(race.Ready);
        Assert.IsFalse(posted.Task.IsCompleted, "the timer cancelled the posted receive");
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task AnEarlierArmedTimerDoesNotCompleteALaterWait()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var firstPosted = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<UdpReceived> firstReceive = new(firstPosted.Task);
        ValueTask<bool> first = race.WaitForReceiveAsync(firstReceive, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        firstPosted.SetResult(new UdpReceived(1, new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.IsTrue(await first);
        _ = race.Take();

        var secondPosted = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<UdpReceived> secondReceive = new(secondPosted.Task);
        var started = Stopwatch.StartNew();
        ValueTask<bool> second = race.WaitForReceiveAsync(secondReceive, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Task.Delay(350);
        Assert.IsFalse(second.IsCompleted, "the timer armed for the previous wait completed this one");
        secondPosted.SetResult(new UdpReceived(2, new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.IsTrue(await second);
        Assert.IsTrue(started.Elapsed < TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, race.Take().Count);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ShutdownWakesTheWaitAndDoesNotCancelTheReceive()
    {
        using var stop = new CancellationTokenSource();
        using var race = new QuicReceiveRace(stop.Token);
        var posted = new TaskCompletionSource<UdpReceived>();
        ValueTask<bool> wait = race.WaitForReceiveAsync(new ValueTask<UdpReceived>(posted.Task), TimeSpan.FromSeconds(5), stop.Token);
        stop.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await wait);
        Assert.IsFalse(posted.Task.IsCanceled);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ALateCallbackFromThePreviousReceiveDoesNotFinishTheNextWait()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var first = new LateSource();
        ValueTask<bool> firstWait = race.WaitForReceiveAsync(first.Receive, TimeSpan.FromSeconds(5), CancellationToken.None);
        Action<object?>? stale = first.Continuation;
        object? staleState = first.ContinuationState;
        first.MarkComplete(1);
        Assert.IsFalse(race.Ready, "the result is not published until its callback runs");
        stale?.Invoke(staleState);
        Assert.IsTrue(race.Ready);
        Assert.IsTrue(await firstWait);
        Assert.AreEqual(1, race.Take().Count);

        var second = new LateSource();
        ValueTask<bool> wait = race.WaitForReceiveAsync(second.Receive, TimeSpan.FromSeconds(5), CancellationToken.None);
        stale?.Invoke(staleState);
        await Task.Delay(50);
        Assert.IsFalse(wait.IsCompleted, "a callback from the receive already taken completed the next wait");
        Assert.IsFalse(race.Ready);

        second.MarkComplete(2);
        second.RunCallback();
        Assert.IsTrue(await wait);
        Assert.IsTrue(race.Ready);
        Assert.AreEqual(2, race.Take().Count);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task AWaitLongerThanTheTimerMaximumDoesNotThrow()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var hanging = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<bool> wait = race.WaitForReceiveAsync(new ValueTask<UdpReceived>(hanging.Task), TimeSpan.MaxValue, CancellationToken.None);
        hanging.SetResult(new UdpReceived(3, new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.IsTrue(await wait);
        Assert.AreEqual(3, race.Take().Count);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task AWakeEndsAParkedWaitWithoutTakingTheReceive()
    {
        using var race = new QuicReceiveRace(CancellationToken.None);
        var posted = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<bool> wait = race.WaitForReceiveAsync(new ValueTask<UdpReceived>(posted.Task), Timeout.InfiniteTimeSpan, CancellationToken.None);
        Assert.IsFalse(wait.IsCompleted, "the wait finished before the wake");
        race.Wake();
        Assert.IsFalse(await wait, "a wake must end the wait as a timer would, not as a datagram");
        Assert.IsFalse(race.Ready, "a wake took the receive");
        posted.SetResult(new UdpReceived(4, new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.AreEqual(4, race.Take().Count);
    }

    private static bool RunsContinuationsAsynchronously(QuicReceiveRace race)
    {
        object boxed = typeof(QuicReceiveRace).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(race)!;
        return (bool)boxed.GetType().GetProperty(nameof(ManualResetValueTaskSourceCore<bool>.RunContinuationsAsynchronously))!
            .GetValue(boxed)!;
    }

    /// <summary>
    /// Completes a receive without running the continuation the race hooked, so the test can deliver that callback late.
    /// </summary>
    private sealed class LateSource : IValueTaskSource<UdpReceived>
    {
        private ManualResetValueTaskSourceCore<UdpReceived> _core;

        private Action<object?>? _continuation;

        private object? _state;

        internal ValueTask<UdpReceived> Receive => new(this, _core.Version);

        internal void MarkComplete(int count) =>
            _core.SetResult(new UdpReceived(count, new IPEndPoint(IPAddress.Loopback, 9)));

        internal void RunCallback() => _continuation?.Invoke(_state);

        internal Action<object?>? Continuation => _continuation;

        internal object? ContinuationState => _state;

        public UdpReceived GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _continuation = continuation;
            _state = state;
        }
    }
}
