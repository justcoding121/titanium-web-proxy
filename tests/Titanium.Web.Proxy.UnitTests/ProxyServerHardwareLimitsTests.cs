using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class ProxyServerHardwareLimitsTests
{
    [TestMethod]
    public void RefreshHardwareLimits_RaisesChangedOnlyOnCpuOrMemoryChange()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var limits = new EffectiveHardwareLimits(4, 1024L);
        proxy.HardwareLimitsProbe = () => limits;
        var events = new List<HardwareLimitsChangedEventArgs>();
        proxy.HardwareLimitsChanged += (_, e) => events.Add(e);

        Assert.IsFalse(proxy.RefreshHardwareLimits(), "the first probe records the snapshot without a change event");
        Assert.AreEqual(0, events.Count);
        Assert.AreEqual(limits, proxy.CurrentHardwareLimits);

        Assert.IsFalse(proxy.RefreshHardwareLimits(), "an unchanged probe is a no-op");
        Assert.AreEqual(0, events.Count);

        limits = new EffectiveHardwareLimits(8, 1024L);
        Assert.IsTrue(proxy.RefreshHardwareLimits());
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(new EffectiveHardwareLimits(4, 1024L), events[0].Previous);
        Assert.AreEqual(limits, events[0].Current);
        Assert.AreEqual(limits, proxy.CurrentHardwareLimits);

        limits = new EffectiveHardwareLimits(8, 2048L);
        Assert.IsTrue(proxy.RefreshHardwareLimits());
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(new EffectiveHardwareLimits(8, 1024L), events[1].Previous);
        Assert.AreEqual(limits, events[1].Current);

        Assert.IsFalse(proxy.RefreshHardwareLimits());
        Assert.AreEqual(2, events.Count);
    }

    [TestMethod]
    public void RefreshHardwareLimits_ProbeFailureKeepsLastSnapshot()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var limits = new EffectiveHardwareLimits(3, 512L);
        proxy.HardwareLimitsProbe = () => limits;
        Assert.IsFalse(proxy.RefreshHardwareLimits());
        Assert.AreEqual(limits, proxy.CurrentHardwareLimits);

        proxy.HardwareLimitsProbe = () => throw new InvalidOperationException("probe failed");
        Assert.IsFalse(proxy.RefreshHardwareLimits());
        Assert.AreEqual(limits, proxy.CurrentHardwareLimits);
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task Watcher_PollsAtConfiguredInterval_AndStopsCleanly()
    {
        var limits = new EffectiveHardwareLimits(2, 512L);
        using var proxy = new ProxyServer(userTrustRootCertificate: false)
        {
            HardwareLimitsRefreshInterval = TimeSpan.FromMilliseconds(50),
        };
        proxy.HardwareLimitsProbe = () => limits;
        var changed = new TaskCompletionSource<EffectiveHardwareLimits>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        proxy.HardwareLimitsChanged += (_, e) =>
        {
            Interlocked.Increment(ref count);
            changed.TrySetResult(e.Current);
        };
        Assert.IsFalse(proxy.RefreshHardwareLimits(), "seed the initial snapshot before starting the watcher");
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        proxy.Start(changeSystemProxySettings: false);

        limits = new EffectiveHardwareLimits(3, 1024L);
        var observed = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(limits, observed);
        Assert.AreEqual(limits, proxy.CurrentHardwareLimits);

        proxy.Stop();
        var afterStop = Volatile.Read(ref count);
        limits = new EffectiveHardwareLimits(4, 2048L);
        await Task.Delay(200);
        Assert.AreEqual(afterStop, Volatile.Read(ref count), "the watcher stops polling on Stop()");
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task Watcher_DisabledByZeroInterval_StillAllowsManualRefresh()
    {
        var limits = new EffectiveHardwareLimits(2, 512L);
        using var proxy = new ProxyServer(userTrustRootCertificate: false)
        {
            HardwareLimitsRefreshInterval = TimeSpan.Zero,
        };
        proxy.HardwareLimitsProbe = () => limits;
        var count = 0;
        proxy.HardwareLimitsChanged += (_, _) => Interlocked.Increment(ref count);
        Assert.IsFalse(proxy.RefreshHardwareLimits());
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        proxy.Start(changeSystemProxySettings: false);

        limits = new EffectiveHardwareLimits(4, 2048L);
        await Task.Delay(150);
        Assert.AreEqual(0, Volatile.Read(ref count), "no background polling when disabled");
        Assert.IsTrue(proxy.RefreshHardwareLimits(), "manual refresh still probes and notifies");
        Assert.AreEqual(1, Volatile.Read(ref count));
        proxy.Stop();
    }

    [TestMethod]
    public void HardwareLimitsRefreshInterval_RejectsNegativeValues()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => proxy.HardwareLimitsRefreshInterval = TimeSpan.FromSeconds(-2));
        proxy.HardwareLimitsRefreshInterval = Timeout.InfiniteTimeSpan;
        Assert.AreEqual(Timeout.InfiniteTimeSpan, proxy.HardwareLimitsRefreshInterval);
    }
}
