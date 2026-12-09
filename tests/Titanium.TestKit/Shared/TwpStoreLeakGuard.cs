using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.TestKit.Shared;

/// <summary>
///     Fails the assembly if a test left a Titanium or TWP certificate in a real Windows trust store
///     (Root or Personal). Root is only counted: opening it for write shows a Trusted Root install
///     or delete dialog. Intermediate CA and Personal copies are scrubbed best-effort.
/// </summary>
/// <remarks>
///     On Linux it also snapshots the user's real browser and launcher configuration before the run
///     and fails if a test changed it. Several helpers rewrite Chromium <c>Preferences</c>, Xfce
///     <c>helpers.rc</c> and <c>~/.local/share/applications</c>; a test that forgets to redirect its
///     home silently corrupts the developer's desktop (an entry pointing at a deleted temp path
///     hides the real app from the menu). Checking here turns that into a test failure.
/// </remarks>
[TestClass]
public static class TwpStoreLeakGuard
{
    private static int _beforeTrust;

    /// <summary>Real-home files that must be identical before and after the run.</summary>
    private static Dictionary<string, string>? _homeSnapshot;

    /// <summary>
    ///     Directories under the real home that a test must never write. Missing entries are absent
    ///     from the snapshot, so creating one is itself a failure.
    /// </summary>
    /// <remarks>
    ///     Deliberately excludes the inspector log/UX-trace directory: the E2E host is a real
    ///     Inspector process and writing its trace log there is expected, not a leak.
    /// </remarks>
    private static readonly string[] GuardedRelativeRoots =
    [
        ".config/google-chrome",
        ".config/google-chrome-beta",
        ".config/google-chrome-unstable",
        ".config/chromium",
        ".config/microsoft-edge",
        ".config/BraveSoftware",
        ".config/opera",
        ".config/xfce4",
        ".config/Titanium.Web.Proxy",
        ".local/share/applications",
        ".local/share/metainfo",
    ];

    /// <summary>
    ///     True when this assembly runs real Inspector/CLI processes that legitimately use the user's
    ///     profile (the E2E assembly). Detected from the assembly name so an E2E project cannot forget
    ///     to opt out, which would otherwise fail every run for using the real profile on purpose.
    /// </summary>
    public static bool HomeGuardDisabled { get; set; } =
        AppDomain.CurrentDomain.FriendlyName.Contains("E2E", StringComparison.OrdinalIgnoreCase);

    [AssemblyInitialize]
    public static void RememberStoreCount(TestContext context)
    {
        _ = context;
        // A UI test assembly opts out of Inspector's remote-session proxy guard by setting
        // AssemblyInitializeHook below. It is a delegate rather than a direct call because this
        // guard is compiled into every test assembly and most of them do not reference Inspector.
        AssemblyInitializeHook?.Invoke();
        ScrubLeakedCertificates();
        _beforeTrust = CountTrustStoreCertificates();
        SandboxTheTestHome();
        _homeSnapshot = SnapshotRealHome();
    }

    /// <summary>
    ///     Name of the environment variable the proxy helpers read for a home override. Repeated here
    ///     because this guard is compiled into every test assembly, including ones that do not
    ///     reference the proxy internals.
    /// </summary>
    private const string HomeOverrideEnvironmentVariable = "TITANIUM_TEST_HOME";

    /// <summary>
    ///     Point every home-relative helper at a scratch directory for this test assembly. Individual
    ///     tests that set their own sandbox still win; this is the backstop for the ones that forgot,
    ///     which used to rewrite the developer's real browser preferences, certificate stores and
    ///     launcher entries.
    /// </summary>
    private static void SandboxTheTestHome()
    {
        if (OperatingSystem.IsWindows() || HomeGuardDisabled)
            return; // the guarded helpers are Linux/macOS only; E2E uses the real profile on purpose

        var sandbox = Path.Combine(
            Path.GetTempPath(), "twp-test-home-" + Environment.ProcessId.ToString("x"));
        try
        {
            Directory.CreateDirectory(sandbox);
            Environment.SetEnvironmentVariable(HomeOverrideEnvironmentVariable, sandbox);
            _sandboxHome = sandbox;
        }
        catch
        {
            // Without the override the snapshot check below still reports any leak.
        }
    }

    /// <summary>Scratch home created for this assembly, removed at cleanup.</summary>
    private static string? _sandboxHome;

    /// <summary>
    ///     Extra work an assembly wants run before the store check. Set by that assembly's own
    ///     initializer; MSTest permits only one <c>[AssemblyInitialize]</c>, which lives here.
    /// </summary>
    public static Action? AssemblyInitializeHook { get; set; }

    /// <summary>
    /// Extra work an assembly wants run before the store check, typically releasing process-global
    /// test infrastructure (the Avalonia headless session). Set from that assembly's own
    /// <c>[AssemblyInitialize]</c>; MSTest permits only one <c>[AssemblyCleanup]</c>, which lives here
    /// because it is the check that must not be skipped.
    /// </summary>
    public static Action? AssemblyCleanupHook { get; set; }

    [AssemblyCleanup]
    public static void StoreCountDidNotGrow()
    {
        try
        {
            AssemblyCleanupHook?.Invoke();
        }
        catch
        {
            // Infrastructure teardown must not mask the certificate check below.
        }
        finally
        {
            AssemblyCleanupHook = null;
        }

        ScrubLeakedCertificates();
        var afterTrust = CountTrustStoreCertificates();
        var trustGrew = afterTrust > _beforeTrust;
        var homeChanges = HomeChangedPaths();

        if (trustGrew || homeChanges.Count > 0)
        {
            var problems = new List<string>();
            if (trustGrew)
            {
                problems.Add(
                    $"added {afterTrust - _beforeTrust} Titanium/TWP certificate(s) to Root or Personal " +
                    $"(before {_beforeTrust}, after {afterTrust}): {string.Join("; ", ListTrustSubjects())}. " +
                    "Remove them in the test instead of writing to the user store.");
            }

            if (homeChanges.Count > 0)
            {
                problems.Add(
                    "changed the real home directory: " + string.Join("; ", homeChanges.Take(15)) +
                    ". Point the test at a scratch home (CoverageOs.HomeForTests / LinuxAppRelocation.HomeForTests) " +
                    "instead of the developer's profile.");
            }

            Assert.Fail(string.Join(" ", problems));
        }

        // Leave no scratch home behind, and clear the override so later in-process work (a CLI
        // harness sharing the process) resolves the real profile again.
        Environment.SetEnvironmentVariable(HomeOverrideEnvironmentVariable, null);
        if (_sandboxHome is not null)
        {
            try
            {
                Directory.Delete(_sandboxHome, recursive: true);
            }
            catch
            {
                // best-effort scratch cleanup
            }

            _sandboxHome = null;
        }
    }

    /// <summary>
    ///     Paths under the real home that differ from the pre-run snapshot: created, deleted or
    ///     rewritten. Empty on Windows and macOS, where the guarded helpers do not write.
    /// </summary>
    public static List<string> HomeChangedPaths()
    {
        var changes = new List<string>();
        if (_homeSnapshot is null || HomeGuardDisabled || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            return changes;

        var after = SnapshotRealHome();
        foreach (var pair in after)
        {
            if (!_homeSnapshot.TryGetValue(pair.Key, out var before))
                changes.Add("created " + pair.Key);
            else if (!string.Equals(before, pair.Value, StringComparison.Ordinal))
                changes.Add("modified " + pair.Key);
        }

        foreach (var key in _homeSnapshot.Keys)
        {
            if (!after.ContainsKey(key))
                changes.Add("deleted " + key);
        }

        return changes;
    }

    /// <summary>
    ///     Hash of every file under the guarded real-home roots. Only the guard's own directories are
    ///     walked, so an unrelated write elsewhere in the profile is not reported.
    /// </summary>
    private static Dictionary<string, string> SnapshotRealHome()
    {
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            return snapshot;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return snapshot;

        foreach (var relative in GuardedRelativeRoots)
        {
            var root = Path.Combine(home, relative);
            if (!Directory.Exists(root))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var info = new FileInfo(file);
                    snapshot[file] = info.Length + ":" + info.LastWriteTimeUtc.Ticks;
                }
                catch
                {
                    // A file that vanishes mid-scan is handled by the diff.
                }
            }
        }

        return snapshot;
    }

    /// <summary>
    ///     Best-effort removal of Titanium/TWP entries from CurrentUser (and LocalMachine when writable)
    ///     My, CA, and Root stores. Safe to call from a CLI harness Dispose.
    /// </summary>
    public static void ScrubLeakedCertificates()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            // Root Remove shows a Trusted Root delete dialog. Count that store read-only
            // and fail the run if it grew; never open it for write from a test host.
            foreach (var name in new[] { StoreName.My, StoreName.CertificateAuthority })
            {
                try
                {
                    using var store = new X509Store(name, location);
                    store.Open(OpenFlags.ReadWrite);
                    var doomed = new List<X509Certificate2>();
                    foreach (var cert in store.Certificates)
                    {
                        if (IsTwpCertificate(cert))
                        {
                            doomed.Add(cert);
                        }
                    }

                    foreach (var cert in doomed)
                    {
                        try
                        {
                            store.Remove(cert);
                        }
                        catch (Exception)
                        {
                            // Root / LocalMachine remove can require elevation or CryptUI.
                        }
                    }
                }
                catch (Exception)
                {
                    // LocalMachine without elevation, or a locked store.
                }
            }
        }
    }

    private static int CountTrustStoreCertificates()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        var count = 0;
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            foreach (var name in new[] { StoreName.Root, StoreName.My })
            {
                try
                {
                    using var store = new X509Store(name, location);
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    foreach (var cert in store.Certificates)
                    {
                        if (IsTwpCertificate(cert))
                        {
                            count++;
                        }
                    }
                }
                catch (Exception)
                {
                    // A store the process cannot open is not a leak signal.
                }
            }
        }

        return count;
    }

    private static List<string> ListTrustSubjects()
    {
        var subjects = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            return subjects;
        }

        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            foreach (var name in new[] { StoreName.Root, StoreName.My })
            {
                try
                {
                    using var store = new X509Store(name, location);
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    foreach (var cert in store.Certificates)
                    {
                        if (IsTwpCertificate(cert))
                        {
                            subjects.Add($"{location}/{name}:{cert.Subject}");
                        }
                    }
                }
                catch (Exception)
                {
                    // ignore
                }
            }
        }

        return subjects;
    }

    private static bool IsTwpCertificate(X509Certificate2 cert)
    {
        var text = cert.Subject + " " + cert.Issuer;
        return text.Contains("Titanium", StringComparison.Ordinal) ||
               text.Contains("twp-", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("TWP", StringComparison.Ordinal) ||
               text.Contains("Acme Corp", StringComparison.Ordinal) ||
               text.Contains("Acme Root CA", StringComparison.Ordinal);
    }
}
