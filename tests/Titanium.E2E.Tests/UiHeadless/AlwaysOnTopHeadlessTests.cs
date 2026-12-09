using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.E2E.Tests.Harness;
using Titanium.Inspector.Views;

namespace Titanium.E2E.Tests.UiHeadless;

[TestClass]
public class AlwaysOnTopHeadlessTests
{
    [TestMethod]
    [TestCategory("E2E-UI-Headless")]
    public async Task AlwaysOnTop_SetsTheMainWindow()
    {
        await using var fx = new InspectorHeadlessFixture();
        await fx.StartAsync();
        await fx.DispatchAsync(() =>
        {
            // The headless session is shared across the whole assembly, so this second window must
            // be closed here: an abandoned TopLevel keeps a dispatcher/visual registration alive,
            // and its eventual finalizer then touches platform state from the finalizer thread.
            // Every later test in the run then fails with "the calling thread cannot access this
            // object because a different thread owns it".
            var dialog = new Avalonia.Controls.Window();
            try
            {
                Assert.IsFalse(fx.Window.Topmost);
                Assert.IsFalse(dialog.Topmost);
                fx.ViewModel.AlwaysOnTop = true;
                fx.ViewModel.ApplyAlwaysOnTop(fx.Window);
                Assert.IsTrue(fx.Window.Topmost);
                Assert.IsFalse(dialog.Topmost);
                fx.ViewModel.AlwaysOnTop = false;
                fx.ViewModel.ApplyAlwaysOnTop(fx.Window);
                Assert.IsFalse(fx.Window.Topmost);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [TestMethod]
    [TestCategory("E2E-UI-Headless")]
    public async Task AlwaysOnTop_KeepsAnOwnedDialogAboveTheMainWindow()
    {
        await using var fx = new InspectorHeadlessFixture();
        await fx.StartAsync();

        SimpleConfirmDialog? dialog = null;
        await fx.DispatchAsync(() =>
        {
            fx.ViewModel.AlwaysOnTop = true;
            fx.ViewModel.ApplyAlwaysOnTop(fx.Window);
            dialog = new SimpleConfirmDialog();
            _ = dialog.ShowDialog(fx.Window);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            // Topmost is thread-affine once the platform window exists. macOS rejects the read
            // from the test thread; Windows headless often does not.
            Assert.IsTrue(dialog.Topmost, "A modal must share the topmost main window's level.");
        });

        Assert.IsNotNull(dialog);

        await fx.DispatchAsync(() =>
        {
            dialog.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            fx.ViewModel.AlwaysOnTop = false;
            fx.ViewModel.ApplyAlwaysOnTop(fx.Window);
            Assert.IsFalse(fx.Window.Topmost);
        });
    }

    [TestMethod]
    [TestCategory("E2E-UI-Headless")]
    public async Task AlwaysOnTop_TogglingFollowsAnOpenDialog()
    {
        await using var fx = new InspectorHeadlessFixture();
        await fx.StartAsync();

        SimpleConfirmDialog? dialog = null;
        await fx.DispatchAsync(() =>
        {
            dialog = new SimpleConfirmDialog();
            _ = dialog.ShowDialog(fx.Window);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(dialog.Topmost);
        });

        await fx.DispatchAsync(() =>
        {
            fx.ViewModel.AlwaysOnTop = true;
            fx.ViewModel.ApplyAlwaysOnTop(fx.Window);
            Assert.IsTrue(fx.Window.Topmost);
            Assert.IsTrue(dialog!.Topmost, "Turning Always on top on must carry the open dialog.");

            fx.ViewModel.AlwaysOnTop = false;
            fx.ViewModel.ApplyAlwaysOnTop(fx.Window);
            Assert.IsFalse(fx.Window.Topmost);
            Assert.IsFalse(dialog.Topmost, "Turning it off must drop the dialog back with the owner.");

            dialog.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });
    }
}
