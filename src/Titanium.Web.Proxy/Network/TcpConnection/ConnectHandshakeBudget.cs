using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;

namespace Titanium.Web.Proxy.Network.Tcp;

internal sealed class ConnectHandshakeBudget : IDisposable
{
    // System.Threading.Timer rejects due times above uint.MaxValue - 1 ms (~49.7 days).
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly CancellationTokenSource _cts;
    private readonly Timer? _timer;
    private readonly Lock _gate = new();
    private long _deadline;
    private long _callbackStarted;
    private int _callbackDepth;
    private bool _expired;
    private bool _disposed;

    internal ConnectHandshakeBudget(CancellationToken cancellationToken, TimeSpan? configuredTimeout)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (configuredTimeout is { } timeout && timeout > TimeSpan.Zero)
        {
            var now = Stopwatch.GetTimestamp();
            var delta = ToStopwatchTicks(timeout);
            _deadline = delta >= long.MaxValue - now ? long.MaxValue : now + delta;
            _timer = new Timer(static state => ((ConnectHandshakeBudget)state!).OnTimer(), this,
                ClampTimerDue(timeout), Timeout.InfiniteTimeSpan);
        }
    }

    internal CancellationToken Token => _cts.Token;

    internal Func<Task, CancellationToken, Task>? WaitOverride { get; set; }

    internal void Expire()
    {
        var cancel = false;
        lock (_gate)
        {
            if (_disposed || _expired) return;
            _expired = true;
            cancel = true;
        }

        if (cancel) CancelSafely();
    }

    internal bool Expired
    {
        get
        {
            lock (_gate)
            {
                return _expired;
            }
        }
    }

    internal void BeginCallback()
    {
        if (_timer is null) return;
        lock (_gate)
        {
            if (_disposed || _expired) return;
            if (_callbackDepth++ == 0)
            {
                _callbackStarted = Stopwatch.GetTimestamp();
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    internal void EndCallback()
    {
        if (_timer is null) return;
        lock (_gate)
        {
            if (_callbackDepth == 0) return;
            if (--_callbackDepth != 0) return;
            if (_disposed || _expired) return;

            var now = Stopwatch.GetTimestamp();
            _deadline += now - _callbackStarted;
            var remaining = Stopwatch.GetElapsedTime(now, _deadline);
            _timer.Change(ClampTimerDue(remaining), Timeout.InfiniteTimeSpan);
        }
    }

    internal T RunCallback<T>(Func<T> callback)
    {
        BeginCallback();
        try
        {
            return callback();
        }
        finally
        {
            EndCallback();
        }
    }

    /// <summary>
    ///     Converts <see cref="SessionEventArgsBase.ConnectTimeout" /> (or the server default) into the
    ///     effective connect limit. Zero and negative values disable the limit; a positive value is kept
    ///     as a <see cref="TimeSpan" /> so very long limits never overflow milliseconds arithmetic.
    /// </summary>
    internal static (TimeSpan? Configured, string Display) ResolveTimeout(ProxyServer proxyServer,
        SessionEventArgsBase? sessionArgs)
    {
        TimeSpan? configured;
        TimeSpan raw;
        if (sessionArgs?.ConnectTimeout is { } sessionTimeout)
        {
            raw = sessionTimeout;
            configured = sessionTimeout > TimeSpan.Zero ? sessionTimeout : null;
        }
        else
        {
            var serverSeconds = proxyServer.ConnectTimeOutSeconds;
            raw = TimeSpan.FromSeconds(serverSeconds);
            configured = serverSeconds > 0 ? raw : null;
        }

        return (configured, FormatTimeout(raw));
    }

    internal static bool ShouldRetryConnectWithRequestLimit(ProxyServer proxyServer,
        SessionEventArgsBase? sessionArgs, ProxyTimeoutException timeoutException)
    {
        if (timeoutException.Kind != ProxyTimeoutKind.Connect) return false;
        if (timeoutException.ConfiguredTimeout is not { } used || used <= TimeSpan.Zero) return false;
        var requestLimit = ResolveTimeout(proxyServer, sessionArgs).Configured;
        return requestLimit is null || requestLimit > used;
    }

    internal static string FormatTimeout(TimeSpan? timeout)
    {
        if (timeout is not { } value || value <= TimeSpan.Zero) return "no limit";
        if (value.TotalSeconds >= 1)
            return $"{value.TotalSeconds:0.###}s";
        return $"{value.TotalMilliseconds:0.###}ms";
    }

    internal static Task AwaitHandshakeAsync(Task task, ConnectHandshakeBudget budget, Action closeTransport,
        string hostname, int port, TimeSpan? configuredTimeout, string effectiveTimeoutSecs)
        => AwaitHandshakeCoreAsync(task, budget, closeTransport, hostname, port, configuredTimeout,
            effectiveTimeoutSecs);

    internal static async Task<T> AwaitHandshakeAsync<T>(Task<T> task, ConnectHandshakeBudget budget,
        Action closeTransport, string hostname, int port, TimeSpan? configuredTimeout, string effectiveTimeoutSecs)
    {
        await AwaitHandshakeCoreAsync(task, budget, closeTransport, hostname, port, configuredTimeout,
            effectiveTimeoutSecs).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }

    private static async Task AwaitHandshakeCoreAsync(Task task, ConnectHandshakeBudget budget,
        Action closeTransport, string hostname, int port, TimeSpan? configuredTimeout, string effectiveTimeoutSecs)
    {
        try
        {
            await (budget.WaitOverride?.Invoke(task, budget.Token) ?? task.WaitAsync(budget.Token))
                .ConfigureAwait(false);
        }
        catch (Exception) when (budget.Expired)
        {
            if (task.IsCompletedSuccessfully) return;

            await LeaveCancelCall();
            try
            {
                closeTransport();
            }
            catch
            {
                // Best effort; the timeout exception below is the contract.
            }

            Observe(task);
            var timeout = configuredTimeout ?? TimeSpan.Zero;
            throw new ProxyTimeoutException(
                $"Timed out connecting to {hostname}:{port} after {effectiveTimeoutSecs}.",
                ProxyTimeoutKind.Connect)
            {
                ConfiguredTimeout = timeout,
                ObservedElapsed = timeout
            };
        }
        catch
        {
            // Client cancellation or a handshake failure: close the transport so the still-running
            // handshake task cannot keep a socket alive after this wait has returned.
            await LeaveCancelCall();
            try
            {
                closeTransport();
            }
            catch
            {
                // Best-effort transport cleanup; the handshake failure is rethrown below.
            }

            Observe(task);
            throw;
        }
    }

    /// <summary>
    ///     Moves to the thread pool. A cancelled wait resumes inside the <c>Cancel</c> call, before the later callbacks of the
    ///     same token. Closing a socket there waits for its pending read, which one of those callbacks has to end first, so the
    ///     caller of <c>Cancel</c> (a server stop, or the limit's timer) would never return.
    /// </summary>
    private static ConfiguredTaskAwaitable LeaveCancelCall() =>
        Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    private static void Observe(Task task)
    {
        // WaitAsync can lose a race with a handshake fault (cancellation wins) and
        // closeTransport can dispose SslStream while CompleteHandshake is still in
        // VerifyRemoteCertificate, faulting AuthenticateAsClientAsync with
        // ObjectDisposedException on SafeDeleteSslContext. Observe already-completed
        // faults as well as later ones so they never reach UnobservedTaskException.
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static long ToStopwatchTicks(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) return 0;
        var seconds = timeout.TotalSeconds;
        var maxSeconds = long.MaxValue / (double)Stopwatch.Frequency;
        if (seconds >= maxSeconds) return long.MaxValue / 2;
        return (long)(seconds * Stopwatch.Frequency);
    }

    private static TimeSpan ClampTimerDue(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return TimeSpan.Zero;
        return delay > MaxTimerDelay ? MaxTimerDelay : delay;
    }

    private void OnTimer()
    {
        var cancel = false;
        lock (_gate)
        {
            if (_disposed || _expired) return;
            if (_callbackDepth > 0) return;

            var now = Stopwatch.GetTimestamp();
            if (now >= _deadline)
            {
                _expired = true;
                cancel = true;
            }
            else
            {
                _timer!.Change(ClampTimerDue(Stopwatch.GetElapsedTime(now, _deadline)),
                    Timeout.InfiniteTimeSpan);
            }
        }

        if (cancel) CancelSafely();
    }

    private void CancelSafely()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The budget was already disposed; cancellation is no longer meaningful.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer?.Dispose();
        _cts.Dispose();
    }
}
