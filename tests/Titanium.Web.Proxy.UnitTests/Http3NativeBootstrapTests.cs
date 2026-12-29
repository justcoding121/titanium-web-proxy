using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public partial class Http3NativeBootstrapTests
{
    [TestMethod]
    public void ForwardUnixSignalsToChild_ReturnsDisposableLease()
    {
        using var self = Process.GetCurrentProcess();
        using var lease = Http3NativeBootstrap.ForwardUnixSignalsToChild(self);
        Assert.IsNotNull(lease);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            lease.Dispose();
            lease.Dispose();
        }
    }

    [TestMethod]
    public void ResetInheritedSighupIgnore_DoesNotCallLibcOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows has no SIGHUP and no libc.");
        }

        Assert.IsFalse(NativeLibrary.TryLoad("libc", out _), "this check needs a system without libc");

        // Without the platform check this throws DllNotFoundException.
        InheritedSighup.ResetIgnore();
    }

    [TestMethod]
    [DoNotParallelize]
    public void ResetInheritedSighupIgnore_ResetsIgnoredSighupToDefault_AndLeavesDefaultAlone()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Inconclusive("SIGHUP is Unix-only.");
        }

        var original = SighupProbe.Capture();
        try
        {
            _ = SighupProbe.Signal(1, SighupProbe.SigIgn);
            InheritedSighup.ResetIgnore();
            Assert.AreEqual(SighupProbe.SigDfl, SighupProbe.Handler(SighupProbe.Capture()));

            _ = SighupProbe.Signal(1, SighupProbe.SigDfl);
            InheritedSighup.ResetIgnore();
            Assert.AreEqual(SighupProbe.SigDfl, SighupProbe.Handler(SighupProbe.Capture()));
        }
        finally
        {
            SighupProbe.Restore(original);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ResetInheritedSighupIgnore_KeepsActiveSighupRegistrationWorking()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Inconclusive("SIGHUP is Unix-only.");
        }

        var original = SighupProbe.Capture();
        var fired = new ManualResetEventSlim(false);
        try
        {
            _ = SighupProbe.Signal(1, SighupProbe.SigDfl);
            using (var registration = PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx =>
            {
                ctx.Cancel = true;
                fired.Set();
            }))
            {
                var before = SighupProbe.Capture();
                InheritedSighup.ResetIgnore();
                var after = SighupProbe.Capture();
                SighupProbe.AssertSameAction(before, after);
                Assert.AreEqual(0, SighupProbe.Kill(Environment.ProcessId, 1));
                Assert.IsTrue(
                    fired.Wait(TimeSpan.FromSeconds(5)),
                    "SIGHUP registration did not run after ResetInheritedSighupIgnore.");
            }
        }
        finally
        {
            SighupProbe.Restore(original);
        }
    }

    [TestMethod]
    public void RemoveStaleBundledOpenSsl_DeletesOnlyThoseLibraries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-stale-ssl-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "libssl.so.3"), "stale");
            File.WriteAllText(Path.Combine(dir, "libcrypto.so.3"), "stale");
            File.WriteAllText(Path.Combine(dir, "libmsquic.so.2"), "keep");
            File.WriteAllText(Path.Combine(dir, "titanium"), "keep");

            var result = Http3NativeBootstrap.RemoveStaleBundledOpenSsl(dir);

            Assert.AreEqual(2, result.RemovedCount);
            Assert.AreEqual(0, result.BlockedPaths.Count);
            Assert.IsFalse(File.Exists(Path.Combine(dir, "libssl.so.3")));
            Assert.IsFalse(File.Exists(Path.Combine(dir, "libcrypto.so.3")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "libmsquic.so.2")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "titanium")));
            Assert.AreEqual(0, Http3NativeBootstrap.RemoveStaleBundledOpenSsl(dir).RemovedCount);
            Assert.AreEqual(0, Http3NativeBootstrap.RemoveStaleBundledOpenSsl(null).RemovedCount);
            Assert.AreEqual(0, Http3NativeBootstrap.RemoveStaleBundledOpenSsl("  ").RemovedCount);
            Assert.AreEqual(
                0,
                Http3NativeBootstrap.RemoveStaleBundledOpenSsl(Path.Combine(dir, "missing")).RemovedCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void RemoveStaleBundledOpenSsl_ReportsAFileThatCannotBeDeleted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-stale-ssl-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var locked = Path.Combine(dir, "libssl.so.3");
            var removable = Path.Combine(dir, "libcrypto.so");
            File.WriteAllText(locked, "stale");
            File.WriteAllText(removable, "stale");
            File.WriteAllText(Path.Combine(dir, "libmsquic.so.2"), "keep");

            var result = Http3NativeBootstrap.RemoveStaleBundledOpenSsl(dir, path =>
            {
                if (path.EndsWith("libssl.so.3", StringComparison.Ordinal))
                {
                    throw new IOException("busy");
                }

                if (path.EndsWith("libcrypto.so", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("denied");
                }

                File.Delete(path);
            });

            Assert.AreEqual(0, result.RemovedCount);
            Assert.AreEqual(2, result.BlockedPaths.Count);
            Assert.IsTrue(File.Exists(locked));
            Assert.IsTrue(File.Exists(removable));
            Assert.IsTrue(result.BlockedPaths.Contains(locked));
            Assert.IsTrue(result.BlockedPaths.Contains(removable));

            var message = Http3NativeBootstrap.FormatBlockedOpenSslMessage(result.BlockedPaths);
            StringAssert.Contains(message, "sudo rm -f");
            StringAssert.Contains(message, "libssl.so.3");
            StringAssert.Contains(message, "libcrypto.so");
            StringAssert.Contains(message, dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void FormatBlockedOpenSslMessage_IsEmptyWhenNothingIsBlocked()
    {
        Assert.AreEqual(string.Empty, Http3NativeBootstrap.FormatBlockedOpenSslMessage([]));
        Assert.AreEqual(string.Empty, Http3NativeBootstrap.FormatBlockedOpenSslMessage(null!));
    }

    [TestMethod]
    public void RemoveStaleBundledOpenSsl_LeavesADirectoryThatHasNoMsQuic()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-foreign-ssl-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var ssl = Path.Combine(dir, "libssl.so.3");
            var crypto = Path.Combine(dir, "libcrypto.so.3");
            File.WriteAllText(ssl, "theirs");
            File.WriteAllText(crypto, "theirs");

            var result = Http3NativeBootstrap.RemoveStaleBundledOpenSsl(dir);
            Assert.AreEqual(0, result.RemovedCount);
            Assert.AreEqual(0, result.BlockedPaths.Count);
            Assert.IsTrue(File.Exists(ssl));
            Assert.IsTrue(File.Exists(crypto));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void IsTitaniumOpenSslCleanupHost_IsOnlyTheShippingHosts()
    {
        Assert.IsTrue(Http3NativeBootstrap.IsTitaniumOpenSslCleanupHost("titanium"));
        Assert.IsTrue(Http3NativeBootstrap.IsTitaniumOpenSslCleanupHost("TitaniumInspector"));
        Assert.IsTrue(Http3NativeBootstrap.IsTitaniumOpenSslCleanupHost("RpsLoadProbe"));
        Assert.IsFalse(Http3NativeBootstrap.IsTitaniumOpenSslCleanupHost("SomeOtherApp"));
        Assert.IsFalse(Http3NativeBootstrap.IsTitaniumOpenSslCleanupHost(null));
        Assert.IsFalse(Http3NativeBootstrap.IsTitaniumOpenSslCleanupHost(
            System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name));
    }

    private static partial class SighupProbe
    {
        internal static readonly IntPtr SigIgn = new(1);
        internal static readonly IntPtr SigDfl = IntPtr.Zero;

        [LibraryImport("libc", EntryPoint = "signal", SetLastError = true)]
        internal static partial IntPtr Signal(int signum, IntPtr handler);

        [LibraryImport("libc", EntryPoint = "sigaction", SetLastError = true)]
        internal static partial int Sigaction(int signum, [In, Out] byte[]? act, [In, Out] byte[]? oldact);

        [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
        internal static partial int Kill(int pid, int sig);

        internal static byte[] Capture()
        {
            var buffer = new byte[256];
            if (Sigaction(1, null, buffer) != 0)
                throw new InvalidOperationException("sigaction query failed.");
            return buffer;
        }

        internal static void Restore(byte[] state)
        {
            if (Sigaction(1, state, null) != 0)
                throw new InvalidOperationException("sigaction restore failed.");
        }

        internal static IntPtr Handler(byte[] state) => MemoryMarshal.Read<IntPtr>(state);

        internal static void AssertSameAction(byte[] before, byte[] after)
        {
            Assert.AreEqual(Handler(before), Handler(after), "SIGHUP handler changed.");
            Assert.AreEqual(
                BitConverter.ToUInt64(before, 8),
                BitConverter.ToUInt64(after, 8),
                "SIGHUP signal mask changed.");
            if (OperatingSystem.IsMacOS())
            {
                Assert.AreEqual(
                    BitConverter.ToUInt32(before, 12),
                    BitConverter.ToUInt32(after, 12),
                    "SIGHUP flags changed.");
            }
            else
            {
                Assert.AreEqual(
                    BitConverter.ToInt32(before, 136),
                    BitConverter.ToInt32(after, 136),
                    "SIGHUP flags changed.");
                Assert.AreEqual(
                    BitConverter.ToInt64(before, 144),
                    BitConverter.ToInt64(after, 144),
                    "SIGHUP restorer changed.");
            }
        }
    }
}
