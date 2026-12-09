using System.Runtime.CompilerServices;
using Avalonia.Controls;

namespace Titanium.Inspector.Views;

/// <summary>
/// Keeps an owned dialog above its owner when the owner is topmost.
/// </summary>
/// <remarks>
/// Avalonia 11.2.x macOS only moves the window it was told about: <c>SetTopmost</c> calls
/// <c>[NSWindow setLevel: NSFloatingWindowLevel]</c> on that one NSWindow. A modal shown with
/// <see cref="Window.ShowDialog{TResult}"/> is an owned child but keeps <c>NSNormalWindowLevel</c>,
/// so with Always on top the main window floats over every dialog (macOS only — Win32 owned
/// windows and X11 <c>_NET_WM_STATE_ABOVE</c> transients already sort above their owner).
/// Avalonia 12.1+ fixed this by propagating the parent level to children; until then, mirror it.
/// </remarks>
internal static class DialogTopmostSync
{
    /// <summary>Dialogs this helper raised, so a later toggle can lower only those.</summary>
    private static readonly ConditionalWeakTable<Window, object> Raised = new();

    private static readonly object RaisedMarker = new();

    /// <summary>
    /// Raises <paramref name="dialog"/> to its owner's level when that owner chain is topmost.
    /// Attach from the dialog constructor; the owner is only assigned by the time it opens.
    /// </summary>
    public static void Attach(Window dialog)
    {
        dialog.Opened += (_, _) =>
        {
            if (dialog.Topmost)
            {
                return;
            }

            if (HasTopmostOwner(dialog))
            {
                Raise(dialog);
            }
        };
        dialog.Closed += (_, _) => Raised.Remove(dialog);
    }

    /// <summary>
    /// Applies a live Always-on-top change to dialogs already open over <paramref name="owner"/>.
    /// Raises when the owner is topmost; lowers only dialogs this helper raised earlier.
    /// </summary>
    public static void SyncOwnedWindows(Window owner)
    {
        foreach (var child in owner.OwnedWindows)
        {
            if (owner.Topmost)
            {
                if (child.Topmost)
                {
                    continue;
                }

                Raise(child);
            }
            else if (Raised.TryGetValue(child, out _))
            {
                child.Topmost = false;
            }
        }
    }

    private static bool HasTopmostOwner(Window dialog)
    {
        for (var owner = dialog.Owner; owner is not null; owner = owner.Owner)
        {
            if (owner.Topmost)
            {
                return true;
            }
        }

        return false;
    }

    private static void Raise(Window dialog)
    {
        Raised.AddOrUpdate(dialog, RaisedMarker);
        dialog.Topmost = true;
    }
}
