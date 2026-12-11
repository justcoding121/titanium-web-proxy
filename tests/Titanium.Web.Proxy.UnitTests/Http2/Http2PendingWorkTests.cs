using System;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class Http2PendingWorkTests
{
    [TestMethod]
    public async Task DrainWhenIdleIsAlreadyComplete()
    {
        var work = new Http2PendingWork();
        Assert.IsTrue(work.IsEmpty);
        Task drain = work.DrainAsync();
        Assert.IsTrue(drain.IsCompletedSuccessfully);
        await work.WhenAllAsync();
        work.Track(Task.CompletedTask);
        work.Track(default(ValueTask));
        Assert.IsTrue(work.IsEmpty);
    }

    [TestMethod]
    public async Task EnterExitAndExtraExitKeepTheCounterFromGoingNegative()
    {
        var work = new Http2PendingWork();
        work.Enter();
        work.Enter();
        Task drain = work.DrainAsync();
        work.Exit();
        Assert.IsFalse(drain.IsCompleted);
        Assert.IsFalse(work.IsEmpty);
        work.Exit();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(work.IsEmpty);
        work.Exit();
        Assert.IsTrue(work.IsEmpty);
        Assert.IsTrue(work.DrainAsync().IsCompletedSuccessfully);

        work.Enter();
        Task again = work.WhenAllAsync();
        Task shared = work.DrainAsync();
        work.Exit();
        await Task.WhenAll(again, shared).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task ConcurrentEnterAndExitDrainOnce()
    {
        var work = new Http2PendingWork();
        const int width = 32;
        Parallel.For(0, width, _ => work.Enter());
        Task drain = work.DrainAsync();
        Assert.IsFalse(drain.IsCompleted);
        Parallel.For(0, width, _ => work.Exit());
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(work.IsEmpty);
    }

    [TestMethod]
    public async Task TrackTaskCoversCompletedPendingFaultedAndCanceled()
    {
        var logged = new Http2PendingWork(NullLogger.Instance);
        logged.Track(Task.FromException(new InvalidOperationException("already")));
        Assert.IsTrue(logged.IsEmpty);

        var quiet = new Http2PendingWork();
        quiet.Track(Task.FromException(new InvalidOperationException("quiet")));
        Assert.IsTrue(quiet.IsEmpty);

        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        quiet.Track(pending.Task);
        quiet.Track(pending.Task);
        Assert.IsFalse(quiet.IsEmpty);
        Task drain = quiet.DrainAsync();
        pending.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(quiet.IsEmpty);

        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        quiet.Track(fault.Task);
        fault.SetException(new InvalidOperationException("later"));
        await quiet.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        quiet.Track(canceled.Task);
        canceled.SetCanceled();
        await quiet.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(quiet.IsEmpty);
    }

    [TestMethod]
    public async Task TrackValueTaskAndConsumeDoNotBoxTheWait()
    {
        var work = new Http2PendingWork(NullLogger.Instance);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Track(WaitThenThrow(release));
        release.SetResult();
        await work.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(work.IsEmpty);

        var ok = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Track(Wait(ok));
        ok.SetResult();
        await work.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Consume(default(ValueTask));
        Assert.IsTrue(work.IsEmpty);
        work.Enter();
        work.Consume(SignalAfter(consumed, finished));
        Assert.IsFalse(work.IsEmpty);
        consumed.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task drain = work.DrainAsync();
        work.Exit();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task ManyTrackedTasksReuseTheContinuationSlot()
    {
        var work = new Http2PendingWork();
        var gates = new TaskCompletionSource[129];
        for (int i = 0; i < gates.Length; i++)
        {
            gates[i] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            work.Track(gates[i].Task);
        }

        Assert.IsFalse(work.IsEmpty);
        foreach (TaskCompletionSource gate in gates)
            gate.SetResult();
        await work.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Track(again.Task);
        again.SetResult();
        await work.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(work.IsEmpty);
    }

    [TestMethod]
    public void CompletedAwaitersAndABusyDrainDoNotHang()
    {
        var work = new Http2PendingWork();
        work.Enter();
        MethodInfo signal = typeof(Http2PendingWork).GetMethod("SignalDrain", BindingFlags.Instance | BindingFlags.NonPublic)!;
        signal.Invoke(work, null);
        Assert.IsFalse(work.IsEmpty);
        work.Exit();
        Assert.IsTrue(work.IsEmpty);

        Type completion = typeof(Http2PendingWork).GetNestedType("Completion", BindingFlags.NonPublic)!;
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        MethodInfo rent = completion.GetMethod("Rent", BindingFlags.Static | BindingFlags.NonPublic)!;
        object taskSlot = rent.Invoke(null, null)!;
        work.Enter();
        taskSlot.GetType().GetMethod("ArmTask", members)!.Invoke(taskSlot, new object[] { work, Task.CompletedTask });
        Assert.IsTrue(work.IsEmpty);

        object valueSlot = rent.Invoke(null, null)!;
        work.Enter();
        valueSlot.GetType().GetMethod("ArmValue", members)!.Invoke(valueSlot, new object[] { work, default(ValueTask), true });
        Assert.IsTrue(work.IsEmpty);

        object faulted = rent.Invoke(null, null)!;
        work.Enter();
        faulted.GetType().GetMethod("ArmTask", members)!.Invoke(faulted, new object[] { work, Task.FromException(new InvalidOperationException("armed")) });
        Assert.IsTrue(work.IsEmpty);
    }

    private static async ValueTask WaitThenThrow(TaskCompletionSource release)
    {
        await release.Task;
        throw new InvalidOperationException("value");
    }

    private static async ValueTask Wait(TaskCompletionSource release) => await release.Task;

    private static async ValueTask SignalAfter(TaskCompletionSource release, TaskCompletionSource finished)
    {
        try
        {
            await release.Task;
        }
        finally
        {
            finished.TrySetResult();
        }
    }
}
