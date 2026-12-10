using System;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class LegacyCipherHostCacheTests
{
    [TestMethod]
    public void TheCacheNormalizesNamesExpiresPinsAndDropsTheOldestPastTheCap()
    {
        using var proxy = new ProxyServer(false, false, false);
        TcpConnectionFactory factory = proxy.TcpConnectionFactory;

        factory.RememberLegacyCipherHostForTests("  ");
        factory.RememberLegacyCipherHostForTests("...");
        Assert.IsFalse(factory.IsLegacyCipherHostCached(string.Empty));
        Assert.IsFalse(factory.ExpireLegacyCipherHostForTests("example.com"));

        factory.RememberLegacyCipherHostForTests(" Example.COM. ");
        Assert.IsTrue(factory.IsLegacyCipherHostCached("example.com"));
        Assert.IsTrue(factory.IsLegacyCipherHostCached("EXAMPLE.com."));
        Assert.IsTrue(factory.ExpireLegacyCipherHostForTests("example.com"));
        Assert.IsFalse(factory.IsLegacyCipherHostCached("example.com"));

        for (int i = 0; i < 257; i++)
        {
            factory.RememberLegacyCipherHostForTests("host-" + i + ".example");
        }

        factory.RememberLegacyCipherHostForTests("kept.example");
        Assert.IsFalse(factory.IsLegacyCipherHostCached("host-0.example"));
        Assert.IsFalse(factory.IsLegacyCipherHostCached("host-1.example"));
        Assert.IsTrue(factory.IsLegacyCipherHostCached("host-2.example"));
        Assert.IsTrue(factory.IsLegacyCipherHostCached("kept.example"));
        Assert.IsTrue(factory.IsLegacyCipherHostCached("HOST-256.example."));
    }

    [TestMethod]
    public void AggregateFailuresFollowTheSameCipherCertificateAndTimeoutRules()
    {
        var cipher = new TlsUnsupportedCipherException(0xC02F);
        Assert.IsTrue(TcpConnectionFactory.IsLegacyCipherFailure(new AggregateException(cipher)));
        Assert.IsTrue(TcpConnectionFactory.IsLegacyCipherFailure(new IOException("wrapped", cipher)));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new AggregateException(new TimeoutException("timed out"))));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new OperationCanceledException("canceled")));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new AggregateException(
            new AuthenticationException("The remote certificate was rejected."))));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new AggregateException(
            new IOException("certificate rejected", cipher))));
    }
}
