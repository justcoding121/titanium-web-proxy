using System;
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
