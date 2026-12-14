using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Options;

#pragma warning disable TWP001

namespace Titanium.Cli.Tests;

[TestClass]
public class ServerConfigApplierTests
{
    [TestMethod]
    public void Apply_BlockLoopbackDestinations_Omitted_LeavesFalse()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.IsFalse(proxy.BlockLoopbackDestinations);
        ServerConfigApplier.Apply(proxy, new ServerConfig());
        Assert.IsFalse(proxy.BlockLoopbackDestinations);
    }

    [TestMethod]
    public void Apply_BlockLoopbackDestinations_True_SetsOnlyLoopbackFlag()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig { BlockLoopbackDestinations = true });

        Assert.IsTrue(proxy.BlockLoopbackDestinations);
        Assert.IsFalse(proxy.BlockPrivateNetworkDestinations);
    }

    [TestMethod]
    public void Apply_PublicFacingPlusBlockLoopback_KeepsCoarseFlag()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Profile = "PublicFacing",
            BlockLoopbackDestinations = true,
        });

        Assert.IsTrue(proxy.BlockPrivateNetworkDestinations);
        Assert.IsTrue(proxy.BlockLoopbackDestinations);
    }

    [TestMethod]
    public void Apply_ListenerTlsPolicy_Omitted_LeavesTheEngineDefaults()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig { Tls = new TlsConfig() });

        Assert.AreEqual(SslProtocols.None, proxy.ListenerMinimumSslProtocol);
        Assert.IsNull(proxy.ListenerCipherSuites);
        Assert.IsFalse(proxy.OcspStapling);
    }

    [TestMethod]
    public void Apply_ListenerTlsPolicy_SetsMinimumSuitesAndStapling()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Tls = new TlsConfig
            {
                MinVersion = "Tls13",
                CipherSuites = ["TLS_AES_256_GCM_SHA384"],
                OcspStapling = true,
            },
        });

        Assert.AreEqual(SslProtocols.Tls13, proxy.ListenerMinimumSslProtocol);
        CollectionAssert.AreEqual(new[] { System.Net.Security.TlsCipherSuite.TLS_AES_256_GCM_SHA384 }, proxy.ListenerCipherSuites!.ToArray());
        Assert.IsTrue(proxy.OcspStapling);
    }
    [TestMethod]
    public void Apply_NullServer_IsNoOp()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var before = proxy.EnableHttp2;
        ServerConfigApplier.Apply(proxy, null);
        Assert.AreEqual(before, proxy.EnableHttp2);
    }

    [TestMethod]
    public void Apply_PublicFacingProfile_SetsAdmissionAndTimeouts()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig { Profile = "PublicFacing" });

        Assert.AreEqual(ProxyProfile.PublicFacing, proxy.Profile);
        Assert.IsTrue(proxy.BlockPrivateNetworkDestinations);
        Assert.AreEqual(10_000, proxy.MaxConcurrentClientConnections);
        Assert.IsTrue(proxy.ClientHeaderTimeoutSeconds > 0);
        Assert.IsTrue(proxy.RequestTimeoutSeconds > 0);
    }

    [TestMethod]
    public void Apply_TimeoutOverlays_AfterProfile()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Profile = "PublicFacing",
            Timeouts = new TimeoutsConfig
            {
                ClientHeaderTimeoutSeconds = 5,
                RequestTimeoutSeconds = 90,
            },
        });

        Assert.AreEqual(5, proxy.ClientHeaderTimeoutSeconds);
        Assert.AreEqual(90, proxy.RequestTimeoutSeconds);
        Assert.IsTrue(proxy.BlockPrivateNetworkDestinations);
    }

    [TestMethod]
    public void Apply_ManagedStack_UmbrellaAndPerProtocolOverride()
    {
        using var untouched = new ProxyServer(userTrustRootCertificate: false);
        untouched.UseManagedTlsStack = true;
        ServerConfigApplier.Apply(untouched, new ServerConfig());
        Assert.IsTrue(untouched.UseManagedTlsStack);
        Assert.IsTrue(untouched.UseManagedQuicStack);

        using var both = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(both, new ServerConfig { ManagedStack = true });
        Assert.IsTrue(both.UseManagedTlsStack);
        Assert.IsTrue(both.UseManagedQuicStack);

        using var tlsOff = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(tlsOff, new ServerConfig { ManagedStack = true, ManagedTls = false });
        Assert.IsFalse(tlsOff.UseManagedTlsStack);
        Assert.IsTrue(tlsOff.UseManagedQuicStack);

        using var quicOnly = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(quicOnly, new ServerConfig { ManagedQuic = true });
        Assert.IsTrue(quicOnly.UseManagedTlsStack);
        Assert.IsTrue(quicOnly.UseManagedQuicStack);

        using var keptOff = new ProxyServer(userTrustRootCertificate: false);
        keptOff.UseManagedTlsStack = false;
        ServerConfigApplier.Apply(keptOff, new ServerConfig { ManagedQuic = true });
        Assert.IsFalse(keptOff.UseManagedTlsStack);
        Assert.IsTrue(keptOff.UseManagedQuicStack);

        using var fips = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(fips, new ServerConfig { ManagedStackFipsOverride = true });
        Assert.IsTrue(fips.AllowManagedStackUnderFips);
        Assert.IsTrue(fips.UseManagedTlsStack);
    }

    [TestMethod]
    public void Apply_EnableHttp2False()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.IsTrue(proxy.EnableHttp2);
        ServerConfigApplier.Apply(proxy, new ServerConfig { EnableHttp2 = false });
        Assert.IsFalse(proxy.EnableHttp2);
    }

    [TestMethod]
    public void Apply_ProtocolFlags_TimeoutsPoolingLimitsPolicyTlsUpstreamAndCerts()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            EnableHttp3 = false,
            EnableRfc8441 = false,
            EnableQpackDynamicTable = false,
            EnableHttpsSvcbDnsDiscovery = false,
            Enable100ContinueBehaviour = true,
            CompatibilityMode100Continue = true,
            EnableWinAuth = false,
            OriginHttpVersionPolicy = "NormalizeToHttp11",
            ViaHeaderPseudonym = "twp-test",
            BlockPrivateNetworkDestinations = true,
            CheckCertificateRevocation = "Offline",
            DnsServerEndPoint = "8.8.8.8:53",
            Timeouts = new TimeoutsConfig
            {
                ConnectionTimeOutSeconds = 11,
                ConnectTimeOutSeconds = 12,
                ClientHeaderTimeoutSeconds = 13,
                ResponseHeaderTimeoutSeconds = 14,
                IdleReadTimeoutSeconds = 15,
                IdleWriteTimeoutSeconds = 16,
                RequestTimeoutSeconds = 17,
                NetworkFailureRetryAttempts = 3,
            },
            Pooling = new PoolingConfig
            {
                EnableConnectionPool = true,
                EnableTcpServerConnectionPrefetch = false,
                EnableIpv6UnreachableSoftSkip = true,
                MaxCachedConnections = 9,
                MaxConcurrentHttp11HttpsOriginCreates = 4,
                MaxConcurrentClientConnections = 123,
                NoDelay = true,
                ClientNoDelay = false,
                OriginNoDelay = true,
                EnableTcpKeepAlive = true,
                TcpTimeWaitSeconds = 30,
                ListenerBackLog = 64,
                ReuseSocket = true,
                ThreadPoolWorkerThread = 8,
            },
            Limits = new LimitsConfig
            {
                MaxHeaderLineBytes = 2048,
                MaxHeaderCount = 50,
                MaxHeaderAggregateBytes = 8192,
                MaxEncodedBodyBytes = 1_000_000,
                MaxDecodedBodyBytes = 2_000_000,
                MaxDecompressionRatio = 12.5,
                MaxConcurrentClients = 40,
                MaxConcurrentStreamsPerConnection = 20,
                MaxPeerInitiatedIncompleteStreamResets = 7,
                MaxOpenHeaderBlockFrames = 5,
                MaxOpenHeaderBlockDurationSeconds = 9,
                ConnectionPoolingEnabled = true,
                MaxCachedConnectionsPerHost = 6,
                MaxOriginHttp2ConnectionsPerAuthority = 3,
                MaxOriginQuicConnectionsPerAuthority = 2,
                MaxCertificateCacheEntries = 100,
                MaxCertificateDiskCacheEntries = 50,
                MaxBufferedBodyBytes = 4096,
                MaxDecodedHeaderListBytes = 1024,
                MaxWebSocketFramePayloadBytes = 65536,
            },
            PolicyModes = new PolicyModesConfig
            {
                BodyBudget = "Observe",
                DecompressionRatio = "Enforce",
                HeaderLimits = "Observe",
                AdmissionControl = "Enforce",
                Http2AbuseBudget = "Disabled",
                AllowAmbiguousFraming = true,
            },
            Tls = new TlsConfig
            {
                SupportedSslProtocols = ["Tls12", "Tls13"],
                SupportedServerSslProtocols = ["Tls13"],
            },
            Upstream = new UpstreamConfig
            {
                ForwardToUpstreamGateway = true,
                UpstreamProxyConfigurationScript = "https://example.test/proxy.pac",
                HttpProxy = new ExternalProxyConfig
                {
                    HostName = "proxy.example",
                    Port = 8080,
                    UserName = "u",
                    Password = "p",
                    ProxyType = "Http",
                    BypassLocalhost = true,
                    ProxyDnsRequests = true,
                    NextHop = new ExternalProxyConfig
                    {
                        HostName = "next.example",
                        Port = 1080,
                        ProxyType = "Socks5",
                    },
                },
                HttpsProxy = new ExternalProxyConfig
                {
                    HostName = "secure-proxy.example",
                    Port = 8443,
                    ProxyType = "Http",
                },
                UpStreamEndPoint = "0.0.0.0:0",
                UpStreamEndPointIPv4 = "127.0.0.1:0",
                UpStreamEndPointIPv6 = "[::1]:0",
            },
            CertificateManager = new CertificateManagerConfig
            {
                CertificateEngine = "BouncyCastle",
                LeafCertificateKeyAlgorithm = "Rsa2048",
                PfxFilePath = "certs/root.pfx",
                PfxPassword = "secret",
                OverwritePfxFile = true,
                CertificateValidDays = 365,
                RootCertificateValidDays = 1234,
                CertificateGraceDays = 7,
                CertificateCacheTimeOutMinutes = 60,
                RootCertificateName = "TWP Test Root",
                RootCertificateIssuerName = "TWP Test Issuer",
                SaveFakeCertificates = true,
                DisableWildCardCertificates = true,
            },
        });

        Assert.IsFalse(proxy.EnableHttp3);
        Assert.IsFalse(proxy.EnableRfc8441);
        Assert.IsFalse(proxy.EnableQpackDynamicTable);
        Assert.IsFalse(proxy.EnableHttpsSvcbDnsDiscovery);
        Assert.IsTrue(proxy.Enable100ContinueBehaviour);
        Assert.IsTrue(proxy.CompatibilityMode100Continue);
        Assert.IsFalse(proxy.EnableWinAuth);
        Assert.AreEqual(OriginHttpVersionPolicy.NormalizeToHttp11, proxy.OriginHttpVersionPolicy);
        Assert.AreEqual("twp-test", proxy.ViaHeaderPseudonym);
        Assert.IsTrue(proxy.BlockPrivateNetworkDestinations);
        Assert.AreEqual(X509RevocationMode.Offline, proxy.CheckCertificateRevocation);
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53), proxy.DnsServerEndPoint);

        Assert.AreEqual(11, proxy.ConnectionTimeOutSeconds);
        Assert.AreEqual(12, proxy.ConnectTimeOutSeconds);
        Assert.AreEqual(13, proxy.ClientHeaderTimeoutSeconds);
        Assert.AreEqual(14, proxy.ResponseHeaderTimeoutSeconds);
        Assert.AreEqual(15, proxy.IdleReadTimeoutSeconds);
        Assert.AreEqual(16, proxy.IdleWriteTimeoutSeconds);
        Assert.AreEqual(17, proxy.RequestTimeoutSeconds);
        Assert.AreEqual(3, proxy.NetworkFailureRetryAttempts);

        Assert.IsTrue(proxy.EnableConnectionPool);
        Assert.IsFalse(proxy.EnableTcpServerConnectionPrefetch);
        Assert.IsTrue(proxy.EnableIpv6UnreachableSoftSkip);
        Assert.AreEqual(9, proxy.MaxCachedConnections);
        Assert.AreEqual(4, proxy.MaxConcurrentHttp11HttpsOriginCreates);
        Assert.AreEqual(123, proxy.MaxConcurrentClientConnections);
        Assert.IsTrue(proxy.NoDelay);
        Assert.IsFalse(proxy.ClientNoDelay);
        Assert.IsTrue(proxy.OriginNoDelay);
        Assert.IsTrue(proxy.EnableTcpKeepAlive);
        Assert.AreEqual(30, proxy.TcpTimeWaitSeconds);
        Assert.AreEqual(64, proxy.ListenerBackLog);
        Assert.IsTrue(proxy.ReuseSocket);
        Assert.AreEqual(8, proxy.ThreadPoolWorkerThread);

        Assert.AreEqual(2048, proxy.ResourceLimits.MaxHeaderLineBytes);
        Assert.AreEqual(3, proxy.ResourceLimits.MaxOriginHttp2ConnectionsPerAuthority);
        Assert.AreEqual(2, proxy.ResourceLimits.MaxOriginQuicConnectionsPerAuthority);
        Assert.AreEqual(50, proxy.ResourceLimits.MaxHeaderCount);
        Assert.AreEqual(4096, proxy.MaxBufferedBodyBytes);
        Assert.AreEqual(1024, proxy.MaxDecodedHeaderListBytes);
        Assert.AreEqual(65536, proxy.MaxWebSocketFramePayloadBytes);

        Assert.AreEqual(PolicyMode.Observe, proxy.PolicyModes[PolicyFamily.BodyBudget]);
        Assert.AreEqual(PolicyMode.Enforce, proxy.PolicyModes[PolicyFamily.DecompressionRatio]);
        Assert.IsTrue(proxy.PolicyModes.AllowAmbiguousFraming);

        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, proxy.SupportedSslProtocols);
        Assert.AreEqual(SslProtocols.Tls13, proxy.SupportedServerSslProtocols);

        Assert.IsTrue(proxy.ForwardToUpstreamGateway);
        Assert.AreEqual(new Uri("https://example.test/proxy.pac"), proxy.UpstreamProxyConfigurationScript);
        Assert.IsNotNull(proxy.UpStreamHttpProxy);
        Assert.AreEqual("proxy.example", proxy.UpStreamHttpProxy!.HostName);
        Assert.AreEqual(8080, proxy.UpStreamHttpProxy.Port);
        Assert.IsNotNull(proxy.UpStreamHttpProxy.NextHop);
        Assert.AreEqual(ExternalProxyType.Socks5, proxy.UpStreamHttpProxy.NextHop!.ProxyType);
        Assert.IsNotNull(proxy.UpStreamHttpsProxy);
        Assert.AreEqual(new IPEndPoint(IPAddress.Any, 0), proxy.UpStreamEndPoint);
        Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 0), proxy.UpStreamEndPointIPv4);
        Assert.AreEqual(new IPEndPoint(IPAddress.IPv6Loopback, 0), proxy.UpStreamEndPointIPv6);

        Assert.AreEqual(CertificateEngine.BouncyCastle, proxy.CertificateManager.CertificateEngine);
        Assert.AreEqual(CertificateKeyAlgorithm.Rsa2048, proxy.CertificateManager.LeafCertificateKeyAlgorithm);
        Assert.AreEqual("certs/root.pfx", proxy.CertificateManager.PfxFilePath);
        Assert.AreEqual("secret", proxy.CertificateManager.PfxPassword);
        Assert.IsTrue(proxy.CertificateManager.OverwritePfxFile);
        Assert.AreEqual(365, proxy.CertificateManager.CertificateValidDays);
        Assert.AreEqual(1234, proxy.CertificateManager.RootCertificateValidDays);
        Assert.AreEqual(7, proxy.CertificateManager.CertificateGraceDays);
        Assert.AreEqual(60, proxy.CertificateManager.CertificateCacheTimeOutMinutes);
        Assert.AreEqual("TWP Test Root", proxy.CertificateManager.RootCertificateName);
        Assert.AreEqual("TWP Test Issuer", proxy.CertificateManager.RootCertificateIssuerName);
        Assert.IsTrue(proxy.CertificateManager.SaveFakeCertificates);
        Assert.IsTrue(proxy.CertificateManager.DisableWildCardCertificates);
    }

    [TestMethod]
    public void TryParseSslProtocols_OrsFlags()
    {
        Assert.IsTrue(ServerConfigApplier.TryParseSslProtocols(["Tls12", "Tls13"], out var protocols));
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, protocols);
    }

    [TestMethod]
    public void TryParseSslProtocols_Invalid_ReturnsFalse()
    {
        Assert.IsFalse(ServerConfigApplier.TryParseSslProtocols(["Tls12", "Nope"], out var protocols));
        Assert.AreEqual(SslProtocols.None, protocols);
    }

    [TestMethod]
    public void TryParseEndPoint_IPv4()
    {
        Assert.IsTrue(ServerConfigApplier.TryParseEndPoint("127.0.0.1:53", out var ep));
        Assert.AreEqual(53, ep.Port);
        Assert.AreEqual(IPAddress.Loopback, ep.Address);
    }

    [TestMethod]
    public void TryParseEndPoint_IPv6Bracketed()
    {
        Assert.IsTrue(ServerConfigApplier.TryParseEndPoint("[::1]:443", out var ep));
        Assert.AreEqual(443, ep.Port);
        Assert.AreEqual(IPAddress.IPv6Loopback, ep.Address);
    }

    [TestMethod]
    public void TryParseEndPoint_Invalid_ReturnsFalse()
    {
        Assert.IsFalse(ServerConfigApplier.TryParseEndPoint("not-an-endpoint", out _));
        Assert.IsFalse(ServerConfigApplier.TryParseEndPoint("", out _));
    }

    [TestMethod]
    public void CreateSystemProxySettings_OmittedBypass_MergesFactoryIdentity()
    {
        var settings = ServerConfigApplier.CreateSystemProxySettings(new ServerConfig());
        Assert.IsTrue(settings.BypassRules.Contains("login.live.com"));
        Assert.IsTrue(settings.ProxyLoopback);
    }

    [TestMethod]
    public void CreateSystemProxySettings_PresentBypass_ReplaceOmitsRemovedIdentity()
    {
        var withoutLive = MitmExclusionDefaults.SystemProxyBypassRules
            .Where(r => r != "login.live.com")
            .ToList();
        var settings = ServerConfigApplier.CreateSystemProxySettings(new ServerConfig
        {
            SystemProxyBypassHosts = withoutLive,
            ProxyLoopback = false,
        });
        Assert.IsFalse(settings.BypassRules.Contains("login.live.com"));
        Assert.IsFalse(settings.ProxyLoopback);
        Assert.AreEqual(withoutLive.Count, settings.BypassRules.Count);
    }

    [TestMethod]
    public void CreateSystemProxySettings_EmptyBypassList_ReplaceIsEmpty()
    {
        var settings = ServerConfigApplier.CreateSystemProxySettings(new ServerConfig
        {
            SystemProxyBypassHosts = [],
        });
        Assert.AreEqual(0, settings.BypassRules.Count);
    }

    [TestMethod]
    public void ApplyIgnoreServerCertificateErrorsAfterListeners_DefaultsTrueForExplicitDecrypt()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true));
        ServerConfigApplier.ApplyIgnoreServerCertificateErrorsAfterListeners(proxy, server: null);
        Assert.IsTrue(proxy.IgnoreServerCertificateErrors);
    }

    [TestMethod]
    public void ApplyIgnoreServerCertificateErrorsAfterListeners_ConfigFalseWins()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true));
        ServerConfigApplier.ApplyIgnoreServerCertificateErrorsAfterListeners(
            proxy, new ServerConfig { IgnoreServerCertificateErrors = false });
        Assert.IsFalse(proxy.IgnoreServerCertificateErrors);
    }

    [TestMethod]
    public void PartialLimitsOverlay_PreservesEveryResourceLimitProperty()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.Profile = ProxyProfile.PublicFacing;
        var before = proxy.ResourceLimits;

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Limits = new LimitsConfig { MaxHeaderCount = 400 },
        });

        Assert.AreEqual(400, proxy.ResourceLimits.MaxHeaderCount);
        foreach (var property in typeof(ProxyResourceLimits).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.GetMethod is null || property.GetIndexParameters().Length > 0)
                continue;
            if (property.Name == nameof(ProxyResourceLimits.MaxHeaderCount))
                continue;
            Assert.AreEqual(property.GetValue(before), property.GetValue(proxy.ResourceLimits), property.Name);
        }
    }

    [TestMethod]
    public void PartialPolicyModes_UnderPublicFacing_KeepsHttp1ReplaySafetyEnforce()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.Profile = ProxyProfile.PublicFacing;
        Assert.AreEqual(PolicyMode.Enforce, proxy.PolicyModes[PolicyFamily.Http1ReplaySafety]);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            PolicyModes = new PolicyModesConfig { BodyBudget = "Observe" },
        });

        Assert.AreEqual(PolicyMode.Observe, proxy.PolicyModes[PolicyFamily.BodyBudget]);
        Assert.AreEqual(PolicyMode.Enforce, proxy.PolicyModes[PolicyFamily.Http1ReplaySafety]);
        Assert.IsFalse(proxy.PolicyModes.AllowAmbiguousFraming);
        foreach (PolicyFamily family in Enum.GetValues<PolicyFamily>())
        {
            if (family == PolicyFamily.BodyBudget)
                continue;
            Assert.AreEqual(PolicyMode.Enforce, proxy.PolicyModes[family], family.ToString());
        }
    }

    [TestMethod]
    public void ProfileThenExplicitOverride_OnLoadAndOnReload()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Profile = "PublicFacing",
            Limits = new LimitsConfig { MaxConcurrentStreamsPerConnection = 1000 },
            Timeouts = new TimeoutsConfig { RequestTimeoutSeconds = 5 },
        });

        Assert.IsTrue(proxy.BlockPrivateNetworkDestinations);
        Assert.AreEqual(1000, proxy.ResourceLimits.MaxConcurrentStreamsPerConnection);
        Assert.AreEqual(5, proxy.RequestTimeoutSeconds);
        Assert.AreEqual(PolicyMode.Enforce, proxy.PolicyModes[PolicyFamily.Http1ReplaySafety]);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Timeouts = new TimeoutsConfig { IdleReadTimeoutSeconds = 9 },
        });

        Assert.AreEqual(1000, proxy.ResourceLimits.MaxConcurrentStreamsPerConnection);
        Assert.AreEqual(9, proxy.IdleReadTimeoutSeconds);
        Assert.AreEqual(5, proxy.RequestTimeoutSeconds);
        Assert.IsTrue(proxy.BlockPrivateNetworkDestinations);
    }

    [TestMethod]
    public void Apply_IdentityTracingAndDecryptBypass_SurfaceOnTheProxy()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true));

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            ProxyAuthenticationRealm = "titanium-tests",
            RequestId = new RequestIdConfig { Enabled = true, Header = " " },
            Tracing = new TracingConfig { Enabled = true, Propagate = true },
            ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Set },
            RequestDecompression = new RequestDecompressionConfig { Enabled = true },
            EnableDecryptFailureBypass = true,
            DecryptFailureBypassTtlMinutes = 15,
            DecryptFailureBypassMaxEntries = 64,
            DecryptFailureBypassThreshold = 3,
            DecryptSkipHosts = ["skip.example"],
            DecryptOnlyHosts = ["only.example"],
        });

        Assert.AreEqual("titanium-tests", proxy.ProxyAuthenticationRealm);
        Assert.AreEqual("X-Request-Id", proxy.RequestIdHeader);
        Assert.IsTrue(proxy.TracingEnabled);
        Assert.IsTrue(proxy.PropagateTraceContext);
        Assert.IsNotNull(proxy.ForwardedHeaders);
        Assert.AreEqual(ForwardedHeaderAction.Set, proxy.ForwardedHeaders.XForwardedFor);
        Assert.IsTrue(proxy.RequestDecompression is { Enabled: true });
        Assert.IsTrue(proxy.EnableDecryptFailureBypass);
        Assert.AreEqual(TimeSpan.FromMinutes(15), proxy.DecryptFailureBypassTtl);
        Assert.AreEqual(64, proxy.DecryptFailureBypassMaxEntries);
        Assert.AreEqual(3, proxy.DecryptFailureBypassThreshold);
    }

    [TestMethod]
    public void Apply_LinuxTransport_SetsTheProxyAndLeavesAnOmittedValue()
    {
        using var omitted = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(omitted, new ServerConfig());
        Assert.AreEqual(LinuxTransportMode.Auto, omitted.LinuxTransport);
        Assert.AreEqual(4, omitted.IoUringShards);
        Assert.AreEqual(256, omitted.IoUringBuffers);

        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            LinuxTransport = "ioUring",
            IoUringShards = 8,
            IoUringBuffers = 512,
        });
        Assert.AreEqual(LinuxTransportMode.IoUring, proxy.LinuxTransport);
        Assert.AreEqual(8, proxy.IoUringShards);
        Assert.AreEqual(512, proxy.IoUringBuffers);
    }

    [TestMethod]
    public void OriginHttpVersionDefault_IsForwardingToAFixedOrigin_ForAReverseListener()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.AreEqual(OriginHttpVersionPolicy.PreserveClientVersion, proxy.OriginHttpVersionPolicy);

        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, new TwpConfig
        {
            Listeners = [new ListenerConfig { Port = 8080, ForwardHost = "127.0.0.1", ForwardPort = 9000 }],
        });

        Assert.AreEqual(OriginHttpVersionPolicy.NormalizeToHttp11, proxy.OriginHttpVersionPolicy);
    }

    [TestMethod]
    public void OriginHttpVersionDefault_PassthroughClusterListener_IsAlsoAReverseProxy()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, new TwpConfig
        {
            Listeners = [new ListenerConfig { Port = 8443, DecryptSsl = true, SniDefaultClusterId = "origin" }],
        });

        Assert.AreEqual(OriginHttpVersionPolicy.NormalizeToHttp11, proxy.OriginHttpVersionPolicy);
    }

    [TestMethod]
    public void OriginHttpVersionDefault_ExplicitOnlyListener_KeepsTheClientAuthority()
    {
        // No ForwardHost and no cluster routing: the client names its own destination, so it is also the
        // authority on the version it sends upstream. This is the embedded-proxy shape.
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, new TwpConfig
        {
            Listeners = [new ListenerConfig { Port = 8080 }],
        });

        Assert.AreEqual(OriginHttpVersionPolicy.PreserveClientVersion, proxy.OriginHttpVersionPolicy);
    }

    [TestMethod]
    public void OriginHttpVersionDefault_ExplicitPolicyWins()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, new TwpConfig
        {
            Server = new ServerConfig { OriginHttpVersionPolicy = "PreserveClientVersion" },
            Listeners = [new ListenerConfig { Port = 8080, ForwardHost = "127.0.0.1", ForwardPort = 9000 }],
        });

        Assert.AreEqual(OriginHttpVersionPolicy.PreserveClientVersion, proxy.OriginHttpVersionPolicy);
    }

    [TestMethod]
    public void OriginHttpVersionDefault_NoConfig_LeavesTheLibraryDefault()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(proxy, null);
        Assert.AreEqual(OriginHttpVersionPolicy.PreserveClientVersion, proxy.OriginHttpVersionPolicy);

        using var noListeners = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.ApplyOriginHttpVersionDefault(noListeners, new TwpConfig());
        Assert.AreEqual(OriginHttpVersionPolicy.PreserveClientVersion, noListeners.OriginHttpVersionPolicy);
    }

    [TestMethod]
    public void IsStandaloneReverseProxy_RequiresAForwardTargetOrClusterRoute()
    {
        Assert.IsTrue(ServerConfigApplier.IsStandaloneReverseProxy(new TwpConfig
        {
            Listeners = [new ListenerConfig { ForwardHost = "origin.internal" }],
        }));

        Assert.IsTrue(ServerConfigApplier.IsStandaloneReverseProxy(new TwpConfig
        {
            Listeners = [new ListenerConfig { SniDefaultClusterId = "origin" }],
        }));

        Assert.IsTrue(ServerConfigApplier.IsStandaloneReverseProxy(new TwpConfig
        {
            Listeners =
            [
                new ListenerConfig { Port = 8000 },
                new ListenerConfig { Port = 8080, ForwardHost = "origin.internal" },
            ],
        }));

        Assert.IsFalse(ServerConfigApplier.IsStandaloneReverseProxy(new TwpConfig
        {
            Listeners = [new ListenerConfig { Port = 8000 }],
        }));

        Assert.IsFalse(ServerConfigApplier.IsStandaloneReverseProxy(new TwpConfig()));
    }
}
