using Avalonia.Controls;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// A modal disables its owner. Minimize would hide the dialog and leave the main window dead.
/// </summary>
[TestClass]
public class DialogWorkAreaTests
{
    [TestMethod]
    public async Task Attach_DisablesMinimizeAndRefusesAMinimizedState()
    {
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        await session.Dispatch(() =>
        {
            var dialog = new Window();
            DialogWorkArea.Attach(dialog);

            Assert.IsFalse(dialog.CanMinimize);
            Assert.IsFalse(dialog.CanMaximize);

            dialog.WindowState = WindowState.Minimized;
            Assert.AreEqual(WindowState.Normal, dialog.WindowState);
        }, CancellationToken.None);
    }
}
