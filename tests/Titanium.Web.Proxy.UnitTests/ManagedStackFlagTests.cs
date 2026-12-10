using System;
using System.IO;
using System.Net;
using System.Security.Authentication;
using Titanium.Tls;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class ManagedStackFlagTests
{
    [TestMethod]
    public void TheFlagsDefaultOnAndCanChangeBeforeStart()
    {
        string? kill = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        string? suite = Environment.GetEnvironmentVariable("TWP_MANAGED_TLS");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", null);
            Environment.SetEnvironmentVariable("TWP_MANAGED_TLS", null);
            using var proxy = new ProxyServer(false, false, false);
            Assert.IsTrue(proxy.UseManagedTlsStack);
            Assert.IsTrue(proxy.UseManagedQuicStack);

            proxy.UseManagedTlsStack = false;
            proxy.UseManagedQuicStack = false;
            Assert.IsFalse(proxy.UseManagedTlsStack);
            Assert.IsFalse(proxy.UseManagedQuicStack);

            proxy.UseManagedTlsStack = true;
            proxy.UseManagedQuicStack = true;
            Assert.IsTrue(proxy.UseManagedTlsStack);
            Assert.IsTrue(proxy.UseManagedQuicStack);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", kill);
            Environment.SetEnvironmentVariable("TWP_MANAGED_TLS", suite);
        }
    }

    [TestMethod]
    public void ExplicitFalseBeforeStartSelectsThePlatformStacks()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.UseManagedTlsStack = false;
        proxy.UseManagedQuicStack = false;
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.IsFalse(proxy.UseManagedTlsStack);
            Assert.IsFalse(proxy.UseManagedQuicStack);
            proxy.UseManagedTlsStack = false;
            proxy.UseManagedQuicStack = false;
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    public void TheKillSwitchForcesBothFlagsOff()
    {
        string? kill = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        string? suite = Environment.GetEnvironmentVariable("TWP_MANAGED_TLS");
        try
        {
            Environment.SetEnvironmentVariable("TWP_MANAGED_TLS", "1");
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", "false");
            using var proxy = new ProxyServer(false, false, false);
            Assert.IsFalse(proxy.UseManagedTlsStack);
            Assert.IsFalse(proxy.UseManagedQuicStack);

            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", "0");
            using var zero = new ProxyServer(false, false, false);
            Assert.IsFalse(zero.UseManagedTlsStack);
            Assert.IsFalse(zero.UseManagedQuicStack);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", kill);
            Environment.SetEnvironmentVariable("TWP_MANAGED_TLS", suite);
        }
    }

    [TestMethod]
    public async Task FipsWithoutOverrideFallsBackOnStart()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE");
        string? kill = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        FipsEnvironment.Use(new WindowsFipsProbe());
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", null);
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", null);
            using var proxy = new ProxyServer(false, false, false);
            Assert.IsTrue(proxy.UseManagedTlsStack);
            Assert.IsTrue(proxy.UseManagedQuicStack);
            proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
            proxy.Start(changeSystemProxySettings: false);
            try
            {
                Assert.IsFalse(proxy.UseManagedTlsStack);
                Assert.IsFalse(proxy.UseManagedQuicStack);
            }
            finally
            {
                await proxy.StopAsync();
            }
        }
        finally
        {
            FipsEnvironment.Reset();
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", previous);
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", kill);
        }
    }

    [TestMethod]
    public async Task FipsOverrideKeepsTheManagedStacksOnStart()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE");
        FipsEnvironment.Use(new WindowsFipsProbe());
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", "1");
            using var proxy = new ProxyServer(false, false, false);
            proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
            proxy.Start(changeSystemProxySettings: false);
            try
            {
                Assert.IsTrue(proxy.UseManagedTlsStack);
                Assert.IsTrue(proxy.UseManagedQuicStack);
            }
            finally
            {
                await proxy.StopAsync();
            }
        }
        finally
        {
            FipsEnvironment.Reset();
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", previous);
        }
    }

    [TestMethod]
    public void TheSuiteSwitchTurnsBothFlagsOn()
    {
        string? previous = Environment.GetEnvironmentVariable("TWP_MANAGED_TLS");
        string? kill = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", null);
            Environment.SetEnvironmentVariable("TWP_MANAGED_TLS", "1");
            using var proxy = new ProxyServer(false, false, false);
            Assert.IsTrue(proxy.UseManagedTlsStack);
            Assert.IsTrue(proxy.UseManagedQuicStack);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TWP_MANAGED_TLS", previous);
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", kill);
        }
    }

    [TestMethod]
    public void UpstreamFingerprintFailsClosed()
    {
        using var off = new ProxyServer(false, false, false);
        off.UseManagedTlsStack = false;
        var profile = new ClusterHttpClientConfig { Fingerprint = "chrome" };
        ManagedStackRequiredException denied = Assert.ThrowsExactly<ManagedStackRequiredException>(
            () => off.RejectUpstreamFingerprint(profile));
        StringAssert.Contains(denied.Message, "UseManagedTlsStack");
        StringAssert.Contains(denied.Message, ManagedStackRequiredException.Reason);

        using var on = new ProxyServer(false, false, false);
        on.UseManagedTlsStack = true;
        NotSupportedException builtIn = Assert.ThrowsExactly<NotSupportedException>(
            () => on.RejectUpstreamFingerprint(profile));
        StringAssert.Contains(builtIn.Message, "built-in hello");
        on.RejectUpstreamFingerprint(null);
    }

    [TestMethod]
    public async Task ADifferentValueAfterStartThrowsAndTheSameValueDoesNot()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.UseManagedTlsStack = false;
        proxy.UseManagedQuicStack = false;
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.IsFalse(proxy.UseManagedTlsStack);
            Assert.IsFalse(proxy.UseManagedQuicStack);
            proxy.UseManagedTlsStack = false;
            proxy.UseManagedQuicStack = false;

            InvalidOperationException tls = Assert.ThrowsExactly<InvalidOperationException>(() => proxy.UseManagedTlsStack = true);
            StringAssert.Contains(tls.Message, nameof(ProxyServer.UseManagedTlsStack));
            InvalidOperationException quic = Assert.ThrowsExactly<InvalidOperationException>(() => proxy.UseManagedQuicStack = true);
            StringAssert.Contains(quic.Message, nameof(ProxyServer.UseManagedQuicStack));
            Assert.IsFalse(proxy.UseManagedTlsStack);
            Assert.IsFalse(proxy.UseManagedQuicStack);
        }
        finally
        {
            await proxy.StopAsync();
        }

        proxy.UseManagedTlsStack = true;
        proxy.UseManagedQuicStack = true;
        Assert.IsTrue(proxy.UseManagedTlsStack);
        Assert.IsTrue(proxy.UseManagedQuicStack);
    }

    [TestMethod]
    public void ChromeFingerprintIsOnUnlessTheEnvironmentOptsOut()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT", null);
            using var on = new ProxyServer(false, false, false);
            Assert.IsTrue(on.UseChromeFingerprintForManagedTls);
            TlsStreamOptions? options = on.ManagedTlsOptions();
            Assert.IsNotNull(options);
            Assert.AreSame(TlsFingerprintProfiles.Chrome, options.FingerprintProfile);
            Assert.IsFalse(options.AllowManagedStackUnderFips);

            on.UseChromeFingerprintForManagedTls = false;
            Assert.IsNull(on.ManagedTlsOptions());
            on.AllowManagedStackUnderFips = true;
            on.UseChromeFingerprintForManagedTls = true;
            TlsStreamOptions? both = on.ManagedTlsOptions();
            Assert.IsNotNull(both);
            Assert.IsTrue(both.AllowManagedStackUnderFips);
            Assert.AreSame(TlsFingerprintProfiles.Chrome, both.FingerprintProfile);

            Environment.SetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT", "0");
            using var off = new ProxyServer(false, false, false);
            Assert.IsFalse(off.UseChromeFingerprintForManagedTls);
            Assert.IsNull(off.ManagedTlsOptions());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT", previous);
        }
    }

    [TestMethod]
    public void LegacyCipherSignalsAreCachedAndOtherHandshakeFailuresAreNot()
    {
        Assert.IsTrue(TcpConnectionFactory.IsLegacyCipherFailure(new TlsUnsupportedCipherException(0xC013)));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(
            new IOException("The remote party sent TLS alert 40.", new TlsAlertException(40, sent: false))));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new TlsAlertException(40, sent: true)));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new TlsAlertException(42, sent: false)));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new TlsAlertException(120, sent: false)));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(
            new AuthenticationException("The remote certificate was rejected by the provided RemoteCertificateValidationCallback.")));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new TimeoutException("The handshake timed out.")));
        Assert.IsFalse(TcpConnectionFactory.IsLegacyCipherFailure(new IOException("An existing connection was forcibly closed.")));
    }

    [TestMethod]
    public async Task TheFipsOverrideFreezesAfterStart()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.AllowManagedStackUnderFips = true;
        proxy.UseManagedTlsStack = true;
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.IsTrue(proxy.AllowManagedStackUnderFips);
            proxy.AllowManagedStackUnderFips = true;
            Assert.ThrowsExactly<InvalidOperationException>(() => proxy.AllowManagedStackUnderFips = false);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    [TestMethod]
    public async Task TheManagedDialResolvesAnAddressLiteral()
    {
        IPEndPoint resolved = await QuicConnectionFactory.ResolveRemoteAsync(
            new DnsEndPoint("127.0.0.1", 443), CancellationToken.None);

        Assert.AreEqual(IPAddress.Loopback, resolved.Address);
        Assert.AreEqual(443, resolved.Port);

        IPEndPoint kept = await QuicConnectionFactory.ResolveRemoteAsync(
            new IPEndPoint(IPAddress.IPv6Loopback, 443), CancellationToken.None);
        Assert.AreEqual(IPAddress.IPv6Loopback, kept.Address);
    }

    private sealed class WindowsFipsProbe : IFipsProbe
    {
        public bool IsWindows => true;

        public bool IsLinux => false;

        public bool IsMacOs => false;

        public int? WindowsEnabled => 1;

        public string? LinuxFile => null;
    }
}
