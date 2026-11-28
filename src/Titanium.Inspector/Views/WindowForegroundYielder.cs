using Avalonia.Controls;
using Avalonia.Threading;

namespace Titanium.Inspector.Views;

/// <summary>
/// Steps the window that asked for a folder out of the way so the opened file manager is visible.
/// </summary>
/// <remarks>
/// <para>
/// <c>explorer.exe</c>, <c>open</c> and <c>xdg-open</c> take no owner window, so the folder they
/// open is an independent toplevel. The requesting window keeps the active slot — more so when the
/// button lives in a dialog — and with Always on top it holds the top layer outright. Either way the
/// folder appears behind it and the click looks like it did nothing.
/// </para>
/// <para>
/// Raising the file manager from here is not portable: Wayland forbids one application activating
/// another's surface, macOS gates it behind accessibility consent, and Windows gives focus to
/// whatever the shell started. What every platform does honour is us dropping our own claim on the
/// foreground, so the new window is the one the user sees.
/// </para>
/// <para>
/// Always-on-top is lifted for a moment and then restored: the user's setting is preserved, it just
/// must not cover the folder they asked for.
/// </para>
/// </remarks>
internal static class WindowForegroundYielder
{
    /// <summary>How long to stay out of the way before restoring Always on top.</summary>
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>Test seam: observes that a yield ran, with the window it acted on.</summary>
    internal static Action<Window?>? YieldedForTests { get; set; }

    /// <summary>
    /// Schedules the yield on the UI thread. Safe to call from the background thread that awaits a
    /// launcher; does nothing if the window has already closed.
    /// </summary>
    public static void YieldToOpenedWindowSoon(Window? requestingWindow)
    {
        if (requestingWindow is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                YieldedForTests?.Invoke(requestingWindow);
                Apply(requestingWindow);
            }
            catch
            {
                // Cosmetic: a failure here must not turn a successful open into an error.
            }
        });
    }

    private static void Apply(Window window)
    {
        var wasTopmost = window.Topmost;

        // Drop our claim on the top spot so the folder is not behind us.
        if (wasTopmost)
        {
            window.Topmost = false;
        }

        // A dialog hands focus back to its owner; a plain window has nothing to hand back to, and
        // deactivating it would leave the app with no focused window.
        if (window.Owner is { } owner)
        {
            window.Activate();
            owner.Activate();
        }

        if (wasTopmost)
        {
            DispatcherTimer.RunOnce(
                () =>
                {
                    try
                    {
                        window.Topmost = true;
                    }
                    catch
                    {
                        // A closed window cannot be restored; nothing to do.
                    }
                },
                RestoreDelay);
        }
    }
}
