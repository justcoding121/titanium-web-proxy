using System.Runtime.CompilerServices;
using Titanium.Inspector.Localization;

namespace Titanium.Inspector.Tests;

internal static class LanguageTestInit
{
    [ModuleInitializer]
    internal static void PinEnglish()
    {
        LanguageService.PinForTests(LanguageService.English);
        // This assembly asserts local-desktop proxy behavior. A build agent is often a headless
        // host reached over RDP, where Inspector's remote-session guard would suppress the very
        // auto-start paths these tests cover, so opt out process-wide before any test runs.
        Titanium.Inspector.Services.LinuxSessionProbe.SuppressionDisabled = true;
        // Release the shared Avalonia headless session after the run.
        HeadlessSession.RegisterAssemblyTeardown();
    }
}
