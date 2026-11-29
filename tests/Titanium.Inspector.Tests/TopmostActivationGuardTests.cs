using Avalonia.Controls;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Always on top is <c>NSFloatingWindowLevel</c> on macOS, which floats above every app, so a topmost
/// Inspector covered the Finder window it had just opened. Yielding lifts the float, and the user's
/// choice returns when they come back to Inspector, or when nothing takes focus.
/// </summary>
[TestClass]
public class TopmostActivationGuardTests
{
    [TestInitialize]
    public void KeepTheFocusTimerOffTheHeadlessDispatcher()
    {
        // A real DispatcherTimer outlives a window that was never shown (Close does not raise Closed)
        // and Avalonia's headless session throws while disposing that dispatcher.
        TopmostActivationGuard.ScheduleFocusTimeoutForTests = static _ => { };
    }

    [TestCleanup]
    public void ClearTheFocusTimerSeam() => TopmostActivationGuard.ScheduleFocusTimeoutForTests = null;

    [TestMethod]
    public async Task Yield_DropsTheFloat_AndComingBackRestoresTheUsersChoice()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window { Topmost = true };
            TopmostActivationGuard.Attach(window);
            try
            {
                // "Open cache folder" was clicked: Finder must be visible, so we step back.
                TopmostActivationGuard.Yield(window);
                Assert.IsFalse(window.Topmost, "The folder must not open behind a floating Inspector.");

                // No timer puts it back; only the user returning does.
                Assert.IsFalse(window.Topmost);

                TopmostActivationGuard.ActivateForTests(window);
                Assert.IsTrue(window.Topmost, "The saved choice comes back when Inspector is active again.");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Yield_RemembersTheIntent_EvenAfterDroppingTheFlag()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window { Topmost = true };
            TopmostActivationGuard.Attach(window);
            try
            {
                TopmostActivationGuard.Yield(window);
                // The write that yields must not be mistaken for the user turning the setting off.
                Assert.IsTrue(TopmostActivationGuard.RequestedForTests(window));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Yield_DoesNotRaiseAWindowTheUserLeftUnpinned()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window { Topmost = false };
            TopmostActivationGuard.Attach(window);
            try
            {
                TopmostActivationGuard.Yield(window);
                TopmostActivationGuard.ActivateForTests(window);
                Assert.IsFalse(window.Topmost, "Always on top off must stay off.");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task ManyYieldsAndReturns_DoNotForgetTheChoice()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window { Topmost = true };
            TopmostActivationGuard.Attach(window);
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    TopmostActivationGuard.Yield(window);
                    Assert.IsFalse(window.Topmost);
                    TopmostActivationGuard.ActivateForTests(window);
                    Assert.IsTrue(window.Topmost, "Round " + i + " lost the request.");
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task TurningTheSettingOff_IsHonouredAfterAYield()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var window = new Window { Topmost = true };
            TopmostActivationGuard.Attach(window);
            try
            {
                TopmostActivationGuard.Yield(window);
                Assert.IsFalse(window.Topmost);

                // The user turns Always on top off while it is currently yielded. Assigning false to a
                // window that is already false raises no change, so the guard must be told explicitly
                // rather than relying on the property notification.
                TopmostActivationGuard.SetRequested(window, false);
                TopmostActivationGuard.ActivateForTests(window);
                Assert.IsFalse(window.Topmost, "A real edit after a yield must stick.");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// The pairing the user asked for: the dialog sits above Inspector, and a folder opened from inside
    /// it lands above both. Returning restores both, not just the one that took focus.
    /// </summary>
    [TestMethod]
    public async Task ComingBack_RestoresEveryWindow_NotJustTheOneThatTookFocus()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var main = new Window { Topmost = true };
            TopmostActivationGuard.Attach(main);
            main.Show();
            try
            {
                var dialog = new Window { Topmost = true };
                DialogTopmostSync.Attach(dialog);
                TopmostActivationGuard.Attach(dialog);
                _ = dialog.ShowDialog(main);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();

                // Open a folder from inside the dialog: both step aside.
                TopmostActivationGuard.YieldAll();
                Assert.IsFalse(main.Topmost);
                Assert.IsFalse(dialog.Topmost);

                // Coming back is registered by whichever window takes focus, usually the dialog. The
                // main window behind it must float again too, or the dialog would sit over a defloated
                // shell — the regression seen on macOS.
                TopmostActivationGuard.ActivateForTests(dialog);
                Assert.IsTrue(dialog.Topmost, "The dialog returns above Inspector.");
                Assert.IsTrue(main.Topmost, "The main window must return as well.");
                dialog.Close();
            }
            finally
            {
                main.Close();
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// The folder never took focus (portal prompt, another workspace, launcher still handing off).
    /// Nothing activated or deactivated, so the float comes back. A plain timer while inactive must not.
    /// </summary>
    [TestMethod]
    public async Task Yield_RestoresTheFloat_WhenNothingTakesFocus()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            Action? fire = null;
            TopmostActivationGuard.ScheduleFocusTimeoutForTests = callback => fire = callback;
            var window = new Window { Topmost = true };
            TopmostActivationGuard.Attach(window);
            try
            {
                TopmostActivationGuard.Yield(window);
                Assert.IsFalse(window.Topmost);
                Assert.IsNotNull(fire);
                fire!();
                Assert.IsTrue(window.Topmost, "The folder did not come forward, so Always on top returns.");
            }
            finally
            {
                TopmostActivationGuard.ScheduleFocusTimeoutForTests = null;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Yield_DoesNotRestore_WhileAnotherWindowHasFocus()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            Action? fire = null;
            TopmostActivationGuard.ScheduleFocusTimeoutForTests = callback => fire = callback;
            var window = new Window { Topmost = true };
            TopmostActivationGuard.Attach(window);
            try
            {
                TopmostActivationGuard.Yield(window);
                TopmostActivationGuard.DeactivateForTests();
                Assert.IsNotNull(fire);
                fire!();
                Assert.IsFalse(
                    window.Topmost,
                    "Focus left Inspector. Restoring now would cover the folder.");
            }
            finally
            {
                TopmostActivationGuard.ScheduleFocusTimeoutForTests = null;
                window.Close();
            }
        }, CancellationToken.None);
    }
}
