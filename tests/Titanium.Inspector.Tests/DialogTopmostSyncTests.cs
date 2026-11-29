using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// macOS keeps an owned dialog at its own NSWindow level, so a topmost main window covers every
/// modal unless the dialog is raised with it. These cover the mirror that keeps them in order.
/// </summary>
[TestClass]
public class DialogTopmostSyncTests
{
    [TestMethod]
    public async Task Attach_RaisesADialogWhenItsOwnerIsTopmost()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Topmost = true;
            owner.Show();
            try
            {
                var dialog = new Window();
                DialogTopmostSync.Attach(dialog);
                Assert.IsFalse(dialog.Topmost);

                OpenDialog(dialog, owner);
                Assert.IsTrue(dialog.Topmost, "A modal over a topmost owner must share its level.");

                dialog.Close();
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Attach_LeavesADialogAloneWhenNoOwnerIsTopmost()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                var dialog = new Window();
                DialogTopmostSync.Attach(dialog);
                OpenDialog(dialog, owner);
                Assert.IsFalse(dialog.Topmost);
                dialog.Close();
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Attach_NeverLowersADialogThatAskedForTopmost()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                // MacSslTrustWaitDialog sets Topmost in XAML to stay over Keychain Access.
                var dialog = new Window { Topmost = true };
                DialogTopmostSync.Attach(dialog);
                OpenDialog(dialog, owner);
                Assert.IsTrue(dialog.Topmost);
                dialog.Close();
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task SyncOwnedWindows_RaisesThenReleasesAnOpenDialog()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                var dialog = new Window();
                DialogTopmostSync.Attach(dialog);
                OpenDialog(dialog, owner);
                Assert.IsFalse(dialog.Topmost);

                owner.Topmost = true;
                DialogTopmostSync.SyncOwnedWindows(owner);
                Assert.IsTrue(dialog.Topmost, "Turning Always on top on must carry the open dialog.");

                owner.Topmost = false;
                DialogTopmostSync.SyncOwnedWindows(owner);
                Assert.IsFalse(dialog.Topmost, "Turning it off must drop the dialog back with the owner.");

                dialog.Close();
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task SyncOwnedWindows_DoesNotLowerADialogThatAskedForTopmost()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                var dialog = new Window { Topmost = true };
                DialogTopmostSync.Attach(dialog);
                OpenDialog(dialog, owner);

                owner.Topmost = true;
                DialogTopmostSync.SyncOwnedWindows(owner);
                owner.Topmost = false;
                DialogTopmostSync.SyncOwnedWindows(owner);

                Assert.IsTrue(dialog.Topmost, "Only dialogs this helper raised may be lowered.");
                dialog.Close();
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    private static void OpenDialog(Window dialog, Window owner)
    {
        _ = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
    }
}
