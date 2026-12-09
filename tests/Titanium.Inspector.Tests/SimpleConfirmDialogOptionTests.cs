using Avalonia;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// The uninstall confirmation is this dialog with one checkbox. The box used to stay hidden, and
/// docking it after the message gave it no width, so the purge choice never appeared.
/// </summary>
[TestClass]
public class SimpleConfirmDialogOptionTests
{
    [TestMethod]
    public async Task ConfigureOption_ShowsTheCheckboxWithARealWidth()
    {
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var dialog = new SimpleConfirmDialog { Width = 440 };
            dialog.MessageText.Text =
                "Removes the system proxy setting and the trusted root certificate. Settings and captured sessions are kept.";
            dialog.ConfigureOption("Also delete settings and captured sessions");
            dialog.UseContentHeight();
            dialog.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(dialog.OptionBox.IsVisible);
                Assert.AreNotEqual(true, dialog.OptionBox.IsChecked);
                Assert.IsTrue(
                    dialog.OptionBox.Bounds.Width > 40,
                    $"Checkbox width was {dialog.OptionBox.Bounds.Width}.");

                var textBottom = dialog.MessageText.TranslatePoint(
                    new Point(0, dialog.MessageText.Bounds.Height), dialog);
                var boxTop = dialog.OptionBox.TranslatePoint(new Point(0, 0), dialog);
                Assert.IsNotNull(textBottom);
                Assert.IsNotNull(boxTop);
                var gap = boxTop!.Value.Y - textBottom!.Value.Y;
                Assert.IsTrue(gap < 24, $"Gap between the message and the checkbox was {gap}.");
            }
            finally
            {
                dialog.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task ConfigureOption_HidesTheCheckboxWhenThereIsNoLabel()
    {
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var dialog = new SimpleConfirmDialog();
            dialog.ConfigureOption(null);
            Assert.IsFalse(dialog.OptionBox.IsVisible);
            dialog.ConfigureOption("   ");
            Assert.IsFalse(dialog.OptionBox.IsVisible);
        }, CancellationToken.None);
    }
}
