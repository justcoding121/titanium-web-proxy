using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Pins the native reverse peer command line: the work-stealing flag is only passed when the probe
/// asks for it, so an unset probe keeps the peer crate's default.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RpsLoadProbeNativePeerHostTests
{
    [TestMethod]
    public void NativePeerSmokeArmsHaveNoDuplicateNames()
    {
        var previous = Environment.GetEnvironmentVariable("TWP_PINGORA_PATH");
        var placeholder = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("TWP_PINGORA_PATH", placeholder);
            var names = RampOrchestrator.ListArmNames(new RampOptions { Mode = ProbeMode.ComparePingoraSmoke });
            Assert.IsTrue(names.Count > 0, "compare-pingora-smoke must resolve arms when the peer binary exists");

            var duplicates = names
                .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToArray();
            Assert.AreEqual(0, duplicates.Length,
                "compare-pingora-smoke emitted duplicate arm names: " + string.Join(", ", duplicates));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TWP_PINGORA_PATH", previous);
            File.Delete(placeholder);
        }
    }

    [TestMethod]
    public void NativePeerHostPassesWorkStealingOnlyWhenRequested()
    {
        var previous = Environment.GetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, null);
            var defaultArgs = PingoraHost.BuildArguments(
                8080, 8081, PeerInboundProto.H1c, PeerOriginProto.H1c, certPath: null,
                PingoraHost.ReadWorkStealingOption());
            Assert.IsFalse(defaultArgs.Contains("--work-stealing", StringComparison.Ordinal),
                "the peer command line must omit --work-stealing when the probe does not ask for it");

            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, "on");
            var onArgs = PingoraHost.BuildArguments(
                8080, 8081, PeerInboundProto.H1c, PeerOriginProto.H1c, certPath: null,
                PingoraHost.ReadWorkStealingOption());
            Assert.IsTrue(onArgs.Contains(" --work-stealing on", StringComparison.Ordinal),
                "the peer command line must pass --work-stealing on when requested");

            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, "off");
            var offArgs = PingoraHost.BuildArguments(
                8080, 8081, PeerInboundProto.H1c, PeerOriginProto.H1c, certPath: null,
                PingoraHost.ReadWorkStealingOption());
            Assert.IsTrue(offArgs.Contains(" --work-stealing off", StringComparison.Ordinal),
                "the peer command line must pass --work-stealing off when requested");

            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, "maybe");
            Assert.ThrowsExactly<InvalidOperationException>(
                () => { _ = PingoraHost.ReadWorkStealingOption(); });
        }
        finally
        {
            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, previous);
        }
    }
}
