#pragma warning disable TWP001

using System;
using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class ExplicitHttp3EndpointTests
{
    [TestMethod]
    public void ExplicitProxyEndPoint_Http3Defaults_AreOff()
    {
        var ep = new ExplicitProxyEndPoint(IPAddress.Loopback, 8080, true);

        Assert.AreEqual("localhost", ep.GenericCertificateName);
        Assert.IsFalse(ep.EnableHttp3);
        Assert.IsNull(ep.AltSvc);
        Assert.AreEqual(100, ep.MaxInboundBidirectionalStreams);
        Assert.AreEqual(3, ep.MaxInboundUnidirectionalStreams);
        Assert.AreEqual(TimeSpan.FromSeconds(30), ep.HandshakeTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(60), ep.IdleTimeout);
        Assert.IsTrue(ep.DecryptSsl);
    }

    [TestMethod]
    public void ExplicitProxyEndPoint_UnidirectionalStreams_ClampedToAtLeastThree()
    {
        var ep = new ExplicitProxyEndPoint(IPAddress.Loopback, 8080, false);
        ep.MaxInboundUnidirectionalStreams = 1;
        Assert.AreEqual(3, ep.MaxInboundUnidirectionalStreams);
        ep.MaxInboundUnidirectionalStreams = 8;
        Assert.AreEqual(8, ep.MaxInboundUnidirectionalStreams);
    }

    [TestMethod]
    public void ExplicitQuicProxyEndPoint_IsUdpOnlyAndDecryptFollowsTheConstructor()
    {
        var decrypting = new ExplicitQuicProxyEndPoint(IPAddress.Loopback, 4433, true);
        var anyPort = new ExplicitQuicProxyEndPoint(9443);
        var addressOnly = new ExplicitQuicProxyEndPoint(IPAddress.Loopback, 9444);
        var relaying = new ExplicitQuicProxyEndPoint(0, false);

        Assert.IsInstanceOfType(decrypting, typeof(ExplicitProxyEndPoint));
        Assert.IsTrue(decrypting.EnableHttp3);
        Assert.IsTrue(decrypting.DecryptSsl);
        Assert.AreEqual("localhost", decrypting.GenericCertificateName);
        Assert.IsTrue(anyPort.EnableHttp3);
        Assert.IsTrue(anyPort.DecryptSsl);
        Assert.AreEqual(IPAddress.Any, anyPort.IpAddress);
        Assert.AreEqual(9443, anyPort.Port);
        Assert.IsTrue(addressOnly.EnableHttp3);
        Assert.AreEqual(IPAddress.Loopback, addressOnly.IpAddress);
        Assert.IsTrue(relaying.EnableHttp3);
        Assert.IsFalse(relaying.DecryptSsl);
        Assert.AreEqual(IPAddress.Any, relaying.IpAddress);
    }

    [TestMethod]
    public void ShouldHandleExplicitHttp3Connect_AdmitsClassicConnectAndOptInConnectTcp()
    {
        using var proxy = new ProxyServer();
        var explicitEp = new ExplicitProxyEndPoint(IPAddress.Loopback, 8080, true);
        var quicEp = new ExplicitQuicProxyEndPoint(IPAddress.Loopback, 4433);
        var transparent = new TransparentProxyEndPoint(IPAddress.Loopback, 443, true);

        Assert.IsTrue(proxy.ShouldHandleExplicitHttp3Connect(explicitEp, "CONNECT", null));
        Assert.IsTrue(proxy.ShouldHandleExplicitHttp3Connect(quicEp, "CONNECT", null));
        Assert.IsFalse(proxy.ShouldHandleExplicitHttp3Connect(explicitEp, "GET", null));
        Assert.IsFalse(proxy.ShouldHandleExplicitHttp3Connect(transparent, "CONNECT", null));
        Assert.IsFalse(proxy.ShouldHandleExplicitHttp3Connect(explicitEp, "CONNECT", "connect-tcp"));

        explicitEp.AcceptConnectTcp = true;
        Assert.IsTrue(proxy.ShouldHandleExplicitHttp3Connect(explicitEp, "CONNECT", "connect-tcp"));
        Assert.IsFalse(proxy.ShouldHandleExplicitHttp3Connect(explicitEp, "CONNECT", "websocket"));
    }

    [TestMethod]
    public void ExplicitAltSvc_DefaultsOff_AndSeparateUdpPortIsAdvertised()
    {
        var silent = new ExplicitProxyEndPoint(IPAddress.Loopback, 8080, true);
        Assert.IsNull(silent.AltSvc);
        Assert.IsFalse(silent.AdvertisesClientAltSvc);

        var linked = new ExplicitQuicProxyEndPoint(IPAddress.Parse("192.0.2.10"), 4433, true);
        var backed = new ExplicitProxyEndPoint(IPAddress.Loopback, 8080, true)
        {
            AltSvc = new AltSvcOptions { Enabled = true },
            Http3AltSvcEndPoint = linked,
        };
        Assert.IsTrue(backed.AdvertisesClientAltSvc);
        Assert.AreEqual("h3=\"192.0.2.10:4433\"; ma=86400", backed.ClientAltSvcValue);

        backed.AltSvc = new AltSvcOptions { Enabled = true, Host = "h3.example", Port = 443 };
        Assert.AreEqual("h3=\"h3.example:443\"; ma=86400", backed.ClientAltSvcValue);
    }

    [TestMethod]
    public void Start_ThrowsWhenAltSvcIsEnabledWithoutUdpBacking()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false, machineTrustRootCertificate: false, trustRootCertificateAsAdmin: false);
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            AltSvc = new AltSvcOptions { Enabled = true },
        });

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => proxy.Start(changeSystemProxySettings: false));
        StringAssert.Contains(ex.Message, "AltSvc");
        StringAssert.Contains(ex.Message, "EnableHttp3");
    }

    [TestMethod]
    public void Start_AllowsAltSvcWhenABackingUdpPortIsConfigured()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false, machineTrustRootCertificate: false, trustRootCertificateAsAdmin: false);
        var ep = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            AltSvc = new AltSvcOptions { Enabled = true, Port = 4433 },
        };
        proxy.AddEndPoint(ep);
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            Assert.AreEqual("h3=\":4433\"; ma=86400", ep.ClientAltSvcValue);
        }
        finally
        {
            proxy.Stop();
        }
    }
}
