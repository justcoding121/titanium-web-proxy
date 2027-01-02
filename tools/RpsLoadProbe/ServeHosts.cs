using System.Globalization;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Titanium.Web.Proxy.RpsLoadProbe;

internal sealed class ServeOriginFlags
{
    public bool EnableHttps { get; init; }
    public bool EnableH2c { get; init; }
    public bool EnableQuic { get; init; }
    public bool ManagedQuic { get; init; }
    public bool HttpsOnly { get; init; }
    public string HttpsProtocols { get; init; } = "http1and2";
    public int ExtraHttpsOrigins { get; init; }
}

internal static class ServeOriginHost
{
    public static async Task<int> RunAsync(ServeOriginFlags flags, CancellationToken cancellationToken,
        WorkloadOptions? workload = null)
    {
        var exclusive = (flags.EnableHttps ? 1 : 0) + (flags.EnableH2c ? 1 : 0) + (flags.EnableQuic ? 1 : 0);
        if (exclusive > 1)
            throw new ArgumentException("--https, --h2c, and --quic are mutually exclusive.");
        if (flags.HttpsOnly && !flags.EnableHttps)
            throw new ArgumentException("--https-only requires --https.");
        if (flags.ExtraHttpsOrigins > 0 && !flags.EnableHttps)
            throw new ArgumentException("--extra-https-origins requires --https.");

        workload ??= WorkloadOptions.TinyGet;
        var responseBytes = workload.ResponseBytes > 0 ? workload.ResponseBytes : WorkloadOptions.TinyJsonBytes;

        if (flags.EnableQuic)
        {
            if (flags.ManagedQuic)
            {
                await using var managedQuic = new ManagedQuicHttp3OriginHost(responseBytes);
                await ProbeLog.WriteProtocolLineAsync($"origin_quic_port={managedQuic.Port}", cancellationToken);
                await ProbeLog.WriteProtocolLineAsync($"response_bytes={responseBytes}", cancellationToken);
                await ProbeLog.WriteProtocolLineAsync("READY", cancellationToken);
                return await WaitUntilCanceledAsync(cancellationToken);
            }

            if (!System.Net.Quic.QuicListener.IsSupported)
                throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

            await using var quic = new QuicHttp3OriginHost(responseBytes);
            await ProbeLog.WriteProtocolLineAsync($"origin_quic_port={quic.Port}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"response_bytes={responseBytes}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync("READY", cancellationToken);
            return await WaitUntilCanceledAsync(cancellationToken);
        }

        var httpsProtocols = flags.HttpsProtocols.Trim().ToLowerInvariant() switch
        {
            "http1" => HttpProtocols.Http1,
            "http1and2" or "" => HttpProtocols.Http1AndHttp2,
            _ => throw new ArgumentException("--https-protocols must be http1 or http1and2.")
        };

        await using var origin = await OriginServer.StartAsync(new OriginListenOptions
        {
            EnableHttp = flags.EnableH2c || !flags.EnableHttps || !flags.HttpsOnly,
            EnableHttps = flags.EnableHttps,
            HttpProtocols = flags.EnableH2c ? HttpProtocols.Http2 : HttpProtocols.Http1,
            HttpsProtocols = httpsProtocols,
            ExtraHttpsOriginCount = Math.Max(0, flags.ExtraHttpsOrigins),
            ResponseBytes = responseBytes,
            CacheControl = Environment.GetEnvironmentVariable("TWP_RPS_ORIGIN_CACHE_CONTROL")
        }, cancellationToken, workload);

        if (origin.HttpPort > 0)
            await ProbeLog.WriteProtocolLineAsync($"origin_http={origin.HttpUrl}", cancellationToken);
        if (origin.HttpsPort > 0)
            await ProbeLog.WriteProtocolLineAsync($"origin_https={origin.HttpsUrl}", cancellationToken);
        foreach (var port in origin.ExtraHttpsPorts)
            await ProbeLog.WriteProtocolLineAsync($"origin_https_extra=https://127.0.0.1:{port}/", cancellationToken);
        await ProbeLog.WriteProtocolLineAsync($"response_bytes={responseBytes}", cancellationToken);
        await ProbeLog.WriteProtocolLineAsync("READY", cancellationToken);
        return await WaitUntilCanceledAsync(cancellationToken);
    }

    private static async Task<int> WaitUntilCanceledAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }
}

internal static class ServeProxyHost
{
    public static async Task<int> RunAsync(ProbeMode mode, int originHttpPort, int originHttpsPort,
        int originQuicPort, IReadOnlyList<int> extraHttpsPorts, string? nginxPath, string? haproxyPath,
        string? envoyPath, int? maxCachedConnections, CancellationToken cancellationToken,
        WorkloadOptions? workload = null)
    {
        workload ??= WorkloadOptions.TinyGet;
        if (mode is ProbeMode.OriginDirect or ProbeMode.OriginDirectH1Tls or ProbeMode.OriginDirectH2Tls
            or ProbeMode.OriginDirectH3 or ProbeMode.CompareHandler)
        {
            ProbeLog.Error("--serve-proxy does not support origin-direct (no proxy child)");
            return 2;
        }

        if (mode is ProbeMode.Compare or ProbeMode.CompareHttp2 or ProbeMode.CompareTls
            or ProbeMode.CompareTerminate or ProbeMode.CompareSame or ProbeMode.CompareBridges
            or ProbeMode.CompareHttp3Cleartext or ProbeMode.CompareNginxHttps or ProbeMode.CompareHaproxySmoke
            or ProbeMode.CompareEnvoySmoke
            or ProbeMode.ComparePingoraSmoke
            or ProbeMode.CompareMitm or ProbeMode.CompareMatrix or ProbeMode.CompareProduct
            or ProbeMode.CompareProductSmoke or ProbeMode.CompareCeiling
            or ProbeMode.CompareBodies
            or ProbeMode.ComparePost or ProbeMode.CompareLossy or ProbeMode.CompareTlsCost
            or ProbeMode.CompareArch or ProbeMode.CompareSaturation or ProbeMode.CompareEditions
            or ProbeMode.CompareSpot or ProbeMode.ExplicitPoolSweep
            or ProbeMode.CompareGrpc or ProbeMode.CompareWsH1Tls or ProbeMode.CompareWsH2
            or ProbeMode.CompareBulk or ProbeMode.CompareSse or ProbeMode.CompareHeaders
            or ProbeMode.CompareTunnels or ProbeMode.CompareScale
            or ProbeMode.CompareManagedVsPlatform or ProbeMode.CompareCli)
        {
            ProbeLog.Error("--serve-proxy requires a single arm mode");
            return 2;
        }

        IDisposable proxy;
        string listenUrl;
        string? explicitProxy = null;
        string targetForClient;
        var extraClientTargets = new List<string>();
        string? nginxVersion = null;
        string? haproxyVersion = null;
        string? envoyVersion = null;
        string? pingoraVersion = null;
        string? yarpVersion = null;
        string? cliControlPlaneUrl = null;
        string? cliDashboardUrl = null;
        string? cliAuthorizationBearer = null;
        string? cliDiscoveryFile = null;
        // Tunnel arms own a loopback echo target inside the proxy child; it is disposed with the arm.
        EchoServer? tunnelEcho = null;
        int? tunnelTargetPort = null;
        string? forcedHttpVersion = null;

        if (PeerWire.TryGet(mode, out var nativeWire))
        {
            var originPort = PeerWire.OriginPort(nativeWire, originHttpPort, originHttpsPort, originQuicPort);
            if (originPort <= 0)
            {
                throw new ArgumentException(nativeWire.Origin is PeerOriginProto.H3
                    ? "origin-quic-port required"
                    : nativeWire.Origin is PeerOriginProto.H1Tls or PeerOriginProto.H2Tls
                        ? "origin-https-port required"
                        : "origin-http-port required");
            }

            switch (nativeWire.Product)
            {
                case PeerProduct.Nginx:
                {
                    var nginx = (nativeWire.Inbound, nativeWire.Origin) switch
                    {
                        (PeerInboundProto.H2c, PeerOriginProto.H1c) =>
                            await NginxHost.TryStartH2cToH1Async(originPort, nginxPath),
                        (PeerInboundProto.H2c, PeerOriginProto.H1Tls) =>
                            await NginxHost.TryStartH2cToHttpsAsync(originPort, nginxPath),
                        _ => throw new ArgumentOutOfRangeException(nameof(mode))
                    } ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                    proxy = nginx;
                    listenUrl = nginx.ListenUrl;
                    targetForClient = nginx.ListenUrl;
                    nginxVersion = nginx.Version;
                    break;
                }
                case PeerProduct.Haproxy:
                {
                    var haproxy = await HaproxyHost.TryStartWireAsync(nativeWire.Inbound, nativeWire.Origin,
                                      originPort, haproxyPath)
                                  ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                    proxy = haproxy;
                    listenUrl = haproxy.ListenUrl;
                    targetForClient = haproxy.ListenUrl;
                    haproxyVersion = haproxy.Version;
                    break;
                }
                case PeerProduct.Envoy:
                {
                    var envoy = await EnvoyHost.TryStartWireAsync(nativeWire.Inbound, nativeWire.Origin,
                                    originPort, envoyPath)
                                ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                    proxy = envoy;
                    listenUrl = envoy.ListenUrl;
                    targetForClient = envoy.ListenUrl;
                    envoyVersion = envoy.Version;
                    break;
                }
                case PeerProduct.Pingora:
                {
                    var pingora = await PingoraHost.TryStartWireAsync(nativeWire.Inbound, nativeWire.Origin,
                                      originPort)
                                  ?? throw new InvalidOperationException(PingoraHost.PingoraMissingMessage());
                    proxy = pingora;
                    listenUrl = pingora.ListenUrl;
                    targetForClient = pingora.ListenUrl;
                    pingoraVersion = pingora.Version;
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }
        else switch (mode)
        {
            case ProbeMode.ReverseHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp1(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.TwpCliReverseHttp1:
            case ProbeMode.TwpCliReverseHttp1Tls:
            case ProbeMode.TwpCliReverseHttp1Route:
            case ProbeMode.TwpCliPlusBaseHttp1:
            case ProbeMode.TwpCliPlusCacheHttp1:
            case ProbeMode.TwpCliInterceptHttp1:
            case ProbeMode.TwpCliPlusWafHttp1:
            case ProbeMode.TwpCliPlusWafScreenHttp1:
            case ProbeMode.TwpCliPlusCidrHttp1:
            case ProbeMode.TwpCliPlusJwtHttp1:
            case ProbeMode.TwpCliPlusRateLimitHttp1:
            case ProbeMode.TwpCliPlusFleetRateLimitHttp1:
            case ProbeMode.TwpCliPlusManagerAgentHttp1:
            case ProbeMode.TwpCliPlusResilienceHttp1:
            case ProbeMode.TwpCliPlusDiscoveryFileHttp1:
            case ProbeMode.TwpCliPlusMetricsScrapeHttp1:
            case ProbeMode.TwpCliPlusCacheHitHttp1:
            case ProbeMode.TwpCliPlusCorsHttp1:
            case ProbeMode.TwpCliPlusCircuitHttp1:
            case ProbeMode.TwpCliPlusRetryHttp1:
            case ProbeMode.TwpCliStaticHttp1:
            case ProbeMode.TwpCliLoggingHttp1:
            case ProbeMode.TwpCliLbLeastTimeHttp1:
            case ProbeMode.TwpCliDialectTwpHttp1:
            case ProbeMode.TwpCliPoliciesHttp1:
            case ProbeMode.TwpCliMirrorHttp1:
            case ProbeMode.TwpCliClusterClientHttp1:
            case ProbeMode.TwpCliRetryHttp1:
            case ProbeMode.TwpCliConnCapHttp1:
            case ProbeMode.TwpCliExtAuthHttp1:
            case ProbeMode.TwpCliScriptLuaNoopHttp1:
            case ProbeMode.TwpCliScriptLuaHeaderHttp1:
            case ProbeMode.TwpCliScriptWasmNoopHttp1:
            case ProbeMode.TwpCliSlowUpstreamHttp1:
            case ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1:
            case ProbeMode.TwpCliScript1In50Http1:
            case ProbeMode.TwpCliPluginDotNetNoopHttp1:
            case ProbeMode.TwpCliGeoHttp1:
            case ProbeMode.TwpCliCompressH2H2:
            case ProbeMode.TwpCliCompressH3:
            case ProbeMode.TwpCliHealthGrpcHttp1:
            case ProbeMode.TwpCliZoneAwareHttp1:
            case ProbeMode.TwpCliTcpTlsTerm:
            case ProbeMode.TwpWsH3:
            case ProbeMode.TwpCliCompressZstdHttp1:
            case ProbeMode.TwpCliOverloadHttp1:
            case ProbeMode.TwpCliHotRestartHttp1:
            case ProbeMode.TwpCliReverseHttp2:
            case ProbeMode.TwpCliReverseHttp3Cleartext:
            case ProbeMode.TwpCliMutualTlsHttp1:
            case ProbeMode.TwpCliPlusJwtRateLimitHttp1:
            case ProbeMode.TwpCliAccessLogJson:
            {
                var kind = mode switch
                {
                    ProbeMode.TwpCliReverseHttp1Tls => workload.IsExpectContinue
                        ? TitaniumCliHost.CliArmKind.ForwardHostTlsStrict100
                        : TitaniumCliHost.CliArmKind.ForwardHostTls,
                    ProbeMode.TwpCliReverseHttp2 => TitaniumCliHost.CliArmKind.ForwardHostHttp2,
                    ProbeMode.TwpCliReverseHttp3Cleartext => TitaniumCliHost.CliArmKind.ForwardHostHttp3,
                    ProbeMode.TwpCliMutualTlsHttp1 => TitaniumCliHost.CliArmKind.MutualTls,
                    ProbeMode.TwpCliPlusJwtRateLimitHttp1 => TitaniumCliHost.CliArmKind.PlusJwtRateLimit,
                    ProbeMode.TwpCliAccessLogJson => TitaniumCliHost.CliArmKind.AccessLogJson,
                    ProbeMode.TwpCliReverseHttp1Route => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliPlusBaseHttp1 => TitaniumCliHost.CliArmKind.PlusBase,
                    ProbeMode.TwpCliPlusCacheHttp1 => TitaniumCliHost.CliArmKind.PlusCache,
                    ProbeMode.TwpCliInterceptHttp1 => TitaniumCliHost.CliArmKind.InterceptTransform,
                    ProbeMode.TwpCliPlusWafHttp1 => TitaniumCliHost.CliArmKind.PlusWaf,
                    ProbeMode.TwpCliPlusWafScreenHttp1 => TitaniumCliHost.CliArmKind.PlusWafScreen,
                    ProbeMode.TwpCliPlusCidrHttp1 => TitaniumCliHost.CliArmKind.PlusCidr,
                    ProbeMode.TwpCliPlusJwtHttp1 => TitaniumCliHost.CliArmKind.PlusJwt,
                    ProbeMode.TwpCliPlusRateLimitHttp1 => TitaniumCliHost.CliArmKind.PlusRateLimit,
                    ProbeMode.TwpCliPlusFleetRateLimitHttp1 => TitaniumCliHost.CliArmKind.PlusFleetRateLimit,
                    ProbeMode.TwpCliPlusManagerAgentHttp1 => TitaniumCliHost.CliArmKind.PlusManagerAgent,
                    ProbeMode.TwpCliPlusResilienceHttp1 => TitaniumCliHost.CliArmKind.PlusResilience,
                    ProbeMode.TwpCliPlusDiscoveryFileHttp1 => TitaniumCliHost.CliArmKind.PlusDiscoveryFile,
                    ProbeMode.TwpCliPlusMetricsScrapeHttp1 => TitaniumCliHost.CliArmKind.PlusMetricsScrape,
                    ProbeMode.TwpCliPlusCacheHitHttp1 => TitaniumCliHost.CliArmKind.PlusCacheHit,
                    ProbeMode.TwpCliPlusCorsHttp1 => TitaniumCliHost.CliArmKind.PlusCors,
                    ProbeMode.TwpCliPlusCircuitHttp1 => TitaniumCliHost.CliArmKind.PlusCircuit,
                    ProbeMode.TwpCliPlusRetryHttp1 => TitaniumCliHost.CliArmKind.PlusRetry,
                    ProbeMode.TwpCliStaticHttp1 => TitaniumCliHost.CliArmKind.StaticFiles,
                    ProbeMode.TwpCliLoggingHttp1 => TitaniumCliHost.CliArmKind.Logging,
                    ProbeMode.TwpCliLbLeastTimeHttp1 => TitaniumCliHost.CliArmKind.LbLeastTime,
                    ProbeMode.TwpCliDialectTwpHttp1 => TitaniumCliHost.CliArmKind.DialectTwp,
                    ProbeMode.TwpCliPoliciesHttp1 => TitaniumCliHost.CliArmKind.Policies,
                    ProbeMode.TwpCliMirrorHttp1 => TitaniumCliHost.CliArmKind.Mirror,
                    ProbeMode.TwpCliClusterClientHttp1 => TitaniumCliHost.CliArmKind.ClusterClient,
                    ProbeMode.TwpCliRetryHttp1 => TitaniumCliHost.CliArmKind.StatusRetry,
                    ProbeMode.TwpCliConnCapHttp1 => TitaniumCliHost.CliArmKind.ConnCap,
                    ProbeMode.TwpCliExtAuthHttp1 => TitaniumCliHost.CliArmKind.ExtAuth,
                    ProbeMode.TwpCliScriptLuaNoopHttp1 => TitaniumCliHost.CliArmKind.ScriptLuaNoop,
                    ProbeMode.TwpCliScriptLuaHeaderHttp1 => TitaniumCliHost.CliArmKind.ScriptLuaHeader,
                    ProbeMode.TwpCliScriptWasmNoopHttp1 => TitaniumCliHost.CliArmKind.ScriptWasmNoop,
                    ProbeMode.TwpCliSlowUpstreamHttp1 => TitaniumCliHost.CliArmKind.SlowUpstream,
                    ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1 => TitaniumCliHost.CliArmKind.ScriptLuaSlowUpstream,
                    ProbeMode.TwpCliScript1In50Http1 => TitaniumCliHost.CliArmKind.ScriptOneInFifty,
                    ProbeMode.TwpCliPluginDotNetNoopHttp1 => TitaniumCliHost.CliArmKind.PluginDotNetNoop,
                    // F01 leftovers placeholders: same config as reverse-http1-route until their feature lands.
                    ProbeMode.TwpCliGeoHttp1 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliCompressH2H2 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliCompressH3 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliHealthGrpcHttp1 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliZoneAwareHttp1 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliTcpTlsTerm => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpWsH3 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliCompressZstdHttp1 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliOverloadHttp1 => TitaniumCliHost.CliArmKind.SingleRoute,
                    ProbeMode.TwpCliHotRestartHttp1 => TitaniumCliHost.CliArmKind.SingleRoute,
                    _ => TitaniumCliHost.CliArmKind.ForwardHost
                };
                // A re-encrypting arm forwards to the HTTPS origin and its recipe starts no cleartext
                // listener at all; every other CLI reverse arm needs the cleartext origin port.
                if (TitaniumCliHost.ForwardHttpsOrigin(kind))
                {
                    if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                }
                else if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var cli = await TitaniumCliHost.StartAsync(originHttpPort, kind, cancellationToken,
                    originHttpsPort: originHttpsPort);
                proxy = cli;
                listenUrl = cli.ListenUrl;
                targetForClient = cli.ListenUrl;
                cliControlPlaneUrl = cli.ControlPlaneUrl;
                cliDashboardUrl = cli.DashboardUrl;
                cliAuthorizationBearer = cli.AuthorizationBearer;
                cliDiscoveryFile = cli.DiscoveryFilePath;
                break;
            }
            case ProbeMode.BareReverseHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var bare = BareHttp1ReverseProxy.Start(originHttpPort);
                proxy = bare;
                listenUrl = bare.ListenUrl;
                targetForClient = bare.ListenUrl;
                break;
            }
            case ProbeMode.NginxReverseHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var nginx = await NginxHost.TryStartHttp1Async(originHttpPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var haproxy = await HaproxyHost.TryStartHttp1Async(originHttpPort, haproxyPath)
                              ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var envoy = await EnvoyHost.TryStartHttp1Async(originHttpPort, envoyPath)
                            ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp1Async(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.HttpMitm:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartHttpMitm(maxCachedConnections);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                explicitProxy = twp.ListenUrl;
                targetForClient = $"http://127.0.0.1:{originHttpPort}/";
                break;
            }
            case ProbeMode.ReverseHttp1Tls:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp1Tls(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.BareReverseHttp1Tls:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var bare = BareHttp1ReverseProxy.Start(originHttpPort, tlsTerminate: true);
                proxy = bare;
                listenUrl = bare.ListenUrl;
                targetForClient = bare.ListenUrl;
                break;
            }
            case ProbeMode.NginxReverseHttp1Tls:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var nginx = await NginxHost.TryStartHttp1TlsAsync(originHttpPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.NginxReverseHttp1ToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var nginx = await NginxHost.TryStartHttp1ToHttpsAsync(originHttpsPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.NginxReverseHttp1TlsToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var nginx = await NginxHost.TryStartHttp1TlsToHttpsAsync(originHttpsPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp1Tls:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var haproxy = await HaproxyHost.TryStartHttp1TlsAsync(originHttpPort, haproxyPath)
                              ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp1Tls:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var envoy = await EnvoyHost.TryStartHttp1TlsAsync(originHttpPort, envoyPath)
                            ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp1ToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var haproxy = await HaproxyHost.TryStartHttp1ToHttpsAsync(originHttpsPort, haproxyPath)
                              ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp1ToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var envoy = await EnvoyHost.TryStartHttp1ToHttpsAsync(originHttpsPort, envoyPath)
                            ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp1TlsToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var haproxy = await HaproxyHost.TryStartHttp1TlsToHttpsAsync(originHttpsPort, haproxyPath)
                              ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp1TlsToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var envoy = await EnvoyHost.TryStartHttp1TlsToHttpsAsync(originHttpsPort, envoyPath)
                            ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp1Tls:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp1TlsAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp2Cleartext:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp2Cleartext(originHttpPort,
                    TwpProxyHost.LossyH2MaxConcurrentStreams(workload));
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp2:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp2ToH1Async(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp2ToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp2ToH2c(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp2ToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp2ToH2cAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseH2cToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseH2cToH2c(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseH2cToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartH2cToH2cAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseH2cToH1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseH2cToH1(originHttpPort,
                    TwpProxyHost.LossyH2MaxConcurrentStreams(workload));
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseH2cToH1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartH2cToH1Async(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.NginxReverseHttp2:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var nginx = await NginxHost.TryStartHttp2Async(originHttpPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.NginxReverseGrpc:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var nginx = await NginxHost.TryStartGrpcAsync(originHttpsPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.NginxReverseHttp2ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var nginx = await NginxHost.TryStartHttp2ToHttpsHttp1Async(originHttpsPort, nginxPath)
                            ?? throw new InvalidOperationException(NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.NginxReverseHttp3Cleartext:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var nginx = await NginxHost.TryStartHttp3CleartextAsync(originHttpPort, nginxPath)
                            ?? throw new InvalidOperationException(
                                "nginx HTTP/3 is not available (need --with-http_v3_module). " +
                                NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.NginxReverseHttp3ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var nginx = await NginxHost.TryStartHttp3ToHttpsHttp1Async(originHttpsPort, nginxPath)
                            ?? throw new InvalidOperationException(
                                "nginx HTTP/3 is not available (need --with-http_v3_module). " +
                                NginxHost.NginxMissingMessage());
                proxy = nginx;
                listenUrl = nginx.ListenUrl;
                targetForClient = nginx.ListenUrl;
                nginxVersion = nginx.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp2:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var haproxy = await HaproxyHost.TryStartHttp2Async(originHttpPort, haproxyPath)
                              ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp2:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var envoy = await EnvoyHost.TryStartHttp2Async(originHttpPort, envoyPath)
                            ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp2ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var haproxy = await HaproxyHost.TryStartHttp2ToHttpsHttp1Async(originHttpsPort, haproxyPath)
                              ?? throw new InvalidOperationException(HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp2ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var envoy = await EnvoyHost.TryStartHttp2ToHttpsHttp1Async(originHttpsPort, envoyPath)
                            ?? throw new InvalidOperationException(EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp3Cleartext:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var haproxy = await HaproxyHost.TryStartHttp3CleartextAsync(originHttpPort, haproxyPath)
                              ?? throw new InvalidOperationException(
                                  "haproxy HTTP/3 is not available (need USE_QUIC). " +
                                  HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp3Cleartext:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var envoy = await EnvoyHost.TryStartHttp3CleartextAsync(originHttpPort, envoyPath)
                            ?? throw new InvalidOperationException(
                                "envoy HTTP/3 is not available. " + EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.HaproxyReverseHttp3ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var haproxy = await HaproxyHost.TryStartHttp3ToHttpsHttp1Async(originHttpsPort, haproxyPath)
                              ?? throw new InvalidOperationException(
                                  "haproxy HTTP/3 is not available (need USE_QUIC). " +
                                  HaproxyHost.HaproxyMissingMessage());
                proxy = haproxy;
                listenUrl = haproxy.ListenUrl;
                targetForClient = haproxy.ListenUrl;
                haproxyVersion = haproxy.Version;
                break;
            }
            case ProbeMode.EnvoyReverseHttp3ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var envoy = await EnvoyHost.TryStartHttp3ToHttpsHttp1Async(originHttpsPort, envoyPath)
                            ?? throw new InvalidOperationException(
                                "envoy HTTP/3 is not available. " + EnvoyHost.EnvoyMissingMessage());
                proxy = envoy;
                listenUrl = envoy.ListenUrl;
                targetForClient = envoy.ListenUrl;
                envoyVersion = envoy.Version;
                break;
            }
            case ProbeMode.ReverseHttp3Cleartext:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp3Cleartext(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp3Cleartext:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp3CleartextAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.HttpsMitm:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartHttpsMitm(maxCachedConnections);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                explicitProxy = twp.ListenUrl;
                targetForClient = $"https://127.0.0.1:{originHttpsPort}/";
                break;
            }
            case ProbeMode.ReverseHttp1Mitm:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseHttp1Mitm(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.ReverseHttp1ToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseHttp1ToHttps(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp1ToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp1ToHttpsAsync(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseHttp2(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.ReverseH2c:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseH2c(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseH2c:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartH2cToHttpsAsync(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp2ToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp2ToHttpsAsync(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp11ToHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseHttp11ToHttp2(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp11ToHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp1ToHttp2Async(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp3ToHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseHttp3ToHttp2(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp3ToHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp3ToHttp2Async(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp3ToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp3ToH2c(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp3ToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp3ToH2cAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp1ToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp1ToH2c(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp1ToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp1ToH2cAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp1PlainToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var twp = TwpProxyHost.StartReverseHttp1PlainToH2c(originHttpPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp1PlainToH2c:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var yarp = await YarpProxyHost.StartHttp1PlainToH2cAsync(originHttpPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp1PlainToHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseHttp1PlainToHttp2(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp1PlainToHttp2:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp1PlainToHttp2Async(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp1PlainToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var twp = TwpProxyHost.StartReverseHttp1PlainToHttp3(originQuicPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp1PlainToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var yarp = await YarpProxyHost.StartHttp1PlainToHttp3Async(originQuicPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseH2cToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartReverseH2cToHttps(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseH2cToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartH2cToHttpsHttp1Async(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp1TlsToHttps:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp1TlsToHttpsAsync(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp2ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp2ToHttpsHttp1Async(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp3ToHttpsHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var yarp = await YarpProxyHost.StartHttp3ToHttpsHttp1Async(originHttpsPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.MitmHttp2ToHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartMitmHttp2ToHttp1(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.MitmHttp3ToHttp1:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartMitmHttp3ToHttp1(originHttpsPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.ReverseHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var twp = TwpProxyHost.StartReverseHttp3(originQuicPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.ReverseHttp1ToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var twp = TwpProxyHost.StartReverseHttp1ToHttp3(originQuicPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp1ToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var yarp = await YarpProxyHost.StartHttp1ToHttp3Async(originQuicPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseHttp2ToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var twp = TwpProxyHost.StartReverseHttp2ToHttp3(originQuicPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseHttp2ToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var yarp = await YarpProxyHost.StartHttp2ToHttp3Async(originQuicPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ReverseH2cToH3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var twp = TwpProxyHost.StartReverseH2cToH3(originQuicPort);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                targetForClient = twp.ListenUrl;
                break;
            }
            case ProbeMode.YarpReverseH2cToH3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var yarp = await YarpProxyHost.StartH2cToHttp3Async(originQuicPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.YarpReverseHttp3ToHttp3:
            {
                if (originQuicPort <= 0) throw new ArgumentException("origin-quic-port required");
                var yarp = await YarpProxyHost.StartHttp3ToHttp3Async(originQuicPort);
                proxy = yarp;
                listenUrl = yarp.ListenUrl;
                targetForClient = yarp.ListenUrl;
                yarpVersion = yarp.Version;
                break;
            }
            case ProbeMode.ExplicitHttp1Multi:
            case ProbeMode.ExplicitHttp2Multi:
            {
                if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                var twp = TwpProxyHost.StartHttpsMitm(maxCachedConnections);
                proxy = twp;
                listenUrl = twp.ListenUrl;
                explicitProxy = twp.ListenUrl;
                targetForClient = $"https://127.0.0.1:{originHttpsPort}/";
                extraClientTargets.AddRange(extraHttpsPorts.Select(p => $"https://127.0.0.1:{p}/"));
                break;
            }
            case ProbeMode.ConnectTunnel:
            case ProbeMode.Socks4Tunnel:
            case ProbeMode.Socks5Tunnel:
            case ProbeMode.MasqueConnectUdp:
            case ProbeMode.TwpCliConnectTunnel:
            case ProbeMode.TwpCliSocks4Tunnel:
            case ProbeMode.TwpCliSocks5Tunnel:
            case ProbeMode.TwpCliMasqueConnectUdp:
            {
                var tunnel = await TunnelArmHost.StartAsync(mode, cancellationToken);
                tunnelEcho = tunnel.Echo;
                tunnelTargetPort = tunnel.TargetPort;
                proxy = tunnel.Proxy;
                listenUrl = tunnel.ListenUrl;
                targetForClient = tunnel.ListenUrl;
                forcedHttpVersion = tunnel.HttpVersion;
                cliControlPlaneUrl = tunnel.Cli?.ControlPlaneUrl;
                cliDashboardUrl = tunnel.Cli?.DashboardUrl;
                cliAuthorizationBearer = tunnel.Cli?.AuthorizationBearer;
                cliDiscoveryFile = tunnel.Cli?.DiscoveryFilePath;
                break;
            }
            case ProbeMode.ForwardHttp1:
            case ProbeMode.TwpCliForwardHttp1:
            case ProbeMode.ForwardHttps:
            case ProbeMode.TwpCliForwardHttps:
            {
                var httpsForward = mode is ProbeMode.ForwardHttps or ProbeMode.TwpCliForwardHttps;
                if (httpsForward)
                {
                    if (originHttpsPort <= 0) throw new ArgumentException("origin-https-port required");
                }
                else if (originHttpPort <= 0)
                {
                    throw new ArgumentException("origin-http-port required");
                }

                if (mode is ProbeMode.ForwardHttp1 or ProbeMode.ForwardHttps)
                {
                    var twp = TwpProxyHost.StartConnectTunnel();
                    proxy = twp;
                    listenUrl = twp.ListenUrl;
                }
                else
                {
                    var cli = await TitaniumCliHost.StartAsync(0, TitaniumCliHost.CliArmKind.ConnectTunnel,
                        cancellationToken);
                    proxy = cli;
                    listenUrl = cli.ListenUrl;
                    cliControlPlaneUrl = cli.ControlPlaneUrl;
                    cliDashboardUrl = cli.DashboardUrl;
                    cliAuthorizationBearer = cli.AuthorizationBearer;
                    cliDiscoveryFile = cli.DiscoveryFilePath;
                }

                explicitProxy = listenUrl;
                targetForClient = httpsForward
                    ? $"https://127.0.0.1:{originHttpsPort}/"
                    : $"http://127.0.0.1:{originHttpPort}/";
                break;
            }
            case ProbeMode.UpstreamChainHttp1:
            case ProbeMode.TwpCliUpstreamChainHttp1:
            {
                if (originHttpPort <= 0) throw new ArgumentException("origin-http-port required");
                var hop = TwpProxyHost.StartConnectTunnel();
                try
                {
                    if (mode == ProbeMode.UpstreamChainHttp1)
                    {
                        var front = TwpProxyHost.StartReverseHttp1ViaUpstream(originHttpPort, hop.Port);
                        proxy = new ProxyAndHop(front, hop);
                        listenUrl = front.ListenUrl;
                    }
                    else
                    {
                        var cli = await TitaniumCliHost.StartAsync(originHttpPort,
                            TitaniumCliHost.CliArmKind.UpstreamChainHttp1, cancellationToken,
                            upstreamHttpProxyPort: hop.Port);
                        proxy = new ProxyAndHop(cli, hop);
                        listenUrl = cli.ListenUrl;
                        cliControlPlaneUrl = cli.ControlPlaneUrl;
                        cliDashboardUrl = cli.DashboardUrl;
                        cliAuthorizationBearer = cli.AuthorizationBearer;
                        cliDiscoveryFile = cli.DiscoveryFilePath;
                    }

                    targetForClient = listenUrl;
                }
                catch
                {
                    hop.Dispose();
                    throw;
                }

                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }

        var httpVersion = forcedHttpVersion ?? (PeerWire.TryGet(mode, out var httpWire)
            ? PeerWire.ClientHttpVersion(httpWire)
            : mode switch
        {
            ProbeMode.ReverseHttp2 or ProbeMode.ReverseHttp2Cleartext or ProbeMode.ReverseHttp2ToH2c
                or ProbeMode.ReverseHttp2ToHttp3 or ProbeMode.NginxReverseHttp2
                or ProbeMode.NginxReverseHttp2ToHttpsHttp1 or ProbeMode.NginxReverseGrpc
                or ProbeMode.HaproxyReverseHttp2 or ProbeMode.HaproxyReverseHttp2ToHttpsHttp1
                or ProbeMode.EnvoyReverseHttp2 or ProbeMode.EnvoyReverseHttp2ToHttpsHttp1
                or ProbeMode.YarpReverseHttp2 or ProbeMode.YarpReverseHttp2ToH2c
                or ProbeMode.YarpReverseHttp2ToHttps or ProbeMode.YarpReverseHttp2ToHttp3
                or ProbeMode.YarpReverseHttp2ToHttpsHttp1
                or ProbeMode.ReverseH2c or ProbeMode.ReverseH2cToH2c or ProbeMode.ReverseH2cToH1
                or ProbeMode.ReverseH2cToHttps or ProbeMode.YarpReverseH2cToHttps
                or ProbeMode.ReverseH2cToH3 or ProbeMode.YarpReverseH2c or ProbeMode.YarpReverseH2cToH2c
                or ProbeMode.YarpReverseH2cToH1 or ProbeMode.YarpReverseH2cToH3
                or ProbeMode.MitmHttp2ToHttp1 or ProbeMode.ExplicitHttp2Multi => "2.0",
            // Shipped-CLI arms that terminate H2/H3 on the client leg.
            ProbeMode.TwpCliReverseHttp2 => "2.0",
            ProbeMode.TwpCliReverseHttp3Cleartext => "3.0",
            ProbeMode.ReverseHttp3 or ProbeMode.ReverseHttp3Cleartext or ProbeMode.ReverseHttp3ToHttp2
                or ProbeMode.ReverseHttp3ToH2c or ProbeMode.YarpReverseHttp3ToH2c
                or ProbeMode.YarpReverseHttp3Cleartext or ProbeMode.YarpReverseHttp3ToHttp2
                or ProbeMode.YarpReverseHttp3ToHttp3 or ProbeMode.YarpReverseHttp3ToHttpsHttp1
                or ProbeMode.NginxReverseHttp3Cleartext or ProbeMode.NginxReverseHttp3ToHttpsHttp1
                or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
                or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
                or ProbeMode.MitmHttp3ToHttp1 => "3.0",
            // H1 client arms (including H1→H2/H3 bridges) must stay 1.1 so ALPN negotiate is http/1.1.
            _ => "1.1"
        });
        string? loadGenerator = null;

        using (proxy)
        {
            // Arms whose proxy is its own child process (shipped CLI, native peers) report that PID so
            // the ramp can measure the proxy tree without the serve-proxy host's own RSS.
            var childProxyPid = (proxy as IProxyChildProcess)?.ChildProxyProcessId;
            await ProbeLog.WriteProtocolLineAsync($"mode={ModeName(mode)}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"listen={listenUrl}", cancellationToken);
            if (explicitProxy != null)
                await ProbeLog.WriteProtocolLineAsync($"explicit_proxy={explicitProxy}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"target_for_client={targetForClient}", cancellationToken);
            foreach (var extra in extraClientTargets)
                await ProbeLog.WriteProtocolLineAsync($"target_for_client_extra={extra}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"http_version={httpVersion}", cancellationToken);
            if (tunnelTargetPort is { } tunnelPort)
                await ProbeLog.WriteProtocolLineAsync($"tunnel_target_port={tunnelPort}", cancellationToken);
            if (loadGenerator != null)
                await ProbeLog.WriteProtocolLineAsync($"load_generator={loadGenerator}", cancellationToken);
            if (originQuicPort > 0)
                await ProbeLog.WriteProtocolLineAsync($"origin_quic_port={originQuicPort}", cancellationToken);
            if (nginxVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"nginx={nginxVersion}", cancellationToken);
            if (haproxyVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"haproxy={haproxyVersion}", cancellationToken);
            if (envoyVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"envoy={envoyVersion}", cancellationToken);
            if (pingoraVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"pingora={pingoraVersion}", cancellationToken);
            if (yarpVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"yarp={yarpVersion}", cancellationToken);
            if (maxCachedConnections is { } m)
                await ProbeLog.WriteProtocolLineAsync($"max_cached_connections={m}", cancellationToken);
            if (!string.IsNullOrWhiteSpace(cliControlPlaneUrl))
            {
                await ProbeLog.WriteProtocolLineAsync($"control_plane_url={cliControlPlaneUrl}", cancellationToken);
                await ProbeLog.WriteProtocolLineAsync(
                    $"control_plane_secret={TitaniumCliHost.ControlPlaneSharedSecret}", cancellationToken);
            }
            if (!string.IsNullOrWhiteSpace(cliDashboardUrl))
                await ProbeLog.WriteProtocolLineAsync($"dashboard_url={cliDashboardUrl}", cancellationToken);
            if (!string.IsNullOrWhiteSpace(cliAuthorizationBearer))
                await ProbeLog.WriteProtocolLineAsync($"authorization_bearer={cliAuthorizationBearer}",
                    cancellationToken);
            if (!string.IsNullOrWhiteSpace(cliDiscoveryFile))
                await ProbeLog.WriteProtocolLineAsync($"discovery_file={cliDiscoveryFile}", cancellationToken);
            if (childProxyPid is { } proxyChildPid)
                await ProbeLog.WriteProtocolLineAsync($"proxy_child_pid={proxyChildPid}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync("READY", cancellationToken);

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (tunnelEcho != null)
            await tunnelEcho.DisposeAsync();

        return 0;
    }

    internal static string ModeName(ProbeMode mode) =>
        PeerWire.TryGet(mode, out var wire) ? wire.Name : mode switch
    {
        ProbeMode.ReverseHttp1 => "reverse-http1",
        ProbeMode.BareReverseHttp1 => "bare-reverse-http1",
        ProbeMode.NginxReverseHttp1 => "nginx-reverse-http1",
        ProbeMode.HaproxyReverseHttp1 => "haproxy-reverse-http1",
        ProbeMode.EnvoyReverseHttp1 => "envoy-reverse-http1",
        ProbeMode.YarpReverseHttp1 => "yarp-reverse-http1",
        ProbeMode.ReverseHttp1Tls => "reverse-http1-tls",
        ProbeMode.ReverseHttp1ToHttps => "reverse-http1-to-https",
        ProbeMode.BareReverseHttp1Tls => "bare-reverse-http1-tls",
        ProbeMode.NginxReverseHttp1Tls => "nginx-reverse-http1-tls",
        ProbeMode.HaproxyReverseHttp1Tls => "haproxy-reverse-http1-tls",
        ProbeMode.EnvoyReverseHttp1Tls => "envoy-reverse-http1-tls",
        ProbeMode.YarpReverseHttp1Tls => "yarp-reverse-http1-tls",
        ProbeMode.YarpReverseHttp1ToHttps => "yarp-reverse-http1-to-https",
        ProbeMode.HttpsMitm => "https-mitm",
        ProbeMode.HttpMitm => "http-mitm",
        ProbeMode.ReverseHttp1Mitm => "reverse-http1-mitm",
        ProbeMode.ReverseHttp2 => "reverse-http2",
        ProbeMode.ReverseHttp2Cleartext => "reverse-http2-cleartext",
        ProbeMode.ReverseHttp2ToH2c => "reverse-http2-to-h2c",
        ProbeMode.YarpReverseHttp2ToH2c => "yarp-reverse-http2-to-h2c",
        ProbeMode.ReverseH2c => "reverse-h2c",
        ProbeMode.YarpReverseH2c => "yarp-reverse-h2c",
        ProbeMode.ReverseH2cToH2c => "reverse-h2c-to-h2c",
        ProbeMode.YarpReverseH2cToH2c => "yarp-reverse-h2c-to-h2c",
        ProbeMode.ReverseH2cToH1 => "reverse-h2c-to-h1",
        ProbeMode.YarpReverseH2cToH1 => "yarp-reverse-h2c-to-h1",
        ProbeMode.ReverseH2cToH3 => "reverse-h2c-to-h3",
        ProbeMode.NginxReverseHttp1ToHttps => "nginx-reverse-http1-to-https",
        ProbeMode.NginxReverseHttp1TlsToHttps => "nginx-reverse-http1-tls-to-https",
        ProbeMode.HaproxyReverseHttp1ToHttps => "haproxy-reverse-http1-to-https",
        ProbeMode.HaproxyReverseHttp1TlsToHttps => "haproxy-reverse-http1-tls-to-https",
        ProbeMode.EnvoyReverseHttp1ToHttps => "envoy-reverse-http1-to-https",
        ProbeMode.EnvoyReverseHttp1TlsToHttps => "envoy-reverse-http1-tls-to-https",
        ProbeMode.YarpReverseH2cToH3 => "yarp-reverse-h2c-to-h3",
        ProbeMode.NginxReverseHttp2 => "nginx-reverse-http2",
        ProbeMode.NginxReverseGrpc => "nginx-grpc-http2",
        ProbeMode.NginxReverseHttp2ToHttpsHttp1 => "nginx-reverse-http2-to-https-http1",
        ProbeMode.NginxReverseHttp3Cleartext => "nginx-reverse-http3-cleartext",
        ProbeMode.NginxReverseHttp3ToHttpsHttp1 => "nginx-reverse-http3-to-https-http1",
        ProbeMode.HaproxyReverseHttp2 => "haproxy-reverse-http2",
        ProbeMode.HaproxyReverseHttp2ToHttpsHttp1 => "haproxy-reverse-http2-to-https-http1",
        ProbeMode.HaproxyReverseHttp3Cleartext => "haproxy-reverse-http3-cleartext",
        ProbeMode.HaproxyReverseHttp3ToHttpsHttp1 => "haproxy-reverse-http3-to-https-http1",
        ProbeMode.EnvoyReverseHttp2 => "envoy-reverse-http2",
        ProbeMode.EnvoyReverseHttp2ToHttpsHttp1 => "envoy-reverse-http2-to-https-http1",
        ProbeMode.EnvoyReverseHttp3Cleartext => "envoy-reverse-http3-cleartext",
        ProbeMode.EnvoyReverseHttp3ToHttpsHttp1 => "envoy-reverse-http3-to-https-http1",
        ProbeMode.CompareNginxHttps => "compare-nginx-https",
        ProbeMode.CompareHaproxySmoke => "compare-haproxy-smoke",
        ProbeMode.CompareEnvoySmoke => "compare-envoy-smoke",
        ProbeMode.ComparePingoraSmoke => "compare-pingora-smoke",
        ProbeMode.YarpReverseHttp2 => "yarp-reverse-http2",
        ProbeMode.YarpReverseHttp2ToHttps => "yarp-reverse-http2-to-https",
        ProbeMode.ReverseHttp3 => "reverse-http3",
        ProbeMode.ReverseHttp3Cleartext => "reverse-http3-cleartext",
        ProbeMode.YarpReverseHttp3Cleartext => "yarp-reverse-http3-cleartext",
        ProbeMode.ReverseHttp11ToHttp2 => "reverse-http11-to-http2",
        ProbeMode.YarpReverseHttp11ToHttp2 => "yarp-reverse-http11-to-http2",
        ProbeMode.ReverseHttp1ToHttp3 => "reverse-http1-to-http3",
        ProbeMode.YarpReverseHttp1ToHttp3 => "yarp-reverse-http1-to-http3",
        ProbeMode.ReverseHttp2ToHttp3 => "reverse-http2-to-http3",
        ProbeMode.YarpReverseHttp2ToHttp3 => "yarp-reverse-http2-to-http3",
        ProbeMode.ReverseHttp3ToHttp2 => "reverse-http3-to-http2",
        ProbeMode.YarpReverseHttp3ToHttp2 => "yarp-reverse-http3-to-http2",
        ProbeMode.ReverseHttp3ToH2c => "reverse-http3-to-h2c",
        ProbeMode.YarpReverseHttp3ToH2c => "yarp-reverse-http3-to-h2c",
        ProbeMode.ReverseHttp1ToH2c => "reverse-http1-to-h2c",
        ProbeMode.YarpReverseHttp1ToH2c => "yarp-reverse-http1-to-h2c",
        ProbeMode.ReverseHttp1PlainToH2c => "reverse-http1-plain-to-h2c",
        ProbeMode.YarpReverseHttp1PlainToH2c => "yarp-reverse-http1-plain-to-h2c",
        ProbeMode.ReverseHttp1PlainToHttp2 => "reverse-http1-plain-to-http2",
        ProbeMode.YarpReverseHttp1PlainToHttp2 => "yarp-reverse-http1-plain-to-http2",
        ProbeMode.ReverseHttp1PlainToHttp3 => "reverse-http1-plain-to-http3",
        ProbeMode.YarpReverseHttp1PlainToHttp3 => "yarp-reverse-http1-plain-to-http3",
        ProbeMode.ReverseH2cToHttps => "reverse-h2c-to-https",
        ProbeMode.YarpReverseH2cToHttps => "yarp-reverse-h2c-to-https",
        ProbeMode.YarpReverseHttp1TlsToHttps => "yarp-reverse-http1-tls-to-https",
        ProbeMode.YarpReverseHttp2ToHttpsHttp1 => "yarp-reverse-http2-to-https-http1",
        ProbeMode.YarpReverseHttp3ToHttpsHttp1 => "yarp-reverse-http3-to-https-http1",
        ProbeMode.YarpReverseHttp3ToHttp3 => "yarp-reverse-http3-to-http3",
        ProbeMode.MitmHttp2ToHttp1 => "mitm-http2-to-http1",
        ProbeMode.MitmHttp3ToHttp1 => "mitm-http3-to-http1",
        ProbeMode.ExplicitHttp1Multi => "explicit-http1-multi",
        ProbeMode.ExplicitHttp2Multi => "explicit-http2-multi",
        ProbeMode.Compare => "compare",
        ProbeMode.CompareHttp2 => "compare-http2",
        ProbeMode.CompareTls => "compare-tls",
        ProbeMode.CompareTerminate => "compare-terminate",
        ProbeMode.CompareSame => "compare-same",
        ProbeMode.CompareBridges => "compare-bridges",
        ProbeMode.CompareHttp3Cleartext => "compare-http3-cleartext",
        ProbeMode.CompareMitm => "compare-mitm",
        ProbeMode.CompareMatrix => "compare-matrix",
        ProbeMode.CompareProduct => "compare-product",
        ProbeMode.CompareProductSmoke => "compare-product-smoke",
        ProbeMode.CompareSpot => "compare-spot",
        ProbeMode.CompareCeiling => "compare-ceiling",
        ProbeMode.CompareBodies => "compare-bodies",
        ProbeMode.ComparePost => "compare-post",
        ProbeMode.CompareLossy => "compare-lossy",
        ProbeMode.CompareTlsCost => "compare-tls-cost",
        ProbeMode.CompareArch => "compare-arch",
        ProbeMode.CompareSaturation => "compare-saturation",
        ProbeMode.CompareEditions => "compare-editions",
        ProbeMode.TwpCliReverseHttp1 => "twp-cli-reverse-http1",
        ProbeMode.TwpCliReverseHttp1Tls => "twp-cli-reverse-http1-tls",
        ProbeMode.TwpCliReverseHttp1Route => "twp-cli-reverse-http1-route",
        ProbeMode.TwpCliPlusBaseHttp1 => "twp-cli-plus-base-http1",
        ProbeMode.TwpCliPlusCacheHttp1 => "twp-cli-plus-cache-http1",
        ProbeMode.TwpCliInterceptHttp1 => "twp-cli-intercept-http1",
        ProbeMode.TwpCliPlusWafHttp1 => "twp-cli-plus-waf-http1",
        ProbeMode.TwpCliPlusWafScreenHttp1 => "twp-cli-plus-waf-screen-http1",
        ProbeMode.TwpCliPlusCidrHttp1 => "twp-cli-plus-cidr-http1",
        ProbeMode.TwpCliPlusJwtHttp1 => "twp-cli-plus-jwt-http1",
        ProbeMode.TwpCliPlusRateLimitHttp1 => "twp-cli-plus-ratelimit-http1",
        ProbeMode.TwpCliPlusFleetRateLimitHttp1 => "twp-cli-plus-fleet-ratelimit-http1",
        ProbeMode.TwpCliPlusManagerAgentHttp1 => "twp-cli-plus-manager-agent-http1",
        ProbeMode.TwpCliPlusResilienceHttp1 => "twp-cli-plus-resilience-http1",
        ProbeMode.TwpCliPlusDiscoveryFileHttp1 => "twp-cli-plus-discovery-file-http1",
        ProbeMode.TwpCliPlusMetricsScrapeHttp1 => "twp-cli-plus-metrics-scrape-http1",
        ProbeMode.TwpCliPlusCacheHitHttp1 => "twp-cli-plus-cache-hit-http1",
        ProbeMode.TwpCliPlusCorsHttp1 => "twp-cli-plus-cors-http1",
        ProbeMode.TwpCliPlusCircuitHttp1 => "twp-cli-plus-circuit-http1",
        ProbeMode.TwpCliPlusRetryHttp1 => "twp-cli-plus-retry-http1",
        ProbeMode.TwpCliStaticHttp1 => "twp-cli-static-http1",
        ProbeMode.TwpCliLoggingHttp1 => "twp-cli-logging-http1",
        ProbeMode.TwpCliLbLeastTimeHttp1 => "twp-cli-lb-leasttime-http1",
        ProbeMode.TwpCliDialectTwpHttp1 => "twp-cli-dialect-twp-http1",
        ProbeMode.TwpCliPoliciesHttp1 => "twp-cli-policies-http1",
        ProbeMode.TwpCliMirrorHttp1 => "twp-cli-mirror-http1",
        ProbeMode.TwpCliClusterClientHttp1 => "twp-cli-cluster-client-http1",
        ProbeMode.TwpCliRetryHttp1 => "twp-cli-retry-http1",
        ProbeMode.TwpCliConnCapHttp1 => "twp-cli-conncap-http1",
        ProbeMode.TwpCliExtAuthHttp1 => "twp-cli-extauth-http1",
        ProbeMode.TwpCliScriptLuaNoopHttp1 => "twp-cli-script-lua-noop-http1",
        ProbeMode.TwpCliScriptLuaHeaderHttp1 => "twp-cli-script-lua-header-http1",
        ProbeMode.TwpCliScriptWasmNoopHttp1 => "twp-cli-script-wasm-noop-http1",
        ProbeMode.TwpCliSlowUpstreamHttp1 => "twp-cli-slow-upstream-http1",
        ProbeMode.TwpCliScriptLuaSlowUpstreamHttp1 => "twp-cli-script-lua-slow-upstream-http1",
        ProbeMode.TwpCliScript1In50Http1 => "twp-cli-script-1in50-http1",
        ProbeMode.TwpCliPluginDotNetNoopHttp1 => "twp-cli-plugin-dotnet-noop-http1",
        ProbeMode.TwpCliGeoHttp1 => "twp-cli-geo-http1",
        ProbeMode.TwpCliCompressH2H2 => "twp-cli-compress-h2-h2",
        ProbeMode.TwpCliCompressH3 => "twp-cli-compress-h3",
        ProbeMode.TwpCliHealthGrpcHttp1 => "twp-cli-health-grpc-http1",
        ProbeMode.TwpCliZoneAwareHttp1 => "twp-cli-zoneaware-http1",
        ProbeMode.TwpCliTcpTlsTerm => "twp-cli-tcp-tlsterm",
        ProbeMode.TwpWsH3 => "twp-ws-h3",
        ProbeMode.TwpCliCompressZstdHttp1 => "twp-cli-compress-zstd-http1",
        ProbeMode.TwpCliOverloadHttp1 => "twp-cli-overload-http1",
        ProbeMode.TwpCliHotRestartHttp1 => "twp-cli-hotrestart-http1",
        ProbeMode.TwpCliReverseHttp2 => "twp-cli-reverse-http2",
        ProbeMode.TwpCliReverseHttp3Cleartext => "twp-cli-reverse-http3-cleartext",
        ProbeMode.TwpCliMutualTlsHttp1 => "twp-cli-mtls-http1",
        ProbeMode.TwpCliPlusJwtRateLimitHttp1 => "twp-cli-jwt-ratelimit-http1",
        ProbeMode.TwpCliAccessLogJson => "twp-cli-accesslog-json-http1",
        ProbeMode.ConnectTunnel => "connect-tunnel",
        ProbeMode.Socks5Tunnel => "socks5-tunnel",
        ProbeMode.MasqueConnectUdp => "masque-connect-udp",
        ProbeMode.TwpCliConnectTunnel => "twp-cli-connect-tunnel",
        ProbeMode.TwpCliSocks5Tunnel => "twp-cli-socks5-tunnel",
        ProbeMode.TwpCliMasqueConnectUdp => "twp-cli-masque-connect-udp",
        ProbeMode.Socks4Tunnel => "socks4-tunnel",
        ProbeMode.TwpCliSocks4Tunnel => "twp-cli-socks4-tunnel",
        ProbeMode.ForwardHttp1 => "forward-http1",
        ProbeMode.TwpCliForwardHttp1 => "twp-cli-forward-http1",
        ProbeMode.ForwardHttps => "forward-https",
        ProbeMode.TwpCliForwardHttps => "twp-cli-forward-https",
        ProbeMode.UpstreamChainHttp1 => "upstream-chain-http1",
        ProbeMode.TwpCliUpstreamChainHttp1 => "twp-cli-upstream-chain-http1",
        ProbeMode.CompareBulk => "compare-bulk",
        ProbeMode.CompareSse => "compare-sse",
        ProbeMode.CompareHeaders => "compare-headers",
        ProbeMode.CompareTunnels => "compare-tunnels",
        ProbeMode.CompareScale => "compare-scale",
        ProbeMode.CompareManagedVsPlatform => "compare-managed-vs-platform",
        ProbeMode.CompareCli => "compare-cli",
        ProbeMode.OriginDirect => "origin-direct",
        ProbeMode.OriginDirectH1Tls => "origin-direct-h1tls",
        ProbeMode.OriginDirectH2Tls => "origin-direct-h2tls",
        ProbeMode.OriginDirectH3 => "origin-direct-h3",
        ProbeMode.CompareHandler => "compare-handler",
        ProbeMode.ExplicitPoolSweep => "explicit-pool-sweep",
        _ => mode.ToString()
    };
}

internal static class ServeHost
{
    public static async Task<int> RunAsync(ProbeMode mode, string? nginxPath, string? haproxyPath, string? envoyPath,
        int? maxCachedConnections, CancellationToken cancellationToken, WorkloadOptions? workload = null)
    {
        workload ??= WorkloadOptions.TinyGet;
        if (mode is ProbeMode.OriginDirect)
        {
            ProbeLog.Error("--serve does not support origin-direct; use --serve-origin or --ramp --mode origin-direct");
            return 2;
        }

        if (mode is ProbeMode.Compare or ProbeMode.CompareHttp2 or ProbeMode.CompareTls
            or ProbeMode.CompareTerminate or ProbeMode.CompareSame or ProbeMode.CompareBridges
            or ProbeMode.CompareHttp3Cleartext or ProbeMode.CompareNginxHttps or ProbeMode.CompareHaproxySmoke
            or ProbeMode.CompareEnvoySmoke
            or ProbeMode.ComparePingoraSmoke
            or ProbeMode.CompareMitm or ProbeMode.CompareMatrix or ProbeMode.CompareProduct
            or ProbeMode.CompareProductSmoke or ProbeMode.CompareCeiling
            or ProbeMode.CompareBodies
            or ProbeMode.ComparePost or ProbeMode.CompareLossy or ProbeMode.CompareTlsCost
            or ProbeMode.CompareArch or ProbeMode.CompareSaturation or ProbeMode.ExplicitPoolSweep
            or ProbeMode.CompareGrpc or ProbeMode.CompareWsH1Tls or ProbeMode.CompareWsH2)
        {
            ProbeLog.Error("--serve requires a single mode");
            return 2;
        }

        if ((mode is ProbeMode.NginxReverseHttp1 or ProbeMode.NginxReverseHttp1Tls
                or ProbeMode.NginxReverseHttp1ToHttps or ProbeMode.NginxReverseHttp1TlsToHttps
                or ProbeMode.NginxReverseHttp2 or ProbeMode.NginxReverseHttp2ToHttpsHttp1
                or ProbeMode.NginxReverseGrpc
                or ProbeMode.NginxReverseHttp3Cleartext or ProbeMode.NginxReverseHttp3ToHttpsHttp1
            || PeerWire.IsProduct(mode, PeerProduct.Nginx))
            && NginxHost.ResolveNginxExecutable(nginxPath) == null)
        {
            ProbeLog.Error(NginxHost.NginxMissingMessage());
            return 3;
        }

        if ((mode is ProbeMode.HaproxyReverseHttp1 or ProbeMode.HaproxyReverseHttp1Tls
                or ProbeMode.HaproxyReverseHttp1ToHttps or ProbeMode.HaproxyReverseHttp1TlsToHttps
                or ProbeMode.HaproxyReverseHttp2 or ProbeMode.HaproxyReverseHttp2ToHttpsHttp1
                or ProbeMode.HaproxyReverseHttp3Cleartext or ProbeMode.HaproxyReverseHttp3ToHttpsHttp1
            || PeerWire.IsProduct(mode, PeerProduct.Haproxy))
            && HaproxyHost.ResolveHaproxyExecutable(haproxyPath) == null)
        {
            // On Windows Resolve always returns null (no official port) — message explains that.
            ProbeLog.Error(HaproxyHost.HaproxyMissingMessage());
            return 3;
        }

        if ((mode is ProbeMode.EnvoyReverseHttp1 or ProbeMode.EnvoyReverseHttp1Tls
                or ProbeMode.EnvoyReverseHttp1ToHttps or ProbeMode.EnvoyReverseHttp1TlsToHttps
                or ProbeMode.EnvoyReverseHttp2 or ProbeMode.EnvoyReverseHttp2ToHttpsHttp1
                or ProbeMode.EnvoyReverseHttp3Cleartext or ProbeMode.EnvoyReverseHttp3ToHttpsHttp1
            || PeerWire.IsProduct(mode, PeerProduct.Envoy))
            && EnvoyHost.ResolveEnvoyExecutable(envoyPath) == null)
        {
            ProbeLog.Error(EnvoyHost.EnvoyMissingMessage());
            return 3;
        }

        if (PeerWire.IsProduct(mode, PeerProduct.Pingora) && PingoraHost.ResolvePingoraExecutable() == null)
        {
            ProbeLog.Error(PingoraHost.PingoraMissingMessage());
            return 3;
        }

        ServeStack stack;
        try
        {
            stack = await ServeStack.StartAsync(mode, nginxPath, haproxyPath, envoyPath, maxCachedConnections,
                cancellationToken, workload);
        }
        catch (Exception ex)
        {
            // Surface to parent ChildProcessStack (stderr was empty when native reverse conf failed on Linux).
            await Console.Error.WriteLineAsync(ex.ToString());
            ProbeLog.Error(ex.Message);
            return 1;
        }

        await using (stack)
        {
            ProbeLog.Info(MachineInfo.FormatReport(stack.NginxVersion, stack.HaproxyVersion, stack.EnvoyVersion,
                stack.PingoraVersion));
            await ProbeLog.WriteProtocolLineAsync($"mode={ServeProxyHost.ModeName(mode)}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"origin_http={stack.OriginHttpUrl}", cancellationToken);
            if (stack.OriginHttpsUrl != null)
                await ProbeLog.WriteProtocolLineAsync($"origin_https={stack.OriginHttpsUrl}", cancellationToken);
            foreach (var url in stack.ExtraOriginHttpsUrls)
                await ProbeLog.WriteProtocolLineAsync($"origin_https_extra={url}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"listen={stack.ListenUrl}", cancellationToken);
            if (stack.ExplicitProxyUrl != null)
                await ProbeLog.WriteProtocolLineAsync($"explicit_proxy={stack.ExplicitProxyUrl}", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync($"target_for_client={stack.ClientTargetUrl}", cancellationToken);
            foreach (var url in stack.ClientTargetUrls.Skip(1))
                await ProbeLog.WriteProtocolLineAsync($"target_for_client_extra={url}", cancellationToken);
            if (stack.HttpVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"http_version={stack.HttpVersion}", cancellationToken);
            if (stack.LoadGenerator != null)
                await ProbeLog.WriteProtocolLineAsync($"load_generator={stack.LoadGenerator}", cancellationToken);
            if (stack.QuicPort is { } qp)
                await ProbeLog.WriteProtocolLineAsync($"quic_port={qp}", cancellationToken);
            if (stack.TunnelTargetPort is { } tunnelPort)
                await ProbeLog.WriteProtocolLineAsync($"tunnel_target_port={tunnelPort}", cancellationToken);
            if (stack.OriginQuicPort is { } oqp)
                await ProbeLog.WriteProtocolLineAsync($"origin_quic_port={oqp}", cancellationToken);
            if (stack.NginxVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"nginx={stack.NginxVersion}", cancellationToken);
            if (stack.HaproxyVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"haproxy={stack.HaproxyVersion}", cancellationToken);
            if (stack.EnvoyVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"envoy={stack.EnvoyVersion}", cancellationToken);
            if (stack.PingoraVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"pingora={stack.PingoraVersion}", cancellationToken);
            if (stack.YarpVersion != null)
                await ProbeLog.WriteProtocolLineAsync($"yarp={stack.YarpVersion}", cancellationToken);
            if (maxCachedConnections is { } m)
                await ProbeLog.WriteProtocolLineAsync($"max_cached_connections={m}", cancellationToken);
            if (stack.ServerConnectionProbe != null)
                await ProbeLog.WriteProtocolLineAsync("server_connection_probe=1", cancellationToken);
            await ProbeLog.WriteProtocolLineAsync("READY", cancellationToken);
            ProbeLog.Info(string.Empty);
            ProbeLog.Info("Ready. Example:");
            if (stack.ExplicitProxyUrl != null)
                ProbeLog.Info($"  bombardier -c 256 -d 30s -l -x {stack.ExplicitProxyUrl} {stack.ClientTargetUrl}");
            else
                ProbeLog.Info($"  bombardier -c 256 -d 30s -l {stack.ClientTargetUrl}");

            ProbeLog.Info(string.Empty);
            ProbeLog.Info("Press Ctrl+C to stop.");

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        return 0;
    }

    internal sealed class ServeStack : IAsyncDisposable
    {
        private readonly IAsyncDisposable origin;
        private readonly IDisposable? proxy;
        private readonly TwpProxyHost? twp;

        public string OriginHttpUrl { get; }
        public string? OriginHttpsUrl { get; }
        public IReadOnlyList<string> ExtraOriginHttpsUrls { get; }
        public string ListenUrl { get; }
        public string? ExplicitProxyUrl { get; }
        public string ClientTargetUrl { get; }
        public IReadOnlyList<string> ClientTargetUrls { get; }
        public string? NginxVersion { get; }
        public string? HaproxyVersion { get; }
        public string? EnvoyVersion { get; }
        public string? PingoraVersion { get; }
        public string? YarpVersion { get; }
        public string? HttpVersion { get; }
        public string? LoadGenerator { get; }
        public int? QuicPort { get; }
        public int? OriginQuicPort { get; }
        public Func<int>? ServerConnectionProbe { get; }

        /// <summary>
        /// UDP or TCP echo port the tunnel arms connect to through the proxy. Set only by the
        /// tunnel serve stacks; every other arm leaves it null.
        /// </summary>
        public int? TunnelTargetPort { get; init; }

        private ServeStack(IAsyncDisposable origin, IDisposable? proxy, TwpProxyHost? twp, string originHttpUrl,
            string? originHttpsUrl, IReadOnlyList<string> extraOriginHttpsUrls, string listenUrl,
            string? explicitProxyUrl, string clientTargetUrl, IReadOnlyList<string> clientTargetUrls,
            string? nginxVersion, string? httpVersion, string? loadGenerator = null, int? quicPort = null,
            int? originQuicPort = null, string? yarpVersion = null, string? haproxyVersion = null,
            string? envoyVersion = null, string? pingoraVersion = null)
        {
            this.origin = origin;
            this.proxy = proxy;
            this.twp = twp;
            OriginHttpUrl = originHttpUrl;
            OriginHttpsUrl = originHttpsUrl;
            ExtraOriginHttpsUrls = extraOriginHttpsUrls;
            ListenUrl = listenUrl;
            ExplicitProxyUrl = explicitProxyUrl;
            ClientTargetUrl = clientTargetUrl;
            ClientTargetUrls = clientTargetUrls;
            NginxVersion = nginxVersion;
            HaproxyVersion = haproxyVersion;
            EnvoyVersion = envoyVersion;
            PingoraVersion = pingoraVersion;
            YarpVersion = yarpVersion;
            HttpVersion = httpVersion;
            LoadGenerator = loadGenerator;
            QuicPort = quicPort;
            OriginQuicPort = originQuicPort;
            ServerConnectionProbe = twp == null ? null : () => twp.Server.ServerConnectionCount;
        }

        private static async Task<ServeStack> StartNativePeerServeStackAsync(NativePeerWire wire,
            string? nginxPath, string? haproxyPath, string? envoyPath, int responseBytes,
            CancellationToken cancellationToken, WorkloadOptions? workload)
        {
            if (wire.Inbound == PeerInboundProto.H3 || wire.Origin == PeerOriginProto.H3)
            {
                if (!System.Net.Quic.QuicListener.IsSupported)
                    throw new PlatformNotSupportedException("QuicListener is not supported.");
            }

            IAsyncDisposable origin;
            int originPort;
            string originHttpUrl;
            string? originHttpsUrl;
            int? originQuicPort = null;
            switch (wire.Origin)
            {
                case PeerOriginProto.H1c:
                {
                    var httpOrigin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    origin = httpOrigin;
                    originPort = httpOrigin.HttpPort;
                    originHttpUrl = httpOrigin.HttpUrl;
                    originHttpsUrl = null;
                    break;
                }
                case PeerOriginProto.H2c:
                {
                    var h2cOrigin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    origin = h2cOrigin;
                    originPort = h2cOrigin.HttpPort;
                    originHttpUrl = h2cOrigin.HttpUrl;
                    originHttpsUrl = null;
                    break;
                }
                case PeerOriginProto.H1Tls:
                {
                    var tlsOrigin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    origin = tlsOrigin;
                    originPort = tlsOrigin.HttpsPort;
                    originHttpUrl = tlsOrigin.HttpUrl;
                    originHttpsUrl = tlsOrigin.HttpsUrl;
                    break;
                }
                case PeerOriginProto.H2Tls:
                {
                    var h2Origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    origin = h2Origin;
                    originPort = h2Origin.HttpsPort;
                    originHttpUrl = h2Origin.HttpUrl;
                    originHttpsUrl = h2Origin.HttpsUrl;
                    break;
                }
                case PeerOriginProto.H3:
                {
                    var quic = new QuicHttp3OriginHost(responseBytes);
                    origin = quic;
                    originPort = quic.Port;
                    originHttpUrl = $"quic://localhost:{quic.Port}/";
                    originHttpsUrl = originHttpUrl;
                    originQuicPort = quic.Port;
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(wire));
            }

            IDisposable proxy;
            string listenUrl;
            string? nginxVersion = null;
            string? haproxyVersion = null;
            string? envoyVersion = null;
            string? pingoraVersion = null;
            switch (wire.Product)
            {
                case PeerProduct.Nginx:
                {
                    var nginx = (wire.Inbound, wire.Origin) switch
                    {
                        (PeerInboundProto.H2c, PeerOriginProto.H1c) =>
                            await NginxHost.TryStartH2cToH1Async(originPort, nginxPath),
                        (PeerInboundProto.H2c, PeerOriginProto.H1Tls) =>
                            await NginxHost.TryStartH2cToHttpsAsync(originPort, nginxPath),
                        _ => throw new ArgumentOutOfRangeException(nameof(wire))
                    } ?? throw new InvalidOperationException("nginx not available.");
                    proxy = nginx;
                    listenUrl = nginx.ListenUrl;
                    nginxVersion = nginx.Version;
                    break;
                }
                case PeerProduct.Haproxy:
                {
                    var haproxy = await HaproxyHost.TryStartWireAsync(wire.Inbound, wire.Origin, originPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy is not available.");
                    proxy = haproxy;
                    listenUrl = haproxy.ListenUrl;
                    haproxyVersion = haproxy.Version;
                    break;
                }
                case PeerProduct.Envoy:
                {
                    var envoy = await EnvoyHost.TryStartWireAsync(wire.Inbound, wire.Origin, originPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy is not available.");
                    proxy = envoy;
                    listenUrl = envoy.ListenUrl;
                    envoyVersion = envoy.Version;
                    break;
                }
                case PeerProduct.Pingora:
                {
                    var pingora = await PingoraHost.TryStartWireAsync(wire.Inbound, wire.Origin, originPort)
                                  ?? throw new InvalidOperationException("pingora is not available.");
                    proxy = pingora;
                    listenUrl = pingora.ListenUrl;
                    pingoraVersion = pingora.Version;
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(wire));
            }

            var httpVersion = PeerWire.ClientHttpVersion(wire);
            return new ServeStack(origin, proxy, null, originHttpUrl, originHttpsUrl, [], listenUrl, null,
                listenUrl, [listenUrl], nginxVersion, httpVersion, originQuicPort: originQuicPort,
                haproxyVersion: haproxyVersion, envoyVersion: envoyVersion, pingoraVersion: pingoraVersion);
        }

        public static async Task<ServeStack> StartAsync(ProbeMode mode, string? nginxPath, string? haproxyPath,
            string? envoyPath, int? maxCachedConnections, CancellationToken cancellationToken,
            WorkloadOptions? workload = null)
        {
            workload ??= WorkloadOptions.TinyGet;
            var responseBytes = workload.ResponseBytes;
            if (PeerWire.TryGet(mode, out var nativeWire))
                return await StartNativePeerServeStackAsync(nativeWire, nginxPath, haproxyPath, envoyPath,
                    responseBytes, cancellationToken, workload);
            switch (mode)
            {
                case ProbeMode.ReverseHttp1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.BareReverseHttp1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var bare = BareHttp1ReverseProxy.Start(origin.HttpPort);
                    return new ServeStack(origin, bare, null, origin.HttpUrl, null, [], bare.ListenUrl, null,
                        bare.ListenUrl, [bare.ListenUrl], null, "1.1");
                }
                case ProbeMode.NginxReverseHttp1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp1Async(origin.HttpPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, null, [], nginx.ListenUrl, null,
                        nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "1.1");
                }
                case ProbeMode.HaproxyReverseHttp1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp1Async(origin.HttpPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy not available.");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, null, [], haproxy.ListenUrl, null,
                        haproxy.ListenUrl, [haproxy.ListenUrl], null, "1.1", haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp1Async(origin.HttpPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, null, [], envoy.ListenUrl, null,
                        envoy.ListenUrl, [envoy.ListenUrl], null, "1.1", envoyVersion: envoy.Version);
                }
                case ProbeMode.HttpsMitm:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartHttpsMitm(maxCachedConnections);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl,
                        twp.ListenUrl, origin.HttpsUrl, [origin.HttpsUrl], null, "1.1");
                }
                case ProbeMode.HttpMitm:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartHttpMitm(maxCachedConnections);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl,
                        twp.ListenUrl, origin.HttpUrl, [origin.HttpUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1Mitm:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1Mitm(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1Tls:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1Tls(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1ToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1ToHttps(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.BareReverseHttp1Tls:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var bare = BareHttp1ReverseProxy.Start(origin.HttpPort, tlsTerminate: true);
                    return new ServeStack(origin, bare, null, origin.HttpUrl, null, [], bare.ListenUrl, null,
                        bare.ListenUrl, [bare.ListenUrl], null, "1.1");
                }
                case ProbeMode.NginxReverseHttp1Tls:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp1TlsAsync(origin.HttpPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, null, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "1.1");
                }
                case ProbeMode.NginxReverseHttp1ToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp1ToHttpsAsync(origin.HttpsPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, origin.HttpsUrl, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "1.1");
                }
                case ProbeMode.NginxReverseHttp1TlsToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp1TlsToHttpsAsync(origin.HttpsPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, origin.HttpsUrl, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "1.1");
                }
                case ProbeMode.HaproxyReverseHttp1Tls:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp1TlsAsync(origin.HttpPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy not available.");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, null, [], haproxy.ListenUrl,
                        null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "1.1", haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp1Tls:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp1TlsAsync(origin.HttpPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, null, [], envoy.ListenUrl,
                        null, envoy.ListenUrl, [envoy.ListenUrl], null, "1.1", envoyVersion: envoy.Version);
                }
                case ProbeMode.HaproxyReverseHttp1ToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp1ToHttpsAsync(origin.HttpsPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy not available.");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        haproxy.ListenUrl, null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "1.1",
                        haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp1ToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp1ToHttpsAsync(origin.HttpsPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        envoy.ListenUrl, null, envoy.ListenUrl, [envoy.ListenUrl], null, "1.1",
                        envoyVersion: envoy.Version);
                }
                case ProbeMode.HaproxyReverseHttp1TlsToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp1TlsToHttpsAsync(origin.HttpsPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy not available.");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        haproxy.ListenUrl, null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "1.1",
                        haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp1TlsToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp1TlsToHttpsAsync(origin.HttpsPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        envoy.ListenUrl, null, envoy.ListenUrl, [envoy.ListenUrl], null, "1.1",
                        envoyVersion: envoy.Version);
                }
                case ProbeMode.ReverseHttp2:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp2(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.MitmHttp2ToHttp1:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartMitmHttp2ToHttp1(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.ReverseHttp2Cleartext:
                {
                    // Native reverse peer parity: client TLS+h2 → terminate → cleartext HTTP/1 origin via H2→H1 bridge.
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp2Cleartext(origin.HttpPort,
                        TwpProxyHost.LossyH2MaxConcurrentStreams(workload));
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.ReverseHttp2ToH2c:
                {
                    // Client TLS+h2 → terminate → prior-knowledge h2c origin (HttpProtocols.Http2 on the managed origin).
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp2ToH2c(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.ReverseH2cToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseH2cToH2c(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.ReverseH2cToH1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseH2cToH1(origin.HttpPort,
                        TwpProxyHost.LossyH2MaxConcurrentStreams(workload));
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.ReverseH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseH2c(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.ReverseH2cToH3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var twp = TwpProxyHost.StartReverseH2cToH3(origin.Port);
                    return new ServeStack(origin, twp, twp, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], twp.ListenUrl, null, twp.ListenUrl, [twp.ListenUrl],
                        null, "2.0", originQuicPort: origin.Port);
                }
                case ProbeMode.NginxReverseHttp2:
                {
                    // Native reverse: client TLS+h2 → cleartext HTTP/1.1 origin (same as TryStartHttp2 conf).
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp2Async(origin.HttpPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, null, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "2.0");
                }
                case ProbeMode.NginxReverseGrpc:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http2,
                        EnableGrpc = true,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload ?? WorkloadOptions.ForGrpc());
                    var nginx = await NginxHost.TryStartGrpcAsync(origin.HttpsPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, origin.HttpsUrl, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "2.0");
                }
                case ProbeMode.NginxReverseHttp2ToHttpsHttp1:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp2ToHttpsHttp1Async(origin.HttpsPort, nginxPath)
                                ?? throw new InvalidOperationException("nginx not available.");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, origin.HttpsUrl, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "2.0");
                }
                case ProbeMode.NginxReverseHttp3Cleartext:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp3CleartextAsync(origin.HttpPort, nginxPath)
                                ?? throw new InvalidOperationException(
                                    "nginx HTTP/3 is not available (need --with-http_v3_module).");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, null, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "3.0");
                }
                case ProbeMode.NginxReverseHttp3ToHttpsHttp1:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var nginx = await NginxHost.TryStartHttp3ToHttpsHttp1Async(origin.HttpsPort, nginxPath)
                                ?? throw new InvalidOperationException(
                                    "nginx HTTP/3 is not available (need --with-http_v3_module).");
                    return new ServeStack(origin, nginx, null, origin.HttpUrl, origin.HttpsUrl, [], nginx.ListenUrl,
                        null, nginx.ListenUrl, [nginx.ListenUrl], nginx.Version, "3.0");
                }
                case ProbeMode.HaproxyReverseHttp2:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp2Async(origin.HttpPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy not available.");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, null, [], haproxy.ListenUrl,
                        null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "2.0",
                        haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp2:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp2Async(origin.HttpPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, null, [], envoy.ListenUrl,
                        null, envoy.ListenUrl, [envoy.ListenUrl], null, "2.0", envoyVersion: envoy.Version);
                }
                case ProbeMode.HaproxyReverseHttp2ToHttpsHttp1:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp2ToHttpsHttp1Async(origin.HttpsPort, haproxyPath)
                                  ?? throw new InvalidOperationException("haproxy not available.");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        haproxy.ListenUrl, null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "2.0",
                        haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp2ToHttpsHttp1:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp2ToHttpsHttp1Async(origin.HttpsPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        envoy.ListenUrl, null, envoy.ListenUrl, [envoy.ListenUrl], null, "2.0",
                        envoyVersion: envoy.Version);
                }
                case ProbeMode.HaproxyReverseHttp3Cleartext:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp3CleartextAsync(origin.HttpPort, haproxyPath)
                                  ?? throw new InvalidOperationException(
                                      "haproxy HTTP/3 is not available (need USE_QUIC).");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, null, [], haproxy.ListenUrl,
                        null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "3.0",
                        haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp3Cleartext:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp3CleartextAsync(origin.HttpPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy HTTP/3 is not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, null, [], envoy.ListenUrl,
                        null, envoy.ListenUrl, [envoy.ListenUrl], null, "3.0", envoyVersion: envoy.Version);
                }
                case ProbeMode.HaproxyReverseHttp3ToHttpsHttp1:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var haproxy = await HaproxyHost.TryStartHttp3ToHttpsHttp1Async(origin.HttpsPort, haproxyPath)
                                  ?? throw new InvalidOperationException(
                                      "haproxy HTTP/3 is not available (need USE_QUIC).");
                    return new ServeStack(origin, haproxy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        haproxy.ListenUrl, null, haproxy.ListenUrl, [haproxy.ListenUrl], null, "3.0",
                        haproxyVersion: haproxy.Version);
                }
                case ProbeMode.EnvoyReverseHttp3ToHttpsHttp1:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var envoy = await EnvoyHost.TryStartHttp3ToHttpsHttp1Async(origin.HttpsPort, envoyPath)
                                ?? throw new InvalidOperationException("envoy HTTP/3 is not available.");
                    return new ServeStack(origin, envoy, null, origin.HttpUrl, origin.HttpsUrl, [],
                        envoy.ListenUrl, null, envoy.ListenUrl, [envoy.ListenUrl], null, "3.0",
                        envoyVersion: envoy.Version);
                }
                case ProbeMode.ReverseHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var twp = TwpProxyHost.StartReverseHttp3(origin.Port);
                    return new ServeStack(origin, twp, twp, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], twp.ListenUrl, null, twp.ListenUrl, [twp.ListenUrl],
                        null, "3.0", originQuicPort: origin.Port);
                }
                case ProbeMode.MitmHttp3ToHttp1:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartMitmHttp3ToHttp1(origin.HttpsPort);
                    // Matched HttpClient generator (same as reverse-http3-cleartext) for fair MITM÷twin ratios.
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "3.0");
                }
                case ProbeMode.ReverseHttp3Cleartext:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    // Client QUIC/h3 → terminate → cleartext HTTP/1 origin (ForwardCleartext + Http11).
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp3Cleartext(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "3.0");
                }
                case ProbeMode.ReverseHttp11ToHttp2:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp11ToHttp2(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1ToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var twp = TwpProxyHost.StartReverseHttp1ToHttp3(origin.Port);
                    return new ServeStack(origin, twp, twp, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], twp.ListenUrl, null, twp.ListenUrl, [twp.ListenUrl],
                        null, "1.1", originQuicPort: origin.Port);
                }
                case ProbeMode.ReverseHttp2ToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var twp = TwpProxyHost.StartReverseHttp2ToHttp3(origin.Port);
                    return new ServeStack(origin, twp, twp, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], twp.ListenUrl, null, twp.ListenUrl, [twp.ListenUrl],
                        null, "2.0", originQuicPort: origin.Port);
                }
                case ProbeMode.ReverseHttp3ToHttp2:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp3ToHttp2(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "3.0");
                }
                case ProbeMode.ReverseHttp3ToH2c:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp3ToH2c(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "3.0");
                }
                case ProbeMode.ReverseHttp1ToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1ToH2c(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1PlainToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1PlainToH2c(origin.HttpPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, null, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1PlainToHttp2:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseHttp1PlainToHttp2(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "1.1");
                }
                case ProbeMode.ReverseHttp1PlainToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var twp = TwpProxyHost.StartReverseHttp1PlainToHttp3(origin.Port);
                    return new ServeStack(origin, twp, twp, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], twp.ListenUrl, null, twp.ListenUrl, [twp.ListenUrl],
                        null, "1.1", originQuicPort: origin.Port);
                }
                case ProbeMode.ReverseH2cToHttps:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartReverseH2cToHttps(origin.HttpsPort);
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, [], twp.ListenUrl, null,
                        twp.ListenUrl, [twp.ListenUrl], null, "2.0");
                }
                case ProbeMode.YarpReverseHttp1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1Async(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1Tls:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1TlsAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1ToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1ToHttpsAsync(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp2:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp2ToH1Async(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp2ToHttps:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp2ToHttpsAsync(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp2ToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp2ToH2cAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseH2cToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartH2cToH2cAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseH2cToH1:
                {
                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartH2cToH1Async(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartH2cToHttpsAsync(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseH2cToH3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var yarp = await YarpProxyHost.StartH2cToHttp3Async(origin.Port);
                    return new ServeStack(origin, yarp, null, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], yarp.ListenUrl, null, yarp.ListenUrl, [yarp.ListenUrl],
                        null, "2.0", originQuicPort: origin.Port, yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp3Cleartext:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(false, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp3CleartextAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "3.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp11ToHttp2:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1ToHttp2Async(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1ToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var yarp = await YarpProxyHost.StartHttp1ToHttp3Async(origin.Port);
                    return new ServeStack(origin, yarp, null, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], yarp.ListenUrl, null, yarp.ListenUrl, [yarp.ListenUrl],
                        null, "1.1", originQuicPort: origin.Port, yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp2ToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var yarp = await YarpProxyHost.StartHttp2ToHttp3Async(origin.Port);
                    return new ServeStack(origin, yarp, null, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], yarp.ListenUrl, null, yarp.ListenUrl, [yarp.ListenUrl],
                        null, "2.0", originQuicPort: origin.Port, yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp3ToHttp2:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp3ToHttp2Async(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "3.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp3ToH2c:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp3ToH2cAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "3.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1ToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1ToH2cAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1PlainToH2c:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = true,
                        EnableHttps = false,
                        HttpProtocols = HttpProtocols.Http2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1PlainToH2cAsync(origin.HttpPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, null, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1PlainToHttp2:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1PlainToHttp2Async(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1PlainToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var yarp = await YarpProxyHost.StartHttp1PlainToHttp3Async(origin.Port);
                    return new ServeStack(origin, yarp, null, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], yarp.ListenUrl, null, yarp.ListenUrl, [yarp.ListenUrl],
                        null, "1.1", originQuicPort: origin.Port, yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseH2cToHttps:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartH2cToHttpsHttp1Async(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp1TlsToHttps:
                {
                    var origin = await OriginServer.StartAsync(true, responseBytes, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp1TlsToHttpsAsync(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "1.1", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp2ToHttpsHttp1:
                {
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp2ToHttpsHttp1Async(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "2.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp3ToHttpsHttp1:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        HttpsProtocols = HttpProtocols.Http1,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var yarp = await YarpProxyHost.StartHttp3ToHttpsHttp1Async(origin.HttpsPort);
                    return new ServeStack(origin, yarp, null, origin.HttpUrl, origin.HttpsUrl, [], yarp.ListenUrl, null,
                        yarp.ListenUrl, [yarp.ListenUrl], null, "3.0", yarpVersion: yarp.Version);
                }
                case ProbeMode.YarpReverseHttp3ToHttp3:
                {
                    if (!System.Net.Quic.QuicListener.IsSupported)
                        throw new PlatformNotSupportedException("QuicListener is not supported.");

                    var origin = new QuicHttp3OriginHost(responseBytes);
                    var yarp = await YarpProxyHost.StartHttp3ToHttp3Async(origin.Port);
                    return new ServeStack(origin, yarp, null, $"quic://localhost:{origin.Port}/",
                        $"quic://localhost:{origin.Port}/", [], yarp.ListenUrl, null, yarp.ListenUrl, [yarp.ListenUrl],
                        null, "3.0", originQuicPort: origin.Port, yarpVersion: yarp.Version);
                }
                case ProbeMode.ExplicitHttp1Multi:
                case ProbeMode.ExplicitHttp2Multi:
                {
                    var httpVersion = mode == ProbeMode.ExplicitHttp2Multi ? "2.0" : "1.1";
                    var origin = await OriginServer.StartAsync(new OriginListenOptions
                    {
                        EnableHttp = false,
                        EnableHttps = true,
                        ExtraHttpsOriginCount = 15,
                        HttpsProtocols = HttpProtocols.Http1AndHttp2,
                        ResponseBytes = responseBytes
                    }, cancellationToken, workload);
                    var twp = TwpProxyHost.StartHttpsMitm(maxCachedConnections);
                    var targets = new List<string> { origin.HttpsUrl };
                    targets.AddRange(origin.ExtraHttpsPorts.Select(p => $"https://127.0.0.1:{p}/"));
                    var extras = origin.ExtraHttpsPorts.Select(p => $"https://127.0.0.1:{p}/").ToList();
                    return new ServeStack(origin, twp, twp, origin.HttpUrl, origin.HttpsUrl, extras, twp.ListenUrl,
                        twp.ListenUrl, targets[0], targets, null, httpVersion);
                }
                case ProbeMode.ConnectTunnel:
                case ProbeMode.Socks4Tunnel:
                case ProbeMode.Socks5Tunnel:
                case ProbeMode.MasqueConnectUdp:
                case ProbeMode.TwpCliConnectTunnel:
                case ProbeMode.TwpCliSocks4Tunnel:
                case ProbeMode.TwpCliSocks5Tunnel:
                case ProbeMode.TwpCliMasqueConnectUdp:
                {
                    var tunnel = await TunnelArmHost.StartAsync(mode, cancellationToken);
                    return new ServeStack(tunnel.Echo, tunnel.Proxy, tunnel.Twp,
                        $"tcp://127.0.0.1:{tunnel.Echo.TcpPort}/", null, [], tunnel.ListenUrl, null,
                        tunnel.ListenUrl, [tunnel.ListenUrl], null, tunnel.HttpVersion)
                    {
                        TunnelTargetPort = tunnel.TargetPort
                    };
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        public async ValueTask DisposeAsync()
        {
            proxy?.Dispose();
            await origin.DisposeAsync();
        }
    }
}
