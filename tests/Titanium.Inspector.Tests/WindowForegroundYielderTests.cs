using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// A folder opened from Inspector is a separate toplevel with no owner, so it can appear behind the
/// window the button was clicked in. These cover stepping that window aside.
/// </summary>
[TestClass]
public class WindowForegroundYielderTests
{
    [TestMethod]
    public async Task Yield_LiftsAlwaysOnTopSoTheOpenedFolderIsVisible()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window { Topmost = true };
            window.Show();
            try
            {
                Window? seen = null;
                WindowForegroundYielder.YieldedForTests = w => seen = w;

                WindowForegroundYielder.YieldToOpenedWindowSoon(window);
                Dispatcher.UIThread.RunJobs();

                Assert.AreSame(window, seen);
                Assert.IsFalse(
                    window.Topmost,
                    "Always on top must be lifted so the folder window is not behind us.");
            }
            finally
            {
                WindowForegroundYielder.YieldedForTests = null;
                window.Topmost = false;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Yield_LeavesANonTopmostWindowTopmostOff()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window();
            window.Show();
            try
            {
                WindowForegroundYielder.YieldToOpenedWindowSoon(window);
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(window.Topmost);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Yield_HandsFocusBackToTheOwnerWhenTheButtonIsInADialog()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                var dialog = new Window { Topmost = true };
                _ = dialog.ShowDialog(owner);
                Dispatcher.UIThread.RunJobs();

                WindowForegroundYielder.YieldToOpenedWindowSoon(dialog);
                Dispatcher.UIThread.RunJobs();

                // The dialog drops its top spot; the app keeps a focused window (its owner).
                Assert.IsFalse(dialog.Topmost);
                Assert.IsTrue(owner.IsVisible, "the owner must stay visible, not be closed");
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public void Yield_IgnoresANullWindow()
    {
        // Must not throw; the caller passes whatever window it has.
        WindowForegroundYielder.YieldToOpenedWindowSoon(null);
    }
}
