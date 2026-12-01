using Avalonia.Headless;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Owns the Avalonia headless session for one test and disposes it safely.
/// </summary>
/// <remarks>
/// <see cref="HeadlessUnitTestSession.Dispose"/> throws <see cref="NullReferenceException"/> when the
/// shared headless platform is torn down while another session still references it. Every test class
/// used to call <see cref="HeadlessUnitTestSession.StartNew"/> itself, so a dispose could overlap
/// another session and throw "Object reference not set" from inside Avalonia rather than from the
/// test body (seen on CI in <c>TurningTheSettingOff_IsHonouredAfterAYield</c>).
/// <para>
/// This scope only swallows that teardown fault; it deliberately does not lock, because a
/// <see cref="Monitor"/> cannot be held across the <c>await session.Dispatch(...)</c> that every
/// caller performs (the continuation resumes on another thread and would deadlock).
/// </para>
/// </remarks>
internal static class HeadlessSession
{
    /// <summary>Start a headless session for <paramref name="appHostType"/>.</summary>
    public static Scope Start(Type appHostType) =>
        new(HeadlessUnitTestSession.StartNew(appHostType));

    /// <summary>The test's headless session; disposal releases Avalonia's shared platform.</summary>
    internal sealed class Scope : IDisposable
    {
        private HeadlessUnitTestSession? _session;

        internal Scope(HeadlessUnitTestSession session) => _session = session;

        public Task Dispatch(Action action, CancellationToken cancellationToken) =>
            _session!.Dispatch(action, cancellationToken);

        public Task Dispatch<T>(Func<T> action, CancellationToken cancellationToken) =>
            _session!.Dispatch(action, cancellationToken);

        public void Dispose()
        {
            var session = _session;
            _session = null;
            if (session is null)
                return;

            try
            {
                session.Dispose();
            }
            catch (NullReferenceException)
            {
                // Avalonia headless teardown raced the shared platform; the test body already ran.
            }
        }
    }
}
