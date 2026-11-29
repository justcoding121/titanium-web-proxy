using Avalonia.Controls;
using Avalonia.Threading;

namespace Titanium.Inspector.Views;

/// <summary>
/// Remembers the Always-on-top intent per window and re-applies it only when the user comes back.
/// </summary>
/// <remarks>
/// <para>
/// On macOS "topmost" is <c>NSFloatingWindowLevel</c>, which floats above <em>every</em> application.
/// So a topmost Inspector covered the Finder window that "Open cache folder" / "Open logs folder" had
/// just opened. The window that asks for a folder therefore yields (<see cref="Yield"/>) and the
/// intent is restored here the next time Inspector is activated. A timer must not put Inspector
/// back on top while another app has the focus. If nothing takes focus within
/// <see cref="FocusLostRestoreDelay"/>, the folder never opened in front, so the float comes back.
/// </para>
/// <para>
/// This also covers plain app switching: click Finder, Inspector stops floating, click back and the
/// user's choice returns. Dialogs stay above the main window either way, because
/// <see cref="DialogTopmostSync"/> gives them the same level as their owner.
/// </para>
/// </remarks>
internal static class TopmostActivationGuard
{
    private static readonly List<Guard> Guards = new();

    private static int _yieldGeneration;

    private static bool _focusMovedSinceYield;

    private static DispatcherTimer? _focusTimer;

    /// <summary>
    /// How long to wait for another window to take focus after a yield. Past this, the folder
    /// did not come forward, so Always on top is restored.
    /// </summary>
    internal static TimeSpan FocusLostRestoreDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Test seam: captures the restore callback instead of waiting on the clock.</summary>
    internal static Action<Action>? ScheduleFocusTimeoutForTests { get; set; }

    /// <summary>Keeps <paramref name="window"/>'s Always-on-top intent and restores it on activation.</summary>
    public static void Attach(Window window)
    {
        var guard = new Guard(window) { Requested = window.Topmost };

        window.PropertyChanged += (_, e) =>
        {
            // The yield/restore writes below also raise the change; only a real edit updates intent.
            if (!guard.Applying && e.Property == Window.TopmostProperty)
            {
                guard.Requested = window.Topmost;
            }
        };

        // Deactivation does not drop the float: opening a dialog deactivates the main window while
        // the user is still working in Inspector. It does mean focus moved, so the "folder never
        // took focus" restore must not fire and cover that other window.
        window.Deactivated += (_, _) => NoteFocusMoved();
        // Activation restores every window: focus usually lands on one of them (often the dialog),
        // and the main window behind it must come back up too.
        window.Activated += (_, _) =>
        {
            NoteFocusMoved();
            RestoreAll();
        };
        window.Closed += (_, _) =>
        {
            Guards.Remove(guard);
            if (Guards.Count == 0)
            {
                CancelFocusTimeout();
            }
        };

        Guards.Add(guard);

        // Apply once shown: writing Topmost in the constructor runs before the platform window exists.
        if (window.IsVisible)
        {
            guard.Apply(guard.Requested);
        }
        else
        {
            window.Opened += (_, _) => guard.Apply(guard.Requested);
        }
    }

    /// <summary>
    /// Re-applies each window's remembered choice. Called when any Inspector window is activated, so the
    /// whole app comes back up together rather than just the one that took focus.
    /// </summary>
    private static void RestoreAll()
    {
        foreach (var guard in Guards.ToArray())
        {
            guard.Apply(guard.Requested);
        }
    }

    /// <summary>
    /// Drops the float on <paramref name="window"/> so another app's window (the folder that was just
    /// opened) is visible, while remembering that the user still wants Always on top.
    /// </summary>
    public static void Yield(Window window)
    {
        var guard = Guards.Find(g => ReferenceEquals(g.Window, window));
        if (guard is null)
        {
            // Not tracked (e.g. a window shown outside the guard): still step out of the way.
            ApplyDirect(window, topmost: false);
            return;
        }

        guard.Requested = guard.Requested || window.Topmost;
        guard.Apply(topmost: false);
        ArmFocusTimeout();
    }

    /// <summary>
    /// Drops the float on every Inspector window so another app's window (the folder that was just
    /// opened) is visible. Each window remembers that the user still wants Always on top.
    /// </summary>
    public static void YieldAll()
    {
        foreach (var guard in Guards.ToArray())
        {
            try
            {
                guard.Requested = guard.Requested || guard.Window.Topmost;
                guard.Apply(topmost: false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The window is gone; stop tracking it.
                Guards.Remove(guard);
            }
        }

        ArmFocusTimeout();
    }

    /// <summary>
    /// Records the user's new choice. Assigning <c>Topmost = false</c> to a window that is already false
    /// raises no property change, so callers that own the setting (the Always-on-top toggle) say so here.
    /// </summary>
    public static void SetRequested(Window window, bool topmost)
    {
        if (Guards.Find(g => ReferenceEquals(g.Window, window)) is { } guard)
        {
            guard.Requested = topmost;
        }

        window.Topmost = topmost;
    }

    /// <summary>Test seam: observes the intent tracked for <paramref name="window"/>.</summary>
    internal static bool RequestedForTests(Window window)
    {
        var guard = Guards.Find(g => ReferenceEquals(g.Window, window));
        return guard is null ? window.Topmost : guard.Requested;
    }

    /// <summary>Test seam: headless windows never raise the platform activation callback.</summary>
    internal static void ActivateForTests(Window window)
    {
        _ = window;
        // Any window activating restores the whole app, matching the real handler.
        NoteFocusMoved();
        RestoreAll();
    }

    /// <summary>Test seam: another window took focus, so the delayed restore must not run.</summary>
    internal static void DeactivateForTests() => NoteFocusMoved();

    private static void NoteFocusMoved() => _focusMovedSinceYield = true;

    private static void CancelFocusTimeout()
    {
        _yieldGeneration++;
        _focusTimer?.Stop();
        _focusTimer = null;
    }

    /// <summary>
    /// Restores the float only when no Inspector window is activated or deactivated before the
    /// delay. A deactivation means something else has the focus; restoring then would cover it.
    /// The tick runs on the UI thread. A thread-pool timer would write <c>Topmost</c> off-thread.
    /// </summary>
    private static void ArmFocusTimeout()
    {
        _focusMovedSinceYield = false;
        var generation = ++_yieldGeneration;
        _focusTimer?.Stop();
        _focusTimer = null;

        void Fire()
        {
            if (generation != _yieldGeneration || _focusMovedSinceYield)
            {
                return;
            }

            RestoreAll();
        }

        if (ScheduleFocusTimeoutForTests is { } schedule)
        {
            schedule(Fire);
            return;
        }

        var timer = new DispatcherTimer { Interval = FocusLostRestoreDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(_focusTimer, timer))
            {
                return;
            }

            _focusTimer = null;
            Fire();
        };
        _focusTimer = timer;
        timer.Start();
    }

    private static void ApplyDirect(Window window, bool topmost)
    {
        try
        {
            window.Topmost = topmost;
        }
        catch (InvalidOperationException)
        {
            // The platform window is already gone.
        }
    }

    private sealed class Guard(Window window)
    {
        public Window Window { get; } = window;

        public bool Requested { get; set; }

        public bool Applying { get; set; }

        public void Apply(bool topmost)
        {
            if (Window.Topmost == topmost)
            {
                return;
            }

            Applying = true;
            try
            {
                Window.Topmost = topmost;
            }
            catch (InvalidOperationException)
            {
                // The platform window is already gone (closing while yielding).
            }
            finally
            {
                Applying = false;
            }
        }
    }
}
