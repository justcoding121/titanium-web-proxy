using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Xds.Tests;

[TestClass]
public class FakeAdsServerTests
{
    [TestMethod]
    public async Task FakeAdsServer_DoesNotRegisterEventLogOrConsoleLogging()
    {
        await using var server = new FakeAdsServer();
        var providers = server.LoggerProviders.Select(p => p.GetType().Name).ToArray();
        Assert.IsFalse(providers.Any(n => n.Contains("EventLog", StringComparison.Ordinal)),
            "FakeAdsServer must not write to the Windows Event Log; it blocks StartAsync/StopAsync under CI load.");
        Assert.AreEqual(0, providers.Length, "FakeAdsServer should run with logging cleared.");
    }
}
