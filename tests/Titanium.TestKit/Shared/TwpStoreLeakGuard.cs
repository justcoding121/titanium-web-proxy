using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.TestKit.Shared;

/// <summary>
///     Fails the assembly if a test left a Titanium or TWP certificate in a real Windows trust store
///     (Root or Personal). Root is only counted: opening it for write shows a Trusted Root install
///     or delete dialog. Intermediate CA and Personal copies are scrubbed best-effort.
/// </summary>
[TestClass]
public static class TwpStoreLeakGuard
{
    private static int _beforeTrust;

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
    }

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
        if (afterTrust <= _beforeTrust)
        {
            return;
        }

        Assert.Fail(
            $"Tests added {afterTrust - _beforeTrust} Titanium/TWP certificate(s) to Root or Personal " +
            $"(before {_beforeTrust}, after {afterTrust}): {string.Join("; ", ListTrustSubjects())}. " +
            "Remove them in the test instead of writing to the user store.");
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
