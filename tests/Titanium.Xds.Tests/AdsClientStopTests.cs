using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Xds.Ads;
using Titanium.Xds.Wire.Service.Discovery.V3;

namespace Titanium.Xds.Tests;

[TestClass]
public class AdsClientStopTests
{
    [TestMethod]
    [Timeout(15_000)]
    public async Task StopAsync_CompletesWhenControlPlaneNeverReplies()
    {
        var state = new FakeAdsState { HoldOpenWithoutReply = true };
        await using var server = new FakeAdsServer(state);
        await server.StartAsync();
        await using var client = new AdsClient(new AdsClientOptions
        {
            ServerAddress = server.Address,
            Node = new Node { Id = "hold", Cluster = "test" },
            ResourceTypeOrder = [Titanium.Xds.XdsTypeUrls.Cluster],
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.Start(cts.Token);
        Assert.IsTrue(
            await AdsPhase.WaitUntil(() => state.StreamCount >= 1, TimeSpan.FromSeconds(5)),
            $"stream never opened; streams={state.StreamCount}");

        var sw = Stopwatch.StartNew();
        await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(5), $"StopAsync ran {sw.Elapsed.TotalSeconds:0.0}s");
    }

    [TestMethod]
    public async Task WaitUntil_ReturnsFalseWhenTheConditionStaysFalse()
    {
        var reached = await AdsPhase.WaitUntil(() => false, TimeSpan.FromMilliseconds(40));
        Assert.IsFalse(reached);
    }
}
