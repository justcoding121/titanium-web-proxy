using System;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The FIPS reading is taken once per probe instance instead of on every call. A server handshake asked for
/// it two or three times, and on Windows each read opened a registry key.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FipsCacheTests
{
    [TestMethod]
    public void ReadingTwiceAsksTheProbeOnce()
    {
        var probe = new CountingFipsProbe { IsWindows = true, WindowsValue = 1 };
        try
        {
            FipsEnvironment.Use(probe);
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            Assert.AreEqual(1, probe.WindowsReads, "the platform probe was read more than once");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void UseReplacesTheCachedAnswerForTheNewProbe()
    {
        var enabled = new CountingFipsProbe { IsWindows = true, WindowsValue = 1 };
        var disabled = new CountingFipsProbe { IsWindows = true, WindowsValue = 0 };
        try
        {
            FipsEnvironment.Use(enabled);
            Assert.IsTrue(FipsEnvironment.IsEnabled());

            FipsEnvironment.Use(disabled);
            Assert.IsFalse(FipsEnvironment.IsEnabled(), "an installed probe must be read, not a stale answer reused");
            Assert.IsFalse(FipsEnvironment.IsEnabled());
            Assert.AreEqual(1, disabled.WindowsReads);
            Assert.AreEqual(1, enabled.WindowsReads, "a probe that is no longer installed was read again");

            FipsEnvironment.Use(enabled);
            Assert.IsTrue(FipsEnvironment.IsEnabled(), "installing a probe again must read it again");
            Assert.AreEqual(2, enabled.WindowsReads);
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void ResetDropsBothCachedAnswers()
    {
        var probe = new CountingFipsProbe { IsWindows = true, WindowsValue = 1 };
        try
        {
            FipsEnvironment.Use(probe);
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            Assert.AreEqual(1, probe.WindowsReads);

            // Reset uninstalls the probe, so the answer becomes the operating system's own.
            FipsEnvironment.Reset();
            bool system = FipsEnvironment.SystemIsEnabled();
            Assert.AreEqual(system, FipsEnvironment.SystemIsEnabled(), "the system reading must be cached too");
            Assert.AreEqual(system, FipsEnvironment.IsEnabled());
            Assert.AreEqual(1, probe.WindowsReads, "a probe that was reset away must not be read again");

            FipsEnvironment.Use(probe);
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            Assert.AreEqual(2, probe.WindowsReads, "Reset must leave no cached answer behind");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void AMacHostNeverReadsAWindowsValue()
    {
        var probe = new CountingFipsProbe { IsMacOs = true, WindowsValue = 1 };
        try
        {
            FipsEnvironment.Use(probe);
            Assert.IsFalse(FipsEnvironment.IsEnabled());
            Assert.IsFalse(FipsEnvironment.IsEnabled());
            Assert.AreEqual(0, probe.WindowsReads, "the macOS answer is decided before any platform read");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    private sealed class CountingFipsProbe : IFipsProbe
    {
        private int _windowsReads;

        public bool IsWindows { get; init; }

        public bool IsLinux { get; init; }

        public bool IsMacOs { get; init; }

        public int? WindowsValue { get; init; }

        public int? WindowsEnabled
        {
            get
            {
                Interlocked.Increment(ref _windowsReads);
                return WindowsValue;
            }
        }

        public string? LinuxFile => null;

        public int WindowsReads => Volatile.Read(ref _windowsReads);
    }
}
