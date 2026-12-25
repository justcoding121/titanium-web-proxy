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

    internal PeerStreamWait()
    {
        _core.RunContinuationsAsynchronously = true;
    }

    internal bool IsArmed => Volatile.Read(ref _armed) != 0;

    internal ValueTask<ulong> Arm()
    {
        _core.Reset();
        _core.RunContinuationsAsynchronously = true;
        Volatile.Write(ref _armed, 1);
        return new ValueTask<ulong>(this, _core.Version);
    }

    internal bool TryComplete(ulong id, bool resumeInline = true)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0)
            return false;

        // The caller has already dropped the connection lock. Inline resume keeps a steady request
        // off the thread pool. The listener thread, the one-thread loop until step 3, and cancel or
        // failure keep the async path.
        _core.RunContinuationsAsynchronously = !resumeInline || H3OneThreadGate.OnLoop;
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
