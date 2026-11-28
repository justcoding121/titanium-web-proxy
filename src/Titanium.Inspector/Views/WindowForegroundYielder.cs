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
/// Always-on-top is lifted and then restored, never after a fixed delay: this window is the one that
/// asked for the folder, so raising it again on a timer put Inspector back over the folder the user
/// wanted to see. <see cref="TopmostActivationGuard"/> tracks the same intent and restores it when the
/// user returns to Inspector, which is the only moment the float is wanted again.
/// </para>
/// </remarks>
internal static class WindowForegroundYielder
{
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
        // Step the whole app out of the way, not just the clicked window: the main window is also
        // floating, and handing focus back to it here would put Inspector over the folder again.
        TopmostActivationGuard.YieldAll();
    }
}
