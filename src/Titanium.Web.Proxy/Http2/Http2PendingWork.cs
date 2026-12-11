using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Logging;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Tracks in-flight background work for an HTTP/2 connection with an atomic counter.
///     Completed work is observed without allocating a continuation task, and
///     <see cref="Enter"/> / <see cref="Exit"/> let a pooled <see cref="ValueTask"/> stay unboxed.
/// </summary>
internal sealed class Http2PendingWork
{
    private readonly ILogger? logger;
    private readonly Lock _gate = new();
    private int _pending;
    private TaskCompletionSource? _drain;

    public Http2PendingWork(ILogger? logger = null) => this.logger = logger;

    public bool IsEmpty => Volatile.Read(ref _pending) == 0;

    public void Enter() => Interlocked.Increment(ref _pending);

    public void Exit()
    {
        int left = Interlocked.Decrement(ref _pending);
        if (left < 0)
        {
            Interlocked.CompareExchange(ref _pending, 0, left);
            return;
        }

        if (left == 0)
            SignalDrain();
    }

    public void Track(Task task)
    {
        if (task.IsCompleted)
        {
            ObserveFault(task);
            return;
        }

        Enter();
        Completion.Rent().ArmTask(this, task);
    }

    public void Track(ValueTask task)
    {
        if (task.IsCompletedSuccessfully)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        Enter();
        Completion.Rent().ArmValue(this, task, exit: true);
    }

    /// <summary>
    ///     Awaits <paramref name="task"/> once so a pooling builder can return its box.
    ///     The caller pairs <see cref="Enter"/> with <see cref="Exit"/>.
    /// </summary>
    internal void Consume(ValueTask task)
    {
        if (task.IsCompletedSuccessfully)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        Completion.Rent().ArmValue(this, task, exit: false);
    }

    public Task WhenAllAsync() => DrainAsync();

    public Task DrainAsync()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _pending) == 0)
                return Task.CompletedTask;

            _drain ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drain.Task;
        }
    }

    private void SignalDrain()
    {
        TaskCompletionSource? drain;
        lock (_gate)
        {
            if (Volatile.Read(ref _pending) != 0)
                return;

            drain = _drain;
            _drain = null;
        }

        drain?.TrySetResult();
    }

    private void ObserveFault(Task task)
    {
        if (!task.IsFaulted || task.Exception == null)
            return;

        Report(task.Exception.GetBaseException());
    }

    private void Report(Exception exception) =>
        ProxyDiagnostics.ReportCaught(logger ?? ProxyDiagnostics.Logger,
            "HTTP/2 background work faulted", exception);

    private sealed class Completion
    {
        private const byte TaskKind = 1;
        private const byte ValueKind = 2;
        private const byte ValueExitKind = 3;

        private static readonly Completion?[] Pool = new Completion?[128];
        private static readonly Lock Gate = new();
        private static int pooled;

        private readonly Action _callback;
        private Http2PendingWork? _owner;
        private Task? _task;
        private TaskAwaiter _taskAwaiter;
        private ValueTaskAwaiter _valueAwaiter;
        private byte _kind;

        private Completion() => _callback = Complete;

        internal static Completion Rent()
        {
            lock (Gate)
            {
                if (pooled > 0)
                {
                    int index = --pooled;
                    Completion slot = Pool[index]!;
                    Pool[index] = null;
                    return slot;
                }
            }

            return new Completion();
        }

        internal void ArmTask(Http2PendingWork owner, Task task)
        {
            _owner = owner;
            _task = task;
            _kind = TaskKind;
            _taskAwaiter = task.GetAwaiter();
            if (_taskAwaiter.IsCompleted)
            {
                Complete();
                return;
            }

            _taskAwaiter.UnsafeOnCompleted(_callback);
        }

        internal void ArmValue(Http2PendingWork owner, ValueTask task, bool exit)
        {
            _owner = owner;
            _kind = exit ? ValueExitKind : ValueKind;
            _valueAwaiter = task.GetAwaiter();
            if (_valueAwaiter.IsCompleted)
            {
                Complete();
                return;
            }

            _valueAwaiter.UnsafeOnCompleted(_callback);
        }

        private void Complete()
        {
            Http2PendingWork owner = _owner!;
            Task? task = _task;
            byte kind = _kind;
            TaskAwaiter taskAwaiter = _taskAwaiter;
            ValueTaskAwaiter valueAwaiter = _valueAwaiter;
            _owner = null;
            _task = null;
            _kind = 0;
            _taskAwaiter = default;
            _valueAwaiter = default;

            Exception? valueFault = null;
            try
            {
                if (kind == TaskKind)
                    taskAwaiter.GetResult();
                else
                    valueAwaiter.GetResult();
            }
            catch (Exception ex)
            {
                valueFault = ex;
            }

            if (kind == TaskKind)
                owner.ObserveFault(task!);
            else if (valueFault != null)
                owner.Report(valueFault);

            if (kind is TaskKind or ValueExitKind)
                owner.Exit();

            lock (Gate)
            {
                if (pooled < Pool.Length)
                    Pool[pooled++] = this;
            }
        }
    }
}
