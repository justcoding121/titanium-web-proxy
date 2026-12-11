using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Tls;

/// <summary>
/// One in-flight operation. The uncontended path is two interlocked updates and allocates nothing.
/// A semaphore is created only when a second caller arrives while the gate is held.
/// </summary>
internal sealed class SingleFlightGate
{
    private int _state;
    private SemaphoreSlim? _slow;

    internal bool TryEnter() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

    internal void Enter()
    {
        if (TryEnter())
        {
            return;
        }

        EnterSlow(CancellationToken.None);
    }

    internal ValueTask EnterAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        if (TryEnter())
        {
            return default;
        }

        return EnterSlowAsync(cancellationToken);
    }

    internal void Exit()
    {
        int after = Interlocked.Decrement(ref _state);
        if (after == 0)
        {
            return;
        }

        Slow().Release();
    }

    private void EnterSlow(CancellationToken cancellationToken)
    {
        SemaphoreSlim slow = Slow();
        if (Interlocked.Increment(ref _state) == 1)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Exit();
                throw new OperationCanceledException(cancellationToken);
            }

            return;
        }

        try
        {
            slow.Wait(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Withdraw(slow);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask EnterSlowAsync(CancellationToken cancellationToken)
    {
        SemaphoreSlim slow = Slow();
        if (Interlocked.Increment(ref _state) == 1)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Exit();
                throw new OperationCanceledException(cancellationToken);
            }

            return;
        }

        try
        {
            await slow.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Withdraw(slow);
            throw;
        }
    }

    private SemaphoreSlim Slow()
    {
        SemaphoreSlim? slow = Volatile.Read(ref _slow);
        if (slow is not null)
        {
            return slow;
        }

        var created = new SemaphoreSlim(0);
        SemaphoreSlim? raced = Interlocked.CompareExchange(ref _slow, created, null);
        if (raced is not null)
        {
            created.Dispose();
            return raced;
        }

        return created;
    }

    /// <summary>
    /// Drops a waiter that incremented <see cref="_state"/> and then left without acquiring.
    /// When this decrement lands on zero, the owner already counted us and published a release.
    /// That permit is consumed here so a later caller cannot take the gate twice.
    /// </summary>
    private void Withdraw(SemaphoreSlim slow)
    {
        if (Interlocked.Decrement(ref _state) != 0)
        {
            return;
        }

        if (!slow.Wait(0))
        {
            slow.Wait();
        }
    }
}
