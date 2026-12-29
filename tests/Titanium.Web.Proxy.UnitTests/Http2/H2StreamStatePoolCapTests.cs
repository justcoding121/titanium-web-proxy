using System.Collections.Generic;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H2StreamStatePoolCapTests
{
    private const int ExpectedPoolCap = 64;

    [TestMethod]
    public void ResolveMaxPooledStreamStates_CapsAt64_WhenConfiguredConcurrencyExceeds64()
    {
        Assert.AreEqual(ExpectedPoolCap, Http2Helper.ResolveMaxPooledStreamStates(65));
        Assert.AreEqual(ExpectedPoolCap, Http2Helper.ResolveMaxPooledStreamStates(128));
        Assert.AreEqual(ExpectedPoolCap, Http2Helper.ResolveMaxPooledStreamStates(
            ProxyResourceLimits.Default.MaxConcurrentStreamsPerConnection));
    }

    [TestMethod]
    public void ResolveMaxPooledStreamStates_RespectsSmallerConfiguredValues()
    {
        Assert.AreEqual(1, Http2Helper.ResolveMaxPooledStreamStates(1));
        Assert.AreEqual(16, Http2Helper.ResolveMaxPooledStreamStates(16));
        Assert.AreEqual(ExpectedPoolCap, Http2Helper.ResolveMaxPooledStreamStates(ExpectedPoolCap));
        Assert.AreEqual(16, Http2Helper.ResolveMaxPooledStreamStates(
            ProxyResourceLimits.Default.WithMaxConcurrentStreamsPerConnection(16).MaxConcurrentStreamsPerConnection));
    }

    [TestMethod]
    public void ConnectionStreamStatePool_RetentionCappedAt64_ForLargeConfiguredConcurrency()
    {
        var limits = ProxyResourceLimits.Default.WithMaxConcurrentStreamsPerConnection(1000);
        var cap = Http2Helper.ResolveMaxPooledStreamStates(limits.MaxConcurrentStreamsPerConnection);
        Assert.AreEqual(ExpectedPoolCap, cap);

        using var cts = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cts, cap);
        var rented = new List<Http2StreamState>(96);
        for (var i = 0; i < 96; i++)
            rented.Add(connection.StreamStatePool.RentSessionless(i + 1));
        foreach (var shell in rented)
            connection.ReturnStreamState(shell);

        Assert.AreEqual(ExpectedPoolCap, connection.StreamStatePool.Retained);
    }

    [TestMethod]
    public void ConnectionStreamStatePool_RetentionRespectsSmallerCap()
    {
        var limits = ProxyResourceLimits.Default.WithMaxConcurrentStreamsPerConnection(8);
        var cap = Http2Helper.ResolveMaxPooledStreamStates(limits.MaxConcurrentStreamsPerConnection);
        Assert.AreEqual(8, cap);

        using var cts = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cts, cap);
        var rented = new List<Http2StreamState>(32);
        for (var i = 0; i < 32; i++)
            rented.Add(connection.StreamStatePool.RentSessionless(i + 1));
        foreach (var shell in rented)
            connection.ReturnStreamState(shell);

        Assert.AreEqual(8, connection.StreamStatePool.Retained);
    }
}
