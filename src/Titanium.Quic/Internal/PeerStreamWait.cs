using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic;

/// <summary>
///     One reusable accept wait. Success resumes on the thread that completed the wait, after the
///     connection lock is released. Cancel and failure stay asynchronous. A stale version token
///     cannot observe a later wait: reset advances the token, and GetResult rejects a token that
///     is no longer current.
/// </summary>
internal sealed class PeerStreamWait : IValueTaskSource<ulong>
{
    private ManualResetValueTaskSourceCore<ulong> _core;

    private int _armed;

    private bool _resumeInline = true;

    internal PeerStreamWait()
    {
        _core.RunContinuationsAsynchronously = true;
    }

    internal bool IsArmed => Volatile.Read(ref _armed) != 0;

    internal ValueTask<ulong> Arm(bool resumeInline = true)
    {
        _core.Reset();
        _resumeInline = resumeInline;
        _core.RunContinuationsAsynchronously = !resumeInline;
        Volatile.Write(ref _armed, 1);
        return new ValueTask<ulong>(this, _core.Version);
    }

    internal bool TryComplete(ulong id, bool? resumeInline = null)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0)
            return false;

        // The caller has already dropped the connection lock. Inline resume keeps a steady request
        // off the thread pool, including the one-thread loop now that HTTP runs there. The listener
        // thread and cancel or failure keep the async path. A waiter on the loop opts in only when
        // its continuation is product code; a user callback must not run on the loop thread.
        _core.RunContinuationsAsynchronously = !(resumeInline ?? _resumeInline);
        _core.SetResult(id);
        return true;
    }

    internal bool TryCancel(CancellationToken token)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0)
            return false;

        _core.RunContinuationsAsynchronously = true;
        _core.SetException(new OperationCanceledException(token));
        return true;
    }

    internal bool TryFail(Exception error)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0)
            return false;

        _core.RunContinuationsAsynchronously = true;
        _core.SetException(error);
        return true;
    }

    public ulong GetResult(short token) => _core.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
