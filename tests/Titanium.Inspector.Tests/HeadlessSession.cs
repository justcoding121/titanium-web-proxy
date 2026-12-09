using Avalonia.Headless;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Owns the single Avalonia headless session for the whole test assembly.
/// </summary>
/// <remarks>
/// Starting one session per test is what broke twice. Twenty-five call sites each called
/// <see cref="HeadlessUnitTestSession.StartNew"/>; disposing one while another was still in use threw
/// "Object reference not set" from inside Avalonia's teardown, and the obvious guard (a lock held
/// across <c>Dispatch</c>) deadlocks because the continuation resumes on a different thread. Neither
/// is the shape Avalonia expects: its headless platform is process-global, so the session is created
/// once and shared.
/// <para>
/// <see cref="Start"/> therefore returns a scope over the shared session and disposing a scope does
/// nothing. The session is torn down once, from <see cref="Shutdown"/>, which the assembly cleanup
/// calls. That removes both the teardown race and the deadlock, and every test still gets the same
/// dispatcher it had before.
/// </para>
/// <para>
/// The isolation level stays at Avalonia's <c>PerTest</c> default deliberately. These tests build a
/// new <see cref="Titanium.Inspector.App"/> and window per method and mutate shared statics
/// (AutoResponder selection, status text, trust state), so a single shared application would let one
/// test leak into the next. Measured: switching this assembly to <c>PerAssembly</c> fails
/// AutoResponderAndSelectionGuardTests, BindEndpointUxTests and BodyInspectCoverageTests and then
/// crashes the host. The UI E2E assembly is the opposite case - one fixture per test method over a
/// shared window - and uses PerAssembly there; see Titanium.E2E.Tests.Harness.InspectorHeadlessSessionHost.
/// </para>
/// </remarks>
internal static class HeadlessSession
{
    private static HeadlessUnitTestSession? _shared;
    private static readonly object Gate = new();

    /// <summary>
    /// The shared session, started on first use. <paramref name="appHostType"/> only matters for the
    /// first caller: every UI test class uses the same host, so the first one wins.
    /// </summary>
    public static Scope Start(Type appHostType)
    {
        lock (Gate)
        {
            _shared ??= HeadlessUnitTestSession.StartNew(appHostType);
            return new Scope(_shared);
        }
    }

    /// <summary>Tear the shared session down once, at the end of the assembly run.</summary>
    /// <remarks>
    /// Called from the assembly's single <c>[AssemblyCleanup]</c> in
    /// <c>Titanium.TestKit.Shared.TwpStoreLeakGuard</c>, because MSTest allows only one per assembly.
    /// </remarks>
    public static void Shutdown()
    {
        HeadlessUnitTestSession? session;
        lock (Gate)
        {
            session = _shared;
            _shared = null;
        }

        if (session is null)
            return;

        try
        {
            session.Dispose();
        }
        catch (NullReferenceException)
        {
            // Avalonia's headless teardown can fault on a platform that was never fully shown;
            // nothing is left to clean up at this point.
        }
    }

    /// <summary>A handle on the shared session. Disposing it is a no-op by design.</summary>
    internal sealed class Scope : IDisposable
    {
        private readonly HeadlessUnitTestSession _session;

        internal Scope(HeadlessUnitTestSession session) => _session = session;

        public Task Dispatch(Action action, CancellationToken cancellationToken) =>
            _session.Dispatch(action, cancellationToken);

        public Task Dispatch<T>(Func<T> action, CancellationToken cancellationToken) =>
            _session.Dispatch(action, cancellationToken);

        /// <summary>
        /// Deliberately does nothing: the session outlives the test so a later test cannot tear the
        /// platform down underneath it. <see cref="Shutdown"/> releases it once at the end.
        /// </summary>
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Registers the assembly teardown. Called from this assembly's module initializer, because MSTest
    /// allows only one <c>[AssemblyCleanup]</c> per assembly and that one lives in the shared TestKit.
    /// </summary>
    internal static void RegisterAssemblyTeardown() =>
        Titanium.TestKit.Shared.TwpStoreLeakGuard.AssemblyCleanupHook = Shutdown;
}
