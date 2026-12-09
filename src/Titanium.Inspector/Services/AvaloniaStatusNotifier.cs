using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Titanium.Inspector.Services;

/// <summary>Shows short in-window toasts via Avalonia <see cref="WindowNotificationManager"/>.</summary>
public sealed class AvaloniaStatusNotifier : IStatusNotifier
{
    private readonly Func<WindowNotificationManager?> _manager;

    public AvaloniaStatusNotifier(Func<WindowNotificationManager?> manager) =>
        _manager = manager;

    public void Show(string message, StatusSeverity severity)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var manager = _manager();
        if (manager is null || !CanShowWindowToast(manager))
        {
            return;
        }

        var type = severity switch
        {
            StatusSeverity.Success => NotificationType.Success,
            StatusSeverity.Warning => NotificationType.Warning,
            StatusSeverity.Error => NotificationType.Error,
            StatusSeverity.Busy => NotificationType.Information,
            _ => NotificationType.Information,
        };

        var title = severity switch
        {
            StatusSeverity.Success => "Done",
            StatusSeverity.Warning => "Notice",
            StatusSeverity.Error => "Error",
            _ => "Inspector",
        };

        // Errors/warnings stay long enough to read (SmartScreen, msiexec, update failures).
        // Avalonia's notification chrome still lets the user dismiss early.
        var duration = severity is StatusSeverity.Error or StatusSeverity.Warning
            ? TimeSpan.FromSeconds(15)
            : TimeSpan.FromSeconds(4);

        // Expiration of Zero skips Avalonia's one-shot timer. We close it ourselves so a
        // selection or hover can hold the card open long enough to copy the text.
        var notification = new Notification(title, message, type, TimeSpan.Zero);
        manager.Show(notification);
        HoldToastWhileSelectable(manager, notification, duration);
    }

    private static void HoldToastWhileSelectable(
        WindowNotificationManager manager,
        Notification notification,
        TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            NotificationCard? card;
            try
            {
                card = manager.GetVisualDescendants()
                    .OfType<NotificationCard>()
                    .FirstOrDefault(c => ReferenceEquals(c.Content, notification));
            }
            catch (Exception)
            {
                timer.Stop();
                return;
            }

            if (card is null)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    timer.Stop();
                    TryClose(manager, notification);
                }

                return;
            }

            if (card.IsClosing)
            {
                timer.Stop();
                return;
            }

            var now = DateTime.UtcNow;
            if (IsToastBeingCopied(card) && deadline < now.AddSeconds(2))
            {
                deadline = now.AddSeconds(2);
            }

            if (now >= deadline)
            {
                timer.Stop();
                TryClose(manager, notification);
            }
        };
        timer.Start();
    }

    private static bool IsToastBeingCopied(NotificationCard card)
    {
        if (card.IsPointerOver)
        {
            return true;
        }

        foreach (var text in card.GetVisualDescendants().OfType<SelectableTextBlock>())
        {
            if (text.SelectionStart != text.SelectionEnd || text.IsFocused)
            {
                return true;
            }
        }

        return false;
    }

    private static void TryClose(WindowNotificationManager manager, Notification notification)
    {
        try
        {
            manager.Close(notification);
        }
        catch (Exception)
        {
            // The window may already be gone.
        }
    }

    /// <summary>
    /// <see cref="WindowNotificationManager.Show"/> is async void: it posts the card, then
    /// closes it after <c>Task.Delay</c>. Headless drains that post in
    /// <c>ResetForUnitTests</c> before the animation clock exists, and the delay
    /// continuation runs after the dispatch clears the sync context, so <c>Close</c>
    /// hits the thread pool and crashes the test host. The status bar still updates.
    /// </summary>
    private static bool CanShowWindowToast(WindowNotificationManager manager)
    {
        var top = TopLevel.GetTopLevel(manager);
        var platform = (top as Window)?.PlatformImpl ?? top?.PlatformImpl;
        var name = platform?.GetType().FullName;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return !name.Contains("Avalonia.Headless", StringComparison.Ordinal);
    }
}
