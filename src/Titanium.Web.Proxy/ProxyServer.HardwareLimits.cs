using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy;

/// <summary>Raised by <see cref="ProxyServer.HardwareLimitsChanged" /> when a re-probe observes new CPU or memory limits.</summary>
public sealed class HardwareLimitsChangedEventArgs : EventArgs
{
    /// <summary>Creates the event payload for a hardware-limit change.</summary>
    public HardwareLimitsChangedEventArgs(EffectiveHardwareLimits previous, EffectiveHardwareLimits current)
    {
        Previous = previous;
        Current = current;
    }

    /// <summary>Limits recorded before the change.</summary>
    public EffectiveHardwareLimits Previous { get; }

    /// <summary>Newly probed effective limits.</summary>
    public EffectiveHardwareLimits Current { get; }
}

public partial class ProxyServer
{
    private readonly System.Threading.Lock _hardwareLimitsGate = new();
    private EffectiveHardwareLimits _currentHardwareLimits;
    private bool _hardwareLimitsProbed;
    private TimeSpan _hardwareLimitsRefreshInterval = DefaultHardwareLimitsRefreshInterval;
    private CancellationTokenSource? _hardwareLimitsWatchCts;
    private Task? _hardwareLimitsWatchLoop;

    private static readonly TimeSpan DefaultHardwareLimitsRefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How often the running proxy re-probes effective CPU and memory limits (Linux cgroup v2 quota, cpuset and
    ///     memory limits bound by the runtime). Defaults to 30 seconds. <see cref="TimeSpan.Zero" /> or
    ///     <see cref="Timeout.InfiniteTimeSpan" /> disables the background watcher; <see cref="RefreshHardwareLimits" />
    ///     still works on demand.
    /// </summary>
    public TimeSpan HardwareLimitsRefreshInterval
    {
        get => _hardwareLimitsRefreshInterval;
        set
        {
            if (value < TimeSpan.Zero && value != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _hardwareLimitsRefreshInterval = value;
        }
    }

    /// <summary>The last probed effective hardware limits. Probes once on first read, without raising an event.</summary>
    public EffectiveHardwareLimits CurrentHardwareLimits
    {
        get
        {
            lock (_hardwareLimitsGate)
            {
                if (_hardwareLimitsProbed)
                {
                    return _currentHardwareLimits;
                }
            }

            ProbeAndRecordHardwareLimits(raiseOnChange: false, out _);
            lock (_hardwareLimitsGate)
            {
                return _currentHardwareLimits;
            }
        }
    }

    /// <summary>
    ///     Raised when a re-probe observes a different <see cref="EffectiveHardwareLimits.EffectiveCpuCount" /> or
    ///     <see cref="EffectiveHardwareLimits.EffectiveMemoryBytes" />. Runs on the watcher or caller thread.
    /// </summary>
    public event EventHandler<HardwareLimitsChangedEventArgs>? HardwareLimitsChanged;

    /// <summary>Probe delegate used by <see cref="RefreshHardwareLimits" />; replaceable in tests or custom hosts.</summary>
    public Func<EffectiveHardwareLimits> HardwareLimitsProbe
    {
        get => _hardwareLimitsProbe;
        set => _hardwareLimitsProbe = value ?? throw new ArgumentNullException(nameof(value));
    }

    private Func<EffectiveHardwareLimits> _hardwareLimitsProbe = EffectiveHardwareLimits.Probe;

    /// <summary>
    ///     Re-probes effective hardware limits outside any hot-path lock, records the snapshot, and raises
    ///     <see cref="HardwareLimitsChanged" /> when the effective CPU count or memory ceiling changed. Returns true when
    ///     the recorded snapshot changed.
    /// </summary>
    public bool RefreshHardwareLimits()
    {
        ProbeAndRecordHardwareLimits(raiseOnChange: true, out var changed);
        return changed;
    }

    private EffectiveHardwareLimits ProbeAndRecordHardwareLimits(bool raiseOnChange, out bool changed)
    {
        changed = false;
        EffectiveHardwareLimits probed;
        try
        {
            probed = HardwareLimitsProbe();
        }
        catch (Exception)
        {
            lock (_hardwareLimitsGate)
            {
                return _hardwareLimitsProbed ? _currentHardwareLimits : default;
            }
        }

        EffectiveHardwareLimits previous;
        lock (_hardwareLimitsGate)
        {
            previous = _currentHardwareLimits;
            if (!_hardwareLimitsProbed)
            {
                _currentHardwareLimits = probed;
                _hardwareLimitsProbed = true;
                return probed;
            }

            changed = previous.EffectiveCpuCount != probed.EffectiveCpuCount
                      || previous.EffectiveMemoryBytes != probed.EffectiveMemoryBytes;
            if (changed)
            {
                _currentHardwareLimits = probed;
            }
        }

        if (changed && raiseOnChange)
        {
            RaiseHardwareLimitsChanged(previous, probed);
        }

        return probed;
    }

    private void RaiseHardwareLimitsChanged(EffectiveHardwareLimits previous, EffectiveHardwareLimits current)
    {
        var handler = HardwareLimitsChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(this, new HardwareLimitsChangedEventArgs(previous, current));
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "HardwareLimitsChanged handler failed");
        }
    }

    private void StartHardwareLimitsWatcher()
    {
        var interval = _hardwareLimitsRefreshInterval;
        if (interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        lock (_hardwareLimitsGate)
        {
            if (_hardwareLimitsWatchLoop is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _hardwareLimitsWatchCts = cts;
            _hardwareLimitsWatchLoop = Task.Run(
                () => RunHardwareLimitsWatcherAsync(interval, cts), CancellationToken.None);
        }
    }

    private async Task RunHardwareLimitsWatcherAsync(TimeSpan interval, CancellationTokenSource cts)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
            {
                RefreshHardwareLimits();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by Stop() or Dispose().
        }
        catch (ObjectDisposedException)
        {
            // Timer or token source disposed during shutdown.
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Hardware-limit watcher stopped");
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void StopHardwareLimitsWatcher()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_hardwareLimitsGate)
        {
            cts = _hardwareLimitsWatchCts;
            loop = _hardwareLimitsWatchLoop;
            _hardwareLimitsWatchCts = null;
            _hardwareLimitsWatchLoop = null;
        }

        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            if (loop is not null && Task.CurrentId != loop.Id)
            {
                loop.Wait(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or AggregateException)
        {
            // Shutdown wins over a racing watcher tick.
        }
    }
}
