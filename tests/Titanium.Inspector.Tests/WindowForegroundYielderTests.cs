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
            // Production attaches the guard from the constructor (DialogWorkArea for dialogs,
            // MainWindow for the shell), so a yielded window keeps its intent.
            // No Show(): a real window needs the platform loop, which the headless session lacks.
            TopmostActivationGuard.Attach(window);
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
                Assert.IsTrue(
                    TopmostActivationGuard.RequestedForTests(window),
                    "The user's choice must survive the yield.");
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
    public async Task Yield_StepsEveryWindowAside_NotJustTheClickedOne()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            // The real shape: a floating main window with a floating dialog over it. One folder open
            // must not leave the main window floating over the folder.
            var owner = new Window { Topmost = true };
            TopmostActivationGuard.Attach(owner);
            owner.Show();
            try
            {
                var dialog = new Window { Topmost = true };
                TopmostActivationGuard.Attach(dialog);
                _ = dialog.ShowDialog(owner);
                Dispatcher.UIThread.RunJobs();

                WindowForegroundYielder.YieldToOpenedWindowSoon(dialog);
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(dialog.Topmost, "The dialog must not cover the folder.");
                Assert.IsFalse(owner.Topmost, "Neither must the main window behind it.");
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
        var calls = 0;
        var previous = WindowForegroundYielder.YieldedForTests;
        WindowForegroundYielder.YieldedForTests = _ => calls++;
        try
        {
            // A missing window is not a yield, and it must not throw.
            WindowForegroundYielder.YieldToOpenedWindowSoon(null);
            Assert.AreEqual(0, calls);
        }
        finally
        {
            WindowForegroundYielder.YieldedForTests = previous;
        }
    }
}
