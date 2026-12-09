using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>Status bar and toast text can be selected, which is what copy uses on every OS.</summary>
[TestClass]
public class StatusTextCopyTests
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());

    [TestMethod]
    public async Task StatusBarAndToastText_CanBeSelected()
    {
        using var session = HeadlessSession.Start(typeof(StatusTextCopyTests));
        await session.Dispatch(() =>
        {
            var window = new MainWindow();
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var status = window.FindControl<SelectableTextBlock>("StatusTextBlock");
                Assert.IsNotNull(status, "status bar text must be a selectable block");
                Assert.IsNotNull(status.ContextFlyout, "status text should offer the usual copy menu");

                status.Text = "proxy failed: port 8080";
                status.SelectAll();
                Assert.AreEqual("proxy failed: port 8080", status.SelectedText);

                Assert.IsTrue(
                    Application.Current!.TryGetResource("SelectableToastTheme", window.ActualThemeVariant, out var resource),
                    "toast theme is missing");
                var manager = new WindowNotificationManager(window)
                {
                    Position = NotificationPosition.BottomRight,
                    Theme = resource as ControlTheme,
                };
                window.UpdateLayout();
                manager.ApplyTemplate();

                var notification = new Notification(
                    "Error",
                    "msiexec failed 1603",
                    NotificationType.Error,
                    TimeSpan.Zero);
                manager.Show(notification);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var blocks = manager.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
                var body = blocks.FirstOrDefault(block => block.Text == "msiexec failed 1603");
                Assert.IsNotNull(
                    body,
                    "toast body must be selectable text. Saw: "
                    + string.Join(", ", blocks.Select(block => block.Text)));
                body.SelectAll();
                Assert.AreEqual("msiexec failed 1603", body.SelectedText);
                Assert.IsNotNull(body.ContextFlyout);

                manager.Close(notification);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
