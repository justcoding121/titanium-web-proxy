#pragma warning disable CA1416 // The test names the BCL QUIC options type. It does not open a connection.
using System;
using System.Net;
using System.Net.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;
using Titanium.Tls;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     The proxy's configured ClientHello profile reaches the managed QUIC dial. The platform
///     <see cref="System.Net.Quic.QuicClientConnectionOptions" /> has no fingerprint setting, so the factory
///     applies it to the managed options after the adapter copies the platform fields.
/// </summary>
[TestClass]
public sealed class QuicConnectionFactoryFingerprintTests
{
    [TestMethod]
    public void ManagedOptionsCarryTheConfiguredProfile()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT", null);
            using var proxy = new ProxyServer(false, false, false);
            Assert.IsTrue(proxy.UseChromeFingerprintForManagedTls, "the profile is on by default");

            var factory = new QuicConnectionFactory(proxy);
            ManagedQuicClientConnectionOptions managed = factory.ManagedOptions(Platform());

            Assert.AreSame(TlsFingerprintProfiles.Chrome, managed.FingerprintProfile);
            Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 8443), managed.RemoteEndPoint);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT", previous);
        }
    }

    [TestMethod]
    public void TheProfileSwitchIsHonoured()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.UseChromeFingerprintForManagedTls = false;
        var factory = new QuicConnectionFactory(proxy);

        Assert.IsNull(factory.ManagedOptions(Platform()).FingerprintProfile);
        Assert.IsNull(proxy.ManagedFingerprintProfile());
        // The TCP path drops the captured hello too, while still carrying session tickets.
        TlsStreamOptions? options = proxy.ManagedTlsOptions();
        Assert.IsNotNull(options);
        Assert.IsNull(options.FingerprintProfile);
        Assert.IsNotNull(options.Tickets);
    }

    [TestMethod]
    public void ManagedOptionsRejectANullPlatformOptions()
    {
        using var proxy = new ProxyServer(false, false, false);
        var factory = new QuicConnectionFactory(proxy);
        Assert.ThrowsExactly<ArgumentNullException>(() => factory.ManagedOptions(null!));
    }

    private static System.Net.Quic.QuicClientConnectionOptions Platform() =>
        new()
        {
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 8443),
            LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost" },
        };
}
#pragma warning restore CA1416
