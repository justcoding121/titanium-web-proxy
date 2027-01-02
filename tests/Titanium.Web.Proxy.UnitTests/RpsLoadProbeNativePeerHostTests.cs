using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Pins the native reverse peer command line: the work-stealing flag is only passed when the probe
/// asks for it, so an unset probe keeps the peer crate's default.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RpsLoadProbeNativePeerHostTests
{
    [TestMethod]
    public void NativePeerSmokeArmsHaveNoDuplicateNames()
    {
        var previous = Environment.GetEnvironmentVariable("TWP_PINGORA_PATH");
        var placeholder = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("TWP_PINGORA_PATH", placeholder);
            var names = RampOrchestrator.ListArmNames(new RampOptions { Mode = ProbeMode.ComparePingoraSmoke });
            Assert.IsTrue(names.Count > 0, "compare-pingora-smoke must resolve arms when the peer binary exists");

            var duplicates = names
                .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToArray();
            Assert.AreEqual(0, duplicates.Length,
                "compare-pingora-smoke emitted duplicate arm names: " + string.Join(", ", duplicates));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TWP_PINGORA_PATH", previous);
            File.Delete(placeholder);
        }
    }

    [TestMethod]
    public void NativePeerBulkAndBodyArmsAppearInPrintedGroups()
    {
        var previous = Environment.GetEnvironmentVariable("TWP_PINGORA_PATH");
        var placeholder = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("TWP_PINGORA_PATH", placeholder);

            var bulkGroup = RampOrchestrator.ListArmNames(new RampOptions
            {
                Mode = ProbeMode.CompareBulk,
                ArmGroupKey = "h2tls-h2tls-bulk4m"
            });
            Assert.IsTrue(bulkGroup.Contains("pingora-reverse-http2-to-https-bulk4m", StringComparer.Ordinal),
                "h2tls-h2tls-bulk4m must print the native reverse peer arm; got: " + string.Join(", ", bulkGroup));

            var bodyGroup = RampOrchestrator.ListArmNames(new RampOptions
            {
                Mode = ProbeMode.CompareBodies,
                ArmGroupKey = "h2tls-h1c-body256k"
            });
            Assert.IsTrue(bodyGroup.Contains("pingora-reverse-http2-body256k", StringComparer.Ordinal),
                "h2tls-h1c-body256k must print the native reverse peer arm; got: " + string.Join(", ", bodyGroup));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TWP_PINGORA_PATH", previous);
            File.Delete(placeholder);
        }
    }

    [TestMethod]
    public void NativePeerHostPassesWorkStealingOnlyWhenRequested()
    {
        var previous = Environment.GetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, null);
            var defaultArgs = PingoraHost.BuildArguments(
                8080, 8081, PeerInboundProto.H1c, PeerOriginProto.H1c, certPath: null,
                PingoraHost.ReadWorkStealingOption());
            Assert.IsFalse(defaultArgs.Contains("--work-stealing", StringComparison.Ordinal),
                "the peer command line must omit --work-stealing when the probe does not ask for it");

            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, "on");
            var onArgs = PingoraHost.BuildArguments(
                8080, 8081, PeerInboundProto.H1c, PeerOriginProto.H1c, certPath: null,
                PingoraHost.ReadWorkStealingOption());
            Assert.IsTrue(onArgs.Contains(" --work-stealing on", StringComparison.Ordinal),
                "the peer command line must pass --work-stealing on when requested");

            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, "off");
            var offArgs = PingoraHost.BuildArguments(
                8080, 8081, PeerInboundProto.H1c, PeerOriginProto.H1c, certPath: null,
                PingoraHost.ReadWorkStealingOption());
            Assert.IsTrue(offArgs.Contains(" --work-stealing off", StringComparison.Ordinal),
                "the peer command line must pass --work-stealing off when requested");

            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, "maybe");
            Assert.ThrowsExactly<InvalidOperationException>(
                () => { _ = PingoraHost.ReadWorkStealingOption(); });
        }
        finally
        {
            Environment.SetEnvironmentVariable(PingoraHost.WorkStealingEnvironmentVariable, previous);
        }
    }

    [TestMethod]
    public void NativePeerGrpcArmsCoverUnaryAndStreamingForSupportedWires()
    {
        var arms = RampOrchestrator.BuildCompareGrpcArms(
            nginxAvailable: false, haproxyAvailable: false, envoyAvailable: false, pingoraAvailable: true);
        var expected = new (string Name, ProbeMode Mode, GrpcCallMode Shape)[]
        {
            ("pingora-grpc-http2", ProbeMode.PingoraReverseHttp2ToHttps, GrpcCallMode.Unary),
            ("pingora-grpc-h2c", ProbeMode.PingoraReverseHttp2ToH2c, GrpcCallMode.Unary),
            ("pingora-grpc-server-stream-http2", ProbeMode.PingoraReverseHttp2ToHttps, GrpcCallMode.ServerStream),
            ("pingora-grpc-server-stream-h2c", ProbeMode.PingoraReverseHttp2ToH2c, GrpcCallMode.ServerStream),
            ("pingora-grpc-bidi-stream-http2", ProbeMode.PingoraReverseHttp2ToHttps, GrpcCallMode.BidiStream),
            ("pingora-grpc-bidi-stream-h2c", ProbeMode.PingoraReverseHttp2ToH2c, GrpcCallMode.BidiStream)
        };

        foreach (var (name, mode, shape) in expected)
        {
            var arm = arms.SingleOrDefault(a => a.Name == name);
            Assert.IsNotNull(arm, $"missing native reverse peer gRPC arm {name}");
            Assert.AreEqual(mode, arm!.Mode, $"{name} must use the matching H2 wire");
            var workload = arm.Workload;
            Assert.IsNotNull(workload, $"{name} must carry the gRPC workload");
            Assert.IsTrue(workload!.IsGrpc, $"{name} must run the gRPC workload");
            Assert.AreEqual(shape, workload.GrpcMode, $"{name} must use the {shape} call shape");
        }

        var withoutPingora = RampOrchestrator.BuildCompareGrpcArms(
            nginxAvailable: false, haproxyAvailable: false, envoyAvailable: false, pingoraAvailable: false);
        Assert.IsFalse(withoutPingora.Any(a => a.Name.StartsWith("pingora-grpc-", StringComparison.Ordinal)),
            "pingora gRPC arms must be omitted when the native reverse peer is unavailable");
    }

    [TestMethod]
    public void NativePeerWrapperAlignsUpstreamSchemeForHttp2Origins()
    {
        using var stream = typeof(PingoraHost).Assembly.GetManifestResourceStream(
            "Titanium.Web.Proxy.RpsLoadProbe.peers.pingora.main.rs");
        Assert.IsNotNull(stream, "native reverse peer wrapper source must be embedded in the probe");
        using var reader = new StreamReader(stream!, Encoding.UTF8);
        var source = reader.ReadToEnd();

        Assert.IsTrue(source.Contains("if self.origin_h2 && session.is_http2() {", StringComparison.Ordinal),
            "the scheme rewrite must be limited to HTTP/2 origins and HTTP/2 client requests");
        Assert.IsTrue(source.Contains("set_upstream_scheme(session, self.origin_tls);", StringComparison.Ordinal),
            "the wrapper must align the upstream scheme with the origin transport");
        Assert.IsTrue(source.Contains("let scheme = if origin_tls { \"https\" } else { \"http\" };",
                StringComparison.Ordinal),
            "the upstream scheme must follow the origin TLS flag");
        Assert.IsTrue(source.Contains("set_uri(uri)", StringComparison.Ordinal),
            "the wrapper must apply the rewritten scheme to the request URI");
    }

    [TestMethod]
    public void ManagedPeerServerOffersTls12OnMacOsOnly()
    {
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13,
            YarpProxyHost.ServerSslProtocols(tls12: false, isMacOs: true),
            "macOS has no TLS 1.3 server backend, so the listener must offer TLS 1.2 too");
        Assert.AreEqual(SslProtocols.Tls13,
            YarpProxyHost.ServerSslProtocols(tls12: false, isMacOs: false),
            "Linux and Windows keep the TLS 1.3 server pin");
        Assert.AreEqual(SslProtocols.Tls12,
            YarpProxyHost.ServerSslProtocols(tls12: true, isMacOs: true),
            "an explicit TLS 1.2 run pins TLS 1.2 on macOS too");

        Assert.IsTrue(YarpProxyHost.ServerPinnedCipherSuites(SslProtocols.Tls12 | SslProtocols.Tls13)
                .SequenceEqual([TlsCipherSuite.TLS_AES_128_GCM_SHA256,
                    TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256]),
            "the macOS listener cipher pin must cover the TLS 1.2 suite it can negotiate");
        Assert.IsTrue(YarpProxyHost.ServerPinnedCipherSuites(SslProtocols.Tls13)
                .SequenceEqual([TlsCipherSuite.TLS_AES_128_GCM_SHA256]),
            "the TLS 1.3-only listener keeps the TLS 1.3 AES-128-GCM pin");
    }

    [TestMethod]
    public void ParityProbeClientAcceptsTls12OnMacOsOnly()
    {
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13,
            TlsParityProbe.ResolveClientProtocols(tls12: false, isMacOs: true),
            "the parity probe client must accept both versions on macOS");
        Assert.AreEqual(SslProtocols.Tls13,
            TlsParityProbe.ResolveClientProtocols(tls12: false, isMacOs: false),
            "the parity probe client keeps TLS 1.3 on Linux and Windows");
        Assert.AreEqual(SslProtocols.Tls12,
            TlsParityProbe.ResolveClientProtocols(tls12: true, isMacOs: true),
            "an explicit TLS 1.2 arm keeps the TLS 1.2-only client offer");
    }

    [TestMethod]
    public void GrpcAndHttp2WebSocketClientsAcceptTls12OnMacOsOnly()
    {
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13,
            GrpcLoadGenerator.ClientSslProtocolsFor(isMacOs: true),
            "the gRPC client must accept both versions on macOS");
        Assert.AreEqual(SslProtocols.Tls13,
            GrpcLoadGenerator.ClientSslProtocolsFor(isMacOs: false),
            "the gRPC client keeps TLS 1.3 on Linux and Windows");
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13,
            Http2WebSocketLoadGenerator.ClientSslProtocolsFor(isMacOs: true),
            "the H2 WebSocket client must accept both versions on macOS");
        Assert.AreEqual(SslProtocols.Tls13,
            Http2WebSocketLoadGenerator.ClientSslProtocolsFor(isMacOs: false),
            "the H2 WebSocket client keeps TLS 1.3 on Linux and Windows");
    }
}
