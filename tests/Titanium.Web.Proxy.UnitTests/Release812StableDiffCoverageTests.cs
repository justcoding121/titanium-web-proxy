using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Certificates;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Streams;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Covers changed lines the stable promotion still reports as uncovered.
/// Failures are forced with invalid paths and scripted process runners. No certificate store is opened.
/// </summary>
[TestClass]
[DoNotParallelize]
public class Release812StableDiffCoverageTests
{
    [TestMethod]
    public void RemoveLinuxBrowserCaPolicy_ReportsAFailureForANamedHome()
    {
        Exception? observed = null;
        var previous = CertificateManager.OnRemoveLinuxBrowserCaPolicyException;
        CertificateManager.OnRemoveLinuxBrowserCaPolicyException = ex => observed = ex;
        try
        {
            var removed = CertificateManager.RemoveLinuxBrowserCaPolicy("bad\0home");
            Assert.IsFalse(removed);
            Assert.IsNull(observed);
        }
        finally
        {
            CertificateManager.OnRemoveLinuxBrowserCaPolicyException = previous;
        }
    }

    [TestMethod]
    public void RemoveLinuxBrowserCaPolicy_ReportsAFailureWhenTheProcessHomeIsForced()
    {
        var previousTreat = CoverageOs.TreatAsLinuxForTests;
        var previousHome = CoverageOs.HomeForTests;
        Exception? observed = null;
        var previous = CertificateManager.OnRemoveLinuxBrowserCaPolicyException;
        CoverageOs.TreatAsLinuxForTests = true;
        CoverageOs.HomeForTests = "bad\0home";
        CertificateManager.OnRemoveLinuxBrowserCaPolicyException = ex => observed = ex;
        try
        {
            var removed = CertificateManager.RemoveLinuxBrowserCaPolicy();
            Assert.IsFalse(removed);
            Assert.IsNull(observed);
        }
        finally
        {
            CertificateManager.OnRemoveLinuxBrowserCaPolicyException = previous;
            CoverageOs.HomeForTests = previousHome;
            CoverageOs.TreatAsLinuxForTests = previousTreat;
        }
    }

    [TestMethod]
    public void SharedLeafDirectory_UsesTheScratchHome()
    {
        var previous = CoverageOs.HomeForTests;
        var home = Path.Combine(Path.GetTempPath(), "ti-crt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        CoverageOs.HomeForTests = home;
        try
        {
            var leaf = DefaultCertificateDiskCache.GetSharedLeafCertificateDirectory();
            Assert.IsTrue(leaf.StartsWith(home, StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(leaf.Contains("AppData", StringComparison.OrdinalIgnoreCase)
                || leaf.Contains(".config", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            CoverageOs.HomeForTests = previous;
            Directory.Delete(home, recursive: true);
        }
    }

    [TestMethod]
    public void BoundedBodyPipe_DisposeCompletesEndsThatWereAlreadyClosed()
    {
        var pipe = new BoundedBodyPipe(maxBytes: 64, applyBackpressure: false);
        pipe.Writer.Complete();
        pipe.Reader.Complete();
        pipe.Dispose();
        pipe.Dispose();
        Assert.AreEqual(0, pipe.TotalWritten);

        var faulted = new BoundedBodyPipe(maxBytes: 64, applyBackpressure: false);
        faulted.CompleteWriter(new InvalidOperationException("fault"));
        faulted.CompleteReader(new InvalidOperationException("fault"));
        faulted.Dispose();
        Assert.AreEqual(0, faulted.TotalWritten);
    }

    [TestMethod]
    public void UntrustInstalledProfiles_StopsWhenTheRunnerCannotStart()
    {
        var removed = FirefoxCertificateTrust.UntrustInstalledProfiles("Titanium Test CA", new ThrowingRunner());
        Assert.IsFalse(removed);
    }

    [TestMethod]
    public void PasswordlessSudo_RequiresTheCommandNameInTheListing()
    {
        var denied = OsElevationPrompt.HasPasswordlessSudoFor(
            new ScriptedRunner(new ProcessRunResult(0, "nop", "")),
            "apt-get",
            "install");
        Assert.IsFalse(denied);

        var listed = OsElevationPrompt.HasPasswordlessSudoFor(
            new ScriptedRunner(new ProcessRunResult(0, "/usr/bin/apt-get", "")),
            "apt-get",
            "install");
        Assert.IsTrue(listed);

        var prompt = new OsElevationPrompt(new ScriptedRunner(new ProcessRunResult(0, "/usr/bin/apt-get", "")));
        var launched = prompt.RunLinuxElevated("apt-get", "install");
        Assert.IsNotNull(launched);
        Assert.AreEqual(0, launched.ExitCode);
    }

    private sealed class ThrowingRunner : IProcessRunner
    {
        public ProcessRunResult? Run(
            string fileName,
            string arguments,
            IDictionary<string, string?>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null) =>
            throw new InvalidOperationException("certutil is not available");
    }

    private sealed class ScriptedRunner : IProcessRunner
    {
        private readonly ProcessRunResult _result;

        public ScriptedRunner(ProcessRunResult result) => _result = result;

        public ProcessRunResult? Run(
            string fileName,
            string arguments,
            IDictionary<string, string?>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null) =>
            _result;
    }
}
