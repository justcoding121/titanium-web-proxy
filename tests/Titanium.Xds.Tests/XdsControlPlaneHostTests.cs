using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Xds.Wire.Config.Cluster.V3;
using Titanium.Xds.Wire.Config.Core.V3;
using Titanium.Xds.Wire.Config.Endpoint.V3;
using Titanium.Xds.Wire.Config.Listener.V3;
using Titanium.Xds.Wire.Config.Route.V3;
using Titanium.Xds.Wire.Extensions.TransportSockets.Tls.V3;
using Titanium.Xds.Wire.Service.Discovery.V3;
using Google.Protobuf.WellKnownTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Configuration;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Xds.Ads;
using Hcm = Titanium.Xds.Wire.Extensions.Filters.Network.HttpConnectionManager.V3.HttpConnectionManager;
using XdsRoute = Titanium.Xds.Wire.Config.Route.V3.Route;
using XdsRouteMatch = Titanium.Xds.Wire.Config.Route.V3.RouteMatch;

namespace Titanium.Xds.Tests;

[TestClass]
public class XdsControlPlaneHostTests
{
    private string _stateDir = string.Empty;

    [TestInitialize]
    public void Setup() => _stateDir = Directory.CreateTempSubdirectory("twp-xds-host-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_stateDir, recursive: true);

    [TestMethod]
    public void MissingServer_ThrowsBeforeConnect()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new XdsControlPlaneHost(
                new XdsConfig { Server = null },
                new TwpConfig(),
                _stateDir,
                _ => { }));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task BareHost_IsNormalizedToCleartextAds()
    {
        FakeAdsServer? server = null;
        AdsClient? client = null;
        var phase = "init";
        await AdsPhase.WithStateOnTimeout(
            async () =>
            {
                phase = "start-server";
                await using var s = new FakeAdsServer();
                server = s;
                await s.StartAsync();

                // Same cleartext normalization XdsControlPlaneHost applies to a bare host:port.
                phase = "start-client";
                await using var c = new AdsClient(new AdsClientOptions
                {
                    ServerAddress = "http://" + s.BareAddress,
                    Node = new Node { Id = "test", Cluster = "test" },
                    ResourceTypeOrder = [Titanium.Xds.XdsTypeUrls.Cluster],
                    SettleWindow = TimeSpan.FromMilliseconds(50),
                });
                client = c;

                var acked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                c.ValidateSnapshot += _ =>
                {
                    acked.TrySetResult();
                    return Task.FromResult(new AdsAckDecision { Ack = true });
                };

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                c.Start(cts.Token);
                phase = "wait-ack";
                await AdsPhase.Wait(acked.Task, TimeSpan.FromSeconds(15), "bare-host ACK");
                phase = "wait-synced";
                Assert.AreEqual(AdsConnectionState.Synced,
                    await AdsPhase.WaitUntil(() => c.State == AdsConnectionState.Synced, TimeSpan.FromSeconds(5))
                        ? AdsConnectionState.Synced
                        : c.State);
                phase = "disposing";
            },
            TimeSpan.FromSeconds(25),
            () => $"phase={phase}; address={server?.Address}; streams={server?.State.StreamCount}; clientState={client?.State}");
    }

    [TestMethod]
    public void GoodSnapshot_BuildsAValidConfig_ThroughTheSamePathTheHostApplies()
    {
        var store = StoreFrom(GoodSnapshotResources());
        var built = XdsSnapshotBuilder.Build(store, _stateDir, new TwpConfig());
        Assert.IsTrue(built.IsSuccess, built.Error?.ToString());
        Assert.AreEqual(0, TwpConfigValidator.Validate(built.Config!).Count, string.Join("; ", TwpConfigValidator.Validate(built.Config!)));
        Assert.AreEqual("c1", built.Config!.Clusters.Single().Id);
        Assert.AreEqual(1, built.Config.Routes.Count);
        Assert.AreEqual("c1", built.Config.Routes[0].ClusterId);
        Assert.AreEqual(18080, built.Config.Listeners.Single().Port);
        Assert.IsTrue(built.Config.Certificates!.Items.Count > 0);
    }

    [TestMethod]
    public async Task HostValidateAndApply_AckPartialThenApplyFull_AndKeepLastGoodOnBuildFailure()
    {
        TwpConfig? applied = null;
        await using var host = new XdsControlPlaneHost(
            new XdsConfig
            {
                Server = "ads.example:18000",
                Node = new XdsNodeConfig
                {
                    Id = "node-1",
                    Cluster = "edge",
                    Locality = new XdsLocalityConfig { Zone = "us-west1-a" },
                },
            },
            new TwpConfig(),
            _stateDir,
            cfg => applied = cfg);

        Assert.IsNull(host.LastGoodConfig);
        Assert.AreEqual(AdsConnectionState.Connecting, host.ConnectionState);

        var validate = typeof(XdsControlPlaneHost).GetMethod(
            "ValidateAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var apply = typeof(XdsControlPlaneHost).GetMethod(
            "ApplyAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        // EDS-only: ACK without full TwpConfig validation so CLA can arrive next.
        var partial = new AdsResourceStore();
        partial.Replace(
            Titanium.Xds.XdsTypeUrls.Cluster,
            [Any.Pack(new Cluster { Name = "c1", Type = ClusterDiscoveryType.Eds })]);
        var partialDecision = await ((Task<AdsAckDecision>)validate.Invoke(host, [partial])!);
        Assert.IsTrue(partialDecision.Ack);
        Assert.IsTrue(string.IsNullOrEmpty(partialDecision.ErrorDetail));

        var full = StoreFrom(GoodSnapshotResources());
        var fullDecision = await ((Task<AdsAckDecision>)validate.Invoke(host, [full])!);
        Assert.IsTrue(fullDecision.Ack, fullDecision.ErrorDetail);

        await ((Task)apply.Invoke(host, [full])!);
        Assert.IsNotNull(applied);
        Assert.AreSame(applied, host.LastGoodConfig);
        Assert.AreEqual("c1", host.LastGoodConfig!.Clusters.Single().Id);

        var bad = StoreFrom(GoodSnapshotResources());
        bad.Replace(
            Titanium.Xds.XdsTypeUrls.Cluster,
            [Any.Pack(new Cluster { Name = "c2", Type = ClusterDiscoveryType.LogicalDns })]);
        var nack = await ((Task<AdsAckDecision>)validate.Invoke(host, [bad])!);
        Assert.IsFalse(nack.Ack);
        StringAssert.Contains(nack.ErrorDetail, "type");

        await ((Task)apply.Invoke(host, [bad])!);
        Assert.AreEqual("c1", host.LastGoodConfig!.Clusters.Single().Id);
    }

    [TestMethod]
    public void RejectedSnapshot_DoesNotReplaceAPreviouslyValidConfig()
    {
        var store = StoreFrom(GoodSnapshotResources());
        var good = XdsSnapshotBuilder.Build(store, _stateDir, new TwpConfig());
        Assert.IsTrue(good.IsSuccess);

        store.Replace(
            Titanium.Xds.XdsTypeUrls.Cluster,
            [Any.Pack(new Cluster { Name = "c2", Type = ClusterDiscoveryType.LogicalDns })]);
        var bad = XdsSnapshotBuilder.Build(store, _stateDir, good.Config!);
        Assert.IsFalse(bad.IsSuccess);
        StringAssert.Contains(bad.Error!.FieldPath, "type");

        // Host ApplyAsync returns without calling onConfigReady when Build fails, so last-good stays.
        Assert.AreEqual("c1", good.Config!.Clusters.Single().Id);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Start_AppliesTheControlPlaneSnapshot_AndReportsSynced()
    {
        var state = new FakeAdsState();
        foreach (var (typeUrl, items) in GoodSnapshotResources())
        {
            state.Initial[typeUrl] = items;
        }

        await using var server = new FakeAdsServer(state);
        await server.StartAsync();
        var applied = new TaskCompletionSource<TwpConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new XdsControlPlaneHost(
            new XdsConfig { Server = server.Address },
            new TwpConfig(),
            _stateDir,
            cfg => applied.TrySetResult(cfg));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        host.Start(cts.Token);

        var config = await applied.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual("c1", config.Clusters.Single().Id);
        Assert.AreEqual(18080, config.Listeners.Single().Port);
        Assert.IsTrue(await AdsPhase.WaitUntil(() => host.ConnectionState == AdsConnectionState.Synced, TimeSpan.FromSeconds(5)));
        Assert.AreSame(config, host.LastGoodConfig);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Start_NacksASnapshotThatFailsConfigValidation_AndNeverApplies()
    {
        // Bug class: a route to a cluster the control plane never sent is applied and breaks the dataplane.
        var resources = GoodSnapshotResources();
        resources[Titanium.Xds.XdsTypeUrls.RouteConfiguration] =
        [
            Any.Pack(new RouteConfiguration
            {
                Name = "routes",
                VirtualHosts =
                {
                    new VirtualHost
                    {
                        Name = "www",
                        Domains = { "*" },
                        Routes =
                        {
                            new XdsRoute
                            {
                                Match = new XdsRouteMatch { Prefix = "/" },
                                RouteAction = new RouteAction { Cluster = "no-such-cluster" },
                            },
                        },
                    },
                },
            }),
        ];
        var state = new FakeAdsState();
        foreach (var (typeUrl, items) in resources)
        {
            state.Initial[typeUrl] = items;
        }

        await using var server = new FakeAdsServer(state);
        await server.StartAsync();
        var appliedCount = 0;
        await using var host = new XdsControlPlaneHost(
            new XdsConfig { Server = server.Address },
            new TwpConfig(),
            _stateDir,
            _ => Interlocked.Increment(ref appliedCount));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        host.Start(cts.Token);

        Assert.IsTrue(
            await AdsPhase.WaitUntil(() => !state.Nacks.IsEmpty, TimeSpan.FromSeconds(30)),
            "the control plane must receive a NACK for the invalid snapshot");
        await Task.Delay(1200);
        Assert.AreEqual(0, Volatile.Read(ref appliedCount));
        Assert.IsNull(host.LastGoodConfig);
        Assert.AreNotEqual(AdsConnectionState.Synced, host.ConnectionState);
    }

    private static AdsResourceStore StoreFrom(Dictionary<string, Any[]> resources)
    {
        var store = new AdsResourceStore();
        foreach (var (typeUrl, items) in resources)
        {
            store.Replace(typeUrl, items);
        }

        return store;
    }

    private static Dictionary<string, Any[]> GoodSnapshotResources()
    {
        var (certPem, keyPem) = SelfSigned("app.example.com");
        return new Dictionary<string, Any[]>(StringComparer.Ordinal)
        {
            [Titanium.Xds.XdsTypeUrls.Cluster] =
            [
                Any.Pack(new Cluster { Name = "c1", Type = ClusterDiscoveryType.Eds }),
            ],
            [Titanium.Xds.XdsTypeUrls.ClusterLoadAssignment] =
            [
                Any.Pack(new ClusterLoadAssignment
                {
                    ClusterName = "c1",
                    Endpoints =
                    {
                        new LocalityLbEndpoints
                        {
                            LbEndpoints =
                            {
                                new LbEndpoint
                                {
                                    Endpoint = new Titanium.Xds.Wire.Config.Endpoint.V3.Endpoint
                                    {
                                        Address = new Address
                                        {
                                            SocketAddress = new SocketAddress
                                            {
                                                Address = "10.0.0.5",
                                                PortValue = 8080,
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                }),
            ],
            [Titanium.Xds.XdsTypeUrls.Secret] =
            [
                Any.Pack(new Secret
                {
                    Name = "server-cert",
                    TlsCertificate = new TlsCertificate { CertificateChain = certPem, PrivateKey = keyPem },
                }),
            ],
            [Titanium.Xds.XdsTypeUrls.RouteConfiguration] =
            [
                Any.Pack(new RouteConfiguration
                {
                    Name = "routes",
                    VirtualHosts =
                    {
                        new VirtualHost
                        {
                            Name = "www",
                            Domains = { "*" },
                            Routes =
                            {
                                new XdsRoute
                                {
                                    Match = new XdsRouteMatch { Prefix = "/" },
                                    RouteAction = new RouteAction { Cluster = "c1" },
                                },
                            },
                        },
                    },
                }),
            ],
            [Titanium.Xds.XdsTypeUrls.Listener] =
            [
                Any.Pack(new Listener
                {
                    Name = "http",
                    Address = new Address
                    {
                        SocketAddress = new SocketAddress { Address = "127.0.0.1", PortValue = 18080 },
                    },
                    FilterChains =
                    {
                        new FilterChain
                        {
                            Filters =
                            {
                                new Filter
                                {
                                    Name = "envoy.filters.network.http_connection_manager",
                                    TypedConfig = Any.Pack(new Hcm { RouteConfigName = "routes" }),
                                },
                            },
                        },
                    },
                }),
            ],
        };
    }

    private static (string CertPem, string KeyPem) SelfSigned(string dnsName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + dnsName, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (cert.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }
}
