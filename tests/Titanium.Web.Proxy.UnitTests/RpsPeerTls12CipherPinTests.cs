using System;
using System.Collections.Generic;
using System.Net.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class RpsPeerTls12CipherPinTests
{
    private const string Tls12CipherName = "ECDHE-RSA-AES128-GCM-SHA256";

    [TestMethod]
    public void NginxPeerPinsTls12AndTls13ToAes128Gcm()
    {
        Assert.AreEqual("TLS_AES_128_GCM_SHA256", NginxHost.Tls13CipherSuite);
        Assert.AreEqual(Tls12CipherName, NginxHost.Tls12CipherSuite);
        var pins = NginxHost.TlsPins;
        StringAssert.Contains(pins, "ssl_conf_command Ciphersuites TLS_AES_128_GCM_SHA256");
        StringAssert.Contains(pins, "proxy_ssl_conf_command Ciphersuites TLS_AES_128_GCM_SHA256");
        StringAssert.Contains(pins, $"ssl_ciphers {Tls12CipherName}");
        StringAssert.Contains(pins, $"proxy_ssl_ciphers {Tls12CipherName}");
    }

    [TestMethod]
    public void HaproxyPeerPinsTls12AndTls13ToAes128Gcm()
    {
        Assert.AreEqual("TLS_AES_128_GCM_SHA256", HaproxyHost.Tls13CipherSuite);
        Assert.AreEqual(Tls12CipherName, HaproxyHost.Tls12CipherSuite);
        var defaults = HaproxyHost.GlobalDefaults();
        StringAssert.Contains(defaults, "ssl-default-bind-ciphersuites TLS_AES_128_GCM_SHA256");
        StringAssert.Contains(defaults, "ssl-default-server-ciphersuites TLS_AES_128_GCM_SHA256");
        StringAssert.Contains(defaults, $"ssl-default-bind-ciphers {Tls12CipherName}");
        StringAssert.Contains(defaults, $"ssl-default-server-ciphers {Tls12CipherName}");
    }

    [TestMethod]
    public void EnvoyPeerPinsTls12AndTls13ToAes128Gcm()
    {
        Assert.AreEqual("TLS_AES_128_GCM_SHA256", EnvoyHost.Tls13CipherSuite);
        Assert.AreEqual(Tls12CipherName, EnvoyHost.Tls12CipherSuite);
        StringAssert.Contains(EnvoyHost.Tls13CipherList, "TLS_AES_128_GCM_SHA256");
        StringAssert.Contains(EnvoyHost.Tls13CipherList, Tls12CipherName);
    }

    [TestMethod]
    public void ManagedNetPeerPinsTls12Aes128GcmAndClientOffersIt()
    {
        Assert.AreEqual(TlsCipherSuite.TLS_AES_128_GCM_SHA256, YarpProxyHost.Tls13CipherSuite);
        Assert.AreEqual(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, YarpProxyHost.Tls12CipherSuite);
        CollectionAssert.AreEqual(
            new[] { TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 },
            new List<TlsCipherSuite>(YarpProxyHost.PinnedCipherSuites(tls12: true)));
        CollectionAssert.AreEqual(
            new[] { TlsCipherSuite.TLS_AES_128_GCM_SHA256 },
            new List<TlsCipherSuite>(YarpProxyHost.PinnedCipherSuites(tls12: false)));

        Assert.AreEqual(!OperatingSystem.IsWindows(), YarpProxyHost.PinsCipherSuitesOnServer,
            "Schannel has no per-listener cipher suite policy on Windows");
        CollectionAssert.AreEqual(
            new[] { (ushort)TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 },
            EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTls12NewConnection()));
        CollectionAssert.AreEqual(
            new[] { (ushort)TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 },
            EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTls12KeepAlive()));
        Assert.IsNull(EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.ForTlsNewConnection()),
            "TLS 1.3 arms keep the engine defaults");
    }

    [TestMethod]
    public void Tls12RequestedAppliesThePinToEveryPeerHost()
    {
        string? previous = Environment.GetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, "1");

            Assert.AreEqual("TLSv1.2", NginxHost.ServerTlsProtocols);
            StringAssert.Contains(HaproxyHost.BindTlsOptions, "ssl-min-ver TLSv1.2");
            StringAssert.Contains(HaproxyHost.BindTlsOptions, "ssl-max-ver TLSv1.2");
            Assert.AreEqual("TLSv1_2", EnvoyHost.DownstreamTlsVersion);
            CollectionAssert.AreEqual(
                new[] { TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 },
                new List<TlsCipherSuite>(YarpProxyHost.PinnedCipherSuites(tls12: TitaniumCliHost.Tls12Requested)));
            Assert.IsTrue(EmbeddedLoadGenerator.UsesTls12(WorkloadOptions.TinyGet),
                "--tls12 must pin the client offer even on a TLS 1.3-shaped workload");
        }
        finally
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, previous);
        }
    }

    [TestMethod]
    public void DefaultRunKeepsTls13Protocols()
    {
        string? previous = Environment.GetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, null);

            Assert.AreEqual("TLSv1.3", NginxHost.ServerTlsProtocols);
            Assert.AreEqual("ssl-min-ver TLSv1.3", HaproxyHost.BindTlsOptions);
            Assert.AreEqual("TLSv1_3", EnvoyHost.DownstreamTlsVersion);
            Assert.IsNull(EmbeddedLoadGenerator.ClientCipherSuitesFor(WorkloadOptions.TinyGet));
        }
        finally
        {
            Environment.SetEnvironmentVariable(TitaniumCliHost.Tls12EnvironmentVariable, previous);
        }
    }
}
