using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;

namespace Titanium.Web.Proxy.Network.Tcp;

internal sealed class ConnectHandshakeBudget : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private long _deadline;
    private long _callbackStarted;
    private int _callbackDepth;
    private bool _expired;
    private bool _disposed;

    internal ConnectHandshakeBudget(CancellationToken cancellationToken, TimeSpan configuredTimeout)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _deadline = Stopwatch.GetTimestamp() + ToStopwatchTicks(configuredTimeout);
        var dueTime = configuredTimeout <= TimeSpan.Zero ? TimeSpan.Zero : configuredTimeout;
        _timer = new Timer(static state => ((ConnectHandshakeBudget)state!).OnTimer(), this,
            dueTime, Timeout.InfiniteTimeSpan);
    }

    internal CancellationToken Token => _cts.Token;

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
        lock (_gate)
        {
            if (_callbackDepth == 0) return;
            if (--_callbackDepth != 0) return;
            if (_disposed || _expired) return;

            var now = Stopwatch.GetTimestamp();
            _deadline += now - _callbackStarted;
            _timer.Change(Stopwatch.GetElapsedTime(now, _deadline), Timeout.InfiniteTimeSpan);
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

    internal static (TimeSpan Configured, string Display) ResolveTimeout(ProxyServer proxyServer,
        SessionEventArgsBase? sessionArgs)
    {
        var connectTimeoutMs = (int)(sessionArgs?.ConnectTimeout?.TotalMilliseconds
            ?? proxyServer.ConnectTimeOutSeconds * 1000.0);
        var effectiveTimeoutSecs = sessionArgs?.ConnectTimeout.HasValue == true
            ? $"{sessionArgs.ConnectTimeout.Value.TotalSeconds:0.#}s"
            : $"{proxyServer.ConnectTimeOutSeconds}s";
        return (TimeSpan.FromMilliseconds(connectTimeoutMs), effectiveTimeoutSecs);
    }

    internal static Task AwaitHandshakeAsync(Task task, ConnectHandshakeBudget budget, Action closeTransport,
        string hostname, int port, TimeSpan configuredTimeout, string effectiveTimeoutSecs)
        => AwaitHandshakeCoreAsync(task, budget, closeTransport, hostname, port, configuredTimeout,
            effectiveTimeoutSecs);

    internal static async Task<T> AwaitHandshakeAsync<T>(Task<T> task, ConnectHandshakeBudget budget,
        Action closeTransport, string hostname, int port, TimeSpan configuredTimeout, string effectiveTimeoutSecs)
    {
        await AwaitHandshakeCoreAsync(task, budget, closeTransport, hostname, port, configuredTimeout,
            effectiveTimeoutSecs).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }

    private static async Task AwaitHandshakeCoreAsync(Task task, ConnectHandshakeBudget budget,
        Action closeTransport, string hostname, int port, TimeSpan configuredTimeout, string effectiveTimeoutSecs)
    {
        try
        {
            await task.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception) when (budget.Expired)
        {
            try
            {
                closeTransport();
            }
            catch
            {
                // Best effort; the timeout exception below is the contract.
            }

            Observe(task);
            throw new ProxyTimeoutException(
                $"Timed out connecting to {hostname}:{port} after {effectiveTimeoutSecs}.",
                ProxyTimeoutKind.Connect)
            {
                ConfiguredTimeout = configuredTimeout,
                ObservedElapsed = configuredTimeout
            };
        }
        catch
        {
            Observe(task);
            throw;
        }
    }

    private static void Observe(Task task)
    {
        if (task.IsCompleted) return;
        _ = task.ContinueWith(static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static long ToStopwatchTicks(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) return 0;
        return (long)(timeout.TotalSeconds * Stopwatch.Frequency);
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
                _timer.Change(Stopwatch.GetElapsedTime(now, _deadline), Timeout.InfiniteTimeSpan);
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
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer.Dispose();
        _cts.Dispose();
    }
}
