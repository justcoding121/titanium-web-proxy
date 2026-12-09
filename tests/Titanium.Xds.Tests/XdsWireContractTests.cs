using Google.Protobuf.WellKnownTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Xds.Wire.Config.Cluster.V3;
using Titanium.Xds.Wire.Config.Endpoint.V3;
using Titanium.Xds.Wire.Config.Listener.V3;
using Titanium.Xds.Wire.Config.Route.V3;
using Titanium.Xds.Wire.Extensions.TransportSockets.Tls.V3;
using Titanium.Xds.Wire.Service.Discovery.V3;

namespace Titanium.Xds.Tests;

[TestClass]
public class XdsWireContractTests
{
    [TestMethod]
    public void PackedAnyTypeUrls_MatchXdsTypeUrls()
    {
        Assert.AreEqual(XdsTypeUrls.Cluster, Any.Pack(new Cluster()).TypeUrl);
        Assert.AreEqual(XdsTypeUrls.ClusterLoadAssignment, Any.Pack(new ClusterLoadAssignment()).TypeUrl);
        Assert.AreEqual(XdsTypeUrls.RouteConfiguration, Any.Pack(new RouteConfiguration()).TypeUrl);
        Assert.AreEqual(XdsTypeUrls.Secret, Any.Pack(new Secret()).TypeUrl);
        Assert.AreEqual(XdsTypeUrls.Listener, Any.Pack(new Listener()).TypeUrl);
    }

    [TestMethod]
    public void Descriptors_KeepWirePackageNames()
    {
        Assert.AreEqual("envoy.config.cluster.v3.Cluster", Cluster.Descriptor.FullName);
        Assert.AreEqual(
            "envoy.service.discovery.v3.AggregatedDiscoveryService",
            AggregatedDiscoveryService.Descriptor.FullName);
    }
}
