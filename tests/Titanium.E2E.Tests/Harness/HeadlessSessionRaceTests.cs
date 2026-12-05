using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.E2E.Tests.Harness;

/// <summary>
/// Guards the two properties the headless session must hold for the UI suite to be deterministic:
/// one shared application for the whole assembly, and a font manager that survives between
/// dispatches. Avalonia 12 made <c>PerTest</c> the default isolation level, which re-ran
/// <c>AppBuilder.SetupUnsafe</c> on every Dispatch; that threw
/// <c>DefaultRenderLoop.Add</c> -> <c>Dispatcher.VerifyAccess</c> on macOS and dropped
/// IFontManagerImpl on every OS. The 8-attempt retry loop in <see cref="InspectorHeadlessFixture"/>
/// used to hide both, which is exactly what made them dangerous: they could still exhaust a CI
/// retry budget later.
/// </summary>
[TestClass]
public class HeadlessSessionRaceTests
{
    [TestMethod]
    [TestCategory("E2E-UI")]
    public void SessionIsSharedForTheAssembly_NotIsolatedPerDispatch()
    {
        var first = InspectorHeadlessSessionHost.Get();
        var second = InspectorHeadlessSessionHost.Get();

        Assert.AreSame(first, second, "every caller must get the one session the assembly owns");
    }

    [TestMethod]
    [TestCategory("E2E-UI")]
    public async Task RepeatedDispatches_KeepTheApplicationAndFontManagerAlive()
    {
        var session = InspectorHeadlessSessionHost.Get();

        // Dispatch a few times in a row. Under PerTest isolation each of these tore the application
        // down and rebuilt it, so a later dispatch could throw VerifyAccess (macOS) or fail to find
        // IFontManagerImpl. Sharing the application means the state is identical every time.
        for (var i = 0; i < 3; i++)
        {
            await session.Dispatch(() =>
            {
                Assert.IsNotNull(Application.Current, $"Application.Current was dropped on dispatch {i}");
                Assert.IsNotNull(FontManager.Current, $"FontManager.Current was dropped on dispatch {i}");
                // Resolving a system font family goes through IFontManagerImpl. When the font
                // manager was dropped this was the call that threw "No service for type
                // Avalonia.Media.IFontManagerImpl".
                Assert.IsNotNull(
                    FontManager.Current.SystemFonts,
                    $"IFontManagerImpl was dropped on dispatch {i} (SystemFonts could not be enumerated)");
                Dispatcher.UIThread.RunJobs();
            }, CancellationToken.None);
        }
    }
}
