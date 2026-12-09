using Avalonia.Headless;

namespace Titanium.E2E.Tests.Harness;

/// <summary>
/// Shared Headless session for the process, with the application already started by the time any
/// caller gets it.
/// </summary>
/// <remarks>
/// <para>
/// <c>PerAssembly</c> is load-bearing. Avalonia 12 made <c>PerTest</c> the default, and that runs
/// <c>EnsureIsolatedApplication</c> on every Dispatch: <c>AvaloniaLocator.EnterScope</c>, then
/// <c>Dispatcher.ResetBeforeUnitTests</c>, then <c>AppBuilder.SetupUnsafe</c> -> 
/// <c>AvaloniaHeadlessPlatform.Initialize</c> -> <c>DefaultRenderLoop.Add</c> ->
/// <c>Dispatcher.VerifyAccess</c>. The teardown then dropped IFontManagerImpl between dispatches,
/// which is what the old 8-attempt retry loop in <see cref="InspectorHeadlessFixture"/> was hiding.
/// </para>
/// <para>
/// Priming is equally load-bearing, and it is the actual macOS crash. The session starts the shared
/// application lazily, inside whichever Dispatch runs first, and
/// <c>DefaultRenderLoop.Add</c> asserts that the caller owns the dispatcher. If any earlier test
/// touched Avalonia from another thread, that first Dispatch throws
/// "The calling thread cannot access this object because a different thread owns it" from
/// <c>EnsureSharedApplication</c>, and which test gets hit depends on discovery order - the exact
/// signature seen on macOS CI (TrustConfirmHeadlessTests, MenuActionsHeadlessTests). Starting the
/// application here, once, before any caller can add its own Avalonia state, makes the first real
/// test run against a fully initialized platform instead of racing to create it.
/// </para>
/// </remarks>
internal static class InspectorHeadlessSessionHost
{
    private static readonly object Gate = new();
    private static HeadlessUnitTestSession? _session;

    public static HeadlessUnitTestSession Get()
    {
        lock (Gate)
        {
            Environment.SetEnvironmentVariable("TITANIUM_INSPECTOR_SKIP_AUTO_MAINWINDOW", "1");
            if (_session is not null)
            {
                return _session;
            }

            var session = HeadlessUnitTestSession.StartNew(
                typeof(InspectorHeadlessBootstrap),
                AvaloniaTestIsolationLevel.PerAssembly);

            // Start the shared application now, on the session's own thread, so the lazy first
            // dispatch in every later test takes the cheap EnsureSharedApplication path. Any
            // exception here is a real platform failure and must surface at the first fixture, not
            // as an order-dependent crash inside an unrelated test.
            session.Dispatch(static () => { }, CancellationToken.None).GetAwaiter().GetResult();

            _session = session;
            return session;
        }
    }
}
